// 2026-12-22 从 Engine/Nodes/PreprocessNodes.cs 下沉到算法层：
// image.channel 的通道提取/加权/统计，以及 image.morphology 的灰度转换、结构元素与前景统计。
// 节点层只做参数解析、校验与输出装配，纯像素操作集中在这里。

using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class PreprocessNodeAlgorithms
{
    /// <summary>按已解析的通道语义从 source 提取单通道结果写入 destination（复用调用方的缓冲区）。</summary>
    public static void ExtractChannel(
        Mat source, Mat destination, string channel, string weights,
        string channelOrder, int channelIndex, int blueIdx, int greenIdx, int redIdx, int? explicitInputBitDepth)
    {
        var isRgbOrder = channelOrder is "rgb" or "rgba";
        if (channel is "hue" or "saturation" or "value")
        {
            using var colorScratch = new Mat();
            Mat color;
            if (source.Channels() == 4)
            {
                Cv2.CvtColor(source, colorScratch, isRgbOrder ? ColorConversionCodes.RGBA2RGB : ColorConversionCodes.BGRA2BGR);
                color = colorScratch;
            }
            else
            {
                color = source;
            }

            using var floatScratch = new Mat();
            if (color.Depth() == MatType.CV_16U)
            {
                var denom = explicitInputBitDepth is { } bits and >= 8 and <= 16
                    ? (double)((1 << bits) - 1)
                    : 65535d;
                color.ConvertTo(floatScratch, MatType.CV_32F, 1d / denom);
                color = floatScratch;
            }
            else if (color.Depth() == MatType.CV_64F)
            {
                color.ConvertTo(floatScratch, MatType.CV_32F);
                color = floatScratch;
            }

            using var hsv = new Mat();
            Cv2.CvtColor(color, hsv, isRgbOrder ? ColorConversionCodes.RGB2HSV : ColorConversionCodes.BGR2HSV);
            Cv2.ExtractChannel(hsv, destination, channelIndex);
        }
        else if (channel is "average" or "mean" or "max")
        {
            if (source.Channels() == 1)
            {
                source.CopyTo(destination);
            }
            else
            {
                Cv2.Split(source, out var channels);
                try
                {
                    if (channel is "average" or "mean")
                    {
                        using var average = new Mat();
                        Cv2.AddWeighted(channels[blueIdx], 1d / 3, channels[greenIdx], 1d / 3, 0, average);
                        Cv2.AddWeighted(average, 1, channels[redIdx], 1d / 3, 0, destination);
                    }
                    else
                    {
                        Cv2.Max(channels[blueIdx], channels[greenIdx], destination);
                        Cv2.Max(destination, channels[redIdx], destination);
                    }
                }
                finally
                {
                    foreach (var component in channels) component.Dispose();
                }
            }
        }
        else if (channel is "blue" or "green" or "red" or "alpha")
        {
            Cv2.ExtractChannel(source, destination, channelIndex);
        }
        else
        {
            // gray/luminance
            if (source.Channels() == 1)
            {
                source.CopyTo(destination);
            }
            else if (weights == "bt601" && source.Depth() != MatType.CV_64F)
            {
                var code = channelOrder switch
                {
                    "rgb" => ColorConversionCodes.RGB2GRAY,
                    "rgba" => ColorConversionCodes.RGBA2GRAY,
                    "bgra" => ColorConversionCodes.BGRA2GRAY,
                    _ => ColorConversionCodes.BGR2GRAY
                };
                Cv2.CvtColor(source, destination, code);
            }
            else
            {
                Cv2.Split(source, out var channels);
                try
                {
                    var (bw, gw, rw) = weights switch
                    {
                        "bt709" => (0.0722, 0.7152, 0.2126),
                        "bt601" => (0.114, 0.587, 0.299),
                        _ => (1d / 3, 1d / 3, 1d / 3)
                    };
                    using var sum = new Mat();
                    Cv2.AddWeighted(channels[blueIdx], bw, channels[greenIdx], gw, 0, sum);
                    Cv2.AddWeighted(sum, 1, channels[redIdx], rw, 0, destination);
                }
                finally
                {
                    foreach (var component in channels) component.Dispose();
                }
            }
        }
    }

    public static (double Min, double Max, double Mean) MeasureFiniteChannelStats(Mat mat)
    {
        if (mat.Depth() != MatType.CV_32F && mat.Depth() != MatType.CV_64F)
        {
            Cv2.MinMaxLoc(mat, out double min, out double max);
            var mean = Cv2.Mean(mat).Val0;
            return (min, max, mean);
        }

        using var copy = mat.IsContinuous() ? null : mat.Clone();
        var src = copy ?? mat;
        using var flat = src.Channels() == 1 ? null : src.Reshape(1);
        var target = flat ?? src;
        double minVal = double.PositiveInfinity;
        double maxVal = double.NegativeInfinity;
        double sum = 0;
        long count = 0;
        if (mat.Depth() == MatType.CV_32F)
        {
            target.GetArray(out float[] values);
            foreach (var v in values)
            {
                if (!float.IsFinite(v)) continue;
                if (v < minVal) minVal = v;
                if (v > maxVal) maxVal = v;
                sum += v;
                count++;
            }
        }
        else
        {
            target.GetArray(out double[] values);
            foreach (var v in values)
            {
                if (!double.IsFinite(v)) continue;
                if (v < minVal) minVal = v;
                if (v > maxVal) maxVal = v;
                sum += v;
                count++;
            }
        }
        if (count == 0) return (0, 0, 0);
        return (minVal, maxVal, sum / count);
    }

    /// <summary>整图强度统计；彩色输入按 JLVision 旧口径先转灰度再统计。</summary>
    public static (double Min, double Max, double Mean) MeasureIntensity(Mat mat)
    {
        if (mat.Empty()) return (0, 0, 0);
        using var gray = mat.Channels() == 1 ? null : ConvertToGray(mat);
        return MeasureFiniteChannelStats(gray ?? mat);
    }

    /// <summary>
    /// 8 位单通道 Otsu 阈值（仅在可选掩膜内统计），均匀图像返回 0。
    /// 与旧 JLVision Otsu 一致：取首个使类间方差最大的阈值索引。
    /// </summary>
    public static double OtsuLevel8(Mat gray, Mat? mask, CancellationToken cancellationToken)
    {
        if (gray.Empty()) throw new InvalidOperationException("Otsu requires a non-empty image.");
        if (gray.Depth() != MatType.CV_8U || gray.Channels() != 1)
            throw new InvalidOperationException(
                $"Otsu requires an 8-bit single-channel grayscale image; received depth {gray.Depth()} channels {gray.Channels()}.");
        var useMask = mask is not null && !mask.Empty();
        if (useMask && (mask!.Depth() != MatType.CV_8U || mask.Channels() != 1 || mask.Rows != gray.Rows || mask.Cols != gray.Cols))
            throw new InvalidOperationException("Otsu mask must be an 8-bit single-channel image matching the input size.");

        var rows = gray.Rows;
        var cols = gray.Cols;
        var histogram = new long[256];
        var grayRow = new byte[cols];
        var maskRow = useMask ? new byte[cols] : null;
        long total = 0;
        var minObserved = 255;
        var maxObserved = 0;
        for (var y = 0; y < rows; y++)
        {
            if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            Marshal.Copy(gray.Ptr(y), grayRow, 0, cols);
            if (maskRow is not null) Marshal.Copy(mask!.Ptr(y), maskRow, 0, cols);
            for (var x = 0; x < cols; x++)
            {
                if (maskRow is not null && maskRow[x] == 0) continue;
                var value = grayRow[x];
                histogram[value]++;
                total++;
                if (value < minObserved) minObserved = value;
                if (value > maxObserved) maxObserved = value;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (total == 0) throw new InvalidOperationException("Otsu statistics contain no pixels.");
        if (minObserved == maxObserved) return 0;

        var sumAll = 0d;
        for (var i = minObserved; i <= maxObserved; i++) sumAll += (double)i * histogram[i];
        double weightBackground = 0, sumBackground = 0, bestVariance = -1;
        var threshold = minObserved;
        for (var t = minObserved; t < maxObserved; t++)
        {
            weightBackground += histogram[t];
            if (weightBackground <= 0) continue;
            var weightForeground = total - weightBackground;
            if (weightForeground <= 0) break;
            sumBackground += (double)t * histogram[t];
            var meanBackground = sumBackground / weightBackground;
            var meanForeground = (sumAll - sumBackground) / weightForeground;
            var delta = meanBackground - meanForeground;
            var variance = weightBackground * weightForeground * delta * delta;
            if (variance > bestVariance)
            {
                bestVariance = variance;
                threshold = t;
            }
        }
        return threshold;
    }

    /// <summary>形态学 gray 通道策略：4 通道按 BGRA→GRAY，否则 BGR→GRAY；返回新 Mat 由调用方释放。</summary>
    public static Mat ConvertToGray(Mat source)
    {
        var gray = new Mat();
        try
        {
            Cv2.CvtColor(source, gray, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            return gray;
        }
        catch
        {
            gray.Dispose();
            throw;
        }
    }

    public static Mat StructuringElement(MorphShapes shape, Size size) => Cv2.GetStructuringElement(shape, size);

    /// <summary>形态学前景面积与连通域计数（含可选掩膜）：非单通道先转灰度，再二值化、按掩膜求与并计数。</summary>
    public static (long Area, int Components) MeasureForegroundAndComponents(Mat mat, Mat? mask)
    {
        using var gray = mat.Channels() == 1 ? null : new Mat();
        var g = mat;
        if (gray is not null)
        {
            Cv2.CvtColor(mat, gray, mat.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            g = gray;
        }
        using var bin = new Mat();
        Cv2.Threshold(g, bin, 0, 255, ThresholdTypes.Binary);
        if (mask is not null) Cv2.BitwiseAnd(bin, mask, bin);
        var area = (long)Cv2.CountNonZero(bin);
        if (area == 0) return (0, 0);
        using var labels = new Mat();
        var totalLabels = Cv2.ConnectedComponents(bin, labels, PixelConnectivity.Connectivity8);
        return (area, Math.Max(0, totalLabels - 1));
    }
}
