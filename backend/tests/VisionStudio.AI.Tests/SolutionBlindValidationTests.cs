using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Workflow;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Tests;

/// <summary>
/// Batch 2 回归：AI 方案迭代的三路数据隔离、最终盲测一次性使用、
/// 证据不足（缺类别/空组/覆盖率不足）阻断以及采纳轮次绑定。
/// </summary>
public sealed class SolutionBlindValidationTests
{
    private const string Requirement =
        "检测连接器是否存在缺针、歪针、针脚高度不一致以及塑料壳体破损，允许10度旋转，节拍小于100ms。";

    [Fact]
    public void Evaluate_OnlyOkSamples_ReportsMissingNgAndFailsAcceptance()
    {
        var outcomes = Enumerable.Range(0, 10)
            .Select(i => new OptimizationSampleOutcome($"ok-{i}", "OK", "OK", Success: true, DurationMs: 20))
            .ToArray();

        var metrics = SolutionAcceptanceEvaluator.Evaluate(outcomes, new OptimizationTrial("candidate-1"), "validation");

        Assert.Equal(10, metrics.JudgedCount);
        Assert.Equal(1.0, metrics.JudgedAccuracy);
        Assert.Null(metrics.FalseNegativeRate);
        Assert.Contains(metrics.EvidenceIssues, issue => issue.Contains("missing-ng-samples", StringComparison.Ordinal));
        Assert.False(SolutionAcceptanceEvaluator.MeetsAcceptance(metrics, Criteria()));
    }

    [Fact]
    public async Task RunAsync_OnlyOkSamples_DoesNotClaimAcceptance()
    {
        var samples = Enumerable.Range(0, 15)
            .Select(i => new SolutionSampleInput($"ok-{i}", "OK", ProductSerialNumber: $"SN-OK-{i}"))
            .ToArray();
        var executed = new List<string>();
        var engine = new SolutionIterationEngine(
            sampleRunner: new DelegateRunner((item, _) =>
            {
                executed.Add(item.ItemId);
                return item.ExpectedDisposition;
            }),
            qualityAnalyzer: new NullSampleImageQualityAnalyzer());

        var report = await engine.RunAsync(Request(samples));

        var split = SplitFor(samples);
        Assert.NotEmpty(split.FinalAcceptance);
        Assert.False(report.Accepted);
        Assert.Null(report.AdoptedIterationIndex);
        Assert.DoesNotContain(report.Iterations, iteration => iteration.Accepted);
        Assert.Contains(report.EvidenceIssues!, issue => issue.Contains("missing-ng-samples", StringComparison.Ordinal));
        // 迭代验证阶段已因缺 NG 证据被阻断，最终盲测集不应被执行。
        Assert.DoesNotContain(executed, id => split.FinalAcceptance.Any(item => item.ItemId == id));
    }

    [Theory]
    [InlineData(DatasetSplitStrategy.ByItem)]
    [InlineData(DatasetSplitStrategy.ByProductSerialNumber)]
    public void SplitThreeWay_SharedSerialBatchCaptureGroupAndHash_NeverCrossSets(DatasetSplitStrategy strategy)
    {
        var items = new[]
        {
            Item("ok-a", "OK", serial: "SN-1"),
            Item("ok-b", "OK", serial: "SN-1"),
            Item("ok-c", "OK", serial: "SN-2", batch: "B-1"),
            Item("ok-d", "OK", serial: "SN-3", batch: "B-1"),
            Item("ok-e", "OK", serial: "SN-4", capture: "CG-1"),
            Item("ok-f", "OK", serial: "SN-5", capture: "CG-1"),
            Item("ok-g", "OK", serial: "SN-6", hash: "H-1"),
            Item("ok-h", "OK", serial: "SN-7", hash: "H-1"),
            Item("ng-a", "NG", serial: "SN-8"),
            Item("ng-b", "NG", serial: "SN-9"),
            Item("ng-c", "NG", serial: "SN-10"),
            Item("ng-d", "NG", serial: "SN-11"),
        };

        var split = HoldoutValidationService.SplitThreeWay(
            items, 0.6, 0.2, 0.2, strategy, SolutionIterationEngine.SplitSeed);

        var all = split.Tuning.Concat(split.Validation).Concat(split.FinalAcceptance).ToArray();
        Assert.Equal(items.Length, all.Length);
        Assert.Equal(items.Length, all.Select(i => i.ItemId).Distinct(StringComparer.Ordinal).Count());

        var placement = all.ToDictionary(
            i => i.ItemId,
            i => split.Tuning.Any(x => x.ItemId == i.ItemId) ? "tuning"
                : split.Validation.Any(x => x.ItemId == i.ItemId) ? "validation"
                : "final",
            StringComparer.Ordinal);

        Assert.Equal(placement["ok-a"], placement["ok-b"]);
        Assert.Equal(placement["ok-c"], placement["ok-d"]);
        Assert.Equal(placement["ok-e"], placement["ok-f"]);
        Assert.Equal(placement["ok-g"], placement["ok-h"]);
    }

