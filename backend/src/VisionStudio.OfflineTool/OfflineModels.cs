using System.Text.Json.Serialization;

namespace VisionStudio.OfflineTool;

public sealed record ComponentVersionEntry(
    string Name,
    string Version,
    string? Sha256 = null,
    string? Kind = null);

public sealed record VersionFloorRecord(
    string HighestVersion,
    int HighestDbSchemaVersion,
    DateTimeOffset UpdatedAt,
    string? LastUpgradeId = null);

public sealed record ReleaseManifest(
    int SchemaVersion,
    string Product,
    string Version,
    string TargetRid,
    bool SelfContained,
    DateTimeOffset BuiltAt,
    string Commit,
    string Branch,
    string ApiDllSha256,
    string SbomFile,
    string ChecksumFile,
    string SignatureFile,
    IReadOnlyList<string> RequiredAssets,
    int? MinDbSchemaVersion = null,
    int? TargetDbSchemaVersion = null,
    IReadOnlyList<ComponentVersionEntry>? Components = null);

public sealed record ReleaseSignatureManifest(
    int SchemaVersion,
    string Algorithm,
    string CertificateFile,
    string ContentSha256,
    string SignatureBase64,
    string Thumbprint,
    string Subject,
    DateTimeOffset SignedAt);

public sealed record Sha256VerificationResult(
    bool Valid,
    int VerifiedFiles,
    IReadOnlyList<string> MissingFiles,
    IReadOnlyList<string> MismatchedFiles,
    IReadOnlyList<string> UnlistedFiles);

public sealed record SignatureVerificationResult(
    bool Signed,
    bool Valid,
    bool Trusted,
    string? Algorithm,
    string? Thumbprint,
    string? Subject,
    DateTimeOffset? NotBefore,
    DateTimeOffset? NotAfter,
    string? Error,
    Sha256VerificationResult Checksums);

public sealed record PluginCompatEntry(
    string SourceKind,
    string PluginId,
    string Name,
    string Version,
    string PackageFormat,
    string IsolationMode,
    bool Enabled,
    bool Compatible,
    bool Signed,
    bool PublisherTrusted,
    bool AllowlistOk,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Warnings);

public sealed record PluginCompatReport(
    DateTimeOffset CheckedAt,
    int HostSdkApiVersion,
    int HostManifestSchemaVersion,
    int HostWorkerProtocolVersion,
    int TotalPlugins,
    int CompatibleCount,
    int IncompatibleCount,
    int WarningCount,
    IReadOnlyList<PluginCompatEntry> Plugins);

public sealed record BackupFileEntry(
    string Track,
    string RelativePath,
    long Bytes,
    string Sha256);

public sealed record OfflineBackupManifest(
    int FormatVersion,
    string BackupId,
    DateTimeOffset CreatedAt,
    string? SourceVersion,
    string DataRoot,
    string? InstallDir,
    bool HasDatabase,
    int DatabaseSchemaVersion,
    string? DatabaseIntegrity,
    bool IncludesMedia,
    bool IncludesArtifacts,
    int ConfigFileCount,
    long ConfigTotalBytes,
    int DataFileCount,
    long DataTotalBytes,
    IReadOnlyList<BackupFileEntry> Files);

public sealed record PreflightStepResult(
    string Name,
    bool Passed,
    bool Blocking,
    string Detail);

public sealed record PreflightCheckResult(
    DateTimeOffset CheckedAt,
    bool Passed,
    IReadOnlyList<PreflightStepResult> Steps,
    PluginCompatReport? PluginReport);

public sealed record HealthCheckResult(
    bool Healthy,
    int Attempts,
    int LastStatusCode,
    string? Status,
    bool? Ready,
    bool FrontendOk,
    bool? AuthRejectedAnonymous,
    bool PluginLoadFailureDetected,
    string Detail);

public sealed record OfflineUpgradeReport(
    string UpgradeId,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    string Outcome,
    string? TargetVersion,
    string? PreviousVersion,
    string InstallDir,
    string DataRoot,
    string? BackupDir,
    bool RolledBack,
    bool RollbackSucceeded,
    string? Error,
    PreflightCheckResult? Preflight,
    HealthCheckResult? PostUpgradeHealth,
    HealthCheckResult? PostRollbackHealth);

internal static class OfflineJson
{
    public static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
}
