using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace VisionStudio.Abstractions;

public sealed record DeploymentDirectoryProbe(
    string Name,
    string Path,
    bool RequireWrite,
    bool Required = true);

public static class DeploymentEnvironmentProbes
{
    private static readonly TimeSpan ExternalProbeTimeout = TimeSpan.FromMilliseconds(2500);

    public static DeploymentCheckItem CheckDotNetRuntime(int minimumMajorVersion = 10)
    {
        var version = Environment.Version;
        var framework = RuntimeInformation.FrameworkDescription;
        var arch = RuntimeInformation.ProcessArchitecture.ToString();
        var rid = RuntimeInformation.RuntimeIdentifier;
        var ok = version.Major >= minimumMajorVersion;

        return new DeploymentCheckItem(
            Id: "dotnet-runtime",
            Name: ".NET Runtime",
            Category: "Runtime",
            Status: ok ? DeploymentCheckStatus.Pass : DeploymentCheckStatus.Fail,
            Blocking: true,
            Summary: ok
                ? $"{framework} ({arch})"
                : $"Unsupported .NET runtime {framework}; requires .NET {minimumMajorVersion}.0+.",
            Detail: $"Version={version}, RID={rid}, OS={RuntimeInformation.OSDescription}",
            Remediation: ok ? null : $"Install .NET {minimumMajorVersion}.0 Runtime / ASP.NET Core Runtime ({arch}).",
            Metrics: new Dictionary<string, string>
            {
                ["framework"] = framework,
                ["version"] = version.ToString(),
                ["architecture"] = arch,
                ["rid"] = rid
            });
    }

    public static DeploymentCheckItem CheckGpuAndCuda()
    {
        var metrics = new Dictionary<string, string>();
        var nvidiaSmi = RunProcess("nvidia-smi", "--query-gpu=name,driver_version,memory.total --format=csv,noheader,nounits", ExternalProbeTimeout);
        var hasNvidia = nvidiaSmi.Success && !string.IsNullOrWhiteSpace(nvidiaSmi.StdOut);

        var cudaDll = FindCudaLibrary();
        var directMlDll = OperatingSystem.IsWindows() && FindWindowsSystemOrPathFile("DirectML.dll") is not null;

        if (hasNvidia)
        {
            var lines = nvidiaSmi.StdOut
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            metrics["gpuCount"] = lines.Length.ToString(CultureInfo.InvariantCulture);
            metrics["gpus"] = string.Join("; ", lines);
        }
        if (cudaDll is not null) metrics["cudaLibrary"] = cudaDll;
        metrics["directMlAvailable"] = directMlDll ? "true" : "false";

        if (hasNvidia && cudaDll is not null)
        {
            return new DeploymentCheckItem(
                Id: "gpu-cuda",
                Name: "GPU & CUDA",
                Category: "Hardware",
                Status: DeploymentCheckStatus.Pass,
                Blocking: false,
                Summary: $"NVIDIA GPU and CUDA detected ({metrics["gpuCount"]} GPU).",
                Detail: $"GPUs: {metrics["gpus"]}; CUDA={cudaDll}; DirectML={directMlDll}",
                Metrics: metrics);
        }

        if (hasNvidia)
        {
            return new DeploymentCheckItem(
                Id: "gpu-cuda",
                Name: "GPU & CUDA",
                Category: "Hardware",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: "NVIDIA GPU detected, but CUDA runtime library was not found.",
                Detail: $"GPUs: {metrics.GetValueOrDefault("gpus")}; DirectML={directMlDll}",
                Remediation: "Install CUDA 12.x / cuDNN runtime if using ONNX CUDA execution provider, or use DirectML/CPU.",
                Metrics: metrics);
        }

        if (directMlDll)
        {
            return new DeploymentCheckItem(
                Id: "gpu-cuda",
                Name: "GPU & CUDA",
                Category: "Hardware",
                Status: DeploymentCheckStatus.Pass,
                Blocking: false,
                Summary: "DirectML GPU acceleration available (no NVIDIA CUDA GPU).",
                Detail: "ONNX Runtime can use DirectML on Windows; CUDA provider will fall back.",
                Metrics: metrics);
        }

        return new DeploymentCheckItem(
            Id: "gpu-cuda",
            Name: "GPU & CUDA",
            Category: "Hardware",
            Status: DeploymentCheckStatus.Warn,
            Blocking: false,
            Summary: "No GPU/CUDA acceleration detected; AI inference will run on CPU.",
            Detail: nvidiaSmi.Error ?? "nvidia-smi unavailable and no CUDA/DirectML library found.",
            Remediation: "For GPU inference, install NVIDIA GPU driver + CUDA runtime (or DirectML on Windows).",
            Metrics: metrics);
    }

