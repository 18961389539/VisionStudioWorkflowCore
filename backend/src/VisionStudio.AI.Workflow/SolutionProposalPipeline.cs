using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Workflow;

public sealed record SolutionSampleInput(
    string SampleId,
    string ExpectedDisposition,
    string? ImageRef = null,
    IReadOnlyList<string>? DefectTypes = null,
    string? ProductSerialNumber = null);

public sealed record SolutionProposalRequest(
    string Requirement,
    IReadOnlyList<SolutionSampleInput> Samples,
    string? CameraId = null,
    double? MaxCycleTimeMs = null,
    double? AllowedRotationDeg = null,
    int MaxCandidates = 5);

public sealed record SolutionCandidateProposal(
    string PlanId,
    string Name,
    IReadOnlyList<string> AlgorithmCombination,
    WorkflowDefinition Workflow,
    bool Compiled,
    IReadOnlyList<string> CompileErrors,
    OptimizationTrial? TuningTrial,
    HoldoutValidationResult? HoldoutResult,
    double? Accuracy,
    double? CycleTimeMs,
    double? P99CycleTimeMs,
    bool MeetsCycleBudget,
    bool EligibleForRecommendation,
    double Score,
    string Rationale);

public sealed record SolutionProposalReport(
    string ProposalId,
    string Requirement,
    double? ParsedAllowedRotationDeg,
    double? ParsedMaxCycleTimeMs,
    SolutionCandidateProposal? Recommended,
    IReadOnlyList<SolutionCandidateProposal> Candidates,
    IReadOnlyList<string> ComparisonTable,
    string Summary,
    DateTimeOffset GeneratedAt);

public interface ISolutionCandidateSampleRunner
{
    Task<OptimizationSampleOutcome> RunAsync(
        string planId,
        WorkflowDefinition workflow,
        OptimizationDatasetItem item,
        CancellationToken ct);
}

