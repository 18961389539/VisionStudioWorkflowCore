using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Provenance;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Api;

public sealed record EngineRuntimeDependency(
    string Name,
    string Version,
    string InformationalVersion,
    string BinaryHash);
public sealed record PluginToolRuntimeDependency(string Type, string Version);
public sealed record PluginRuntimeDependency(
    string Id,
    string Name,
    string Version,
    string AssemblyHash,
    int? SdkApiVersion = null,
    string? PackageManifestHash = null,
    IReadOnlyList<PluginToolRuntimeDependency>? Tools = null,
    string? IsolationMode = null,
    int? WorkerProtocolVersion = null,
    int? WorkerPoolSize = null,
    string? WorkerImageTransport = null,
    int? WorkerSharedMemoryThresholdBytes = null);
public sealed record CameraRuntimeDependency(
    string Id,
    string Driver,
    string? Source,
    string ConfigurationHash,
    CameraSettings Settings,
    string? SourceFingerprint = null,
    HardwareProvenanceSnapshot? Hardware = null,
    IReadOnlyList<string>? SynchronizationGroupHashes = null);
public sealed record DeviceRuntimeDependency(
    string Id,
    string Driver,
    string Protocol,
    string Endpoint,
    string ConfigurationHash,
    string? ProfileRevision,
    HardwareProvenanceSnapshot? Hardware = null);
public sealed record RobotRuntimeDependency(
    string Id,
    string Driver,
    string Vendor,
    string Model,
    string BaseFrame,
    string Unit,
    string ConfigurationHash,
    HardwareProvenanceSnapshot? Hardware = null);
public sealed record CalibrationRuntimeDependency(
    string AssetId,
    int Version,
    string SnapshotHash);
public sealed record WorkflowModuleRuntimeDependency(
    string ModuleId,
    int Version,
    string ModuleHash);
/// <summary>
/// 形状模型资产锁定项（P1）：发布时固定 (assetId, version, sha256)，生产运行前逐项校验。
/// 版本永远落成具体数字——模型资产的"最新版"不会在发布后悄悄漂移。
/// </summary>
public sealed record ModelAssetRuntimeDependency(
    string AssetId,
    int Version,
    string Sha256);
public sealed record RuntimeDependencyManifest(
    int SchemaVersion,
    string ManifestHash,
    DateTimeOffset CapturedAt,
    EngineRuntimeDependency Engine,
    IReadOnlyList<PluginRuntimeDependency> Plugins,
    IReadOnlyList<CameraRuntimeDependency> Cameras,
    IReadOnlyList<DeviceRuntimeDependency> Devices,
    IReadOnlyList<RobotRuntimeDependency> Robots,
    IReadOnlyList<CalibrationRuntimeDependency> Calibrations,
    IReadOnlyList<WorkflowModuleRuntimeDependency>? Modules = null,
    IReadOnlyList<ModelAssetRuntimeDependency>? ModelAssets = null);
public sealed record RuntimeDependencyDrift(
    string Kind,
    string Id,
    string Expected,
    string? Actual,
    string Message);
public sealed record RuntimeDependencyValidation(
    bool Compatible,
    string ExpectedManifestHash,
    string CurrentManifestHash,
    IReadOnlyList<RuntimeDependencyDrift> Drifts,
    RuntimeDependencyManifest CurrentManifest);
/// <summary>
/// Asset ids referenced by one workflow, resolved without capturing a full manifest.
/// Used to arbitrate ad-hoc/debug runs against a running Production Runtime.
/// </summary>
public sealed record WorkflowRuntimeReferences(
    IReadOnlyList<string> Cameras,
    IReadOnlyList<string> Devices,
    IReadOnlyList<string> Robots)
{
    public IReadOnlyList<string> Files { get; init; } = [];
    public IReadOnlyList<string> Datasets { get; init; } = [];
}
/// <summary>恢复前设备状态核对结果；不通过时必须禁止自动恢复新周期。</summary>
public sealed record DeviceStateVerification(bool Ok, IReadOnlyList<string> Issues)
{
    public string Summary => Issues.Count == 0 ? "all devices verified" : string.Join("; ", Issues);
}
