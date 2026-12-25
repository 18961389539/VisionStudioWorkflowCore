namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Resolves incoming data edges into concrete node input values and validates bindings.
/// </summary>
public sealed class NodeInputResolver(NodePortCompatibility portCompatibility)
{
    public IReadOnlyDictionary<string, VisionValue> ResolveInputs(
        VisionWorkflowData data,
        NodeDefinition node,
        VisionNodeRegistry registry)
        => ResolveInputs(node, data.IncomingDataEdges(node.Id), data.OutputsByNode, registry);

    public Dictionary<string, VisionValue> ResolveInputs(
        NodeDefinition node,
        IReadOnlyList<EdgeDefinition> incomingDataEdges,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, VisionValue>> outputsByNode,
        VisionNodeRegistry registry)
    {
        var result = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase);
        var targetCatalog = registry.Require(node.Type).Catalog;
        var ports = portCompatibility.Ports(targetCatalog).Inputs;

        foreach (var edge in incomingDataEdges)
        {
            if (!ports.TryGetValue(edge.TargetPort, out var expected))
                throw new InvalidOperationException($"Input port '{edge.TargetPort}' does not exist on node type '{node.Type}'.");

            if (!outputsByNode.TryGetValue(edge.SourceNodeId, out var sourceOutputs))
            {
                // 回边（loop condition）在首轮尚未执行：可选输入按"未接线"处理，
                // 必填输入仍然报错，避免把真正的接线错误吞掉。
                if (!expected.IsRequired(node, targetCatalog)) continue;
                throw new InvalidOperationException($"Source node '{edge.SourceNodeId}' has not executed.");
            }
            if (!sourceOutputs.TryGetValue(edge.SourcePort, out var value))
            {
                if (!expected.IsRequired(node, targetCatalog)) continue;
                throw new InvalidOperationException($"Output '{edge.SourcePort}' does not exist on '{edge.SourceNodeId}'.");
            }

            if (!NodePortCompatibility.AreCompatible(value.Type, expected.DataType))
                throw new InvalidOperationException($"Runtime type mismatch on {edge.SourceNodeId}.{edge.SourcePort} -> {node.Id}.{edge.TargetPort}: {value.Type} -> {expected.DataType}.");

            if (!result.TryAdd(expected.Name, value))
                throw new InvalidOperationException($"Input '{node.Id}.{expected.Name}' has multiple data sources. One source per data input is required.");
        }

        NodeParameterValidator.ValidateInputs(node, targetCatalog, ports, result);
        return result;
    }
}