/// <summary>
/// AI 自动生成完整检测方案闭环：
/// 上传正常与异常样本 + 自然语言需求 → 需求解析 → 生成多套候选检测流程（A~E）→ 自动编译与检查
/// → 参数优化与数据集评估 → 独立样本验证 → 精度和节拍对比 → 推荐最优检测方案供工程师确认。
/// </summary>
public sealed partial class SolutionProposalPipeline(
    ISolutionCandidateSampleRunner? sampleRunner = null,
    Func<WorkflowDefinition, IReadOnlyList<string>>? workflowValidator = null,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<WorkflowDefinition, IReadOnlyList<string>> _validator = workflowValidator ?? DefaultStructuralValidate;

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(?:度|deg|°)\s*(?:旋转|偏移|rotation|angle)|(?:旋转|角度|rotation|angle)\s*(?:[为是:：±+-]*)?\s*(\d+(?:\.\d+)?)\s*(?:度|deg|°)?", RegexOptions.IgnoreCase)]
    private static partial Regex RotationRegex();

    [GeneratedRegex(@"(?:小于|不超过|<=|<|less\s*than)\s*(\d+(?:\.\d+)?)\s*(?:ms|毫秒)", RegexOptions.IgnoreCase)]
    private static partial Regex CycleTimeRegex();

    public async Task<SolutionProposalReport> ProposeAsync(
        SolutionProposalRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Requirement))
            throw new ArgumentException("检测需求描述不能为空。", nameof(request));
        if (request.Samples is not { Count: > 0 })
            throw new ArgumentException("请至少提供一组正常与异常样本。", nameof(request));

        var interpretation = ParameterConstraintValidator.ParseRequirement(request.Requirement);
        var maxCycleMs = request.MaxCycleTimeMs
            ?? interpretation.Constraints.MaxP99CycleTimeMs
            ?? ParseCycleTime(request.Requirement);
        var rotationDeg = request.AllowedRotationDeg ?? ParseRotation(request.Requirement) ?? 10.0;
        var cameraId = string.IsNullOrWhiteSpace(request.CameraId) ? "virtual-1" : request.CameraId.Trim();

        var blueprints = BuildBlueprints(cameraId, rotationDeg, maxCycleMs)
            .Take(Math.Clamp(request.MaxCandidates, 1, 5))
            .ToArray();

        var datasetItems = request.Samples
            .Select(s => new OptimizationDatasetItem(
                s.SampleId,
                s.ExpectedDisposition,
                s.DefectTypes,
                SourceKind: s.ImageRef is null ? null : "MEDIA",
                SourceRef: s.ImageRef,
                ProductSerialNumber: s.ProductSerialNumber))
            .ToArray();

        var split = HoldoutValidationService.Split(datasetItems, holdoutFraction: 0.3);
        var tuningItems = split.Tuning.Count > 0 ? split.Tuning : datasetItems;
        var holdoutItems = split.Holdout;

        var proposals = new List<SolutionCandidateProposal>(blueprints.Length);
        foreach (var bp in blueprints)
        {
            ct.ThrowIfCancellationRequested();
            var compileErrors = _validator(bp.Workflow);
            var compiled = compileErrors.Count == 0;

            if (!compiled || sampleRunner is null)
            {
                proposals.Add(new SolutionCandidateProposal(
                    bp.PlanId,
                    bp.Name,
                    bp.Algorithms,
                    bp.Workflow,
                    compiled,
                    compileErrors,
                    TuningTrial: null,
                    HoldoutResult: null,
                    Accuracy: null,
                    CycleTimeMs: null,
                    P99CycleTimeMs: null,
                    MeetsCycleBudget: false,
                    EligibleForRecommendation: false,
                    Score: 0,
                    Rationale: compiled
                        ? "已完成流程生成与编译检查（未提供离线样本执行器，仅输出候选流程草案）。"
                        : $"编译检查未通过：{string.Join("；", compileErrors)}"));
                continue;
            }

            var adapter = new PlanSampleRunnerAdapter(bp.PlanId, bp.Workflow, sampleRunner);
            var executor = new DatasetTrialExecutor(adapter);
            var tuningTrial = await executor.ExecuteAsync(
                $"prop-{bp.PlanId}", bp.PlanId, bp.TargetNodeId, new Dictionary<string, double>(), tuningItems, ct);

            var constraints = interpretation.Constraints with { MaxP99CycleTimeMs = maxCycleMs };
            var holdoutSvc = new HoldoutValidationService(executor);
            var holdoutResult = holdoutItems.Count > 0
                ? await holdoutSvc.ValidateAsync(
                    $"prop-{bp.PlanId}",
                    bp.TargetNodeId,
                    interpretation.Objective,
                    constraints,
                    new OptimizationCandidate(bp.PlanId, new Dictionary<string, double>()),
                    holdoutItems,
                    ct)
                : null;

            var evalTrial = holdoutResult?.Trial ?? tuningTrial;
            var total = evalTrial.TruePositives + evalTrial.TrueNegatives + evalTrial.FalsePositives + evalTrial.FalseNegatives;
            var accuracy = total > 0 ? (double)(evalTrial.TruePositives + evalTrial.TrueNegatives) / total : 0.0;
            var p99 = evalTrial.P99CycleTimeMs ?? evalTrial.CycleTimeMs;
            var meetsBudget = maxCycleMs is null || (p99 is not null && p99.Value <= maxCycleMs.Value);
            var eligible = compiled && meetsBudget && (holdoutResult is null || holdoutResult.Passed);

            var cycleFactor = maxCycleMs is > 0 && evalTrial.CycleTimeMs is { } cMs
                ? Math.Max(0, 1.0 - cMs / (maxCycleMs.Value * 1.5))
                : 0.5;
            var score = Math.Round(accuracy * 0.8 + cycleFactor * 0.2, 4);
            var rationale = eligible
                ? $"精度={accuracy:P1}，平均节拍={evalTrial.CycleTimeMs:0.#}ms（P99={p99:0.#}ms），满足约束。"
                : !meetsBudget
                    ? $"节拍超标：P99={p99:0.#}ms > 上限 {maxCycleMs:0.#}ms。"
                    : $"独立样本验证未通过（精度={accuracy:P1}）。";

            proposals.Add(new SolutionCandidateProposal(
                bp.PlanId,
                bp.Name,
                bp.Algorithms,
                bp.Workflow,
                compiled,
                compileErrors,
                tuningTrial,
                holdoutResult,
                accuracy,
                evalTrial.CycleTimeMs,
                p99,
                meetsBudget,
                eligible,
                score,
                rationale));
        }

        var recommended = proposals
            .Where(p => p.EligibleForRecommendation)
            .OrderByDescending(p => p.Score)
            .ThenBy(p => p.PlanId, StringComparer.Ordinal)
            .FirstOrDefault();

        var table = proposals
            .Select(p => $"{p.PlanId}({p.Name}): 编译={(p.Compiled ? "通过" : "失败")}, 精度={(p.Accuracy is { } a ? $"{a:P1}" : "-")}, 节拍={(p.CycleTimeMs is { } t ? $"{t:0.#}ms" : "-")}, 推荐={(p.EligibleForRecommendation ? "候选" : "淘汰")}")
            .ToArray();

        var summary = recommended is null
            ? $"已生成并评估 {proposals.Count} 套检测方案，暂无同时满足精度与节拍要求的推荐方案，请检查样本或放宽约束。"
            : $"推荐方案 {recommended.PlanId}（{recommended.Name}）：精度={recommended.Accuracy:P1}，平均节拍={recommended.CycleTimeMs:0.#}ms，P99={recommended.P99CycleTimeMs:0.#}ms；需工程师确认后保存为配方。";

        return new SolutionProposalReport(
            ProposalId: $"sol-{Guid.NewGuid():N}",
            Requirement: request.Requirement.Trim(),
            ParsedAllowedRotationDeg: rotationDeg,
            ParsedMaxCycleTimeMs: maxCycleMs,
            Recommended: recommended,
            Candidates: proposals,
            ComparisonTable: table,
            Summary: summary,
            GeneratedAt: _clock.GetUtcNow());
    }

    private sealed record Blueprint(
        string PlanId,
        string Name,
        IReadOnlyList<string> Algorithms,
        string TargetNodeId,
        WorkflowDefinition Workflow);

    private static IReadOnlyList<Blueprint> BuildBlueprints(string cameraId, double rotationDeg, double? maxCycleMs)
    {
        var timeoutMs = maxCycleMs is > 0 ? Math.Max(200, (int)Math.Ceiling(maxCycleMs.Value * 2)) : 1500;
        NodeDefinition Acquire() => Node("acquire", "image.acquire", "相机采集", 60, 180, new()
        {
            ["cameraId"] = cameraId,
            ["timeoutMs"] = timeoutMs,
            ["requireNonEmpty"] = true
        });
        NodeDefinition Template() => Node("locate", "match.template", "模板定位", 280, 180, new()
        {
            ["angleMin"] = -rotationDeg,
            ["angleMax"] = rotationDeg,
            ["minScore"] = 0.65
        });
        NodeDefinition Result(double x) => Node("result", "flow.result", "结果判定", x, 180, new()
        {
            ["okLabel"] = "OK",
            ["ngLabel"] = "NG",
            ["reviewLabel"] = "REVIEW"
        });

        return
        [
            new("A", "模板定位＋灰度检测", ["match.template", "image.threshold", "flow.result"], "inspect",
                new WorkflowDefinition("sol-plan-a", "方案A：模板定位＋灰度检测",
                    [Acquire(), Template(), Node("inspect", "image.threshold", "灰度阈值检测", 500, 180, new() { ["thresholdMin"] = 80, ["thresholdMax"] = 255 }), Result(720)],
                    [Edge("e1", "acquire", "image", "locate", "image"), Edge("e2", "locate", "exec", "inspect", "exec"), Edge("e3", "acquire", "image", "inspect", "image"), Edge("e4", "inspect", "exec", "result", "exec")])),
            new("B", "模板定位＋Blob分析", ["match.template", "region.blob", "flow.result"], "inspect",
                new WorkflowDefinition("sol-plan-b", "方案B：模板定位＋Blob分析",
                    [Acquire(), Template(), Node("inspect", "region.blob", "Blob分析", 500, 180, new() { ["minArea"] = 50, ["maxArea"] = 50000 }), Result(720)],
                    [Edge("e1", "acquire", "image", "locate", "image"), Edge("e2", "locate", "exec", "inspect", "exec"), Edge("e3", "acquire", "image", "inspect", "image"), Edge("e4", "inspect", "exec", "result", "exec")])),
            new("C", "模板定位＋圆检测", ["match.template", "measure.caliperCircle", "flow.result"], "inspect",
                new WorkflowDefinition("sol-plan-c", "方案C：模板定位＋圆检测",
                    [Acquire(), Template(), Node("inspect", "measure.caliperCircle", "圆特征检测", 500, 180, new() { ["radius"] = 40, ["minContrast"] = 12 }), Result(720)],
                    [Edge("e1", "acquire", "image", "locate", "image"), Edge("e2", "locate", "exec", "inspect", "exec"), Edge("e3", "acquire", "image", "inspect", "image"), Edge("e4", "inspect", "exec", "result", "exec")])),
            new("D", "ONNX目标检测", ["ai.onnxDetect", "flow.result"], "inspect",
                new WorkflowDefinition("sol-plan-d", "方案D：ONNX目标检测",
                    [Acquire(), Node("inspect", "ai.onnxDetect", "ONNX目标检测", 320, 180, new() { ["confidenceThreshold"] = 0.5 }), Result(580)],
                    [Edge("e1", "acquire", "image", "inspect", "image"), Edge("e2", "inspect", "exec", "result", "exec")])),
            new("E", "参考图差异检测", ["image.difference", "flow.result"], "inspect",
                new WorkflowDefinition("sol-plan-e", "方案E：参考图差异检测",
                    [Acquire(), Node("inspect", "image.difference", "参考图差异检测", 320, 180, new() { ["threshold"] = 25 }), Result(580)],
                    [Edge("e1", "acquire", "image", "inspect", "image"), Edge("e2", "inspect", "exec", "result", "exec")]))
        ];
    }

    private static IReadOnlyList<string> DefaultStructuralValidate(WorkflowDefinition workflow)
    {
        var errors = new List<string>();
        if (workflow.Nodes.Count == 0) errors.Add("工作流不能为空。");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in workflow.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id)) errors.Add("存在空节点 ID。");
            else if (!ids.Add(node.Id)) errors.Add($"节点 ID '{node.Id}' 重复。");
        }
        foreach (var edge in workflow.Edges)
        {
            if (!ids.Contains(edge.SourceNodeId) || !ids.Contains(edge.TargetNodeId))
                errors.Add($"连线 {edge.Id} 引用了不存在的节点。");
        }
        return errors;
    }

    private static double? ParseRotation(string text)
    {
        var match = RotationRegex().Match(text);
        if (!match.Success) return null;
        var raw = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : null;
    }

    private static double? ParseCycleTime(string text)
    {
        var match = CycleTimeRegex().Match(text);
        return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;
    }

    private static NodeDefinition Node(string id, string type, string name, double x, double y, Dictionary<string, object?> parameters)
    {
        var jsonParams = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in parameters)
            jsonParams[pair.Key] = JsonSerializer.SerializeToElement(pair.Value);
        return new NodeDefinition(id, type, name, new NodePosition(x, y), jsonParams);
    }

    private static EdgeDefinition Edge(string id, string src, string srcPort, string dst, string dstPort)
        => new(id, src, srcPort, dst, dstPort, EdgeKinds.Data);

    private sealed class PlanSampleRunnerAdapter(
        string planId,
        WorkflowDefinition workflow,
        ISolutionCandidateSampleRunner inner) : IOptimizationSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct)
            => inner.RunAsync(planId, workflow, request.Item, ct);
    }
}
