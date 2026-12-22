using System.Globalization;
using System.Text.Json;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;

namespace VisionStudio.Api;

public sealed record OptimizationParameterConflict(
    string Parameter,
    double? BaseValue,
    double? CurrentValue,
    double SuggestedValue);

public sealed record OptimizationDependencyChange(
    string Category,
    string NodeId,
    string Detail);

public sealed record OptimizationWorkflowMergeResult(
    WorkflowDefinition MergedWorkflow,
    bool VersionChanged,
    int? BaseJobVersion,
    int? CurrentJobVersion,
    string BaseWorkflowHash,
    string CurrentWorkflowHash,
    IReadOnlyList<string> MergedParameters,
    IReadOnlyList<string> PreservedNonTargetNodeIds,
    IReadOnlyList<OptimizationParameterConflict> Conflicts,
    IReadOnlyList<OptimizationDependencyChange> DependencyChanges,
    bool ValidationInvalidated);

/// <summary>
/// 三方工作流差异比较与合并（Base = 优化启动时工作流，Current = 配方当前最新工作流，Suggested = AI 建议参数）：
/// - 未冲突的目标参数自动合并到 Current；
/// - 人工修改过的目标参数触发冲突并展示 Base/Current/Suggested 差异，需显式确认；
/// - 非目标节点完整保留 Current 版本；
/// - ROI / 标定 / 模型或上游依赖变化时使旧验证结论失效，要求重新验证；
/// - 目标节点被删除或配方不匹配时禁止直接采纳。
/// </summary>
public static class OptimizationWorkflowMerge
{
    public static OptimizationWorkflowMergeResult Merge(
        WorkflowDefinition baseWorkflow,
        WorkflowDefinition currentWorkflow,
        string targetNodeId,
        IReadOnlyDictionary<string, double> suggestedParameters,
        string? baseJobId = null,
        string? requestedJobId = null,
        int? baseJobVersion = null,
        int? currentJobVersion = null,
        bool confirmConflicts = false,
        bool acknowledgeRevalidation = false)
    {
        ArgumentNullException.ThrowIfNull(baseWorkflow);
        ArgumentNullException.ThrowIfNull(currentWorkflow);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetNodeId);
        ArgumentNullException.ThrowIfNull(suggestedParameters);

