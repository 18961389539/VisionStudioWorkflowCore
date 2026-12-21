using VisionStudio.Engine.Anomaly;

namespace VisionStudio.Engine.Tests;

public sealed class GoodOnlyAnomalyDetectorTests
{
    private static float[] Uniform(int width, int height, float value)
    {
        var pixels = new float[width * height];
        Array.Fill(pixels, value);
        return pixels;
    }

    private static float[] WithBlock(int width, int height, float background, float block, int x0, int y0, int size)
    {
        var pixels = Uniform(width, height, background);
        for (var y = y0; y < y0 + size; y++)
        for (var x = x0; x < x0 + size; x++)
            pixels[y * width + x] = block;
        return pixels;
    }

    private static GoodOnlyAnomalyDetector TrainedOnGood()
    {
        var detector = new GoodOnlyAnomalyDetector(new AnomalyDetectorOptions(PatchSize: 8, Stride: 8));
        detector.Fit(
        [
            (Uniform(32, 32, 100), 32, 32),
            (Uniform(32, 32, 102), 32, 32)
        ]);
        return detector;
    }

    [Fact]
    public void GoodImageScoresNearZero_AnomalyImageScoresHigh()
    {
        var detector = TrainedOnGood();

        var good = detector.Score(Uniform(32, 32, 100), 32, 32);
        var anomaly = detector.Score(WithBlock(32, 32, 100, 220, 8, 8, 12), 32, 32);

        Assert.True(good.Score < 0.02, $"good score={good.Score}");
        Assert.True(anomaly.Score > 0.2, $"anomaly score={anomaly.Score}");
        Assert.Equal(0, good.AnomalousPatchCount);
        Assert.True(anomaly.AnomalousPatchCount > 0);
    }

    [Fact]
    public void HeatmapLocatesAnomalousRegion()
    {
        var detector = TrainedOnGood();
        var anomaly = detector.Score(WithBlock(32, 32, 100, 220, 8, 8, 12), 32, 32);

        // 缺陷块内像素异常度应显著高于远离缺陷的角落。
        var insideBlock = anomaly.Heatmap[12 * 32 + 12];
        var farCorner = anomaly.Heatmap[0];
        Assert.True(insideBlock > farCorner, $"inside={insideBlock}, corner={farCorner}");
    }

    [Fact]
    public void RequiresFitBeforeScoring()
    {
        var detector = new GoodOnlyAnomalyDetector();
        Assert.Throws<InvalidOperationException>(() => detector.Score(Uniform(32, 32, 100), 32, 32));
    }

    [Fact]
    public void FitRejectsEmptyTrainingSet()
    {
        var detector = new GoodOnlyAnomalyDetector();
        Assert.Throws<InvalidOperationException>(() => detector.Fit([]));
    }
}