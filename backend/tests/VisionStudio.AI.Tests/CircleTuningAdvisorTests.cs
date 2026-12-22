using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;

namespace VisionStudio.AI.Tests;

public sealed class CircleTuningAdvisorTests
{
    [Fact]
    public void InsufficientValidCalipers_ProducesCriticalAndActionableRecommendations()
    {
        var input = new CircleDiagnosticInput(
            NodeId: "circle-1",
            NominalRadius: 100,
            FitError: 0.8,
            CaliperCount: 72,
            ValidCaliperCount: 12,
            MinContrast: 8,
            MeanEdgeContrast: 5,
            RadialBand: 8,
            Sigma: 1,
            MaxFitErrorLimit: 0.5,
            OverexposedRatio: 0.08,
            Found: false,
            FailureReason: "insufficient-valid-calipers");

        var result = CircleTuningAdvisor.Advise(input);

        Assert.Equal("Critical", result.Severity);
        Assert.Contains(result.Findings, finding => finding.ReasonCode == "insufficient-valid-calipers");
        Assert.Contains(result.Findings, finding => finding.ReasonCode == "low-edge-contrast");
        Assert.Contains(result.Findings, finding => finding.ReasonCode == "overexposed");
        Assert.Contains(result.Findings, finding => finding.ReasonCode == "high-fit-residual");
        Assert.Contains(result.Recommendations, recommendation => recommendation.Parameter == "caliperCount");
        Assert.Contains(result.Recommendations, recommendation => recommendation.Parameter == "radialBand");
        Assert.Contains(result.Recommendations, recommendation => recommendation.Parameter == "minContrast");
        Assert.Contains(result.Recommendations, recommendation => recommendation.Parameter == "maxFitOutliers");
        Assert.All(result.Recommendations, recommendation =>
        {
            Assert.InRange(recommendation.Confidence, 0, 1);
            Assert.Contains(recommendation.Risk, new[] { "Low", "Medium", "High" });
        });
    }

    [Fact]
    public void ReasonableParameters_ProduceInfoOnly()
    {
        var input = new CircleDiagnosticInput(
            NodeId: "circle-1",
            NominalRadius: 100,
            FittedRadius: 100.05,
            FitError: 0.1,
            CaliperCount: 72,
            ValidCaliperCount: 70,
            MinContrast: 8,
            MeanEdgeContrast: 50,
            RadialBand: 8,
            Sigma: 1,
            MaxFitErrorLimit: 1,
            FitRadiusTolerance: 1,
            CoverageDeg: 350,
            MinCoverageDegLimit: 300,
            Found: true);

        var result = CircleTuningAdvisor.Advise(input);

        Assert.Equal("Info", result.Severity);
        Assert.Single(result.Findings);
        Assert.Equal("no-obvious-issue", result.Findings[0].ReasonCode);
        Assert.Empty(result.Recommendations);
    }

    [Fact]
    public void HistoricalRegression_IsReportedFromSampleSummaries()
    {
        var input = new CircleDiagnosticInput(
            NodeId: "circle-1",
            FitError: 0.4,
            CaliperCount: 72,
            ValidCaliperCount: 60,
            MeanEdgeContrast: 30,
            MaxFitErrorLimit: 1,
            Found: true,
            SuccessfulSamples:
            [
                new AiSampleSummary("ok-1", "OK", FitError: 0.1),
                new AiSampleSummary("ok-2", "OK", FitError: 0.12),
                new AiSampleSummary("ok-3", "OK", FitError: 0.09)
            ]);

        var result = CircleTuningAdvisor.Advise(input);

        Assert.Contains(result.Findings, finding => finding.ReasonCode == "historical-regression");
        Assert.Contains(result.Evidence, item => item.StartsWith("historicalOkSamples=3", StringComparison.Ordinal));
    }

    [Fact]
    public void RadiusOutsideTolerance_IsHighRiskRecommendation()
    {
        var input = new CircleDiagnosticInput(
            NodeId: "circle-1",
            NominalRadius: 100,
            FittedRadius: 105,
            FitError: 0.05,
            CaliperCount: 72,
            ValidCaliperCount: 70,
            MeanEdgeContrast: 30,
            FitRadiusTolerance: 1,
            Found: true);

        var result = CircleTuningAdvisor.Advise(input);

        var radius = Assert.Single(result.Recommendations, recommendation => recommendation.Parameter == "radius");
        Assert.Equal("High", radius.Risk);
        Assert.Equal("105", radius.RecommendedValue);
    }

    [Fact]
    public void NonFiniteInput_IsRejected()
    {
        var input = new CircleDiagnosticInput(NodeId: "circle-1", FitError: double.NaN);

        Assert.Throws<ArgumentException>(() => CircleTuningAdvisor.Advise(input));
    }
}