    [Fact]
    public async Task RunAsync_TooFewGroupsForFinalBlindSet_ReportsInsufficientEvidence()
    {
        var samples = new[]
        {
            new SolutionSampleInput("ok-1", "OK", ProductSerialNumber: "SN-OK-1"),
            new SolutionSampleInput("ok-2", "OK", ProductSerialNumber: "SN-OK-2"),
            new SolutionSampleInput("ng-1", "NG", DefectTypes: ["missing-pin"], ProductSerialNumber: "SN-NG-1"),
            new SolutionSampleInput("ng-2", "NG", DefectTypes: ["missing-pin"], ProductSerialNumber: "SN-NG-2"),
        };
        var split = SplitFor(samples);
        Assert.NotEmpty(split.Tuning);
        Assert.NotEmpty(split.Validation);
        Assert.Empty(split.FinalAcceptance);

        var engine = new SolutionIterationEngine(
            sampleRunner: new DelegateRunner((item, _) => item.ExpectedDisposition),
            qualityAnalyzer: new NullSampleImageQualityAnalyzer());

        var report = await engine.RunAsync(Request(samples));

        Assert.False(report.Accepted);
        Assert.Null(report.AdoptedIterationIndex);
        Assert.Single(report.Iterations);
        Assert.Contains("最终盲测集为空", report.Iterations[0].FailureSummary);
        Assert.Contains(report.EvidenceIssues!, issue => issue.Contains("empty-final-acceptance-set", StringComparison.Ordinal));
    }

    [Fact]
    public void Evaluate_OneJudgedOutOfHundred_ReportsCoverageInsufficient()
    {
        var outcomes = new List<OptimizationSampleOutcome>();
        for (var i = 0; i < 50; i++)
        {
            var expected = "OK";
            outcomes.Add(i == 0
                ? new OptimizationSampleOutcome($"ok-{i}", expected, "OK", Success: true, DurationMs: 10)
                : Unresolved($"ok-{i}", expected, i));
        }
        for (var i = 0; i < 50; i++)
            outcomes.Add(Unresolved($"ng-{i}", "NG", i + 50));

        var metrics = SolutionAcceptanceEvaluator.Evaluate(outcomes, new OptimizationTrial("candidate-1"), "validation");

        Assert.Equal(100, metrics.SampleCount);
        Assert.Equal(1, metrics.JudgedCount);
        Assert.Equal(0.01, metrics.Coverage!.Value, 6);
        Assert.True(metrics.ReviewCount > 0);
        Assert.True(metrics.ErrorCount > 0);
        Assert.Contains(metrics.EvidenceIssues, issue => issue.Contains("unjudged-samples", StringComparison.Ordinal));
        Assert.False(SolutionAcceptanceEvaluator.MeetsAcceptance(metrics, Criteria()));
    }

