using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// image.morphology 改进契约：ROI 统计口径、矩形结构元素、偶数核处理、旧配方兼容与 8 位输入提示。
/// </summary>
public sealed class MorphologyImprovementTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static VisionValue Img(Mat mat) => VisionValue.Image(VisionImage.Own(mat.Clone()));

    private static double Num(NodeExecutorResult result, string port) => Convert.ToDouble(result.Outputs[port].Value);

    private static long Int(NodeExecutorResult result, string port) => Convert.ToInt64(result.Outputs[port].Value);

    private static JsonElement Diag(NodeExecutorResult result)
        => JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics")).RootElement.Clone();

    [Fact]
    public async Task RoiStatisticsAreExplicit_WhileLegacyPortsKeepFullOutputScope()
    {
        using var source = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(255));
        const string roiJson = """{"type":"Rectangle","x":8,"y":8,"width":8,"height":8}""";

        var withRoi = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(source) }),
            Def("image.morphology", $$"""{"operation":"erode","kernelSize":3,"inputMode":"binary","roi":{{roiJson}}}"""),
            CancellationToken.None);

        using (var output = withRoi.Outputs["image"].Require<VisionImage>("image"))
        {
            Assert.Equal(255, output.Mat.At<byte>(12, 12));
            Assert.Equal(0, output.Mat.At<byte>(2, 2));
        }
        // 旧端口保持整张输出图口径：ROI 外清零的像素仍计入，小 ROI 的旧均值确实偏低。
        Assert.Equal(255d * 64 / 1024, Num(withRoi, "meanIntensity"), 6);
        Assert.Equal(0d, Num(withRoi, "minIntensity"), 6);
        Assert.Equal(255d, Num(withRoi, "maxIntensity"), 6);
        Assert.Equal(64L, Int(withRoi, "nonZeroCount"));
        Assert.Equal(64d / 1024d, Num(withRoi, "foregroundRatio"), 6);
        // 新增 ROI 统计只统计 ROI 内像素。
        Assert.Equal(64L, Int(withRoi, "roiPixelCount"));
        Assert.Equal(255d, Num(withRoi, "roiMeanIntensity"), 6);
        Assert.Equal(255d, Num(withRoi, "roiMinIntensity"), 6);
        Assert.Equal(255d, Num(withRoi, "roiMaxIntensity"), 6);
        Assert.Equal(0d, Num(withRoi, "roiStdIntensity"), 6);
        Assert.Equal(64L, Int(withRoi, "roiNonZeroCount"));
        Assert.Equal(1d, Num(withRoi, "roiForegroundRatio"), 6);

        var diag = Diag(withRoi);
        Assert.Equal("fullOutputImage", diag.GetProperty("statisticsScope").GetString());
        Assert.True(diag.GetProperty("statisticsIncludeRoiOutside").GetBoolean());
        Assert.Equal("roiPixels", diag.GetProperty("roiStatisticsScope").GetString());
        Assert.True(diag.GetProperty("neighborhoodIncludesRoiOutside").GetBoolean());
        Assert.False(diag.GetProperty("roiOutsidePreserved").GetBoolean());
        Assert.Equal("clearedToZero", diag.GetProperty("roiOutsidePolicy").GetString());
        Assert.Equal(64, diag.GetProperty("roiPixelCount").GetInt32());

        var noRoi = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(source) }),
            Def("image.morphology", """{"operation":"erode","kernelSize":3}"""),
            CancellationToken.None);
        Assert.Equal(Num(noRoi, "meanIntensity"), Num(noRoi, "roiMeanIntensity"), 9);
        Assert.Equal(1024L, Int(noRoi, "roiPixelCount"));
        Assert.Equal("fullImageNoRoi", Diag(noRoi).GetProperty("roiStatisticsScope").GetString());
    }

    [Fact]
    public async Task GrayMorphologyRoiStatsMatchRoiPixels_AndDiagnosticsStateNeighborhoodScope()
    {
        using var source = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(40));
        Cv2.Rectangle(source, new Rect(10, 10, 5, 5), Scalar.All(240), -1);
        Cv2.Rectangle(source, new Rect(24, 24, 5, 5), Scalar.All(240), -1);
        const string roiJson = """{"type":"Rectangle","x":4,"y":4,"width":16,"height":16}""";

        var result = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(source) }),
            Def("image.morphology", $$"""{"operation":"whiteTopHat","kernelWidth":15,"kernelHeight":15,"roi":{{roiJson}}}"""),
            CancellationToken.None);

        using var output = result.Outputs["image"].Require<VisionImage>("image");
        using var mask = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mask, new Rect(4, 4, 16, 16), Scalar.All(255), -1);
        Cv2.MeanStdDev(output.Mat, out var mean, out var std, mask);
        Cv2.MinMaxLoc(output.Mat, out var min, out var max, out _, out _, mask);
        Assert.Equal(mean.Val0, Num(result, "roiMeanIntensity"), 6);
        Assert.Equal(min, Num(result, "roiMinIntensity"), 6);
        Assert.Equal(max, Num(result, "roiMaxIntensity"), 6);
        Assert.Equal(std.Val0, Num(result, "roiStdIntensity"), 6);
        Assert.Equal(256L, Int(result, "roiPixelCount"));
        Assert.True(Num(result, "roiMeanIntensity") > Num(result, "meanIntensity"));
        Assert.Equal(0, output.Mat.At<byte>(26, 26));

        var diag = Diag(result);
        Assert.Equal("fullOutputImage", diag.GetProperty("statisticsScope").GetString());
        Assert.True(diag.GetProperty("statisticsIncludeRoiOutside").GetBoolean());
        Assert.Equal("roiPixels", diag.GetProperty("roiStatisticsScope").GetString());
        Assert.True(diag.GetProperty("neighborhoodIncludesRoiOutside").GetBoolean());
        Assert.False(diag.GetProperty("roiOutsidePreserved").GetBoolean());
        Assert.Equal("gray-morphology", diag.GetProperty("algorithm").GetString());
    }

    [Fact]
    public async Task BinaryOpenSupportsIndependentWidthAndHeight()
    {
        using var horizontal = new Mat(31, 31, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(horizontal, new Rect(4, 15, 23, 1), Scalar.All(255), -1);
        using var vertical = new Mat(31, 31, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(vertical, new Rect(15, 4, 1, 23), Scalar.All(255), -1);

        var horizontalOnly = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(horizontal) }),
            Def("image.morphology", """{"operation":"open","kernelWidth":7,"kernelHeight":1}"""),
            CancellationToken.None);
        using (var output = horizontalOnly.Outputs["image"].Require<VisionImage>("image"))
            Assert.Equal(255, output.Mat.At<byte>(15, 15));

        var verticalLineWithHorizontalKernel = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(vertical) }),
            Def("image.morphology", """{"operation":"open","kernelWidth":7,"kernelHeight":1}"""),
            CancellationToken.None);
        using (var output = verticalLineWithHorizontalKernel.Outputs["image"].Require<VisionImage>("image"))
            Assert.Equal(0, output.Mat.At<byte>(15, 15));

        var verticalOnly = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(vertical) }),
            Def("image.morphology", """{"operation":"open","kernelWidth":1,"kernelHeight":7}"""),
            CancellationToken.None);
        using (var output = verticalOnly.Outputs["image"].Require<VisionImage>("image"))
        {
            Assert.Equal(255, output.Mat.At<byte>(15, 15));
            Assert.Equal(1, Diag(verticalOnly).GetProperty("kernelWidth").GetInt32());
            Assert.Equal(7, Diag(verticalOnly).GetProperty("kernelHeight").GetInt32());
        }
    }

    [Fact]
    public async Task EvenBinaryKernelIsAdjustedToOdd_AndLegacyKernelSizeTakesPrecedence()
    {
        using var dot = new Mat(31, 31, MatType.CV_8UC1, Scalar.All(0));
        dot.Set(15, 15, (byte)255);
        var even = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(dot) }),
            Def("image.morphology", """{"operation":"dilate","kernelWidth":4,"kernelHeight":2}"""),
            CancellationToken.None);
        var diag = Diag(even);
        Assert.Equal(5, diag.GetProperty("kernelWidth").GetInt32());
        Assert.Equal(3, diag.GetProperty("kernelHeight").GetInt32());
        Assert.Equal(4, diag.GetProperty("requestedKernelWidth").GetInt32());
        Assert.Equal(2, diag.GetProperty("requestedKernelHeight").GetInt32());
        Assert.True(diag.GetProperty("kernelAdjusted").GetBoolean());
        Assert.Equal(5, Convert.ToInt32(even.Summary["kernelWidth"]));
        Assert.Equal(3, Convert.ToInt32(even.Summary["kernelHeight"]));
        using (var output = even.Outputs["image"].Require<VisionImage>("image"))
        {
            Assert.Equal(255, output.Mat.At<byte>(15, 17));
            Assert.Equal(0, output.Mat.At<byte>(17, 15));
        }

        using var body = new Mat(21, 21, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(body, new Rect(5, 5, 9, 9), Scalar.All(255), -1);
        Cv2.Rectangle(body, new Rect(14, 9, 6, 1), Scalar.All(255), -1);
        var legacy = await new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(body) }),
            Def("image.morphology", """{"operation":"open","kernelSize":3,"kernelWidth":15,"kernelHeight":15}"""),
            CancellationToken.None);
        var legacyDiag = Diag(legacy);
        Assert.Equal(3, legacyDiag.GetProperty("kernelWidth").GetInt32());
        Assert.Equal(3, legacyDiag.GetProperty("kernelHeight").GetInt32());
        Assert.Equal("legacyKernelSize", legacyDiag.GetProperty("kernelParameterSource").GetString());
        using var legacyOutput = legacy.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(0, legacyOutput.Mat.At<byte>(9, 16));
        Assert.Equal(255, legacyOutput.Mat.At<byte>(9, 9));
    }

    [Fact]
    public async Task GrayOperationsRejectEvenKernelsAndNon8BitInputWithActionableMessages()
    {
        using var source = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(100));
        var evenError = await Assert.ThrowsAsync<InvalidOperationException>(() => new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(source) }),
            Def("image.morphology", """{"operation":"whiteTopHat","kernelWidth":4,"kernelHeight":5}"""),
            CancellationToken.None).AsTask());
        Assert.Contains("odd", evenError.Message);
        Assert.Contains("4x5", evenError.Message);

        using var deep = new Mat(8, 8, MatType.CV_16UC1, Scalar.All(1000));
        var depthError = await Assert.ThrowsAsync<InvalidOperationException>(() => new MorphologyNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(deep) }),
            Def("image.morphology", """{"operation":"blackBottomHat","kernelWidth":3,"kernelHeight":3}"""),
            CancellationToken.None).AsTask());
        Assert.Contains("8-bit", depthError.Message);
        Assert.Contains("bottomHat", depthError.Message);
    }

    [Fact]
    public async Task CustomKernel_KernelMask_AreaAndComponentDeltas_ChannelPolicy_AndMergeGuard()
    {
        using var twoBlobs = new Mat(24, 24, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(twoBlobs, new Rect(4, 8, 4, 4), Scalar.All(255), -1);
        Cv2.Rectangle(twoBlobs, new Rect(10, 8, 4, 4), Scalar.All(255), -1);

        // Custom cross kernel dilate + area/component deltas + kernelMask
        var customRes = await new MorphologyNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(twoBlobs.Clone())) }),
            new NodeDefinition("m", "image.morphology", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"operation":"dilate","shape":"custom","customKernelJson":"[[0,1,0],[1,1,1],[0,1,0]]","mergePolicy":"warn"}""")),
            CancellationToken.None);
        using var customOut = customRes.Outputs["image"].Require<VisionImage>("image");
        using var kernelVis = customRes.Outputs["kernelMask"].Require<VisionImage>("kernelMask");
        Assert.Equal(3, kernelVis.Width);
        Assert.Equal(5, Cv2.CountNonZero(kernelVis.Mat));
        Assert.Equal(32L, customRes.Outputs["foregroundAreaBefore"].Require<long>("foregroundAreaBefore"));
        Assert.True(customRes.Outputs["foregroundAreaAfter"].Require<long>("foregroundAreaAfter") > 32L);
        Assert.True(customRes.Outputs["foregroundAreaDelta"].Require<long>("foregroundAreaDelta") > 0L);
        Assert.Equal(2L, customRes.Outputs["connectedComponentsBefore"].Require<long>("connectedComponentsBefore"));
        Assert.Equal(1L, customRes.Outputs["connectedComponentsAfter"].Require<long>("connectedComponentsAfter"));
        Assert.Equal(-1L, customRes.Outputs["connectedComponentsDelta"].Require<long>("connectedComponentsDelta"));

        // mergePolicy=fail prevents target merging
        var mergeEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MorphologyNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(twoBlobs.Clone())) }),
                new NodeDefinition("m", "image.morphology", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"operation":"close","kernelWidth":5,"kernelHeight":5,"mergePolicy":"fail"}""")),
                CancellationToken.None).AsTask());
        Assert.Contains("targetMergePrevented", mergeEx.Message);

        // channelPolicy=gray converts color; rejectColor fails on color
        using var color = new Mat(12, 12, MatType.CV_8UC3, new Scalar(10, 20, 30));
        var grayRes = await new MorphologyNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(color.Clone())) }),
            new NodeDefinition("m", "image.morphology", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"operation":"open","channelPolicy":"gray"}""")),
            CancellationToken.None);
        using var grayOut = grayRes.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(1, grayOut.Mat.Channels());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MorphologyNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(color.Clone())) }),
                new NodeDefinition("m", "image.morphology", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"operation":"open","channelPolicy":"rejectColor"}""")),
                CancellationToken.None).AsTask());
    }
}
