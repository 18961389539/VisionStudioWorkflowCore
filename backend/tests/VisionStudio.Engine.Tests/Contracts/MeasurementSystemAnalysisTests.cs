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

    [Fact]
    public void Capability_ZeroStdOutOfSpecIsOutOfSpecAndNotEstimable()
    {
        // 全部 11mm，规格 [9.9,10.1]：整批超差，且零方差下能力指数不可估计（绝不能判 capable）。
        var result = MeasurementSystemAnalysis.Capability(new[] { 11d, 11d, 11d, 11d }, lsl: 9.9, usl: 10.1);
        Assert.Equal("out-of-spec", result.Verdict);
        Assert.False(result.Estimated);
        Assert.False(result.InSpec);
        Assert.True(double.IsNaN(result.Cpk));
        Assert.True(double.IsNaN(result.Cp));
    }

    [Fact]
    public void Capability_ZeroStdInSpecIsNotEstimable()
    {
        var result = MeasurementSystemAnalysis.Capability(new[] { 10d, 10d, 10d, 10d }, lsl: 9.9, usl: 10.1);
        Assert.Equal("not-estimable", result.Verdict);
        Assert.False(result.Estimated);
        Assert.True(result.InSpec);
        Assert.True(double.IsNaN(result.Cpk));
    }

    [Fact]
    public void Capability_NonFiniteDataIsInvalid()
    {
        var nan = MeasurementSystemAnalysis.Capability(new[] { 10d, double.NaN, 12d }, 0, 20);
        Assert.Equal("invalid-data", nan.Verdict);
        Assert.False(nan.Estimated);

        var inf = MeasurementSystemAnalysis.Capability(new[] { 10d, double.PositiveInfinity }, 0, 20);
        Assert.Equal("invalid-data", inf.Verdict);
        Assert.False(inf.Estimated);
    }

    [Fact]
    public void Capability_InsufficientSamplesIsReported()
    {
        var result = MeasurementSystemAnalysis.Capability(new[] { 10d }, 0, 20);
        Assert.Equal("insufficient-samples", result.Verdict);
        Assert.False(result.Estimated);
        Assert.True(double.IsNaN(result.Cpk));
    }

    [Fact]
    public void Capability_FlagsResolutionRiskWhenDistinctValuesAreTooFew()
    {
        var result = MeasurementSystemAnalysis.Capability(new[] { 10d, 10.1, 10.1, 10.1, 10.1 }, 0, 20);
        Assert.True(result.Estimated);
        Assert.True(result.ResolutionRisk);
    }

    [Fact]
    public void Resolution_AppliesRuleOfTen()
    {
        // 最小步进 0.1，公差 0.5 → 20% > 10% → 分辨率过粗。
        var coarse = MeasurementSystemAnalysis.Resolution(new[] { 10.0, 10.1, 10.2 }, tolerance: 0.5);
        Assert.False(coarse.Adequate);
        Assert.Equal("coarse", coarse.Verdict);

        // 同一数据，公差 2.0 → 5% ≤ 10% → 足够。
        var adequate = MeasurementSystemAnalysis.Resolution(new[] { 10.0, 10.1, 10.2 }, tolerance: 2.0);
        Assert.True(adequate.Adequate);
        Assert.Equal("adequate", adequate.Verdict);

        // 无变化 → 分辨率不足提示。
        var none = MeasurementSystemAnalysis.Resolution(new[] { 10.0, 10.0, 10.0 });
        Assert.False(none.Adequate);
        Assert.Equal("insufficient-resolution", none.Verdict);
    }

    [Fact]
    public void LoadingRepeatability_SeparatesWithinAndBetweenLoads()
    {
        var loads = new List<IReadOnlyList<double>>
        {
            new[] { 10.0, 10.0, 10.0 },  // 装夹内完全重复
            new[] { 10.2, 10.2, 10.2 }   // 第二次装夹整体偏移 +0.2
        };
        var result = MeasurementSystemAnalysis.LoadingRepeatability(loads);
        Assert.Equal(2, result.Loads);
        Assert.Equal(3, result.RepeatsPerLoad);
        Assert.Equal(0, result.WithinLoadStdDev, 6);
        Assert.True(result.BetweenLoadStdDev > 0);
    }

    [Fact]
    public void Linearity_AllSameReferenceIsNotEstimable()
    {
        var result = MeasurementSystemAnalysis.Linearity(new[] { (10d, 10d), (10d, 12d) });
        Assert.Equal("not-estimable", result.Verdict);
        Assert.True(double.IsNaN(result.RSquared));
    }

    [Fact]
    public void Bias_NonFiniteThrows()
    {
        Assert.Throws<InvalidOperationException>(() =>
            MeasurementSystemAnalysis.Bias(new[] { 10d, double.NaN }, reference: 10));
    }

    [Fact]
    public void RenderMarkdown_ReportsNonEstimableCapabilityClearly()
    {
        var capability = MeasurementSystemAnalysis.Capability(new[] { 11d, 11d, 11d, 11d }, 9.9, 10.1);
        var report = new MsaReport("MSA", DateTimeOffset.UnixEpoch, Capability: capability);
        var markdown = MeasurementSystemAnalysis.RenderMarkdown(report);
        Assert.Contains("out-of-spec", markdown);
        Assert.Contains("not estimable", markdown);
    }

    [Fact]
    public void Grr_DistinguishesStandardDeviationStudyVariationToleranceShareAndExpandedUncertainty()
    {
        // 独立核算（2 评价人 × 3 工件 × 3 重复）：
        // A 无偏移；B 整体 +0.001；每次重复为 ±0.002/0 的固定图案。
        // ANOVA 方差分量：varError=4e-6 → σ_e=0.002；varInter=0；
        // varAppr≈5e-7 → σ_a=0.000707107；σ_GRR=√(4e-6+5e-7)=0.002121320；
        // 6σ 研究变差：EV=0.012，AV=0.004242641，GR&R=0.012727922；σ_part=10 → PV=60。
        var data = new List<GrrMeasurement>();
        foreach (var (part, value) in new[] { ("P1", 10d), ("P2", 20d), ("P3", 30d) })
        foreach (var appraiser in new[] { "A", "B" })
        for (var trial = 1; trial <= 3; trial++)
        {
            var offset = appraiser == "A" ? 0 : 0.001;
            data.Add(new(appraiser, part, trial, value + offset + (trial - 2) * 0.002));
        }

        var result = MeasurementSystemAnalysis.Grr(data);

        Assert.Equal(0.002, result.RepeatabilityStdDev, 6);
        Assert.Equal(0.000707, result.ReproducibilityStdDev, 6);
        Assert.Equal(0.002121, result.GrrStandardDeviation, 6);
        Assert.Equal(0.012728, result.Grr, 6);                    // 6σ 研究变差，不是标准差
        Assert.Equal(0.012, result.Repeatability, 6);              // 6σ EV
        Assert.Equal(0.004243, result.Reproducibility, 6);         // 6σ AV
        Assert.Equal(2, result.CoverageFactor);
        Assert.Equal(0.004243, result.ExpandedUncertainty, 6);     // k=2 × σ_GRR
        Assert.Equal(result.Grr / 6, result.GrrStandardDeviation, 3);
        Assert.Equal(0.021213, result.PercentGrr, 6);              // %Study Variation = 6σ_GRR / TV
        Assert.Equal(6.363961, result.Grr / 0.2 * 100, 3);         // 公差占比 = 6σ_GRR / Tolerance × 100（独立值 6.363961%）
        Assert.InRange(result.DistinctCategories, 6646.803, 6646.805); // ndc = 1.41·PV/GRR
    }

    [Fact]
    public void Linearity_ComputesResidualsSlopeConfidenceIntervalAndReferenceSummaries()
    {
        // 独立核算数据集：参考值 10/20/30 各 3 次重复（n=9，df=7，t(0.975,7)=2.365）。
        // Σx=180, Σy=181.47, Sxx=600, Sxy=607.2 → 斜率=1.012，截距=-0.076667，R²=0.9999987；
        // 线性=|1.012−1|×20=0.24；SSE=0.0008 → 残差 SD=√(0.0008/7)=0.010690；
        // 斜率 SE=0.01069045/√600=0.00043644 → 95% CI [1.010968, 1.013032]；
        // 最大|残差|=0.016667；平均偏倚=0.163333。
        var samples = new[]
        {
            (10d, 10.03), (10d, 10.05), (10d, 10.04),
            (20d, 20.16), (20d, 20.18), (20d, 20.17),
            (30d, 30.27), (30d, 30.29), (30d, 30.28)
        };

        var result = MeasurementSystemAnalysis.Linearity(samples);

        Assert.Equal("acceptable", result.Verdict);
        Assert.Equal(9, result.Points);
        Assert.Equal(1.012, result.Slope, 6);
        Assert.Equal(-0.076667, result.Intercept, 6);
        Assert.Equal(0.999999, result.RSquared, 6);
        Assert.Equal(0.24, result.Linearity, 6);
        Assert.Equal(0.163333, result.MeanBias, 6);
        Assert.Equal(0.01069, result.ResidualStandardDeviation, 6);
        Assert.Equal(0.016667, result.MaxAbsResidual, 6);
        Assert.Equal(0.000436, result.SlopeStandardError, 6);
        Assert.Equal(1.010968, result.SlopeCiLow, 6);
        Assert.Equal(1.013032, result.SlopeCiHigh, 6);
        Assert.Equal(20, result.ReferenceRange, 6);
        Assert.Equal(3, result.DistinctReferences);
        Assert.Equal(3, result.MinReplicates);
        Assert.NotNull(result.ReferenceSummaries);
        Assert.Equal(3, result.ReferenceSummaries!.Count);
        Assert.Equal(10, result.ReferenceSummaries[0].Reference, 6);
        Assert.Equal(3, result.ReferenceSummaries[0].Replicates);
        Assert.Equal(0.04, result.ReferenceSummaries[0].MeanBias, 6);
        Assert.Equal(0.01, result.ReferenceSummaries[0].StdDev, 6);
        Assert.Equal(0.17, result.ReferenceSummaries[1].MeanBias, 6);
        Assert.Equal(0.28, result.ReferenceSummaries[2].MeanBias, 6);
    }

    [Fact]
    public void Linearity_DegenerateReferenceReportsDistinctCountAndBias()
    {
        var result = MeasurementSystemAnalysis.Linearity(new[] { (10d, 10d), (10d, 12d) });
        Assert.Equal("not-estimable", result.Verdict);
        Assert.Equal(1, result.DistinctReferences);
        Assert.Equal(2, result.MinReplicates);
        Assert.Equal(1, result.MeanBias, 6);
        Assert.Single(result.ReferenceSummaries!);
    }
}