    [Fact]
    public async Task RunAsync_MostlyUnjudgedValidationSet_BlocksAcceptance()
    {
        var samples = BuildSamples(50, 50);
        var split = SplitFor(samples);
        var judgedId = split.Validation[0].ItemId;
        var executed = new List<string>();
        var engine = new SolutionIterationEngine(
            sampleRunner: new DelegateRunner((item, _) =>
            {
                executed.Add(item.ItemId);
                return item.ItemId == judgedId ? item.ExpectedDisposition : "REVIEW";
            }),
            qualityAnalyzer: new NullSampleImageQualityAnalyzer());

        var report = await engine.RunAsync(Request(samples));

        Assert.False(report.Accepted);
        Assert.Null(report.AdoptedIterationIndex);
        Assert.Single(report.Iterations);
        var metrics = report.Iterations[0].ValidationMetrics!;
        Assert.Equal(split.Validation.Count, metrics.SampleCount);
        Assert.Equal(1, metrics.JudgedCount);
        Assert.Equal(1.0 / split.Validation.Count, metrics.Coverage!.Value, 6);
        Assert.Contains(metrics.EvidenceIssues, issue => issue.Contains("unjudged-samples", StringComparison.Ordinal));
        Assert.Contains(report.EvidenceIssues!, issue => issue.Contains("unjudged-samples", StringComparison.Ordinal));
        Assert.DoesNotContain(executed, id => split.FinalAcceptance.Any(item => item.ItemId == id));
    }

    [Fact]
    public async Task RunAsync_AdoptedReportBindsSecondRound_AndFinalBlindSetRunsOnce()
    {
        var samples = BuildSamples(50, 50);
        var split = SplitFor(samples);
        Assert.Equal(30, split.Tuning.Count(i => i.ExpectedDisposition == "OK"));
        Assert.Equal(10, split.Validation.Count(i => i.ExpectedDisposition == "OK"));
        Assert.Equal(10, split.Validation.Count(i => i.ExpectedDisposition == "NG"));
        Assert.Equal(20, split.FinalAcceptance.Count);

        var validationOk = split.Validation
            .Where(i => i.ExpectedDisposition == "OK")
            .Select(i => i.ItemId)
            .ToArray();
        var validationNg = split.Validation
            .Where(i => i.ExpectedDisposition == "NG")
            .Select(i => i.ItemId)
            .ToArray();
        var validationIds = split.Validation.Select(i => i.ItemId).ToHashSet(StringComparer.Ordinal);
        var finalIds = split.FinalAcceptance.Select(i => i.ItemId).ToHashSet(StringComparer.Ordinal);
        var falsePositiveIds = validationOk.Take(2).ToHashSet(StringComparer.Ordinal);
        var falseNegativeId = validationNg[0];

        var calls = new List<(string ItemId, double Threshold)>();
        var engine = new SolutionIterationEngine(
            sampleRunner: new DelegateRunner((item, workflow) =>
            {
                var threshold = ReadThreshold(workflow);
                calls.Add((item.ItemId, threshold));
                var expected = item.ExpectedDisposition;
                if (threshold <= 65)
                {
                    // 第 2 轮：高灵敏度零漏放，但验证集前 2 个 OK 误检（准确率 90%，低于第 1 轮 95%）。
                    return expected == "OK" && falsePositiveIds.Contains(item.ItemId) ? "NG" : expected;
                }

                // 第 1 轮（及调参阶段 >65 的候选）：验证集仅 1 个 NG 漏放，其余正确（准确率 95%）。
                if (expected == "NG")
                {
                    return item.ItemId == falseNegativeId
                        ? "OK"
                        : validationIds.Contains(item.ItemId) ? "NG" : "OK";
                }
                return "OK";
            }),
            qualityAnalyzer: new DepthReadyQualityAnalyzer());

        var report = await engine.RunAsync(Request(samples, Criteria(), maxIterations: 3));

        Assert.True(report.Accepted);
        Assert.Equal(2, report.Iterations.Count);
        Assert.Equal(2, report.AdoptedIterationIndex);

        var round1 = report.Iterations[0];
        Assert.False(round1.Accepted);
        Assert.Equal(0.95, round1.ValidationMetrics!.JudgedAccuracy!.Value, 6);
        Assert.Equal(1, round1.ValidationMetrics.FalseNegatives);
        Assert.Null(round1.FinalAcceptanceMetrics);

        var round2 = report.Iterations[1];
        Assert.True(round2.Accepted);
        Assert.Equal(0.90, round2.ValidationMetrics!.JudgedAccuracy!.Value, 6);
        Assert.Equal(0, round2.ValidationMetrics.FalseNegatives);
        Assert.NotNull(round2.FinalAcceptanceMetrics);
        Assert.Equal(1.0, round2.FinalAcceptanceMetrics!.JudgedAccuracy!.Value, 6);

        // 采纳报告绑定第 2 轮的参数、哈希与指标，而不是历史最高准确率（第 1 轮 95%）。
        var recommendedHash = WorkflowDiffHelper.ComputeHash(report.RecommendedWorkflow!);
        Assert.Equal(round2.WorkflowHash, recommendedHash);
        Assert.NotEqual(round1.WorkflowHash, recommendedHash);
        Assert.Equal(85.0, ReadThreshold(round1.Workflow!), 3);
        Assert.Equal(55.0, ReadThreshold(report.RecommendedWorkflow!), 3);
        Assert.Contains("第 2 轮", report.Summary);
        Assert.DoesNotContain("95.0%", report.Summary);

        // 最终盲测集仅在冻结后执行一次；迭代验证集可在两轮反馈中重复使用。
        foreach (var id in finalIds)
            Assert.Single(calls, call => call.ItemId == id);
        foreach (var id in validationIds)
            Assert.Equal(2, calls.Count(call => call.ItemId == id));
        Assert.All(
            calls.Where(call => finalIds.Contains(call.ItemId)),
            call => Assert.True(call.Threshold <= 65 + 1e-6));
    }

