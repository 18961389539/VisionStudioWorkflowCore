using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class PeriodicTextureTests
{
    private static Mat CreatePeriodicTexture(int w, int h, double periodPx, double angleDeg, int deleteCellX = -1, int deleteCellY = -1)
    {
        var mat = new Mat(h, w, MatType.CV_8UC1);
        var rad = angleDeg * Math.PI / 180.0;
        var ux = Math.Cos(rad);
        var uy = Math.Sin(rad);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (deleteCellX >= 0 && Math.Abs(x - deleteCellX) <= periodPx * 0.45 && Math.Abs(y - deleteCellY) <= periodPx * 0.45)
                {
                    mat.Set(y, x, (byte)128);
                    continue;
                }
                var val = 128.0 + 80.0 * Math.Sin(2.0 * Math.PI * (x * ux + y * uy) / periodPx);
                mat.Set(y, x, (byte)Math.Clamp(Math.Round(val), 0, 255));
            }
        }
        return mat;
    }

    private static NodeDefinition BuildNode(Dictionary<string, object?> parameters) =>
        new("pt1", "defect.periodicTexture", null, null,
            parameters.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value)));

    [Fact]
    public async Task I01_SyntheticPeriods_8_16_32_AndRotated_RelativeErrorUnder2Pct()
    {
        foreach (var (period, angle) in new[] { (8.0, 0.0), (16.0, 0.0), (32.0, 0.0), (16.0, 30.0) })
        {
            using var mat = CreatePeriodicTexture(256, 256, period, angle);
            using var img = VisionImage.Own(mat.Clone());
            var node = BuildNode(new() { ["minPeriodPx"] = 4.0, ["maxPeriodPx"] = 64.0 });
            var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) });

            var res = await new PeriodicTextureNode().ExecuteAsync(ctx, node, CancellationToken.None);
            Assert.True(res.Outputs["reliable"].Require<bool>("reliable"));
            var est = res.Outputs["periodPx"].Require<double>("periodPx");
            var relErr = Math.Abs(est - period) / period;
            Assert.True(relErr <= 0.02, $"period={period}, angle={angle}: est={est}, relErr={relErr}");
        }
    }

    [Fact]
    public async Task I02_DeleteOneCell_LocatesWithinHalfPeriod()
    {
        const double period = 16.0;
        const int targetX = 128;
        const int targetY = 128;
        using var mat = CreatePeriodicTexture(256, 256, period, 0.0, targetX, targetY);
        using var img = VisionImage.Own(mat.Clone());
        var node = BuildNode(new() { ["residualThreshold"] = 30.0 });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) });

        var res = await new PeriodicTextureNode().ExecuteAsync(ctx, node, CancellationToken.None);
        Assert.Equal("NG", res.Outputs["decision"].Require<string>("decision"));
        var region = res.Outputs["defectRegion"].Require<VisionRegion>("defectRegion");
        Assert.NotEmpty(region.Components);
        var largest = region.Components.MaxBy(c => c.Runs.Sum(r => r.EndColumn - r.StartColumn + 1))!;
        var area = largest.Runs.Sum(r => (double)(r.EndColumn - r.StartColumn + 1));
        var cx = largest.Runs.Sum(r => (r.EndColumn - r.StartColumn + 1) * 0.5 * (r.StartColumn + r.EndColumn)) / area;
        var cy = largest.Runs.Sum(r => (r.EndColumn - r.StartColumn + 1) * (double)r.Row) / area;
        var dist = Math.Sqrt(Math.Pow(cx - targetX, 2) + Math.Pow(cy - targetY, 2));
        Assert.True(dist <= period * 0.5, $"Localization error {dist} > {period * 0.5}");
    }

    [Fact]
    public async Task I03_100DefectFreeImages_FalsePositivesAtMost1()
    {
        var node = BuildNode(new() { ["residualThreshold"] = 35.0 });
        var falsePositives = 0;
        for (var i = 0; i < 100; i++)
        {
            using var mat = CreatePeriodicTexture(128, 128, 16.0, (i % 5) * 10.0);
            using var img = VisionImage.Own(mat.Clone());
            var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) });
            var res = await new PeriodicTextureNode().ExecuteAsync(ctx, node, CancellationToken.None);
            if (res.Outputs["decision"].Require<string>("decision") == "NG")
                falsePositives++;
        }
        Assert.True(falsePositives <= 1, $"False positives={falsePositives}");
    }

    [Fact]
    public async Task I04_RandomTextureAndUnder4Periods_NotReliable_ReturnsReview()
    {
        // 1. Random noise
        var rng = new Random(999);
        using var noise = new Mat(128, 128, MatType.CV_8UC1);
        for (var y = 0; y < 128; y++)
            for (var x = 0; x < 128; x++)
                noise.Set(y, x, (byte)rng.Next(0, 256));
        using var noiseImg = VisionImage.Own(noise.Clone());
        var node = BuildNode(new() { ["minPeakRatio"] = 0.25 });
        var noiseRes = await new PeriodicTextureNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(noiseImg) }),
            node, CancellationToken.None);
        Assert.False(noiseRes.Outputs["reliable"].Require<bool>("reliable"));
        Assert.Equal("REVIEW", noiseRes.Outputs["decision"].Require<string>("decision"));

        // 2. Fewer than 4 periods (width=48, period=20 -> 2.4 periods)
        using var shortMat = CreatePeriodicTexture(48, 48, 20.0, 0.0);
        using var shortImg = VisionImage.Own(shortMat.Clone());
        var shortRes = await new PeriodicTextureNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(shortImg) }),
            node, CancellationToken.None);
        Assert.False(shortRes.Outputs["reliable"].Require<bool>("reliable"));
        Assert.Equal("REVIEW", shortRes.Outputs["decision"].Require<string>("decision"));
    }
}
