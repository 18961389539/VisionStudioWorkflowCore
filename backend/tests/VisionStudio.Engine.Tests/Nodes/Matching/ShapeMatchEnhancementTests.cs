using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Tests for the 7 shape-matching enhancements:
/// occlusionRatio, multi-target ranking, local deformation, strict angle/scale bounds,
/// calibratedScore/confidence, false-match rejection, target count change detection,
/// and releaseBlocked/verdict gating.
/// </summary>
public sealed class ShapeMatchEnhancementTests
{
    [Fact]
    public async Task OcclusionRatio_AndRequiredPoseOutputs_AreReported()
    {
        using var template = BrightRectOnDark(80, 80, 20, 20, 40, 28);
        using var cleanScene = BrightRectOnDark(180, 180, 70, 70, 40, 28);
        using var occludedScene = BrightRectOnDark(180, 180, 70, 70, 40, 28);
        Cv2.Rectangle(occludedScene, new Rect(70 + 40 - 12, 70, 12, 28), Scalar.All(30), -1);

        var clean = await RunShape(cleanScene, template, "managedChamfer", new() { ["minScore"] = 0.35 });
        var occluded = await RunShape(occludedScene, template, "managedChamfer", new() { ["minScore"] = 0.35 });

        Assert.True(clean.Outputs["found"].Require<bool>("found"));
        Assert.True(occluded.Outputs["found"].Require<bool>("found"));

        var cleanOcc = clean.Outputs["occlusionRatio"].Require<double>("occlusionRatio");
        var occOcc = occluded.Outputs["occlusionRatio"].Require<double>("occlusionRatio");
        Assert.InRange(cleanOcc, 0d, 0.25d);
        Assert.InRange(occOcc, 0.15d, 0.55d);
        Assert.True(occOcc > cleanOcc);

        // Acceptance focus: position, angle, scale, score, calibratedScore, confidence
        Assert.True(clean.Outputs.ContainsKey("position"));
        Assert.True(clean.Outputs.ContainsKey("angle"));
        Assert.True(clean.Outputs.ContainsKey("scale"));
        Assert.True(clean.Outputs.ContainsKey("score"));
        Assert.InRange(clean.Outputs["calibratedScore"].Require<double>("calibratedScore"), 0d, 1d);
        Assert.InRange(clean.Outputs["confidence"].Require<double>("confidence"), 0d, 1d);
    }

    [Fact]
    public async Task MultiTargetRanking_OrdersByCalibratedScoreConfidenceAndPosition()
    {
        using var template = BrightRectOnDark(70, 70, 15, 20, 40, 28);
        using var scene = new Mat(220, 260, MatType.CV_8UC1, Scalar.All(30));
        // Target A (top-left, slightly occluded so lower calibratedScore)
        Cv2.Rectangle(scene, new Rect(30, 30, 40, 28), Scalar.All(220), -1);
        Cv2.Rectangle(scene, new Rect(58, 30, 12, 28), Scalar.All(30), -1);
        // Target B (bottom-right, clean full target -> higher calibratedScore, ranked #1)
        Cv2.Rectangle(scene, new Rect(160, 130, 40, 28), Scalar.All(220), -1);

        var result = await RunShape(scene, template, "managedChamfer", new()
        {
            ["minScore"] = 0.35,
            ["maxTargets"] = 5,
            ["minCenterDistance"] = 40
        });

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(2L, result.Outputs["count"].Require<long>("count"));

        var pos = result.Outputs["position"].Require<VisionPoint2D>("position");
        Assert.InRange(pos.X, 172, 188);
        Assert.InRange(pos.Y, 136, 152);

        var candidates = JsonDocument.Parse(result.Outputs["candidatesJson"].Require<string>("candidatesJson")).RootElement;
        Assert.True(candidates.GetArrayLength() >= 2);
        var first = candidates[0];
        var second = candidates[1];
        Assert.Equal(1, first.GetProperty("rank").GetInt32());
        Assert.Equal(2, second.GetProperty("rank").GetInt32());
        Assert.True(first.GetProperty("calibratedScore").GetDouble() >= second.GetProperty("calibratedScore").GetDouble());
    }