    [Fact]
    public async Task RunAsync_PreservesTraceSourceKind_KeepsProductGroupsTogether_AndIsolatesBlindImagesFromQualityAnalysis()
    {
        // 每件产品 2 张图像（同一 ProductSerialNumber + CaptureGroupId），确保同件产品不会跨集合。
        var samples = new List<SolutionSampleInput>();
        for (var p = 0; p < 24; p++)
        {
            var disposition = p < 12 ? "OK" : "NG";
            var sn = $"SN-PROD-{p}";
            var group = $"GRP-{p}";
            var defects = disposition == "NG" ? new[] { "missing-pin" } : null;
            samples.Add(new SolutionSampleInput(
                $"{sn}-a", disposition, ImageRef: $"trace-run-{p}-a", DefectTypes: defects,
                ProductSerialNumber: sn, ProductionBatch: $"B-{p / 2}", CaptureGroupId: group, SourceKind: "TRACE"));
            samples.Add(new SolutionSampleInput(
                $"{sn}-b", disposition, ImageRef: $"trace-run-{p}-b", DefectTypes: defects,
                ProductSerialNumber: sn, ProductionBatch: $"B-{p / 2}", CaptureGroupId: group, SourceKind: "TRACE"));
        }

        var datasetItems = samples.Select(s => new OptimizationDatasetItem(
            s.SampleId, s.ExpectedDisposition, s.DefectTypes,
            SourceKind: s.SourceKind, SourceRef: s.ImageRef,
            ProductSerialNumber: s.ProductSerialNumber, CaptureGroupId: s.CaptureGroupId, ProductionBatch: s.ProductionBatch)).ToArray();
        var split = HoldoutValidationService.SplitThreeWay(
            datasetItems, 0.6, 0.2, 0.2, DatasetSplitStrategy.ByProductSerialNumber, SolutionIterationEngine.SplitSeed);

        // 验证同件产品的多张图像不会跨集合
        var tuningSns = split.Tuning.Select(i => i.ProductSerialNumber).ToHashSet();
        var valSns = split.Validation.Select(i => i.ProductSerialNumber).ToHashSet();
        var finalSns = split.FinalAcceptance.Select(i => i.ProductSerialNumber).ToHashSet();
        Assert.NotEmpty(split.Tuning);
        Assert.NotEmpty(split.Validation);
        Assert.NotEmpty(split.FinalAcceptance);
        Assert.Empty(tuningSns.Intersect(valSns));
        Assert.Empty(tuningSns.Intersect(finalSns));
        Assert.Empty(valSns.Intersect(finalSns));

        var blindIds = split.FinalAcceptance.Select(i => i.ItemId).ToHashSet(StringComparer.Ordinal);
        var observedSourceKinds = new List<string?>();
        var qualitySpy1 = new SpyQualityAnalyzer(blindIds, blindPoisonContrast: 18);
        var engine1 = new SolutionIterationEngine(
            sampleRunner: new SourceKindSpyRunner(observedSourceKinds),
            qualityAnalyzer: qualitySpy1);

        var imageInputs1 = samples.Select(s => new SampleImageInput(s.SampleId, s.ExpectedDisposition, FilePath: s.ImageRef)).ToArray();
        var report1 = await engine1.RunAsync(new SolutionIterationRequest(
            Requirement: "检测连接器缺针。",
            Samples: samples,
            ImageInputs: imageInputs1,
            CameraId: "cam-1",
            AcceptanceCriteria: Criteria(),
            MaxIterations: 1));

        // 1. TRACE 来源类型完整保留，未被覆写为 MEDIA
        Assert.NotEmpty(observedSourceKinds);
        Assert.All(observedSourceKinds, kind => Assert.Equal("TRACE", kind));

        // 2. 图像质量分析仅接收调参集样本，绝不包含盲测集样本
        Assert.DoesNotContain(qualitySpy1.AnalyzedSampleIds, id => blindIds.Contains(id));

        // 3. 修改盲测集图像特征后，调参集质量分析、算法推荐与候选参数完全不变
        var qualitySpy2 = new SpyQualityAnalyzer(blindIds, blindPoisonContrast: 2);
        var engine2 = new SolutionIterationEngine(
            sampleRunner: new SourceKindSpyRunner([]),
            qualityAnalyzer: qualitySpy2);
        var report2 = await engine2.RunAsync(new SolutionIterationRequest(
            Requirement: "检测连接器缺针。",
            Samples: samples,
            ImageInputs: imageInputs1,
            CameraId: "cam-1",
            AcceptanceCriteria: Criteria(),
            MaxIterations: 1));

        Assert.Equal(report1.ImageQuality.AverageContrast, report2.ImageQuality.AverageContrast);
        Assert.Equal(report1.AlgorithmRecommendations.Count, report2.AlgorithmRecommendations.Count);
        Assert.Equal(report1.Iterations[0].ParameterValues, report2.Iterations[0].ParameterValues);
        Assert.Equal(
            report1.Iterations[0].Workflow.Nodes.Select(n => $"{n.Id}:{n.Type}"),
            report2.Iterations[0].Workflow.Nodes.Select(n => $"{n.Id}:{n.Type}"));
    }

