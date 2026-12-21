using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal readonly record struct RangeBoundary(bool LowerInclusive, bool UpperInclusive);

internal sealed class RangeSegmentResult : IDisposable
{
    public Mat Mask { get; }
    public long AnalysisPixels { get; }
    public long SelectedPixels { get; }
    public long PreInvertSelectedPixels { get; }
    public double ForegroundRatio => AnalysisPixels > 0 ? (double)SelectedPixels / AnalysisPixels : 0d;
    public double[] ObservedMin { get; }
    public double[] ObservedMax { get; }
    public double[] ObservedMean { get; }

    public RangeSegmentResult(Mat mask, long analysisPixels, long selectedPixels, long preInvertSelectedPixels,
        double[] observedMin, double[] observedMax, double[] observedMean)
    {
        Mask = mask; AnalysisPixels = analysisPixels; SelectedPixels = selectedPixels;
        PreInvertSelectedPixels = preInvertSelectedPixels;
        ObservedMin = observedMin; ObservedMax = observedMax; ObservedMean = observedMean;
    }

    public void Dispose() => Mask.Dispose();
}

/// <summary>
/// region.fromRange 的统一区间分类内核：灰度（8U/16U/16S/32S/32F）与彩色（8U/16U/32F）范围、
/// 每通道独立边界、包含/排除边界、允许域/掩膜求交、反选、前景比例与观测范围统计。
/// </summary>
internal static class RangeSegmentOps
{
    public static int CountNonZero(Mat mask) => Cv2.CountNonZero(mask);

    public static Mat? CombineAllowedMasks(int width, int height, IReadOnlyList<Mat> masks, CancellationToken token)
    {
        if (masks.Count == 0) return null;
        Mat? result = null;
        try
        {
            foreach (var mask in masks)
            {
                token.ThrowIfCancellationRequested();
                if (mask.Empty() || mask.Type() != MatType.CV_8UC1 || mask.Width != width || mask.Height != height)
                    throw new InvalidOperationException(
                        "region.fromRange ROI/mask/region/domain must be matching single-channel 8-bit masks.");
                using var binary = new Mat();
                Cv2.Threshold(mask, binary, 0, 255, ThresholdTypes.Binary);
                if (result is null)
                {
                    result = binary.Clone();
                    continue;
                }
                using var next = new Mat();
                Cv2.BitwiseAnd(result, binary, next);
                next.CopyTo(result);
            }
            return result;
        }
        catch
        {
            result?.Dispose();
            throw;
        }
    }

