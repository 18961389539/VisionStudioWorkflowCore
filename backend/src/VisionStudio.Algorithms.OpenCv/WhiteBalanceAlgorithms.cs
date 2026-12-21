using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal sealed record WhiteBalanceOptions(
    string Mode,
    double Percentile,
    bool PreserveBrightness,
    double[] RequestedGains,
    string RoiMode,
    double DarkThreshold,
    double SaturationThreshold,
    long MinValidPixels,
    double MinValidRatio,
    double MaxGain);

/// <summary>校正前后的通道样本饱和统计（0=暗部压黑，255=高光削顶，分母为通道样本总数）。</summary>
internal readonly record struct WhiteBalanceClipping(
    long TotalSamples,
    long LowBefore,
    long HighBefore,
    long LowAfter,
    long HighAfter,
    long NewlyHigh,
    long NewlyLow)
{
    public double LowRatioBefore => TotalSamples == 0 ? 0 : (double)LowBefore / TotalSamples;
    public double HighRatioBefore => TotalSamples == 0 ? 0 : (double)HighBefore / TotalSamples;
    public double LowRatioAfter => TotalSamples == 0 ? 0 : (double)LowAfter / TotalSamples;
    public double HighRatioAfter => TotalSamples == 0 ? 0 : (double)HighAfter / TotalSamples;
    public double HighAddedRatio => TotalSamples == 0 ? 0 : (double)NewlyHigh / TotalSamples;
}

internal sealed record WhiteBalanceResult(
    Mat Image,
    double[] Means,
    double[]? ReferenceMeans,
    double[] InputGains,
    double[] AppliedGains,
    int ClampCount,
    long SamplePixels,
    long ValidSamplePixels,
    long ExcludedDarkPixels,
    long ExcludedSaturatedPixels,
    string[] QualityViolations,
    WhiteBalanceClipping Clipping)
{
    public double ValidSampleRatio => SamplePixels == 0 ? 0 : (double)ValidSamplePixels / SamplePixels;
}

/// <summary>
/// 白平衡增益估计与施加。
///
/// 2026-12-17 现场操作整改：
/// - 自动估计（grayWorld/whitePatch）从**同一批**有效参考像素求三通道增益：过暗（最亮通道 &lt;= darkThreshold）
///   与已饱和（任一通道 &gt;= saturationThreshold）像素先排除，白块模式按亮度分位选同一组参考像素后取三通道均值，
///   不再逐通道独立取分位（否则三个通道的亮值可能来自不同物体）。
/// - 手动/锁定增益原样施加：preserveBrightness 只作用于自动估计，避免“预览增益 × 二次缩放”导致锁不住。
/// - 采样范围（ROI 或整图）与施加范围（只估算 / 仅 ROI / 整图）解耦，覆盖「灰卡取样 → 整图校正」流程。
/// - 返回校正前后分别统计的高/低饱和比例与新增高光饱和量，不再把黑背景混进过曝比例。
/// </summary>
internal static class WhiteBalanceAlgorithms
{
    private const double MinimumGain = .01;
    private const double MaximumGain = 20;
    private static readonly string[] ChannelNames = ["B", "G", "R"];

