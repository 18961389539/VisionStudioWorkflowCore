using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal sealed record DifferenceMaskStatistics(
    long FullImagePixelCount,
    long ValidPixelCount,
    long RawChangedPixelCount,
    long FilteredChangedPixelCount,
    double RawChangedRatio,
    double FilteredChangedRatio,
    double MaskCoverageRatio,
    byte[] ProcessedMask);

/// <summary>image.difference 的差分、统计与 mask 阈值统计实现。</summary>
internal static class ImageDifferenceAlgorithms
{
    public static Mat ToGrayFloat(Mat source)
    {
        if (source.Empty()) throw new InvalidOperationException("image.difference requires non-empty images.");
        if (source.Depth() == MatType.CV_32F)
        {
            var rows = source.AsRows<float>();
            for (var y = 0; y < rows.Count; y++)
            for (var x = 0; x < rows[y].Length; x++)
                if (!float.IsFinite(rows[y][x]))
                    throw new InvalidOperationException("Defect processing requires finite image pixels.");
        }
        if (source.Channels() == 1) return ToFloat32(source);
        if (source.Channels() is 3 or 4 && source.Depth() == MatType.CV_8U)
        {
            using var gray = new Mat();
            Cv2.CvtColor(source, gray, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            return ToFloat32(gray);
        }
        throw new InvalidOperationException("image.difference requires single-channel numeric images or 8-bit BGR/BGRA images.");
    }

    public static Mat ComputeRawDifference(Mat image, Mat reference, string mode)
    {
        var result = new Mat();
        try
        {
            switch (mode)
            {
                case "absolute":
                    Cv2.Absdiff(image, reference, result);
                    break;
                case "signed":
                    Cv2.Subtract(image, reference, result);
                    break;
                case "normalized":
                {
                    using var difference = new Mat();
                    using var sum = new Mat();
                    using var denominator = new Mat();
                    Cv2.Subtract(image, reference, difference);
                    Cv2.Add(image, reference, sum);
                    Cv2.Add(sum, Scalar.All(1e-6), denominator);
                    Cv2.Divide(difference, denominator, result);
                    break;
                }
                default:
                    throw new InvalidOperationException("Difference mode must be absolute, signed, or normalized.");
            }
            if (result.Type() != MatType.CV_32FC1)
                throw new InvalidOperationException("image.difference raw difference must be CV_32FC1.");
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static Mat ScaleAndOffset(Mat raw, double scale, double offset)
    {
        var result = new Mat();
        try
        {
            raw.ConvertTo(result, MatType.CV_32FC1, scale, offset);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static Mat ConvertOutputType(Mat scaled, string outputType)
    {
        var result = new Mat();
        try
        {
            scaled.ConvertTo(result, outputType == "byte" ? MatType.CV_8UC1 : MatType.CV_32FC1);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static Mat ToFloat32(Mat source)
    {
        var result = new Mat();
        try
        {
            source.ConvertTo(result, MatType.CV_32FC1);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static (double Mean, double Deviation, double Min, double Max) Statistics(Mat mat, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mat.Empty()) throw new InvalidOperationException("image.difference statistics require a non-empty image.");
        Cv2.MeanStdDev(mat, out var mean, out var deviation);
        Cv2.MinMaxLoc(mat, out double min, out double max);
        var result = (mean.Val0, deviation.Val0, min, max);
        if (!double.IsFinite(result.Item1) || !double.IsFinite(result.Item2) || !double.IsFinite(result.Item3) || !double.IsFinite(result.Item4))
            throw new InvalidOperationException("image.difference produced non-finite statistics.");
        return result;
    }

    public static Mat AbsDiff(Mat image, Mat reference)
    {
        var result = new Mat();
        try
        {
            Cv2.Absdiff(image, reference, result);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static (double MeanAbsoluteDifference, long ValidPixels) MeanAbsoluteDifference(
        Mat image, Mat reference, Mat? domainMask, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var difference = AbsDiff(image, reference);
        if (domainMask is null || domainMask.Empty())
        {
            var mean = Cv2.Mean(difference).Val0;
            return (mean, checked((long)image.Width * image.Height));
        }
        var valid = Cv2.CountNonZero(domainMask);
        if (valid == 0) return (0, 0);
        return (Cv2.Mean(difference, domainMask).Val0, valid);
    }

    public static Mat NormalizeMask(Mat? mask, int width, int height)
    {
        if (mask is null || mask.Empty())
            return new Mat(height, width, MatType.CV_8UC1, Scalar.All(255));
        if (mask.Width != width || mask.Height != height || mask.Depth() != MatType.CV_8U || mask.Channels() != 1)
            throw new InvalidOperationException("image.difference mask must be an 8-bit single-channel image matching the input image size.");
        var normalized = new Mat();
        Cv2.Threshold(mask, normalized, 0, 255, ThresholdTypes.Binary);
        return normalized;
    }

    public static DifferenceMaskStatistics ComputeMaskStatistics(
        Mat valueFloat, Mat? mask, double threshold, int morphologyOpen, int morphologyClose,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (valueFloat.Empty() || valueFloat.Type() != MatType.CV_32FC1)
            throw new InvalidOperationException("image.difference mask statistics require a non-empty CV_32FC1 value image.");
        var width = valueFloat.Cols;
        var height = valueFloat.Rows;
        var fullImagePixelCount = checked((long)width * height);
        using var validMask = NormalizeMask(mask, width, height);
        var validPixelCount = Cv2.CountNonZero(validMask);
        var maskCoverageRatio = fullImagePixelCount > 0 ? (double)validPixelCount / fullImagePixelCount : 0;

        var rawMask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        long rawChanged = 0;
        try
        {
            if (threshold > 0)
            {
                var valueRows = valueFloat.AsRows<float>();
                var validRows = validMask.AsRows<byte>();
                var rawRows = rawMask.AsRows<byte>();
                for (var y = 0; y < height; y++)
                {
                    if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var valueRow = valueRows[y];
                    var validRow = validRows[y];
                    var rawRow = rawRows[y];
                    for (var x = 0; x < width; x++)
                    {
                        if (validRow[x] == 0) continue;
                        if (Math.Abs(valueRow[x]) < threshold) continue;
                        rawRow[x] = 255;
                        rawChanged++;
                    }
                }
                Cv2.BitwiseAnd(rawMask, validMask, rawMask);
                if (morphologyOpen >= 3)
                    MorphologyRect(rawMask, MorphTypes.Open, morphologyOpen);
                if (morphologyClose >= 3)
                    MorphologyRect(rawMask, MorphTypes.Close, morphologyClose);
                Cv2.BitwiseAnd(rawMask, validMask, rawMask);
            }
            var filteredChanged = Cv2.CountNonZero(rawMask);
            var processed = new byte[checked(width * height)];
            var resultRows = rawMask.AsRows<byte>();
            for (var y = 0; y < height; y++)
            {
                if ((y & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                resultRows[y].CopyTo(processed.AsSpan(y * width, width));
            }
            return new DifferenceMaskStatistics(
                fullImagePixelCount, validPixelCount, rawChanged, filteredChanged,
                validPixelCount > 0 ? (double)rawChanged / validPixelCount : 0,
                validPixelCount > 0 ? (double)filteredChanged / validPixelCount : 0,
                maskCoverageRatio, processed);
        }
        finally
        {
            rawMask.Dispose();
        }
    }

    private static void MorphologyRect(Mat mask, MorphTypes type, int size)
    {
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(size, size));
        Cv2.MorphologyEx(mask, mask, type, kernel);
    }
}