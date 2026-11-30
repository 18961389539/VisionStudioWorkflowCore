using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// doc01 的黄金数值夹具：颜色空间已知值、位深/通道复制、恒等性。
/// 这些条目在 docs/01 中被标为“补黄金测试”，没有数值断言就等于没验收。
/// </summary>
public sealed class Doc01GoldenFixtureTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static VisionImage Image(Mat mat) => VisionImage.Own(mat);
    private static VisionValue V(Mat mat) => VisionValue.Image(Image(mat));

    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor node, Dictionary<string, VisionValue> inputs, string json = "{}")
        => await node.ExecuteAsync(Ctx(inputs), Def(node.GetType().Name, json), CancellationToken.None);

    /// <summary>按 Scalar（B,G,R[,A] 或单通道值）铺满整幅的小工具。</summary>
    private static Mat Solid(MatType type, int rows, int cols, params double[] channels)
        => new(rows, cols, type, new Scalar(channels.Length == 1 ? channels[0] : channels[0],
            channels.Length > 1 ? channels[1] : 0, channels.Length > 2 ? channels[2] : 0, channels.Length > 3 ? channels[3] : 0));

    private static double Channel(NodeExecutorResult result, int index, int row = 0, int col = 0)
        => result.Outputs[$"channel{index}"].Require<VisionImage>($"channel{index}").Mat.At<float>(row, col);

    [Fact]
    public async Task ColorConvert_HsvKeepsHueInRangeAndWrapsTheRedSeam()
    {
        // 纯红与“红另一侧”的像素：色相必须仍落在 [0,360)，不能出现 360 或负数。
        using var red = Solid(MatType.CV_8UC3, 1, 1, 0, 0, 255);
        var result = await Run(new ImageColorConvertNode(), new() { ["image"] = V(red) }, """{"space":"hsv","channelOrder":"bgr"}""");
        var pure = Channel(result, 1, 0, 0);
        Assert.InRange(pure, 0, 1e-3);
        Assert.Equal(1, Channel(result, 2, 0, 0), 3);
        Assert.Equal(1, Channel(result, 3, 0, 0), 3);

        using var seam = new Mat(1, 1, MatType.CV_8UC3, new Scalar(5, 0, 255));
        var seamResult = await Run(new ImageColorConvertNode(), new() { ["image"] = V(seam) }, """{"space":"hsv","channelOrder":"bgr"}""");
        var hue = Channel(seamResult, 1);
        Assert.True(hue is >= 0 and < 360, $"hue must stay inside [0,360), got {hue}");
        Assert.True(hue > 355, $"a near-red pixel must report a hue just below 360, got {hue}");
    }

    [Fact]
    public async Task ColorConvert_LabMatchesKnownD65ReferenceValues()
    {
        using var white = Solid(MatType.CV_8UC3, 1, 1, 255, 255, 255);
        var whiteResult = await Run(new ImageColorConvertNode(), new() { ["image"] = V(white) }, """{"space":"lab","channelOrder":"bgr"}""");
        Assert.Equal(100, Channel(whiteResult, 1), 2);
        Assert.Equal(0, Channel(whiteResult, 2), 1);
        Assert.Equal(0, Channel(whiteResult, 3), 1);

        // sRGB 中性灰 128 在 D65 下的 CIE L* = 53.585（a*=b*=0）。
        using var gray = Solid(MatType.CV_8UC3, 1, 1, 128, 128, 128);
        var grayResult = await Run(new ImageColorConvertNode(), new() { ["image"] = V(gray) }, """{"space":"lab","channelOrder":"bgr"}""");
        Assert.InRange(Channel(grayResult, 1), 53.55, 53.62);
        Assert.Equal(0, Channel(grayResult, 2), 2);
        Assert.Equal(0, Channel(grayResult, 3), 2);
    }

    [Fact]
    public async Task ColorConvert_IgnoresBgraAlphaInsteadOfTreatingItAsAColorChannel()
    {
        using var bgra = Solid(MatType.CV_8UC4, 1, 1, 10, 20, 30, 0);
        using var bgr = Solid(MatType.CV_8UC3, 1, 1, 10, 20, 30);
        var withAlpha = await Run(new ImageColorConvertNode(), new() { ["image"] = V(bgra) }, """{"space":"lab","channelOrder":"bgr"}""");
        var withoutAlpha = await Run(new ImageColorConvertNode(), new() { ["image"] = V(bgr) }, """{"space":"lab","channelOrder":"bgr"}""");
        for (var channel = 1; channel <= 3; channel++)
            Assert.Equal(Channel(withoutAlpha, channel), Channel(withAlpha, channel), 4);
    }

    [Fact]
    public async Task Crop_PreservesSixteenBitAndFloat32ValuesExactly()
    {
        using var u16 = new Mat(1, 2, MatType.CV_16UC1, new Scalar(0));
        u16.Set(0, 0, (ushort)65535); u16.Set(0, 1, (ushort)1024);
        var u16Result = await Run(new ImageCropNode(), new() { ["image"] = V(u16) },
            """{"x":0,"y":0,"width":2,"height":1}""");
        using var u16Out = u16Result.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        Assert.Equal(MatType.CV_16UC1, u16Out.Type());
        Assert.Equal(65535, u16Out.At<ushort>(0, 0));
        Assert.Equal(1024, u16Out.At<ushort>(0, 1));

        using var f32 = new Mat(1, 2, MatType.CV_32FC1, new Scalar(0));
        f32.Set(0, 0, 1.25f); f32.Set(0, 1, -3.5f);
        var f32Result = await Run(new ImageCropNode(), new() { ["image"] = V(f32) },
            """{"x":0,"y":0,"width":2,"height":1}""");
        using var f32Out = f32Result.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        Assert.Equal(MatType.CV_32FC1, f32Out.Type());
        Assert.Equal(1.25f, f32Out.At<float>(0, 0));
        Assert.Equal(-3.5f, f32Out.At<float>(0, 1));
    }

    [Fact]
    public async Task Crop_KeepsBgraAlphaWhenOnlyPartOfTheImageIsCopied()
    {
        using var bgra = new Mat(2, 2, MatType.CV_8UC4, new Scalar(9, 8, 7, 6));
        var result = await Run(new ImageCropNode(), new() { ["image"] = V(bgra) },
            """{"x":1,"y":1,"width":1,"height":1}""");
        using var cropped = result.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        Assert.Equal(4, cropped.Channels());
        var pixel = cropped.At<Vec4b>(0, 0);
        Assert.Equal((byte)9, pixel.Item0);
        Assert.Equal((byte)8, pixel.Item1);
        Assert.Equal((byte)7, pixel.Item2);
        Assert.Equal((byte)6, pixel.Item3);
    }

    [Fact]
    public async Task Sharpen_AmountZeroIsAnExactIdentity()
    {
        using var source = new Mat(4, 4, MatType.CV_8UC1, new Scalar(64));
        source.Set(1, 1, (byte)200);
        var result = await Run(new ImageSharpenNode(), new() { ["image"] = V(source) }, """{"amount":0}""");
        using var output = result.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        using var difference = new Mat();
        Cv2.Absdiff(source, output, difference);
        Assert.Equal(0, Cv2.Sum(difference).Val0);
    }

    [Fact]
    public async Task Clahe_ConstantImageStaysConstantAndTileEqualToRoiIsAccepted()
    {
        using var source = new Mat(8, 8, MatType.CV_8UC1, new Scalar(100));
        var result = await Run(new ClaheNode(), new() { ["image"] = V(source) },
            """{"clipLimit":2,"tilesX":8,"tilesY":8}""");
        using var output = result.Outputs["image"].Require<VisionImage>("image").Mat.Clone();
        Cv2.MinMaxLoc(output, out double min, out double max);
        // 常量图不该被 CLAHE 放大成噪声：极差必须为 0。
        Assert.Equal(0, max - min, 6);
        Assert.Equal(100, min, 1);
    }
}