        if (!string.IsNullOrWhiteSpace(baseJobId)
            && !string.IsNullOrWhiteSpace(requestedJobId)
            && !string.Equals(baseJobId.Trim(), requestedJobId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiConflictException(
                $"目标配方 '{requestedJobId.Trim()}' 与优化会话绑定的配方 '{baseJobId.Trim()}' 不匹配，禁止直接保存。");
        }

        if (!string.IsNullOrWhiteSpace(baseWorkflow.Id)
            && !string.IsNullOrWhiteSpace(currentWorkflow.Id)
            && !string.Equals(baseWorkflow.Id, currentWorkflow.Id, StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiConflictException(
                $"当前配方的工作流 ID '{currentWorkflow.Id}' 与优化会话基线工作流 '{baseWorkflow.Id}' 不匹配，禁止直接保存。");
        }

        var baseTarget = baseWorkflow.Nodes.FirstOrDefault(n => n.Id.Equals(targetNodeId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiConflictException($"基线工作流中未找到目标节点 '{targetNodeId}'。");
        var currentTarget = currentWorkflow.Nodes.FirstOrDefault(n => n.Id.Equals(targetNodeId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiConflictException($"目标节点 '{targetNodeId}' 在当前工作流中已被删除，禁止直接采纳。");

        if (!string.Equals(baseTarget.Type, currentTarget.Type, StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiConflictException(
                $"目标节点 '{targetNodeId}' 的类型已从 '{baseTarget.Type}' 变更为 '{currentTarget.Type}'，禁止直接采纳。");
        }

        var baseHash = WorkflowFingerprint.Compute(baseWorkflow);
        var currentHash = WorkflowFingerprint.Compute(currentWorkflow);
        var versionChanged = (baseJobVersion is not null && currentJobVersion is not null && baseJobVersion != currentJobVersion)
            || !string.Equals(baseHash, currentHash, StringComparison.OrdinalIgnoreCase);

        var baseNumeric = OptimizationWorkflowSupport.ReadNumericParameters(baseTarget);
        var currentNumeric = OptimizationWorkflowSupport.ReadNumericParameters(currentTarget);

        var conflicts = new List<OptimizationParameterConflict>();
        var mergedParameters = new List<string>();
        var finalTargetValues = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (var pair in suggestedParameters)
        {
            var hasBase = baseNumeric.TryGetValue(pair.Key, out var baseVal);
            var hasCurrent = currentNumeric.TryGetValue(pair.Key, out var currentVal);
            var engineerModified = hasBase != hasCurrent || (hasBase && Math.Abs(baseVal - currentVal) > 1e-9);

            if (engineerModified && (!hasCurrent || Math.Abs(currentVal - pair.Value) > 1e-9))
            {
                conflicts.Add(new OptimizationParameterConflict(
                    pair.Key,
                    hasBase ? baseVal : null,
                    hasCurrent ? currentVal : null,
                    pair.Value));
                if (!confirmConflicts)
                    continue;
            }

            finalTargetValues[pair.Key] = pair.Value;
            mergedParameters.Add(pair.Key);
        }

        if (conflicts.Count > 0 && !confirmConflicts)
        {
            var diffSummary = string.Join("；", conflicts.Select(c =>
                $"{c.Parameter}: Base={FormatNumber(c.BaseValue)}, Current={FormatNumber(c.CurrentValue)}, Suggested={FormatNumber(c.SuggestedValue)}"));
            throw new ApiConflictException(
                $"检测到目标节点 '{targetNodeId}' 存在人工修改冲突，需确认后才可合并：{diffSummary}");
        }

        var dependencyChanges = DetectDependencyChanges(baseWorkflow, currentWorkflow, targetNodeId);
        var validationInvalidated = dependencyChanges.Count > 0;
        if (validationInvalidated && !acknowledgeRevalidation)
        {
            var changeSummary = string.Join("；", dependencyChanges.Select(d => $"[{d.Category}] {d.NodeId}: {d.Detail}"));
            throw new ApiConflictException(
                $"工作流中影响检测结果的依赖项已变化，原 AI 验证结论已失效，请重新验证（或显式确认）：{changeSummary}");
        }

        // 以 Current 为基础保留所有非目标节点，仅对目标节点应用合并后的参数。
        var mergedWorkflow = OptimizationWorkflowSupport.WithNodeParameters(currentWorkflow, targetNodeId, finalTargetValues);
        var preservedNonTargetIds = currentWorkflow.Nodes
            .Where(n => !n.Id.Equals(targetNodeId, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToArray();

        return new OptimizationWorkflowMergeResult(
            MergedWorkflow: mergedWorkflow,
            VersionChanged: versionChanged,
            BaseJobVersion: baseJobVersion,
            CurrentJobVersion: currentJobVersion,
            BaseWorkflowHash: baseHash,
            CurrentWorkflowHash: currentHash,
            MergedParameters: mergedParameters,
            PreservedNonTargetNodeIds: preservedNonTargetIds,
            Conflicts: conflicts,
            DependencyChanges: dependencyChanges,
            ValidationInvalidated: validationInvalidated);
    }

    private static List<OptimizationDependencyChange> DetectDependencyChanges(
        WorkflowDefinition baseWorkflow,
        WorkflowDefinition currentWorkflow,
        string targetNodeId)
    {
        var changes = new List<OptimizationDependencyChange>();
        var baseNodes = baseWorkflow.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var currentNodes = currentWorkflow.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var currentNode in currentWorkflow.Nodes)
        {
            if (!baseNodes.TryGetValue(currentNode.Id, out var baseNode))
            {
                var cat = ClassifyNodeCategory(currentNode.Type);
                if (cat is not null)
                    changes.Add(new OptimizationDependencyChange(cat, currentNode.Id, $"新增节点 ({currentNode.Type})"));
                continue;
            }

            if (!string.Equals(baseNode.Type, currentNode.Type, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add(new OptimizationDependencyChange("Topology", currentNode.Id, $"节点类型由 {baseNode.Type} 变更为 {currentNode.Type}"));
                continue;
            }

            var baseParams = baseNode.Parameters ?? new Dictionary<string, JsonElement>();
            var currentParams = currentNode.Parameters ?? new Dictionary<string, JsonElement>();
            var allKeys = baseParams.Keys.Union(currentParams.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var key in allKeys)
            {
                baseParams.TryGetValue(key, out var bVal);
                currentParams.TryGetValue(key, out var cVal);
                var bJson = bVal.ValueKind == JsonValueKind.Undefined ? "" : bVal.GetRawText();
                var cJson = cVal.ValueKind == JsonValueKind.Undefined ? "" : cVal.GetRawText();
                if (string.Equals(bJson, cJson, StringComparison.Ordinal)) continue;

                var depCategory = ClassifyParameterDependency(currentNode.Type, key);
                if (depCategory is not null)
                {
                    changes.Add(new OptimizationDependencyChange(
                        depCategory,
                        currentNode.Id,
                        $"参数 '{key}' 由 {Truncate(bJson)} 变更为 {Truncate(cJson)}"));
                }
            }
        }

        foreach (var baseNode in baseWorkflow.Nodes)
        {
            if (!currentNodes.ContainsKey(baseNode.Id))
            {
                var cat = ClassifyNodeCategory(baseNode.Type);
                if (cat is not null)
                    changes.Add(new OptimizationDependencyChange(cat, baseNode.Id, $"删除节点 ({baseNode.Type})"));
            }
        }

        // 检测连线拓扑变化
        var baseEdges = CanonicalEdges(baseWorkflow);
        var currentEdges = CanonicalEdges(currentWorkflow);
        if (!baseEdges.SequenceEqual(currentEdges, StringComparer.Ordinal))
        {
            changes.Add(new OptimizationDependencyChange("Topology", targetNodeId, "工作流连线拓扑发生变化"));
        }

        return changes;
    }

    private static string? ClassifyParameterDependency(string nodeType, string parameterName)
    {
        var key = parameterName.ToLowerInvariant();
        if (key.Contains("roi") || key.Contains("region") || key.Contains("crop") || key.Contains("mask"))
            return "ROI";
        if (key.Contains("calib") || key.Contains("handeye") || key.Contains("intrinsic") || key.Contains("extrinsic"))
            return "Calibration";
        if (key.Contains("model") || key.Contains("weight") || key.Contains("onnx") || key.Contains("shape"))
            return "Model";
        return ClassifyNodeCategory(nodeType);
    }

    private static string? ClassifyNodeCategory(string nodeType)
    {
        var type = nodeType.ToLowerInvariant();
        if (type.StartsWith("region.") || type.Contains("roi")) return "ROI";
        if (type.Contains("calib") || type.Contains("handeye")) return "Calibration";
        if (type.Contains("onnx") || type.Contains("model") || type.Contains("yolo") || type.Contains("ocr")) return "Model";
        return null;
    }

    private static string[] CanonicalEdges(WorkflowDefinition workflow)
        => workflow.Edges
            .Select(e => $"{e.SourceNodeId}:{e.SourcePort}->{e.TargetNodeId}:{e.TargetPort}:{e.Kind}")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

    private static string FormatNumber(double? value)
        => value is { } n ? n.ToString("G", CultureInfo.InvariantCulture) : "未设置";

    private static string Truncate(string value)
        => value.Length <= 40 ? value : value[..40] + "…";
}
