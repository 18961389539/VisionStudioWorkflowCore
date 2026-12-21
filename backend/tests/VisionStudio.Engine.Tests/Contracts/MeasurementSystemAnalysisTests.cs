using VisionStudio.Engine.Measurements;

namespace VisionStudio.Engine.Tests;

public sealed class MeasurementSystemAnalysisTests
{
    private static IReadOnlyList<GrrMeasurement> CleanGrr()
    {
        var data = new List<GrrMeasurement>();
        var parts = new[] { ("P1", 10d), ("P2", 20d), ("P3", 30d) };
        foreach (var (part, value) in parts)
        {
            foreach (var trial in new[] { 1, 2 })
            {
                data.Add(new("A", part, trial, value));
                data.Add(new("B", part, trial, value + 2)); // 评价人 B 系统性 +2
            }
        }
        return data;
    }

    [Fact]
    public void Grr_SplitsRepeatabilityAndReproducibility()
    {
        var result = MeasurementSystemAnalysis.Grr(CleanGrr());
        Assert.Equal(0, result.Repeatability, 3); // 无重复噪声
        Assert.True(result.Reproducibility > 0);   // 评价人偏差
        Assert.Equal(Math.Sqrt(result.Repeatability * result.Repeatability + result.Reproducibility * result.Reproducibility), result.Grr, 3);
        // 零件间差异有限 + 评价人系统性偏移 2 → %GRR 处于“有条件接受”区间。
        Assert.InRange(result.PercentGrr, 10, 20);
        Assert.Equal("conditional", result.Verdict);
    }

    [Fact]
    public void Grr_NoisyDataHasPositiveRepeatability()
    {
        var data = new List<GrrMeasurement>();
        foreach (var (part, value) in new[] { ("P1", 10d), ("P2", 20d), ("P3", 30d) })
        {
            data.Add(new("A", part, 1, value));
            data.Add(new("A", part, 2, value + 0.1));
            data.Add(new("B", part, 1, value + 2));
            data.Add(new("B", part, 2, value + 2.1));
        }
        var result = MeasurementSystemAnalysis.Grr(data);
        Assert.True(result.Repeatability > 0);
    }

    [Fact]
    public void Grr_RejectsUnbalancedData()
    {
        var data = CleanGrr().ToList();
        data.RemoveAt(0); // 破坏平衡
        Assert.Throws<InvalidOperationException>(() => MeasurementSystemAnalysis.Grr(data));
    }

    [Fact]
    public void Bias_DetectsConstantOffset()
    {
        var result = MeasurementSystemAnalysis.Bias(new[] { 11d, 11d, 11d, 11d, 11d }, reference: 10);
        Assert.Equal(1, result.Bias, 6);
        Assert.Equal(1, result.CiLow, 6);
        Assert.Equal(1, result.CiHigh, 6);
        Assert.True(result.Significant);
    }

    [Fact]
    public void Linearity_PerfectProportionalIsLinear()
    {
        var samples = new[] { (10d, 10d), (20d, 20d), (30d, 30d), (40d, 40d) };
        var result = MeasurementSystemAnalysis.Linearity(samples);
        Assert.Equal(1, result.Slope, 6);
        Assert.Equal(0, result.Intercept, 6);
        Assert.Equal(1, result.RSquared, 6);
        Assert.Equal(0, result.Linearity, 6);
        Assert.Equal("acceptable", result.Verdict);
    }

    [Fact]
    public void Stability_DetectsRisingTrend()
    {
        var subgroups = new List<(string, IReadOnlyList<double>)>
        {
            ("w1", new[] { 1d, 2d }), ("w2", new[] { 2d, 3d }),
            ("w3", new[] { 3d, 4d }), ("w4", new[] { 4d, 5d })
        };
        var result = MeasurementSystemAnalysis.Stability(subgroups);
        Assert.True(result.SlopePerSubgroup > 0.9);
        Assert.True(result.UpperControl > result.LowerControl);
    }

    [Fact]
    public void Capability_ComputesCpCpk()
    {
        // [8,10,12]：均值 10、样本标准差 2 → Cp=(20-0)/(6*2)=1.6667，Cpk 同。
        var result = MeasurementSystemAnalysis.Capability(new[] { 8d, 10d, 12d }, lsl: 0, usl: 20);
        Assert.Equal(1.6667, result.Cp, 3);
        Assert.Equal(1.6667, result.Cpk, 3);
        Assert.Equal("capable", result.Verdict);
    }

    [Fact]
    public void RenderMarkdown_IncludesAllProvidedSections()
    {
        var grr = MeasurementSystemAnalysis.Grr(CleanGrr());
        var bias = MeasurementSystemAnalysis.Bias(new[] { 10.5d, 10.5d, 10.5d }, reference: 10);
        var capability = MeasurementSystemAnalysis.Capability(new[] { 8d, 10d, 12d }, 0, 20);
        var report = new MsaReport("MSA Report", DateTimeOffset.UnixEpoch, Grr: grr, Bias: bias, Capability: capability);

        var markdown = MeasurementSystemAnalysis.RenderMarkdown(report);
        Assert.Contains("## GR&R", markdown);
        Assert.Contains("%GRR", markdown);
        Assert.Contains("## Bias", markdown);
        Assert.Contains("## Capability", markdown);
    }
}