    public static DeploymentCheckItem CheckPorts(IReadOnlyList<int> ports, bool selfListeningMode = false)
    {
        if (ports.Count == 0)
        {
            return new DeploymentCheckItem(
                Id: "port-availability",
                Name: "Port Availability",
                Category: "Network",
                Status: DeploymentCheckStatus.Skip,
                Blocking: false,
                Summary: "No listening ports configured to check.");
        }

        try
        {
            var activePorts = IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Select(ep => ep.Port)
                .ToHashSet();

            var inUse = ports.Where(activePorts.Contains).Distinct().OrderBy(p => p).ToArray();
            var free = ports.Where(p => !activePorts.Contains(p)).Distinct().OrderBy(p => p).ToArray();

            var metrics = new Dictionary<string, string>
            {
                ["checkedPorts"] = string.Join(",", ports.Distinct().OrderBy(p => p)),
                ["activePorts"] = string.Join(",", inUse),
                ["freePorts"] = string.Join(",", free)
            };

            if (selfListeningMode)
            {
                return new DeploymentCheckItem(
                    Id: "port-availability",
                    Name: "Port Availability",
                    Category: "Network",
                    Status: DeploymentCheckStatus.Pass,
                    Blocking: false,
                    Summary: inUse.Length > 0
                        ? $"Host listening on port(s): {string.Join(", ", inUse)}."
                        : $"Configured port(s) checked: {string.Join(", ", ports)}.",
                    Detail: "Checked against active TCP listeners on the host.",
                    Metrics: metrics);
            }

            if (inUse.Length > 0)
            {
                return new DeploymentCheckItem(
                    Id: "port-availability",
                    Name: "Port Availability",
                    Category: "Network",
                    Status: DeploymentCheckStatus.Fail,
                    Blocking: true,
                    Summary: $"Port conflict detected on port(s): {string.Join(", ", inUse)}.",
                    Detail: $"Already in use: {string.Join(", ", inUse)}; Free: {(free.Length > 0 ? string.Join(", ", free) : "none")}",
                    Remediation: "Stop the conflicting service or configure a different port via ASPNETCORE_URLS / Kestrel:Endpoints.",
                    Metrics: metrics);
            }

            return new DeploymentCheckItem(
                Id: "port-availability",
                Name: "Port Availability",
                Category: "Network",
                Status: DeploymentCheckStatus.Pass,
                Blocking: true,
                Summary: $"All target port(s) are available: {string.Join(", ", free)}.",
                Metrics: metrics);
        }
        catch (Exception ex)
        {
            return new DeploymentCheckItem(
                Id: "port-availability",
                Name: "Port Availability",
                Category: "Network",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: $"Unable to inspect TCP listeners: {ex.Message}");
        }
    }

