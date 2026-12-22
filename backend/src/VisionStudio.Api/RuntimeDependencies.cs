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

/// <summary>
/// Captures the exact runtime dependencies referenced by one Workflow. The resulting ManifestHash is
/// semantic: CapturedAt and display-only timestamps are excluded, so unchanged runtime dependencies
/// produce the same hash across repeated publications.
/// </summary>
public sealed partial class RuntimeDependencyManifestService(
    VisionNodeRegistry registry,
    PluginManager plugins,
    CameraManager cameras,
    DeviceManager devices,
    DeviceProfileStore deviceProfiles,
    RobotManager robots,
    CalibrationAssetStore calibrations,
    HardwareProvenanceService hardwareProvenance,
    WorkflowModuleExpander? moduleExpander = null,
    CameraSynchronizationGroupStore? synchronizationGroups = null,
    DeviceLeaseRegistry? commandGate = null,
    CameraIntrinsicAssetStore? cameraIntrinsicAssets = null,
    AssetStore? assets = null,
    HandEyeCalibrationAssetStore? handEyeAssets = null,
    PlanarHandEyeCalibrationNode? handEyeSolver = null,
    HandEye3DCalibrationAssetStore? handEye3DAssets = null,
    HandEye3DCalibrationNode? handEye3DSolver = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string FingerprintAssembly(Assembly assembly)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(assembly.Location) && File.Exists(assembly.Location))
            {
                using var stream = File.OpenRead(assembly.Location);
                return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
        }
        catch (Exception) when (assembly.IsDynamic || string.IsNullOrWhiteSpace(assembly.Location)) { }
        return "mvid:" + assembly.ManifestModule.ModuleVersionId.ToString("N");
    }

    private static string HashCanonical(object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static void CompareById<T>(
        IReadOnlyList<T> expected,
        IReadOnlyList<T> current,
        Func<T, string> id,
        Func<T, string> fingerprint,
        string kind,
        List<RuntimeDependencyDrift> output)
    {
        var expectedMap = expected.ToDictionary(id, StringComparer.OrdinalIgnoreCase);
        var currentMap = current.ToDictionary(id, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in expectedMap)
        {
            if (!currentMap.TryGetValue(key, out var actual))
            {
                output.Add(new RuntimeDependencyDrift(kind, key, fingerprint(value), null, $"Expected {kind.ToLowerInvariant()} is no longer available."));
                continue;
            }
            var expectedHash = fingerprint(value);
            var actualHash = fingerprint(actual);
            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                output.Add(new RuntimeDependencyDrift(kind, key, expectedHash, actualHash, $"{kind} configuration/binary changed after publication."));
        }
        foreach (var (key, value) in currentMap)
        {
            if (!expectedMap.ContainsKey(key))
                output.Add(new RuntimeDependencyDrift(kind, key, "<not present>", fingerprint(value), $"Current Workflow resolves an unexpected {kind.ToLowerInvariant()} dependency."));
        }
    }

    private static void CompareHardware<T>(
        IReadOnlyList<T> expected,
        IReadOnlyList<T> current,
        Func<T, string> id,
        Func<T, HardwareProvenanceSnapshot?> hardware,
        string kind,
        List<RuntimeDependencyDrift> output)
    {
        var expectedMap = expected.ToDictionary(id, StringComparer.OrdinalIgnoreCase);
        var currentMap = current.ToDictionary(id, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in expectedMap)
        {
            if (!currentMap.TryGetValue(key, out var actual)) continue;
            var expectedHardware = hardware(value);
            var currentHardware = hardware(actual);
            if (expectedHardware is null)
            {
                output.Add(new RuntimeDependencyDrift(kind, key, "<not captured>", currentHardware?.Fingerprint,
                    "Published Job has no hardware provenance for this asset. Re-publish after reviewing hardware identity."));
                continue;
            }
            if (currentHardware is null || !string.Equals(expectedHardware.Fingerprint, currentHardware.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                output.Add(new RuntimeDependencyDrift(kind, key, expectedHardware.Fingerprint, currentHardware?.Fingerprint,
                    "Physical/controller provenance changed after publication."));
            }
        }
    }

    private sealed class ModelAssetRefComparer : IEqualityComparer<(string AssetId, int Version)>
    {
        public bool Equals((string AssetId, int Version) x, (string AssetId, int Version) y)
            => x.Version == y.Version && string.Equals(x.AssetId, y.AssetId, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string AssetId, int Version) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.AssetId), obj.Version);
    }

    private sealed class CalibrationRefComparer : IEqualityComparer<(string AssetId, int Version)>
    {
        public bool Equals((string AssetId, int Version) x, (string AssetId, int Version) y)
            => x.Version == y.Version && string.Equals(x.AssetId, y.AssetId, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string AssetId, int Version) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.AssetId), obj.Version);
    }
}
