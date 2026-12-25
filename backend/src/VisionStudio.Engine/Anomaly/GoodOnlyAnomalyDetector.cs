using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Engine.Anomaly;

public sealed record AnomalyDetectorOptions(
    int PatchSize = 8,
    int Stride = 8,
    int MaxMemoryDescriptors = 20000,
    double ThresholdFactor = 1.5d,
    bool NormalizeIllumination = false,
    bool SuppressPeriodicTexture = false);

/// <summary>正常样本建模摘要：显式记录样本数、亮度覆盖范围与纹理覆盖范围。</summary>
public sealed record NormalSampleSummary(
    int SampleCount,
    int FewShotUpdateCount,
    int PatchCount,
    double BrightnessMin,
    double BrightnessMax,
    double BrightnessMean,
    double BrightnessStd,
    double TextureMin,
    double TextureMax,
    double TextureMean);

/// <summary>光照变化基线模型：记录正常样本的全局亮度均值、标准差与动态范围。</summary>
public sealed record IlluminationBaseline(
    double MeanBrightness,
    double BrightnessStd,
    double MinImageMean,
    double MaxImageMean,
    double GainRange);

/// <summary>背景纹理基线模型：记录正常样本的梯度纹理强度、方向比与周期性抑制情况。</summary>
public sealed record BackgroundTextureBaseline(
    double MeanGradient,
    double MaxGradient,
    double HorizontalToVerticalRatio,
    bool IsPeriodic,
    int SuppressedFrequencyCount);

/// <summary>单张图像异常检测结果：整图异常分、逐像素热力图、越阈值 patch 数。</summary>
public sealed record AnomalyScoreResult(
    int Width,
    int Height,
    double Score,
    double Threshold,
    double[] Heatmap,
    int AnomalousPatchCount);

/// <summary>
/// 只用良品图建模的异常检测基线（PatchCore 风格）：
/// - Fit：把每张良品图切成 patch，提取轻量描述子（灰度均值/标准差/横向·纵向·总梯度），建立“正常 patch 记忆库”；
///   同时完成正常样本建模（样本数与亮度/纹理覆盖）、光照变化基线建模与背景周期纹理建模；
/// - AdaptFewShot：支持少样本增量自适应，在保留基础记忆库的同时融入少量新正常样本并重校准阈值；
/// - Score：对检测图进行可选的周期纹理抑制与光照归一化后，求每个 patch 到记忆库的最近邻距离，聚合为整图分数与热力图。
///
/// 说明：这里是 **CPU + 手工特征** 基线，接口与 PatchCore/EfficientAD/PaDiM/FastFlow 一致；
/// 深度学习版本只需把 <see cref="Describe"/> 换成 ONNX 主干特征输出（ResNet 等）即可对齐论文精度，
/// 无需改动训练/打分/热力图逻辑。无需 GPU，适合缺少不良样本的小型自动化产线先跑通。
/// </summary>
public sealed class GoodOnlyAnomalyDetector
{
    private readonly AnomalyDetectorOptions _options;
    private readonly List<float[]> _memory = new();
    private double _threshold;
    private float[]? _periodicSuppressionMask;
    private int _periodicWidth;
    private int _periodicHeight;

