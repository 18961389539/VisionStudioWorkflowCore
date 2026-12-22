using VisionStudio.Engine.Diagnostics;
using Xunit;

namespace VisionStudio.Engine.Tests;

/// <summary>智能参数调试助手：传统统计 + 规则引擎给出诊断问题与“当前值→推荐值”建议。</summary>
public sealed class ParameterTuningAdvisorTests
{
    private static ParameterRecommendation Find(TuningAdvice advice, string parameter)
        => Assert.Single(advice.Recommendations, rec => rec.Parameter == parameter);

    [Fact]
    public void HealthyInputProducesNoIssuesOrRecommendations()
    {
        var advice = ParameterTuningAdvisor.Advise(new CaliperTuningInput(
            CurrentEdgeThreshold: 30,
            CurrentSigma: 1.2,
            CurrentCaliperWidth: 12,
            CurrentCaliperCount: 30,
            MinEdgeContrast: 20,
            MeanEdgeContrast: 80,
            ExpectedPolarity: "any",
            SearchAngleDeg: 90,
            ExpectedPerpendicularDeg: 90,
            RoiCoverageRatio: 1,
            ValidCaliperCount: 30));

        Assert.Empty(advice.Issues);
        Assert.Empty(advice.Recommendations);
        Assert.Contains("未发现", advice.Summary);
    }

    [Fact]
    public void FailingCaliperRunDiagnosesAllSevenConditionsAndRecommendsParameters()
    {
        var advice = ParameterTuningAdvisor.Advise(new CaliperTuningInput(
            NodeType: "measure.caliper",
            CurrentEdgeThreshold: 50,
            CurrentSigma: 2.5,
            CurrentCaliperWidth: 5,
            CurrentCaliperCount: 10,
            MinEdgeContrast: 60,
            MeanEdgeContrast: 30,
            ExpectedPolarity: "darkToLight",
            DetectedPolarity: "lightToDark",
            SearchAngleDeg: 45,
            ExpectedPerpendicularDeg: 90,
            OverexposedRatio: 0.05,
            SubpixelUncertaintyPx: 0.9,
            SubpixelUncertaintyLimitPx: 0.5,
            RoiCoverageRatio: 0.3,
            MinRoiCoverageRatio: 0.6,
            ValidCaliperCount: 3,
            MinValidCaliperCount: 8));

        var codes = advice.Issues.Select(issue => issue.Code).ToHashSet();
        foreach (var expected in new[]
        {
            "roi-coverage-low", "low-contrast", "polarity-mismatch", "search-direction",
            "overexposed", "subpixel-unstable", "insufficient-valid-calipers"
        })
        {
            Assert.Contains(expected, codes);
        }

        Assert.Equal("25", Find(advice, "edgeThreshold").Recommended);   // 50→25
        Assert.Equal("1.2", Find(advice, "sigma").Recommended);          // 2.5→1.2
        Assert.Equal("12", Find(advice, "caliperWidth").Recommended);    // 5→12
        Assert.Equal("30", Find(advice, "caliperCount").Recommended);    // 10→30
        Assert.Equal("lightToDark", Find(advice, "polarity").Recommended);
        Assert.Equal("90", Find(advice, "searchAngleDeg").Recommended);
    }

    [Fact]
    public void RoiCoverageAndOverexposureAreDetectedIndependently()
    {
        var roi = ParameterTuningAdvisor.Advise(new CaliperTuningInput(RoiCoverageRatio: 0.2, CurrentEdgeThreshold: 20, MeanEdgeContrast: 100));
        Assert.Contains(roi.Issues, issue => issue.Code == "roi-coverage-low");

        var over = ParameterTuningAdvisor.Advise(new CaliperTuningInput(OverexposedRatio: 0.1, CurrentEdgeThreshold: 20, MeanEdgeContrast: 100));
        Assert.Contains(over.Issues, issue => issue.Code == "overexposed");
    }

    [Fact]
    public void MarkdownRendersParameterTable()
    {
        var advice = ParameterTuningAdvisor.Advise(new CaliperTuningInput(
            MeanEdgeContrast: 10, MinEdgeContrast: 60, CurrentEdgeThreshold: 50));
        var markdown = ParameterTuningAdvisor.RenderMarkdown(advice);
        Assert.Contains("| 参数 | 当前值 | 推荐值 | 原因 |", markdown);
        Assert.Contains("edgeThreshold", markdown);
        Assert.Contains("25", markdown);
    }
}