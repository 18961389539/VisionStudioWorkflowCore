using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// doc01（采集/图像/标定）P1 契约：预算、可解释错误、ROI 边界语义与离群处理。
/// </summary>
public sealed class Doc01P1ContractTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static VisionImage Image(Mat mat) => VisionImage.Own(mat);

    private sealed class FixedResolver(string? allowed) : IReplayInputResolver
    {
        public string? Resolve(string requestedPath) => allowed;
    }

    [Fact]
    public async Task AcquireReplay_EnforcesBudgetsBeforePublishing()
    {
        var directory = Path.Combine(Path.GetTempPath(), "visionstudio-doc01", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "frame.png");
        var corrupt = Path.Combine(directory, "corrupt.png");
        var oversized = Path.Combine(directory, "oversized.bin");
        try
        {
            using (var pixels = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(90)))
                Assert.True(Cv2.ImWrite(path, pixels));
            await File.WriteAllBytesAsync(corrupt, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A]);
            await File.WriteAllBytesAsync(oversized, new byte[2048]);
            await using var manager = new CameraManager();

            var fileBudget = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new AcquireImageNode(manager, new FixedResolver(oversized)).ExecuteAsync(
                    Ctx(new()),
                    Def("image.acquire", $$"""{"__replayInputPath":"{{oversized.Replace("\\", "\\\\")}}","__replayMaxBytes":1024}"""),
                    CancellationToken.None).AsTask());
            Assert.Contains("replayFileBudgetExceeded", fileBudget.Message);

            var pixelBudget = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new AcquireImageNode(manager, new FixedResolver(path)).ExecuteAsync(
                    Ctx(new()),
                    Def("image.acquire", $$"""{"__replayInputPath":"{{path.Replace("\\", "\\\\")}}","__replayMaxPixels":1000}"""),
                    CancellationToken.None).AsTask());
            Assert.Contains("replayPixelBudgetExceeded", pixelBudget.Message);

            var decode = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new AcquireImageNode(manager, new FixedResolver(corrupt)).ExecuteAsync(
                    Ctx(new()),
                    Def("image.acquire", $$"""{"__replayInputPath":"{{corrupt.Replace("\\", "\\\\")}}"}"""),
                    CancellationToken.None).AsTask());
            Assert.Contains("replayDecodeFailed", decode.Message);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FrameSetImage_ValidatesUnselectedMembers()
    {
        using var valid = Image(new Mat(4, 4, MatType.CV_8UC1, Scalar.All(0)));
        using var empty = Image(new Mat());
        using var set = new VisionFrameSet("group", "device-ptp", 1, true,
            new Dictionary<string, IVisionImage> { ["a"] = valid, ["b"] = empty },
            new Dictionary<string, VisionFrameSetFrameInfo>
            {
                ["a"] = new("a", 1, DateTimeOffset.UtcNow, null, null, "Mono8"),
                ["b"] = new("b", 2, DateTimeOffset.UtcNow, null, null, "Mono8")
            });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FrameSetImageNode().ExecuteAsync(
                Ctx(new() { ["frameSet"] = VisionValue.FrameSet(set) }),
                Def("frameset.image", """{"cameraId":"a"}"""), CancellationToken.None).AsTask());
        Assert.Contains("b:empty-image", error.Message);
    }

    [Fact]
    public async Task BilateralRoi_UsesHaloAndLeavesOutsideBytesUntouched()
    {
        using var mat = new Mat(80, 80, MatType.CV_8UC1);
        for (var y = 0; y < 80; y++)
            for (var x = 0; x < 80; x++)
                mat.Set(y, x, (byte)((x * 3 + y * 2) % 256));
        var fullImage = Image(mat.Clone());
        var roiImage = Image(mat.Clone());
        var full = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(fullImage) }), Def("image.filter", """{"method":"bilateral"}"""), CancellationToken.None);
        var roi = new VisionRoi(VisionRoiType.Rectangle, 20, 20, 30, 30);
        var masked = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(roiImage), ["roi"] = VisionValue.Roi(roi) }),
            Def("image.filter", """{"method":"bilateral"}"""), CancellationToken.None);

        var fullMat = full.Outputs["image"].Require<VisionImage>("image").Mat;
        var maskedMat = masked.Outputs["image"].Require<VisionImage>("image").Mat;
        fullMat.GetArray(out byte[] fullBytes);
        maskedMat.GetArray(out byte[] maskedBytes);
        mat.GetArray(out byte[] sourceBytes);
        for (var y = 0; y < 80; y++)
            for (var x = 0; x < 80; x++)
            {
                var index = y * 80 + x;
                var inside = x is >= 20 and < 50 && y is >= 20 and < 50;
                Assert.Equal(inside ? fullBytes[index] : sourceBytes[index], maskedBytes[index]);
            }
        var maskedDiagnostics = masked.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"filterRegion\":\"15,15,40,40\"", maskedDiagnostics);
        Assert.Contains("\"filterRegionPixels\":1600", maskedDiagnostics);
    }

    [Fact]
    public async Task ChannelAndMix_RejectUnsupportedCountsAndExposeDirection()
    {
        using var twoChannel = Image(new Mat(8, 8, MatType.CV_8UC2, Scalar.All(10)));
        var channelError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ChannelExtractNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(twoChannel) }),
                Def("image.channel", """{"channel":"gray"}"""), CancellationToken.None).AsTask());
        Assert.Contains("unsupportedChannelCount", channelError.Message);

        using var bgr = Image(new Mat(8, 8, MatType.CV_8UC3, new Scalar(10, 20, 30)));
        var mixed = await new ChannelMixNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(bgr) }), Def("image.channelMix"), CancellationToken.None);
        Assert.Equal(3L, mixed.Outputs["inputChannels"].Require<long>("inputChannels"));
        Assert.Equal(1L, mixed.Outputs["outputChannels"].Require<long>("outputChannels"));

        var weightError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ChannelMixNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(bgr) }),
                Def("image.channelMix", """{"weight1":1e300}"""), CancellationToken.None).AsTask());
        Assert.Contains("float32", weightError.Message);
    }

    [Fact]
    public async Task Convolution_RejectsHalfAutomaticAnchor()
    {
        using var image = Image(new Mat(8, 8, MatType.CV_8UC1, Scalar.All(100)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new CustomConvolutionNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(image) }),
                Def("image.convolve", """{"anchorX":-1,"anchorY":2}"""), CancellationToken.None).AsTask());
        Assert.Contains("both be -1", error.Message);
    }

    [Fact]
    public async Task DepthScale_UpscaleOverflowStillFails()
    {
        using var image = Image(new Mat(4, 4, MatType.CV_8UC1, Scalar.All(200)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DepthScaleNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(image) }),
                Def("image.depthScale", """{"outputBits":"16","scale":1000}"""), CancellationToken.None).AsTask());
        Assert.Contains("would clip", error.Message);
    }

    [Fact]
    public async Task Gradient_RejectsNonFiniteFloatInput()
    {
        using var mat = new Mat(8, 8, MatType.CV_32FC1, Scalar.All(1));
        mat.Set(3, 3, float.NaN);
        using var image = Image(mat);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ImageGradientNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(image) }), Def("image.gradient"), CancellationToken.None).AsTask());
        Assert.Contains("nonFiniteInput", error.Message);
    }

    [Fact]
    public async Task QualityMetrics_UsesValidBitsAndRoiInvalidScope()
    {
        using var twelveBit = new Mat(32, 32, MatType.CV_16UC1);
        for (var y = 0; y < 32; y++)
            for (var x = 0; x < 32; x++)
                twelveBit.Set(y, x, (ushort)Math.Round(x * 4095d / 31d));
        using var image = Image(twelveBit.Clone());
        var defaults = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image) }), Def("image.qualityMetrics"), CancellationToken.None);
        var twelve = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image) }),
            Def("image.qualityMetrics", """{"validBits":12,"uint16Alignment":"low"}"""), CancellationToken.None);
        Assert.True(defaults.Outputs["contrast"].Require<double>("contrast") < 30);
        Assert.True(twelve.Outputs["contrast"].Require<double>("contrast") > 200);

        using var floatMat = new Mat(20, 20, MatType.CV_32FC1, Scalar.All(100));
        floatMat.Set(5, 5, float.NaN);
        floatMat.Set(18, 18, float.NaN);
        using var floatImage = Image(floatMat);
        var roi = new VisionRoi(VisionRoiType.Rectangle, 2, 2, 10, 10);
        var scoped = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(floatImage), ["roi"] = VisionValue.Roi(roi) }),
            Def("image.qualityMetrics"), CancellationToken.None);
        Assert.Equal(1L, scoped.Outputs["invalidPixelCount"].Require<long>("invalidPixelCount"));
        Assert.Equal(2L, scoped.Outputs["invalidPixelCountWholeImage"].Require<long>("invalidPixelCountWholeImage"));
    }

    [Fact]
    public async Task Denoise_ZeroStrengthIsByteIdentity()
    {
        using var mat = new Mat(16, 16, MatType.CV_8UC1);
        for (var y = 0; y < 16; y++)
            for (var x = 0; x < 16; x++)
                mat.Set(y, x, (byte)((x * 17 + y * 31) % 256));
        var image = Image(mat.Clone());
        var result = await new ImageDenoiseNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image) }),
            Def("image.denoise", """{"h":0}"""), CancellationToken.None);
        var output = result.Outputs["image"].Require<VisionImage>("image").Mat;
        output.GetArray(out byte[] actual);
        mat.GetArray(out byte[] expected);
        Assert.Equal(expected, actual);
        Assert.Contains("\"identitySkipped\":true", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task PolarUnwrap_ReportsValidityMaskInsteadOfReplicating()
    {
        using var white = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(255));
        using var inside = Image(white.Clone());
        var insideResult = await new PolarUnwrapNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(inside) }),
            Def("image.polarUnwrap", """{"centerX":50,"centerY":50,"innerRadius":10,"outerRadius":40,"radialSamples":20,"angularSamples":36}"""),
            CancellationToken.None);
        Assert.Equal(1d, insideResult.Outputs["validRatio"].Require<double>("validRatio"), 9);

        using var outside = Image(white.Clone());
        var outsideResult = await new PolarUnwrapNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(outside) }),
            Def("image.polarUnwrap", """{"centerX":5,"centerY":5,"innerRadius":0,"outerRadius":50,"radialSamples":20,"angularSamples":36}"""),
            CancellationToken.None);
        var ratio = outsideResult.Outputs["validRatio"].Require<double>("validRatio");
        Assert.True(ratio is > 0 and < 1);
        var maskMat = outsideResult.Outputs["validMask"].Require<VisionImage>("validMask").Mat;
        maskMat.GetArray(out byte[] maskBytes);
        var invalidSamples = outsideResult.Outputs["outOfBoundsSamples"].Require<long>("outOfBoundsSamples");
        Assert.Equal(maskBytes.LongCount(value => value != 0), maskBytes.Length - invalidSamples);
    }

    [Fact]
    public async Task Morphology_BinaryModeNormalizesWhileAutoKeepsGrayLevels()
    {
        using var mat = new Mat(7, 7, MatType.CV_8UC1, Scalar.All(0));
        mat.Set(3, 3, (byte)100);
        using var autoImage = Image(mat.Clone());
        var auto = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(autoImage) }),
            Def("image.morphology", """{"operation":"dilate","kernelSize":3}"""), CancellationToken.None);
        Assert.Equal((byte)100, auto.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(3, 3));

        using var binaryImage = Image(mat.Clone());
        var binary = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(binaryImage) }),
            Def("image.morphology", """{"operation":"dilate","kernelSize":3,"inputMode":"binary"}"""), CancellationToken.None);
        Assert.Equal((byte)255, binary.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(3, 3));

        await Assert.ThrowsAsync<InvalidOperationException>(() => new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(binaryImage) }),
            Def("image.morphology", """{"operation":"dilate","iterations":11}"""), CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ImageOp_RejectsAsinDomainAndGenerationBudget()
    {
        using var real = Image(new Mat(8, 8, MatType.CV_32FC1, Scalar.All(2)));
        var domain = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new JLVisionImageOpNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(real) }),
                Def("jlvision.imageOp", """{"operator":"asin"}"""), CancellationToken.None).AsTask());
        Assert.Contains("unitRealDomain", domain.Message);

        using var bytes = Image(new Mat(8, 8, MatType.CV_8UC1, Scalar.All(10)));
        var budget = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new JLVisionImageOpNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(bytes) }),
                Def("jlvision.imageOp", """{"operator":"genImageSurfaceFirstOrder","size":100,"size2":100,"maxOutputPixels":1000}"""), CancellationToken.None).AsTask());
        Assert.Contains("outputPixelBudgetExceeded", budget.Message);
    }

    [Fact]
    public async Task JlVisionThreshold_RejectsInvalidRelationsAndMismatchedSecondImage()
    {
        using var image = Image(new Mat(16, 16, MatType.CV_8UC1, Scalar.All(100)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new JLVisionThresholdNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image) }),
            Def("jlvision.threshold", """{"operator":"threshold","min":200,"max":100}"""), CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => new JLVisionThresholdNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image) }),
            Def("jlvision.threshold", """{"operator":"localThreshold","size":4}"""), CancellationToken.None).AsTask());

        using var second = Image(new Mat(8, 8, MatType.CV_8UC1, Scalar.All(100)));
        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(() => new JLVisionThresholdNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image), ["image2"] = VisionValue.Image(second) }),
            Def("jlvision.threshold", """{"operator":"dynThreshold"}"""), CancellationToken.None).AsTask());
        Assert.Contains("same size", mismatch.Message);
    }

    [Fact]
    public async Task DualCamera_RemovesPoseOutlierBeforeAveraging()
    {
        static double[] Translation(double x) => [1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        var pairs = new List<object>
        {
            new { targetToCameraA = Translation(0), targetToCameraB = Translation(10) },
            new { targetToCameraA = Translation(0), targetToCameraB = Translation(10.1) },
            new { targetToCameraA = Translation(0), targetToCameraB = Translation(9.9) },
            new { targetToCameraA = Translation(0), targetToCameraB = Translation(10.05) },
            new { targetToCameraA = Translation(0), targetToCameraB = Translation(1000) }
        };
        var json = JsonSerializer.Serialize(new { pairs });
        var result = await new DualCameraExtrinsicsNode().ExecuteAsync(
            Ctx(new() { ["pairsJson"] = VisionValue.String(json) }),
            Def("calibration.dualCameraExtrinsics", """{"inputMode":"poses","maxPoseOutlierRatio":0.3}"""), CancellationToken.None);
        Assert.Equal(1L, result.Outputs["removedPairCount"].Require<long>("removedPairCount"));
        Assert.DoesNotContain("4", result.Outputs["inlierPairIndicesJson"].Require<string>("inlierPairIndicesJson"));
        Assert.InRange(result.Outputs["baseline"].Require<double>("baseline"), 9, 11);
    }

    [Fact]
    public async Task Planar_RejectsNullPairsAndOversizedCoordinates()
    {
        var nullError = await Assert.ThrowsAsync<InvalidOperationException>(() => new PlanarCalibrationNode().ExecuteAsync(
            Ctx(new()), Def("calibration.planar", """{"pairsJson":"[null,null,null,null]"}"""), CancellationToken.None).AsTask());
        Assert.Contains("is null", nullError.Message);

        var oversized = JsonSerializer.Serialize(Enumerable.Range(0, 4).Select(index => new
        {
            imageX = index * 10, imageY = index % 2 * 10, worldX = 1e10, worldY = 0
        }));
        var magnitudeError = await Assert.ThrowsAsync<InvalidOperationException>(() => new PlanarCalibrationNode().ExecuteAsync(
            Ctx(new()), Def("calibration.planar", JsonSerializer.Serialize(new { pairsJson = oversized })), CancellationToken.None).AsTask());
        Assert.Contains("1e9", magnitudeError.Message);
    }

    [Fact]
    public async Task Perspective_ValidRegionExcludesPixelsFromOutsideSource()
    {
        using var image = Image(new Mat(100, 100, MatType.CV_8UC1, Scalar.All(255)));
        var result = await new PerspectiveCorrectionNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image) }),
            Def("image.perspective", """{"x1":-5,"y1":-5,"x2":105,"y2":-5,"x3":105,"y3":105,"x4":-5,"y4":105,"width":100,"height":100}"""),
            CancellationToken.None);
        var region = result.Outputs["validRegion"].Require<VisionRegion>("validRegion");
        long area = 0;
        foreach (var component in region.Components)
            foreach (var run in component.Runs)
                area += run.EndColumn - run.StartColumn + 1;
        Assert.InRange(area, 5_000, 9_999);
    }
}
