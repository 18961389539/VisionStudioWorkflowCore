using VisionStudio.Engine.Maintenance;
using Xunit;

namespace VisionStudio.Engine.Tests;

/// <summary>模型漂移监控：输入分布 PSI + 批次性能漂移 + 分级/报告。</summary>
public sealed class ModelDriftAnalyzerTests
{
    [Fact]
    public void PsiIsZeroForIdenticalDistributions()
    {
        var psi = ModelDriftAnalyzer.PopulationStabilityIndex([10, 20, 30, 40], [10, 20, 30, 40]);
        Assert.Equal(0, psi, 6);
        Assert.Equal(DriftRisk.Normal, ModelDriftAnalyzer.Analyze(
            [new HistogramDriftInput("gray", [10, 20, 30, 40], [10, 20, 30, 40])]).Overall);
    }

    [Fact]
    public void PsiDetectsSignificantDistributionShift()
    {
        // 分布从集中在低箱迁移到高箱 → PSI 远大于 0.25。
        var psi = ModelDriftAnalyzer.PopulationStabilityIndex([90, 10, 0, 0], [0, 0, 10, 90]);
        Assert.True(psi > 0.25);
        var result = ModelDriftAnalyzer.Analyze([new HistogramDriftInput("gray", [90, 10, 0, 0], [0, 0, 10, 90])]);
        Assert.Equal(DriftRisk.Drift, result.Overall);
    }

    [Fact]
    public void PerformanceDriftDetectsAccuracyDropAndMissIncrease()
    {
        var report = ModelDriftAnalyzer.Analyze(
            [new HistogramDriftInput("gray", [10, 20, 30, 40], [10, 20, 30, 40])],
            new PerformanceDriftInput("detector", "v3", BaselineAccuracy: 0.95, CurrentAccuracy: 0.90,
                BaselineMissRate: 0.02, CurrentMissRate: 0.05, BaselineFalseAlarmRate: 0.02, CurrentFalseAlarmRate: 0.03));

        Assert.NotNull(report.Performance);
        Assert.Equal(DriftRisk.Drift, report.Performance!.Risk);
        Assert.Equal(-0.05, report.Performance.AccuracyDelta, 6);
        Assert.Equal(0.03, report.Performance.MissRateDelta, 6);
        Assert.Equal(DriftRisk.Drift, report.Overall);
    }

    [Fact]
    public void PerformanceSlightDropIsWatch()
    {
        var result = ModelDriftAnalyzer.Analyze([], new PerformanceDriftInput(
            "detector", "v3", 0.95, 0.94, 0.02, 0.02, 0.02, 0.02));
        Assert.Equal(DriftRisk.Watch, result.Performance!.Risk);
        Assert.Equal(DriftRisk.Watch, result.Overall);
    }

    [Fact]
    public void ReportRendersFeatureAndPerformanceSections()
    {
        var report = ModelDriftAnalyzer.Analyze(
            [new HistogramDriftInput("gray", [90, 10, 0, 0], [0, 0, 10, 90])],
            new PerformanceDriftInput("detector", "v3", 0.95, 0.90, 0.02, 0.05, 0.02, 0.03));
        var markdown = ModelDriftAnalyzer.RenderMarkdown(report);
        Assert.Contains("模型漂移监控", markdown);
        Assert.Contains("输入分布漂移", markdown);
        Assert.Contains("模型性能漂移", markdown);
        Assert.Contains("gray", markdown);
    }

    [Fact]
    public void HistogramBinCountMismatchThrows()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ModelDriftAnalyzer.PopulationStabilityIndex([1, 2, 3], [1, 2]));
    }
}