    [Fact]
    public void EvaluateRegression_AllReviewSamples_ReturnsInsufficientEvidence_NotPassed()
    {
        var outcomes = Enumerable.Range(0, 100)
            .Select(i => new OptimizationSampleOutcome($"s-{i}", i < 50 ? "OK" : "NG", "REVIEW", Success: true, DurationMs: 10))
            .ToArray();
        var trial = new OptimizationTrial("reg-1", P99CycleTimeMs: 15);

        var (status, metrics, _, _) = SolutionAcceptanceEvaluator.EvaluateRegression("Completed", outcomes, trial);

        Assert.Equal(AiRegressionStatuses.InsufficientEvidence, status);
        Assert.Equal(0, metrics.JudgedCount);
        Assert.Equal(100, metrics.ReviewCount);
    }

    [Fact]
    public void EvaluateRegression_CoversPendingReviewTimeoutCancelledAndPassed()
    {
        var trial = new OptimizationTrial("reg-2", P99CycleTimeMs: 15);
        var pendingOutcomes = new[]
        {
            new OptimizationSampleOutcome("ok-1", "OK", "OK", true, 10),
            new OptimizationSampleOutcome("ng-1", "NG", "NG", true, 10),
            new OptimizationSampleOutcome("rev-1", "NG", "REVIEW", true, 10)
        };
        Assert.Equal(AiRegressionStatuses.PendingReview,
            SolutionAcceptanceEvaluator.EvaluateRegression("Completed", pendingOutcomes, trial).Status);

        var passOutcomes = new[]
        {
            new OptimizationSampleOutcome("ok-1", "OK", "OK", true, 10),
            new OptimizationSampleOutcome("ng-1", "NG", "NG", true, 10)
        };
        Assert.Equal(AiRegressionStatuses.Passed,
            SolutionAcceptanceEvaluator.EvaluateRegression("Completed", passOutcomes, trial).Status);
        Assert.Equal(AiRegressionStatuses.Timeout,
            SolutionAcceptanceEvaluator.EvaluateRegression("Running", passOutcomes, trial).Status);
        Assert.Equal(AiRegressionStatuses.Cancelled,
            SolutionAcceptanceEvaluator.EvaluateRegression("Cancelled", passOutcomes, trial).Status);
    }

