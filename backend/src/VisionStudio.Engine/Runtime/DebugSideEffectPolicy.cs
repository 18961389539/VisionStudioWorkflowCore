namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Node-debug execution policy for nodes with external side effects (PLC writes, robot commands).
///
/// RunNode / RunFromNode / Breakpoints execute predecessors for real ("warmup"), so a node whose
/// catalog declares external actions must not be executed implicitly by a debug run unless the
/// caller explicitly approves it through VisionRunOptions.AllowSideEffects, or runs the node in
/// debug Dry-Run mode. The explicitly selected target node itself is always allowed - executing it
/// is a deliberate operator action.
///
/// Conditional branches (If / IfBoolean / Switch / Try success/error) are NOT blocked statically at
/// preflight: instead, VisionNodeRuntime checks approval right before executing a conditional node,
/// so an untaken branch with a side-effect node never blocks debugging of the taken branch.
/// </summary>
public static class DebugSideEffectPolicy
{
    public static IReadOnlyList<NodeDefinition> FindImplicitSideEffectNodes(
        WorkflowDefinition workflow,
        IReadOnlyList<string> orderedNodeIds,
        DebugRunMode mode,
        string? targetNodeId,
        Func<NodeDefinition, bool> requiresSideEffectApproval)
        => FindImplicitSideEffectNodes(workflow, orderedNodeIds, mode, targetNodeId, requiresSideEffectApproval, isDryRun: null, conditionalNodeIds: null);

    public static IReadOnlyList<NodeDefinition> FindImplicitSideEffectNodes(
        WorkflowDefinition workflow,
        IReadOnlyList<string> orderedNodeIds,
        DebugRunMode mode,
        string? targetNodeId,
        Func<NodeDefinition, bool> requiresSideEffectApproval,
        Func<NodeDefinition, bool>? isDryRun,
        IReadOnlySet<string>? conditionalNodeIds)
    {
        if (mode == DebugRunMode.Full) return [];

        var targetIndex = mode is DebugRunMode.RunNode or DebugRunMode.RunFromNode
            ? IndexOf(orderedNodeIds, targetNodeId)
            : int.MaxValue;

        var risks = new List<NodeDefinition>();
        foreach (var node in workflow.Nodes)
        {
            if (!requiresSideEffectApproval(node)) continue;
            if (isDryRun?.Invoke(node) == true) continue;
            if (conditionalNodeIds?.Contains(node.Id) == true) continue;

            var implicitExecution = mode switch
            {
                DebugRunMode.RunNode or DebugRunMode.RunFromNode =>
                    !string.Equals(node.Id, targetNodeId, StringComparison.OrdinalIgnoreCase) &&
                    IsOrderedBefore(orderedNodeIds, node.Id, targetIndex),
                DebugRunMode.Breakpoints => true,
                _ => false
            };
            if (implicitExecution) risks.Add(node);
        }
        return risks;
    }

    public static bool IsDryRunSelected(NodeDefinition node, VisionRunOptions? options)
    {
        if (options is null || options.Mode == DebugRunMode.Full) return false;
        if (options.DryRunSideEffects) return true;
        if (options.DryRunNodeIds is { Count: > 0 } ids &&
            ids.Any(id => string.Equals(id, node.Id, StringComparison.OrdinalIgnoreCase)))
            return true;
        return node.GetBool("__dryRun", false);
    }

    public static HashSet<string> CollectConditionalBranchNodeIds(IReadOnlyList<StructuredControlRegion> regions)
    {
        var conditional = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var region in regions)
        {
            if (region.Kind is not ("If" or "IfBoolean" or "Switch" or "Try")) continue;
            foreach (var (branchName, nodeIds) in region.BranchNodeIds)
            {
                if (region.Kind.Equals("Try", StringComparison.OrdinalIgnoreCase) &&
                    branchName.Equals("body", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var nodeId in nodeIds)
                    conditional.Add(nodeId);
            }
        }
        return conditional;
    }

    private static bool IsOrderedBefore(IReadOnlyList<string> orderedNodeIds, string nodeId, int targetIndex)
    {
        var index = IndexOf(orderedNodeIds, nodeId);
        return index < 0 || targetIndex < 0 || index < targetIndex;
    }

    private static int IndexOf(IReadOnlyList<string> orderedNodeIds, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return -1;
        for (var i = 0; i < orderedNodeIds.Count; i++)
            if (orderedNodeIds[i].Equals(nodeId, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
