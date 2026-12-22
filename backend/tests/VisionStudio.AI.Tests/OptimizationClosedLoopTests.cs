using VisionStudio.Optimization;

namespace VisionStudio.AI.Tests;

/// <summary>
/// P1 AI 自动调参闭环（2026-12-22）：
/// 自然语言目标/约束解析、隔离数据集批量验证、证据/约束评估、Pareto 前沿、
/// 独立验证集复核、前后对比报告与历史持久化。
/// </summary>
public sealed class OptimizationClosedLoopTests
{
    [Fact]
    public void ParseRequirement_ExtractsObjectiveAndEngineeringConstraints()
    {
        var interpretation = ParameterConstraintValidator.ParseRequirement(
            "帮我优化圆拟合节点，优先降低漏检率，单次执行时间不能超过15ms，重复测量标准差小于0.05像素。");

        Assert.Equal(OptimizationObjective.MinimizeFalseNegatives, interpretation.Objective);
        Assert.Equal(15, interpretation.Constraints.MaxP99CycleTimeMs);
        Assert.Equal(0.05, interpretation.Constraints.MaxMeasurementStdDevPx!.Value, 6);
        Assert.NotEmpty(interpretation.RecognizedClauses);
        Assert.Empty(interpretation.Warnings);
    }

    [Fact]
    public void ParseRequirement_SupportsEnglishAndOtherObjectives()
    {
        var falsePositive = ParameterConstraintValidator.ParseRequirement(
            "Optimize fit circle node, prioritize false positive reduction, P99 execution time <= 12 ms, bias less than 0.2 px");
        Assert.Equal(OptimizationObjective.MinimizeFalsePositives, falsePositive.Objective);
        Assert.Equal(12, falsePositive.Constraints.MaxP99CycleTimeMs);
        Assert.Equal(0.2, falsePositive.Constraints.MaxMeasurementBiasPx!.Value, 6);

        var stability = ParameterConstraintValidator.ParseRequirement("优先提高稳定性");
        Assert.Equal(OptimizationObjective.MaximizeStability, stability.Objective);

        var cycle = ParameterConstraintValidator.ParseRequirement("优先缩短节拍，执行时间不超过 15 毫秒");
        Assert.Equal(OptimizationObjective.MinimizeCycleTime, cycle.Objective);
        Assert.Equal(15, cycle.Constraints.MaxP99CycleTimeMs);
    }

