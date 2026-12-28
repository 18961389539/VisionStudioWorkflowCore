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
    string? ProductSerialNumber = null,
    string? ProductionBatch = null,
    string? CaptureGroupId = null,
    string? ImageContentHash = null,
    string? SourceKind = null);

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
    string Rationale,
    SolutionSetMetrics? ValidationMetrics = null,
    SolutionSetMetrics? FinalAcceptanceMetrics = null,
    HoldoutValidationResult? FinalAcceptanceResult = null);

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
                SourceKind: s.SourceKind ?? (s.ImageRef is null ? null : "MEDIA"),
                SourceRef: s.ImageRef,
                ProductSerialNumber: s.ProductSerialNumber,
                CaptureGroupId: s.CaptureGroupId,
                ProductionBatch: s.ProductionBatch,
                ImageContentHash: s.ImageContentHash))
            .ToArray();

        var split = HoldoutValidationService.SplitThreeWay(
            datasetItems,
            tuningFraction: 0.6,
            validationFraction: 0.2,
            finalAcceptanceFraction: 0.2,
            strategy: DatasetSplitStrategy.ByProductSerialNumber,
            seed: "solution-proposal-v1");
        var tuningItems = split.Tuning;
        var validationItems = split.Validation;
        var finalAcceptanceItems = split.FinalAcceptance;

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

            if (tuningItems.Count == 0 || validationItems.Count == 0)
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
                    Rationale: "独立数据集拆分证据不足（调参集或迭代验证集为空），不参与推荐。"));
                continue;
            }

            var tuningAdapter = new PlanSampleRunnerAdapter(bp.PlanId, bp.Workflow, sampleRunner);
            var tuningExecutor = new DatasetTrialExecutor(tuningAdapter);
            var tuningTrial = await tuningExecutor.ExecuteAsync(
                $"prop-tune-{bp.PlanId}", bp.PlanId, bp.TargetNodeId, new Dictionary<string, double>(), tuningItems, ct);

            var validationOutcomes = new List<OptimizationSampleOutcome>();
            var validationAdapter = new PlanSampleRunnerAdapter(bp.PlanId, bp.Workflow, sampleRunner, validationOutcomes);
            var validationExecutor = new DatasetTrialExecutor(validationAdapter);
            var constraints = interpretation.Constraints with { MaxP99CycleTimeMs = maxCycleMs };
            var holdoutSvc = new HoldoutValidationService(validationExecutor);
            var holdoutResult = await holdoutSvc.ValidateAsync(
                $"prop-validation-{bp.PlanId}",
                bp.TargetNodeId,
                interpretation.Objective,
                constraints,
                new OptimizationCandidate(bp.PlanId, new Dictionary<string, double>()),
                validationItems,
                ct,
                ReviewDispositionPolicy.ExcludeFromJudged);

            var evalTrial = holdoutResult.Trial ?? tuningTrial;
            var validationMetrics = SolutionAcceptanceEvaluator.Evaluate(validationOutcomes, evalTrial, "validation");
            var accuracy = validationMetrics.JudgedAccuracy;
            var p99 = validationMetrics.P99CycleTimeMs;
            var meetsBudget = maxCycleMs is null || (p99 is not null && p99.Value <= maxCycleMs.Value);
            var validationPassed = holdoutResult is { Performed: true, Passed: true }
                && validationMetrics.EvidenceIssues.Count == 0;
            var eligible = compiled && meetsBudget && validationPassed;

            var cycleFactor = maxCycleMs is > 0 && evalTrial.CycleTimeMs is { } cMs
                ? Math.Max(0, 1.0 - cMs / (maxCycleMs.Value * 1.5))
                : 0.5;
            var score = Math.Round((accuracy ?? 0.0) * 0.8 + cycleFactor * 0.2, 4);
            var accuracyText = accuracy is { } acc ? $"{acc:P1}" : "无样本";
            var rationale = eligible
                ? $"精度={accuracyText}，平均节拍={evalTrial.CycleTimeMs:0.#}ms（P99={p99:0.#}ms），满足约束。"
                : !meetsBudget
                    ? $"节拍超标：P99={p99:0.#}ms > 上限 {maxCycleMs:0.#}ms。"
                    : validationMetrics.EvidenceIssues.Count > 0
                        ? $"独立验证证据不足：{string.Join("；", validationMetrics.EvidenceIssues)}"
                        : $"独立样本验证未通过（精度={accuracyText}）。";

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
                rationale,
                validationMetrics));
        }

        var preliminary = proposals
            .Where(p => p.EligibleForRecommendation)
            .OrderByDescending(p => p.Score)
            .ThenBy(p => p.PlanId, StringComparer.Ordinal)
            .FirstOrDefault();
        SolutionCandidateProposal? recommended = preliminary;
        if (preliminary is not null)
        {
            var index = proposals.FindIndex(p => string.Equals(p.PlanId, preliminary.PlanId, StringComparison.Ordinal));
            var bp = blueprints.Single(b => string.Equals(b.PlanId, preliminary.PlanId, StringComparison.Ordinal));
            if (finalAcceptanceItems.Count == 0)
            {
                proposals[index] = preliminary with
                {
                    EligibleForRecommendation = false,
                    Rationale = preliminary.Rationale + " 最终盲测集为空，证据不足，不能推荐。"
                };
                recommended = null;
            }
            else
            {
                var finalOutcomes = new List<OptimizationSampleOutcome>();
                var finalAdapter = new PlanSampleRunnerAdapter(preliminary.PlanId, preliminary.Workflow, sampleRunner!, finalOutcomes);
                var finalExecutor = new DatasetTrialExecutor(finalAdapter);
                var finalSvc = new HoldoutValidationService(finalExecutor);
                var constraints = interpretation.Constraints with { MaxP99CycleTimeMs = maxCycleMs };
                var finalResult = await finalSvc.ValidateAsync(
                    $"prop-final-{preliminary.PlanId}",
                    bp.TargetNodeId,
                    interpretation.Objective,
                    constraints,
                    new OptimizationCandidate(preliminary.PlanId, new Dictionary<string, double>()),
                    finalAcceptanceItems,
                    ct,
                    ReviewDispositionPolicy.ExcludeFromJudged);
                var finalTrial = finalResult.Trial ?? new OptimizationTrial(preliminary.PlanId);
                var finalMetrics = SolutionAcceptanceEvaluator.Evaluate(finalOutcomes, finalTrial, "final-acceptance");
                var finalPassed = finalResult is { Performed: true, Passed: true }
                    && finalMetrics.EvidenceIssues.Count == 0;
                if (finalPassed)
                {
                    proposals[index] = preliminary with
                    {
                        ValidationMetrics = preliminary.ValidationMetrics,
                        FinalAcceptanceMetrics = finalMetrics,
                        FinalAcceptanceResult = finalResult,
                        Rationale = $"{preliminary.Rationale} 最终盲测通过（{SolutionAcceptanceEvaluator.Describe(finalMetrics)}）。"
                    };
                    recommended = proposals[index];
                }
                else
                {
                    var finalReason = finalMetrics.EvidenceIssues.Count > 0
                        ? "最终盲测证据不足：" + string.Join("；", finalMetrics.EvidenceIssues)
                        : $"最终盲测未通过（{SolutionAcceptanceEvaluator.Describe(finalMetrics)}）。";
                    proposals[index] = preliminary with
                    {
                        EligibleForRecommendation = false,
                        ValidationMetrics = preliminary.ValidationMetrics,
                        FinalAcceptanceMetrics = finalMetrics,
                        FinalAcceptanceResult = finalResult,
                        Rationale = $"{preliminary.Rationale} {finalReason}"
                    };
                    for (var i = 0; i < proposals.Count; i++)
                    {
                        if (i != index && proposals[i].EligibleForRecommendation)
                            proposals[i] = proposals[i] with
                            {
                                EligibleForRecommendation = false,
                                Rationale = proposals[i].Rationale + " 最终盲测已用于冻结候选，本轮不推荐替代候选。"
                            };
                    }
                    recommended = null;
                }
            }
        }

        var table = proposals
            .Select(p => $"{p.PlanId}({p.Name}): 编译={(p.Compiled ? "通过" : "失败")}, 精度={(p.Accuracy is { } a ? $"{a:P1}" : "-")}, 节拍={(p.CycleTimeMs is { } t ? $"{t:0.#}ms" : "-")}, 推荐={(p.EligibleForRecommendation ? "候选" : "淘汰")}")
            .ToArray();

        var summary = recommended is null
            ? $"已生成并评估 {proposals.Count} 套检测方案，暂无同时满足数据集验证、最终盲测与节拍要求的推荐方案，请检查样本或放宽约束。"
            : $"推荐方案 {recommended.PlanId}（{recommended.Name}）：独立验证精度={FormatAccuracy(recommended.Accuracy)}，"
                + $"平均节拍={recommended.CycleTimeMs:0.#}ms，P99={recommended.P99CycleTimeMs:0.#}ms；"
                + (recommended.FinalAcceptanceMetrics is { } fm ? $"最终盲测：{SolutionAcceptanceEvaluator.Describe(fm)}；" : string.Empty)
                + "需工程师确认后保存为配方。";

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

    private static string FormatAccuracy(double? accuracy)
        => accuracy is { } value ? $"{value:P1}" : "无样本";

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
        ISolutionCandidateSampleRunner inner,
        List<OptimizationSampleOutcome>? capture = null) : IOptimizationSampleRunner
    {
        public async Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct)
        {
            var outcome = await inner.RunAsync(planId, workflow, request.Item, ct).ConfigureAwait(false);
            if (capture is not null)
            {
                lock (capture)
                    capture.Add(outcome);
            }
            return outcome;
        }
    }
}
