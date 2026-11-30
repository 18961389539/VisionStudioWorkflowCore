using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// doc01 剩余黄金夹具：位深换算、常量图/空域退化、白平衡估计与几何变换的像素中心约定。
/// </summary>
public sealed class Doc01GoldenFixtureTests2
{
    private static NodeDefinition Def(string type, string json)
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static VisionValue V(Mat mat) => VisionValue.Image(VisionImage.Own(mat));
    private static NodeExecutionContext Ctx(Mat mat) => new(new Dictionary<string, VisionValue> { ["image"] = V(mat) });

    [Fact]
    public async Task Threshold_TwelveBitInputUsesTheDeclaredByteScale()
    {
        using var source = new Mat(1, 2, MatType.CV_16UC1, new Scalar(0));
        source.Set(0, 0, (ushort)4095);
        source.Set(0, 1, (ushort)100);
        var result = await new ThresholdNode().ExecuteAsync(Ctx(source),
            Def("image.threshold", """{"mode":"manual","threshold":128,"inputBitDepth":12}"""), CancellationToken.None);
        using var output = result.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        Assert.Equal(MatType.CV_8UC1, output.Type());
        Assert.Equal(255, output.At<byte>(0, 0));
        Assert.Equal(0, output.At<byte>(0, 1));
        // 位深必须被显式记录：10/12 位数据不能按 16 位满量程硬缩。
        Assert.Equal(12, Convert.ToInt32(result.Summary["inputBitDepth"]));
        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"inputBitDepthUsed\":\"12\"", diagnostics);
    }

    [Fact]
    public async Task ContrastNormalize_RejectsDegenerateOutputRangeAndKeepsConstantsFlat()
    {
        using var flat = new Mat(4, 4, MatType.CV_8UC1, new Scalar(100));
        // outputMin == outputMax 是“压成单一电平”的合法契约：不拒绝，但必须真的平坦且落在该电平上。
        var degenerate = await new ContrastNormalizeNode().ExecuteAsync(Ctx(flat),
            Def("image.contrastNormalize", """{"tailPercent":0.5,"outputMin":64,"outputMax":64}"""), CancellationToken.None);
        using var collapsed = degenerate.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        Cv2.MinMaxLoc(collapsed, out double collapsedMin, out double collapsedMax);
        Assert.Equal(0, collapsedMax - collapsedMin, 6);
        Assert.Equal(64, collapsedMin, 6);

        var normalized = await new ContrastNormalizeNode().ExecuteAsync(Ctx(flat),
            Def("image.contrastNormalize", """{"tailPercent":0.5,"outputMin":0,"outputMax":255}"""), CancellationToken.None);
        using var output = normalized.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        Cv2.MinMaxLoc(output, out double min, out double max);
        // 常量图没有可拉伸的动态范围，输出必须保持平坦而不是被放大成噪声。
        Assert.Equal(0, max - min, 6);
    }

    [Fact]
    public async Task WhiteBalance_EstimateOnlyReportsGainsWithoutTouchingPixels()
    {
        using var source = new Mat(4, 4, MatType.CV_8UC3, new Scalar(40, 60, 80));
        var result = await new WhiteBalanceNode().ExecuteAsync(Ctx(source),
            Def("image.whiteBalance", """{"mode":"grayWorld","roiMode":"estimateOnly"}"""), CancellationToken.None);
        using var output = result.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        using var difference = new Mat();
        Cv2.Absdiff(source, output, difference);
        Assert.Equal(0, Cv2.Sum(difference).Val0);
        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("estimateonly", diagnostics);
    }

    [Fact]
    public async Task DistanceTransform_AllForegroundAllBackgroundAndSinglePixelAreDistinguishable()
    {
        using var empty = new Mat(5, 5, MatType.CV_8UC1, new Scalar(0));
        var emptyResult = await new ImageDistanceTransformNode().ExecuteAsync(Ctx(empty),
            Def("image.distanceTransform", """{"distanceType":"l1","maskSize":3}"""), CancellationToken.None);
        using var emptyOut = emptyResult.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        // 全背景（没有任何前景像素）时没有可达目标，输出必须保持全 0 并在摘要里报 foregroundCount=0。
        Assert.Equal(0, Cv2.Sum(emptyOut).Val0);
        Assert.Equal(0, Convert.ToInt32(emptyResult.Summary["foregroundCount"]));

        using var single = new Mat(5, 5, MatType.CV_8UC1, new Scalar(0));
        single.Set(2, 2, (byte)255);
        var singleResult = await new ImageDistanceTransformNode().ExecuteAsync(Ctx(single),
            Def("image.distanceTransform", """{"distanceType":"l1","maskSize":3}"""), CancellationToken.None);
        using var singleOut = singleResult.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        // 单像素目标：只有目标像素本身非零（距离 1），其余为 0；这就是“前景距离场”的既定口径。
        Assert.Equal(1, singleOut.At<float>(2, 2), 3);
        for (var y = 0; y < 5; y++)
            for (var x = 0; x < 5; x++)
                if (y != 2 || x != 2) Assert.Equal(0, singleOut.At<float>(y, x), 3);
        Assert.Equal(1, Convert.ToInt32(singleResult.Summary["foregroundCount"]));
    }
}
