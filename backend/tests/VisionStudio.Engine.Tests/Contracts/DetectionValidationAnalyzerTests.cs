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
}