using System.Runtime.CompilerServices;

namespace VisionStudio.Engine.Runtime;

internal sealed record PortNameIndex(
    IReadOnlyDictionary<string, PortDescriptor> Inputs,
    IReadOnlyDictionary<string, PortDescriptor> Outputs);

/// <summary>
/// Caches catalog port name lookups and evaluates port data type compatibility.
/// </summary>
public sealed class NodePortCompatibility
{
    private readonly ConditionalWeakTable<NodeCatalogItem, PortNameIndex> _portIndex = new();

    internal PortNameIndex Ports(NodeCatalogItem catalog)
        => _portIndex.GetValue(catalog, static item => new PortNameIndex(
            BuildPortIndex(item.Inputs),
            BuildPortIndex(item.Outputs)));

    internal static Dictionary<string, PortDescriptor> BuildPortIndex(IReadOnlyList<PortDescriptor> ports)
    {
        var index = new Dictionary<string, PortDescriptor>(ports.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < ports.Count; i++)
        {
            var port = ports[i];
            index[port.Name] = port;
        }
        return index;
    }

    public static bool AreCompatible(VisionDataType source, VisionDataType target)
    {
        if (source == VisionDataType.Control || target == VisionDataType.Control)
            return source == target;
        return source == target || source == VisionDataType.Any || target == VisionDataType.Any ||
            (source == VisionDataType.Integer && target == VisionDataType.Double);
    }
}