    public GoodOnlyAnomalyDetector(AnomalyDetectorOptions? options = null)
    {
        _options = options ?? new AnomalyDetectorOptions();
        if (_options.PatchSize < 2) throw new ArgumentOutOfRangeException(nameof(options), "PatchSize must be >= 2.");
        if (_options.Stride < 1) throw new ArgumentOutOfRangeException(nameof(options), "Stride must be >= 1.");
        if (_options.MaxMemoryDescriptors < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxMemoryDescriptors must be >= 1.");
    }

    public int MemoryDescriptorCount => _memory.Count;

    public int NormalSampleCount => NormalModelSummary?.SampleCount ?? 0;

    public double Threshold => _threshold;

    public bool IsFitted => _memory.Count > 0;

    public NormalSampleSummary? NormalModelSummary { get; private set; }

    public IlluminationBaseline? IlluminationModel { get; private set; }

    public BackgroundTextureBaseline? BackgroundTextureModel { get; private set; }

    /// <summary>用一组良品图（灰度 float[]，取值 0..255）建立正常 patch 记忆库并校准阈值。</summary>
    public void Fit(IReadOnlyList<(float[] Pixels, int Width, int Height)> goodImages)
    {
        ArgumentNullException.ThrowIfNull(goodImages);
        if (goodImages.Count == 0) throw new InvalidOperationException("At least one good image is required.");
        _memory.Clear();
        _periodicSuppressionMask = null;
        _periodicWidth = 0;
        _periodicHeight = 0;

        IlluminationModel = BuildIlluminationBaseline(goodImages);
        var (textureModel, periodicMask, pWidth, pHeight) = BuildTextureBaseline(goodImages, _options.SuppressPeriodicTexture);
        BackgroundTextureModel = textureModel;
        _periodicSuppressionMask = periodicMask;
        _periodicWidth = pWidth;
        _periodicHeight = pHeight;

        var preprocessed = new List<(float[] Pixels, int Width, int Height)>(goodImages.Count);
        foreach (var image in goodImages)
        {
            var processed = PreprocessPixels(image.Pixels, image.Width, image.Height);
            preprocessed.Add((processed, image.Width, image.Height));
            foreach (var (_, descriptor) in EnumeratePatches(processed, image.Width, image.Height))
                _memory.Add(descriptor);
        }

        if (_memory.Count == 0)
            throw new InvalidOperationException("No patches could be extracted; images may be smaller than the patch size.");

        ReduceMemoryIfNeeded();

        NormalModelSummary = ComputeSampleSummary(goodImages, preprocessed, sampleCount: goodImages.Count, fewShotUpdates: 0, _memory.Count);

        // 用良品自身打分（留一近似）得到一个“正常最大异常度”，作为阈值基线。
        var calibration = 0d;
        foreach (var image in preprocessed)
            calibration = Math.Max(calibration, ScoreInternal(image.Pixels, image.Width, image.Height, double.PositiveInfinity).Score);
        _threshold = Math.Max(0.05d, calibration * _options.ThresholdFactor);
    }

    /// <summary>
    /// 少样本异常检测自适应：在不清空基础记忆库的前提下，融入少量新良品样本（1..N 张），
    /// 更新正常样本覆盖摘要并重校准异常阈值。
    /// </summary>
    public void AdaptFewShot(
        IReadOnlyList<(float[] Pixels, int Width, int Height)> supportGoodImages,
        double? thresholdMarginFactor = null)
    {
        ArgumentNullException.ThrowIfNull(supportGoodImages);
        if (supportGoodImages.Count == 0)
            throw new InvalidOperationException("At least one support good image is required for few-shot adaptation.");

        if (!IsFitted)
        {
            Fit(supportGoodImages);
            return;
        }

        var margin = thresholdMarginFactor ?? _options.ThresholdFactor;
        if (!double.IsFinite(margin) || margin <= 0)
            throw new ArgumentOutOfRangeException(nameof(thresholdMarginFactor), "thresholdMarginFactor must be positive.");

        var supportDescriptors = new List<float[]>();
        var preprocessedSupport = new List<(float[] Pixels, int Width, int Height)>(supportGoodImages.Count);
        foreach (var image in supportGoodImages)
        {
            var processed = PreprocessPixels(image.Pixels, image.Width, image.Height);
            preprocessedSupport.Add((processed, image.Width, image.Height));
            foreach (var (_, descriptor) in EnumeratePatches(processed, image.Width, image.Height))
                supportDescriptors.Add(descriptor);
        }

        if (supportDescriptors.Count == 0)
            throw new InvalidOperationException("No patches could be extracted from support images.");

        _memory.AddRange(supportDescriptors);
        ReduceMemoryIfNeeded();

        var prev = NormalModelSummary!;
        var supportSummary = ComputeSampleSummary(
            supportGoodImages, preprocessedSupport,
            sampleCount: prev.SampleCount + supportGoodImages.Count,
            fewShotUpdates: prev.FewShotUpdateCount + supportGoodImages.Count,
            patchCount: _memory.Count);

        var totalSamples = prev.SampleCount + supportGoodImages.Count;
        var wPrev = prev.SampleCount / (double)totalSamples;
        var wNew = supportGoodImages.Count / (double)totalSamples;
        NormalModelSummary = new NormalSampleSummary(
            SampleCount: totalSamples,
            FewShotUpdateCount: prev.FewShotUpdateCount + supportGoodImages.Count,
            PatchCount: _memory.Count,
            BrightnessMin: Math.Min(prev.BrightnessMin, supportSummary.BrightnessMin),
            BrightnessMax: Math.Max(prev.BrightnessMax, supportSummary.BrightnessMax),
            BrightnessMean: Math.Round(prev.BrightnessMean * wPrev + supportSummary.BrightnessMean * wNew, 4),
            BrightnessStd: Math.Round(prev.BrightnessStd * wPrev + supportSummary.BrightnessStd * wNew, 4),
            TextureMin: Math.Min(prev.TextureMin, supportSummary.TextureMin),
            TextureMax: Math.Max(prev.TextureMax, supportSummary.TextureMax),
            TextureMean: Math.Round(prev.TextureMean * wPrev + supportSummary.TextureMean * wNew, 6));

        var supportCalibration = 0d;
        foreach (var image in preprocessedSupport)
            supportCalibration = Math.Max(supportCalibration, ScoreInternal(image.Pixels, image.Width, image.Height, double.PositiveInfinity).Score);
        _threshold = Math.Max(_threshold, Math.Max(0.05d, supportCalibration * margin));
    }

    /// <summary>对一张检测图打分；阈值来自 Fit/AdaptFewShot 校准，可用 <paramref name="threshold"/> 覆盖。</summary>
    public AnomalyScoreResult Score(float[] pixels, int width, int height, double? threshold = null)
    {
        if (!IsFitted) throw new InvalidOperationException("Detector is not fitted; call Fit with good images first.");
        var processed = PreprocessPixels(pixels, width, height);
        return ScoreInternal(processed, width, height, threshold ?? _threshold);
    }

    private void ReduceMemoryIfNeeded()
    {
        if (_memory.Count <= _options.MaxMemoryDescriptors) return;
        var step = (int)Math.Ceiling(_memory.Count / (double)_options.MaxMemoryDescriptors);
        var reduced = new List<float[]>(_options.MaxMemoryDescriptors);
        for (var i = 0; i < _memory.Count; i += step) reduced.Add(_memory[i]);
        _memory.Clear();
        _memory.AddRange(reduced);
    }

    private float[] PreprocessPixels(float[] pixels, int width, int height)
    {
        var current = pixels;
        if (_options.SuppressPeriodicTexture)
        {
            var mask = (_periodicSuppressionMask is not null && _periodicWidth == width && _periodicHeight == height)
                ? _periodicSuppressionMask
                : DetectPeriodicMaskSingle(current, width, height);
            if (mask is not null)
                current = ApplyPeriodicSuppression(current, width, height, mask);
        }

        if (_options.NormalizeIllumination && IlluminationModel is not null)
            current = NormalizeImageIllumination(current, IlluminationModel);

        return current;
    }

    private static IlluminationBaseline BuildIlluminationBaseline(IReadOnlyList<(float[] Pixels, int Width, int Height)> images)
    {
        double totalSum = 0, totalSumSq = 0, withinStdSum = 0;
        long totalCount = 0;
        var minImgMean = double.PositiveInfinity;
        var maxImgMean = double.NegativeInfinity;

        foreach (var (pixels, _, _) in images)
        {
            double imgSum = 0, imgSumSq = 0;
            for (var i = 0; i < pixels.Length; i++)
            {
                var v = pixels[i];
                imgSum += v;
                imgSumSq += v * v;
                totalSum += v;
                totalSumSq += v * v;
            }
            var imgMean = pixels.Length > 0 ? imgSum / pixels.Length : 0d;
            var imgStd = pixels.Length > 0 ? Math.Sqrt(Math.Max(0d, imgSumSq / pixels.Length - imgMean * imgMean)) : 0d;
            withinStdSum += imgStd;
            if (imgMean < minImgMean) minImgMean = imgMean;
            if (imgMean > maxImgMean) maxImgMean = imgMean;
            totalCount += pixels.Length;
        }

        var mean = totalCount > 0 ? totalSum / totalCount : 0d;
        var avgWithinStd = images.Count > 0 ? withinStdSum / images.Count : 0d;
        var gainRange = minImgMean > 1e-3 ? maxImgMean / minImgMean : 1d;

        return new IlluminationBaseline(
            Math.Round(mean, 4),
            Math.Round(avgWithinStd, 4),
            Math.Round(minImgMean, 4),
            Math.Round(maxImgMean, 4),
            Math.Round(gainRange, 4));
    }

    private static float[] NormalizeImageIllumination(float[] pixels, IlluminationBaseline baseline)
    {
        if (pixels.Length == 0) return pixels;
        double sum = 0, sumSq = 0;
        for (var i = 0; i < pixels.Length; i++)
        {
            var v = pixels[i];
            sum += v;
            sumSq += v * v;
        }
        var imgMean = sum / pixels.Length;
        var imgStd = Math.Sqrt(Math.Max(0d, sumSq / pixels.Length - imgMean * imgMean));
        var normalized = new float[pixels.Length];

        if (imgStd < 1e-3 || baseline.BrightnessStd < 1e-3)
        {
            var shift = (float)(baseline.MeanBrightness - imgMean);
            for (var i = 0; i < pixels.Length; i++)
                normalized[i] = Math.Clamp(pixels[i] + shift, 0f, 255f);
            return normalized;
        }

        var gain = Math.Clamp(baseline.BrightnessStd / imgStd, 0.5d, 2.0d);
        for (var i = 0; i < pixels.Length; i++)
        {
            var val = (pixels[i] - imgMean) * gain + baseline.MeanBrightness;
            normalized[i] = (float)Math.Clamp(val, 0d, 255d);
        }
        return normalized;
    }

    private static (BackgroundTextureBaseline Baseline, float[]? Mask, int Width, int Height) BuildTextureBaseline(
        IReadOnlyList<(float[] Pixels, int Width, int Height)> images,
        bool buildMask)
    {
        double gxSum = 0, gySum = 0, gmagSum = 0, gmagMax = 0;
        long totalPixels = 0;

        foreach (var (pixels, w, h) in images)
        {
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var v = pixels[y * w + x];
                var right = pixels[y * w + Math.Min(w - 1, x + 1)];
                var down = pixels[Math.Min(h - 1, y + 1) * w + x];
                var dx = Math.Abs(right - v);
                var dy = Math.Abs(down - v);
                var mag = Math.Sqrt(dx * dx + dy * dy);
                gxSum += dx;
                gySum += dy;
                gmagSum += mag;
                if (mag > gmagMax) gmagMax = mag;
            }
            totalPixels += (long)w * h;
        }

        var meanGrad = totalPixels > 0 ? gmagSum / totalPixels / 255d : 0d;
        var maxGrad = gmagMax / 255d;
        var hvRatio = gySum > 1e-6 ? gxSum / gySum : (gxSum > 1e-6 ? 999d : 1d);

        float[]? mask = null;
        int mW = 0, mH = 0, suppressedCount = 0;
        var firstW = images[0].Width;
        var firstH = images[0].Height;
        var uniformSize = images.All(i => i.Width == firstW && i.Height == firstH) && firstW >= 4 && firstH >= 4;

        if (uniformSize)
        {
            var avgMag = new double[firstW * firstH];
            foreach (var (pixels, w, h) in images)
            {
                var mag = ComputeDftMagnitude(pixels, w, h);
                for (var i = 0; i < avgMag.Length; i++) avgMag[i] += mag[i];
            }
            for (var i = 0; i < avgMag.Length; i++) avgMag[i] /= images.Count;

            (mask, suppressedCount) = BuildPeriodicSuppressionMask(avgMag, firstW, firstH);
            mW = firstW;
            mH = firstH;
        }

        var isPeriodic = suppressedCount > 0;
        var baseline = new BackgroundTextureBaseline(
            Math.Round(meanGrad, 6),
            Math.Round(maxGrad, 6),
            Math.Round(hvRatio, 4),
            isPeriodic,
            buildMask ? suppressedCount : 0);

        return (baseline, buildMask ? mask : null, mW, mH);
    }