    internal static WhiteBalanceResult Run(Mat source, Mat? mask, WhiteBalanceOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hasMask = mask is not null && !mask.Empty();
        var pixels = (long)source.Rows * source.Cols;
        var samplePixels = PreprocessGapMath.MaskedCount(mask, pixels);
        var autoEstimate = options.Mode is "grayworld" or "graycard" or "whitepatch";
        var means = new double[3];
        double[]? referenceMeans = null;
        var inputGains = new double[3];
        var appliedGains = new double[3];
        var violations = new List<string>();
        long validPixels = 0, darkPixels = 0, saturatedPixels = 0;
        var clampCount = 0;
        Mat? output = null;
        Mat? merged = null;

        Cv2.Split(source, out var channels);
        try
        {
            if (autoEstimate)
            {
                (validPixels, darkPixels, saturatedPixels, means, referenceMeans, inputGains) =
                    Estimate(channels, mask, pixels, samplePixels, options, violations, cancellationToken);
                if (validPixels == 0)
                    throw new InvalidOperationException(
                        $"image.whiteBalance found no valid reference pixels ({samplePixels} sampled, {darkPixels} too dark at <= {options.DarkThreshold}, " +
                        $"{saturatedPixels} saturated at >= {options.SaturationThreshold:0.###}); widen the ROI or adjust darkThreshold/saturationThreshold.");
            }
            else
            {
                for (var i = 0; i < 3; i++) means[i] = PreprocessGapMath.MeanOf(channels[i], mask);
                Array.Copy(options.RequestedGains, inputGains, 3);
                for (var i = 0; i < 3; i++)
                    if (!double.IsFinite(inputGains[i]) || inputGains[i] <= 0)
                        throw new InvalidOperationException($"image.whiteBalance computed an invalid gain for channel {i}.");
            }

            var preserveApplied = autoEstimate && options.PreserveBrightness;
            var preserveK = 1d;
            if (preserveApplied)
            {
                var meanAll = (means[0] + means[1] + means[2]) / 3;
                var adjusted = (means[0] * inputGains[0] + means[1] * inputGains[1] + means[2] * inputGains[2]) / 3;
                if (adjusted > 1e-9) preserveK = meanAll / adjusted;
            }
            for (var i = 0; i < 3; i++)
            {
                var scaled = inputGains[i] * preserveK;
                appliedGains[i] = Math.Clamp(scaled, MinimumGain, MaximumGain);
                if (appliedGains[i] != scaled) clampCount++;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (options.RoiMode == "estimateonly")
            {
                // 只估算，不改图：仍然返回一份独立拷贝，调用方可以安全释放。
                output = source.Clone();
            }
            else
            {
                for (var i = 0; i < 3; i++)
                {
                    using var scaled = new Mat();
                    channels[i].ConvertTo(scaled, MatType.CV_8U, appliedGains[i], 0);
                    scaled.CopyTo(channels[i]);
                }
                var applyMask = options.RoiMode == "estimateandapply" && hasMask ? mask : null;
                merged = new Mat();
                Cv2.Merge(channels, merged);
                output = PreprocessGapMath.Composite(merged, source, applyMask);
                merged = null;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var clipping = CompareClipping(source, output);
            return new WhiteBalanceResult(output, means, referenceMeans, inputGains, appliedGains, clampCount,
                samplePixels, validPixels, darkPixels, saturatedPixels, violations.ToArray(), clipping);
        }
        catch
        {
            output?.Dispose();
            throw;
        }
        finally
        {
            merged?.Dispose();
            foreach (var channel in channels) channel.Dispose();
        }
    }

    private static (long Valid, long Dark, long Saturated, double[] Means, double[]? ReferenceMeans, double[] Gains) Estimate(
        Mat[] channels, Mat? mask, long pixelCount, long samplePixels, WhiteBalanceOptions options,
        List<string> violations, CancellationToken cancellationToken)
    {
        var b = Bytes(channels[0], out var cloneB);
        var g = Bytes(channels[1], out var cloneG);
        var r = Bytes(channels[2], out var cloneR);
        Mat? maskClone = null;
        var maskBytes = mask is not null && !mask.Empty() ? Bytes(mask, out maskClone) : null;
        try
        {
            long valid = 0, dark = 0, saturated = 0;
            double sumB = 0, sumG = 0, sumR = 0;
            var histogram = options.Mode == "whitepatch" ? new long[256] : null;
            for (long i = 0; i < pixelCount; i++)
            {
                if (maskBytes is not null && maskBytes[i] == 0) continue;
                var cb = b[i]; var cg = g[i]; var cr = r[i];
                var brightest = Math.Max(cb, Math.Max(cg, cr));
                if (brightest <= options.DarkThreshold) { dark++; continue; }
                if (cb >= options.SaturationThreshold || cg >= options.SaturationThreshold || cr >= options.SaturationThreshold) { saturated++; continue; }
                valid++;
                sumB += cb; sumG += cg; sumR += cr;
                if (histogram is not null) histogram[brightest]++;
            }
            cancellationToken.ThrowIfCancellationRequested();

            var means = new double[3];
            var gains = new double[3];
            if (valid == 0) return (0, dark, saturated, means, null, gains);
            means[0] = sumB / valid; means[1] = sumG / valid; means[2] = sumR / valid;

            double[]? referenceMeans = null;
            if (options.Mode == "whitepatch")
            {
                // 白块：按像素亮度分位选出一组参考像素，再用**同一组像素**的三通道均值求增益。
                var threshold = PreprocessGapMath.Percentile(histogram!, valid, options.Percentile);
                double refB = 0, refG = 0, refR = 0;
                long refCount = 0;
                for (long i = 0; i < pixelCount; i++)
                {
                    if (maskBytes is not null && maskBytes[i] == 0) continue;
                    var cb = b[i]; var cg = g[i]; var cr = r[i];
                    var brightest = Math.Max(cb, Math.Max(cg, cr));
                    if (brightest <= options.DarkThreshold) continue;
                    if (cb >= options.SaturationThreshold || cg >= options.SaturationThreshold || cr >= options.SaturationThreshold) continue;
                    if (brightest < threshold) continue;
                    refCount++;
                    refB += cb; refG += cg; refR += cr;
                }
                referenceMeans = refCount > 0 ? [refB / refCount, refG / refCount, refR / refCount] : [means[0], means[1], means[2]];
                var reference = referenceMeans.Max();
                for (var i = 0; i < 3; i++) gains[i] = reference / Math.Max(1, referenceMeans[i]);
            }
            else
            {
                var meanAll = (means[0] + means[1] + means[2]) / 3;
                for (var i = 0; i < 3; i++) gains[i] = meanAll / Math.Max(1, means[i]);
            }

            var ratio = samplePixels == 0 ? 0 : (double)valid / samplePixels;
            if (options.MinValidRatio > 0 && ratio < options.MinValidRatio)
                violations.Add($"validSampleRatio {ratio:0.####} < minValidRatio {options.MinValidRatio:0.####}");
            if (valid < options.MinValidPixels)
                violations.Add($"validSamplePixels {valid} < minValidPixels {options.MinValidPixels}");
            var referenceChecked = referenceMeans ?? means;
            for (var i = 0; i < 3; i++)
                if (referenceChecked[i] <= 0) violations.Add($"channel {ChannelNames[i]} reference mean is 0");
            if (options.MaxGain > 0)
            {
                var lower = 1 / options.MaxGain;
                for (var i = 0; i < 3; i++)
                    if (gains[i] > options.MaxGain || gains[i] < lower)
                        violations.Add($"required gain {ChannelNames[i]} {gains[i]:0.###} is outside [{lower:0.###}, {options.MaxGain:0.###}]");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (valid, dark, saturated, means, referenceMeans, gains);
        }
        finally
        {
            cloneB?.Dispose(); cloneG?.Dispose(); cloneR?.Dispose(); maskClone?.Dispose();
        }
    }

    private static byte[] Bytes(Mat mat, out Mat? clone)
    {
        clone = mat.IsContinuous() ? null : mat.Clone();
        (clone ?? mat).GetArray(out byte[] values);
        return values;
    }

    private static WhiteBalanceClipping CompareClipping(Mat before, Mat after)
    {
        var channels = before.Channels();
        var total = (long)before.Total() * channels;
        if (before.Size() != after.Size() || before.Type() != after.Type() || before.Depth() != MatType.CV_8U)
            return new WhiteBalanceClipping(total, 0, 0, 0, 0, 0, 0);
        long lowBefore = 0, highBefore = 0, lowAfter = 0, highAfter = 0, newlyHigh = 0, newlyLow = 0;
        using var b = new Mat();
        using var a = new Mat();
        using var first = new Mat();
        using var second = new Mat();
        using var both = new Mat();
        for (var channel = 0; channel < channels; channel++)
        {
            if (channels == 1) { before.CopyTo(b); after.CopyTo(a); }
            else { Cv2.ExtractChannel(before, b, channel); Cv2.ExtractChannel(after, a, channel); }
            Cv2.Compare(b, Scalar.All(0), first, CmpTypes.LE);
            lowBefore += Cv2.CountNonZero(first);
            Cv2.Compare(a, Scalar.All(0), first, CmpTypes.LE);
            lowAfter += Cv2.CountNonZero(first);
            Cv2.Compare(b, Scalar.All(255), first, CmpTypes.GE);
            highBefore += Cv2.CountNonZero(first);
            Cv2.Compare(a, Scalar.All(255), second, CmpTypes.GE);
            highAfter += Cv2.CountNonZero(second);
            // 新增高光饱和：校正前未饱和（<255）而校正后达到 255 的通道样本。
            Cv2.Compare(b, Scalar.All(255), first, CmpTypes.LT);
            Cv2.BitwiseAnd(first, second, both);
            newlyHigh += Cv2.CountNonZero(both);
            // 新增暗部压黑：校正前非零而校正后归零。
            Cv2.Compare(b, Scalar.All(0), first, CmpTypes.GT);
            Cv2.Compare(a, Scalar.All(0), second, CmpTypes.LE);
            Cv2.BitwiseAnd(first, second, both);
            newlyLow += Cv2.CountNonZero(both);
        }
        return new WhiteBalanceClipping(total, lowBefore, highBefore, lowAfter, highAfter, newlyHigh, newlyLow);
    }
}
