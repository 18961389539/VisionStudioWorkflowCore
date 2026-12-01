using System.Buffers;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Engine.Algorithms;

internal static class ColorClassificationAlgorithms
{
    internal readonly record struct ColorClassStat(
        int Index, string Name, long PixelCount, double Ratio,
        double C0, double C1, double C2, string ColorHex, double? Tolerance);

    internal readonly record struct ReferenceTarget(string Name, Vec3f Color, double ToleranceSquared, double Tolerance);

    internal static ClassificationResult Cluster(Mat colors, Mat? mask, string colorSpace,
        int clusterCount, int stride, int maxSamples, CancellationToken cancellationToken)
    {
        var sampleCount = CountSamples(colors, mask, stride, cancellationToken);
        if (sampleCount < clusterCount)
            throw new InvalidOperationException(
                $"color.classify needs at least {clusterCount} sampled pixels for K-means but found {sampleCount}; lower sampleStride or clusterCount.");
        if (sampleCount > maxSamples)
            throw new InvalidOperationException(
                $"color.classify would sample {sampleCount} pixels above maxSamples={maxSamples}; increase sampleStride or maxSamples instead of silently truncating.");

        using var samples = new Mat(sampleCount, 3, MatType.CV_32F);
        FillSamples(colors, mask, stride, samples, cancellationToken);
        using var labels = new Mat(sampleCount, 1, MatType.CV_32S);
        InitializeLabels(samples, labels, clusterCount, colorSpace);
        cancellationToken.ThrowIfCancellationRequested();

        using var centers = new Mat();
        var criteria = new TermCriteria(CriteriaTypes.MaxIter | CriteriaTypes.Eps, 100, colorSpace == "lab" ? 0.2 : 1.0);
        Cv2.Kmeans(samples, clusterCount, labels, criteria, 1, KMeansFlags.UseInitialLabels, centers);
        cancellationToken.ThrowIfCancellationRequested();
        var sortedCenters = ReadAndSortCenters(centers, clusterCount, colorSpace);

        var labelMap = new Mat(colors.Rows, colors.Cols, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            var counts = new long[clusterCount + 1];
            var roiPixels = AssignClusterLabels(colors, mask, labelMap, sortedCenters, counts, cancellationToken);
            var stats = new List<ColorClassStat>(clusterCount);
            for (var index = 0; index < clusterCount; index++)
            {
                var center = sortedCenters[index];
                stats.Add(new ColorClassStat(index + 1, $"cluster-{index + 1}", counts[index + 1],
                    roiPixels == 0 ? 0 : counts[index + 1] / (double)roiPixels,
                    center.Item0, center.Item1, center.Item2,
                    ToHex(colorSpace, center.Item0, center.Item1, center.Item2), null));
            }
            return new ClassificationResult(labelMap, stats, roiPixels, 0, sampleCount, Dominant(stats));
        }
        catch
        {
            labelMap.Dispose();
            throw;
        }
    }

    internal static ClassificationResult ClassifyReferences(Mat colors, Mat? mask, string colorSpace,
        List<ReferenceTarget> targets, CancellationToken cancellationToken)
    {
        var labelMap = new Mat(colors.Rows, colors.Cols, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            var counts = new long[targets.Count + 1];
            var (roiPixels, unmatched) = AssignReferenceLabels(colors, mask, labelMap, targets, counts, cancellationToken);
            var stats = new List<ColorClassStat>(targets.Count);
            for (var index = 0; index < targets.Count; index++)
            {
                var target = targets[index];
                stats.Add(new ColorClassStat(index + 1, target.Name, counts[index + 1],
                    roiPixels == 0 ? 0 : counts[index + 1] / (double)roiPixels,
                    target.Color.Item0, target.Color.Item1, target.Color.Item2,
                    ToHex(colorSpace, target.Color.Item0, target.Color.Item1, target.Color.Item2), target.Tolerance));
            }
            return new ClassificationResult(labelMap, stats, roiPixels, unmatched, 0, Dominant(stats));
        }
        catch
        {
            labelMap.Dispose();
            throw;
        }
    }

