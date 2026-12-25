using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// Worker 侧沙箱策略。它在进程启动参数里由宿主下发，约束三件宿主看得见的事：
/// 路径访问（默认只允许插件包/独立运行目录/共享内存目录）、网络端点（默认拒绝）、
/// 单次执行的输出规模（图像像素/字节、条目数）。
///
/// 注意：AssemblyLoadContext 与独立进程都不是 OS 权限沙箱；插件直接调用 File/Socket 仍受
/// 进程所属 OS 账号权限约束。此策略是"默认拒绝 + 显式放行"的应用层闸门，供宿主与
/// 插件共同使用，不替代容器/AppContainer 等部署层隔离。
/// </summary>
public sealed record PluginSandboxPolicy(
    string RuntimeDirectory,
    IReadOnlyList<string> AllowedRoots,
    bool NetworkDenied,
    IReadOnlyList<string> AllowedHosts,
    long MaxOutputImagePixels = 64_000_000,
    long MaxOutputImageBytes = 512L * 1024 * 1024,
    long MaxOutputJsonBytes = 8L * 1024 * 1024,
    int MaxOutputEntries = 512,
    long MaxAllocatedBytesPerExecution = long.MaxValue)
{
    public static PluginSandboxPolicy Unrestricted { get; } = new(
        string.Empty, [], false, [], long.MaxValue, long.MaxValue, long.MaxValue, int.MaxValue, long.MaxValue);

    public string? ValidateAllocation(long allocatedBytes)
        => allocatedBytes > MaxAllocatedBytesPerExecution
            ? $"Plugin allocated {allocatedBytes} bytes in one execution, above the {MaxAllocatedBytesPerExecution} byte sandbox budget."
            : null;

    public string? ValidatePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Path is required.";
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { return $"Invalid path: {ex.Message}"; }
        if (AllowedRoots.Count == 0) return $"Path '{full}' is denied: no directory is allowlisted for this plugin.";
        foreach (var root in AllowedRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string fullRoot;
            try { fullRoot = Path.GetFullPath(root); }
            catch { continue; }
            var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
            if (full.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;
        }
        return $"Path '{full}' is outside the plugin's allowed directories.";
    }

    public string? ValidateEndpoint(string? endpoint, Uri? uri = null)
    {
        Uri? parsed = uri;
        if (parsed is null && !string.IsNullOrWhiteSpace(endpoint))
        {
            var text = endpoint.Trim();
            if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
            if (!Uri.TryCreate(text, UriKind.Absolute, out parsed))
                return $"Endpoint '{endpoint}' is not a valid URI.";
        }
        if (parsed is null) return "Endpoint is required.";
        var host = parsed.IdnHost;
        if (!NetworkDenied) return null;
        if (AllowedHosts.Any(x => string.Equals(x, host, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(x, parsed.Authority, StringComparison.OrdinalIgnoreCase)))
            return null;
        return $"Network endpoint '{parsed.Host}' is denied by the plugin sandbox policy.";
    }

    public string? ValidateOutputs(PluginWorkerExecutionResult result)
    {
        if (result.Outputs.Count > MaxOutputEntries)
            return $"Plugin returned {result.Outputs.Count} outputs; the sandbox allows {MaxOutputEntries}.";
        if (result.Overlays?.Count > MaxOutputEntries)
            return $"Plugin returned {result.Overlays.Count} overlays; the sandbox allows {MaxOutputEntries}.";

        foreach (var pair in result.Outputs)
        {
            var value = pair.Value ?? throw new InvalidOperationException($"Plugin output '{pair.Key}' is null.");
            if (value.SharedImage is { } image)
            {
                if ((long)image.Rows * image.Cols > MaxOutputImagePixels)
                    return $"Plugin output '{pair.Key}' is {image.Rows}x{image.Cols} ({(long)image.Rows * image.Cols} px), above the {MaxOutputImagePixels} px sandbox budget.";
                if (image.PayloadBytes > MaxOutputImageBytes)
                    return $"Plugin output '{pair.Key}' is {image.PayloadBytes} bytes, above the {MaxOutputImageBytes} byte sandbox budget.";
            }
            if (value.ImagePng is { } png && png.LongLength > MaxOutputImageBytes)
                return $"Plugin output '{pair.Key}' is {png.LongLength} PNG bytes, above the {MaxOutputImageBytes} byte sandbox budget.";
            if (value.Json is { } json && json.GetRawText().Length > MaxOutputJsonBytes)
                return $"Plugin output '{pair.Key}' exceeds the {MaxOutputJsonBytes} byte JSON sandbox budget.";
        }
        if (result.Summary is not null)
        {
            var summaryBytes = result.Summary.Values.Sum(x => (long)x.GetRawText().Length);
            if (summaryBytes > MaxOutputJsonBytes)
                return $"Plugin summary exceeds the {MaxOutputJsonBytes} byte sandbox budget.";
        }
        return null;
    }
}

/// <summary>
/// Worker 进程内的当前策略入口。插件可显式使用 CheckPath/CheckEndpoint 申请宿主放行范围；
/// 未配置时返回 null（旧 Script.Worker 与单元测试保持既有行为）。
/// </summary>
public static class PluginSandbox
{
    private static PluginSandboxPolicy? _current;

    public static PluginSandboxPolicy? Current => Volatile.Read(ref _current);

    public static void Configure(PluginSandboxPolicy policy) => Volatile.Write(ref _current, policy ?? throw new ArgumentNullException(nameof(policy)));

    public static string? CheckPath(string? path) => Current?.ValidatePath(path);

    public static string? CheckEndpoint(string? endpoint, Uri? uri = null) => Current?.ValidateEndpoint(endpoint, uri);

    internal static void Reset() => Volatile.Write(ref _current, null);
}

/// <summary>
/// 插件程序集签名与白名单策略：默认拒绝加载未签名且不在受信任 SHA-256 白名单中的程序集。
/// </summary>
public static class PluginSignaturePolicy
{
    public static string? ValidateAssemblyTrust(
        string assemblyPath,
        bool requireSigned = true,
        IReadOnlySet<string>? allowlistedSha256 = null,
        IReadOnlySet<string>? trustedThumbprints = null)
    {
        if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
            return $"Plugin assembly '{assemblyPath}' does not exist.";

        var bytes = File.ReadAllBytes(assemblyPath);
        var sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        if (allowlistedSha256 is not null && allowlistedSha256.Contains(sha256))
            return null;

        if (!requireSigned)
            return null;

        try
        {
#pragma warning disable SYSLIB0057 // X509Certificate.CreateFromSignedFile used for cross-platform Authenticode signature presence check
            using var cert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(assemblyPath);
            using var cert2 = new System.Security.Cryptography.X509Certificates.X509Certificate2(cert);
#pragma warning restore SYSLIB0057
            if (trustedThumbprints is { Count: > 0 } && !trustedThumbprints.Contains(cert2.Thumbprint))
                return $"Plugin assembly '{Path.GetFileName(assemblyPath)}' signer thumbprint '{cert2.Thumbprint}' is not in the trusted publisher allowlist.";
            return null;
        }
        catch (Exception ex)
        {
            return $"Unsigned or untrusted plugin assembly '{Path.GetFileName(assemblyPath)}' rejected by default policy: {ex.Message}";
        }
    }
}
