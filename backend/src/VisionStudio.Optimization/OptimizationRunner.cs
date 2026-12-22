using System.Globalization;

namespace VisionStudio.Optimization;

/// <summary>
/// 自动调参闭环编排器：
/// 自然语言需求解析 → 约束校验 → 确定性候选生成 → 隔离数据集批量验证（含基线失败样本分析）
/// → 证据/约束评估 → Pareto 前沿 → 独立验证集复核 → 前后对比报告 → 历史落盘。
/// 全流程不发布配方、不写生产参数、不触发设备动作；采用方案由工程师显式确认。
/// </summary>
public sealed class OptimizationRunner(
    DatasetTrialExecutor executor,
    IOptimizationHistoryStore history,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly HoldoutValidationService _holdout = new(executor);

    public async Task<OptimizationSession> RunAsync(
        OptimizationSessionRequest request,
        IReadOnlyList<OptimizationDatasetItem> items,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(items);
        var sessionId = string.IsNullOrWhiteSpace(request.SessionId)
            ? $"opt-session-{Guid.NewGuid():N}"
            : request.SessionId!;
        var createdAt = _clock.GetUtcNow();
        var normalizedRequest = request with { SessionId = sessionId };

        OptimizationSession Build(OptimizationSessionStatus status, OptimizationReport? report, string? error)
            => new(sessionId, status, normalizedRequest, report, error, createdAt, _clock.GetUtcNow());

        try
        {
            if (string.IsNullOrWhiteSpace(request.NodeId)) throw new ArgumentException("优化节点 NodeId 不能为空。");
            if (string.IsNullOrWhiteSpace(request.DatasetId)) throw new ArgumentException("已标注数据集 DatasetId 不能为空。");
            if (request.Ranges is not { Count: > 0 })
                throw new ArgumentException("优化参数范围不能为空；请为目标节点至少提供一个数值参数范围。");

            var interpretation = ParameterConstraintValidator.ParseRequirement(request.RequirementText, request.ObjectiveOverride);
            if (request.MinCriticalDefectRecall is not null || request.MinDefectRecallByType is { Count: > 0 })
            {
                interpretation = interpretation with
                {
                    Constraints = interpretation.Constraints with
                    {
                        MinCriticalDefectRecall = request.MinCriticalDefectRecall ?? interpretation.Constraints.MinCriticalDefectRecall,
                        MinDefectRecallByType = request.MinDefectRecallByType ?? interpretation.Constraints.MinDefectRecallByType
                    }
                };
            }
            var plan = ParameterSearchPlanner.CreatePlan(request.NodeId, interpretation.Objective, request.Ranges, request.MaxCandidates);
            var planViolations = ParameterConstraintValidator.ValidatePlan(plan);
            if (planViolations.Count > 0)
                throw new ArgumentException("优化计划校验失败：" + string.Join("；", planViolations));

            var valFrac = Math.Clamp(request.HoldoutFraction * 0.5, 0.15, 0.25);
            var finalFrac = Math.Clamp(request.HoldoutFraction * 0.5, 0.15, 0.25);
            var tuningFrac = Math.Max(0.5, 1.0 - valFrac - finalFrac);
            var split = HoldoutValidationService.SplitThreeWay(
                items, tuningFrac, valFrac, finalFrac, request.SplitStrategy, request.SplitSeed);
            if (split.Tuning.Count == 0)
                return await SaveAsync(Build(OptimizationSessionStatus.NoUsableCandidate, null,
                    "数据集为空或全部被划入验证集，无法执行调参。"), CancellationToken.None);

            await history.SaveAsync(Build(OptimizationSessionStatus.Running, null, null), ct);

            var currentParameters = request.CurrentParameters ?? request.Ranges.ToDictionary(
                range => range.Parameter, range => range.Current, StringComparer.Ordinal);
            var baselineValues = request.Ranges.ToDictionary(
                range => range.Parameter,
                range => currentParameters.TryGetValue(range.Parameter, out var value) && double.IsFinite(value) ? value : range.Current,
                StringComparer.Ordinal);
            var baselineCandidate = new OptimizationCandidate("baseline", baselineValues);
            var baselineExecution = await executor.ExecuteDetailedAsync(
                sessionId, "baseline", request.NodeId, baselineValues, split.Tuning, ct, request.ReviewPolicy);
            var baselineEvaluation = CandidateEvaluator.Evaluate(
                interpretation.Objective, interpretation.Constraints, baselineCandidate, baselineExecution.Trial, request.NodeId);

            var warnings = new List<string>(interpretation.Warnings);
            warnings.AddRange(split.Warnings);
            var trials = new Dictionary<string, OptimizationTrial>(StringComparer.Ordinal);
            var evaluations = new Dictionary<string, CandidateEvaluation>(StringComparer.Ordinal);
            foreach (var candidate in plan.Candidates)
            {
                ct.ThrowIfCancellationRequested();
                OptimizationTrial trial;
                if (SameParameters(candidate.Values, baselineValues, request.Ranges))
                {
                    trial = baselineExecution.Trial with { CandidateId = candidate.CandidateId };
                }
                else
                {
                    try
                    {
                        trial = await executor.ExecuteAsync(sessionId, candidate.CandidateId, request.NodeId, candidate.Values, split.Tuning, ct, request.ReviewPolicy);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"候选 {candidate.CandidateId} 执行失败：{ex.Message}");
                        trial = new OptimizationTrial(candidate.CandidateId, ValidationSampleCount: split.Tuning.Count, ExecutionErrors: split.Tuning.Count);
                    }
                }
                trials[candidate.CandidateId] = trial;
                evaluations[candidate.CandidateId] = CandidateEvaluator.Evaluate(
                    interpretation.Objective, interpretation.Constraints, candidate, trial, request.NodeId);
            }

            var ranking = ParameterRanker.Rank(plan, trials.Values.ToArray());
            var rankOrder = ranking.Ranking
                .Select((entry, index) => (entry.CandidateId, Index: index))
                .ToDictionary(item => item.CandidateId, item => item.Index, StringComparer.Ordinal);

            var usable = evaluations.Values.Where(evaluation => evaluation.EligibleForRecommendation).ToArray();
            var paretoIds = ParetoFrontSelector.Select(usable.Select(evaluation =>
                ParetoPoint.FromTrial(evaluation.CandidateId, evaluation.Trial)));
            var pareto = new HashSet<string>(paretoIds, StringComparer.Ordinal);

            var shortlist = usable
                .Where(evaluation => pareto.Contains(evaluation.CandidateId))
                .OrderBy(evaluation => rankOrder.GetValueOrDefault(evaluation.CandidateId, int.MaxValue))
                .ThenBy(evaluation => evaluation.CandidateId, StringComparer.Ordinal)
                .Take(5)
                .ToArray();

            CandidateEvaluation? selectedCandidate = null;
            CandidateEvaluation? recommended = null;
            HoldoutValidationResult? holdoutResult = null;
            HoldoutValidationResult? finalAcceptanceResult = null;
            HoldoutValidationResult? firstHoldout = null;
            var holdoutByCandidate = new Dictionary<string, HoldoutValidationResult>(StringComparer.Ordinal);
            foreach (var candidateEvaluation in shortlist)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = plan.Candidates.Single(item => item.CandidateId == candidateEvaluation.CandidateId);
                var holdout = await _holdout.ValidateAsync(
                    sessionId, request.NodeId, interpretation.Objective, interpretation.Constraints,
                    candidate, split.Validation, ct, request.ReviewPolicy);
                holdoutByCandidate[candidate.CandidateId] = holdout;
                firstHoldout ??= holdout;
                if (holdout.Passed)
                {
                    selectedCandidate = candidateEvaluation;
                    holdoutResult = holdout;
                    break;
                }
            }
            holdoutResult ??= firstHoldout;

            // 三级数据集隔离：最终验收集（FinalAcceptance）绝不参与候选筛选，仅对验证集选出的唯一候选做最终独立验收。
            if (selectedCandidate is not null)
            {
                var finalCandidate = plan.Candidates.Single(item => item.CandidateId == selectedCandidate.CandidateId);
                finalAcceptanceResult = await _holdout.ValidateAsync(
                    sessionId, request.NodeId, interpretation.Objective, interpretation.Constraints,
                    finalCandidate, split.FinalAcceptance, ct, request.ReviewPolicy);
                if (finalAcceptanceResult.Passed)
                {
                    recommended = selectedCandidate;
                }
                else
                {
                    warnings.Add($"最终验收集未通过：{finalAcceptanceResult.Summary}");
                }
            }

            var candidateReports = plan.Candidates
                .OrderBy(candidate => rankOrder.GetValueOrDefault(candidate.CandidateId, int.MaxValue))
                .Select(candidate =>
                {
                    var evaluation = evaluations[candidate.CandidateId];
                    var holdout = holdoutByCandidate.GetValueOrDefault(candidate.CandidateId);
                    return new OptimizationCandidateReport(
                        candidate.CandidateId,
                        candidate.Values,
                        evaluation.EvidenceStatus,
                        evaluation.ConstraintsSatisfied,
                        evaluation.EligibleForRecommendation,
                        pareto.Contains(candidate.CandidateId),
                        holdout?.Performed == true,
                        holdout?.Passed == true,
                        ranking.Ranking.Single(entry => entry.CandidateId == candidate.CandidateId).Score,
                        OptimizationMetricsSnapshot.FromTrial(candidate.CandidateId, evaluation.Trial, evaluation.EvidenceStatus),
                        evaluation.Metrics,
                        evaluation.EvidenceIssues,
                        evaluation.ConstraintViolations);
                })
                .ToArray();

            var baselineMetrics = OptimizationMetricsSnapshot.FromTrial("baseline", baselineExecution.Trial, baselineEvaluation.EvidenceStatus);
            var baselineReport = new OptimizationCandidateReport(
                "baseline", baselineValues, baselineEvaluation.EvidenceStatus,
                baselineEvaluation.ConstraintsSatisfied, baselineEvaluation.EligibleForRecommendation,
                OnParetoFront: false, HoldoutEvaluated: false, HoldoutPassed: false,
                baselineEvaluation.Score, baselineMetrics, baselineEvaluation.Metrics,
                baselineEvaluation.EvidenceIssues, baselineEvaluation.ConstraintViolations);

            var recommendedReport = recommended is null
                ? null
                : candidateReports.Single(report => report.CandidateId == recommended.CandidateId);

            var beforeAfter = recommendedReport is null
                ? []
                : OptimizationBeforeAfter.Build(baselineMetrics, recommendedReport.Metrics);
            var status = recommendedReport is null
                ? OptimizationSessionStatus.NoUsableCandidate
                : OptimizationSessionStatus.AwaitingApproval;
            var reviewPolicyDescription = request.ReviewPolicy.Describe();
            var splitSummary = $"调参集 {split.Tuning.Count} 条 / 验证集 {split.Validation.Count} 条 / 最终验收集 {split.FinalAcceptance.Count} 条（策略={split.Strategy}，独立分组={split.UniqueGroupCount}，种子={split.Seed}）";
            var summary = BuildSummary(
                interpretation, baselineExecution, baselineEvaluation,
                recommendedReport, candidateReports, usable.Length,
                holdoutResult, finalAcceptanceResult, split, warnings, reviewPolicyDescription);
            var report = new OptimizationReport(
                sessionId,
                request.NodeId,
                request.DatasetId,
                request.RequirementText,
                interpretation.Objective,
                interpretation.ObjectiveReason,
                interpretation.Constraints,
                interpretation.RecognizedClauses,
                warnings.Distinct(StringComparer.Ordinal).ToArray(),
                plan,
                ranking,
                baselineReport,
                recommendedReport,
                beforeAfter,
                paretoIds,
                holdoutResult,
                baselineExecution.FailedSamples,
                candidateReports,
                summary,
                _clock.GetUtcNow(),
                request.ReviewPolicy,
                reviewPolicyDescription,
                finalAcceptanceResult,
                split.Strategy,
                splitSummary);

            return await SaveAsync(Build(status, report, null), CancellationToken.None);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TrySaveFailedAsync(Build(OptimizationSessionStatus.Failed, null, "优化任务已取消。"));
            throw;
        }
        catch (Exception ex)
        {
            return await TrySaveFailedAsync(Build(OptimizationSessionStatus.Failed, null, ex.Message));
        }
    }

    private async Task<OptimizationSession> SaveAsync(OptimizationSession session, CancellationToken ct)
    {
        await history.SaveAsync(session, ct);
        return session;
    }

    private async Task<OptimizationSession> TrySaveFailedAsync(OptimizationSession session)
    {
        try { await history.SaveAsync(session, CancellationToken.None); }
        catch { /* 历史存储失败不能掩盖原始优化错误 */ }
        return session;
    }

    private static bool SameParameters(
        IReadOnlyDictionary<string, double> left,
        IReadOnlyDictionary<string, double> right,
        IReadOnlyList<ParameterRange> ranges)
        => ranges.All(range =>
            left.TryGetValue(range.Parameter, out var leftValue)
            && right.TryGetValue(range.Parameter, out var rightValue)
            && Math.Abs(leftValue - rightValue) <= 1e-9);

    private static string BuildSummary(
        OptimizationInterpretation interpretation,
        OptimizationTrialExecution baseline,
        CandidateEvaluation baselineEvaluation,
        OptimizationCandidateReport? recommended,
        IReadOnlyList<OptimizationCandidateReport> candidates,
        int usableCount,
        HoldoutValidationResult? holdout,
        HoldoutValidationResult? finalAcceptance,
        OptimizationThreeWayDatasetSplit split,
        IReadOnlyList<string> warnings,
        string reviewPolicyDescription)
    {
        var failed = baseline.FailedSamples;
        var failedText = failed.Count == 0
            ? "基线未发现失败样本"
            : $"基线失败样本 {failed.Count} 条（漏检 {failed.Count(x => x.ExpectedDisposition == "NG")}，误检 {failed.Count(x => x.ExpectedDisposition == "OK")}）";
        var constraintText = interpretation.Constraints is
        {
            MaxCycleTimeMs: null, MaxP95CycleTimeMs: null, MaxP99CycleTimeMs: null,
            MaxMeasurementStdDevPx: null, MaxMeasurementBiasPx: null, MaxParameterSensitivity: null,
            MinPositiveSamples: null, MinNegativeSamples: null, RequiredDefectTypes: null
        } ? "无硬约束" : string.Join("；", interpretation.RecognizedClauses);
        var warningsText = string.Join("；", warnings.Distinct(StringComparer.Ordinal));

        if (recommended is null)
        {
            var reason = usableCount == 0
                ? "没有候选同时具备有效验证证据并通过全部硬约束"
                : holdout is { Performed: false }
                    ? "缺少可用的验证集样本（独立分组不足），证据不足，无法完成候选筛选"
                    : finalAcceptance is { Performed: false }
                        ? "缺少可用的最终验收集样本（独立分组不足），证据不足"
                        : finalAcceptance is { Passed: false }
                            ? "候选未通过最终独立验收集验收"
                            : "候选未通过验证集复核";
            var detail = warningsText.Length > 0 ? $"。注意：{warningsText}" : string.Empty;
            return $"无可用方案：{reason}。{failedText}；目标={interpretation.Objective}；约束={constraintText}；REVIEW策略={reviewPolicyDescription}；"
                + $"调参集 {split.Tuning.Count} 条 / 验证集 {split.Validation.Count} 条 / 最终验收集 {split.FinalAcceptance.Count} 条（策略={split.Strategy}）；"
                + $"已生成 {candidates.Count} 个候选但全部未通过门禁{detail}。";
        }

        var beforeAfter = OptimizationBeforeAfter.Build(
            OptimizationMetricsSnapshot.FromTrial("baseline", baseline.Trial, baselineEvaluation.EvidenceStatus),
            recommended.Metrics);
        var changes = string.Join("，", beforeAfter
            .Where(row => row.Before != row.After)
            .Take(4)
            .Select(row => $"{row.Metric} {row.Before}→{row.After}"));
        var holdoutText = holdout is { Performed: true, Passed: true }
            ? $"独立验证集 {holdout.ItemCount} 条筛选通过"
            : "独立验证集筛选状态未知";
        var finalText = finalAcceptance is { Performed: true, Passed: true }
            ? $"最终验收集 {finalAcceptance.ItemCount} 条独立验收通过"
            : "最终验收状态未知";
        var approve = "调参集";
        return $"推荐 {recommended.CandidateId}（目标={interpretation.Objective}，约束={constraintText}，REVIEW策略={reviewPolicyDescription}，拆分策略={split.Strategy}）："
            + $"{holdoutText}，{finalText}；"
            + $"{failedText}；{approve}前后变化：{(changes.Length == 0 ? "无差异" : changes)}；"
            + $"证据状态={recommended.EvidenceStatus}，评分={recommended.Score.ToString("0.###", CultureInfo.InvariantCulture)}。"
            + "仅生成候选参数，需工程师确认后才会生成新配方版本。";
    }
}