    [Fact]
    public void LocalDeformation_IsSupportedAndMeasuredInChamferSearch()
    {
        var model = new List<ChamferShapeMatching.ModelPoint>();
        for (var x = -20; x <= 20; x += 2) { model.Add(new(x, -14)); model.Add(new(x, 14)); }
        for (var y = -14; y <= 14; y += 2) { model.Add(new(-20, y)); model.Add(new(20, y)); }

        // Deform top & bottom edges outward by 3px in the scene
        var edges = new bool[140, 140];
        foreach (var p in model)
        {
            var dy = p.Y < 0 ? -3 : (p.Y > 0 ? 3 : 0);
            var x = (int)Math.Round(70 + p.X);
            var y = (int)Math.Round(70 + p.Y + dy);
            edges[y, x] = true;
        }
        var dist = ChamferShapeMatching.DistanceTransform(edges);

        var rigidOnly = ChamferShapeMatching.Search(dist, model, new(
            AngleMinDeg: -5, AngleMaxDeg: 5, AngleStepDeg: 5,
            TolerancePx: 1.5, MinScore: 0.75, MaxTargets: 1, MaxDeformationPx: 0));
        var withDeform = ChamferShapeMatching.Search(dist, model, new(
            AngleMinDeg: -5, AngleMaxDeg: 5, AngleStepDeg: 5,
            TolerancePx: 1.5, MinScore: 0.75, MaxTargets: 1, MaxDeformationPx: 5));

        Assert.Empty(rigidOnly);
        var hit = Assert.Single(withDeform);
        Assert.True(hit.MeasuredDeformationPx > 0.5, $"measuredDeformation={hit.MeasuredDeformationPx}");
    }

    [Fact]
    public async Task RotationAndScaleBounds_AreStrictlyEnforced()
    {
        var model = new List<ChamferShapeMatching.ModelPoint>();
        for (var x = -20; x <= 20; x += 2) { model.Add(new(x, -12)); model.Add(new(x, 12)); }
        for (var y = -12; y <= 12; y += 2) { model.Add(new(-20, y)); model.Add(new(20, y)); }
        for (var t = 0d; t <= 1; t += 0.1) model.Add(new(10 * t, -6 * t));

        var edges = new bool[180, 180];
        var rad = 35d * Math.PI / 180d;
        var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        foreach (var p in model)
        {
            var x = (int)Math.Round(90 + (cos * p.X + sin * p.Y) * 1.3);
            var y = (int)Math.Round(90 + (-sin * p.X + cos * p.Y) * 1.3);
            if (x >= 0 && y >= 0 && x < 180 && y < 180) edges[y, x] = true;
        }
        var dist = ChamferShapeMatching.DistanceTransform(edges);

        // Narrow bounds that exclude angle=35, scale=1.3
        var restricted = ChamferShapeMatching.Search(dist, model, new(
            AngleMinDeg: -10, AngleMaxDeg: 10, AngleStepDeg: 5,
            ScaleMin: 0.95, ScaleMax: 1.05, ScaleStep: 0.05,
            MinScore: 0.5, MaxTargets: 3));
        Assert.All(restricted, h =>
        {
            Assert.InRange(h.AngleDeg, -10d - 1e-6, 10d + 1e-6);
            Assert.InRange(h.Scale, 0.95d - 1e-6, 1.05d + 1e-6);
        });

        using var template = BrightRectOnDark(80, 80, 20, 20, 40, 28);
        using var scene = BrightRectOnDark(180, 180, 70, 70, 40, 28);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunShape(scene, template, "managedChamfer", new()
            {
                ["searchAngleStartDeg"] = 20,
                ["searchAngleEndDeg"] = -20
            }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunShape(scene, template, "managedChamfer", new()
            {
                ["searchScaleMinPercent"] = 120,
                ["searchScaleMaxPercent"] = 80
            }));
    }

