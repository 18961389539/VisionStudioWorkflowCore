using OpenCvSharp;

namespace VisionStudio.Engine.Optical;

public sealed record OpticalRoi(int X, int Y, int Width, int Height);

public sealed record OpticalImageMetrics(
    double MeanGray,
    double P02Gray,
    double P98Gray,
    double EffectiveGrayRange,
    double DynamicRangeUtilization,
    double NoiseSigma,
    double SaturationRatio,
    double GlareRatio,
    double EdgeSnr,
    double Sharpness,
    double DefectContrast,
    double CycleTimeMs);

public sealed record OpticalObjectiveWeights(
    double DefectRecallWeight = 0.35,
    double FalsePositivePenaltyWeight = 0.25,
    double SaturationPenaltyWeight = 0.15,
    double EdgeSnrWeight = 0.15,
    double CycleTimePenaltyWeight = 0.10,
    double MaxCycleTimeMs = 500.0,
    double TargetGrayMin = 60.0,
    double TargetGrayMax = 195.0,
    double MaxSaturationRatio = 0.03);

public sealed record OpticalDefectObservation(
    double DefectRecall,
    double FalsePositiveRate,
    bool UsedProxyMetrics);

public sealed record OpticalEvaluationResult(
    OpticalImageMetrics Metrics,
    double DefectRecall,
    double FalsePositiveRate,
    bool UsedProxyMetrics,
    double CompositeScore,
    bool PassesConstraints,
    string Summary);

/// <summary>
/// 光学图像质量与综合评价引擎：
/// - 量化有效灰度范围、噪声、缺陷对比度、饱和比例、高光反光比例、边缘信噪比、清晰度与节拍；
/// - 评价函数同时考虑缺陷检出率、误检率、饱和比例、边缘信噪比与检测节拍；
/// - 未绑定标注样本/缺陷工作流时，自动降级为目标区域对比度/SNR 代理指标。
/// </summary>
public static class OpticalMetricsEvaluator
{
    public static OpticalImageMetrics EvaluateImage(
        Mat image,
        double cycleTimeMs,
        OpticalRoi? targetRoi = null,
        OpticalRoi? backgroundRoi = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Empty())
            throw new ArgumentException("Input image is empty.", nameof(image));

        using var grayOwned = image.Channels() == 1 ? null : new Mat();
        var gray = image.Channels() == 1 ? image : grayOwned!;
        if (grayOwned is not null)
            Cv2.CvtColor(image, grayOwned, ColorConversionCodes.BGR2GRAY);

        using var evalGray = CropOrFull(gray, targetRoi);
        var totalPixels = Math.Max(1, evalGray.Rows * evalGray.Cols);

        using var hist = new Mat();
        using var noMask = new Mat();
        Cv2.CalcHist([evalGray], [0], noMask, hist, 1, [256], [new Rangef(0, 256)]);

        long saturated = 0;
        long glare = 0;
        double sum = 0;
        long cum = 0;
        double p02 = 0, p98 = 255;
        bool p02Set = false, p98Set = false;
        var p02Target = totalPixels * 0.02;
        var p98Target = totalPixels * 0.98;

        for (int b = 0; b < 256; b++)
        {
            var count = (long)Math.Round(hist.At<float>(b));
            sum += b * count;
            cum += count;
            if (!p02Set && cum >= p02Target) { p02 = b; p02Set = true; }
            if (!p98Set && cum >= p98Target) { p98 = b; p98Set = true; }
            if (b <= 2 || b >= 253) saturated += count;
            if (b >= 245) glare += count;
        }

        var meanGray = sum / totalPixels;
        var effectiveRange = Math.Max(0.0, p98 - p02);
        var dynamicRangeUtil = Math.Clamp(effectiveRange / 255.0, 0.0, 1.0);
        var saturationRatio = Math.Clamp((double)saturated / totalPixels, 0.0, 1.0);
        var glareRatio = Math.Clamp((double)glare / totalPixels, 0.0, 1.0);

        using var lap = new Mat();
        Cv2.Laplacian(evalGray, lap, MatType.CV_64F, ksize: 3);
        Cv2.MeanStdDev(lap, out _, out var lapStd);
        var noiseSigma = Math.Max(0.1, lapStd.Val0 / Math.Sqrt(20.0));
        var sharpness = lapStd.Val0 * lapStd.Val0;

        using var gx = new Mat();
        using var gy = new Mat();
        using var grad = new Mat();
        Cv2.Sobel(evalGray, gx, MatType.CV_64F, 1, 0, 3);
        Cv2.Sobel(evalGray, gy, MatType.CV_64F, 0, 1, 3);
        Cv2.Magnitude(gx, gy, grad);
        Cv2.MeanStdDev(grad, out var gradMean, out var gradStd);
        var edgeSignal = gradMean.Val0 + gradStd.Val0;
        var edgeSnr = edgeSignal / Math.Max(noiseSigma, 0.5);

        double defectContrast;
        if (targetRoi is not null && backgroundRoi is not null)
        {
            using var fg = CropOrFull(gray, targetRoi);
            using var bg = CropOrFull(gray, backgroundRoi);
            var fgMean = Cv2.Mean(fg).Val0;
            var bgMean = Cv2.Mean(bg).Val0;
            defectContrast = Math.Abs(fgMean - bgMean) / Math.Max(fgMean + bgMean, 1.0);
        }
        else
        {
            defectContrast = Math.Clamp(effectiveRange / Math.Max(p98 + p02, 1.0), 0.0, 1.0);
        }

