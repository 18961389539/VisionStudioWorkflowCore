using VisionStudio.Engine.Validation;

namespace VisionStudio.Engine.Tests;

public sealed class DetectionValidationAnalyzerTests
{
    [Fact]
    public void ConfusionMetricsAreExact()
    {
        var items = new[]
        {
            new LabeledPrediction("tp", true, 0.9, 10),
            new LabeledPrediction("fn", true, 0.2, 10),
            new LabeledPrediction("fp", false, 0.8, 10),
            new LabeledPrediction("tn", false, 0.1, 10)
        };
        var metrics = DetectionValidationAnalyzer.Evaluate(items, 0.5);
        Assert.Equal(1, metrics.TruePositive);
        Assert.Equal(1, metrics.FalseNegative);
        Assert.Equal(1, metrics.FalsePositive);
        Assert.Equal(1, metrics.TrueNegative);
        Assert.Equal(0.5, metrics.Accuracy, 6);
        Assert.Equal(0.5, metrics.MissRate, 6);
        Assert.Equal(0.5, metrics.FalseAlarmRate, 6);
        Assert.Equal(0.5, metrics.Precision, 6);
        Assert.Equal(0.5, metrics.Recall, 6);
        Assert.Equal(10, metrics.AvgDurationMs, 6);

        var errors = DetectionValidationAnalyzer.Errors(items, 0.5);
        Assert.Contains(errors, error => error.ImageId == "fn" && error.ErrorType == "false-negative");
        Assert.Contains(errors, error => error.ImageId == "fp" && error.ErrorType == "false-positive");
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public void BestThresholdSeparatesWellAndReachesPerfectAccuracy()
    {
        var items = new[]
        {
            new LabeledPrediction("ng1", true, 0.9), new LabeledPrediction("ng2", true, 0.8),
            new LabeledPrediction("ok1", false, 0.2), new LabeledPrediction("ok2", false, 0.1)
        };
        var best = DetectionValidationAnalyzer.SuggestThreshold(items);
        Assert.NotNull(best);
        Assert.Equal(1, best!.Metrics.Accuracy, 6);
        Assert.True(best.Threshold > 0.2 && best.Threshold <= 0.8, $"threshold={best.Threshold}");
        Assert.Equal(1, best.YoudenJ, 6);
    }

    [Fact]
    public void SensitivityReportsDeltaAgainstBaseline()
    {
        var baseline = new[]
        {
            new LabeledPrediction("a", true, 0.9), new LabeledPrediction("b", false, 0.1)
        };
        var weaker = new[]
        {
            new LabeledPrediction("a", true, 0.4), new LabeledPrediction("b", false, 0.1) // a 变成漏检
        };
        var runs = new (string, IReadOnlyList<LabeledPrediction>)[]
        {
            ("baseline", baseline), ("weak", weaker)
        };
        var sensitivity = DetectionValidationAnalyzer.Sensitivity(runs, 0.5, "baseline");
        Assert.Equal(0, sensitivity.Single(s => s.ParameterSet == "baseline").AccuracyDelta, 6);
        Assert.True(sensitivity.Single(s => s.ParameterSet == "weak").AccuracyDelta < 0);
    }

    [Fact]
    public void RecipeComparisonCountsImprovedAndRegressed()
    {
        var before = new[]
        {
            new LabeledPrediction("a", true, 0.2), new LabeledPrediction("b", false, 0.1) // a 漏检
        };
        var after = new[]
        {
            new LabeledPrediction("a", true, 0.9), new LabeledPrediction("b", false, 0.1) // a 修好
        };
        var comparison = DetectionValidationAnalyzer.CompareRecipes(before, after, 0.5);
        Assert.Equal(1, comparison.Improved);
        Assert.Equal(0, comparison.Regressed);
        Assert.True(comparison.After.Accuracy > comparison.Before.Accuracy);
    }

    [Fact]
    public void ReportRendersKeyMetrics()
    {
        var items = new[] { new LabeledPrediction("a", true, 0.9), new LabeledPrediction("b", false, 0.8) };
        var metrics = DetectionValidationAnalyzer.Evaluate(items, 0.5);
        var report = new ValidationReport("验收报告", metrics, 0.5,
            DetectionValidationAnalyzer.Errors(items, 0.5), DetectionValidationAnalyzer.SuggestThreshold(items),
            Array.Empty<ParameterSensitivity>(), null);
        var markdown = DetectionValidationAnalyzer.RenderReport(report);
        Assert.Contains("准确率", markdown);
        Assert.Contains("漏检率", markdown);
        Assert.Contains("误检率", markdown);
        Assert.Contains("建议阈值", markdown);
    }

    [Fact]
    public void NoNgSamples_MissRateIsUndefinedNotZero()
    {
        // 全部是 OK 样本：没有 NG，漏检率不可估计（不能返回 0 让人误以为“无漏检”）。
        var items = new[]
        {
            new LabeledPrediction("ok1", false, 0.1),
            new LabeledPrediction("ok2", false, 0.2)
        };
        var metrics = DetectionValidationAnalyzer.Evaluate(items, 0.5);
        Assert.False(metrics.MissRateDefined);
        Assert.True(metrics.FalseAlarmRateDefined);

        var report = new ValidationReport("报告", metrics, 0.5,
            Array.Empty<ImageError>(), null, Array.Empty<ParameterSensitivity>(), null);
        Assert.Contains("N/A", DetectionValidationAnalyzer.RenderReport(report));
    }

    [Fact]
    public void NonFiniteScoresAreExcludedAndCountedInvalid_NotTreatedAsGood()
    {
        var items = new[]
        {
            new LabeledPrediction("tn", false, 0.1),
            new LabeledPrediction("nan", false, double.NaN),
            new LabeledPrediction("inf", false, double.PositiveInfinity)
        };
        var metrics = DetectionValidationAnalyzer.Evaluate(items, 0.5);
        Assert.Equal(2, metrics.Invalid);
        Assert.Equal(1, metrics.Total); // 只有有限样本计入混淆矩阵
        Assert.Equal(1, metrics.TrueNegative); // NaN/Inf 绝不能被当作 TN 良品
    }

    [Fact]
    public void SuggestThreshold_ReturnsThresholdConsistentWithItsOwnMetrics()
    {
        // 分数带多余小数位，触发候选阈值舍入；推荐阈值与其指标必须来自同一阈值。
        var items = new[]
        {
            new LabeledPrediction("ng", true, 0.12345674),
            new LabeledPrediction("ok", false, 0.12345676)
        };
        var suggestion = DetectionValidationAnalyzer.SuggestThreshold(items);
        Assert.NotNull(suggestion);
        var recheck = DetectionValidationAnalyzer.Evaluate(items, suggestion!.Threshold);
        Assert.Equal(suggestion.Metrics.TruePositive, recheck.TruePositive);
        Assert.Equal(suggestion.Metrics.FalsePositive, recheck.FalsePositive);
        Assert.Equal(suggestion.Metrics.Accuracy, recheck.Accuracy, 6);
    }

    [Fact]
    public void ThresholdObjectiveCanPrioritizeMissRateOrRespectConstraint()
    {
        var items = new[]
        {
            new LabeledPrediction("ng-hard", true, 0.4),
            new LabeledPrediction("ng-easy", true, 0.9),
            new LabeledPrediction("ok1", false, 0.1),
            new LabeledPrediction("ok2", false, 0.35)
        };
        var minMiss = DetectionValidationAnalyzer.SuggestThreshold(items, ThresholdObjective.MinMissRate);
        Assert.NotNull(minMiss);
        Assert.Equal(0, minMiss!.Metrics.MissRate, 6);

        var constrained = DetectionValidationAnalyzer.SuggestThreshold(items, ThresholdObjective.ConstrainedMissRate, maxMissRate: 0.5);
        Assert.NotNull(constrained);
        Assert.True(constrained!.Metrics.MissRate <= 0.5 + 1e-9);
    }

    [Fact]
    public void RocAucIsOneForPerfectSeparation_AndNullWithoutBothClasses()
    {
        var perfect = new[]
        {
            new LabeledPrediction("ng1", true, 0.8), new LabeledPrediction("ng2", true, 0.9),
            new LabeledPrediction("ok1", false, 0.1), new LabeledPrediction("ok2", false, 0.2)
        };
        Assert.Equal(1, DetectionValidationAnalyzer.Auc(perfect)!.Value, 6);
        Assert.Equal(4, DetectionValidationAnalyzer.RocCurve(perfect).Count > 0 ? 4 : 0);

        var onlyOk = new[] { new LabeledPrediction("ok", false, 0.1) };
        Assert.Null(DetectionValidationAnalyzer.Auc(onlyOk));
    }

    [Fact]
    public void GroupBySplitsDefectTypesAndExportReportHasAllSections()
    {
        var items = new[]
        {
            new LabeledPrediction("a", true, 0.9, DefectType: "scratch"),
            new LabeledPrediction("b", true, 0.2, DefectType: "scratch"),
            new LabeledPrediction("c", true, 0.8, DefectType: "dent"),
            new LabeledPrediction("d", false, 0.1, DefectType: "scratch")
        };
        var groups = DetectionValidationAnalyzer.GroupBy(items, item => item.DefectType, 0.5);
        Assert.Equal(2, groups.Count);
        Assert.Equal(1, groups["scratch"].FalseNegative);

        var report = DetectionValidationAnalyzer.ExportAcceptanceReport("客户验收", items, 0.5);
        Assert.Contains("混淆矩阵", report);
        Assert.Contains("ROC AUC", report);
        Assert.Contains("按缺陷类型", report);
        Assert.Contains("漏检率", report);
    }
}