    public static DeploymentCheckItem CheckFolderPermissions(IEnumerable<DeploymentDirectoryProbe> directories)
    {
        var issues = new List<string>();
        var warnings = new List<string>();
        var checkedList = new List<string>();

        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir.Path)) continue;
            var fullPath = Path.GetFullPath(dir.Path);
            try
            {
                if (!dir.RequireWrite)
                {
                    if (!Directory.Exists(fullPath))
                    {
                        var msg = $"{dir.Name} ({fullPath}): directory does not exist";
                        if (dir.Required) issues.Add(msg); else warnings.Add(msg);
                        continue;
                    }
                    _ = Directory.EnumerateFileSystemEntries(fullPath).Take(1).ToArray();
                    checkedList.Add($"{dir.Name}:R");
                }
                else
                {
                    Directory.CreateDirectory(fullPath);
                    var probeFile = Path.Combine(fullPath, $".vs-preflight-{Guid.NewGuid():N}.tmp");
                    File.WriteAllText(probeFile, "ok");
                    var content = File.ReadAllText(probeFile);
                    File.Delete(probeFile);
                    if (!string.Equals(content, "ok", StringComparison.Ordinal))
                        throw new IOException("Read-back verification mismatch.");
                    checkedList.Add($"{dir.Name}:RW");
                }
            }
            catch (Exception ex)
            {
                var msg = $"{dir.Name} ({fullPath}): {ex.Message}";
                if (dir.Required) issues.Add(msg); else warnings.Add(msg);
            }
        }

        if (issues.Count > 0)
        {
            return new DeploymentCheckItem(
                Id: "folder-permissions",
                Name: "Folder Permissions",
                Category: "Storage",
                Status: DeploymentCheckStatus.Fail,
                Blocking: true,
                Summary: $"{issues.Count} required folder permission check(s) failed.",
                Detail: string.Join("; ", issues.Concat(warnings)),
                Remediation: "Grant read/write/delete permissions to the VisionStudio service account on DataRoot, MediaRoot, Logs, and Temp.");
        }

        if (warnings.Count > 0)
        {
            return new DeploymentCheckItem(
                Id: "folder-permissions",
                Name: "Folder Permissions",
                Category: "Storage",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: $"{warnings.Count} optional folder check(s) reported warnings.",
                Detail: string.Join("; ", warnings),
                Remediation: "Verify optional directory permissions if plugins or custom paths are used.");
        }

        return new DeploymentCheckItem(
            Id: "folder-permissions",
            Name: "Folder Permissions",
            Category: "Storage",
            Status: DeploymentCheckStatus.Pass,
            Blocking: true,
            Summary: $"Verified permissions for {checkedList.Count} directory path(s).",
            Detail: string.Join(", ", checkedList));
    }

    public static DeploymentCheckItem CheckDiskSpace(
        IEnumerable<(string Name, string Path)> paths,
        long warnBelowMb = 2048,
        long failBelowMb = 512)
    {
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var details = new List<string>();
        var failed = new List<string>();
        var warned = new List<string>();
        var metrics = new Dictionary<string, string>();

        foreach (var (name, path) in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root) || !seenRoots.Add(root)) continue;

            try
            {
                var drive = new DriveInfo(root);
                var freeMb = drive.AvailableFreeSpace / (1024L * 1024L);
                var totalGb = Math.Round(drive.TotalSize / (1024.0 * 1024.0 * 1024.0), 1);
                var freeGb = Math.Round(drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0), 1);
                details.Add($"{name} [{root}]: {freeGb:0.0} GiB free / {totalGb:0.0} GiB");
                metrics[root] = $"{freeMb} MiB";

                if (freeMb < failBelowMb)
                    failed.Add($"{root} ({freeMb} MiB < {failBelowMb} MiB)");
                else if (freeMb < warnBelowMb)
                    warned.Add($"{root} ({freeMb} MiB < {warnBelowMb} MiB)");
            }
            catch (Exception ex)
            {
                warned.Add($"{root} (unreadable: {ex.Message})");
            }
        }

        if (failed.Count > 0)
        {
            return new DeploymentCheckItem(
                Id: "disk-space",
                Name: "Disk Space",
                Category: "Storage",
                Status: DeploymentCheckStatus.Fail,
                Blocking: true,
                Summary: $"Insufficient disk space on: {string.Join(", ", failed)}.",
                Detail: string.Join("; ", details),
                Remediation: $"Free up disk space so at least {failBelowMb} MiB (recommended >= {warnBelowMb} MiB) is available.",
                Metrics: metrics);
        }

        if (warned.Count > 0)
        {
            return new DeploymentCheckItem(
                Id: "disk-space",
                Name: "Disk Space",
                Category: "Storage",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: $"Low disk space warning on: {string.Join(", ", warned)}.",
                Detail: string.Join("; ", details),
                Remediation: $"Ensure at least {warnBelowMb} MiB free space for logs, backups, and media capture.",
                Metrics: metrics);
        }

        return new DeploymentCheckItem(
            Id: "disk-space",
            Name: "Disk Space",
            Category: "Storage",
            Status: DeploymentCheckStatus.Pass,
            Blocking: true,
            Summary: details.Count > 0 ? string.Join("; ", details) : "Disk space sufficient.",
            Metrics: metrics);
    }

    public static string? FindPdfBrowser()
    {
        var configured = Environment.GetEnvironmentVariable("VISIONSTUDIO_PDF_BROWSER");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;

        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(programFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"));
            candidates.Add(Path.Combine(programFiles, "Microsoft", "Edge", "Application", "msedge.exe"));
            candidates.Add(Path.Combine(localAppData, "Microsoft", "Edge", "Application", "msedge.exe"));
            candidates.Add(Path.Combine(programFiles, "Google", "Chrome", "Application", "chrome.exe"));
            candidates.Add(Path.Combine(programFilesX86, "Google", "Chrome", "Application", "chrome.exe"));
        }
        else
        {
            candidates.Add("/usr/bin/microsoft-edge");
            candidates.Add("/usr/bin/google-chrome");
            candidates.Add("/usr/bin/chromium");
            candidates.Add("/usr/bin/chromium-browser");
            candidates.Add("/snap/bin/chromium");
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public static DeploymentCheckItem CheckPdfBrowser(bool probeVersion = false)
    {
        var browser = FindPdfBrowser();
        if (browser is null)
        {
            return new DeploymentCheckItem(
                Id: "pdf-browser",
                Name: "Browser PDF Export",
                Category: "Export",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: "No Edge/Chrome headless browser found; PDF export endpoints will return HTTP 501.",
                Detail: "MetrologyPdfExporter and AcceptanceReportService require Microsoft Edge or Google Chrome for headless PDF printing.",
                Remediation: "Install Microsoft Edge or Google Chrome, or set VISIONSTUDIO_PDF_BROWSER to the browser executable path. HTML/Excel exports remain available.");
        }

        string? version = null;
        if (probeVersion)
        {
            var res = RunProcess(browser, "--version", ExternalProbeTimeout);
            if (res.Success && !string.IsNullOrWhiteSpace(res.StdOut))
                version = res.StdOut.Trim();
        }

        return new DeploymentCheckItem(
            Id: "pdf-browser",
            Name: "Browser PDF Export",
            Category: "Export",
            Status: DeploymentCheckStatus.Pass,
            Blocking: false,
            Summary: version is not null ? $"Headless PDF browser ready ({version})." : $"Headless PDF browser found: {Path.GetFileName(browser)}.",
            Detail: $"Executable: {browser}",
            Metrics: new Dictionary<string, string>
            {
                ["browserPath"] = browser,
                ["version"] = version ?? "not-probed"
            });
    }

    public static DeploymentCheckItem CheckClockSync(string? ntpServer = null)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var tz = TimeZoneInfo.Local;
        var metrics = new Dictionary<string, string>
        {
            ["utcNow"] = nowUtc.ToString("O", CultureInfo.InvariantCulture),
            ["timeZone"] = tz.Id,
            ["utcOffset"] = tz.GetUtcOffset(nowUtc).ToString()
        };

        if (nowUtc.Year < 2025)
        {
            return new DeploymentCheckItem(
                Id: "clock-sync",
                Name: "Clock Synchronization",
                Category: "System",
                Status: DeploymentCheckStatus.Fail,
                Blocking: true,
                Summary: $"System clock appears invalid ({nowUtc:yyyy-MM-dd HH:mm:ss} UTC).",
                Detail: "An incorrect system clock breaks TLS certificates, license validation, and audit timestamps.",
                Remediation: "Synchronize system time via NTP or BIOS/OS clock settings.",
                Metrics: metrics);
        }

        if (!string.IsNullOrWhiteSpace(ntpServer))
        {
            var ntpResult = QuerySntpOffsetMs(ntpServer.Trim(), ExternalProbeTimeout);
            if (ntpResult.Success)
            {
                var absOffset = Math.Abs(ntpResult.OffsetMs);
                metrics["ntpServer"] = ntpServer.Trim();
                metrics["offsetMs"] = Math.Round(ntpResult.OffsetMs, 1).ToString(CultureInfo.InvariantCulture);

                if (absOffset > 60_000)
                {
                    return new DeploymentCheckItem(
                        Id: "clock-sync",
                        Name: "Clock Synchronization",
                        Category: "System",
                        Status: DeploymentCheckStatus.Fail,
                        Blocking: true,
                        Summary: $"Clock drift vs {ntpServer} is {ntpResult.OffsetMs:0.0} ms (> 60s).",
                        Remediation: "Re-sync host clock with NTP server immediately.",
                        Metrics: metrics);
                }

                if (absOffset > 5_000)
                {
                    return new DeploymentCheckItem(
                        Id: "clock-sync",
                        Name: "Clock Synchronization",
                        Category: "System",
                        Status: DeploymentCheckStatus.Warn,
                        Blocking: false,
                        Summary: $"Clock drift vs {ntpServer} is {ntpResult.OffsetMs:0.0} ms (> 5s).",
                        Remediation: "Verify NTP service is actively synchronizing.",
                        Metrics: metrics);
                }

                return new DeploymentCheckItem(
                    Id: "clock-sync",
                    Name: "Clock Synchronization",
                    Category: "System",
                    Status: DeploymentCheckStatus.Pass,
                    Blocking: false,
                    Summary: $"Clock synchronized with {ntpServer} (offset {ntpResult.OffsetMs:+0.0;-0.0;0.0} ms).",
                    Metrics: metrics);
            }
            metrics["ntpProbeError"] = ntpResult.Error ?? "unknown";
        }

        if (OperatingSystem.IsWindows())
        {
            var w32 = RunProcess("w32tm", "/query /status", ExternalProbeTimeout);
            if (w32.Success && !string.IsNullOrWhiteSpace(w32.StdOut))
            {
                var synced = !w32.StdOut.Contains("Local CMOS Clock", StringComparison.OrdinalIgnoreCase) &&
                             !w32.StdOut.Contains("Free-running", StringComparison.OrdinalIgnoreCase);
                return new DeploymentCheckItem(
                    Id: "clock-sync",
                    Name: "Clock Synchronization",
                    Category: "System",
                    Status: synced ? DeploymentCheckStatus.Pass : DeploymentCheckStatus.Warn,
                    Blocking: false,
                    Summary: synced
                        ? $"System clock active ({nowUtc:yyyy-MM-dd HH:mm:ss} UTC, {tz.Id})."
                        : "Windows Time service is using local CMOS / free-running clock (not NTP-synced).",
                    Detail: CollapseWhitespace(w32.StdOut, 300),
                    Remediation: synced ? null : "Configure w32tm / NTP peer for accurate audit and PTP timestamps.",
                    Metrics: metrics);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var timedate = RunProcess("timedatectl", "show -p NTPSynchronized --value", ExternalProbeTimeout);
            if (timedate.Success)
            {
                var synced = timedate.StdOut.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase);
                return new DeploymentCheckItem(
                    Id: "clock-sync",
                    Name: "Clock Synchronization",
                    Category: "System",
                    Status: synced ? DeploymentCheckStatus.Pass : DeploymentCheckStatus.Warn,
                    Blocking: false,
                    Summary: synced
                        ? $"NTP synchronized ({nowUtc:yyyy-MM-dd HH:mm:ss} UTC)."
                        : "NTP synchronization is not active (timedatectl NTPSynchronized=no).",
                    Remediation: synced ? null : "Enable systemd-timesyncd or chrony.",
                    Metrics: metrics);
            }
        }

        return new DeploymentCheckItem(
            Id: "clock-sync",
            Name: "Clock Synchronization",
            Category: "System",
            Status: DeploymentCheckStatus.Pass,
            Blocking: false,
            Summary: $"System UTC clock valid ({nowUtc:yyyy-MM-dd HH:mm:ss} UTC, {tz.Id}).",
            Detail: "OS time-sync service status could not be queried; UTC clock sanity passed.",
            Metrics: metrics);
    }

    public static IReadOnlyList<int> ParseUrlsToPorts(IEnumerable<string?> urls)
    {
        var ports = new HashSet<int>();
        foreach (var raw in urls)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var normalized = part
                    .Replace("://*:", "://localhost:", StringComparison.Ordinal)
                    .Replace("://+:", "://localhost:", StringComparison.Ordinal)
                    .Replace("://[::]:", "://localhost:", StringComparison.Ordinal);
                if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && uri.Port > 0)
                    ports.Add(uri.Port);
            }
        }
        return ports.OrderBy(p => p).ToArray();
    }

    private static string? FindCudaLibrary()
    {
        if (OperatingSystem.IsWindows())
        {
            var nv = FindWindowsSystemOrPathFile("nvcuda.dll");
            if (nv is not null) return nv;

            var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var dir in pathDirs)
            {
                if (!Directory.Exists(dir)) continue;
                var match = Directory.EnumerateFiles(dir, "cudart64_*.dll", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (match is not null) return match;
            }
            return null;
        }

        var linuxCandidates = new[]
        {
            "/usr/lib/x86_64-linux-gnu/libcuda.so.1",
            "/usr/lib/x86_64-linux-gnu/libcuda.so",
            "/usr/local/cuda/lib64/libcudart.so"
        };
        return linuxCandidates.FirstOrDefault(File.Exists);
    }

    private static string? FindWindowsSystemOrPathFile(string fileName)
    {
        var sys = Path.Combine(Environment.SystemDirectory, fileName);
        if (File.Exists(sys)) return sys;
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var dir in pathDirs)
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static (bool Success, double OffsetMs, string? Error) QuerySntpOffsetMs(string server, TimeSpan timeout)
    {
        try
        {
            var ntpData = new byte[48];
            ntpData[0] = 0x1B; // LI=0, VN=3, Mode=3 (Client)

            using var udp = new UdpClient();
            udp.Client.SendTimeout = (int)timeout.TotalMilliseconds;
            udp.Client.ReceiveTimeout = (int)timeout.TotalMilliseconds;
            udp.Connect(server, 123);
            var t1 = DateTimeOffset.UtcNow;
            udp.Send(ntpData, ntpData.Length);
            IPEndPoint? remote = null;
            var resp = udp.Receive(ref remote);
            var t4 = DateTimeOffset.UtcNow;
            if (resp.Length < 48) return (false, 0, "Short NTP response.");

            ulong intPart = ((ulong)resp[40] << 24) | ((ulong)resp[41] << 16) | ((ulong)resp[42] << 8) | resp[43];
            ulong fracPart = ((ulong)resp[44] << 24) | ((ulong)resp[45] << 16) | ((ulong)resp[46] << 8) | resp[47];
            var ms = (intPart * 1000.0) + ((fracPart * 1000.0) / 0x100000000L);
            var ntpEpoch = new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var serverTime = ntpEpoch.AddMilliseconds(ms);
            var localMid = t1 + TimeSpan.FromTicks((t4 - t1).Ticks / 2);
            return (true, (serverTime - localMid).TotalMilliseconds, null);
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
    }

    private static (bool Success, string StdOut, string? Error) RunProcess(string fileName, string arguments, TimeSpan timeout)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return (false, string.Empty, $"Failed to start {fileName}");
            if (!proc.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    // 忽略原因：超时进程可能在调用 Kill 前已自行退出或无权限终止子进程；
                    // 记录 TraceWarning 日志，允许继续执行且不重试，随后返回超时失败结果（降级状态）。
                    System.Diagnostics.Trace.TraceWarning($"Best-effort process kill failed for '{fileName}': {ex.Message}");
                }
                return (false, string.Empty, $"{fileName} timed out.");
            }
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            return proc.ExitCode == 0
                ? (true, stdout, null)
                : (false, stdout, string.IsNullOrWhiteSpace(stderr) ? $"Exit code {proc.ExitCode}" : stderr.Trim());
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }

    private static string CollapseWhitespace(string value, int maxLength)
    {
        var collapsed = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= maxLength ? collapsed : collapsed[..maxLength] + "...";
    }
}