    [Fact]
    public async Task FalseMatchRejection_RejectsLowContrastAndTextureOnlyScenes()
    {
        using var template = BrightRectOnDark(80, 80, 20, 20, 40, 28);

        // 1. Low contrast / flat scene
        using var flatScene = new Mat(180, 180, MatType.CV_8UC1, Scalar.All(120));
        var flatResult = await RunShape(flatScene, template, "managedChamfer", new() { ["minScore"] = 0.3 });
        Assert.False(flatResult.Outputs["found"].Require<bool>("found"));
        Assert.True(flatResult.Outputs["releaseBlocked"].Require<bool>("releaseBlocked"));
        Assert.Equal("Fail", flatResult.Outputs["verdict"].Require<string>("verdict"));

        // 2. Dense texture/noise scene with no coherent target
        using var textureScene = new Mat(180, 180, MatType.CV_8UC1);
        var rng = new Random(42);
        var noise = new byte[180 * 180];
        rng.NextBytes(noise);
        System.Runtime.InteropServices.Marshal.Copy(noise, 0, textureScene.Data, noise.Length);

        var textureResult = await RunShape(textureScene, template, "managedChamfer", new()
        {
            ["minScore"] = 0.25,
            ["rejectFalseMatches"] = true
        });
        Assert.False(textureResult.Outputs["found"].Require<bool>("found"),
            $"expected texture-only scene to be rejected, diag={textureResult.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")}");
        Assert.True(textureResult.Outputs["releaseBlocked"].Require<bool>("releaseBlocked"));
        Assert.Equal("Fail", textureResult.Outputs["verdict"].Require<string>("verdict"));
    }

    [Fact]
    public async Task TargetCountChangeDetection_AndReleaseGate_WorkEndToEnd()
    {
        using var template = BrightRectOnDark(70, 70, 15, 20, 40, 28);
        using var twoTargetScene = new Mat(220, 260, MatType.CV_8UC1, Scalar.All(30));
        Cv2.Rectangle(twoTargetScene, new Rect(30, 30, 40, 28), Scalar.All(220), -1);
        Cv2.Rectangle(twoTargetScene, new Rect(160, 130, 40, 28), Scalar.All(220), -1);

        // Exact expected count = 2 -> Pass, releaseBlocked = false
        var matchedCount = await RunShape(twoTargetScene, template, "managedChamfer", new()
        {
            ["minScore"] = 0.4,
            ["maxTargets"] = 5,
            ["minCenterDistance"] = 40,
            ["expectedCount"] = 2
        });
        Assert.True(matchedCount.Outputs["found"].Require<bool>("found"));
        Assert.Equal(2L, matchedCount.Outputs["count"].Require<long>("count"));
        Assert.Equal(0L, matchedCount.Outputs["countDelta"].Require<long>("countDelta"));
        Assert.False(matchedCount.Outputs["countChanged"].Require<bool>("countChanged"));
        Assert.False(matchedCount.Outputs["releaseBlocked"].Require<bool>("releaseBlocked"));
        Assert.Equal("Pass", matchedCount.Outputs["verdict"].Require<string>("verdict"));

        // Expected count = 3 (actual 2) -> countChanged = true, releaseBlocked = true, verdict = Uncertain
        var changedCount = await RunShape(twoTargetScene, template, "managedChamfer", new()
        {
            ["minScore"] = 0.4,
            ["maxTargets"] = 5,
            ["minCenterDistance"] = 40,
            ["expectedCount"] = 3
        });
        Assert.True(changedCount.Outputs["found"].Require<bool>("found"));
        Assert.Equal(-1L, changedCount.Outputs["countDelta"].Require<long>("countDelta"));
        Assert.True(changedCount.Outputs["countChanged"].Require<bool>("countChanged"));
        Assert.Contains("count-changed", changedCount.Outputs["countAlert"].Require<string>("countAlert"));
        Assert.True(changedCount.Outputs["releaseBlocked"].Require<bool>("releaseBlocked"));
        Assert.Equal("Uncertain", changedCount.Outputs["verdict"].Require<string>("verdict"));

        // Low-confidence borderline match (slightly occluded so score > minScore but confidence < minConfidence)
        using var borderlineScene = BrightRectOnDark(180, 180, 70, 70, 40, 28);
        Cv2.Rectangle(borderlineScene, new Rect(70 + 40 - 10, 70, 10, 28), Scalar.All(30), -1);
        var lowConfidence = await RunShape(borderlineScene, template, "managedChamfer", new()
        {
            ["minScore"] = 0.35,
            ["maxTargets"] = 1,
            ["minConfidence"] = 0.85
        });
        Assert.True(lowConfidence.Outputs["found"].Require<bool>("found"));
        Assert.True(lowConfidence.Outputs["releaseBlocked"].Require<bool>("releaseBlocked"));
        Assert.Equal("Uncertain", lowConfidence.Outputs["verdict"].Require<string>("verdict"));
    }

    private static Mat BrightRectOnDark(int width, int height, int x, int y, int rectWidth, int rectHeight)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(30));
        using var region = new Mat(mat, new Rect(x, y, rectWidth, rectHeight));
        region.SetTo(Scalar.All(220));
        return mat;
    }

    private static async Task<NodeExecutorResult> RunShape(Mat scene, Mat template, string engine, Dictionary<string, object?> parameters)
    {
        var settings = new Dictionary<string, object?>
        {
            ["engine"] = engine,
            ["minScore"] = 0.4,
            ["maxTargets"] = 1,
            ["searchAngleStartDeg"] = -10,
            ["searchAngleEndDeg"] = 10,
            ["chamferAngleStepDeg"] = 5,
            ["searchScaleMinPercent"] = 100,
            ["searchScaleMaxPercent"] = 100,
            ["chamferTolerancePx"] = 3,
            ["chamferCannyLow"] = 40,
            ["chamferCannyHigh"] = 120,
            ["minContrast"] = 5
        };
        foreach (var pair in parameters) settings[pair.Key] = pair.Value;

        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(scene.Clone())),
            ["template"] = VisionValue.Image(VisionImage.Own(template.Clone()))
        };
        NodeExecutorResult result;
        try
        {
            var node = new NodeDefinition("s", "match.shape", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(settings)));
            result = await new ShapeMatchNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as VisionImage)?.Dispose();
        }
        if (result.Outputs.TryGetValue("image", out var outputImage) && outputImage.Value is VisionImage image)
            image.Dispose();
        return result;
    }
}
