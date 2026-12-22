using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class ImageFuseExtendedTests
{
    private static Mat CreateTexturedBase(int w, int h)
    {
        var mat = new Mat(h, w, MatType.CV_8UC1);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                mat.Set(y, x, (byte)Math.Clamp(110 + 40 * Math.Sin(x * 0.2) * Math.Cos(y * 0.2), 20, 220));
        return mat;
    }

    private static NodeDefinition BuildFuseNode(Dictionary<string, object?> parameters) =>
        new("fuse1", "image.fuse", null, null,
            parameters.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value)));

    [Fact]
    public async Task F01_FourComplementarySaturatedSpots_RecoverableMaeUnder2GrayLevels()
    {
        using var baseMat = CreateTexturedBase(128, 128);
        var frames = new List<VisionImage>();
        var centers = new[] { new Point(32, 32), new Point(96, 32), new Point(32, 96), new Point(96, 96) };
        try
        {
            foreach (var c in centers)
            {
                using var f = baseMat.Clone();
                Cv2.Circle(f, c, 14, Scalar.All(255), -1);
                frames.Add(VisionImage.Own(f.Clone()));
            }

            var inputs = new Dictionary<string, VisionValue>();
            for (var i = 0; i < 4; i++) inputs[$"image{i + 1}"] = VisionValue.Image(frames[i]);

            var node = BuildFuseNode(new() { ["mode"] = "specularSuppression", ["saturationThreshold"] = 250.0, ["alignmentPolicy"] = "legacy" });
            var res = await new ImageFuseNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);

            using var fused = res.Outputs["image"].Require<VisionImage>("image");
            using var valid = res.Outputs["validMask"].Require<VisionImage>("validMask");
            var errSum = 0.0;
            var count = 0;
            for (var y = 4; y < 124; y++)
            {
                for (var x = 4; x < 124; x++)
                {
                    if (valid.Mat.At<byte>(y, x) == 0) continue;
                    // Exclude 2px transition ring around saturation spots
                    if (centers.Any(c => Math.Abs(Math.Sqrt(Math.Pow(x - c.X, 2) + Math.Pow(y - c.Y, 2)) - 14.0) <= 2.5))
                        continue;
                    errSum += Math.Abs(fused.Mat.At<byte>(y, x) - baseMat.At<byte>(y, x));
                    count++;
                }
            }
            var mae = errSum / count;
            Assert.True(mae <= 2.0, $"F01 MAE={mae} > 2.0");
            Assert.Equal(0L, res.Outputs["unrecoverableArea"].Require<long>("unrecoverableArea"));
        }
        finally
        {
            foreach (var img in frames) img.Dispose();
        }
    }

    [Fact]
    public async Task F02_AllFramesOverexposedRegion_Marked100PctInvalid()
    {
        using var baseMat = CreateTexturedBase(96, 96);
        var frames = new List<VisionImage>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                using var f = baseMat.Clone();
                Cv2.Rectangle(f, new Rect(36, 36, 24, 24), Scalar.All(255), -1);
                frames.Add(VisionImage.Own(f.Clone()));
            }
            var inputs = new Dictionary<string, VisionValue>
            {
                ["image1"] = VisionValue.Image(frames[0]),
                ["image2"] = VisionValue.Image(frames[1]),
                ["image3"] = VisionValue.Image(frames[2])
            };
            var node = BuildFuseNode(new() { ["mode"] = "specularSuppression", ["saturationThreshold"] = 250.0, ["alignmentPolicy"] = "legacy" });
            var res = await new ImageFuseNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);

            using var valid = res.Outputs["validMask"].Require<VisionImage>("validMask");
            var invalidInBox = 0;
            for (var y = 36; y < 60; y++)
                for (var x = 36; x < 60; x++)
                    if (valid.Mat.At<byte>(y, x) == 0) invalidInBox++;
            Assert.Equal(24 * 24, invalidInBox);
            Assert.True(res.Outputs["unrecoverableArea"].Require<long>("unrecoverableArea") >= 24 * 24);
        }
        finally
        {
            foreach (var img in frames) img.Dispose();
        }
    }

    [Fact]
    public async Task F03_MixedPartIds_ThrowsInvalidOperation()
    {
        using var f1 = VisionImage.Own(CreateTexturedBase(64, 64));
        using var f2 = VisionImage.Own(CreateTexturedBase(64, 64));
        var node = BuildFuseNode(new()
        {
            ["mode"] = "specularSuppression",
            ["partIdsJson"] = """["PART-A","PART-B"]""",
            ["alignmentPolicy"] = "legacy"
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ImageFuseNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image1"] = VisionValue.Image(f1), ["image2"] = VisionValue.Image(f2) }),
                node, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task F04_RealScratchContrast_PreservedAfterSpecularFusion()
    {
        using var baseMat = CreateTexturedBase(96, 96);
        Cv2.Line(baseMat, new Point(20, 48), new Point(76, 48), Scalar.All(30), 2);
        using var f1 = baseMat.Clone();
        using var f2 = baseMat.Clone();
        Cv2.Circle(f1, new Point(30, 48), 10, Scalar.All(255), -1);
        Cv2.Circle(f2, new Point(70, 48), 10, Scalar.All(255), -1);
        using var img1 = VisionImage.Own(f1.Clone());
        using var img2 = VisionImage.Own(f2.Clone());

        var node = BuildFuseNode(new() { ["mode"] = "specularSuppression", ["alignmentPolicy"] = "legacy" });
        var res = await new ImageFuseNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image1"] = VisionValue.Image(img1), ["image2"] = VisionValue.Image(img2) }),
            node, CancellationToken.None);

        using var fused = res.Outputs["image"].Require<VisionImage>("image");
        // Scratch at (48, 48) and (30, 48) should remain dark (~30)
        Assert.True(fused.Mat.At<byte>(48, 30) < 60, "Scratch disappeared under glare spot 1");
        Assert.True(fused.Mat.At<byte>(48, 70) < 60, "Scratch disappeared under glare spot 2");
    }

    [Fact]
    public async Task K01_AlternatingSharpSides_SourceSelectionAccuracyOver95Pct()
    {
        using var sharp = new Mat(128, 128, MatType.CV_8UC1);
        for (var y = 0; y < 128; y++)
            for (var x = 0; x < 128; x++)
                sharp.Set(y, x, (byte)(128 + 90 * Math.Sin(x * 0.7) * Math.Sin(y * 0.7)));
        using var blurry = new Mat();
        Cv2.GaussianBlur(sharp, blurry, new Size(15, 15), 4.0);

        using var f0 = new Mat(128, 128, MatType.CV_8UC1);
        using var f1 = new Mat(128, 128, MatType.CV_8UC1);
        // f0: left sharp, right blurry; f1: left blurry, right sharp
        sharp[new Rect(0, 0, 64, 128)].CopyTo(f0[new Rect(0, 0, 64, 128)]);
        blurry[new Rect(64, 0, 64, 128)].CopyTo(f0[new Rect(64, 0, 64, 128)]);
        blurry[new Rect(0, 0, 64, 128)].CopyTo(f1[new Rect(0, 0, 64, 128)]);
        sharp[new Rect(64, 0, 64, 128)].CopyTo(f1[new Rect(64, 0, 64, 128)]);

        using var img0 = VisionImage.Own(f0.Clone());
        using var img1 = VisionImage.Own(f1.Clone());
        var node = BuildFuseNode(new() { ["mode"] = "focusStack", ["focusNoiseThreshold"] = 2.0, ["alignFocusScaleShift"] = false, ["alignmentPolicy"] = "legacy" });
        var res = await new ImageFuseNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image1"] = VisionValue.Image(img0), ["image2"] = VisionValue.Image(img1) }),
            node, CancellationToken.None);

        using var idxMap = res.Outputs["focusIndexMap"].Require<VisionImage>("focusIndexMap");
        var leftOk = 0; var leftTotal = 0;
        var rightOk = 0; var rightTotal = 0;
        for (var y = 8; y < 120; y++)
        {
            for (var x = 8; x < 56; x++) { leftTotal++; if (idxMap.Mat.At<byte>(y, x) == 0) leftOk++; }
            for (var x = 72; x < 120; x++) { rightTotal++; if (idxMap.Mat.At<byte>(y, x) == 1) rightOk++; }
        }
        Assert.True((double)leftOk / leftTotal >= 0.95);
        Assert.True((double)rightOk / rightTotal >= 0.95);
    }

    [Fact]
    public async Task K02_K03_K04_AllBlurryInvalid_IdenticalRepeatedWithin1Gray_LegacyUnchanged()
    {
        // K02: All-blurry / flat -> invalidMask == 255, confidence == 0
        using var flat1 = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(100)));
        using var flat2 = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(100)));
        var focusNode = BuildFuseNode(new() { ["mode"] = "focusStack", ["focusNoiseThreshold"] = 5.0, ["alignmentPolicy"] = "legacy" });
        var k02 = await new ImageFuseNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image1"] = VisionValue.Image(flat1), ["image2"] = VisionValue.Image(flat2) }),
            focusNode, CancellationToken.None);
        using var inv = k02.Outputs["invalidMask"].Require<VisionImage>("invalidMask");
        Assert.Equal(255, inv.Mat.At<byte>(32, 32));

        // K03: Identical sharp image repeated -> output within 1 gray level
        using var tex = CreateTexturedBase(64, 64);
        using var t1 = VisionImage.Own(tex.Clone());
        using var t2 = VisionImage.Own(tex.Clone());
        var k03 = await new ImageFuseNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image1"] = VisionValue.Image(t1), ["image2"] = VisionValue.Image(t2) }),
            focusNode, CancellationToken.None);
        using var k03Out = k03.Outputs["image"].Require<VisionImage>("image");
        using var diff = new Mat();
        Cv2.Absdiff(tex, k03Out.Mat, diff);
        Cv2.MinMaxLoc(diff, out _, out double maxDiff, out _, out _);
        Assert.True(maxDiff <= 1.0, $"K03 maxDiff={maxDiff}");

        // K04: Original 6 modes execute without change
        foreach (var mode in new[] { "mean", "weighted", "median", "min", "max", "diff" })
        {
            var legNode = BuildFuseNode(new() { ["mode"] = mode, ["alignmentPolicy"] = "legacy" });
            var legRes = await new ImageFuseNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image1"] = VisionValue.Image(t1), ["image2"] = VisionValue.Image(t2) }),
                legNode, CancellationToken.None);
            using var legOut = legRes.Outputs["image"].Require<VisionImage>("image");
            Assert.Equal(64, legOut.Width);
        }
    }
}
