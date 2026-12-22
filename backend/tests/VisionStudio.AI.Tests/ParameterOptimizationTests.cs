using VisionStudio.Abstractions;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Tests;

public sealed class ParameterOptimizationTests
{
    [Fact]
    public void CreatePlan_RespectsMaxCandidatesAndIncludesBaseline()
    {
        var plan = ParameterSearchPlanner.CreatePlan("circle-1", OptimizationObjective.MinimizeFalseNegatives,
        [
            new ParameterRange("minContrast", 1, 10, 1, 5),
            new ParameterRange("radialBand", 4, 20, 2, 8)
        ], maxCandidates: 12);

        Assert.Equal(12, plan.Candidates.Count);
        Assert.Equal(plan.Candidates.Count, plan.Candidates.Select(candidate => candidate.CandidateId).Distinct().Count());
        Assert.Contains(plan.Candidates, candidate =>
            candidate.Values["minContrast"] == 5 && candidate.Values["radialBand"] == 8);
    }

    [Fact]
    public void Rank_PrioritizesFalseNegativesAndKeepsMissingEvidenceLast()
    {
        var plan = ParameterSearchPlanner.CreatePlan("circle-1", OptimizationObjective.MinimizeFalseNegatives,
        [
            new ParameterRange("minContrast", 1, 5, 1, 3)
        ], maxCandidates: 4);
        var ids = plan.Candidates.Select(candidate => candidate.CandidateId).ToArray();
        var trials = new List<OptimizationTrial>
        {
            new(ids[0], FalseNegatives: 5, TruePositives: 5, FalsePositives: 0, TrueNegatives: 10),
            new(ids[1], FalseNegatives: 0, TruePositives: 10, FalsePositives: 5, TrueNegatives: 5),
            new(ids[2], FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10)
        };

        var ranking = ParameterRanker.Rank(plan, trials);

        Assert.Equal(ids[2], ranking.Ranking[0].CandidateId);
        Assert.Equal(ids[1], ranking.Ranking[1].CandidateId);
        Assert.Equal(ids[0], ranking.Ranking[2].CandidateId);
        Assert.Equal(ids[3], ranking.Ranking[3].CandidateId);
        Assert.Contains("no-evidence", ranking.Ranking[3].Metrics);
    }

    [Fact]
    public void CreatePlan_RejectsInvalidRanges()
    {
        Assert.Throws<ArgumentException>(() => ParameterSearchPlanner.CreatePlan("n", OptimizationObjective.MaximizeStability,
            [new ParameterRange("sigma", 2, 1, 0.1, 1.5)]));
    }

    [Fact]
    public void Rank_NoPositiveSamples_CannotClaimZeroFalseNegativeRate()
    {
        var plan = Plan(OptimizationObjective.MinimizeFalseNegatives, "with-positives", "no-positives");
        var trials = new[]
        {
            new OptimizationTrial("with-positives", FalseNegatives: 1, TruePositives: 999, FalsePositives: 0, TrueNegatives: 100),
            // 只有负样本：没有正样本时漏检率不能算 0%，也不能成为推荐方案。
            new OptimizationTrial("no-positives", FalseNegatives: 0, TruePositives: 0, FalsePositives: 0, TrueNegatives: 100)
        };

        var ranking = ParameterRanker.Rank(plan, trials);
        var valid = ranking.Ranking.Single(entry => entry.CandidateId == "with-positives");
        var noPositive = ranking.Ranking.Single(entry => entry.CandidateId == "no-positives");

        Assert.Equal(EvaluationEvidenceStatus.Valid, valid.EvidenceStatus);
        Assert.Equal(EvaluationEvidenceStatus.Insufficient, noPositive.EvidenceStatus);
        Assert.Contains(noPositive.Metrics, metric => metric.Contains("漏检率=无正样本", StringComparison.Ordinal));
        Assert.DoesNotContain(noPositive.Metrics, metric => metric.StartsWith("漏检率=0", StringComparison.Ordinal));
        Assert.Contains(noPositive.EvidenceIssues!, issue => issue.Contains("no-positive-samples", StringComparison.Ordinal));
        Assert.True(noPositive.Score > valid.Score);
        Assert.Equal("with-positives", ranking.RecommendedCandidateId);
    }