    [Fact]
    public void ConstraintValidator_RequiresMetricEvidenceAndAcceptsZeroStdDev()
    {
        var constraints = new OptimizationConstraints(MaxP99CycleTimeMs: 15, MaxMeasurementStdDevPx: 0.05);
        var zeroStd = new OptimizationTrial("ok", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10,
            MeasurementStdDevPx: 0, P99CycleTimeMs: 12);
        var zeroCheck = ParameterConstraintValidator.ValidateTrial(zeroStd, constraints);
        Assert.True(zeroCheck.Passed);
        Assert.Contains(zeroCheck.Checks, check => check.Contains("重复测量标准差", StringComparison.Ordinal));

        var missingStd = zeroStd with { MeasurementStdDevPx = null };
        var missingCheck = ParameterConstraintValidator.ValidateTrial(missingStd, constraints);
        Assert.False(missingCheck.Passed);
        Assert.Contains(missingCheck.Violations, v => v.Contains("重复测量标准差缺少证据", StringComparison.Ordinal));

        var tooSlow = zeroStd with { P99CycleTimeMs = 20 };
        var slowCheck = ParameterConstraintValidator.ValidateTrial(tooSlow, constraints);
        Assert.False(slowCheck.Passed);
        Assert.Contains(slowCheck.Violations, v => v.Contains("P99执行时间", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DatasetTrialExecutor_AggregatesMetricsAndZeroStdDevCorrectly()
    {
        var runner = new SyntheticSampleRunner();
        var executor = new DatasetTrialExecutor(runner);
        var items = Items().Take(4).ToArray();
        // 所有样本测量值完全一致 => 标准差为合法 0，而不是缺失。
        var flatValues = new SyntheticSampleRunner(forceConstantMeasurement: true);
        var flatExecutor = new DatasetTrialExecutor(flatValues);
        var trial = await flatExecutor.ExecuteAsync("s", "c", "node", new Dictionary<string, double> { ["threshold"] = 0.2 }, items, default);
        Assert.Equal(0.0, trial.MeasurementStdDevPx);
        Assert.Equal(4, trial.PositiveSamples + trial.NegativeSamples);
        Assert.NotNull(trial.P95CycleTimeMs);
        Assert.NotNull(trial.P99CycleTimeMs);
        Assert.Null(trial.ParameterSensitivity); // 由调用方/更高层补充，缺失会显式惩罚

        var detailed = await executor.ExecuteDetailedAsync("s", "c", "node", new Dictionary<string, double> { ["threshold"] = 0.8 }, Items(), default);
        Assert.True(detailed.Trial.FalseNegatives > 0);
        Assert.NotEmpty(detailed.FailedSamples);
        Assert.All(detailed.FailedSamples, failed => Assert.Equal("NG", failed.ExpectedDisposition));
    }

    [Fact]
    public void ParetoFrontSelector_ReturnsNonDominatedCandidatesOnly()
    {
        var points = new[]
        {
            new ParetoPoint("a", 0.01, 0.05, 10, 0.04),
            new ParetoPoint("b", 0.05, 0.01, 10, 0.04), // 与 a 互不支配
            new ParetoPoint("c", 0.02, 0.06, 12, 0.05), // 被 a 支配
            new ParetoPoint("d", 0.01, 0.05, 10, 0.04)  // 与 a 完全相同也不互相支配（去重保留 a 之前先到）
        };
        var front = ParetoFrontSelector.Select(points);
        Assert.Contains("a", front);
        Assert.Contains("b", front);
        Assert.DoesNotContain("c", front);
    }

    [Fact]
    public async Task ClosedLoop_RunsFullPipeline_ProducesReportAndPersistsHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-opt-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var history = new OptimizationHistoryStore(root);
            var executor = new DatasetTrialExecutor(new SyntheticSampleRunner());
            var runner = new OptimizationRunner(executor, history);
            var request = new OptimizationSessionRequest(
                NodeId: "circle-1",
                DatasetId: "dataset-1",
                RequirementText: "帮我优化圆拟合节点，优先降低漏检率，单次执行时间不能超过15ms，重复测量标准差小于0.05像素。",
                Ranges: [new ParameterRange("threshold", 0.2, 0.9, 0.1, 0.8)],
                MaxCandidates: 8,
                HoldoutFraction: 0.3,
                CurrentParameters: new Dictionary<string, double> { ["threshold"] = 0.8 });

            var session = await runner.RunAsync(request, Items());

            Assert.Equal(OptimizationSessionStatus.AwaitingApproval, session.Status);
            Assert.Null(session.Error);
            Assert.NotNull(session.Report);
            var report = session.Report!;
            Assert.NotNull(report.Recommended);
            Assert.NotNull(report.Baseline);
            Assert.NotNull(report.Holdout);
            Assert.True(report.Holdout!.Performed);
            Assert.True(report.Holdout.Passed);
            Assert.Equal(report.Recommended!.CandidateId, report.Holdout.CandidateId);
            Assert.Equal(EvaluationEvidenceStatus.Valid, report.Recommended.EvidenceStatus);
            Assert.True(report.Recommended.ConstraintsSatisfied);
            Assert.True(report.Recommended.EligibleForRecommendation);
            Assert.True(report.Recommended.HoldoutPassed);
            Assert.True(report.Recommended.Values["threshold"] < 0.5);
            Assert.NotEmpty(report.ParetoFrontCandidateIds);
            Assert.Contains(report.Recommended.CandidateId, report.ParetoFrontCandidateIds);
            Assert.NotEmpty(report.BaselineFailedSamples);
            Assert.Contains("推荐", report.Summary, StringComparison.Ordinal);
            Assert.Contains("独立验证集", report.Summary, StringComparison.Ordinal);
            Assert.NotEmpty(report.RecognizedClauses);
            Assert.Equal(15, report.Constraints.MaxP99CycleTimeMs);
            Assert.Equal(0.05, report.Constraints.MaxMeasurementStdDevPx!.Value);

            // 前后对比报告包含用户要求的指标表。
            var rows = report.BeforeAfter.ToDictionary(row => row.Metric, row => row);
            Assert.Contains("样本数量", rows.Keys);
            Assert.Contains("漏检数量", rows.Keys);
            Assert.Contains("误检数量", rows.Keys);
            Assert.Contains("测量标准差", rows.Keys);
            Assert.Contains("平均执行时间", rows.Keys);
            Assert.Contains("P99执行时间", rows.Keys);
            Assert.True(ParseNumber(rows["漏检数量"].Before) > ParseNumber(rows["漏检数量"].After));
            Assert.True(rows["测量标准差"].Before.Length > 0 && rows["测量标准差"].After.Length > 0);
            Assert.Equal(report.Candidates.Count, report.Plan.Candidates.Count);
            Assert.All(report.Candidates, candidate => Assert.True(candidate.Values.ContainsKey("threshold")));

            // 历史持久化：会话、报告、候选与采用/拒绝状态都可回查。
            var loaded = await new OptimizationHistoryStore(root).GetAsync(session.SessionId);
            Assert.NotNull(loaded);
            Assert.Equal(OptimizationSessionStatus.AwaitingApproval, loaded!.Status);
            Assert.Equal(report.Recommended.CandidateId, loaded.Report!.Recommended!.CandidateId);
            var listed = await history.ListAsync();
            Assert.Contains(listed, item => item.SessionId == session.SessionId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ClosedLoop_AllCandidatesInvalidOrConstraintViolating_ReportsNoUsablePlan()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-opt-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var history = new OptimizationHistoryStore(root);
            var runner = new OptimizationRunner(new DatasetTrialExecutor(new SyntheticSampleRunner()), history);
            var request = new OptimizationSessionRequest(
                NodeId: "circle-1",
                DatasetId: "dataset-1",
                RequirementText: "优先降低漏检率，重复测量标准差小于0.0001像素",
                Ranges: [new ParameterRange("threshold", 0.2, 0.9, 0.1, 0.8)],
                MaxCandidates: 6,
                HoldoutFraction: 0.3,
                CurrentParameters: new Dictionary<string, double> { ["threshold"] = 0.8 });

            var session = await runner.RunAsync(request, Items());

            Assert.Equal(OptimizationSessionStatus.NoUsableCandidate, session.Status);
            Assert.NotNull(session.Report);
            Assert.Null(session.Report!.Recommended);
            Assert.Contains("无可用方案", session.Report.Summary, StringComparison.Ordinal);
            Assert.Empty(session.Report.BeforeAfter);
            Assert.Null(session.Report.Holdout);
            Assert.All(session.Report.Candidates, candidate => Assert.False(candidate.EligibleForRecommendation));
            Assert.All(session.Report.Candidates, candidate => Assert.False(candidate.ConstraintsSatisfied));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HistoryStore_PersistsDecisionsAtomically()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-opt-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new OptimizationHistoryStore(root);
            var request = new OptimizationSessionRequest("node", "dataset", "优先降低漏检率");
            var session = new OptimizationSession("opt-session-1", OptimizationSessionStatus.AwaitingApproval, request, null, null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            await store.SaveAsync(session);
            var updated = await store.UpdateAsync("opt-session-1", item => item with
            {
                Status = OptimizationSessionStatus.Adopted,
                DecidedBy = "engineer",
                DecidedAt = DateTimeOffset.UtcNow,
                DecisionNote = "reviewed"
            });
            Assert.Equal(OptimizationSessionStatus.Adopted, updated.Status);
            var reloaded = await new OptimizationHistoryStore(root).GetAsync("opt-session-1");
            Assert.NotNull(reloaded);
            Assert.Equal(OptimizationSessionStatus.Adopted, reloaded!.Status);
            Assert.Equal("engineer", reloaded.DecidedBy);
            Assert.Equal("reviewed", reloaded.DecisionNote);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => store.UpdateAsync("missing", item => item));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static double ParseNumber(string text)
        => double.Parse(new string(text.Where(c => char.IsDigit(c) || c is '.' or '-').ToArray()), System.Globalization.CultureInfo.InvariantCulture);

    private static IReadOnlyList<OptimizationDatasetItem> Items()
    {
        var items = new List<OptimizationDatasetItem>();
        var ng = new[] { 0.35, 0.40, 0.45, 0.50, 0.55, 0.60, 0.65, 0.70, 0.75, 0.80 };
        for (var index = 0; index < ng.Length; index++)
        {
            var type = index % 2 == 0 ? "scratch" : "pit";
            items.Add(new OptimizationDatasetItem($"ng-{index}", "NG", [type], $"intensity={ng[index].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}"));
        }
        var ok = new[] { 0.03, 0.055, 0.08, 0.105, 0.13, 0.155, 0.18, 0.205, 0.23, 0.255 };
        for (var index = 0; index < ok.Length; index++)
            items.Add(new OptimizationDatasetItem($"ok-{index}", "OK", null, $"intensity={ok[index].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}"));
        return items;
    }

    /// <summary>
    /// 确定性合成回放：阈值越低越能发现弱缺陷，但测量抖动（标准差）越大；用于验证隔离→评估→约束→Pareto→复核全链路。
    /// </summary>
    private sealed class SyntheticSampleRunner(bool forceConstantMeasurement = false) : IOptimizationSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct)
        {
            var threshold = request.Parameters.TryGetValue("threshold", out var value) ? value : 0.5;
            var intensity = ParseIntensity(request.Item.Note);
            var index = int.TryParse(request.Item.ItemId.Split('-').LastOrDefault(), out var parsed) ? parsed : 0;
            var isNg = intensity >= threshold;
            var actual = isNg ? "NG" : "OK";
            var duration = 8.0 + threshold * 5.0 + (index % 3) * 0.5;
            var noise = forceConstantMeasurement ? 0 : ((index % 3) - 1) * (0.02 + 0.08 * threshold);
            // 测量重复性对象是同一标准件的测量值（围绕 10 的抖动），与缺陷强度无关。
            var measurement = 10.0 + noise;
            const double nominal = 10.0;
            var detected = isNg ? request.Item.DefectTypes ?? ["scratch"] : Array.Empty<string>();
            return Task.FromResult(new OptimizationSampleOutcome(
                request.Item.ItemId,
                request.Item.ExpectedDisposition,
                actual,
                true,
                duration,
                measurement,
                nominal,
                detected,
                null));
        }

        private static double ParseIntensity(string? note)
        {
            if (string.IsNullOrWhiteSpace(note)) return 0;
            var part = note.Split('=', 2).Last();
            return double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
        }
    }
}
