using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// Central registry of explicit node contract declarations.
/// </summary>
internal static class NodeContractRegistry
{
    public static IReadOnlyDictionary<string, NodeContractMetadata> Declarations { get; } =
        BuildDeclarations();

    private static Dictionary<string, NodeContractMetadata> BuildDeclarations()
    {
        var map = new Dictionary<string, NodeContractMetadata>(StringComparer.OrdinalIgnoreCase);
        void Add(NodeContractMetadata metadata) => map[metadata.NodeType] = metadata;

        MeasurementNodeContractDeclarations.Register(Add);
        GeneralNodeContractDeclarations.Register(Add);

        return map;
    }
}
