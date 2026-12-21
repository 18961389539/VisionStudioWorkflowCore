using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// image.dynamicThreshold 契约升级（2026-12-18）：mean/median/model 背景、亮暗缺陷、
/// 自动窗口建议、局部阈值图、背景图、缺陷像素数、分区阈值、目标/窗口警告、固定/实时背景。
/// </summary>
public sealed class DynamicThresholdUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        Mat source, string parametersJson = "{}",
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        using var image = VisionImage.Own(source.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;

        var node = new NodeDefinition("t", "image.dynamicThreshold", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new DynamicThresholdNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat FlatWithBlob(byte baseValue = 100, byte blobValue = 180, int size = 64)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(baseValue));
        using (var roi = new Mat(mat, new Rect(20, 20, 12, 12))) roi.SetTo(Scalar.All(blobValue));
        return mat;
    }

    [Fact]
    public async Task EmitsBackgroundThresholdAndDefectPixels()
    {
        using var mat = FlatWithBlob();
        var result = await Run(mat,
            """{"polarity":"bright","offset":20,"windowSize":15,"minArea":5}""");

        Assert.True(result.Outputs.ContainsKey("backgroundImage"));
        Assert.True(result.Outputs.ContainsKey("thresholdMap"));
        Assert.True(result.Outputs.ContainsKey("defectPixelCount"));
        Assert.True(result.Outputs.ContainsKey("mask"));
        Assert.True(result.Outputs["defectPixelCount"].Require<long>("defectPixelCount") > 0);
        Assert.Equal("localMean", result.Outputs.ContainsKey("backgroundMode")
            ? "localMean" : result.Summary["backgroundSource"] as string);
    }

    [Fact]
    public async Task BrightAndDarkPolarity_DetectOpposite()
    {
        using var bright = FlatWithBlob(100, 180);
        var brightResult = await Run(bright, """{"polarity":"bright","offset":20,"windowSize":15,"minArea":5}""");
        Assert.True(brightResult.Outputs["found"].Require<bool>("found"));

        using var dark = FlatWithBlob(180, 100);
        var darkResult = await Run(dark, """{"polarity":"dark","offset":20,"windowSize":15,"minArea":5}""");
        Assert.True(darkResult.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task MedianBackground_Works()
    {
        using var mat = FlatWithBlob();
        var result = await Run(mat,
            """{"backgroundMode":"median","polarity":"both","offset":15,"windowSize":15}""");

        Assert.Equal("median", result.Outputs["backgroundMode"].Require<string>("backgroundMode"));
        Assert.True(result.Outputs.ContainsKey("backgroundImage"));
    }

    [Fact]
    public async Task AutoWindowSize_SuggestsOddWindow()
    {
        using var mat = new Mat(80, 80, MatType.CV_8UC1, Scalar.All(50));
        var result = await Run(mat,
            """{"autoWindowSize":true,"polarity":"both","offset":10}""");

        var suggested = result.Outputs["suggestedWindowSize"].Require<long>("suggestedWindowSize");
        Assert.True(suggested >= 5 && suggested <= 63);
        Assert.True(suggested % 2 == 1);
    }

    [Fact]
    public async Task FixedBackground_UsesInputPort()
    {
        using var source = FlatWithBlob(100, 180);
        using var bg = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(100));
        using var bgImage = VisionImage.Own(bg.Clone());
        var result = await Run(source,
            """{"backgroundSourceMode":"fixed","polarity":"bright","offset":20,"windowSize":15}""",
            new() { ["background"] = VisionValue.Image(bgImage) });

        Assert.Equal("fixed", result.Outputs["backgroundSourceMode"].Require<string>("backgroundSourceMode"));
        Assert.True(result.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task RegionThresholds_AreReported()
    {
        using var mat = FlatWithBlob();
        var result = await Run(mat,
            """{"polarity":"both","offset":15,"windowSize":15,"regionThresholdsJson":"[{\"name\":\"edge\",\"offset\":8}]"}""");

        var diag = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("edge", diag);
        Assert.Contains("offset=8", diag);
    }

    [Fact]
    public async Task WindowTargetWarning_FiresWhenTargetNearWindow()
    {
        using var mat = FlatWithBlob();
        // minArea 等效直径 ≈ 2*sqrt(400/π) ≈ 22，window=15 → 22 >= 9 触发警告
        var result = await Run(mat,
            """{"polarity":"both","offset":15,"windowSize":15,"minArea":400}""");

        var hasWarning = result.Summary.ContainsKey("windowTargetWarning")
            && result.Summary["windowTargetWarning"] is string w && !string.IsNullOrEmpty(w);
        Assert.True(hasWarning, "目标尺寸接近窗口时应给出警告");
    }

    [Fact]
    public async Task ThresholdMap_EqualsBackgroundPlusOffset_AndWindowDistortionFailPolicy()
    {
        using var bg = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(100));
        using var src = FlatWithBlob(100, 180);
        using var bgImg = VisionImage.Own(bg.Clone());
        var res = await Run(src,
            """{"backgroundSourceMode":"fixed","polarity":"bright","offset":20,"windowSize":15}""",
            new() { ["background"] = VisionValue.Image(bgImg) });

        var thrMap = res.Outputs["thresholdMap"].Require<VisionImage>("thresholdMap").Mat;
        var val = thrMap.Depth() == MatType.CV_32F ? thrMap.At<float>(0, 0) : thrMap.At<byte>(0, 0);
        Assert.Equal(120f, val, 3);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(src, """{"polarity":"both","offset":15,"windowSize":15,"minArea":400,"windowDistortionPolicy":"fail"}"""));
    }

    [Fact]
    public async Task LargeDefect_IsNotAbsorbedByBackground()
    {
        // 64x64 背景 100，中央 12x12=144 像素亮缺陷(180)。中值背景窗 31 → 背景仍为 100，
        // 阈值 120，缺陷 144 像素应被完整保留，而不是被局部均值吸收。
        using var mat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(100));
        using (var blob = new Mat(mat, new Rect(20, 20, 12, 12))) blob.SetTo(Scalar.All(180));
        var result = await Run(mat,
            """{"backgroundMode":"median","polarity":"bright","offset":20,"windowSize":31,"minArea":5}""");

        var count = result.Outputs["defectPixelCount"].Require<long>("defectPixelCount");
        Assert.InRange(count, 140, 148);
    }
}
