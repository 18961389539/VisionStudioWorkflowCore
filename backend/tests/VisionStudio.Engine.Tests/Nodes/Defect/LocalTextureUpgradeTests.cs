using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.localTexture 契约升级（2026-12-18）：熵/方差/LBP/Gabor、基准、窗口、
/// 异常分数图、异常区域数、方向/多尺度、背景稳定性、边界与光照防护。
/// </summary>
public sealed class LocalTextureUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(Mat source, string parametersJson = "{}")
    {
        using var image = VisionImage.Own(source.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        var node = new NodeDefinition("t", "defect.localTexture", null, null,
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(parametersJson));
        var result = await new LocalTextureNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat TexturedWithFlatPatch(int size = 64)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(128));
        var rng = new Random(42);
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            if (x > 20 && x < 40 && y > 20 && y < 40) continue; // 平坦异常区
            mat.Set(y, x, (byte)Math.Clamp(128 + rng.Next(-40, 40), 0, 255));
        }
        return mat;
    }

    [Fact]
    public async Task EntropyMode_DetectsFlatPatch()
    {
        using var mat = TexturedWithFlatPatch();
        var result = await Run(mat, """{"window":9,"minEntropy":2.5}""");

        Assert.True(result.Outputs["count"].Require<long>("count") > 0);
        Assert.True(result.Outputs.ContainsKey("anomalyScoreMap"));
        Assert.True(result.Outputs.ContainsKey("anomalyCount"));
        Assert.True(result.Outputs.ContainsKey("backgroundStability"));
    }

    [Fact]
    public async Task VarianceAndLbpModes_Work()
    {
        using var mat = TexturedWithFlatPatch();

        var varResult = await Run(mat, """{"featureMode":"variance","window":7,"minEntropy":2}""");
        Assert.True(varResult.Outputs.ContainsKey("anomalyScoreMap"));
        Assert.Equal("variance", varResult.Outputs["featureMode"].Require<string>("featureMode"));

        var lbpResult = await Run(mat, """{"featureMode":"lbp","window":7,"minEntropy":2}""");
        Assert.Equal("lbp", lbpResult.Outputs["featureMode"].Require<string>("featureMode"));
    }

    [Fact]
    public async Task GaborMode_UsesDirection()
    {
        using var mat = TexturedWithFlatPatch();
        var result = await Run(mat, """{"featureMode":"gabor","textureDirectionDeg":0,"window":9,"minEntropy":2}""");

        Assert.Equal("gabor", result.Outputs["featureMode"].Require<string>("featureMode"));
        Assert.True(result.Outputs.ContainsKey("anomalyScoreMap"));
    }

    [Fact]
    public async Task MultiScale_ReportsScaleCount()
    {
        using var mat = TexturedWithFlatPatch();
        var result = await Run(mat, """{"multiScale":true,"window":9,"minEntropy":2}""");

        Assert.True(result.Outputs["scaleCount"].Require<long>("scaleCount") >= 2);
    }

    [Fact]
    public async Task EdgeMargin_SuppressesBorderAnomalies()
    {
        using var mat = TexturedWithFlatPatch();
        var withGuard = await Run(mat, """{"window":9,"minEntropy":2.5,"edgeMarginPx":20}""");
        var without = await Run(mat, """{"window":9,"minEntropy":2.5,"edgeMarginPx":0}""");

        // 有边界保护时异常数不应多于无保护
        Assert.True(withGuard.Outputs["count"].Require<long>("count") <= without.Outputs["count"].Require<long>("count"));
    }

    [Fact]
    public async Task BackgroundStability_IsOutput()
    {
        using var mat = TexturedWithFlatPatch();
        var result = await Run(mat, """{"window":9,"minEntropy":2,"baselineEntropy":3,"baselineStd":0.5}""");

        Assert.True(result.Outputs.ContainsKey("backgroundStability"));
        Assert.True(result.Outputs.ContainsKey("anomalyScoreMean"));
    }
}