    [Fact]
    public void EvaluateRegression_BaselineMissedA_CandidateCaughtAButMissedB_FailsWithNewFalseNegative()
    {
        var baseline = new[]
        {
            new OptimizationSampleOutcome("OK-1", "OK", "OK", true, 10),
            new OptimizationSampleOutcome("A", "NG", "OK", true, 10), // 基线漏检 A
            new OptimizationSampleOutcome("B", "NG", "NG", true, 10)  // 基线检出 B
        };
        var candidate = new[]
        {
            new OptimizationSampleOutcome("OK-1", "OK", "OK", true, 10),
            new OptimizationSampleOutcome("A", "NG", "NG", true, 10), // 候选检出 A
            new OptimizationSampleOutcome("B", "NG", "OK", true, 10)  // 候选新增漏检 B（总漏检数仍为 1）
        };
        var trial = new OptimizationTrial("reg-diff", P99CycleTimeMs: 12);
        var criteria = new SolutionAcceptanceCriteria(MinAccuracy: 0.5, MaxFalseNegativeRate: 0.5, MaxFalsePositiveRate: 0.1);

        var (status, _, diff, message) = SolutionAcceptanceEvaluator.EvaluateRegression(
            "Completed", candidate, trial, criteria, baselineOutcomes: baseline);

        Assert.Equal(AiRegressionStatuses.Failed, status);
        Assert.NotNull(diff);
        Assert.Equal(["B"], diff!.NewFalseNegatives);
        Assert.Equal(["A"], diff.ResolvedFalseNegatives);
        Assert.Contains("B", message, StringComparison.Ordinal);
    }

