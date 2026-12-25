using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VisionStudio.Engine;

public sealed record OsSandboxPolicy(
    long MaxMemoryBytes = 512L * 1024 * 1024,
    int MaxCpuSeconds = 30,
    int MaxProcesses = 1,
    bool NetworkDenied = true,
    bool ReadOnlyRoot = true,
    IReadOnlyList<string>? AllowedRoots = null,
    bool StripSensitiveEnvironmentVariables = true);

/// <summary>
/// 操作系统级沙箱隔离原语：
/// - Windows：Job Object（内存上限、CPU 时间上限、进程数上限、随宿主关闭强杀进程树）+ 环境变量脱敏；
/// - Linux：构建基于 systemd-run / unshare(--net) / prlimit 的隔离启动参数（cgroup 内存/CPU 配额、网络命名空间隔离、只读根目录）。
/// </summary>
public static partial class OsProcessSandbox
{
    private static readonly string[] SensitiveEnvMarkers =
    [
        "TOKEN", "SECRET", "PASSWORD", "CREDENTIAL", "API_KEY", "CONNECTIONSTRING", "PRIVATE_KEY"
    ];

    public static void SanitizeChildEnvironment(ProcessStartInfo startInfo, string? sandboxTempDir = null)
    {
        var keysToRemove = startInfo.Environment.Keys
            .Where(k => SensitiveEnvMarkers.Any(m => k.Contains(m, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        foreach (var key in keysToRemove)
            startInfo.Environment.Remove(key);

        if (!string.IsNullOrWhiteSpace(sandboxTempDir))
        {
            Directory.CreateDirectory(sandboxTempDir);
            startInfo.Environment["TEMP"] = sandboxTempDir;
            startInfo.Environment["TMP"] = sandboxTempDir;
            startInfo.Environment["TMPDIR"] = sandboxTempDir;
        }
    }

    /// <summary>为 Linux 部署生成包含 cgroup/namespace/只读文件系统限制的启动包装命令。</summary>
    public static (string FileName, IReadOnlyList<string> Arguments) BuildLinuxSandboxCommand(
        string targetExecutable,
        IReadOnlyList<string> targetArguments,
        OsSandboxPolicy policy)
    {
        var args = new List<string>
        {
            "--user",
            "--scope",
            "--quiet",
            "-p", $"MemoryMax={Math.Max(64L * 1024 * 1024, policy.MaxMemoryBytes)}",
            "-p", $"TasksMax={Math.Max(1, policy.MaxProcesses)}",
            "-p", "NoNewPrivileges=yes"
        };
        if (policy.ReadOnlyRoot)
            args.AddRange(["-p", "ProtectSystem=strict"]);
        if (policy.NetworkDenied)
            args.AddRange(["-p", "PrivateNetwork=yes"]);
        if (policy.AllowedRoots is { Count: > 0 })
        {
            foreach (var root in policy.AllowedRoots.Where(r => !string.IsNullOrWhiteSpace(r)))
                args.AddRange(["-p", $"ReadWritePaths={Path.GetFullPath(root)}"]);
        }

        args.Add("--");
        args.Add("prlimit");
        args.Add($"--as={Math.Max(64L * 1024 * 1024, policy.MaxMemoryBytes)}");
        if (policy.MaxCpuSeconds > 0)
            args.Add($"--cpu={policy.MaxCpuSeconds}");
        args.Add($"--nproc={Math.Max(1, policy.MaxProcesses)}");
        args.Add("--");
        args.Add(targetExecutable);
        args.AddRange(targetArguments);
        return ("systemd-run", args);
    }

    public static IDisposable? TryAttachWindowsJobObject(Process process, OsSandboxPolicy policy)
    {
        if (!OperatingSystem.IsWindows()) return null;

        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) return null;

        try
        {
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            var flags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

            if (policy.MaxMemoryBytes > 0)
            {
                flags |= JOB_OBJECT_LIMIT_PROCESS_MEMORY | JOB_OBJECT_LIMIT_JOB_MEMORY;
                info.ProcessMemoryLimit = (UIntPtr)policy.MaxMemoryBytes;
                info.JobMemoryLimit = (UIntPtr)policy.MaxMemoryBytes;
            }
            if (policy.MaxCpuSeconds > 0)
            {
                flags |= JOB_OBJECT_LIMIT_PROCESS_TIME;
                // Windows FILETIME 单位为 100 纳秒
                info.BasicLimitInformation.PerProcessUserTimeLimit = policy.MaxCpuSeconds * 10_000_000L;
            }
            if (policy.MaxProcesses > 0)
            {
                flags |= JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
                info.BasicLimitInformation.ActiveProcessLimit = (uint)policy.MaxProcesses;
            }

            info.BasicLimitInformation.LimitFlags = flags;

            var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ptr, (uint)size))
                {
                    CloseHandle(handle);
                    return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            if (!AssignProcessToJobObject(handle, process.Handle))
            {
                CloseHandle(handle);
                return null;
            }

            return new JobObjectHandle(handle);
        }
        catch
        {
            CloseHandle(handle);
            return null;
        }
    }

    public static void ForceKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Best-effort process tree kill failed: {ex.Message}");
        }
    }

    private sealed class JobObjectHandle(IntPtr handle) : IDisposable
    {
        private IntPtr _handle = handle;

        public void Dispose()
        {
            var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (h != IntPtr.Zero) CloseHandle(h);
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_PROCESS_TIME = 0x00000002;
    private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
    private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
    private const uint JOB_OBJECT_LIMIT_JOB_MEMORY = 0x00000200;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int jobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
