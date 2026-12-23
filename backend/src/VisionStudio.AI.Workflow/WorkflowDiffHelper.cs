using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;

namespace VisionStudio.AI.Workflow;

public static class WorkflowDiffHelper
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string ComputeHash(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var json = JsonSerializer.Serialize(workflow, JsonOptions);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..16];
    }

    public static (SolutionTopologyDiff TopologyDiff, IReadOnlyList<SolutionParameterDiff> ParameterDiffs) ComputeDiff(
        WorkflowDefinition? before,
        WorkflowDefinition after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (before is null)
        {
            var addedNodes = after.Nodes.Select(n => $"{n.Id}({n.Type})").ToArray();
            var addedEdges = after.Edges.Select(e => $"{e.SourceNodeId}.{e.SourcePort}->{e.TargetNodeId}.{e.TargetPort}").ToArray();
            return (new SolutionTopologyDiff(addedNodes, [], [], addedEdges, []), []);
        }

        var beforeNodes = before.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var afterNodes = after.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        var added = after.Nodes
            .Where(n => !beforeNodes.ContainsKey(n.Id))
            .Select(n => $"{n.Id}({n.Type})")
            .ToArray();
        var removed = before.Nodes
            .Where(n => !afterNodes.ContainsKey(n.Id))
            .Select(n => $"{n.Id}({n.Type})")
            .ToArray();

        var modified = new List<string>();
        var paramDiffs = new List<SolutionParameterDiff>();
        foreach (var afterNode in after.Nodes)
        {
            if (!beforeNodes.TryGetValue(afterNode.Id, out var beforeNode)) continue;
            if (!string.Equals(beforeNode.Type, afterNode.Type, StringComparison.OrdinalIgnoreCase))
            {
                modified.Add($"{afterNode.Id}: {beforeNode.Type}->{afterNode.Type}");
            }

            var beforeParams = beforeNode.Parameters ?? new Dictionary<string, JsonElement>();
            var afterParams = afterNode.Parameters ?? new Dictionary<string, JsonElement>();
            var allKeys = beforeParams.Keys
                .Union(afterParams.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase);

            var nodeParamChanged = false;
            foreach (var key in allKeys)
            {
                beforeParams.TryGetValue(key, out var oldElem);
                afterParams.TryGetValue(key, out var newElem);
                var oldStr = oldElem.ValueKind == JsonValueKind.Undefined ? null : oldElem.GetRawText();
                var newStr = newElem.ValueKind == JsonValueKind.Undefined ? null : newElem.GetRawText();
                if (!string.Equals(oldStr, newStr, StringComparison.Ordinal))
                {
                    nodeParamChanged = true;
                    paramDiffs.Add(new SolutionParameterDiff(afterNode.Id, key, oldStr, newStr));
                }
            }

            if (nodeParamChanged && !modified.Contains(afterNode.Id))
                modified.Add(afterNode.Id);
        }

        var beforeEdges = before.Edges
            .Select(e => $"{e.SourceNodeId}.{e.SourcePort}->{e.TargetNodeId}.{e.TargetPort}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var afterEdges = after.Edges
            .Select(e => $"{e.SourceNodeId}.{e.SourcePort}->{e.TargetNodeId}.{e.TargetPort}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var addedE = afterEdges.Except(beforeEdges, StringComparer.OrdinalIgnoreCase).ToArray();
        var removedE = beforeEdges.Except(afterEdges, StringComparer.OrdinalIgnoreCase).ToArray();

        return (new SolutionTopologyDiff(added, removed, modified, addedE, removedE), paramDiffs);
    }
}