    public static RangeSegmentResult ClassifyGray(
        Mat gray, double min, double max, RangeBoundary boundary, Mat? allowedMask, bool invert, CancellationToken token)
    {
        if (gray.Empty() || gray.Channels() != 1)
            throw new InvalidOperationException("range segmentation gray input must be a non-empty single-channel image.");
        if (allowedMask is not null &&
            (allowedMask.Empty() || allowedMask.Type() != MatType.CV_8UC1 || allowedMask.Size() != gray.Size()))
            throw new InvalidOperationException("range segmentation analysis mask must be a matching single-channel 8-bit mask.");

        var width = gray.Width;
        var height = gray.Height;
        var total = checked(width * height);
        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            using var grayCopy = gray.IsContinuous() ? null : gray.Clone();
            using var maskCopy = allowedMask is not null && !allowedMask.IsContinuous() ? allowedMask.Clone() : null;
            var source = grayCopy ?? gray;
            byte[]? allowed = null;
            if (allowedMask is not null)
            {
                (maskCopy ?? allowedMask).GetArray(out allowed);
            }

            var output = new byte[total];
            (long Analysis, long RawHits, long Selected, double Min, double Max, double Sum) stats;
            switch (gray.Depth())
            {
                case MatType.CV_8U:
                    source.GetArray(out byte[] v8);
                    stats = ClassifyGrayValues(v8, allowed, v => v, min, max, boundary, invert, output, token);
                    break;
                case MatType.CV_16U:
                    source.GetArray(out ushort[] v16);
                    stats = ClassifyGrayValues(v16, allowed, v => v, min, max, boundary, invert, output, token);
                    break;
                case MatType.CV_16S:
                    source.GetArray(out short[] v16s);
                    stats = ClassifyGrayValues(v16s, allowed, v => v, min, max, boundary, invert, output, token);
                    break;
                case MatType.CV_32S:
                    source.GetArray(out int[] v32s);
                    stats = ClassifyGrayValues(v32s, allowed, v => v, min, max, boundary, invert, output, token);
                    break;
                case MatType.CV_32F:
                    source.GetArray(out float[] v32f);
                    stats = ClassifyGrayValues(v32f, allowed, v => v, min, max, boundary, invert, output, token);
                    break;
                default:
                    throw new InvalidOperationException(
                        "灰度范围分割支持 byte、uint2、int2、int4 和 real 图像；请先转换像素类型。");
            }

            Marshal.Copy(output, 0, mask.Data, total);
            var observedMin = stats.Analysis > 0 ? stats.Min : 0d;
            var observedMax = stats.Analysis > 0 ? stats.Max : 0d;
            var observedMean = stats.Analysis > 0 ? stats.Sum / stats.Analysis : 0d;
            return new RangeSegmentResult(mask, stats.Analysis, stats.Selected, stats.RawHits,
                [observedMin], [observedMax], [observedMean]);
        }
        catch
        {
            mask.Dispose();
            throw;
        }
    }

    public static RangeSegmentResult ClassifyColor(
        Mat source, string space, double[] min, double[] max, RangeBoundary boundary,
        Mat? allowedMask, bool invert, CancellationToken token)
    {
        if (source.Empty() || source.Channels() is not (1 or 3 or 4))
            throw new InvalidOperationException("range segmentation color input must have 1, 3 or 4 channels.");
        if (source.Depth() is not (MatType.CV_8U or MatType.CV_16U or MatType.CV_32F))
            throw new InvalidOperationException(
                "彩色范围分割支持 8U、16U 和 32F 图像；16S/32S 请先转换像素类型。");
        if (allowedMask is not null &&
            (allowedMask.Empty() || allowedMask.Type() != MatType.CV_8UC1 || allowedMask.Size() != source.Size()))
            throw new InvalidOperationException("range segmentation analysis mask must be a matching single-channel 8-bit mask.");
        if (space is not ("rgb" or "hsv" or "lab"))
            throw new InvalidOperationException("Color space must be rgb, hsv or lab.");
        if (min.Length != 3 || max.Length != 3)
            throw new InvalidOperationException("Color range requires three channel bounds.");

        var width = source.Width;
        var height = source.Height;
        var total = checked(width * height);
        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        Mat[]? planes = null;
        try
        {
            using var bgr = new Mat();
            switch (source.Channels())
            {
                case 1:
                    Cv2.CvtColor(source, bgr, ColorConversionCodes.GRAY2BGR);
                    break;
                case 3:
                    source.CopyTo(bgr);
                    break;
                default:
                    Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
                    break;
            }
            using var bgrFloat = new Mat();
            switch (source.Depth())
            {
                case MatType.CV_8U:
                    bgr.ConvertTo(bgrFloat, MatType.CV_32FC3, 1d / 255d);
                    break;
                case MatType.CV_16U:
                    bgr.ConvertTo(bgrFloat, MatType.CV_32FC3, 1d / 65535d);
                    break;
                default:
                    bgr.ConvertTo(bgrFloat, MatType.CV_32FC3);
                    break;
            }
            using var rgb = new Mat();
            Cv2.CvtColor(bgrFloat, rgb, ColorConversionCodes.BGR2RGB);
            using var converted = new Mat();
            switch (space)
            {
                case "rgb":
                    rgb.CopyTo(converted);
                    break;
                case "hsv":
                    Cv2.CvtColor(rgb, converted, ColorConversionCodes.RGB2HSV);
                    break;
                default:
                    Cv2.CvtColor(rgb, converted, ColorConversionCodes.RGB2Lab);
                    break;
            }
            Cv2.Split(converted, out planes);
            using var plane0 = planes[0].IsContinuous() ? null : planes[0].Clone();
            using var plane1 = planes[1].IsContinuous() ? null : planes[1].Clone();
            using var plane2 = planes[2].IsContinuous() ? null : planes[2].Clone();
            (plane0 ?? planes[0]).GetArray(out float[] c0);
            (plane1 ?? planes[1]).GetArray(out float[] c1);
            (plane2 ?? planes[2]).GetArray(out float[] c2);

            using var maskCopy = allowedMask is not null && !allowedMask.IsContinuous() ? allowedMask.Clone() : null;
            byte[]? allowed = null;
            if (allowedMask is not null)
            {
                (maskCopy ?? allowedMask).GetArray(out allowed);
            }

            var output = new byte[total];
            long analysis = 0, rawHits = 0, selected = 0;
            var obsMin = new[] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
            var obsMax = new[] { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
            var sums = new double[3];
            var hueWrap = space == "hsv" && min[0] > max[0];

            for (var i = 0; i < total; i++)
            {
                if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                if (allowed is not null && allowed[i] == 0) continue;
                var v0 = c0[i];
                var v1 = c1[i];
                var v2 = c2[i];
                if (!float.IsFinite(v0) || !float.IsFinite(v1) || !float.IsFinite(v2))
                    throw new InvalidOperationException("彩色图像包含 NaN 或无穷值。");
                if (space == "hsv" && v0 >= 360f) v0 = 0f;
                analysis++;
                if (v0 < obsMin[0]) obsMin[0] = v0;
                if (v0 > obsMax[0]) obsMax[0] = v0;
                if (v1 < obsMin[1]) obsMin[1] = v1;
                if (v1 > obsMax[1]) obsMax[1] = v1;
                if (v2 < obsMin[2]) obsMin[2] = v2;
                if (v2 > obsMax[2]) obsMax[2] = v2;
                sums[0] += v0; sums[1] += v1; sums[2] += v2;

                var hit = InRange(v0, min[0], max[0], boundary.LowerInclusive, boundary.UpperInclusive, hueWrap)
                    && InRange(v1, min[1], max[1], boundary.LowerInclusive, boundary.UpperInclusive, false)
                    && InRange(v2, min[2], max[2], boundary.LowerInclusive, boundary.UpperInclusive, false);
                if (hit) rawHits++;
                if (invert ? !hit : hit)
                {
                    output[i] = 255;
                    selected++;
                }
            }

            Marshal.Copy(output, 0, mask.Data, total);
            if (analysis == 0)
            {
                Array.Fill(obsMin, 0d);
                Array.Fill(obsMax, 0d);
            }
            var means = new[] { 0d, 0d, 0d };
            if (analysis > 0)
            {
                means[0] = sums[0] / analysis;
                means[1] = sums[1] / analysis;
                means[2] = sums[2] / analysis;
            }
            return new RangeSegmentResult(mask, analysis, selected, rawHits, obsMin, obsMax, means);
        }
        catch
        {
            mask.Dispose();
            throw;
        }
        finally
        {
            if (planes is not null)
            {
                foreach (var plane in planes) plane.Dispose();
            }
        }
    }

    private static (long Analysis, long RawHits, long Selected, double Min, double Max, double Sum)
        ClassifyGrayValues<T>(T[] values, byte[]? allowed, Func<T, double> toDouble, double min, double max,
            RangeBoundary boundary, bool invert, byte[] output, CancellationToken token)
    {
        long analysis = 0, rawHits = 0, selected = 0;
        var obsMin = double.PositiveInfinity;
        var obsMax = double.NegativeInfinity;
        double sum = 0;
        for (var i = 0; i < values.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            if (allowed is not null && allowed[i] == 0) continue;
            var v = toDouble(values[i]);
            if (!double.IsFinite(v))
                throw new InvalidOperationException("实数灰度图包含 NaN 或无穷值。");
            analysis++;
            if (v < obsMin) obsMin = v;
            if (v > obsMax) obsMax = v;
            sum += v;
            var hit = InRange(v, min, max, boundary.LowerInclusive, boundary.UpperInclusive, false);
            if (hit) rawHits++;
            if (invert ? !hit : hit)
            {
                output[i] = 255;
                selected++;
            }
        }
        return (analysis, rawHits, selected, obsMin, obsMax, sum);
    }

    private static bool InRange(double value, double min, double max, bool lowerInclusive, bool upperInclusive, bool wrap)
    {
        var aboveMin = lowerInclusive ? value >= min : value > min;
        var belowMax = upperInclusive ? value <= max : value < max;
        return wrap ? aboveMin || belowMax : aboveMin && belowMax;
    }
}
