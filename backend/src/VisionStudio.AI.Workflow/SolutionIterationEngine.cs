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
    string Summary,
    int? AdoptedIterationIndex = null,
    IReadOnlyList<string>? EvidenceIssues = null);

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
    public const string SplitSeed = "solution-iteration-v1";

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

        // 4. 三路隔离数据集：调参集仅用于参数搜索，迭代验证集可用于失败反馈，
        //    最终盲测集仅在候选冻结后执行一次，绝不参与调参或失败反馈。
        var datasetItems = request.Samples
            .Select(s => new OptimizationDatasetItem(
                s.SampleId,
                s.ExpectedDisposition,
                s.DefectTypes,
                SourceKind: s.ImageRef is null ? null : "MEDIA",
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
            seed: SplitSeed);
        var tuningItems = split.Tuning;
        var validationItems = split.Validation;
        var finalAcceptanceItems = split.FinalAcceptance;
        var reportEvidenceIssues = new List<string>(split.Warnings);
        if (tuningItems.Count == 0)
            reportEvidenceIssues.Add("empty-tuning-set: 调参集为空，无法执行参数搜索。");
        if (validationItems.Count == 0)
            reportEvidenceIssues.Add("empty-validation-set: 迭代验证集为空，无法评估候选方案。");
        if (finalAcceptanceItems.Count == 0)
            reportEvidenceIssues.Add("empty-final-acceptance-set: 最终盲测集为空，不能宣称独立验收通过。");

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
        SolutionIterationRecord? bestRecord = null;
        SolutionIterationRecord? fallbackRecord = null;
        SolutionIterationRecord? adoptedRecord = null;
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
                var noRunnerRecord = new SolutionIterationRecord(
                    round, activeCandidate.PlanId, activeCandidate.Name, currentWorkflow,
                    new Dictionary<string, double>(), null, null, 0, 0, null, null,
                    Accepted: false,
                    FailureSummary: "未提供真实图像执行器，无法运行在线/离线样本验证。",
                    FailureAttributions: [],
                    FailureAnalysisSource: "None",
                    Timestamp: _clock.GetUtcNow(),
                    WorkflowHash: WorkflowDiffHelper.ComputeHash(currentWorkflow));
                iterations.Add(noRunnerRecord);
                reportEvidenceIssues.Add("missing-sample-runner: 未提供真实图像执行器，无法形成独立验收证据。");
                bestRecord = noRunnerRecord;
                break;
            }

            if (tuningItems.Count == 0 || validationItems.Count == 0)
            {
                var insufficientRecord = new SolutionIterationRecord(
                    round, activeCandidate.PlanId, activeCandidate.Name, currentWorkflow,
                    new Dictionary<string, double>(), null, null, 0, 0, null, null,
                    Accepted: false,
                    FailureSummary: "证据不足：" + string.Join("；", reportEvidenceIssues),
                    FailureAttributions: [],
                    FailureAnalysisSource: "None",
                    Timestamp: _clock.GetUtcNow(),
                    WorkflowHash: WorkflowDiffHelper.ComputeHash(currentWorkflow));
                iterations.Add(insufficientRecord);
                bestRecord = insufficientRecord;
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

            // 7. 迭代验证集评估（允许用于失败反馈，不触碰最终盲测集）
            var validationOutcomes = new List<OptimizationSampleOutcome>();
            var validationAdapter = new SampleRunnerAdapter(activeCandidate.PlanId, tunedWorkflow, sampleRunner, validationOutcomes);
            var validationExecutor = new DatasetTrialExecutor(validationAdapter);
            var validationTrial = await validationExecutor.ExecuteAsync(
                $"sol-validation-{round}", activeCandidate.PlanId, activeCandidate.PrimaryTuneNodeId,
                new Dictionary<string, double>(), validationItems, ct, ReviewDispositionPolicy.ExcludeFromJudged)
                .ConfigureAwait(false);
            var validationMetrics = SolutionAcceptanceEvaluator.Evaluate(validationOutcomes, validationTrial, "validation");
            var validationPassed = SolutionAcceptanceEvaluator.MeetsAcceptance(validationMetrics, criteria);
            var tunedWorkflowHash = WorkflowDiffHelper.ComputeHash(tunedWorkflow);

            SolutionIterationRecord RunRecord(
                bool runAccepted,
                string failureSummary,
                IReadOnlyList<FailureSampleAttribution> attributions,
                string analysisSource,
                SolutionSetMetrics? finalMetrics)
                => new(
                    round,
                    activeCandidate.PlanId,
                    activeCandidate.Name,
                    tunedWorkflow,
                    tunedParams,
                    tuningAcc,
                    validationMetrics.JudgedAccuracy,
                    validationMetrics.FalseNegatives,
                    validationMetrics.FalsePositives,
                    validationTrial.CycleTimeMs,
                    validationMetrics.P99CycleTimeMs,
                    Accepted: runAccepted,
                    FailureSummary: failureSummary,
                    FailureAttributions: attributions,
                    FailureAnalysisSource: analysisSource,
                    Timestamp: _clock.GetUtcNow(),
                    ValidationMetrics: validationMetrics,
                    FinalAcceptanceMetrics: finalMetrics,
                    WorkflowHash: tunedWorkflowHash);

            if (!validationPassed)
            {
                if (validationMetrics.EvidenceIssues.Count > 0)
                {
                    var evidenceRecord = RunRecord(
                        false,
                        "证据不足：" + string.Join("；", validationMetrics.EvidenceIssues),
                        [], "None", null);
                    iterations.Add(evidenceRecord);
                    fallbackRecord = PickBetterFallback(fallbackRecord, evidenceRecord);
                    break;
                }

                // 8. 未满足验收要求 → 仅基于迭代验证集失败样本生成候选配方
                var analysis = await _failureAnalyzer.AnalyzeAndRefineAsync(
                    tunedWorkflow, validationTrial, validationOutcomes, quality, criteria, ct).ConfigureAwait(false);
                var failedRecord = RunRecord(false, analysis.Summary, analysis.Attributions, analysis.Source, null);
                iterations.Add(failedRecord);
                fallbackRecord = PickBetterFallback(fallbackRecord, failedRecord);

                if (round < maxIterations)
                {
                    currentWorkflow = analysis.RefinedWorkflow;
                    var (topoDiff, paramDiff) = WorkflowDiffHelper.ComputeDiff(previousWorkflow, currentWorkflow);
                    revisions.Add(new SolutionRevisionEntry(
                        RevisionId: $"rev-{Guid.NewGuid():N}"[..12],
                        Action: "Refined",
                        Actor: request.Actor,
                        Summary: $"第 {round} 轮未达标，基于迭代验证失败样本生成候选配方：{analysis.RefinementNote}",
                        WorkflowHash: WorkflowDiffHelper.ComputeHash(currentWorkflow),
                        WorkflowSnapshot: currentWorkflow,
                        ParameterDiffs: paramDiff,
                        TopologyDiff: topoDiff,
                        IterationIndex: round,
                        CreatedJobVersion: null,
                        Timestamp: _clock.GetUtcNow()));
                    previousWorkflow = currentWorkflow;
                }
                continue;
            }

            // 9. 迭代验证通过 → 冻结候选，最终盲测集仅执行一次且不参与反馈
            if (finalAcceptanceItems.Count == 0)
            {
                var emptyFinalRecord = RunRecord(
                    false,
                    "独立验证通过，但证据不足：最终盲测集为空，不能宣称独立验收通过。",
                    [], "None", null);
                iterations.Add(emptyFinalRecord);
                bestRecord = emptyFinalRecord;
                break;
            }

            var finalOutcomes = new List<OptimizationSampleOutcome>();
            var finalAdapter = new SampleRunnerAdapter(activeCandidate.PlanId, tunedWorkflow, sampleRunner, finalOutcomes);
            var finalExecutor = new DatasetTrialExecutor(finalAdapter);
            var finalTrial = await finalExecutor.ExecuteAsync(
                $"sol-final-{round}", activeCandidate.PlanId, activeCandidate.PrimaryTuneNodeId,
                new Dictionary<string, double>(), finalAcceptanceItems, ct, ReviewDispositionPolicy.ExcludeFromJudged)
                .ConfigureAwait(false);
            var finalMetrics = SolutionAcceptanceEvaluator.Evaluate(finalOutcomes, finalTrial, "final-acceptance");
            var finalPassed = SolutionAcceptanceEvaluator.MeetsAcceptance(finalMetrics, criteria);

            if (finalPassed)
            {
                var acceptedRecord = RunRecord(
                    true,
                    $"迭代验证与最终盲测通过（{SolutionAcceptanceEvaluator.Describe(finalMetrics)}）。",
                    [], "None", finalMetrics);
                iterations.Add(acceptedRecord);
                accepted = true;
                adoptedRecord = acceptedRecord;
                bestRecord = acceptedRecord;
                break;
            }

            var finalFailureSummary = finalMetrics.EvidenceIssues.Count > 0
                ? "最终盲测证据不足：" + string.Join("；", finalMetrics.EvidenceIssues)
                : $"最终盲测未通过验收标准（{SolutionAcceptanceEvaluator.Describe(finalMetrics)}）。";
            var finalFailedRecord = RunRecord(false, finalFailureSummary, [], "None", finalMetrics);
            iterations.Add(finalFailedRecord);
            bestRecord = finalFailedRecord;
            break;
        }

        bestRecord ??= fallbackRecord;
        var bestWorkflow = bestRecord?.Workflow;
        var bestPlanId = bestRecord?.PlanId;
        var allEvidenceIssues = reportEvidenceIssues
            .Concat(iterations.SelectMany(record =>
                (record.ValidationMetrics?.EvidenceIssues ?? [])
                .Concat(record.FinalAcceptanceMetrics?.EvidenceIssues ?? [])))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        string finalSummary;
        if (accepted && adoptedRecord is not null)
        {
            var adoptedMetrics = adoptedRecord.FinalAcceptanceMetrics ?? adoptedRecord.ValidationMetrics;
            finalSummary = $"第 {adoptedRecord.IterationIndex} 轮方案 {adoptedRecord.PlanId} 已通过迭代验证与最终盲测验收"
                + (adoptedMetrics is null ? "。" : $"（最终盲测：{SolutionAcceptanceEvaluator.Describe(adoptedMetrics)}）。")
                + " 可进入影子运行与人工批准。";
        }
        else
        {
            var issueText = allEvidenceIssues.Length > 0 ? $" 证据不足/阻断项：{string.Join("；", allEvidenceIssues)}" : string.Empty;
            finalSummary = $"已完成 {iterations.Count} 轮自动迭代，尚未通过独立验收"
                + (bestRecord is null || bestRecord.ValidationMetrics is null
                    ? "。"
                    : $"（最高迭代验证：{SolutionAcceptanceEvaluator.Describe(bestRecord.ValidationMetrics)}）。")
                + issueText
                + " 已保留全部失败样本归因与修改记录供人工复核。";
        }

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
            Summary: finalSummary,
            AdoptedIterationIndex: adoptedRecord?.IterationIndex,
            EvidenceIssues: allEvidenceIssues);
    }

    private static SolutionIterationRecord PickBetterFallback(SolutionIterationRecord? current, SolutionIterationRecord next)
    {
        if (current is null) return next;
        var currentScore = current.ValidationMetrics?.JudgedAccuracy;
        var nextScore = next.ValidationMetrics?.JudgedAccuracy;
        return nextScore is { } score && (currentScore is not { } existing || score > existing) ? next : current;
    }

    private async Task<(WorkflowDefinition TunedWorkflow, IReadOnlyDictionary<string, double> TunedParams, double? TuningAccuracy)> SearchParametersAsync(
        string planId,
        string targetNodeId,
        WorkflowDefinition workflow,
        IReadOnlyList<OptimizationDatasetItem> tuningItems,
        CancellationToken ct)
    {
        if (tuningItems.Count == 0)
            return (workflow, new Dictionary<string, double>(), null);

        var node = workflow.Nodes.FirstOrDefault(n => n.Id.Equals(targetNodeId, StringComparison.OrdinalIgnoreCase));
        if (node is null)
            return (workflow, new Dictionary<string, double>(), null);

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
            return (workflow, numericParams, null);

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
        double? bestAcc = null;

        foreach (var val in candidateValues)
        {
            ct.ThrowIfCancellationRequested();
            var candidateParams = new Dictionary<string, double>(numericParams) { [primaryKey] = val };
            var candidateWf = ApplyParameters(workflow, targetNodeId, candidateParams);
            var adapter = new SampleRunnerAdapter(planId, candidateWf, sampleRunner!);
            var executor = new DatasetTrialExecutor(adapter);
            var trial = await executor.ExecuteAsync(
                $"tune-{planId}-{val}", planId, targetNodeId, candidateParams, tuningItems, ct,
                ReviewDispositionPolicy.ExcludeFromJudged).ConfigureAwait(false);
            var total = trial.TruePositives + trial.TrueNegatives + trial.FalsePositives + trial.FalseNegatives;
            double? acc = total > 0 ? (double)(trial.TruePositives + trial.TrueNegatives) / total : null;
            if (acc is { } value && (bestAcc is null || value > bestAcc))
            {
                bestAcc = value;
                bestWf = candidateWf;
                bestParams = candidateParams;
            }
        }

        return (bestWf, bestParams, bestAcc);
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
