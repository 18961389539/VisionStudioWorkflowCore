using VisionStudio.Api.Infrastructure;
using VisionStudio.Abstractions;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace VisionStudio.Api;

public sealed class PluginPackageOptions
{
    public bool RequireTrustedSignature { get; set; } = true;
    /// <summary>true = 未在白名单登记插件 id 的包一律拒绝；false = 仅对已有白名单条目的插件生效。</summary>
    public bool RequireAssemblyAllowlist { get; set; }
    public long MaxPackageBytes { get; set; } = 256L * 1024 * 1024;
    public long MaxExpandedBytes { get; set; } = 768L * 1024 * 1024;
    public int MaxEntries { get; set; } = 4096;
}
public sealed record PluginPackageSignatureManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string Algorithm { get; init; } = "RSA-SHA256";
    public string CertificateFile { get; init; } = "publisher.cer";
    public string ContentSha256 { get; init; } = "";
    public string SignatureBase64 { get; init; } = "";
}
/// <summary>
/// 可选的 compatibility.json：把插件声明的 API 区间、工作协议版本与宿主能力写成独立清单，
/// 便于安装前对照（plugin.json 仍是身份与区间的单一事实源，二者不一致即拒绝安装）。
/// </summary>
public sealed class PluginCompatibilityManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string? PluginId { get; init; }
    public int MinimumSdkApiVersion { get; init; }
    public int MaximumSdkApiVersion { get; init; }
    public int? WorkerProtocolVersion { get; init; }
    public IReadOnlyList<string>? HostCapabilities { get; init; }
}
public sealed record TrustedPluginPublisher(
    string Thumbprint,
    string Subject,
    string? DisplayName,
    bool Enabled,
    DateTimeOffset AddedAt,
    DateTimeOffset? NotBefore = null,
    DateTimeOffset? NotAfter = null);
public sealed record PluginPackageMetadata(
    string Id,
    string Name,
    string Version,
    string Vendor,
    string PackageSha256,
    string ContentSha256,
    bool Signed,
    bool SignatureValid,
    bool PublisherTrusted,
    string? PublisherThumbprint,
    string? PublisherSubject,
    DateTimeOffset InstalledAt,
    string SourceFileName,
    string PackageFormat = "vspkg-v1",
    string InstalledBy = "system");
public sealed record PluginPackageVersionInfo(
    string Id,
    string Name,
    string Version,
    string Vendor,
    string PackageSha256,
    string ContentSha256,
    bool Signed,
    bool SignatureValid,
    bool PublisherTrusted,
    string? PublisherThumbprint,
    string? PublisherSubject,
    DateTimeOffset InstalledAt,
    bool Active,
    bool Pending,
    bool RestartRequired,
    string PackageFormat,
    string InstalledBy = "system");
public sealed record PluginPackagePreflightResult(
    bool Valid,
    string? Error,
    string? Id,
    string? Name,
    string? Version,
    string? Vendor,
    string? EntryAssembly,
    string PackageSha256,
    string ContentSha256,
    bool Signed,
    bool SignatureValid,
    bool PublisherTrusted,
    string? PublisherThumbprint,
    string? PublisherSubject,
    IReadOnlyList<string> Warnings,
    bool AssemblyAllowed = true,
    string? AssemblySha256 = null);
public sealed record PluginPackageInstallResult(
    PluginPackageVersionInfo Package,
    bool ActivatedImmediately,
    bool RestartRequired,
    string Message);
public sealed record PluginPackageSelectionResult(
    string Id,
    string ActiveVersion,
    string? PendingVersion,
    bool RestartRequired,
    string Message);
internal sealed record PluginPackagePointerState(
    Dictionary<string, string> Active,
    Dictionary<string, string> Pending)
{
    public static PluginPackagePointerState Empty => new(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
}