    private sealed class SourceKindSpyRunner(List<string?> observedKinds) : ISolutionCandidateSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(
            string planId, WorkflowDefinition workflow, OptimizationDatasetItem item, CancellationToken ct)
        {
            observedKinds.Add(item.SourceKind);
            return Task.FromResult(new OptimizationSampleOutcome(
                item.ItemId, item.ExpectedDisposition, item.ExpectedDisposition, Success: true, DurationMs: 10));
        }
    }

    private sealed class SpyQualityAnalyzer(HashSet<string> blindIds, double blindPoisonContrast) : ISampleImageQualityAnalyzer
    {
        public List<string> AnalyzedSampleIds { get; } = [];

        public Task<ImageQualityReport> AnalyzeAsync(IReadOnlyList<SampleImageInput> samples, CancellationToken ct = default)
        {
            AnalyzedSampleIds.Clear();
            AnalyzedSampleIds.AddRange(samples.Select(s => s.SampleId));
            // 如果盲测样本泄漏进来，会返回异常低对比度；正常仅调参集时返回 28。
            var avgContrast = samples.Any(s => blindIds.Contains(s.SampleId))
                ? blindPoisonContrast
                : 28.0;
            return Task.FromResult(new ImageQualityReport(
                AnalyzedCount: samples.Count,
                AverageBrightness: 120,
                AverageContrast: avgContrast,
                AverageSharpness: 85,
                MaxOverexposedRatio: 0.01,
                MaxUnderexposedRatio: 0.01,
                QualityGrade: avgContrast < 22 ? "Fair" : "Good",
                Issues: avgContrast < 22 ? ["整体对比度偏低"] : [],
                PreprocessingRecommendations: [],
                SampleMetrics: []));
        }
    }

    [Fact]
    public async Task ProposeAsync_FinalBlindFailure_DoesNotRecommendOrReuseBlindSetForOtherCandidates()
    {
        var samples = BuildSamples(30, 30);
        var datasetItems = samples.Select(ToDatasetItem).ToArray();
        var split = HoldoutValidationService.SplitThreeWay(
            datasetItems, 0.6, 0.2, 0.2,
            DatasetSplitStrategy.ByProductSerialNumber, "solution-proposal-v1");
        Assert.NotEmpty(split.FinalAcceptance);
        var validationIds = split.Validation.Select(i => i.ItemId).ToHashSet(StringComparer.Ordinal);
        var finalIds = split.FinalAcceptance.Select(i => i.ItemId).ToHashSet(StringComparer.Ordinal);

        var calls = new List<string>();
        var pipeline = new SolutionProposalPipeline(new DelegateRunner((item, _) =>
        {
            calls.Add(item.ItemId);
            // 迭代验证集全部正确，最终盲测集全部未完成判定（证据不足）。
            if (finalIds.Contains(item.ItemId)) return "REVIEW";
            return validationIds.Contains(item.ItemId) ? item.ExpectedDisposition : item.ExpectedDisposition;
        }));

        var report = await pipeline.ProposeAsync(new SolutionProposalRequest(
            Requirement: "检查这个零件是否漏装螺丝，允许产品有10度旋转，检测时间小于100ms。",
            Samples: samples,
            CameraId: "cam-blind-1"));

        Assert.Null(report.Recommended);
        Assert.All(report.Candidates, candidate => Assert.False(candidate.EligibleForRecommendation));
        var withFinalMetrics = report.Candidates.Where(candidate => candidate.FinalAcceptanceResult is not null).ToArray();
        Assert.Single(withFinalMetrics);
        Assert.False(withFinalMetrics[0].FinalAcceptanceResult!.Passed);
        Assert.Contains(
            withFinalMetrics[0].FinalAcceptanceMetrics!.EvidenceIssues,
            issue => issue.Contains("no-judged-samples", StringComparison.Ordinal));
        foreach (var id in finalIds)
            Assert.Single(calls, call => call == id);
        Assert.Contains("最终盲测", withFinalMetrics[0].Rationale);
    }

    private sealed class DepthReadyQualityAnalyzer : ISampleImageQualityAnalyzer
    {
        public Task<ImageQualityReport> AnalyzeAsync(IReadOnlyList<SampleImageInput> samples, CancellationToken ct = default)
            => Task.FromResult(new ImageQualityReport(
                AnalyzedCount: samples.Count,
                AverageBrightness: 120,
                AverageContrast: 30,
                AverageSharpness: 85,
                MaxOverexposedRatio: 0.01,
                MaxUnderexposedRatio: 0.01,
                QualityGrade: "Good",
                Issues: [],
                PreprocessingRecommendations: [],
                SampleMetrics: [new SampleImageQualityMetrics("depth-sample", 640, 480, 120, 30, 85, 0.01, 0.01, 1.0, HasDepthChannel: true)]));
    }

    private static SolutionAcceptanceCriteria Criteria()
        => new(
            MinAccuracy: 0.85,
            MaxFalseNegativeRate: 0.0,
            MaxFalsePositiveRate: 0.25,
            MaxP99CycleTimeMs: 100);

    private static SolutionIterationRequest Request(
        IReadOnlyList<SolutionSampleInput> samples,
        SolutionAcceptanceCriteria? criteria = null,
        int maxIterations = 3)
        => new(
            Requirement: Requirement,
            Samples: samples,
            CameraId: "cam-blind-1",
            AcceptanceCriteria: criteria ?? Criteria(),
            MaxIterations: maxIterations,
            Actor: "qa-engineer");

    private static List<SolutionSampleInput> BuildSamples(int okCount, int ngCount)
    {
        var samples = new List<SolutionSampleInput>(okCount + ngCount);
        for (var i = 0; i < okCount; i++)
            samples.Add(new SolutionSampleInput($"ok-{i:D3}", "OK", ProductSerialNumber: $"SN-OK-{i:D3}"));
        for (var i = 0; i < ngCount; i++)
            samples.Add(new SolutionSampleInput(
                $"ng-{i:D3}", "NG", DefectTypes: ["missing-pin"], ProductSerialNumber: $"SN-NG-{i:D3}"));
        return samples;
    }

    private static OptimizationDatasetItem Item(
        string id,
        string expected,
        string? serial = null,
        string? batch = null,
        string? capture = null,
        string? hash = null)
        => new(
            id,
            expected,
            null,
            SourceKind: null,
            SourceRef: null,
            ProductSerialNumber: serial,
            CaptureGroupId: capture,
            ProductionBatch: batch,
            ImageContentHash: hash);

    private static OptimizationDatasetItem ToDatasetItem(SolutionSampleInput s)
        => new(
            s.SampleId,
            s.ExpectedDisposition,
            s.DefectTypes,
            SourceKind: s.ImageRef is null ? null : "MEDIA",
            SourceRef: s.ImageRef,
            ProductSerialNumber: s.ProductSerialNumber,
            CaptureGroupId: s.CaptureGroupId,
            ProductionBatch: s.ProductionBatch,
            ImageContentHash: s.ImageContentHash);

    private static OptimizationThreeWayDatasetSplit SplitFor(IReadOnlyList<SolutionSampleInput> samples)
        => HoldoutValidationService.SplitThreeWay(
            samples.Select(ToDatasetItem).ToArray(),
            0.6, 0.2, 0.2,
            DatasetSplitStrategy.ByProductSerialNumber,
            SolutionIterationEngine.SplitSeed);

    private static OptimizationSampleOutcome Unresolved(string itemId, string expected, int index)
    {
        return (index % 4) switch
        {
            0 => new OptimizationSampleOutcome(itemId, expected, "REVIEW", Success: true, DurationMs: 10),
            1 => new OptimizationSampleOutcome(itemId, expected, null!, Success: true, DurationMs: 10),
            2 => new OptimizationSampleOutcome(itemId, expected, "unknown", Success: true, DurationMs: 10),
            _ => new OptimizationSampleOutcome(itemId, expected, "OK", Success: false, DurationMs: 10, Error: "node failure")
        };
    }

    private static double ReadThreshold(WorkflowDefinition workflow)
    {
        return workflow.Nodes
            .Where(node => node.Parameters is not null)
            .Select(node =>
                node.Parameters!.TryGetValue("threshold", out var threshold) && threshold.ValueKind == System.Text.Json.JsonValueKind.Number
                    ? threshold.GetDouble()
                    : node.Parameters.TryGetValue("thresholdMin", out var thresholdMin) && thresholdMin.ValueKind == System.Text.Json.JsonValueKind.Number
                        ? thresholdMin.GetDouble()
                        : double.NaN)
            .Where(value => !double.IsNaN(value))
            .DefaultIfEmpty(85.0)
            .Min();
    }

    private sealed class DelegateRunner(
        Func<OptimizationDatasetItem, WorkflowDefinition, string> classify) : ISolutionCandidateSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(
            string planId,
            WorkflowDefinition workflow,
            OptimizationDatasetItem item,
            CancellationToken ct)
        {
            var actual = classify(item, workflow);
            return Task.FromResult(new OptimizationSampleOutcome(
                item.ItemId,
                item.ExpectedDisposition,
                actual,
                Success: true,
                DurationMs: 28.5,
                DetectedDefectTypes: actual == "NG" ? item.DefectTypes : null));
        }
    }
}
