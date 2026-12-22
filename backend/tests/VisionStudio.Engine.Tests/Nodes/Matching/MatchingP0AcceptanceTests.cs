using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Section 8 P0 模板匹配与形状匹配验收测试：
/// 1. 唯一性评价输出（bestScore / secondBestScore / scoreMargin / ambiguityScore / isUnique）与重复纹理歧义识别（含 maxTargets=1）；
/// 2. 形状匹配三种极性模式（use_polarity / ignore_global_polarity / ignore_local_polarity）；
/// 3. 亚像素位置误差 <= 0.1 px、亚角度误差 <= 0.05 deg；
/// 4. 30% 局部遮挡单独考核；
/// 5. ±30% 光照变化单独考核。
/// </summary>
public sealed class MatchingP0AcceptanceTests
{
    private static readonly string[] UniquenessOutputs =
    [
        "bestScore", "secondBestScore", "scoreMargin", "ambiguityScore", "isUnique"
    ];

    [Fact]
    public void Catalog_AllMatchingNodesDeclareUniquenessOutputs()
    {
        foreach (var type in new[] { "match.template", "match.shape", "match.feature", "contour.matchXld" })
        {
            var item = BuiltInNodeCatalog.Require(type);
            foreach (var output in UniquenessOutputs)
                Assert.Contains(item.Outputs, port => port.Name == output);
        }
    }

    [Fact]
    public async Task TemplateMatch_RepetitiveTexture_DetectsAmbiguityEvenWithMaxTargetsOne()
    {
        using var template = TexturedTemplate(36, 36);

        // Unique scene: single target
        using var uniqueScene = new Mat(180, 180, MatType.CV_8UC1, Scalar.All(20));
        Paste(uniqueScene, template, 70, 70);

        var unique = await RunTemplate(uniqueScene, template, """{"minScore":0.6,"maxTargets":1,"angleRangeDeg":0}""");
        Assert.True(unique.Outputs["found"].Require<bool>("found"));
        Assert.True(unique.Outputs["isUnique"].Require<bool>("isUnique"));
        Assert.Equal(unique.Outputs["score"].Require<double>("score"), unique.Outputs["bestScore"].Require<double>("bestScore"), 6);
        Assert.True(unique.Outputs["scoreMargin"].Require<double>("scoreMargin") >= 0.05);
        Assert.True(unique.Outputs["ambiguityScore"].Require<double>("ambiguityScore") <= 0.92);

        // Repetitive scene: three identical targets (A, B, C) with maxTargets=1
        using var repetitiveScene = new Mat(220, 220, MatType.CV_8UC1, Scalar.All(20));
        Paste(repetitiveScene, template, 20, 30);
        Paste(repetitiveScene, template, 90, 30);
        Paste(repetitiveScene, template, 160, 30);

        var ambiguous = await RunTemplate(repetitiveScene, template, """{"minScore":0.6,"maxTargets":1,"angleRangeDeg":0}""");
        Assert.True(ambiguous.Outputs["found"].Require<bool>("found"));
        Assert.True(ambiguous.Outputs["bestScore"].Require<double>("bestScore") > 0.9);
        Assert.True(ambiguous.Outputs["secondBestScore"].Require<double>("secondBestScore") > 0.9);
        Assert.True(ambiguous.Outputs["scoreMargin"].Require<double>("scoreMargin") < 0.05);
        Assert.True(ambiguous.Outputs["ambiguityScore"].Require<double>("ambiguityScore") > 0.92);
        Assert.False(ambiguous.Outputs["isUnique"].Require<bool>("isUnique"));

        var diag = JsonDocument.Parse(ambiguous.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.False(diag.GetProperty("isUnique").GetBoolean());
        Assert.True(diag.GetProperty("secondBestScore").GetDouble() > 0.9);
    }

    [Theory]
    [InlineData("native")]
    [InlineData("managedChamfer")]
    public async Task ShapeMatch_RepetitiveTexture_DetectsAmbiguityEvenWithMaxTargetsOne(string engine)
    {
        using var template = AsymmetricPolygonTemplate(60, 60);
        using var repetitiveScene = new Mat(240, 240, MatType.CV_8UC1, Scalar.All(25));
        Paste(repetitiveScene, template, 15, 30);
        Paste(repetitiveScene, template, 95, 30);
        Paste(repetitiveScene, template, 165, 130);

        var result = await RunShape(repetitiveScene, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.5,
            ["maxTargets"] = 1,
            ["angleRangeDeg"] = 0,
            ["searchAngleStartDeg"] = 0,
            ["searchAngleEndDeg"] = 0
        });
        Assert.True(result.Outputs["found"].Require<bool>("found"), Diagnostics(result));
        Assert.True(result.Outputs["bestScore"].Require<double>("bestScore") > 0.7);
        Assert.True(result.Outputs["secondBestScore"].Require<double>("secondBestScore") > 0.7);
        Assert.True(result.Outputs["scoreMargin"].Require<double>("scoreMargin") < 0.05);
        Assert.True(result.Outputs["ambiguityScore"].Require<double>("ambiguityScore") > 0.92);
        Assert.False(result.Outputs["isUnique"].Require<bool>("isUnique"));
    }

