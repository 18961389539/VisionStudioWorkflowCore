using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class PreprocessUnifiedContractTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("n1", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static VisionImage MakeImage(int width, int height, MatType type, Scalar fill,
        string frame = "Camera1Image", Dictionary<string, string>? metadata = null)
    {
        var mat = new Mat(height, width, type, fill);
        var img = VisionImage.Own(mat);
        img.SetCoordinateFrame(frame);
        if (metadata is not null) img.SetMetadata(metadata);
        return img;
    }

    [Fact]
    public void Catalog_AllPreprocessImageNodesDeclareUnifiedPortsAndParameters()
    {
        var preprocessNodes = BuiltInNodeCatalog.Items
            .Where(item => string.Equals(item.Category, "Preprocess", StringComparison.OrdinalIgnoreCase)
                && item.Type.StartsWith("image.", StringComparison.OrdinalIgnoreCase)
                && !item.Type.Equals("image.acquire", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.True(preprocessNodes.Length >= 25);

        string[] expectedOutputs =
        [
            "validMask", "inputBitDepth", "outputBitDepth", "inputColorSpace", "outputColorSpace",
            "inputFrame", "outputFrame", "qualityBefore", "qualityAfter", "qualityDelta",
            "algorithmBackend", "diagnosticsJson"
        ];
        string[] expectedParams =
        [
            "inputBitDepth", "outputBitDepth", "inputColorSpace", "outputColorSpace",
            "pixelBudget", "reportQualityDelta", "nonFinitePolicy"
        ];

        foreach (var item in preprocessNodes)
        {
            var outNames = item.Outputs.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var port in expectedOutputs)
                Assert.True(outNames.Contains(port), $"{item.Type} missing unified output '{port}'.");

            var paramNames = item.Parameters.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var param in expectedParams)
                Assert.True(paramNames.Contains(param), $"{item.Type} missing unified parameter '{param}'.");
        }
    }

    [Theory]
    [InlineData("image.filter")]
    [InlineData("image.clahe")]
    [InlineData("image.morphology")]
    [InlineData("image.threshold")]
    [InlineData("image.denoise")]
    [InlineData("image.channel")]
    [InlineData("image.contrastNormalize")]
    [InlineData("image.illuminationNormalize")]
    [InlineData("image.sharpen")]
    [InlineData("image.resize")]
    [InlineData("image.rotate")]
    [InlineData("image.flip")]
    [InlineData("image.convolve")]
    [InlineData("image.fftFilter")]
    public async Task EmptyImage_FailsDeterministically_NeverReturnsBlackImage(string nodeType)
    {
        using var empty = VisionImage.Own(new Mat());
        var executor = CreateExecutor(nodeType);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync(Ctx(new() { ["image"] = VisionValue.Image(empty) }), Def(nodeType), CancellationToken.None).AsTask());

        Assert.Contains("empty", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("image.filter")]
    [InlineData("image.clahe")]
    [InlineData("image.morphology")]
    [InlineData("image.threshold")]
    [InlineData("image.denoise")]
    public async Task EmptyRoi_FailsDeterministically(string nodeType)
    {
        using var img = MakeImage(32, 32, MatType.CV_8UC1, Scalar.All(128));
        var outOfBoundsRoi = new VisionRoi(VisionRoiType.Rectangle, X: 100, Y: 100, Width: 10, Height: 10);
        var executor = CreateExecutor(nodeType);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(img), ["roi"] = VisionValue.Roi(outOfBoundsRoi) }),
                Def(nodeType),
                CancellationToken.None).AsTask());

        Assert.Contains("ROI", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PixelBudget_RejectsLargeImageBeforeAllocation()
    {
        using var img = MakeImage(64, 64, MatType.CV_8UC1, Scalar.All(100));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ImageFilterNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(img) }),
                Def("image.filter", """{"pixelBudget":1000}"""),
                CancellationToken.None).AsTask());

        Assert.Contains("pixelBudgetExceeded", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonFinitePixels_DetectedAndFailWhenPolicyIsFail()
    {
        var mat = new Mat(16, 16, MatType.CV_32FC1, Scalar.All(1.5f));
        mat.Set(2, 3, float.NaN);
        mat.Set(4, 5, float.PositiveInfinity);
        using var img = VisionImage.Own(mat);

        var reported = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img) }),
            Def("image.filter", """{"method":"gaussian","nonFinitePolicy":"report"}"""),
            CancellationToken.None);
        using var _ = reported.Outputs["image"].Require<VisionImage>("image");
        using var doc = JsonDocument.Parse(reported.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.Equal(2L, doc.RootElement.GetProperty("nonFinitePixelCount").GetInt64());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ImageFilterNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(img) }),
                Def("image.filter", """{"method":"gaussian","nonFinitePolicy":"fail"}"""),
                CancellationToken.None).AsTask());
        Assert.Contains("nonFinitePixels", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BitDepth_16BitAnd32BitFloat_PreservedWithoutImplicitCompression()
    {
        using var img16 = MakeImage(32, 32, MatType.CV_16UC1, Scalar.All(30000));
        var res16 = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img16) }),
            Def("image.filter", """{"method":"gaussian","kernelSize":3}"""),
            CancellationToken.None);
        using var out16 = res16.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_16U, out16.Mat.Depth());
        Assert.Equal(16L, res16.Outputs["inputBitDepth"].Require<long>("inputBitDepth"));
        Assert.Equal(16L, res16.Outputs["outputBitDepth"].Require<long>("outputBitDepth"));

        using var img32 = MakeImage(32, 32, MatType.CV_32FC1, Scalar.All(123.456f));
        var res32 = await new ImageResizeNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img32) }),
            Def("image.resize", """{"width":16,"height":16,"inputKind":"gray"}"""),
            CancellationToken.None);
        using var out32 = res32.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_32F, out32.Mat.Depth());
        Assert.Equal(32L, res32.Outputs["inputBitDepth"].Require<long>("inputBitDepth"));
        Assert.Equal(32L, res32.Outputs["outputBitDepth"].Require<long>("outputBitDepth"));
        Assert.InRange(out32.Mat.At<float>(8, 8), 123.0f, 124.0f);
    }

    [Theory]
    [InlineData(1, "gray")]
    [InlineData(3, "srgb")]
    [InlineData(4, "bgra")]
    public async Task Channels_1_3_4_SupportedAndColorSpaceReported(int channels, string expectedColorSpace)
    {
        var type = channels switch
        {
            1 => MatType.CV_8UC1,
            3 => MatType.CV_8UC3,
            _ => MatType.CV_8UC4
        };
        using var img = MakeImage(24, 24, type, Scalar.All(110));
        var res = await new ImageFlipNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img) }),
            Def("image.flip", """{"mode":"horizontal"}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(channels, outImg.Mat.Channels());
        Assert.Equal(expectedColorSpace, res.Outputs["inputColorSpace"].Require<string>("inputColorSpace"));
        Assert.Equal(expectedColorSpace, res.Outputs["outputColorSpace"].Require<string>("outputColorSpace"));
    }

    [Fact]
    public async Task MetadataAndCalibrationAndQualityDeltaAndValidMask_PropagatedCorrectly()
    {
        var metadata = new Dictionary<string, string>
        {
            ["calibrationJson"] = """{"fx":1000,"fy":1000}""",
            ["pixelSizeUm"] = "3.45"
        };
        using var img = MakeImage(48, 48, MatType.CV_8UC1, Scalar.All(80), frame: "CamA", metadata: metadata);
        Cv2.Rectangle(img.Mat, new Rect(10, 10, 20, 20), Scalar.All(200), -1);
        var roi = new VisionRoi(VisionRoiType.Rectangle, X: 8, Y: 8, Width: 28, Height: 28);

        var res = await new ClaheNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img), ["roi"] = VisionValue.Roi(roi) }),
            Def("image.clahe", """{"clipLimit":3,"tilesX":4,"tilesY":4,"reportQualityDelta":true}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        using var maskImg = res.Outputs["validMask"].Require<VisionImage>("validMask");

        Assert.Equal("""{"fx":1000,"fy":1000}""", outImg.Metadata["calibrationJson"]);
        Assert.Equal("3.45", outImg.Metadata["pixelSizeUm"]);
        Assert.Equal("CamA", res.Outputs["inputFrame"].Require<string>("inputFrame"));
        Assert.Equal("CamA", res.Outputs["outputFrame"].Require<string>("outputFrame"));
        Assert.Equal("CamA", outImg.CoordinateFrame);
        Assert.Equal(28 * 28, Cv2.CountNonZero(maskImg.Mat));

        Assert.False(string.IsNullOrWhiteSpace(res.Outputs["qualityBefore"].Require<string>("qualityBefore")));
        Assert.False(string.IsNullOrWhiteSpace(res.Outputs["qualityAfter"].Require<string>("qualityAfter")));
        Assert.False(string.IsNullOrWhiteSpace(res.Outputs["qualityDelta"].Require<string>("qualityDelta")));
        Assert.Equal("opencv", res.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));

        using var diag = JsonDocument.Parse(res.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.True(diag.RootElement.TryGetProperty("platform", out _));
        Assert.True(diag.RootElement.TryGetProperty("pixelBudget", out _));
        Assert.True(diag.RootElement.TryGetProperty("qualityDelta", out _));
    }

    [Fact]
    public async Task Dispatcher_ValidatesDeclaredOutputsAndPropagatesMetadata()
    {
        using var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require("image.filter"), new ImageFilterNode(), "builtin");
        var dispatcher = new VisionNodeDispatcher(registry);

        using var img = MakeImage(32, 32, MatType.CV_8UC1, Scalar.All(90), frame: "Station1",
            metadata: new() { ["calibrationId"] = "cal-007" });

        var result = await dispatcher.ExecuteAsync(
            Def("image.filter", """{"method":"gaussian","kernelSize":3,"reportQualityDelta":true}"""),
            new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) },
            workflowScope: null,
            CancellationToken.None);

        using var outImg = result.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("cal-007", outImg.Metadata["calibrationId"]);
        Assert.True(result.Outputs.ContainsKey("diagnosticsJson"));
        Assert.True(result.Outputs.ContainsKey("algorithmBackend"));
    }

    [Fact]
    public async Task ImageChannel_SupportsBgrRgbBgraRgba_NamesAndStats()
    {
        // 3ch BGR: B=10, G=120, R=255
        using var bgr = MakeImage(4, 4, MatType.CV_8UC3, new Scalar(10, 120, 255));
        var bgrRed = await new ChannelExtractNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(bgr) }),
            Def("image.channel", """{"channel":"red","channelOrder":"bgr"}"""),
            CancellationToken.None);
        using var bgrRedImg = bgrRed.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("red", bgrRed.Outputs["channelName"].Require<string>("channelName"));
        Assert.Equal(255d, bgrRed.Outputs["minValue"].Require<double>("minValue"), 6);
        Assert.Equal(255d, bgrRed.Outputs["maxValue"].Require<double>("maxValue"), 6);
        Assert.Equal(255d, bgrRed.Outputs["mean"].Require<double>("mean"), 6);
        Assert.Equal(1d, bgrRed.Outputs["saturationRatio"].Require<double>("saturationRatio"), 6);
        Assert.Equal("gray", bgrRedImg.Metadata["colorSpace"]);
        Assert.Equal("2", bgrRedImg.Metadata["channelIndex"]);

        // Same buffer interpreted as RGB: R=10, G=120, B=255
        var rgbRed = await new ChannelExtractNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(bgr) }),
            Def("image.channel", """{"channel":"red","channelOrder":"rgb"}"""),
            CancellationToken.None);
        using var _ = rgbRed.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(10d, rgbRed.Outputs["mean"].Require<double>("mean"), 6);

        // 4ch RGBA: R=20, G=40, B=60, A=200
        using var rgba = MakeImage(4, 4, MatType.CV_8UC4, new Scalar(20, 40, 60, 200));
        var alphaRes = await new ChannelExtractNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(rgba) }),
            Def("image.channel", """{"channel":"alpha","channelOrder":"rgba"}"""),
            CancellationToken.None);
        using var alphaImg = alphaRes.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("alpha", alphaRes.Outputs["channelName"].Require<string>("channelName"));
        Assert.Equal(200d, alphaRes.Outputs["mean"].Require<double>("mean"), 6);
        Assert.Equal("alpha", alphaImg.Metadata["colorSpace"]);

        // Channel order mismatch fails deterministically
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ChannelExtractNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(bgr) }),
                Def("image.channel", """{"channel":"red","channelOrder":"rgba"}"""),
                CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ImageChannel_Supports16BitAnd32BitFloat_IncludingHsv()
    {
        using var img16 = MakeImage(8, 8, MatType.CV_16UC3, new Scalar(1000, 20000, 65535));
        var res16 = await new ChannelExtractNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img16) }),
            Def("image.channel", """{"channel":"value","channelOrder":"bgr"}"""),
            CancellationToken.None);
        using var out16 = res16.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_32F, out16.Mat.Depth());
        Assert.Equal("value", res16.Outputs["channelName"].Require<string>("channelName"));
        Assert.InRange(res16.Outputs["mean"].Require<double>("mean"), 0.99, 1.01);

        using var img32 = MakeImage(8, 8, MatType.CV_32FC3, new Scalar(0.25f, 0.5f, 0.75f));
        var res32 = await new ChannelExtractNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img32) }),
            Def("image.channel", """{"channel":"1","channelOrder":"rgb"}"""),
            CancellationToken.None);
        using var out32 = res32.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_32F, out32.Mat.Depth());
        Assert.Equal("green", res32.Outputs["channelName"].Require<string>("channelName"));
        Assert.Equal(0.5d, res32.Outputs["mean"].Require<double>("mean"), 4);
    }

    [Fact]
    public async Task ImageChannelMix_Matrix16BitFloat_NegativeWeights_AndClipPolicies()
    {
        // 3x3 matrix swap BGR -> RGB on 16-bit image, preserving 16-bit depth
        using var img16 = MakeImage(4, 4, MatType.CV_16UC3, new Scalar(1000, 20000, 50000));
        var swap = await new ChannelMixNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img16) }),
            Def("image.channelMix", """{"matrixJson":"[[0,0,1],[0,1,0],[1,0,0]]","normalize":false}"""),
            CancellationToken.None);
        using var swapOut = swap.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_16U, swapOut.Mat.Depth());
        Assert.Equal(3, swapOut.Mat.Channels());
        Assert.Equal(16L, swap.Outputs["outputBitDepth"].Require<long>("outputBitDepth"));
        var px = swapOut.Mat.At<Vec3w>(0, 0);
        Assert.Equal((ushort)50000, px.Item0);
        Assert.Equal((ushort)20000, px.Item1);
        Assert.Equal((ushort)1000, px.Item2);
        Assert.False(string.IsNullOrWhiteSpace(swap.Outputs["mixMatrixJson"].Require<string>("mixMatrixJson")));

        // Negative weights with unbounded clipPolicy keeps signed float32 without forcing 8-bit
        using var img8 = MakeImage(4, 4, MatType.CV_8UC3, new Scalar(200, 100, 50));
        var unbounded = await new ChannelMixNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img8) }),
            Def("image.channelMix", """{"weight1":-1,"weight2":0,"weight3":1,"normalize":false,"clipPolicy":"unbounded"}"""),
            CancellationToken.None);
        using var unboundedOut = unbounded.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_32F, unboundedOut.Mat.Depth());
        Assert.Equal(-150f, unboundedOut.Mat.At<float>(0, 0), 3);

        // Overflow count & clipPolicy=fail
        var saturated = await new ChannelMixNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img8) }),
            Def("image.channelMix", """{"weight1":2,"weight2":0,"weight3":0,"normalize":false,"clipPolicy":"saturate"}"""),
            CancellationToken.None);
        using var satOut = saturated.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(16L, saturated.Outputs["overflowPixelCount"].Require<long>("overflowPixelCount"));
        Assert.Equal(16L, saturated.Outputs["clippedPixelCount"].Require<long>("clippedPixelCount"));

        var failEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ChannelMixNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(img8) }),
                Def("image.channelMix", """{"weight1":2,"weight2":0,"weight3":0,"normalize":false,"clipPolicy":"fail"}"""),
                CancellationToken.None).AsTask());
        Assert.Contains("overflow", failEx.Message, StringComparison.OrdinalIgnoreCase);

        // 32-bit float input preserves 32-bit float output
        using var img32 = MakeImage(4, 4, MatType.CV_32FC3, new Scalar(0.2f, 0.5f, 0.8f));
        var res32 = await new ChannelMixNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img32) }),
            Def("image.channelMix", """{"weight1":0.5,"weight2":0.5,"weight3":0,"normalize":false}"""),
            CancellationToken.None);
        using var out32 = res32.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_32F, out32.Mat.Depth());
        Assert.InRange(out32.Mat.At<float>(0, 0), 0.34f, 0.36f);
    }

    [Fact]
    public async Task ImageColorConvert_SupportsAllSpaces_WhitePoints_16BitAndFloatScaling()
    {
        using var bgr8 = MakeImage(4, 4, MatType.CV_8UC3, new Scalar(25, 128, 255));
        foreach (var space in new[] { "rgb", "bgr", "hsv", "hls", "lab", "luv", "yuv", "gray" })
        {
            var res = await new ImageColorConvertNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(bgr8) }),
                Def("image.colorConvert", $$"""{"space":"{{space}}","channelOrder":"bgr"}"""),
                CancellationToken.None);
            using var ch1 = res.Outputs["channel1"].Require<VisionImage>("channel1");
            Assert.Equal(space, res.Outputs["colorSpace"].Require<string>("colorSpace"));
            Assert.Equal("D65", res.Outputs["whitePoint"].Require<string>("whitePoint"));
            Assert.False(string.IsNullOrWhiteSpace(res.Outputs["colorRangeMode"].Require<string>("colorRangeMode")));
            Assert.Equal(space, ch1.Metadata["colorSpace"]);
            if (space == "gray")
            {
                Assert.False(res.Outputs.ContainsKey("channel2"));
            }
            else
            {
                using var ch2 = res.Outputs["channel2"].Require<VisionImage>("channel2");
                using var ch3 = res.Outputs["channel3"].Require<VisionImage>("channel3");
                Assert.Equal(MatType.CV_32F, ch2.Mat.Depth());
                Assert.Equal(MatType.CV_32F, ch3.Mat.Depth());
            }
        }

        // White point D50 vs D65 on Lab for pure white
        using var white16 = MakeImage(4, 4, MatType.CV_16UC3, Scalar.All(65535));
        var labD50 = await new ImageColorConvertNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(white16) }),
            Def("image.colorConvert", """{"space":"lab","whitePoint":"D50"}"""),
            CancellationToken.None);
        using var l50 = labD50.Outputs["channel1"].Require<VisionImage>("channel1");
        Assert.Equal("D50", labD50.Outputs["whitePoint"].Require<string>("whitePoint"));
        Assert.InRange(l50.Mat.At<float>(0, 0), 99.5f, 100.5f);

        // Explicit 32f float scaling (0..255 float -> 0..1 via floatScale)
        using var f255 = MakeImage(4, 4, MatType.CV_32FC3, new Scalar(0f, 255f, 0f));
        var hsvFloat = await new ImageColorConvertNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(f255) }),
            Def("image.colorConvert", $$"""{"space":"hsv","inputBitDepth":"32f","floatScale":{{1.0 / 255.0}}}"""),
            CancellationToken.None);
        using var h = hsvFloat.Outputs["channel1"].Require<VisionImage>("channel1");
        Assert.InRange(h.Mat.At<float>(0, 0), 119.5f, 120.5f);

        // RGB vs BGR order
        using var rgb8 = MakeImage(4, 4, MatType.CV_8UC3, new Scalar(255, 0, 0));
        var fromRgb = await new ImageColorConvertNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(rgb8) }),
            Def("image.colorConvert", """{"space":"bgr","channelOrder":"rgb"}"""),
            CancellationToken.None);
        using var bOut = fromRgb.Outputs["channel1"].Require<VisionImage>("channel1");
        using var rOut = fromRgb.Outputs["channel3"].Require<VisionImage>("channel3");
        Assert.InRange(bOut.Mat.At<float>(0, 0), -0.001f, 0.001f);
        Assert.InRange(rOut.Mat.At<float>(0, 0), 0.999f, 1.001f);
    }

    [Fact]
    public async Task ImageWhiteBalance_GrayCard_ColorDeviation_AndCameraWbRecord()
    {
        var meta = new Dictionary<string, string>
        {
            ["cameraWbMode"] = "Manual",
            ["cameraGainR"] = "1.42"
        };
        using var biased = MakeImage(32, 32, MatType.CV_8UC3, new Scalar(80, 120, 180), metadata: meta);
        var roi = new VisionRoi(VisionRoiType.Rectangle, X: 4, Y: 4, Width: 16, Height: 16);

        var res = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(biased), ["roi"] = VisionValue.Roi(roi) }),
            Def("image.whiteBalance", """{"mode":"grayCard","roiMode":"estimateAndApplyFullImage"}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        var devBefore = res.Outputs["colorDeviationBefore"].Require<double>("colorDeviationBefore");
        var devAfter = res.Outputs["colorDeviationAfter"].Require<double>("colorDeviationAfter");
        var devDelta = res.Outputs["colorDeviationDelta"].Require<double>("colorDeviationDelta");
        Assert.True(devBefore > 10d);
        Assert.True(devAfter < devBefore);
        Assert.True(devDelta < 0d);

        var recordJson = res.Outputs["cameraWbRecordJson"].Require<string>("cameraWbRecordJson");
        using var recordDoc = JsonDocument.Parse(recordJson);
        Assert.Equal("graycard", recordDoc.RootElement.GetProperty("mode").GetString());
        Assert.False(recordDoc.RootElement.GetProperty("locked").GetBoolean());
        Assert.Equal("1.42", recordDoc.RootElement.GetProperty("cameraMetadata").GetProperty("cameraGainR").GetString());
        Assert.Equal("graycard", outImg.Metadata["whiteBalanceMode"]);

        // Locked mode reproduces fixed gains
        var gainR = res.Outputs["gainR"].Require<double>("gainR");
        var gainG = res.Outputs["gainG"].Require<double>("gainG");
        var gainB = res.Outputs["gainB"].Require<double>("gainB");
        var locked = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(biased) }),
            Def("image.whiteBalance", $$"""{"mode":"locked","lockedR":{{gainR}},"lockedG":{{gainG}},"lockedB":{{gainB}}}"""),
            CancellationToken.None);
        using var lockedImg = locked.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("true", lockedImg.Metadata["whiteBalanceLocked"]);
        Assert.Equal(gainR, locked.Outputs["gainR"].Require<double>("gainR"), 6);
    }

    private static IVisionNodeExecutor CreateExecutor(string type) => type switch
    {
        "image.filter" => new ImageFilterNode(),
        "image.clahe" => new ClaheNode(),
        "image.morphology" => new MorphologyNode(),
        "image.threshold" => new ThresholdNode(),
        "image.denoise" => new ImageDenoiseNode(),
        "image.channel" => new ChannelExtractNode(),
        "image.contrastNormalize" => new ContrastNormalizeNode(),
        "image.illuminationNormalize" => new IlluminationNormalizeNode(),
        "image.sharpen" => new ImageSharpenNode(),
        "image.resize" => new ImageResizeNode(),
        "image.rotate" => new ImageRotateNode(),
        "image.flip" => new ImageFlipNode(),
        "image.convolve" => new CustomConvolutionNode(),
        "image.fftFilter" => new FftFilterNode(),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
    };
}
