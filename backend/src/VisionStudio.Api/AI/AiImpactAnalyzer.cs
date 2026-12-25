using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.AI;

/// <summary>
/// 分析工作流变更的结构化参数差异与影响范围：
/// - 逐节点、逐参数输出结构化变更清单；
/// - 基于工作流有向边（Edges）BFS 推导下游受影响节点；
/// - 识别是否触及生产运行、标定、数据删除或判定阈值，决定是否要求二人审批。
/// </summary>
public static class AiImpactAnalyzer
{
    private static readonly string[] ThresholdKeywords =
    [
        "threshold", "tolerance", "contrast", "score", "minarea", "maxarea",
        "minradius", "maxradius", "outlier", "limit", "ok", "ng", "judge"
    ];

    public static (IReadOnlyList<AiStructuredParameterChange> Changes, AiPlanImpactScope ImpactScope) Analyze(
        WorkflowDefinition beforeWorkflow,
        WorkflowDefinition proposedWorkflow,
        string? jobId,
        bool? touchesProduction = null,
        bool? touchesCalibration = null,
        bool? touchesDataDeletion = null,
        string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(beforeWorkflow);
        ArgumentNullException.ThrowIfNull(proposedWorkflow);

        var beforeNodes = beforeWorkflow.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var proposedNodes = proposedWorkflow.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var adjacency = BuildAdjacency(proposedWorkflow, beforeWorkflow);

        var changes = new List<AiStructuredParameterChange>();
        var directlyAffectedNodes = new HashSet<string>(StringComparer.Ordinal);
        var allDownstreamNodes = new HashSet<string>(StringComparer.Ordinal);

        // 1. 新增或修改的节点
        foreach (var proposedNode in proposedWorkflow.Nodes)
        {
            if (!beforeNodes.TryGetValue(proposedNode.Id, out var beforeNode))
            {
                directlyAffectedNodes.Add(proposedNode.Id);
                var downstream = TraverseDownstream(proposedNode.Id, adjacency);
                foreach (var d in downstream) allDownstreamNodes.Add(d);

                var (domain, risk) = ClassifyNodeDomain(proposedNode.Type, null, touchesProduction, touchesCalibration, touchesDataDeletion);
                changes.Add(new AiStructuredParameterChange(
                    ChangeId: $"chg-{Guid.NewGuid():N}"[..16],
                    NodeId: proposedNode.Id,
                    NodeType: proposedNode.Type,
                    NodeLabel: proposedNode.Name,
                    Parameter: "__node__",
                    BeforeValue: null,
                    AfterValue: JsonSerializer.SerializeToElement(new { proposedNode.Type, proposedNode.Parameters }),
                    ChangeType: "Add",
                    RiskLevel: risk,
                    SafetyDomain: domain,
                    Reason: reason ?? $"新增节点 '{proposedNode.Name ?? proposedNode.Id}' ({proposedNode.Type})",
                    AffectedNodeIds: downstream));
                continue;
            }

            var beforeParams = AiSuggestionParameterDiff.ToObjectElement(beforeNode.Parameters);
            var afterParams = AiSuggestionParameterDiff.ToObjectElement(proposedNode.Parameters);
            var diffs = AiSuggestionParameterDiff.BuildDifferences(afterParams, afterParams, beforeParams);
            if (diffs.Count > 0)
            {
                directlyAffectedNodes.Add(proposedNode.Id);
                var downstream = TraverseDownstream(proposedNode.Id, adjacency);
                foreach (var d in downstream) allDownstreamNodes.Add(d);

                foreach (var diff in diffs)
                {
                    // Note: BuildDifferences(current, applied, restore) computes current -> restore.
                    // Here current=afterParams, restore=beforeParams, so CurrentValue is AfterValue and RestoreValue is BeforeValue.
                    var changeType = diff.RestoreValue is null
                        ? "Add"
                        : diff.CurrentValue is null ? "Remove" : "Modify";
                    var (domain, risk) = ClassifyNodeDomain(proposedNode.Type, diff.Parameter, touchesProduction, touchesCalibration, touchesDataDeletion);
                    changes.Add(new AiStructuredParameterChange(
                        ChangeId: $"chg-{Guid.NewGuid():N}"[..16],
                        NodeId: proposedNode.Id,
                        NodeType: proposedNode.Type,
                        NodeLabel: proposedNode.Name,
                        Parameter: diff.Parameter,
                        BeforeValue: diff.RestoreValue,
                        AfterValue: diff.CurrentValue,
                        ChangeType: changeType,
                        RiskLevel: risk,
                        SafetyDomain: domain,
                        Reason: reason ?? $"调整参数 {diff.Parameter}",
                        AffectedNodeIds: downstream));
                }
            }
        }

        // 2. 被删除的节点
        foreach (var beforeNode in beforeWorkflow.Nodes)
        {
            if (proposedNodes.ContainsKey(beforeNode.Id)) continue;
            directlyAffectedNodes.Add(beforeNode.Id);
            var downstream = TraverseDownstream(beforeNode.Id, adjacency);
            foreach (var d in downstream) allDownstreamNodes.Add(d);

            var (domain, risk) = ClassifyNodeDomain(beforeNode.Type, null, touchesProduction, touchesCalibration, touchesDataDeletion);
            changes.Add(new AiStructuredParameterChange(
                ChangeId: $"chg-{Guid.NewGuid():N}"[..16],
                NodeId: beforeNode.Id,
                NodeType: beforeNode.Type,
                NodeLabel: beforeNode.Name,
                Parameter: "__node__",
                BeforeValue: JsonSerializer.SerializeToElement(new { beforeNode.Type, beforeNode.Parameters }),
                AfterValue: null,
                ChangeType: "Remove",
                RiskLevel: risk == AiRiskLevels.Low ? AiRiskLevels.High : risk,
                SafetyDomain: domain,
                Reason: reason ?? $"移除节点 '{beforeNode.Name ?? beforeNode.Id}' ({beforeNode.Type})",
                AffectedNodeIds: downstream));
        }

        // 3. 连线变更影响
        var beforeEdges = beforeWorkflow.Edges.Select(e => $"{e.SourceNodeId}->{e.TargetNodeId}").ToHashSet(StringComparer.Ordinal);
        var proposedEdges = proposedWorkflow.Edges.Select(e => $"{e.SourceNodeId}->{e.TargetNodeId}").ToHashSet(StringComparer.Ordinal);
        if (!beforeEdges.SetEquals(proposedEdges))
        {
            foreach (var edge in proposedWorkflow.Edges.Where(e => !beforeEdges.Contains($"{e.SourceNodeId}->{e.TargetNodeId}")))
            {
                directlyAffectedNodes.Add(edge.TargetNodeId);
                allDownstreamNodes.Add(edge.TargetNodeId);
            }
        }

        var domains = changes.Select(c => c.SafetyDomain).Distinct(StringComparer.Ordinal).ToList();
        var flagCalibration = touchesCalibration == true || domains.Contains(AiSafetyDomains.Calibration);
        var flagProduction = touchesProduction == true || domains.Contains(AiSafetyDomains.ProductionRun) || !string.IsNullOrWhiteSpace(jobId);
        var flagDeletion = touchesDataDeletion == true || domains.Contains(AiSafetyDomains.DataDeletion);
        var flagThresholds = domains.Contains(AiSafetyDomains.JudgmentThreshold);

        if (flagCalibration && !domains.Contains(AiSafetyDomains.Calibration)) domains.Add(AiSafetyDomains.Calibration);
        if (flagProduction && !domains.Contains(AiSafetyDomains.ProductionRun)) domains.Add(AiSafetyDomains.ProductionRun);
        if (flagDeletion && !domains.Contains(AiSafetyDomains.DataDeletion)) domains.Add(AiSafetyDomains.DataDeletion);

        var (requiredActionId, requiredCapability) = ResolveCriticalAction(flagDeletion, flagProduction, flagCalibration, flagThresholds);
        var requiresApproval = requiredActionId is not null;

        var highestRisk = AiRiskLevels.Low;
        if (flagDeletion || flagProduction || flagCalibration || changes.Any(c => c.RiskLevel == AiRiskLevels.Critical))
            highestRisk = AiRiskLevels.Critical;
        else if (flagThresholds || changes.Any(c => c.RiskLevel == AiRiskLevels.High))
            highestRisk = AiRiskLevels.High;
        else if (changes.Any(c => c.RiskLevel == AiRiskLevels.Medium))
            highestRisk = AiRiskLevels.Medium;

        var summary = changes.Count == 0
            ? "未检测到参数或结构变更。"
            : $"共 {changes.Count} 项变更，直接影响 {directlyAffectedNodes.Count} 个节点、波及 {allDownstreamNodes.Count} 个下游节点，最高风险 {highestRisk}"
              + (requiresApproval ? $"（需二人审批：{requiredActionId}）。" : "（离线工作流变更，无需二人审批）。");

        var scope = new AiPlanImpactScope(
            AffectedNodeIds: directlyAffectedNodes.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            DownstreamNodeIds: allDownstreamNodes.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            AffectedDomains: domains.ToArray(),
            AffectedWorkflowId: proposedWorkflow.Id,
            AffectedJobId: jobId,
            HighestRiskLevel: highestRisk,
            TouchesProduction: flagProduction,
            TouchesCalibration: flagCalibration,
            TouchesDataDeletion: flagDeletion,
            TouchesJudgmentThresholds: flagThresholds,
            RequiresApproval: requiresApproval,
            RequiredCriticalActionId: requiredActionId,
            RequiredCapability: requiredCapability,
            Summary: summary);

        return (changes, scope);
    }