    internal static Mat ToColorSpace(Mat source, string colorSpace, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var bgr = new Mat();
        switch (source.Channels())
        {
            case 3:
                source.CopyTo(bgr);
                break;
            case 1:
                Cv2.CvtColor(source, bgr, ColorConversionCodes.GRAY2BGR);
                break;
            case 4:
                Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
                break;
            default:
                throw new InvalidOperationException($"color.classify supports 1, 3, or 4 channel images; received {source.Channels()}.");
        }
        using var rgb = new Mat();
        Cv2.CvtColor(bgr, rgb, ColorConversionCodes.BGR2RGB);
        var result = new Mat();
        try
        {
            if (colorSpace == "rgb")
            {
                rgb.ConvertTo(result, MatType.CV_32FC3);
                return result;
            }
            using var rgbFloat = new Mat();
            rgb.ConvertTo(rgbFloat, MatType.CV_32FC3, 1d / 255d);
            Cv2.CvtColor(rgbFloat, result, ColorConversionCodes.RGB2Lab);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static int CountSamples(Mat colors, Mat? mask, int stride, CancellationToken cancellationToken)
    {
        var rows = colors.Rows;
        var cols = colors.Cols;
        // 无 ROI 时样本数可以直接算出来，不需要遍历整图。
        if (mask is null)
            return ((rows + stride - 1) / stride) * ((cols + stride - 1) / stride);

        var maskRow = ArrayPool<byte>.Shared.Rent(cols);
        try
        {
            var count = 0;
            for (var y = 0; y < rows; y += stride)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(mask.Ptr(y), maskRow, 0, cols);
                for (var x = 0; x < cols; x += stride)
                    if (maskRow[x] != 0) count++;
            }
            return count;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(maskRow);
        }
    }

    private static void FillSamples(Mat colors, Mat? mask, int stride, Mat samples, CancellationToken cancellationToken)
    {
        var rows = colors.Rows;
        var cols = colors.Cols;
        var rowFloats = cols * 3;
        var colorRow = ArrayPool<float>.Shared.Rent(rowFloats);
        var maskRow = mask is null ? null : ArrayPool<byte>.Shared.Rent(cols);
        var sampleValues = ArrayPool<float>.Shared.Rent(samples.Rows * 3);
        try
        {
            var sample = 0;
            for (var y = 0; y < rows; y += stride)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(colors.Ptr(y), colorRow, 0, rowFloats);
                if (maskRow is not null) Marshal.Copy(mask!.Ptr(y), maskRow, 0, cols);
                for (var x = 0; x < cols; x += stride)
                {
                    if (maskRow is not null && maskRow[x] == 0) continue;
                    var source = x * 3;
                    var target = sample * 3;
                    sampleValues[target] = colorRow[source];
                    sampleValues[target + 1] = colorRow[source + 1];
                    sampleValues[target + 2] = colorRow[source + 2];
                    sample++;
                }
            }
            if (sample != samples.Rows)
                throw new InvalidOperationException("color.classify sampled pixel count changed while filling the K-means matrix.");
            Marshal.Copy(sampleValues, 0, samples.Data, sample * 3);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(colorRow);
            if (maskRow is not null) ArrayPool<byte>.Shared.Return(maskRow);
            ArrayPool<float>.Shared.Return(sampleValues);
        }
    }

    private static void InitializeLabels(Mat samples, Mat labels, int clusterCount, string colorSpace)
    {
        var count = samples.Rows;
        var values = ArrayPool<float>.Shared.Rent(count * 3);
        var order = ArrayPool<int>.Shared.Rent(count);
        var labelValues = ArrayPool<int>.Shared.Rent(count);
        try
        {
            Marshal.Copy(samples.Data, values, 0, count * 3);
            for (var index = 0; index < count; index++) order[index] = index;
            Array.Sort(order, 0, count, Comparer<int>.Create((left, right) =>
            {
                var l = left * 3;
                var r = right * 3;
                var comparison = CompareColor(values[l], values[l + 1], values[l + 2],
                    values[r], values[r + 1], values[r + 2]);
                return comparison != 0 ? comparison : left.CompareTo(right);
            }));
            for (var rank = 0; rank < count; rank++)
                labelValues[order[rank]] = rank % clusterCount;
            Marshal.Copy(labelValues, 0, labels.Data, count);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(values);
            ArrayPool<int>.Shared.Return(order);
            ArrayPool<int>.Shared.Return(labelValues);
        }
    }

