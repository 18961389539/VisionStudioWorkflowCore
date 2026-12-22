using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>7.1-7.3 fitLine P0: multi-line extraction/selection, direction continuity and residual morphology.</summary>
public sealed class FitLineP0Tests
{
    private static VisionPoint2D[] NoisyLine(double x0, double y0, double dx, double dy, int count, double noise = 0, int seed = 1)
    {
        var state = unchecked((uint)seed * 2654435761u + 1u);
        var points = new VisionPoint2D[count];
        for (var i = 0; i < count; i++)
        {
            var t = count == 1 ? 0 : i / (double)(count - 1);
            var n = noise > 0 ? noise * Gaussian(ref state) : 0;
            points[i] = new VisionPoint2D(x0 + dx * t, y0 + dy * t + n);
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
        var definition = new NodeDefinition("n1", "measure.fitLine", null, null, dict);
        return await new FitLineNode().ExecuteAsync(new NodeExecutionContext(inputs), definition, CancellationToken.None);
    }

    [Fact]
    public async Task MultipleParallelLines_AreExtractedAndSelectedByExpectedPositionOrSupport()
    {
        var upper = NoisyLine(0, 50, 100, 0, 30, 0.02, 3);
        var lower = NoisyLine(0, 80, 100, 0, 24, 0.02, 5);
        var points = upper.Concat(lower).ToArray();
        var bySupport = await Run(points, new { maxLines = 2 });
        Assert.True(bySupport.Outputs["found"].Require<bool>("found"));
        Assert.Equal(2L, bySupport.Outputs["lineCount"].Require<long>("lineCount"));
        Assert.InRange(bySupport.Outputs["lineOffset"].Require<double>("lineOffset"), 49, 51);
        var byExpected = await Run(points, new
        {
            maxLines = 2, expectedAngleDeg = 0.0, angleToleranceDeg = 2.0, expectedPosition = 80.0,
            lineSelection = "expected"
        });
        Assert.True(byExpected.Outputs["found"].Require<bool>("found"));
        Assert.Equal(2L, byExpected.Outputs["lineCount"].Require<long>("lineCount"));
        Assert.True(byExpected.Outputs["expectedAngleMatched"].Require<bool>("expectedAngleMatched"));
        var byExpectedOffset = byExpected.Outputs["lineOffset"].Require<double>("lineOffset");
        var byExpectedJson = byExpected.Outputs["lineCandidatesJson"].Require<string>("lineCandidatesJson");
        var expectedPosOutput = byExpected.Outputs["expectedPosition"];
        Assert.True(byExpectedOffset is >= 79 and <= 81,
            $"sel={byExpectedOffset} expected={expectedPosOutput} json={byExpectedJson}");
        var selectedIndex = (int)byExpected.Outputs["selectedLineIndex"].Require<long>("selectedLineIndex");
        var candidates = JsonDocument.Parse(byExpected.Outputs["lineCandidatesJson"].Require<string>("lineCandidatesJson")).RootElement;
        Assert.Equal(2, candidates.GetArrayLength());
        Assert.True(candidates[selectedIndex].GetProperty("selected").GetBoolean());
        Assert.InRange(candidates[selectedIndex].GetProperty("signedOffset").GetDouble(), 79, 81);
    }

    [Fact]
    public async Task ExpectedAngleTolerance_FiltersCandidates_AndReportsNoMatch()
    {
        var horizontal = NoisyLine(0, 0, 100, 0, 26, 0.01, 2);
        var tilted = NoisyLine(0, 40, Math.Cos(30 * Math.PI / 180) * 100, Math.Sin(30 * Math.PI / 180) * 100, 24, 0.01, 4);
        var points = horizontal.Concat(tilted).ToArray();
        var match = await Run(points, new { maxLines = 2, expectedAngleDeg = 30.0, angleToleranceDeg = 2.0, lineSelection = "maxSupport" });
        Assert.Equal(2L, match.Outputs["lineCount"].Require<long>("lineCount"));
        Assert.True(match.Outputs["expectedAngleMatched"].Require<bool>("expectedAngleMatched"));
        Assert.InRange(match.Outputs["angleMod180"].Require<double>("angleMod180"), 29, 31);

        var noMatch = await Run(points, new { maxLines = 2, expectedAngleDeg = 70.0, angleToleranceDeg = 2.0 });
        Assert.False(noMatch.Outputs["expectedAngleMatched"].Require<bool>("expectedAngleMatched"));
        Assert.False(noMatch.Outputs["found"].Require<bool>("found"));
        Assert.Equal("no-line-matches-expected-angle", noMatch.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task MinimumLineSeparation_RejectsNearDuplicateSecondLine()
    {
        var first = NoisyLine(0, 50, 100, 0, 24, 0.01, 1);
        var second = NoisyLine(0, 55, 100, 0, 24, 0.01, 2);
        var points = first.Concat(second).ToArray();
        var separated = await Run(points, new { maxLines = 2, minimumLineSeparation = 10.0 });
        Assert.True(separated.Outputs["found"].Require<bool>("found"));
        var sepOffset = separated.Outputs["lineOffset"];
        var sepJson = separated.Outputs["lineCandidatesJson"];
        Assert.True(separated.Outputs["lineCount"].Require<long>("lineCount") == 1,
            $"sel={sepOffset} json={sepJson}");
    }

    [Fact]
    public async Task DirectionPolicies_OrientLineConsistently()
    {
        var horizontal = NoisyLine(100, 20, -100, 0, 20);
        var ltr = await Run(horizontal, new { directionPolicy = "leftToRight" });
        var start = ltr.Outputs["startPoint"].Require<VisionPoint2D>("startPoint");
        var end = ltr.Outputs["endPoint"].Require<VisionPoint2D>("endPoint");
        Assert.True(start.X < end.X);
        Assert.Equal("leftToRight", ltr.Outputs["directionPolicy"].Require<string>("directionPolicy"));
        Assert.InRange(ltr.Outputs["directionAngleDeg"].Require<double>("directionAngleDeg"), 0, 1e-3);
        Assert.Contains("directionFlipped", ltr.Outputs.Keys);

        var vertical = NoisyLine(20, 100, 0, -100, 20);
        var ttb = await Run(vertical, new { directionMode = "topToBottom" });
        var vStart = ttb.Outputs["startPoint"].Require<VisionPoint2D>("startPoint");
        var vEnd = ttb.Outputs["endPoint"].Require<VisionPoint2D>("endPoint");
        Assert.True(vStart.Y < vEnd.Y);
        Assert.InRange(ttb.Outputs["directionAngleDeg"].Require<double>("directionAngleDeg"), 89.9, 90.1);

        var reference = await Run(NoisyLine(0, 0, 100, 0, 20), new { directionPolicy = "referenceDirection", referenceDirectionDeg = 180.0 });
        var rStart = reference.Outputs["startPoint"].Require<VisionPoint2D>("startPoint");
        var rEnd = reference.Outputs["endPoint"].Require<VisionPoint2D>("endPoint");
        Assert.True(rStart.X > rEnd.X);
        Assert.InRange(reference.Outputs["directionAngleDeg"].Require<double>("directionAngleDeg"), 179.5, 180.5);
        Assert.True(reference.Outputs["directionReferenceUsed"].Require<bool>("directionReferenceUsed"));

        var previousLine = new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(-10, 0));
        var previous = await Run(NoisyLine(0, 0, 100, 0, 20), new { directionPolicy = "previousDirection" },
            new Dictionary<string, VisionValue> { ["previousDirection"] = VisionValue.Line(previousLine) });
        var pStart = previous.Outputs["startPoint"].Require<VisionPoint2D>("startPoint");
        var pEnd = previous.Outputs["endPoint"].Require<VisionPoint2D>("endPoint");
        Assert.True(pStart.X > pEnd.X);
        Assert.InRange(previous.Outputs["directionAngleDeg"].Require<double>("directionAngleDeg"), 179.5, 180.5);

        var normal = await Run(NoisyLine(0, 0, 100, 0, 20), new { directionPolicy = "normalVector", normalVector = "[0,-1]" });
        Assert.InRange(normal.Outputs["normalVectorY"].Require<double>("normalVectorY"), -1.0001, -0.9999);
        Assert.InRange(normal.Outputs["directionAngleDeg"].Require<double>("directionAngleDeg"), 179.5, 180.5);
    }

    [Fact]
    public async Task ResidualMorphology_ClassifiesNoiseBulgeCurvatureSpikeAndBimodal()
    {
        var noise = await Run(NoisyLine(0, 0, 100, 0, 51, 0.05, 9), new { });
        Assert.Equal("randomNoise", noise.Outputs["residualPattern"].Require<string>("residualPattern"));
        Assert.Equal(noise.Outputs["residualPattern"].Require<string>("residualPattern"), noise.Outputs["residualMorphology"].Require<string>("residualMorphology"));

        var bulgePoints = Enumerable.Range(0, 61).Select(i =>
        {
            var x = i * 100.0 / 60;
            var bump = 4.0 * Math.Exp(-Math.Pow((x - 50) / 8.0, 2));
            return new VisionPoint2D(x, bump);
        }).ToArray();
        var bulge = await Run(bulgePoints, new { });
        Assert.True(bulge.Outputs["residualPattern"].Require<string>("residualPattern") == "middleBulge",
            bulge.Outputs["residualAnalysisJson"].Require<string>("residualAnalysisJson"));

        var curvedPoints = Enumerable.Range(0, 61).Select(i =>
        {
            var x = i * 100.0 / 60;
            return new VisionPoint2D(x, 12.0 * (1 - Math.Pow((x - 50) / 50.0, 2)));
        }).ToArray();
        var curved = await Run(curvedPoints, new { });
        Assert.True(curved.Outputs["residualPattern"].Require<string>("residualPattern") == "continuousCurvature",
            curved.Outputs["residualAnalysisJson"].Require<string>("residualAnalysisJson"));
        Assert.True(curved.Outputs["residualCurvatureR2"].Require<double>("residualCurvatureR2") > 0.5);

        var spikePoints = NoisyLine(0, 0, 100, 0, 41, 0.01, 12).ToArray();
        spikePoints[20] = new VisionPoint2D(spikePoints[20].X, 6);
        var spike = await Run(spikePoints, new { });
        Assert.Equal("localAbrupt", spike.Outputs["residualPattern"].Require<string>("residualPattern"));
        Assert.True(spike.Outputs["residualLocalAnomalyCount"].Require<long>("residualLocalAnomalyCount") >= 1);

        var mix = NoisyLine(0, 0, 100, 0, 30, 0.01, 13).Concat(NoisyLine(0, 20, 100, 0, 30, 0.01, 14)).ToArray();
        var bimodal = await Run(mix, new { });
        Assert.True(bimodal.Outputs["residualPattern"].Require<string>("residualPattern") == "bimodal",
            bimodal.Outputs["residualAnalysisJson"].Require<string>("residualAnalysisJson"));
        Assert.True(bimodal.Outputs["residualBimodality"].Require<double>("residualBimodality") > 0.7);
        var analysis = JsonDocument.Parse(bimodal.Outputs["residualAnalysisJson"].Require<string>("residualAnalysisJson")).RootElement;
        Assert.Equal("bimodal", analysis.GetProperty("pattern").GetString());
        Assert.True(analysis.GetProperty("profile").GetArrayLength() > 0);
    }
}
