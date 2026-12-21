using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.regionIntensity 契约升级（2026-12-18）：分位数、多通道/位深、有效像素、
/// 饱和比、均匀性、良品基准、灰度差/对比度/SNR、空/小区域置信度警告。
/// </summary>
public sealed class RegionIntensityUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        Mat source, string parametersJson = "{}")
    {
        using var image = VisionImage.Own(source.Clone());
        var region = new VisionRegion(32, 32,
            [new VisionRegionComponent(Enumerable.Range(4, 24).Select(r => new VisionRegionRun(r, 4, 27)).ToArray())]);
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(image),
            ["region"] = VisionValue.Region(region)
        };
        var node = new NodeDefinition("t", "measure.regionIntensity", null, null,
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(parametersJson));
        var result = await new RegionIntensityNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat Gradient(int size = 32)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(0));
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
            mat.Set(y, x, (byte)(x * 8));
        return mat;
    }

    [Fact]
    public async Task EmitsPercentilesAndUniformity()
    {
        using var mat = Gradient();
        var result = await Run(mat);

        Assert.True(result.Outputs.ContainsKey("mean"));
        Assert.True(result.Outputs.ContainsKey("stdDev"));
        Assert.True(result.Outputs.ContainsKey("p50"));
        Assert.True(result.Outputs.ContainsKey("p95"));
        Assert.True(result.Outputs.ContainsKey("uniformity"));
        Assert.True(result.Outputs.ContainsKey("saturationRatio"));
        Assert.True(result.Outputs.ContainsKey("validPixelCount"));
    }

    [Fact]
    public async Task SmallRegion_WarnsConfidence()
    {
        using var mat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(100));
        // 小区域：3x3
        var region = new VisionRegion(32, 32,
            [new VisionRegionComponent([new VisionRegionRun(10, 10, 12)])]);
        using var image = VisionImage.Own(mat.Clone());
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(image),
            ["region"] = VisionValue.Region(region)
        };
        var node = new NodeDefinition("t", "measure.regionIntensity", null, null,
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>("{}"));
        var result = await new RegionIntensityNode().ExecuteAsync(new(inputs), node, CancellationToken.None);

        var warnings = result.Outputs["confidenceWarnings"].Require<string>("confidenceWarnings");
        Assert.Contains("small-region", warnings);
    }

    [Fact]
    public async Task BaselineComparison_OutputsGrayDifferenceAndSnr()
    {
        using var mat = Gradient();
        var result = await Run(mat, """{"baselineMean":50,"baselineStd":10}""");

        Assert.True(result.Outputs.ContainsKey("grayDifference"));
        Assert.True(result.Outputs.ContainsKey("snr"));
        Assert.True(result.Outputs.ContainsKey("contrast"));
    }

    [Fact]
    public async Task SixteenBit_IsSupported()
    {
        using var mat = new Mat(32, 32, MatType.CV_16UC1, Scalar.All(3000));
        var result = await Run(mat);

        Assert.True(result.Outputs.ContainsKey("mean"));
        Assert.True(result.Outputs["statsValid"].Require<bool>("statsValid"));
    }

    [Fact]
    public async Task NumericStats_OnUniformRegion_AreExact()
    {
        using var mat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(100));
        var result = await Run(mat);

        Assert.Equal(100, result.Outputs["mean"].Require<double>("mean"), 6);
        Assert.Equal(100, result.Outputs["min"].Require<double>("min"), 6);
        Assert.Equal(100, result.Outputs["max"].Require<double>("max"), 6);
        Assert.Equal(0, result.Outputs["range"].Require<double>("range"), 6);
        Assert.Equal(0, result.Outputs["stdDev"].Require<double>("stdDev"), 6);
        var valid = result.Outputs["validPixelCount"].Require<long>("validPixelCount");
        Assert.True(valid > 0);
        Assert.Equal(valid, result.Outputs["pixelCount"].Require<long>("pixelCount"));
    }

    [Fact]
    public async Task NumericStats_OnTwoToneImage_TrackSpreadAndRange()
    {
        using var mat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        using (var right = new Mat(mat, new Rect(16, 0, 16, 32))) right.SetTo(Scalar.All(200));
        var result = await Run(mat);

        Assert.Equal(0, result.Outputs["min"].Require<double>("min"), 6);
        Assert.Equal(200, result.Outputs["max"].Require<double>("max"), 6);
        Assert.Equal(200, result.Outputs["range"].Require<double>("range"), 6);
        Assert.True(result.Outputs["stdDev"].Require<double>("stdDev") > 40);
        Assert.InRange(result.Outputs["mean"].Require<double>("mean"), 50, 150);
    }
}