    [Fact]
    public void Rank_NoNegativeSamples_CannotClaimZeroFalsePositiveRate()
    {
        var plan = Plan(OptimizationObjective.MinimizeFalsePositives, "no-negatives");
        var ranking = ParameterRanker.Rank(plan, [
            new OptimizationTrial("no-negatives", FalseNegatives: 0, TruePositives: 100, FalsePositives: 0, TrueNegatives: 0)
        ]);

        var entry = Assert.Single(ranking.Ranking);
        Assert.Equal(EvaluationEvidenceStatus.Insufficient, entry.EvidenceStatus);
        Assert.Contains(entry.Metrics, metric => metric.Contains("误检率=无负样本", StringComparison.Ordinal));
        Assert.DoesNotContain(entry.Metrics, metric => metric.StartsWith("误检率=0", StringComparison.Ordinal));
        Assert.Contains(entry.EvidenceIssues!, issue => issue.Contains("no-negative-samples", StringComparison.Ordinal));
        Assert.Null(ranking.RecommendedCandidateId);
        Assert.Contains("无可用方案", ranking.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Rank_ZeroStdDev_IsBestRepeatability_NotTreatedAsMissing()
    {
        var plan = Plan(OptimizationObjective.MaximizeStability, "zero-std", "some-std", "missing-std");
        var trials = new[]
        {
            new OptimizationTrial("zero-std", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10, MeasurementStdDevPx: 0),
            new OptimizationTrial("some-std", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10, MeasurementStdDevPx: 0.4),
            new OptimizationTrial("missing-std", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10)
        };

        var ranking = ParameterRanker.Rank(plan, trials);
        var zero = ranking.Ranking.Single(entry => entry.CandidateId == "zero-std");
        var some = ranking.Ranking.Single(entry => entry.CandidateId == "some-std");
        var missing = ranking.Ranking.Single(entry => entry.CandidateId == "missing-std");

        Assert.Equal(EvaluationEvidenceStatus.Valid, zero.EvidenceStatus);
        Assert.Contains("测量标准差=0px", zero.Metrics);
        Assert.DoesNotContain("缺少稳定性证据", zero.Metrics);
        Assert.Contains("缺少稳定性证据", missing.Metrics);
        Assert.True(zero.Score < some.Score);
        Assert.True(some.Score < missing.Score);
        Assert.Equal("zero-std", ranking.Ranking[0].CandidateId);
        Assert.Equal("zero-std", ranking.RecommendedCandidateId);
    }

    [Fact]
    public void Rank_ZeroStdDev_WhenOnlyCandidate_StillGetsZeroStabilityCost()
    {
        var plan = Plan(OptimizationObjective.MaximizeStability, "only-zero");
        var ranking = ParameterRanker.Rank(plan, [
            new OptimizationTrial("only-zero", FalseNegatives: 0, TruePositives: 5, FalsePositives: 0, TrueNegatives: 5, MeasurementStdDevPx: 0)
        ]);
        var entry = Assert.Single(ranking.Ranking);
        Assert.Equal(EvaluationEvidenceStatus.Valid, entry.EvidenceStatus);
        Assert.Contains("测量标准差=0px", entry.Metrics);
        Assert.DoesNotContain("缺少稳定性证据", entry.Metrics);
    }

    [Fact]
    public void Rank_DuplicateCandidateTrials_AreAggregatedInsteadOfTakingFirst()
    {
        var plan = Plan(OptimizationObjective.MinimizeFalseNegatives, "dup");
        var ranking = ParameterRanker.Rank(plan, [
            new OptimizationTrial("dup", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10, MeasurementStdDevPx: 0.1, CycleTimeMs: 40),
            new OptimizationTrial("dup", FalseNegatives: 5, TruePositives: 5, FalsePositives: 0, TrueNegatives: 10, MeasurementStdDevPx: 0.5, CycleTimeMs: 60)
        ]);

        var entry = Assert.Single(ranking.Ranking);
        Assert.Equal(EvaluationEvidenceStatus.Valid, entry.EvidenceStatus);
        Assert.Contains("正样本=20", entry.Metrics);
        Assert.Contains("漏检=5", entry.Metrics);
        Assert.Contains("漏检率=25%", entry.Metrics);
        Assert.Contains("重复评估=2(已聚合)", entry.Metrics);
        Assert.Contains("测量标准差=0.5px", entry.Metrics); // 重复性取最坏
        Assert.Contains("节拍=60ms", entry.Metrics); // 耗时取最大
        Assert.NotEqual(0.0, entry.Score);
        Assert.Equal("dup", ranking.RecommendedCandidateId);
    }

    [Fact]
    public void Rank_MissingInsufficientInvalidEvidence_NeverRecommended_AndAllInvalidReportsNoUsablePlan()
    {
        var plan = Plan(OptimizationObjective.MinimizeFalseNegatives, "missing", "invalid", "insufficient");
        var ranking = ParameterRanker.Rank(plan, [
            new OptimizationTrial("invalid", FalseNegatives: -1, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10),
            new OptimizationTrial("insufficient", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10,
                ExpectedDefectTypes: 3, CoveredDefectTypes: 1)
        ]);

        Assert.Equal(3, ranking.Ranking.Count);
        Assert.All(ranking.Ranking, entry => Assert.NotEqual(EvaluationEvidenceStatus.Valid, entry.EvidenceStatus));
        Assert.Equal(EvaluationEvidenceStatus.Missing,
            ranking.Ranking.Single(entry => entry.CandidateId == "missing").EvidenceStatus);
        Assert.Equal(EvaluationEvidenceStatus.Invalid,
            ranking.Ranking.Single(entry => entry.CandidateId == "invalid").EvidenceStatus);
        Assert.Equal(EvaluationEvidenceStatus.Insufficient,
            ranking.Ranking.Single(entry => entry.CandidateId == "insufficient").EvidenceStatus);
        Assert.Contains(ranking.Ranking.Single(entry => entry.CandidateId == "invalid").Metrics,
            metric => metric.Contains("证据状态=Invalid", StringComparison.Ordinal));
        Assert.Null(ranking.RecommendedCandidateId);
        Assert.Contains("无可用方案", ranking.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Rank_ScoringUsesSamplesDefectCoverageBiasRepeatabilityP95P99ValidationAndSensitivity()
    {
        var plan = Plan(OptimizationObjective.MinimizeFalseNegatives, "good", "poor");
        var ranking = ParameterRanker.Rank(plan, [
            new OptimizationTrial("good",
                FalseNegatives: 1, TruePositives: 99, FalsePositives: 2, TrueNegatives: 98,
                MeasurementStdDevPx: 0.01, CycleTimeMs: 40, ExpectedDefectTypes: 3, CoveredDefectTypes: 3,
                MeasurementBiasPx: 0.02, P95CycleTimeMs: 55, P99CycleTimeMs: 70, ParameterSensitivity: 0.1,
                ValidationSampleCount: 200),
            new OptimizationTrial("poor",
                FalseNegatives: 1, TruePositives: 99, FalsePositives: 2, TrueNegatives: 98,
                MeasurementStdDevPx: 0.5, CycleTimeMs: 90, ExpectedDefectTypes: 3, CoveredDefectTypes: 3,
                MeasurementBiasPx: 0.4, P95CycleTimeMs: 150, P99CycleTimeMs: 240, ParameterSensitivity: 1.2,
                ValidationSampleCount: 200)
        ]);

        var good = ranking.Ranking.Single(entry => entry.CandidateId == "good");
        var poor = ranking.Ranking.Single(entry => entry.CandidateId == "poor");
        Assert.Equal(EvaluationEvidenceStatus.Valid, good.EvidenceStatus);
        Assert.Equal(EvaluationEvidenceStatus.Valid, poor.EvidenceStatus);
        Assert.Contains("正样本=100", good.Metrics);
        Assert.Contains("负样本=100", good.Metrics);
        Assert.Contains("缺陷类型覆盖=3/3", good.Metrics);
        Assert.Contains("验证集准确率=98.5%", good.Metrics);
        Assert.Contains("验证集样本=200", good.Metrics);
        Assert.Contains("测量偏差=0.02px", good.Metrics);
        Assert.Contains("P95=55ms", good.Metrics);
        Assert.Contains("P99=70ms", good.Metrics);
        Assert.Contains("参数敏感度=0.1", good.Metrics);
        Assert.True(good.Score < poor.Score);
        Assert.Equal("good", ranking.RecommendedCandidateId);
        Assert.Equal("good", ranking.Ranking[0].CandidateId);
    }

    [Fact]
    public void Rank_InvalidEvidenceData_IsRejectedAsInvalid()
    {
        var plan = Plan(OptimizationObjective.MinimizeFalseNegatives, "negative-std", "percentile-order", "count-mismatch", "nan", "coverage-overflow");
        var ranking = ParameterRanker.Rank(plan, [
            new OptimizationTrial("negative-std", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10, MeasurementStdDevPx: -0.1),
            new OptimizationTrial("percentile-order", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10, P95CycleTimeMs: 80, P99CycleTimeMs: 50),
            new OptimizationTrial("count-mismatch", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10, PositiveSamples: 99),
            new OptimizationTrial("nan", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10, CycleTimeMs: double.NaN),
            new OptimizationTrial("coverage-overflow", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10, ExpectedDefectTypes: 2, CoveredDefectTypes: 5)
        ]);

        Assert.All(ranking.Ranking, entry => Assert.Equal(EvaluationEvidenceStatus.Invalid, entry.EvidenceStatus));
        Assert.Null(ranking.RecommendedCandidateId);
        Assert.Contains("无可用方案", ranking.Note, StringComparison.Ordinal);
    }

    private static OptimizationPlan Plan(OptimizationObjective objective, params string[] candidateIds) => new(
        "plan-test",
        "node-test",
        objective,
        [new ParameterRange("threshold", 0, 1, 1, 0)],
        candidateIds.Select((id, index) => new OptimizationCandidate(id, new Dictionary<string, double> { ["threshold"] = index })).ToArray(),
        candidateIds.Length,
        "grid",
        "test plan");
}