    private static Vec3f[] ReadAndSortCenters(Mat centers, int clusterCount, string colorSpace)
    {
        var values = new Vec3f[clusterCount];
        for (var index = 0; index < clusterCount; index++)
        {
            var center = new Vec3f(centers.At<float>(index, 0), centers.At<float>(index, 1), centers.At<float>(index, 2));
            if (!float.IsFinite(center.Item0) || !float.IsFinite(center.Item1) || !float.IsFinite(center.Item2))
                throw new InvalidOperationException("color.classify K-means produced an empty cluster; lower clusterCount or increase sampleStride coverage.");
            values[index] = center;
        }
        var indexed = values.Select((value, index) => (Value: value, Index: index)).ToArray();
        Array.Sort(indexed, (left, right) =>
        {
            var comparison = CompareColor(left.Value.Item0, left.Value.Item1, left.Value.Item2,
                right.Value.Item0, right.Value.Item1, right.Value.Item2);
            return comparison != 0 ? comparison : left.Index.CompareTo(right.Index);
        });
        return indexed.Select(item => item.Value).ToArray();
    }

    private static long AssignClusterLabels(
        Mat colors, Mat? mask, Mat labelMap, Vec3f[] centers, long[] counts, CancellationToken cancellationToken)
    {
        var rows = colors.Rows;
        var cols = colors.Cols;
        var rowFloats = cols * 3;
        long roiPixels = 0;
        Parallel.For(0, rows, new ParallelOptions { CancellationToken = cancellationToken },
            () => new RowAssignmentBuffers(rowFloats, cols, centers.Length + 1, mask is not null),
            (y, _, local) =>
            {
                Marshal.Copy(colors.Ptr(y), local.Colors, 0, rowFloats);
                if (local.Mask is not null) Marshal.Copy(mask!.Ptr(y), local.Mask, 0, cols);
                var labels = local.Labels;
                for (var x = 0; x < cols; x++)
                {
                    if (local.Mask is not null && local.Mask[x] == 0) continue;
                    local.RoiPixels++;
                    var offset = x * 3;
                    var c0 = local.Colors[offset];
                    var c1 = local.Colors[offset + 1];
                    var c2 = local.Colors[offset + 2];
                    var best = 0;
                    var bestDistance = double.MaxValue;
                    for (var index = 0; index < centers.Length; index++)
                    {
                        var center = centers[index];
                        var d0 = (double)c0 - center.Item0;
                        var d1 = (double)c1 - center.Item1;
                        var d2 = (double)c2 - center.Item2;
                        var distance = d0 * d0 + d1 * d1 + d2 * d2;
                        if (distance >= bestDistance) continue;
                        bestDistance = distance;
                        best = index;
                    }
                    labels[x] = (byte)(best + 1);
                    local.Counts[best + 1]++;
                }
                Marshal.Copy(labels, 0, labelMap.Ptr(y), cols);
                return local;
            },
            local =>
            {
                local.Dispose();
                lock (counts)
                {
                    for (var index = 0; index < counts.Length; index++) counts[index] += local.Counts[index];
                    roiPixels += local.RoiPixels;
                }
            });
        return roiPixels;
    }