    private static (string Domain, string Risk) ClassifyNodeDomain(
        string nodeType,
        string? parameter,
        bool? touchesProduction,
        bool? touchesCalibration,
        bool? touchesDataDeletion)
    {
        if (touchesDataDeletion == true)
            return (AiSafetyDomains.DataDeletion, AiRiskLevels.Critical);

        var lowerType = nodeType.ToLowerInvariant();
        if (touchesCalibration == true || lowerType.Contains("calibrat") || lowerType.Contains("hand_eye") || lowerType.Contains("intrinsic"))
            return (AiSafetyDomains.Calibration, AiRiskLevels.Critical);

        if (touchesProduction == true || lowerType.StartsWith("device.") || lowerType.StartsWith("plc.") || lowerType.StartsWith("robot.") || lowerType.StartsWith("io.") || lowerType.StartsWith("production."))
            return (AiSafetyDomains.ProductionRun, AiRiskLevels.Critical);

        var lowerParam = parameter?.ToLowerInvariant() ?? string.Empty;
        if (lowerType.Contains("judge") || lowerType.Contains("tolerance") || lowerType.Contains("defect")
            || ThresholdKeywords.Any(k => lowerParam.Contains(k, StringComparison.Ordinal)))
        {
            return (AiSafetyDomains.JudgmentThreshold, AiRiskLevels.High);
        }

        return (AiSafetyDomains.OfflineAlgorithm, parameter is null ? AiRiskLevels.Medium : AiRiskLevels.Low);
    }

