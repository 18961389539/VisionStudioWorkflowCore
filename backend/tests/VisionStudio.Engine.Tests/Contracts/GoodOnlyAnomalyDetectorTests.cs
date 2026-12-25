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

    [Fact]
    public void NormalSampleModeling_RecordsSampleCountBrightnessAndTextureCoverage()
    {
        var detector = new GoodOnlyAnomalyDetector(new AnomalyDetectorOptions(PatchSize: 8, Stride: 8));
        detector.Fit(
        [
            (Uniform(32, 32, 80), 32, 32),
            (Uniform(32, 32, 120), 32, 32)
        ]);

        Assert.Equal(2, detector.NormalSampleCount);
        var summary = detector.NormalModelSummary;
        Assert.NotNull(summary);
        Assert.Equal(2, summary!.SampleCount);
        Assert.Equal(0, summary.FewShotUpdateCount);
        Assert.True(summary.PatchCount > 0);
        Assert.Equal(80d, summary.BrightnessMin, 3);
        Assert.Equal(120d, summary.BrightnessMax, 3);
        Assert.Equal(100d, summary.BrightnessMean, 3);
        Assert.True(summary.BrightnessStd > 0);
        Assert.NotNull(detector.IlluminationModel);
        Assert.NotNull(detector.BackgroundTextureModel);
    }

    [Fact]
    public void FewShotAdaptation_UpdatesModelWithSupportGoodImages()
    {
        var detector = new GoodOnlyAnomalyDetector(new AnomalyDetectorOptions(PatchSize: 8, Stride: 8));
        detector.Fit([(Uniform(32, 32, 100), 32, 32)]);

        // Before adaptation, a 145-intensity image looks anomalous.
        var before = detector.Score(Uniform(32, 32, 145), 32, 32);
        Assert.True(before.AnomalousPatchCount > 0);

        // Few-shot adaptation with 1 support good image at 145.
        detector.AdaptFewShot([(Uniform(32, 32, 145), 32, 32)]);

        Assert.Equal(2, detector.NormalSampleCount);
        Assert.Equal(1, detector.NormalModelSummary!.FewShotUpdateCount);
        Assert.Equal(145d, detector.NormalModelSummary.BrightnessMax, 3);

        var afterGood = detector.Score(Uniform(32, 32, 145), 32, 32);
        var afterDefect = detector.Score(WithBlock(32, 32, 145, 240, 8, 8, 12), 32, 32);
        Assert.Equal(0, afterGood.AnomalousPatchCount);
        Assert.True(afterDefect.Score > afterGood.Score);
        Assert.True(afterDefect.AnomalousPatchCount > 0);
    }

    [Fact]
    public void IlluminationNormalization_SuppressesGlobalBrightnessShiftWhilePreservingLocalDefect()
    {
        var detector = new GoodOnlyAnomalyDetector(new AnomalyDetectorOptions(
            PatchSize: 8, Stride: 8, NormalizeIllumination: true));
        detector.Fit(
        [
            (Uniform(32, 32, 100), 32, 32),
            (Uniform(32, 32, 105), 32, 32)
        ]);

        var shiftedGood = detector.Score(Uniform(32, 32, 175), 32, 32);
        var shiftedDefect = detector.Score(WithBlock(32, 32, 175, 250, 8, 8, 12), 32, 32);

        Assert.Equal(0, shiftedGood.AnomalousPatchCount);
        Assert.True(shiftedGood.Score < 0.02, $"shiftedGood={shiftedGood.Score}");
        Assert.True(shiftedDefect.AnomalousPatchCount > 0);
        Assert.True(shiftedDefect.Score > shiftedGood.Score * 2);
    }

    [Fact]
    public void BackgroundPeriodicTextureSuppression_SuppressesPeriodicStripesAndDetectsDefect()
    {
        static float[] PeriodicStripes(int width, int height, double phaseShift = 0)
        {
            var pixels = new float[width * height];
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                pixels[y * width + x] = (float)(120 + 40 * Math.Sin(2 * Math.PI * x / 8.0 + phaseShift));
            return pixels;
        }

        var detector = new GoodOnlyAnomalyDetector(new AnomalyDetectorOptions(
            PatchSize: 8, Stride: 8, SuppressPeriodicTexture: true));
        detector.Fit(
        [
            (PeriodicStripes(32, 32, 0.0), 32, 32),
            (PeriodicStripes(32, 32, 0.2), 32, 32)
        ]);

        Assert.NotNull(detector.BackgroundTextureModel);
        Assert.True(detector.BackgroundTextureModel!.IsPeriodic);
        Assert.True(detector.BackgroundTextureModel.SuppressedFrequencyCount > 0);

        var shiftedPeriodicGood = detector.Score(PeriodicStripes(32, 32, 1.5), 32, 32);
        var defectOnStripes = PeriodicStripes(32, 32, 1.5);
        for (var y = 8; y < 20; y++)
        for (var x = 8; x < 20; x++)
            defectOnStripes[y * 32 + x] = 245f;
        var defectResult = detector.Score(defectOnStripes, 32, 32);

        Assert.True(defectResult.Score > shiftedPeriodicGood.Score,
            $"defect={defectResult.Score}, good={shiftedPeriodicGood.Score}");
        Assert.True(defectResult.AnomalousPatchCount > shiftedPeriodicGood.AnomalousPatchCount);
    }
}