    private static (long RoiPixels, long Unmatched) AssignReferenceLabels(
        Mat colors, Mat? mask, Mat labelMap, List<ReferenceTarget> targets, long[] counts, CancellationToken cancellationToken)
    {
        var rows = colors.Rows;
        var cols = colors.Cols;
        var rowFloats = cols * 3;
        long roiPixels = 0;
        long unmatchedPixels = 0;
        Parallel.For(0, rows, new ParallelOptions { CancellationToken = cancellationToken },
            () => new RowAssignmentBuffers(rowFloats, cols, targets.Count + 1, mask is not null),
            (y, _, local) =>
            {
                Marshal.Copy(colors.Ptr(y), local.Colors, 0, rowFloats);
                if (local.Mask is not null) Marshal.Copy(mask!.Ptr(y), local.Mask, 0, cols);
                var labels = local.Labels;
                for (var x = 0; x < cols; x++)
                {
                    if (local.Mask is not null && local.Mask[x] == 0) continue;
                    local.RoiPixels++;
                    var offset = x * 3;
                    var c0 = local.Colors[offset];
                    var c1 = local.Colors[offset + 1];
                    var c2 = local.Colors[offset + 2];
                    var best = -1;
                    var bestDistance = double.MaxValue;
                    for (var index = 0; index < targets.Count; index++)
                    {
                        var target = targets[index];
                        var d0 = (double)c0 - target.Color.Item0;
                        var d1 = (double)c1 - target.Color.Item1;
                        var d2 = (double)c2 - target.Color.Item2;
                        var distance = d0 * d0 + d1 * d1 + d2 * d2;
                        if (distance > target.ToleranceSquared || distance >= bestDistance) continue;
                        bestDistance = distance;
                        best = index;
                    }
                    if (best < 0)
                    {
                        local.UnmatchedPixels++;
                        continue;
                    }
                    labels[x] = (byte)(best + 1);
                    local.Counts[best + 1]++;
                }
                Marshal.Copy(labels, 0, labelMap.Ptr(y), cols);
                return local;
            },
            local =>
            {
                local.Dispose();
                lock (counts)
                {
                    for (var index = 0; index < counts.Length; index++) counts[index] += local.Counts[index];
                    roiPixels += local.RoiPixels;
                    unmatchedPixels += local.UnmatchedPixels;
                }
            });
        return (roiPixels, unmatchedPixels);
    }

    /// <summary>Per-worker row buffers: managed copies avoid one native transition per pixel.</summary>
    private sealed class RowAssignmentBuffers : IDisposable
    {
        public float[] Colors { get; }
        public byte[]? Mask { get; }
        public byte[] Labels { get; }
        public long[] Counts { get; }
        public long RoiPixels;
        public long UnmatchedPixels;

        public RowAssignmentBuffers(int rowFloats, int cols, int countSlots, bool withMask)
        {
            Colors = ArrayPool<float>.Shared.Rent(rowFloats);
            Mask = withMask ? ArrayPool<byte>.Shared.Rent(cols) : null;
            Labels = ArrayPool<byte>.Shared.Rent(cols);
            Counts = new long[countSlots];
        }

        public void Dispose()
        {
            ArrayPool<float>.Shared.Return(Colors);
            if (Mask is not null) ArrayPool<byte>.Shared.Return(Mask);
            ArrayPool<byte>.Shared.Return(Labels);
        }
    }

    /// <summary>Deterministic channel-lexicographic order (R,G,B or L,a,b); equal sums no longer alias.</summary>
    private static int CompareColor(float l0, float l1, float l2, float r0, float r1, float r2)
    {
        var comparison = l0.CompareTo(r0);
        if (comparison != 0) return comparison;
        comparison = l1.CompareTo(r1);
        return comparison != 0 ? comparison : l2.CompareTo(r2);
    }

    private static int Dominant(List<ColorClassStat> stats)
    {
        var best = 0L;
        var index = 0;
        foreach (var stat in stats)
        {
            if (stat.PixelCount <= best) continue;
            best = stat.PixelCount;
            index = stat.Index;
        }
        return index;
    }

    private static string ToHex(string colorSpace, double c0, double c1, double c2)
    {
        if (colorSpace == "rgb")
            return $"#{ClampByte(c0):X2}{ClampByte(c1):X2}{ClampByte(c2):X2}";
        using var lab = new Mat(1, 1, MatType.CV_32FC3);
        lab.Set(0, 0, new Vec3f((float)c0, (float)c1, (float)c2));
        using var rgb = new Mat();
        Cv2.CvtColor(lab, rgb, ColorConversionCodes.Lab2RGB);
        using var rgb8 = new Mat();
        rgb.ConvertTo(rgb8, MatType.CV_8UC3, 255);
        var value = rgb8.At<Vec3b>(0, 0);
        return $"#{value.Item0:X2}{value.Item1:X2}{value.Item2:X2}";
    }

    private static byte ClampByte(double value) =>
        (byte)Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 255);

    internal sealed record ClassificationResult(
        Mat LabelMap, List<ColorClassStat> Stats, long RoiPixels, long UnmatchedPixels, int SampleCount, int DominantClass);
}
