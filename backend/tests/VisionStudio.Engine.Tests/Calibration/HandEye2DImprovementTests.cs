using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class HandEye2DImprovementTests
{
    [Fact]
    public async Task HeldOutErrorsSeparateGeneralizationFromFitAndRobustWeightsAreReported()
    {
        var x = new Pose(18, -7, 0.31);
        var y = new Pose(210, 45, -0.2);
        var robots = new[]
        {
            new Pose(0, 0, -0.7), new Pose(70, 20, -0.25), new Pose(120, -40, 0.2), new Pose(-30, 90, 0.65),
            new Pose(55, 105, 1.05), new Pose(160, 35, 1.35), new Pose(95, -65, 0.85), new Pose(-55, 25, 1.2)
        };
        var samples = BuildSamples(x, y, robots);
        var clean = await Solve(JsonSerializer.Serialize(new { samples }), new { mode = "eyeInHand" });
        Assert.Equal("leaveOneOut", clean.Outputs["heldOutValidationMethod"].Require<string>("heldOutValidationMethod"));
        Assert.Equal(8L, clean.Outputs["heldOutSampleCount"].Require<long>("heldOutSampleCount"));
        Assert.InRange(clean.Outputs["heldOutTranslationRms"].Require<double>("heldOutTranslationRms"), 0, 1e-3);
        Assert.InRange(clean.Outputs["heldOutAngleRmsDeg"].Require<double>("heldOutAngleRmsDeg"), 0, 1e-3);
        Assert.InRange(clean.Outputs["translationRms"].Require<double>("translationRms"), 0, 1e-3);
        var cleanWeights = JsonSerializer.Deserialize<double[]>(clean.Outputs["robustWeightsJson"].Require<string>("robustWeightsJson"))!;
        Assert.Equal(8, cleanWeights.Length);
        Assert.All(cleanWeights, weight => Assert.Equal(1d, weight));

        samples[3] = samples[3] with { vision = samples[3].vision with { x = samples[3].vision.x + 12 } };
        var json = JsonSerializer.Serialize(new { samples });
        var plain = await Solve(json, new { mode = "eyeInHand" });
        var residuals = JsonDocument.Parse(plain.Outputs["sampleResidualsJson"].Require<string>("sampleResidualsJson")).RootElement;
        var heldOutMax = plain.Outputs["heldOutMaxTranslationError"].Require<double>("heldOutMaxTranslationError");
        Assert.True(heldOutMax > 5, $"heldOutMaxTranslationError={heldOutMax}");
        var heldOutForOutlier = residuals[3].GetProperty("heldOutTranslationError").GetDouble();
        Assert.True(heldOutForOutlier > 5, $"heldOutTranslationError[3]={heldOutForOutlier}");
        Assert.Equal(1d, residuals[0].GetProperty("robustWeight").GetDouble());

        var robust = await Solve(json, new { mode = "eyeInHand", robustLoss = "tukey" });
        var weights = JsonSerializer.Deserialize<double[]>(robust.Outputs["robustWeightsJson"].Require<string>("robustWeightsJson"))!;
        Assert.Equal(8, weights.Length);
        Assert.Equal(0d, weights[3]);
        Assert.Equal(7L, robust.Outputs["usedSampleCount"].Require<long>("usedSampleCount"));
        Assert.Contains("3", robust.Outputs["outlierSampleIndicesJson"].Require<string>("outlierSampleIndicesJson"));
        var robustResiduals = JsonDocument.Parse(robust.Outputs["sampleResidualsJson"].Require<string>("sampleResidualsJson")).RootElement;
        Assert.Equal(0d, robustResiduals[3].GetProperty("robustWeight").GetDouble());
        Assert.True(robustResiduals[3].GetProperty("excluded").GetBoolean());
        Assert.True(robust.Outputs.ContainsKey("heldOutTranslationRms"));
    }

    [Fact]
    public async Task FourSamplesSkipHeldOutEvaluationButStillReportWeights()
    {
        var x = new Pose(18, -7, 0.31);
        var y = new Pose(210, 45, -0.2);
        var robots = new[] { new Pose(0, 0, -0.7), new Pose(70, 20, -0.25), new Pose(120, -40, 0.2), new Pose(-30, 90, 0.65) };
        var samples = BuildSamples(x, y, robots);
        var result = await Solve(JsonSerializer.Serialize(new { samples }), new { mode = "eyeInHand" });
        Assert.False(result.Outputs.ContainsKey("heldOutTranslationRms"));
        Assert.False(result.Outputs.ContainsKey("heldOutSampleCount"));
        Assert.True(result.Outputs.ContainsKey("robustWeightsJson"));
        var weights = JsonSerializer.Deserialize<double[]>(result.Outputs["robustWeightsJson"].Require<string>("robustWeightsJson"))!;
        Assert.Equal(4, weights.Length);
    }

    [Fact]
    public async Task ReportsNearCoincidentPosePairs()
    {
        var x = new Pose(18, -7, 0.31);
        var y = new Pose(210, 45, -0.2);
        var robots = new[]
        {
            new Pose(0, 0, -0.7), new Pose(0.5, 0.2, -0.695), new Pose(120, -40, 0.2), new Pose(-30, 90, 0.65),
            new Pose(55, 105, 1.05), new Pose(160, 35, 1.35)
        };
        var samples = BuildSamples(x, y, robots);
        var result = await Solve(JsonSerializer.Serialize(new { samples }), new { mode = "eyeInHand" });
        Assert.True(result.Outputs["nearCoincidentPairCount"].Require<long>("nearCoincidentPairCount") >= 1);
        using var pairs = JsonDocument.Parse(result.Outputs["nearCoincidentPairsJson"].Require<string>("nearCoincidentPairsJson"));
        var pair = pairs.RootElement.EnumerateArray().First();
        Assert.Equal(0, pair.GetProperty("indexA").GetInt32());
        Assert.Equal(1, pair.GetProperty("indexB").GetInt32());
        Assert.True(pair.GetProperty("robotNear").GetBoolean());
        Assert.InRange(pair.GetProperty("robotDistance").GetDouble(), 0, 1);
        Assert.InRange(pair.GetProperty("robotAngleDiffDeg").GetDouble(), 0, 1);
    }

    [Fact]
    public async Task SummaryExposesCoordinateFramesAndConversionScale()
    {
        var x = new Pose(18, -7, 0.31);
        var y = new Pose(210, 45, -0.2);
        var robots = new[]
        {
            new Pose(0, 0, -0.7), new Pose(70, 20, -0.25), new Pose(120, -40, 0.2), new Pose(-30, 90, 0.65),
            new Pose(55, 105, 1.05), new Pose(160, 35, 1.35)
        };
        var scaledSamples = robots.Select(r =>
        {
            var vision = Compose(Inverse(x), Compose(Inverse(r), y));
            return new { robot = new { x = r.X, y = r.Y, thetaDeg = r.Theta * 180 / Math.PI }, vision = new { x = vision.X / 0.05, y = vision.Y / 0.05, thetaDeg = vision.Theta * 180 / Math.PI } };
        }).ToArray();
        var result = await Solve(JsonSerializer.Serialize(new { samples = scaledSamples }),
            new { mode = "eyeInHand", visionScale = 0.05, sourceUnit = "px", unit = "mm" });
        Assert.Equal("px", result.Summary["sourceUnit"]);
        Assert.Equal("mm", result.Summary["unit"]);
        Assert.Equal(0.05, Assert.IsType<double>(result.Summary["visionScale"]));
        Assert.Equal("Camera", result.Summary["sourceFrame"]);
        Assert.Equal("RobotTool", result.Summary["targetFrame"]);
        Assert.True(result.Summary.ContainsKey("heldOutTranslationRms"));
        Assert.True(result.Summary.ContainsKey("robustWeights"));
    }

    private static async Task<NodeExecutorResult> Solve(string samplesJson, object settings)
    {
        var payload = JsonSerializer.SerializeToElement(settings);
        var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(payload.GetRawText())!;
        parameters["samplesJson"] = JsonSerializer.SerializeToElement(samplesJson);
        var node = new NodeDefinition("n", "calibration.handEye2D", null, null, parameters);
        return await new PlanarHandEyeCalibrationNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, default);
    }

    private static Sample[] BuildSamples(Pose x, Pose y, Pose[] robots) => robots.Select(r =>
    {
        var vision = Compose(Inverse(x), Compose(Inverse(r), y));
        return new Sample(
            new PoseDto(r.X, r.Y, r.Theta * 180 / Math.PI),
            new PoseDto(vision.X, vision.Y, vision.Theta * 180 / Math.PI));
    }).ToArray();

    private sealed record PoseDto(double x, double y, double thetaDeg);
    private sealed record Sample(PoseDto robot, PoseDto vision);
    private readonly record struct Pose(double X, double Y, double Theta);

    private static Pose Compose(Pose a, Pose b)
    {
        var c = Math.Cos(a.Theta); var s = Math.Sin(a.Theta);
        return new(a.X + c * b.X - s * b.Y, a.Y + s * b.X + c * b.Y, a.Theta + b.Theta);
    }

    private static Pose Inverse(Pose p)
    {
        var c = Math.Cos(p.Theta); var s = Math.Sin(p.Theta);
        return new(-c * p.X - s * p.Y, s * p.X - c * p.Y, -p.Theta);
    }
}