    private static (string? ActionId, string? Capability) ResolveCriticalAction(
        bool deletion, bool production, bool calibration, bool thresholds)
    {
        if (deletion) return (CriticalActionCatalog.AiPlanExecuteDelete, SecurityCapabilities.Administration);
        if (production) return (CriticalActionCatalog.AiPlanExecuteProduction, SecurityCapabilities.ProcessEdit);
        if (calibration) return (CriticalActionCatalog.AiPlanExecuteCalibration, SecurityCapabilities.VisionEdit);
        if (thresholds) return (CriticalActionCatalog.AiPlanExecuteThresholds, SecurityCapabilities.ProcessEdit);
        return (null, SecurityCapabilities.ProcessEdit);
    }

    private static Dictionary<string, List<string>> BuildAdjacency(WorkflowDefinition a, WorkflowDefinition b)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var edge in a.Edges.Concat(b.Edges))
        {
            if (!map.TryGetValue(edge.SourceNodeId, out var list))
            {
                list = [];
                map[edge.SourceNodeId] = list;
            }
            if (!list.Contains(edge.TargetNodeId, StringComparer.Ordinal))
                list.Add(edge.TargetNodeId);
        }
        return map;
    }

    private static IReadOnlyList<string> TraverseDownstream(string startNodeId, Dictionary<string, List<string>> adjacency)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { startNodeId };
        var queue = new Queue<string>();
        queue.Enqueue(startNodeId);
        var result = new List<string>();
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!adjacency.TryGetValue(current, out var nextList)) continue;
            foreach (var next in nextList)
            {
                if (visited.Add(next))
                {
                    result.Add(next);
                    queue.Enqueue(next);
                }
            }
        }
        return result;
    }
}