    [Theory]
    [InlineData("native")]
    [InlineData("managedChamfer")]
    public async Task ShapeMatch_IgnoreLocalPolarity_MatchesMixedPolarityScene(string engine)
    {
        using var template = BrightRectOnDark(80, 80, 18, 20, 44, 32);

        // Build a scene where the left half is bright-on-dark and the right half is dark-on-bright.
        using var mixedScene = new Mat(180, 180, MatType.CV_8UC1, Scalar.All(30));
        Cv2.Rectangle(mixedScene, new Rect(90, 0, 90, 180), Scalar.All(220), -1);
        Cv2.Rectangle(mixedScene, new Rect(68, 70, 22, 32), Scalar.All(220), -1);
        Cv2.Rectangle(mixedScene, new Rect(90, 70, 22, 32), Scalar.All(30), -1);

        var globalBidirectional = await RunShape(mixedScene, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.75,
            ["polarityMode"] = "bidirectional",
            ["angleRangeDeg"] = 0,
            ["searchAngleStartDeg"] = 0,
            ["searchAngleEndDeg"] = 0
        });
        Assert.False(globalBidirectional.Outputs["found"].Require<bool>("found"),
            $"ignore_global_polarity should not reach 0.75 on mixed local polarity: {Diagnostics(globalBidirectional)}");

