using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Workflow;

public sealed record SolutionIterationRequest(
    string Requirement,
    IReadOnlyList<SolutionSampleInput> Samples,
    IReadOnlyList<SampleImageInput>? ImageInputs = null,
    string? CameraId = null,
    double? MaxCycleTimeMs = null,
    double? AllowedRotationDeg = null,
    SolutionAcceptanceCriteria? AcceptanceCriteria = null,
    int MaxIterations = 3,
    int MaxCandidatesPerRound = 3,
    string Actor = "system");

public sealed record SolutionIterationReport(
    RequirementParseResult ParsedRequirement,
    ImageQualityReport ImageQuality,
    IReadOnlyList<AlgorithmRecommendation> AlgorithmRecommendations,
    SolutionAcceptanceCriteria AcceptanceCriteria,
    IReadOnlyList<SolutionIterationRecord> Iterations,
    IReadOnlyList<SolutionRevisionEntry> Revisions,
    bool Accepted,
    string? RecommendedPlanId,
    WorkflowDefinition? RecommendedWorkflow,
    string Summary);

/// <summary>
/// AI 自动生成检测方案全流程迭代引擎：
/// 样本质量分析 → 目标拆解 → 算法推荐 → 复合工作流生成与编译 → 自动参数搜索
/// → 独立数据集验证 → 验收判定 →（未通过则分析失败样本并生成新候选配方循环）→ 输出可审批方案与完整修改记录。
/// </summary>
public sealed class SolutionIterationEngine(
    ISolutionCandidateSampleRunner? sampleRunner = null,
    ISampleImageQualityAnalyzer? qualityAnalyzer = null,
    Func<WorkflowDefinition, IReadOnlyList<string>>? workflowValidator = null,
    IAiModelClient? modelClient = null,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ISampleImageQualityAnalyzer _qualityAnalyzer = qualityAnalyzer ?? new NullSampleImageQualityAnalyzer();
    private readonly RequirementTargetParser _targetParser = new(modelClient);
    private readonly AlgorithmRecommendationEngine _recommender = new();
    private readonly CompositeWorkflowGenerator _generator = new(workflowValidator);
    private readonly FailureSampleAnalyzer _failureAnalyzer = new(modelClient);

    public async Task<SolutionIterationReport> RunAsync(
        SolutionIterationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Requirement))
            throw new ArgumentException("检测需求描述不能为空。", nameof(request));
        if (request.Samples is not { Count: > 0 })
            throw new ArgumentException("请至少提供一组合格与缺陷样本。", nameof(request));

        // 1. 识别检测目标
        var parsed = await _targetParser.ParseAsync(
            request.Requirement,
            request.AllowedRotationDeg,
            request.MaxCycleTimeMs,
            ct).ConfigureAwait(false);

        // 2. 分析图像质量
        var imageInputs = request.ImageInputs
            ?? request.Samples.Select(s => new SampleImageInput(s.SampleId, s.ExpectedDisposition, FilePath: s.ImageRef)).ToArray();
        var quality = await _qualityAnalyzer.AnalyzeAsync(imageInputs, ct).ConfigureAwait(false);

        // 3. 推荐定位与检测算法
        var recommendations = _recommender.Recommend(parsed, quality);

        // 4. 切分独立数据集（调参集 vs 独立验证集）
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
        var holdoutItems = split.Holdout.Count > 0 ? split.Holdout : datasetItems;

        var criteria = request.AcceptanceCriteria ?? new SolutionAcceptanceCriteria(
            MinAccuracy: parsed.MinAccuracy,
            MaxFalseNegativeRate: parsed.ZeroEscapeRequired ? 0.0 : 0.05,
            MaxFalsePositiveRate: parsed.MaxFalsePositiveRate,
            MaxP99CycleTimeMs: parsed.MaxCycleTimeMs);

        // 5. 生成初始候选工作流
        var initialCandidates = _generator.GenerateCandidates(
            parsed, quality, recommendations, request.CameraId ?? "virtual-1", request.MaxCandidatesPerRound);

        var iterations = new List<SolutionIterationRecord>();
        var revisions = new List<SolutionRevisionEntry>();
        WorkflowDefinition? previousWorkflow = null;
        WorkflowDefinition? bestWorkflow = null;
        string? bestPlanId = null;
        double bestScore = -1;
        var accepted = false;

        var activeCandidate = initialCandidates.FirstOrDefault(c => c.Compiled) ?? initialCandidates[0];
        var currentWorkflow = activeCandidate.Workflow;

        // 记录初始生成快照
        var (initTopo, initParam) = WorkflowDiffHelper.ComputeDiff(null, currentWorkflow);
        revisions.Add(new SolutionRevisionEntry(
            RevisionId: $"rev-{Guid.NewGuid():N}"[..12],
            Action: "Generated",
            Actor: request.Actor,
            Summary: $"根据需求生成初始复合检测方案 {activeCandidate.PlanId}（{activeCandidate.Name}）",
            WorkflowHash: WorkflowDiffHelper.ComputeHash(currentWorkflow),
            WorkflowSnapshot: currentWorkflow,
            ParameterDiffs: initParam,
            TopologyDiff: initTopo,
            IterationIndex: 0,
            CreatedJobVersion: null,
            Timestamp: _clock.GetUtcNow()));
        previousWorkflow = currentWorkflow;

        var maxIterations = Math.Clamp(request.MaxIterations, 1, 6);
        for (var round = 1; round <= maxIterations; round++)
        {
            ct.ThrowIfCancellationRequested();
            if (sampleRunner is null)
            {
                // 无执行器时仅记录编译与结构验证结果
                iterations.Add(new SolutionIterationRecord(
                    round, activeCandidate.PlanId, activeCandidate.Name, currentWorkflow,
                    new Dictionary<string, double>(), null, null, 0, 0, null, null,
                    Accepted: false,
                    FailureSummary: "未提供真实图像执行器，无法运行在线/离线样本验证。",
                    FailureAttributions: [],
                    FailureAnalysisSource: "None",
                    Timestamp: _clock.GetUtcNow()));
                bestWorkflow = currentWorkflow;
                bestPlanId = activeCandidate.PlanId;
                break;
            }

            // 6. 自动参数搜索（在调参集上搜索最优参数）
            var (tunedWorkflow, tunedParams, tuningAcc) = await SearchParametersAsync(
                activeCandidate.PlanId, activeCandidate.PrimaryTuneNodeId, currentWorkflow, tuningItems, ct).ConfigureAwait(false);

            if (!string.Equals(WorkflowDiffHelper.ComputeHash(previousWorkflow), WorkflowDiffHelper.ComputeHash(tunedWorkflow), StringComparison.Ordinal))
            {
                var (topoDiff, paramDiff) = WorkflowDiffHelper.ComputeDiff(previousWorkflow, tunedWorkflow);
                revisions.Add(new SolutionRevisionEntry(
                    RevisionId: $"rev-{Guid.NewGuid():N}"[..12],
                    Action: "ParameterSearch",
                    Actor: request.Actor,
                    Summary: $"第 {round} 轮自动参数搜索更新节点 {activeCandidate.PrimaryTuneNodeId} 参数",
                    WorkflowHash: WorkflowDiffHelper.ComputeHash(tunedWorkflow),
                    WorkflowSnapshot: tunedWorkflow,
                    ParameterDiffs: paramDiff,
                    TopologyDiff: topoDiff,
                    IterationIndex: round,
                    CreatedJobVersion: null,
                    Timestamp: _clock.GetUtcNow()));
                previousWorkflow = tunedWorkflow;
            }

            // 7. 独立数据集验证
            var holdoutOutcomes = new List<OptimizationSampleOutcome>();
            var adapter = new SampleRunnerAdapter(activeCandidate.PlanId, tunedWorkflow, sampleRunner, holdoutOutcomes);
            var executor = new DatasetTrialExecutor(adapter);
            var holdoutTrial = await executor.ExecuteAsync(
                $"sol-iter-{round}", activeCandidate.PlanId, activeCandidate.PrimaryTuneNodeId,
                new Dictionary<string, double>(), holdoutItems, ct).ConfigureAwait(false);

            var total = holdoutTrial.TruePositives + holdoutTrial.TrueNegatives + holdoutTrial.FalsePositives + holdoutTrial.FalseNegatives;
            var holdoutAcc = total > 0 ? (double)(holdoutTrial.TruePositives + holdoutTrial.TrueNegatives) / total : 0.0;
            var fnRate = (holdoutTrial.TruePositives + holdoutTrial.FalseNegatives) > 0
                ? (double)holdoutTrial.FalseNegatives / (holdoutTrial.TruePositives + holdoutTrial.FalseNegatives)
                : 0.0;
            var fpRate = (holdoutTrial.TrueNegatives + holdoutTrial.FalsePositives) > 0
                ? (double)holdoutTrial.FalsePositives / (holdoutTrial.TrueNegatives + holdoutTrial.FalsePositives)
                : 0.0;
            var p99 = holdoutTrial.P99CycleTimeMs ?? holdoutTrial.CycleTimeMs;
            var cycleOk = criteria.MaxP99CycleTimeMs is null || (p99 is not null && p99.Value <= criteria.MaxP99CycleTimeMs.Value);
            var isAccepted = holdoutAcc >= criteria.MinAccuracy
                && fnRate <= criteria.MaxFalseNegativeRate
                && fpRate <= criteria.MaxFalsePositiveRate
                && cycleOk;

            if (holdoutAcc > bestScore)
            {
                bestScore = holdoutAcc;
                bestWorkflow = tunedWorkflow;
                bestPlanId = activeCandidate.PlanId;
            }

            if (isAccepted)
            {
                iterations.Add(new SolutionIterationRecord(
                    round, activeCandidate.PlanId, activeCandidate.Name, tunedWorkflow,
                    tunedParams, tuningAcc, holdoutAcc,
                    holdoutTrial.FalseNegatives, holdoutTrial.FalsePositives,
                    holdoutTrial.CycleTimeMs, p99,
                    Accepted: true,
                    FailureSummary: "独立数据集验证通过，满足全部验收标准。",
                    FailureAttributions: [],
                    FailureAnalysisSource: "None",
                    Timestamp: _clock.GetUtcNow()));
                accepted = true;
                bestWorkflow = tunedWorkflow;
                bestPlanId = activeCandidate.PlanId;
                break;
            }

            // 8. 未满足验收要求 → 分析失败样本 → 生成候选配方
            var analysis = await _failureAnalyzer.AnalyzeAndRefineAsync(
                tunedWorkflow, holdoutTrial, holdoutOutcomes, quality, criteria, ct).ConfigureAwait(false);

            iterations.Add(new SolutionIterationRecord(
                round, activeCandidate.PlanId, activeCandidate.Name, tunedWorkflow,
                tunedParams, tuningAcc, holdoutAcc,
                holdoutTrial.FalseNegatives, holdoutTrial.FalsePositives,
                holdoutTrial.CycleTimeMs, p99,
                Accepted: false,
                FailureSummary: analysis.Summary,
                FailureAttributions: analysis.Attributions,
                FailureAnalysisSource: analysis.Source,
                Timestamp: _clock.GetUtcNow()));

            if (round < maxIterations)
            {
                currentWorkflow = analysis.RefinedWorkflow;
                var (topoDiff, paramDiff) = WorkflowDiffHelper.ComputeDiff(previousWorkflow, currentWorkflow);
                revisions.Add(new SolutionRevisionEntry(
                    RevisionId: $"rev-{Guid.NewGuid():N}"[..12],
                    Action: "Refined",
                    Actor: request.Actor,
                    Summary: $"第 {round} 轮未达标，基于失败样本生成候选配方：{analysis.RefinementNote}",
                    WorkflowHash: WorkflowDiffHelper.ComputeHash(currentWorkflow),
                    WorkflowSnapshot: currentWorkflow,
                    ParameterDiffs: paramDiff,
                    TopologyDiff: topoDiff,
                    IterationIndex: round,
                    CreatedJobVersion: null,
                    Timestamp: _clock.GetUtcNow()));
                previousWorkflow = currentWorkflow;
            }
        }

        var finalSummary = accepted
            ? $"已完成 {iterations.Count} 轮验证，方案 {bestPlanId} 通过独立数据集验收（准确率 {bestScore:P1}），可进入影子运行与人工批准。"
            : $"已完成 {iterations.Count} 轮自动迭代，最高独立验证准确率 {bestScore:P1}，尚未完全达到验收标准，已保留全部失败样本归因与修改记录供人工复核。";

        return new SolutionIterationReport(
            ParsedRequirement: parsed,
            ImageQuality: quality,
            AlgorithmRecommendations: recommendations,
            AcceptanceCriteria: criteria,
            Iterations: iterations,
            Revisions: revisions,
            Accepted: accepted,
            RecommendedPlanId: bestPlanId,
            RecommendedWorkflow: bestWorkflow,
            Summary: finalSummary);
    }

    private async Task<(WorkflowDefinition TunedWorkflow, IReadOnlyDictionary<string, double> TunedParams, double TuningAccuracy)> SearchParametersAsync(
        string planId,
        string targetNodeId,
        WorkflowDefinition workflow,
        IReadOnlyList<OptimizationDatasetItem> tuningItems,
        CancellationToken ct)
    {
        var node = workflow.Nodes.FirstOrDefault(n => n.Id.Equals(targetNodeId, StringComparison.OrdinalIgnoreCase));
        if (node is null)
            return (workflow, new Dictionary<string, double>(), 0.0);

        var numericParams = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (node.Parameters is not null)
        {
            foreach (var pair in node.Parameters)
            {
                if (pair.Value.ValueKind == JsonValueKind.Number && pair.Value.TryGetDouble(out var v) && double.IsFinite(v))
                    numericParams[pair.Key] = v;
            }
        }

        if (numericParams.Count == 0)
            return (workflow, numericParams, 0.0);

        // 为核心阈值/匹配参数构造轻量搜索网格（最多 6 组候选，保证实时响应）
        var primaryKey = numericParams.Keys.First();
        var baseVal = numericParams[primaryKey];
        var candidateValues = new[]
        {
            baseVal,
            Math.Max(1, Math.Round(baseVal * 0.85, 2)),
            Math.Round(baseVal * 1.15, 2)
        }.Distinct().ToArray();

        WorkflowDefinition bestWf = workflow;
        IReadOnlyDictionary<string, double> bestParams = numericParams;
        var bestAcc = -1.0;

        foreach (var val in candidateValues)
        {
            ct.ThrowIfCancellationRequested();
            var candidateParams = new Dictionary<string, double>(numericParams) { [primaryKey] = val };
            var candidateWf = ApplyParameters(workflow, targetNodeId, candidateParams);
            var adapter = new SampleRunnerAdapter(planId, candidateWf, sampleRunner!);
            var executor = new DatasetTrialExecutor(adapter);
            var trial = await executor.ExecuteAsync(
                $"tune-{planId}-{val}", planId, targetNodeId, candidateParams, tuningItems, ct).ConfigureAwait(false);
            var total = trial.TruePositives + trial.TrueNegatives + trial.FalsePositives + trial.FalseNegatives;
            var acc = total > 0 ? (double)(trial.TruePositives + trial.TrueNegatives) / total : 0.0;
            if (acc > bestAcc)
            {
                bestAcc = acc;
                bestWf = candidateWf;
                bestParams = candidateParams;
            }
        }

        return (bestWf, bestParams, Math.Max(0, bestAcc));
    }

    private static WorkflowDefinition ApplyParameters(
        WorkflowDefinition workflow,
        string nodeId,
        IReadOnlyDictionary<string, double> values)
    {
        var nodes = workflow.Nodes.Select(n =>
        {
            if (!n.Id.Equals(nodeId, StringComparison.OrdinalIgnoreCase)) return n;
            var updated = n.Parameters is null
                ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(n.Parameters, StringComparer.Ordinal);
            foreach (var pair in values)
                updated[pair.Key] = JsonSerializer.SerializeToElement(pair.Value);
            return n with { Parameters = updated };
        }).ToList();
        return workflow with { Nodes = nodes };
    }

    private sealed class SampleRunnerAdapter(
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