    private static float[] ComputeDftMagnitude(float[] pixels, int width, int height)
    {
        using var src = new Mat(height, width, MatType.CV_32FC1);
        Marshal.Copy(pixels, 0, src.Data, pixels.Length);
        using var dft = new Mat();
        Cv2.Dft(src, dft, DftFlags.ComplexOutput);
        Cv2.Split(dft, out var planes);
        try
        {
            using var mag = new Mat();
            Cv2.Magnitude(planes[0], planes[1], mag);
            var result = new float[width * height];
            Marshal.Copy(mag.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            planes[0].Dispose();
            planes[1].Dispose();
        }
    }

    private static (float[]? Mask, int SuppressedCount) BuildPeriodicSuppressionMask(double[] avgMag, int width, int height)
    {
        if (avgMag.Length <= 4) return (null, 0);
        double sum = 0, sumSq = 0;
        var n = avgMag.Length - 1;
        for (var i = 1; i < avgMag.Length; i++)
        {
            sum += avgMag[i];
            sumSq += avgMag[i] * avgMag[i];
        }
        var mean = sum / n;
        var std = Math.Sqrt(Math.Max(0d, sumSq / n - mean * mean));
        var cutoff = mean + Math.Max(std * 3.0, mean * 2.0);
        if (std < 1e-4) return (null, 0);

        var mask = new float[avgMag.Length];
        Array.Fill(mask, 1f);
        var suppressed = 0;
        for (var i = 1; i < avgMag.Length; i++)
        {
            if (avgMag[i] > cutoff)
            {
                mask[i] = 0f;
                suppressed++;
            }
        }
        return suppressed > 0 ? (mask, suppressed) : (null, 0);
    }

    private static float[]? DetectPeriodicMaskSingle(float[] pixels, int width, int height)
    {
        if (width < 4 || height < 4) return null;
        var mag = ComputeDftMagnitude(pixels, width, height);
        var avg = new double[mag.Length];
        for (var i = 0; i < mag.Length; i++) avg[i] = mag[i];
        var (mask, _) = BuildPeriodicSuppressionMask(avg, width, height);
        return mask;
    }

    private static float[] ApplyPeriodicSuppression(float[] pixels, int width, int height, float[] mask)
    {
        using var src = new Mat(height, width, MatType.CV_32FC1);
        Marshal.Copy(pixels, 0, src.Data, pixels.Length);
        using var dft = new Mat();
        Cv2.Dft(src, dft, DftFlags.ComplexOutput);
        Cv2.Split(dft, out var planes);
        try
        {
            using var maskMat = new Mat(height, width, MatType.CV_32FC1);
            Marshal.Copy(mask, 0, maskMat.Data, mask.Length);
            Cv2.Multiply(planes[0], maskMat, planes[0]);
            Cv2.Multiply(planes[1], maskMat, planes[1]);
            Cv2.Merge(planes, dft);
            using var inv = new Mat();
            Cv2.Idft(dft, inv, DftFlags.Inverse | DftFlags.RealOutput | DftFlags.Scale);
            var output = new float[pixels.Length];
            Marshal.Copy(inv.Data, output, 0, output.Length);
            for (var i = 0; i < output.Length; i++)
                output[i] = Math.Clamp(output[i], 0f, 255f);
            return output;
        }
        finally
        {
            planes[0].Dispose();
            planes[1].Dispose();
        }
    }

    private NormalSampleSummary ComputeSampleSummary(
        IReadOnlyList<(float[] Pixels, int Width, int Height)> rawImages,
        IReadOnlyList<(float[] Pixels, int Width, int Height)> processedImages,
        int sampleCount,
        int fewShotUpdates,
        int patchCount)
    {
        double bMin = double.PositiveInfinity, bMax = double.NegativeInfinity, bSum = 0, bSumSq = 0;
        long bCount = 0;
        foreach (var (pixels, _, _) in rawImages)
        {
            for (var i = 0; i < pixels.Length; i++)
            {
                var v = pixels[i];
                if (v < bMin) bMin = v;
                if (v > bMax) bMax = v;
                bSum += v;
                bSumSq += v * v;
            }
            bCount += pixels.Length;
        }

        var bMean = bCount > 0 ? bSum / bCount : 0d;
        var bStd = bCount > 0 ? Math.Sqrt(Math.Max(0d, bSumSq / bCount - bMean * bMean)) : 0d;

        double tMin = double.PositiveInfinity, tMax = double.NegativeInfinity, tSum = 0;
        var tCount = 0;
        foreach (var (pixels, w, h) in processedImages)
        {
            foreach (var (_, desc) in EnumeratePatches(pixels, w, h))
            {
                var gmag = (double)desc[4];
                if (gmag < tMin) tMin = gmag;
                if (gmag > tMax) tMax = gmag;
                tSum += gmag;
                tCount++;
            }
        }
        if (tCount == 0) { tMin = 0; tMax = 0; }

        return new NormalSampleSummary(
            SampleCount: sampleCount,
            FewShotUpdateCount: fewShotUpdates,
            PatchCount: patchCount,
            BrightnessMin: Math.Round(bMin, 4),
            BrightnessMax: Math.Round(bMax, 4),
            BrightnessMean: Math.Round(bMean, 4),
            BrightnessStd: Math.Round(bStd, 4),
            TextureMin: Math.Round(tMin, 6),
            TextureMax: Math.Round(tMax, 6),
            TextureMean: Math.Round(tCount > 0 ? tSum / tCount : 0d, 6));
    }

    private AnomalyScoreResult ScoreInternal(float[] pixels, int width, int height, double threshold)
    {
        var heatmap = new double[width * height];
        var maxScore = 0d;
        var anomalyPatches = 0;
        foreach (var (rect, descriptor) in EnumeratePatches(pixels, width, height))
        {
            var distance = NearestDistance(descriptor);
            if (distance > threshold) anomalyPatches++;
            if (distance > maxScore) maxScore = distance;
            for (var y = rect.Y; y < rect.Y + rect.Patch; y++)
            for (var x = rect.X; x < rect.X + rect.Patch; x++)
            {
                var index = y * width + x;
                if (distance > heatmap[index]) heatmap[index] = distance;
            }
        }
        return new AnomalyScoreResult(width, height, Math.Round(maxScore, 6), Math.Round(threshold, 6), heatmap, anomalyPatches);
    }

    private double NearestDistance(float[] descriptor)
    {
        var best = double.PositiveInfinity;
        foreach (var candidate in _memory)
        {
            double sum = 0;
            for (var i = 0; i < descriptor.Length; i++)
            {
                var diff = descriptor[i] - candidate[i];
                sum += diff * diff;
            }
            if (sum < best) best = sum;
            if (best <= 0) return 0;
        }
        return Math.Sqrt(best);
    }

    private IEnumerable<(PatchRect Rect, float[] Descriptor)> EnumeratePatches(float[] pixels, int width, int height)
    {
        var patch = _options.PatchSize;
        var stride = _options.Stride;
        if (width < patch || height < patch) yield break;
        for (var y = 0; y + patch <= height; y += stride)
        for (var x = 0; x + patch <= width; x += stride)
            yield return (new PatchRect(x, y, patch), Describe(pixels, width, height, x, y, patch));
    }

    /// <summary>轻量 patch 描述子：均值、标准差、横向/纵向/总梯度（均归一化到 0..1 量级）。</summary>
    private static float[] Describe(float[] pixels, int width, int height, int originX, int originY, int patch)
    {
        double sum = 0, sumSq = 0, gx = 0, gy = 0, gmag = 0;
        for (var dy = 0; dy < patch; dy++)
        for (var dx = 0; dx < patch; dx++)
        {
            var x = originX + dx;
            var y = originY + dy;
            var value = pixels[y * width + x];
            sum += value;
            sumSq += value * value;
            var right = pixels[y * width + Math.Min(width - 1, x + 1)];
            var down = pixels[Math.Min(height - 1, y + 1) * width + x];
            var ddx = Math.Abs(right - value);
            var ddy = Math.Abs(down - value);
            gx += ddx;
            gy += ddy;
            gmag += Math.Sqrt(ddx * ddx + ddy * ddy);
        }
        var count = patch * patch;
        var mean = sum / count;
        var variance = Math.Max(0, sumSq / count - mean * mean);
        var std = Math.Sqrt(variance);
        return
        [
            (float)(mean / 255d),
            (float)(std / 255d),
            (float)(gx / count / 255d),
            (float)(gy / count / 255d),
            (float)(gmag / count / 255d)
        ];
    }

    private readonly record struct PatchRect(int X, int Y, int Patch);
}