        var localPolarity = await RunShape(mixedScene, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.70,
            ["polarityMode"] = "local",
            ["angleRangeDeg"] = 0,
            ["searchAngleStartDeg"] = 0,
            ["searchAngleEndDeg"] = 0
        });
        Assert.True(localPolarity.Outputs["found"].Require<bool>("found"), Diagnostics(localPolarity));
        Assert.Equal("ignore_local_polarity", localPolarity.Outputs["polarityMode"].Require<string>("polarityMode"));
        Assert.True(localPolarity.Outputs["edgeCoverage"].Require<double>("edgeCoverage") >= 0.70);
    }

    [Fact]
    public async Task TemplateMatch_SubpixelPositionAccuracy_WithinZeroPointOnePx()
    {
        using var template = SmoothGaussianBlobTemplate(49, 49);
        const double shiftX = 0.35;
        const double shiftY = -0.28;
        const double pasteX = 60.0;
        const double pasteY = 65.0;

        using var scene = RenderShiftedTemplateScene(180, 180, template, pasteX + shiftX, pasteY + shiftY);
        var result = await RunTemplate(scene, template, """{"minScore":0.7,"angleRangeDeg":0,"subpixel":true}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"));

        var expectedTopLeftX = pasteX + shiftX;
        var expectedTopLeftY = pasteY + shiftY;
        var actualX = result.Outputs["x"].Require<double>("x");
        var actualY = result.Outputs["y"].Require<double>("y");
        var errorPx = Math.Sqrt(Math.Pow(actualX - expectedTopLeftX, 2) + Math.Pow(actualY - expectedTopLeftY, 2));
        Assert.True(errorPx <= 0.1, $"Expected subpixel error <= 0.1 px, got {errorPx:F4} px (actual=({actualX:F3},{actualY:F3}), expected=({expectedTopLeftX:F3},{expectedTopLeftY:F3}))");
    }

    [Fact]
    public async Task ShapeMatch_Native_SubpixelAndSubAngleAccuracy_WithinThresholds()
    {
        using var template = SymmetricWithNotchTemplate(65, 65);
        using var binary = new Mat();
        Cv2.Threshold(template, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var bestContour = contours.OrderByDescending(c => Cv2.ContourArea(c)).First();
        var moments = Cv2.Moments(bestContour);
        var originX = moments.M10 / moments.M00;
        var originY = moments.M01 / moments.M00;

        var cases = new (double ShiftX, double ShiftY, double AngleDeg)[]
        {
            (0.00, 0.00, 0.00),
            (0.25, -0.25, 8.23),
            (0.40, 0.30, -11.42),
            (-0.35, 0.15, 15.67),
            (0.15, -0.40, -5.84)
        };

        const double pasteX = 70.0;
        const double pasteY = 75.0;
        var posErrors = new List<double>(cases.Length);
        var angleErrors = new List<double>(cases.Length);

        foreach (var (shiftX, shiftY, expectedAngleDeg) in cases)
        {
            var ix = (int)Math.Floor(pasteX + shiftX);
            var iy = (int)Math.Floor(pasteY + shiftY);
            var fracX = (pasteX + shiftX) - ix;
            var fracY = (pasteY + shiftY) - iy;
            var center = new Point2f((float)(ix + (template.Width - 1) / 2.0), (float)(iy + (template.Height - 1) / 2.0));
            using var rot = Cv2.GetRotationMatrix2D(center, expectedAngleDeg, 1.0);
            rot.Set(0, 2, rot.Get<double>(0, 2) + fracX);
            rot.Set(1, 2, rot.Get<double>(1, 2) + fracY);
            var ox = ix + originX;
            var oy = iy + originY;
            var expectedSceneX = rot.Get<double>(0, 0) * ox + rot.Get<double>(0, 1) * oy + rot.Get<double>(0, 2);
            var expectedSceneY = rot.Get<double>(1, 0) * ox + rot.Get<double>(1, 1) * oy + rot.Get<double>(1, 2);

            using var scene = RenderRotatedShiftedScene(220, 220, template, pasteX + shiftX, pasteY + shiftY, expectedAngleDeg);
            var result = await RunShape(scene, template, "native", new Dictionary<string, object?>
            {
                ["minScore"] = 0.6,
                ["angleRangeDeg"] = 30,
                ["searchAngleStartDeg"] = -30,
                ["searchAngleEndDeg"] = 30,
                ["angleStepDeg"] = 1,
                ["subpixel"] = true
            });
            Assert.True(result.Outputs["found"].Require<bool>("found"), Diagnostics(result));

            var actualX = result.Outputs["x"].Require<double>("x");
            var actualY = result.Outputs["y"].Require<double>("y");
            var actualAngle = result.Outputs["angle"].Require<double>("angle");
            posErrors.Add(Math.Sqrt(Math.Pow(actualX - expectedSceneX, 2) + Math.Pow(actualY - expectedSceneY, 2)));
            angleErrors.Add(Math.Abs(VisionTransform2D.NormalizeAngleDeg(actualAngle - expectedAngleDeg)));
        }

        var meanPosErrorPx = posErrors.Average();
        var meanAngleErrorDeg = angleErrors.Average();
        Assert.True(meanPosErrorPx <= 0.1, $"Expected mean shape subpixel error <= 0.1 px, got {meanPosErrorPx:F4} px (errors: {string.Join(", ", posErrors.Select(e => e.ToString("F3")))})");
        Assert.True(meanAngleErrorDeg <= 0.05, $"Expected mean shape sub-angle error <= 0.05 deg, got {meanAngleErrorDeg:F4} deg (errors: {string.Join(", ", angleErrors.Select(e => e.ToString("F3")))})");
    }

    [Fact]
    public async Task TemplateAndShape_ThirtyPercentOcclusion_RemainsDetectableAndMeasured()
    {
        using var template = TexturedTemplate(44, 44);
        using var occludedTemplateScene = new Mat(180, 180, MatType.CV_8UC1, Scalar.All(25));
        Paste(occludedTemplateScene, template, 65, 65);
        // Occlude ~30% of the template area (13 of 44 columns).
        Cv2.Rectangle(occludedTemplateScene, new Rect(65 + 31, 65, 13, 44), Scalar.All(25), -1);

        var tplResult = await RunTemplate(occludedTemplateScene, template, """{"minScore":0.4,"angleRangeDeg":0,"occlusionThreshold":35}""");
        Assert.True(tplResult.Outputs["found"].Require<bool>("found"));
        Assert.InRange(tplResult.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 0.15, 0.65);

        using var shapeTemplate = BrightRectOnDark(80, 80, 20, 20, 40, 28);
        using var shapeScene = BrightRectOnDark(180, 180, 70, 70, 40, 28);
        Cv2.Rectangle(shapeScene, new Rect(70 + 28, 70, 12, 28), Scalar.All(30), -1);

        var shapeResult = await RunShape(shapeScene, shapeTemplate, "native", new Dictionary<string, object?> { ["minScore"] = 0.35 });
        Assert.True(shapeResult.Outputs["found"].Require<bool>("found"));
        Assert.InRange(shapeResult.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 0.15, 0.50);
    }

    [Theory]
    [InlineData(1.30, 20)]
    [InlineData(0.70, -15)]
    public async Task TemplateAndShape_IlluminationChangePlusMinus30Percent_RemainsDetectable(double gain, double offset)
    {
        using var template = TexturedTemplate(40, 40);
        using var scene = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(35));
        PasteLinear(scene, template, 55, 60, gain, offset);

        var tplResult = await RunTemplate(scene, template, """{"method":"zncc","minScore":0.7,"angleRangeDeg":0}""");
        Assert.True(tplResult.Outputs["found"].Require<bool>("found"), $"Template match failed at gain={gain}, offset={offset}");
        Assert.True(tplResult.Outputs["score"].Require<double>("score") >= 0.85);

        using var shapeTemplate = AsymmetricPolygonTemplate(60, 60);
        using var shapeScene = new Mat(180, 180, MatType.CV_8UC1, Scalar.All(30));
        PasteLinear(shapeScene, shapeTemplate, 60, 60, gain, offset);

        var shapeResult = await RunShape(shapeScene, shapeTemplate, "native", new Dictionary<string, object?>
        {
            ["minScore"] = 0.5,
            ["angleRangeDeg"] = 0,
            ["searchAngleStartDeg"] = 0,
            ["searchAngleEndDeg"] = 0
        });
        Assert.True(shapeResult.Outputs["found"].Require<bool>("found"), $"Shape match failed at gain={gain}, offset={offset}: {Diagnostics(shapeResult)}");
    }

    private static async Task<NodeExecutorResult> RunTemplate(Mat scene, Mat template, string parametersJson)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(scene.Clone())),
            ["template"] = VisionValue.Image(VisionImage.Own(template.Clone()))
        };
        try
        {
            var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson)!;
            var node = new NodeDefinition("t", "match.template", null, null, parameters);
            return await new TemplateMatchNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as VisionImage)?.Dispose();
        }
    }

    private static async Task<NodeExecutorResult> RunShape(Mat scene, Mat template, string engine, Dictionary<string, object?> extraParams)
    {
        var dict = new Dictionary<string, object?>(extraParams)
        {
            ["engine"] = engine,
            ["modelMode"] = "legacy"
        };
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(scene.Clone())),
            ["template"] = VisionValue.Image(VisionImage.Own(template.Clone()))
        };
        try
        {
            var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(dict))!;
            var node = new NodeDefinition("s", "match.shape", null, null, parameters);
            return await new ShapeMatchNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as VisionImage)?.Dispose();
        }
    }

    private static Mat TexturedTemplate(int w, int h)
    {
        var mat = new Mat(h, w, MatType.CV_8UC1, Scalar.All(25));
        var rng = new Random(42);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var val = 80 + 50 * Math.Sin(x * 0.17 + y * 0.11) + rng.Next(-40, 41);
            mat.Set(y, x, (byte)Math.Clamp(Math.Round(val), 0, 255));
        }
        Cv2.Rectangle(mat, new Rect(4, 4, w - 8, h - 8), Scalar.All(220), 2);
        Cv2.Line(mat, new Point(4, 4), new Point(w - 5, h - 5), Scalar.All(200), 2);
        return mat;
    }

    private static Mat SymmetricWithNotchTemplate(int w, int h)
    {
        var mat = new Mat(h, w, MatType.CV_8UC1, Scalar.All(25));
        Cv2.Rectangle(mat, new Rect(12, 14, w - 24, h - 28), Scalar.All(215), -1);
        Cv2.Circle(mat, new Point(w - 16, 18), 6, Scalar.All(25), -1);
        Cv2.GaussianBlur(mat, mat, new Size(3, 3), 0.8);
        return mat;
    }

    private static Mat SmoothGaussianBlobTemplate(int w, int h)
    {
        var mat = new Mat(h, w, MatType.CV_8UC1, Scalar.All(30));
        var cx = (w - 1) / 2.0;
        var cy = (h - 1) / 2.0;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var dx = x - cx;
            var dy = y - cy;
            var g1 = 180 * Math.Exp(-(dx * dx + dy * dy) / (2 * 6.5 * 6.5));
            var g2 = 60 * Math.Exp(-((dx - 6) * (dx - 6) + (dy + 5) * (dy + 5)) / (2 * 3.5 * 3.5));
            mat.Set(y, x, (byte)Math.Clamp(Math.Round(30 + g1 + g2), 0, 255));
        }
        return mat;
    }

    private static Mat AsymmetricPolygonTemplate(int w, int h)
    {
        var mat = new Mat(h, w, MatType.CV_8UC1, Scalar.All(25));
        var pts = new[]
        {
            new Point(12, 14),
            new Point(w - 14, 18),
            new Point(w - 10, h - 16),
            new Point(22, h - 12),
            new Point(10, h / 2)
        };
        Cv2.FillConvexPoly(mat, pts, Scalar.All(215));
        Cv2.GaussianBlur(mat, mat, new Size(3, 3), 0.8);
        return mat;
    }

    private static Mat BrightRectOnDark(int w, int h, int rx, int ry, int rw, int rh)
    {
        var mat = new Mat(h, w, MatType.CV_8UC1, Scalar.All(30));
        Cv2.Rectangle(mat, new Rect(rx, ry, rw, rh), Scalar.All(220), -1);
        return mat;
    }

    private static Mat RenderShiftedTemplateScene(int w, int h, Mat template, double dstX, double dstY)
    {
        var scene = new Mat(h, w, MatType.CV_8UC1, Scalar.All(30));
        using var full = new Mat(h, w, MatType.CV_8UC1, Scalar.All(30));
        var ix = (int)Math.Floor(dstX);
        var iy = (int)Math.Floor(dstY);
        Paste(full, template, ix, iy);
        var fracX = dstX - ix;
        var fracY = dstY - iy;
        using var m = new Mat(2, 3, MatType.CV_64FC1);
        m.Set(0, 0, 1.0); m.Set(0, 1, 0.0); m.Set(0, 2, fracX);
        m.Set(1, 0, 0.0); m.Set(1, 1, 1.0); m.Set(1, 2, fracY);
        Cv2.WarpAffine(full, scene, m, new Size(w, h), InterpolationFlags.Cubic, BorderTypes.Replicate);
        return scene;
    }

    private static Mat RenderRotatedShiftedScene(int w, int h, Mat template, double dstX, double dstY, double angleDeg)
    {
        using var big = new Mat(h, w, MatType.CV_8UC1, Scalar.All(25));
        var ix = (int)Math.Floor(dstX);
        var iy = (int)Math.Floor(dstY);
        Paste(big, template, ix, iy);
        var center = new Point2f((float)(ix + (template.Width - 1) / 2.0), (float)(iy + (template.Height - 1) / 2.0));
        using var rot = Cv2.GetRotationMatrix2D(center, angleDeg, 1.0);
        rot.Set(0, 2, rot.Get<double>(0, 2) + (dstX - ix));
        rot.Set(1, 2, rot.Get<double>(1, 2) + (dstY - iy));
        var scene = new Mat(h, w, MatType.CV_8UC1, Scalar.All(25));
        Cv2.WarpAffine(big, scene, rot, new Size(w, h), InterpolationFlags.Cubic, BorderTypes.Replicate);
        return scene;
    }

    private static void Paste(Mat dst, Mat src, int x, int y)
    {
        using var roi = new Mat(dst, new Rect(x, y, src.Width, src.Height));
        src.CopyTo(roi);
    }

    private static void PasteLinear(Mat dst, Mat src, int x, int y, double gain, double offset)
    {
        using var converted = new Mat();
        src.ConvertTo(converted, MatType.CV_8UC1, gain, offset);
        Paste(dst, converted, x, y);
    }

    private static string Diagnostics(NodeExecutorResult result)
        => result.Outputs.TryGetValue("diagnostics", out var d) ? d.Value?.ToString() ?? "" : "";
}
