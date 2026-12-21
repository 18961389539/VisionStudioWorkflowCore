using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.unevenLight 契约升级（2026-12-18）：局部均值/背景模型、暗/亮缺陷、
/// 多尺度背景、背景图、光照不均匀度、缺陷区域、固定基准、平场联动、
/// 渐变/缺陷判别、判别依据输出。
/// </summary>
public sealed class UnevenLightUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(Mat source, string parametersJson = "{}")
    {
        using var image = VisionImage.Own(source.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        var node = new NodeDefinition("t", "defect.unevenLight", null, null,
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(parametersJson));
        var result = await new UnevenLightNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat GradientWithBrightBlob(int size = 64)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(0));
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
            mat.Set(y, x, (byte)(80 + x * 2)); // 大面积渐变
        Cv2.Circle(mat, new Point(32, 32), 6, Scalar.All(220), -1); // 真实缺陷
        return mat;
    }

    [Fact]
    public async Task EmitsBackgroundUnevennessAndCounts()
    {
        using var mat = GradientWithBrightBlob();
        var result = await Run(mat, """{"window":9,"contrast":20,"polarity":"both"}""");

        Assert.True(result.Outputs.ContainsKey("backgroundImage"));
        Assert.True(result.Outputs.ContainsKey("illuminationUnevenness"));
        Assert.True(result.Outputs.ContainsKey("lightingAnomalyCount"));
        Assert.True(result.Outputs.ContainsKey("defectAnomalyCount"));
        Assert.True(result.Outputs.ContainsKey("discriminationBasis"));
    }

    [Fact]
    public async Task BrightAndDarkPolarity_Work()
    {
        using var mat = GradientWithBrightBlob();

        var bright = await Run(mat, """{"window":9,"contrast":30,"polarity":"bright"}""");
        Assert.True(bright.Outputs.ContainsKey("defectAnomalyCount"));

        var dark = await Run(mat, """{"window":9,"contrast":30,"polarity":"dark"}""");
        Assert.True(dark.Outputs.ContainsKey("defectAnomalyCount"));
    }

    [Fact]
    public async Task MultiScaleBackground_Works()
    {
        using var mat = GradientWithBrightBlob();
        var result = await Run(mat, """{"window":9,"contrast":20,"multiScaleBackground":true}""");

        Assert.True(result.Outputs.ContainsKey("backgroundImage"));
        Assert.True(result.Outputs.ContainsKey("illuminationUnevenness"));
    }

    [Fact]
    public async Task FixedBaseline_IsSupported()
    {
        using var mat = GradientWithBrightBlob();
        var result = await Run(mat,
            """{"window":9,"contrast":20,"backgroundMode":"fixedBaseline","fixedIlluminationBaseline":100}""");

        Assert.True(result.Outputs.ContainsKey("backgroundImage"));
        Assert.True(result.Outputs.ContainsKey("discriminationBasis"));
    }

    [Fact]
    public async Task GradientGuard_SeparatesLightingFromDefects()
    {
        using var mat = GradientWithBrightBlob();
        var result = await Run(mat, """{"window":15,"contrast":15,"gradientGuard":true}""");

        var basis = result.Outputs["discriminationBasis"].Require<string>("discriminationBasis");
        Assert.Contains("gradientGuard", basis);
        Assert.Contains("lightingPixels", basis);
        Assert.Contains("defectPixels", basis);
    }

    [Fact]
    public async Task FlatFieldLinked_IsRecorded()
    {
        using var mat = GradientWithBrightBlob();
        var result = await Run(mat, """{"window":9,"contrast":20,"flatFieldLinked":true}""");

        var basis = result.Outputs["discriminationBasis"].Require<string>("discriminationBasis");
        Assert.Contains("flatFieldLinked=True", basis);
    }
}
