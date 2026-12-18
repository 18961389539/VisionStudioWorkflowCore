using System.Buffers;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// 原生位深阈值内核：在 CV_16U / CV_32F 单通道灰度图上直接做手工阈值、Otsu 与局部自适应阈值，
/// 不经过 8 位归一化。所有统计与比较只覆盖 ROI（mask）内像素；浮点输入的 NaN/Inf 永远按背景处理，
/// 并从 Otsu 直方图与前景占比分母中排除。
/// </summary>
internal static class NativeThresholdOps
{
    /// <summary>浮点 Otsu 直方图分箱数：覆盖观测 [min,max] 区间，量级与 uint16 满量程一致。</summary>
    public const int FloatHistogramBins = 65536;

    public readonly record struct OtsuStats(
        double Threshold,
        bool Uniform,
        double MinValue,
        double MaxValue,
        int HistogramBins,
        double BinWidth,
        long ValidPixelCount,
        long NonFinitePixelCount);

    public readonly record struct BinaryApplyResult(
        Mat Output,
        long ForegroundPixels,
        long ValidPixelCount,
        long NonFinitePixelCount);

    /// <summary>
    /// 16 位 Otsu：在 [0, 2^effectiveBits) 的精确整数直方图上求阈值，阈值单位是原始样本值。
    /// 直方图分箱宽度恒为 1 个样本级，因此 12/14 位有效数据放在 16 位容器里与直接按有效位深计算得到同一阈值。
    /// 样本超出声明的有效位深时直接失败，不静默截到最后一个箱。
    /// </summary>
    public static OtsuStats OtsuUInt16(Mat gray, Mat? mask, int effectiveBits, CancellationToken cancellationToken)
    {
        ValidateSingleChannel(gray, MatType.CV_16U, "Native Otsu");
        ValidateMask(gray, mask);
        if (effectiveBits is < 1 or > 16)
            throw new InvalidOperationException($"Native Otsu effective bit depth must be within 1..16; received {effectiveBits}.");

        var bins = 1 << effectiveBits;
        var histogram = ArrayPool<long>.Shared.Rent(bins);
        Array.Clear(histogram, 0, bins);
        var rows = gray.Rows;
        var cols = gray.Cols;
        var grayRow = ArrayPool<short>.Shared.Rent(cols);
        var maskRow = mask is null ? null : ArrayPool<byte>.Shared.Rent(cols);
        try
        {
            long valid = 0;
            long minObserved = long.MaxValue;
            long maxObserved = long.MinValue;
            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(gray.Ptr(y), grayRow, 0, cols);
                if (maskRow is not null) Marshal.Copy(mask!.Ptr(y), maskRow, 0, cols);
                for (var x = 0; x < cols; x++)
                {
                    if (maskRow is not null && maskRow[x] == 0) continue;
                    var value = unchecked((ushort)grayRow[x]);
                    if (value >= bins)
                        throw new InvalidOperationException(
                            $"Native Otsu inputBitDepth={effectiveBits} allows samples 0..{bins - 1}, but a sample value of {value} was found in the ROI; declare the actual sensor bit depth or use inputBitDepth=auto.");
                    histogram[value]++;
                    valid++;
                    if (value < minObserved) minObserved = value;
                    if (value > maxObserved) maxObserved = value;
                }
            }
            if (valid == 0)
                throw new InvalidOperationException("Native Otsu statistics contain no pixels.");
            var (index, uniform) = SelectOtsu(histogram, bins, valid);
            return new OtsuStats(index, uniform, minObserved, maxObserved, bins, 1d, valid, 0);
        }
        finally
        {
            ArrayPool<long>.Shared.Return(histogram);
            ArrayPool<short>.Shared.Return(grayRow);
            if (maskRow is not null) ArrayPool<byte>.Shared.Return(maskRow);
        }
    }

    /// <summary>
    /// 32 位浮点 Otsu：在有限 ROI 像素的观测 [min,max] 上建立 65536 箱直方图，
    /// 阈值落在暗/亮两个分箱的边界上（单位是原始浮点样本值）。NaN/Inf 不计入直方图也不影响 min/max。
    /// 常量 ROI 视为均匀图像：返回阈值等于该常量，因此没有像素满足“严格大于阈值”。
    /// </summary>
    public static OtsuStats OtsuFloat32(Mat gray, Mat? mask, CancellationToken cancellationToken)
    {
        ValidateSingleChannel(gray, MatType.CV_32F, "Native Otsu");
        ValidateMask(gray, mask);
        var rows = gray.Rows;
        var cols = gray.Cols;
        var grayRow = ArrayPool<float>.Shared.Rent(cols);
        var maskRow = mask is null ? null : ArrayPool<byte>.Shared.Rent(cols);
        try
        {
            double minimum = double.PositiveInfinity;
            double maximum = double.NegativeInfinity;
            long valid = 0;
            long nonFinite = 0;
            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(gray.Ptr(y), grayRow, 0, cols);
                if (maskRow is not null) Marshal.Copy(mask!.Ptr(y), maskRow, 0, cols);
                for (var x = 0; x < cols; x++)
                {
                    if (maskRow is not null && maskRow[x] == 0) continue;
                    var value = grayRow[x];
                    if (!float.IsFinite(value)) { nonFinite++; continue; }
                    valid++;
                    if (value < minimum) minimum = value;
                    if (value > maximum) maximum = value;
                }
            }
            if (valid == 0)
                throw new InvalidOperationException(
                    $"Native Otsu statistics contain no finite pixels ({nonFinite} NaN/Inf samples were excluded); clean the source or restrict the ROI to valid data.");
            if (maximum <= minimum)
                return new OtsuStats(minimum, true, minimum, maximum, 0, 0, valid, nonFinite);

            var bins = FloatHistogramBins;
            var span = maximum - minimum;
            var width = span / bins;
            var scale = bins / span;
            var histogram = ArrayPool<long>.Shared.Rent(bins);
            Array.Clear(histogram, 0, bins);
            try
            {
                for (var y = 0; y < rows; y++)
                {
                    if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                    Marshal.Copy(gray.Ptr(y), grayRow, 0, cols);
                    if (maskRow is not null) Marshal.Copy(mask!.Ptr(y), maskRow, 0, cols);
                    for (var x = 0; x < cols; x++)
                    {
                        if (maskRow is not null && maskRow[x] == 0) continue;
                        var value = grayRow[x];
                        if (!float.IsFinite(value)) continue;
                        var binIndex = (int)((value - minimum) * scale);
                        if (binIndex >= bins) binIndex = bins - 1;
                        else if (binIndex < 0) binIndex = 0;
                        histogram[binIndex]++;
                    }
                }
                var (index, uniform) = SelectOtsu(histogram, bins, valid);
                if (uniform)
                    return new OtsuStats(minimum, true, minimum, maximum, bins, width, valid, nonFinite);
                var threshold = minimum + (index + 1) * width;
                if (threshold >= maximum) threshold = Math.BitDecrement(maximum);
                return new OtsuStats(threshold, false, minimum, maximum, bins, width, valid, nonFinite);
            }
            finally
            {
                ArrayPool<long>.Shared.Return(histogram);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(grayRow);
            if (maskRow is not null) ArrayPool<byte>.Shared.Return(maskRow);
        }
    }

    /// <summary>
    /// 按原生样本值做全局阈值：非反转前景为 value &gt; threshold，反转前景为 value &lt;= threshold。
    /// 输出为 8 位二值掩膜（前景 maxValue，背景/ROI 外/非有限像素为 0）。
    /// </summary>
    public static BinaryApplyResult Apply(
        Mat gray, double threshold, double maxValue, bool invert, Mat? mask, CancellationToken cancellationToken)
    {
        if (gray.Empty()) throw new InvalidOperationException("Native threshold requires a non-empty image.");
        if (gray.Channels() != 1)
            throw new InvalidOperationException("Native threshold requires a single-channel grayscale image.");
        ValidateMask(gray, mask);
        if (!double.IsFinite(threshold))
            throw new InvalidOperationException("Native threshold level must be finite.");
        var foreground = (byte)Math.Clamp((int)maxValue, 1, 255);
        return gray.Depth() switch
        {
            MatType.CV_16U => ApplyUInt16(gray, threshold, foreground, invert, mask, cancellationToken),
            MatType.CV_32F => ApplyFloat32(gray, threshold, foreground, invert, mask, cancellationToken),
            _ => throw new InvalidOperationException(
                $"Native threshold supports CV_16U and CV_32F grayscale; received {gray.Depth()}.")
        };
    }

    /// <summary>
    /// 原生位深局部自适应阈值：在 float32 原生单位下求局部均值或高斯加权均值，
    /// 前景条件为 value &gt; local - c（反转时 value &lt;= local - c）。空白处与 8 位 opencv 自适应阈值同规则。
    /// 浮点非有限像素不参与局部统计（归一化卷积只用有效像素的权重和），输出阶段强制为背景 0，因此 NaN/Inf 不会污染邻域。
    /// </summary>
    public static Mat Adaptive(
        Mat gray, int blockSize, double c, bool gaussian, double maxValue, bool invert, CancellationToken cancellationToken)
    {
        if (gray.Empty()) throw new InvalidOperationException("Native adaptive threshold requires a non-empty image.");
        if (gray.Channels() != 1)
            throw new InvalidOperationException("Native adaptive threshold requires a single-channel grayscale image.");
        if (blockSize < 3 || blockSize % 2 == 0)
            throw new InvalidOperationException($"Native adaptive threshold blockSize must be an odd integer >= 3; received {blockSize}.");
        if (!double.IsFinite(c))
            throw new InvalidOperationException("Native adaptive threshold c must be finite.");
        if (gray.Depth() is not (MatType.CV_16U or MatType.CV_32F))
            throw new InvalidOperationException(
                $"Native adaptive threshold supports CV_16U and CV_32F grayscale; received {gray.Depth()}.");

        var foreground = (byte)Math.Clamp((int)maxValue, 1, 255);
        var kernel = new Size(blockSize, blockSize);
        using var convertedSource = new Mat();
        using var sanitized = new Mat();
        using var weight = new Mat();
        using var normalized = new Mat();
        using var local = new Mat();
        Mat sourceFloat;
        if (gray.Depth() == MatType.CV_32F)
        {
            sourceFloat = gray;
        }
        else
        {
            gray.ConvertTo(convertedSource, MatType.CV_32F);
            sourceFloat = convertedSource;
        }
        // 只有浮点输入才可能含 NaN/Inf。含非有限样本时用归一化卷积（有效权重和）求局部统计，
        // 让坏像素既不进入均值也不把邻域统计拉偏；不含时走快速路径，与 16 位共用同一套 OpenCV 滤波。
        var hasNonFinite = gray.Depth() == MatType.CV_32F && ContainsNonFinite(sourceFloat, cancellationToken);
        if (hasNonFinite)
        {
            sanitized.Create(sourceFloat.Rows, sourceFloat.Cols, MatType.CV_32FC1);
            weight.Create(sourceFloat.Rows, sourceFloat.Cols, MatType.CV_32FC1);
            FillSanitizedAndWeight(sourceFloat, sanitized, weight, cancellationToken);
            ApplyLocalStatistic(sanitized, local, kernel, gaussian);
            using var weightBlur = new Mat();
            ApplyLocalStatistic(weight, weightBlur, kernel, gaussian);
            using var safeWeight = new Mat();
            Cv2.Max(weightBlur, Scalar.All(1e-6), safeWeight);
            Cv2.Divide(local, safeWeight, normalized);
        }
        else
        {
            ApplyLocalStatistic(sourceFloat, local, kernel, gaussian);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var localStatistic = hasNonFinite ? normalized : local;

        var rows = gray.Rows;
        var cols = gray.Cols;
        var output = new Mat(rows, cols, MatType.CV_8UC1);
        var localRow = ArrayPool<float>.Shared.Rent(cols);
        var outRow = ArrayPool<byte>.Shared.Rent(cols);
        var grayU16 = gray.Depth() == MatType.CV_16U ? ArrayPool<short>.Shared.Rent(cols) : null;
        var grayF32 = gray.Depth() == MatType.CV_32F ? ArrayPool<float>.Shared.Rent(cols) : null;
        try
        {
            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(localStatistic.Ptr(y), localRow, 0, cols);
                if (grayU16 is not null) Marshal.Copy(gray.Ptr(y), grayU16, 0, cols);
                else Marshal.Copy(gray.Ptr(y), grayF32!, 0, cols);
                for (var x = 0; x < cols; x++)
                {
                    byte dst = 0;
                    if (grayU16 is not null)
                    {
                        double value = unchecked((ushort)grayU16[x]);
                        var level = (double)localRow[x] - c;
                        if (invert ? value <= level : value > level) dst = foreground;
                    }
                    else
                    {
                        var raw = grayF32![x];
                        if (float.IsFinite(raw))
                        {
                            var level = (double)localRow[x] - c;
                            if (invert ? raw <= level : raw > level) dst = foreground;
                        }
                    }
                    outRow[x] = dst;
                }
                Marshal.Copy(outRow, 0, output.Ptr(y), cols);
            }
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(localRow);
            ArrayPool<byte>.Shared.Return(outRow);
            if (grayU16 is not null) ArrayPool<short>.Shared.Return(grayU16);
            if (grayF32 is not null) ArrayPool<float>.Shared.Return(grayF32);
        }
    }

    private static void ApplyLocalStatistic(Mat sourceFloat, Mat destination, Size kernel, bool gaussian)
    {
        if (gaussian)
            Cv2.GaussianBlur(sourceFloat, destination, kernel, 0, 0, BorderTypes.Replicate);
        else
            Cv2.BoxFilter(sourceFloat, destination, MatType.CV_32F, kernel, new Point(-1, -1), normalize: true, BorderTypes.Replicate);
    }

    private static bool ContainsNonFinite(Mat floatMat, CancellationToken cancellationToken)
    {
        var rows = floatMat.Rows;
        var cols = floatMat.Cols;
        var row = ArrayPool<float>.Shared.Rent(cols);
        try
        {
            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(floatMat.Ptr(y), row, 0, cols);
                for (var x = 0; x < cols; x++)
                    if (!float.IsFinite(row[x])) return true;
            }
            return false;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(row);
        }
    }

    private static void FillSanitizedAndWeight(Mat sourceFloat, Mat sanitized, Mat weight, CancellationToken cancellationToken)
    {
        var rows = sourceFloat.Rows;
        var cols = sourceFloat.Cols;
        var sourceRow = ArrayPool<float>.Shared.Rent(cols);
        var sanitizedRow = ArrayPool<float>.Shared.Rent(cols);
        var weightRow = ArrayPool<float>.Shared.Rent(cols);
        try
        {
            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(sourceFloat.Ptr(y), sourceRow, 0, cols);
                for (var x = 0; x < cols; x++)
                {
                    var finite = float.IsFinite(sourceRow[x]);
                    sanitizedRow[x] = finite ? sourceRow[x] : 0f;
                    weightRow[x] = finite ? 1f : 0f;
                }
                Marshal.Copy(sanitizedRow, 0, sanitized.Ptr(y), cols);
                Marshal.Copy(weightRow, 0, weight.Ptr(y), cols);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(sourceRow);
            ArrayPool<float>.Shared.Return(sanitizedRow);
            ArrayPool<float>.Shared.Return(weightRow);
        }
    }

    /// <summary>统计 ROI（无 ROI 时为整图）中的有效像素与非有限像素；整数输入没有非有限样本。</summary>
    public static (long Valid, long NonFinite) CountValidPixels(Mat gray, Mat? mask, CancellationToken cancellationToken)
    {
        if (gray.Empty()) return (0, 0);
        if (gray.Channels() != 1)
            throw new InvalidOperationException("Native threshold requires a single-channel grayscale image.");
        ValidateMask(gray, mask);
        if (gray.Depth() == MatType.CV_16U)
        {
            var count = (long)gray.Total();
            if (mask is not null && !mask.Empty()) count = Cv2.CountNonZero(mask);
            return (count, 0);
        }
        if (gray.Depth() != MatType.CV_32F)
            throw new InvalidOperationException($"Native threshold supports CV_16U and CV_32F grayscale; received {gray.Depth()}.");

        var rows = gray.Rows;
        var cols = gray.Cols;
        var grayRow = ArrayPool<float>.Shared.Rent(cols);
        var maskRow = mask is null ? null : ArrayPool<byte>.Shared.Rent(cols);
        try
        {
            long valid = 0, nonFinite = 0;
            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(gray.Ptr(y), grayRow, 0, cols);
                if (maskRow is not null) Marshal.Copy(mask!.Ptr(y), maskRow, 0, cols);
                for (var x = 0; x < cols; x++)
                {
                    if (maskRow is not null && maskRow[x] == 0) continue;
                    if (float.IsFinite(grayRow[x])) valid++;
                    else nonFinite++;
                }
            }
            return (valid, nonFinite);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(grayRow);
            if (maskRow is not null) ArrayPool<byte>.Shared.Return(maskRow);
        }
    }

    private static (int Index, bool Uniform) SelectOtsu(long[] histogram, int bins, long total)
    {
        var first = -1;
        var last = -1;
        for (var i = 0; i < bins; i++)
        {
            if (histogram[i] <= 0) continue;
            if (first < 0) first = i;
            last = i;
        }
        if (first < 0) throw new InvalidOperationException("Native Otsu histogram is empty.");
        if (first == last) return (first, true);

        var sumAll = 0d;
        for (var i = first; i <= last; i++) sumAll += (double)i * histogram[i];
        var weightBackground = 0d;
        var sumBackground = 0d;
        var bestVariance = -1d;
        var thresholdIndex = first;
        for (var t = first; t < last; t++)
        {
            weightBackground += histogram[t];
            sumBackground += (double)t * histogram[t];
            if (weightBackground <= 0) continue;
            var weightForeground = total - weightBackground;
            if (weightForeground <= 0) break;
            // 除以 total² 后与经典类间方差只差一个常数因子，避免大图权重相乘导致量级过大。
            var probabilityBackground = weightBackground / total;
            var probabilityForeground = weightForeground / total;
            var meanBackground = sumBackground / weightBackground;
            var meanForeground = (sumAll - sumBackground) / weightForeground;
            var delta = meanBackground - meanForeground;
            var variance = probabilityBackground * probabilityForeground * delta * delta;
            if (variance > bestVariance)
            {
                bestVariance = variance;
                thresholdIndex = t;
            }
        }
        return (thresholdIndex, false);
    }

    private static BinaryApplyResult ApplyUInt16(
        Mat gray, double threshold, byte foreground, bool invert, Mat? mask, CancellationToken cancellationToken)
    {
        var rows = gray.Rows;
        var cols = gray.Cols;
        var output = new Mat(rows, cols, MatType.CV_8UC1);
        var grayRow = ArrayPool<short>.Shared.Rent(cols);
        var maskRow = mask is null ? null : ArrayPool<byte>.Shared.Rent(cols);
        var outRow = ArrayPool<byte>.Shared.Rent(cols);
        try
        {
            long foregroundPixels = 0, valid = 0;
            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(gray.Ptr(y), grayRow, 0, cols);
                if (maskRow is not null) Marshal.Copy(mask!.Ptr(y), maskRow, 0, cols);
                for (var x = 0; x < cols; x++)
                {
                    byte dst = 0;
                    if (maskRow is null || maskRow[x] != 0)
                    {
                        valid++;
                        double value = unchecked((ushort)grayRow[x]);
                        if (invert ? value <= threshold : value > threshold)
                        {
                            dst = foreground;
                            foregroundPixels++;
                        }
                    }
                    outRow[x] = dst;
                }
                Marshal.Copy(outRow, 0, output.Ptr(y), cols);
            }
            return new BinaryApplyResult(output, foregroundPixels, valid, 0);
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<short>.Shared.Return(grayRow);
            if (maskRow is not null) ArrayPool<byte>.Shared.Return(maskRow);
            ArrayPool<byte>.Shared.Return(outRow);
        }
    }

    private static BinaryApplyResult ApplyFloat32(
        Mat gray, double threshold, byte foreground, bool invert, Mat? mask, CancellationToken cancellationToken)
    {
        var rows = gray.Rows;
        var cols = gray.Cols;
        var output = new Mat(rows, cols, MatType.CV_8UC1);
        var grayRow = ArrayPool<float>.Shared.Rent(cols);
        var maskRow = mask is null ? null : ArrayPool<byte>.Shared.Rent(cols);
        var outRow = ArrayPool<byte>.Shared.Rent(cols);
        try
        {
            long foregroundPixels = 0, valid = 0, nonFinite = 0;
            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(gray.Ptr(y), grayRow, 0, cols);
                if (maskRow is not null) Marshal.Copy(mask!.Ptr(y), maskRow, 0, cols);
                for (var x = 0; x < cols; x++)
                {
                    byte dst = 0;
                    if (maskRow is null || maskRow[x] != 0)
                    {
                        var value = grayRow[x];
                        if (!float.IsFinite(value))
                        {
                            // NaN/Inf 永远是背景：反转模式也不能把它们变成前景。
                            nonFinite++;
                        }
                        else
                        {
                            valid++;
                            if (invert ? value <= threshold : value > threshold)
                            {
                                dst = foreground;
                                foregroundPixels++;
                            }
                        }
                    }
                    outRow[x] = dst;
                }
                Marshal.Copy(outRow, 0, output.Ptr(y), cols);
            }
            return new BinaryApplyResult(output, foregroundPixels, valid, nonFinite);
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(grayRow);
            if (maskRow is not null) ArrayPool<byte>.Shared.Return(maskRow);
            ArrayPool<byte>.Shared.Return(outRow);
        }
    }

    private static void ValidateSingleChannel(Mat gray, MatType depth, string operation)
    {
        if (gray.Empty()) throw new InvalidOperationException($"{operation} requires a non-empty image.");
        if (gray.Channels() != 1)
            throw new InvalidOperationException($"{operation} requires a single-channel grayscale image; received {gray.Channels()} channels.");
        if (gray.Depth() != depth)
            throw new InvalidOperationException($"{operation} requires {depth}; received {gray.Depth()}.");
    }

    private static void ValidateMask(Mat gray, Mat? mask)
    {
        if (mask is null || mask.Empty()) return;
        if (mask.Depth() != MatType.CV_8U || mask.Channels() != 1 || mask.Rows != gray.Rows || mask.Cols != gray.Cols)
            throw new InvalidOperationException(
                $"Native threshold mask must be an 8-bit single-channel image matching the input size {gray.Width}x{gray.Height}; received {mask.Width}x{mask.Height} depth {mask.Depth()} channels {mask.Channels()}.");
    }
}