        return new OpticalImageMetrics(
            MeanGray: Math.Round(meanGray, 3),
            P02Gray: p02,
            P98Gray: p98,
            EffectiveGrayRange: Math.Round(effectiveRange, 3),
            DynamicRangeUtilization: Math.Round(dynamicRangeUtil, 4),
            NoiseSigma: Math.Round(noiseSigma, 4),
            SaturationRatio: Math.Round(saturationRatio, 5),
            GlareRatio: Math.Round(glareRatio, 5),
            EdgeSnr: Math.Round(edgeSnr, 3),
            Sharpness: Math.Round(sharpness, 2),
            DefectContrast: Math.Round(defectContrast, 4),
            CycleTimeMs: Math.Round(Math.Max(0.0, cycleTimeMs), 2));
    }

    public static Mat MergeMultiExposureHdr(IReadOnlyList<Mat> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
            throw new ArgumentException("At least one frame is required for HDR merge.", nameof(frames));
        if (frames.Count == 1)
            return frames[0].Clone();

        using var mertens = MergeMertens.Create();
        using var hdrFloat = new Mat();
        mertens.Process(frames, hdrFloat);
        var output = new Mat();
        hdrFloat.ConvertTo(output, MatType.CV_8U, 255.0);
        return output;
    }

    private static Mat CropOrFull(Mat gray, OpticalRoi? roi)
    {
        if (roi is null || roi.Width <= 0 || roi.Height <= 0)
            return gray.Clone();

        var x = Math.Clamp(roi.X, 0, Math.Max(0, gray.Cols - 1));
        var y = Math.Clamp(roi.Y, 0, Math.Max(0, gray.Rows - 1));
        var w = Math.Clamp(roi.Width, 1, gray.Cols - x);
        var h = Math.Clamp(roi.Height, 1, gray.Rows - y);
        return new Mat(gray, new Rect(x, y, w, h)).Clone();
    }
}

public static class OpticalObjectiveScorer
{
    public static OpticalEvaluationResult Score(
        OpticalImageMetrics metrics,
        OpticalObjectiveWeights? weights = null,
        OpticalDefectObservation? defectObservation = null)
    {
        var w = weights ?? new OpticalObjectiveWeights();

        double recall;
        double fpr;
        bool usedProxy;
        if (defectObservation is not null)
        {
            recall = Math.Clamp(defectObservation.DefectRecall, 0.0, 1.0);
            fpr = Math.Clamp(defectObservation.FalsePositiveRate, 0.0, 1.0);
            usedProxy = defectObservation.UsedProxyMetrics;
        }
        else
        {
            usedProxy = true;
            var contrastTerm = Math.Clamp(metrics.DefectContrast / 0.35, 0.0, 1.0);
            var snrTerm = Math.Clamp(metrics.EdgeSnr / 15.0, 0.0, 1.0);
            var grayOk = metrics.MeanGray >= w.TargetGrayMin && metrics.MeanGray <= w.TargetGrayMax
                ? 1.0
                : Math.Max(0.2, 1.0 - Math.Min(Math.Abs(metrics.MeanGray - w.TargetGrayMin), Math.Abs(metrics.MeanGray - w.TargetGrayMax)) / 128.0);
            recall = Math.Clamp(0.5 * contrastTerm + 0.3 * snrTerm + 0.2 * grayOk, 0.0, 1.0);
            fpr = Math.Clamp(metrics.GlareRatio * 2.5 + Math.Max(0.0, (metrics.NoiseSigma - 4.0) / 30.0), 0.0, 1.0);
        }

        var normalizedSnr = Math.Clamp(metrics.EdgeSnr / 20.0, 0.0, 1.0);
        var satPenalty = Math.Clamp(metrics.SaturationRatio / Math.Max(0.001, w.MaxSaturationRatio), 0.0, 2.0) * 0.5;
        var cyclePenalty = Math.Clamp(metrics.CycleTimeMs / Math.Max(1.0, w.MaxCycleTimeMs), 0.0, 2.0) * 0.5;

        var totalWeight = Math.Max(1e-6,
            w.DefectRecallWeight + w.FalsePositivePenaltyWeight + w.SaturationPenaltyWeight + w.EdgeSnrWeight + w.CycleTimePenaltyWeight);

        var rawScore =
            (w.DefectRecallWeight * recall)
            + (w.FalsePositivePenaltyWeight * (1.0 - fpr))
            + (w.SaturationPenaltyWeight * (1.0 - satPenalty))
            + (w.EdgeSnrWeight * normalizedSnr)
            + (w.CycleTimePenaltyWeight * (1.0 - cyclePenalty));

        var composite = Math.Clamp(rawScore / totalWeight, 0.0, 1.0);
        var passes = metrics.SaturationRatio <= w.MaxSaturationRatio
            && metrics.CycleTimeMs <= w.MaxCycleTimeMs
            && metrics.MeanGray >= w.TargetGrayMin * 0.75
            && metrics.MeanGray <= Math.Min(250.0, w.TargetGrayMax * 1.15);

        var summary = $"score={composite:F3}, recall={recall:P1}, fpr={fpr:P1}, sat={metrics.SaturationRatio:P2}, snr={metrics.EdgeSnr:F1}, takt={metrics.CycleTimeMs:F0}ms"
            + (usedProxy ? " (proxy)" : string.Empty);

        return new OpticalEvaluationResult(
            Metrics: metrics,
            DefectRecall: Math.Round(recall, 4),
            FalsePositiveRate: Math.Round(fpr, 4),
            UsedProxyMetrics: usedProxy,
            CompositeScore: Math.Round(composite, 4),
            PassesConstraints: passes,
            Summary: summary);
    }
}
