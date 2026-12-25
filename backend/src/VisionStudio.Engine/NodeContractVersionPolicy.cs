using System.Globalization;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// Resolves node contract metadata and compares runtime version compatibility.
/// </summary>
public static class NodeContractVersionPolicy
{
    public const string CurrentRuntimeVersion = VisionStudioVersionInfo.ProductVersion;

    public static NodeCatalogItem Apply(NodeCatalogItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.Contract is not null ? item : item with { Contract = Resolve(item) };
    }

    public static NodeContractMetadata Resolve(NodeCatalogItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Contract is not null) return item.Contract;
        if (NodeContractRegistry.Declarations.TryGetValue(item.Type, out var declared)) return declared;

        var backend = NodeBackendResolver.InferBackend(item.Type);
        var variance = NodeBackendResolver.InferPlatformVariance(item, backend);
        return new NodeContractMetadata(
            NodeType: item.Type,
            SchemaVersion: 1,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: backend,
            PlatformVariance: variance);
    }

    public static int CompareRuntimeVersion(string? left, string? right)
    {
        var a = ParseVersion(left);
        var b = ParseVersion(right);
        var c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        return c != 0 ? c : a.Patch.CompareTo(b.Patch);
    }

    private static (int Major, int Minor, int Patch) ParseVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return (0, 0, 0);
        var clean = version.Trim().TrimStart('v', 'V');
        var dash = clean.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0) clean = clean[..dash];
        var parts = clean.Split('.');
        int Part(int idx) => idx < parts.Length && int.TryParse(parts[idx], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        return (Part(0), Part(1), Part(2));
    }
}
