using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>6.1-6.3 fitCircle P0: small-arc priors/policy, centre confidence ellipse and multi-circle competition review.</summary>
public sealed class FitCircleP0Tests
{
    private static VisionPoint2D[] Arc(double cx, double cy, double radius, double startDeg, double sweepDeg, int count,
        double radialNoise = 0, int seed = 1)
    {
        var state = unchecked((uint)seed * 2654435761u + 1u);
        var points = new VisionPoint2D[count];
        var full = Math.Abs(sweepDeg - 360) < 1e-9;
        for (var i = 0; i < count; i++)
        {
            var deg = full ? startDeg + 360.0 * i / count : startDeg + sweepDeg * i / Math.Max(1, count - 1);
            var angle = deg * Math.PI / 180;
            var r = radius + (radialNoise > 0 ? radialNoise * Gaussian(ref state) : 0);
            points[i] = new VisionPoint2D(cx + r * Math.Cos(angle), cy + r * Math.Sin(angle));
        }
        return points;
    }

    private static double Uniform(ref uint state)
    {
        state = unchecked(state * 1664525u + 1013904223u);
        return (state >> 8) / (double)(1 << 24);
    }

    private static double Gaussian(ref uint state)
    {
        var u1 = Math.Max(1e-12, Uniform(ref state));
        var u2 = Uniform(ref state);
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    private static async Task<NodeExecutorResult> Run(VisionPoint2D[] points, object parameters,
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        var inputs = new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(points) };
        if (extraInputs is not null) foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;
        var parametersJson = JsonSerializer.SerializeToElement(parameters);
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson.GetRawText())!;
        var definition = new NodeDefinition("n1", "measure.fitCircle", null, null, dict);
        return await new FitCircleNode().ExecuteAsync(new NodeExecutionContext(inputs), definition, CancellationToken.None);
    }

    [Fact]
    public async Task ShortArcBelow45_DefaultAutoFailsHighRisk_ButAllowPolicyKeepsFit()
    {
        var points = Arc(100, 100, 40, 0, 30, 25, 0.01, 3);
        var auto = await Run(points, new { });
        Assert.True(auto.Outputs["fitFound"].Require<bool>("fitFound"));
        Assert.False(auto.Outputs["found"].Require<bool>("found"));
        Assert.Equal("small-arc-high-risk", auto.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("highRisk", auto.Outputs["arcRiskLevel"].Require<string>("arcRiskLevel"));
        Assert.Equal("highRisk", auto.Outputs["smallArcRiskLevel"].Require<string>("smallArcRiskLevel"));
        Assert.False(auto.Outputs["smallArcAccepted"].Require<bool>("smallArcAccepted"));
        Assert.Equal("auto", auto.Outputs["smallArcPolicy"].Require<string>("smallArcPolicy"));

        var allow = await Run(points, new { smallArcPolicy = "allow" });
        Assert.True(allow.Outputs["found"].Require<bool>("found"));
        Assert.Equal("highRisk", allow.Outputs["arcRiskLevel"].Require<string>("arcRiskLevel"));
        Assert.True(allow.Outputs["smallArcAccepted"].Require<bool>("smallArcAccepted"));
    }

    [Fact]
    public async Task ShortArcWithRadiusPrior_IsStabilizedAndPasses()
    {
        var points = Arc(100, 100, 40, 0, 30, 25, 0.02, 7);
        var free = await Run(points, new { smallArcPolicy = "allow" });
        var constrained = await Run(points, new { expectedRadius = 40.0, radiusPriorTolerance = 0.1, smallArcPolicy = "auto" });
        Assert.True(constrained.Outputs["found"].Require<bool>("found"));
        Assert.True(constrained.Outputs["radiusPriorApplied"].Require<bool>("radiusPriorApplied"));
        Assert.True(constrained.Outputs["priorApplied"].Require<bool>("priorApplied"));
        Assert.True(constrained.Outputs["smallArcAccepted"].Require<bool>("smallArcAccepted"));
        Assert.InRange(constrained.Outputs["radius"].Require<double>("radius"), 39.9, 40.1);
        Assert.True(constrained.Outputs["radiusStdDev"].Require<double>("radiusStdDev")
            < free.Outputs["radiusStdDev"].Require<double>("radiusStdDev"));
        Assert.True(constrained.Outputs["radiusUncertainty"].Require<double>("radiusUncertainty")
            <= constrained.Outputs["maxRadiusUncertainty"].Require<double>("maxRadiusUncertainty") + 1e9);
        var center = constrained.Outputs["center"].Require<VisionPoint2D>("center");
        var freeCenter = free.Outputs["center"].Require<VisionPoint2D>("center");
        var centerError = Math.Sqrt((center.X - 100) * (center.X - 100) + (center.Y - 100) * (center.Y - 100));
        var freeError = Math.Sqrt((freeCenter.X - 100) * (freeCenter.X - 100) + (freeCenter.Y - 100) * (freeCenter.Y - 100));
        Assert.True(centerError <= freeError + 0.25);
    }

    [Fact]
    public async Task ShortArcWithExpectedCenterPort_AppliesCenterPrior()
    {
        var points = Arc(100, 100, 40, 0, 35, 28, 0.02, 11);
        var result = await Run(points, new { centerPriorTolerance = 0.2, expectedRadius = 40.0, radiusPriorTolerance = 0.2 },
            new Dictionary<string, VisionValue> { ["expectedCenter"] = VisionValue.Point(new VisionPoint2D(100, 100)) });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["centerPriorApplied"].Require<bool>("centerPriorApplied"));
        Assert.True(result.Outputs["centerPriorWithinTolerance"].Require<bool>("centerPriorWithinTolerance"));
        var center = result.Outputs["center"].Require<VisionPoint2D>("center");
        Assert.InRange(Math.Sqrt((center.X - 100) * (center.X - 100) + (center.Y - 100) * (center.Y - 100)), 0, 0.2);
        Assert.InRange(result.Outputs["centerPriorDeviationPx"].Require<double>("centerPriorDeviationPx"), 0, 0.2);
    }

    [Fact]
    public async Task SmallArcPolicy_RequirePriorRejectAndWarnBehaveExplicitly()
    {
        var arc60 = Arc(60, 80, 35, 10, 60, 24, 0.01, 4);
        var require = await Run(arc60, new { smallArcPolicy = "requirePrior" });
        Assert.False(require.Outputs["found"].Require<bool>("found"));
        Assert.Equal("small-arc-prior-required", require.Outputs["reason"].Require<string>("reason"));
        var withPrior = await Run(arc60, new { smallArcPolicy = "requirePrior", expectedRadius = 35.0, radiusPriorTolerance = 0.2 });
        Assert.True(withPrior.Outputs["found"].Require<bool>("found"));

        var arc30 = Arc(60, 80, 35, 0, 30, 20, 0.01, 5);
        var reject = await Run(arc30, new { smallArcPolicy = "reject" });
        Assert.False(reject.Outputs["found"].Require<bool>("found"));
        Assert.Equal("small-arc-high-risk", reject.Outputs["reason"].Require<string>("reason"));
        var warn = await Run(arc30, new { smallArcPolicy = "warn" });
        Assert.True(warn.Outputs["found"].Require<bool>("found"));
        Assert.Equal("review", warn.Outputs["reviewStatus"].Require<string>("reviewStatus"));
        var auto60 = await Run(arc60, new { });
        Assert.True(auto60.Outputs["found"].Require<bool>("found"));
        Assert.Equal("priorRecommended", auto60.Outputs["arcRiskLevel"].Require<string>("arcRiskLevel"));
        Assert.Equal("review", auto60.Outputs["reviewStatus"].Require<string>("reviewStatus"));
    }

    [Fact]
    public async Task UncertaintyGatesAndConfidenceEllipseOutputs_AreConsistent()
    {
        var points = Arc(50, -20, 30, 0, 360, 60, 0.01, 9);
        var ok = await Run(points, new { });
        Assert.Equal("normal", ok.Outputs["arcRiskLevel"].Require<string>("arcRiskLevel"));
        Assert.True(ok.Outputs["centerStdX"].Require<double>("centerStdX") > 0);
        Assert.Equal(ok.Outputs["centerStdDevX"].Require<double>("centerStdDevX"), ok.Outputs["centerStdX"].Require<double>("centerStdX"), 9);
        Assert.Equal(ok.Outputs["centerStdDevY"].Require<double>("centerStdDevY"), ok.Outputs["centerStdY"].Require<double>("centerStdY"), 9);
        Assert.True(ok.Outputs["radiusStdDev"].Require<double>("radiusStdDev") > 0);
        var covariance = JsonDocument.Parse(ok.Outputs["centerCovariance"].Require<string>("centerCovariance")).RootElement;
        Assert.Equal(covariance.GetProperty("xy").GetDouble(), ok.Outputs["centerCovarianceXY"].Require<double>("centerCovarianceXY"), 8);
        var major = ok.Outputs["confidenceEllipseMajor"].Require<double>("confidenceEllipseMajor");
        var minor = ok.Outputs["confidenceEllipseMinor"].Require<double>("confidenceEllipseMinor");
        var angle = ok.Outputs["confidenceEllipseAngle"].Require<double>("confidenceEllipseAngle");
        Assert.True(major > 0 && minor >= 0 && major >= minor - 1e-9);
        Assert.InRange(angle, 0, 180);
        var ellipseJson = JsonDocument.Parse(ok.Outputs["confidenceEllipseJson"].Require<string>("confidenceEllipseJson")).RootElement;
        Assert.Equal(0.95, ellipseJson.GetProperty("level").GetDouble(), 9);
        Assert.Equal(major, ellipseJson.GetProperty("major").GetDouble(), 5);

        var radiusFail = await Run(points, new { maxRadiusUncertainty = 1e-7 });
        Assert.False(radiusFail.Outputs["found"].Require<bool>("found"));
        Assert.Equal("radius-uncertainty-exceeded", radiusFail.Outputs["reason"].Require<string>("reason"));
        var centerFail = await Run(points, new { maxCenterUncertainty = 1e-7 });
        Assert.False(centerFail.Outputs["found"].Require<bool>("found"));
        Assert.Equal("center-uncertainty-exceeded", centerFail.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task InconsistentRadiusPrior_FailsInsteadOfHidingConflict()
    {
        var points = Arc(0, 0, 40, 0, 360, 48);
        var result = await Run(points, new { expectedRadius = 45.0, radiusPriorTolerance = 0.1 });
        Assert.True(result.Outputs["priorConflictsWithData"].Require<bool>("priorConflictsWithData"));
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Contains("radius-prior-exceeded", result.Outputs["qualityViolationsJson"].Require<string>("qualityViolationsJson"));
    }

    [Fact]
    public async Task ExpectedCenterParameterJson_IsParsedAsPrior()
    {
        var points = Arc(80, -30, 25, 0, 360, 40, 0.01, 15);
        var result = await Run(points, new { expectedCenter = "{\"x\":80,\"y\":-30}", expectedRadius = 25.0, radiusPriorTolerance = 0.05 });
        Assert.True(result.Outputs["centerPriorApplied"].Require<bool>("centerPriorApplied"));
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.InRange(result.Outputs["centerPriorDeviationPx"].Require<double>("centerPriorDeviationPx"), 0, 0.05);
    }

    [Fact]
    public async Task MultiCircleCompetition_ReportsOverlapPolarityAndReviewWhenAmbiguous()
    {
        var inner = Arc(0, 0, 30, 0, 360, 36);
        var outer = Arc(0, 0, 40, 0, 360, 36);
        var ambiguous = await Run(inner.Concat(outer).ToArray(), new { maxCircles = 2, expectedRadius = 30.0 });
        Assert.True(ambiguous.Outputs["ambiguousCandidates"].Require<bool>("ambiguousCandidates"));
        Assert.Equal("review", ambiguous.Outputs["reviewStatus"].Require<string>("reviewStatus"));
        Assert.True(ambiguous.Outputs["reviewRequired"].Require<bool>("reviewRequired"));
        Assert.True(ambiguous.Outputs["concentricWithRunnerUp"].Require<bool>("concentricWithRunnerUp"));
        Assert.True(ambiguous.Outputs["candidateOverlapRatio"].Require<double>("candidateOverlapRatio") > 0.5);
        Assert.NotEqual("non-concentric", ambiguous.Outputs["innerOuterPolarity"].Require<string>("innerOuterPolarity"));
        Assert.Contains("ambiguous-candidates", ambiguous.Outputs["reviewReasonsJson"].Require<string>("reviewReasonsJson"));
        var competition = JsonDocument.Parse(ambiguous.Outputs["competitionJson"].Require<string>("competitionJson")).RootElement;
        Assert.True(competition.GetProperty("ambiguous").GetBoolean());
        var candidates = JsonDocument.Parse(ambiguous.Outputs["circleCandidatesJson"].Require<string>("circleCandidatesJson")).RootElement;
        Assert.Equal(2, candidates.GetArrayLength());
        Assert.True(candidates[0].TryGetProperty("confidenceEllipseMajor", out _));
        Assert.True(candidates[0].TryGetProperty("edgePolarity", out _));
        Assert.True(candidates[0].TryGetProperty("theoreticalRadiusDeviation", out _));

        var farFirst = Arc(0, 0, 30, 0, 360, 44);
        var farSecond = Arc(120, 0, 20, 0, 360, 20);
        var distinct = await Run(farFirst.Concat(farSecond).ToArray(), new { maxCircles = 2, expectedRadius = 30.0 });
        Assert.False(distinct.Outputs["ambiguousCandidates"].Require<bool>("ambiguousCandidates"));
        Assert.Equal("ok", distinct.Outputs["reviewStatus"].Require<string>("reviewStatus"));
        Assert.True(distinct.Outputs["bestRunnerUpGap"].Require<double>("bestRunnerUpGap") > 0);
        Assert.InRange(Math.Abs(distinct.Outputs["theoreticalRadiusDeviation"].Require<double>("theoreticalRadiusDeviation")), 0, 1e-3);
    }
}
