using System.Buffers;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class ImageFusionAlgorithms
{
    internal sealed record FuseResult(
        Mat Output,
        double[] EffectiveWeights,
        long OverflowPixelCount,
        double ClippedRatio) : IDisposable
    {
        public void Dispose() => Output.Dispose();
    }

    internal static Mat Fuse(List<VisionImage> images, string mode, CancellationToken cancellationToken)
    {
        using var res = FuseEx(images, mode, null, true, "abs", null, MatType.CV_8U, cancellationToken);
        return res.Output.Clone();
    }

    internal static FuseResult FuseEx(
        List<VisionImage> images,
        string mode,
        double[]? weights,
        bool normalizeWeights,
        string diffMode,
        Mat? mask,
        int targetDepth,
        CancellationToken cancellationToken)
    {
        var count = images.Count;
        double[] effectiveWeights;
        Mat raw;

        switch (mode)
        {
            case "min":
                effectiveWeights = Enumerable.Repeat(1.0 / count, count).ToArray();
                raw = Fold(images, (left, right, output) => Cv2.Min(left, right, output));
                break;
            case "max":
                effectiveWeights = Enumerable.Repeat(1.0 / count, count).ToArray();
                raw = Fold(images, (left, right, output) => Cv2.Max(left, right, output));
                break;
            case "median":
                effectiveWeights = Enumerable.Repeat(1.0 / count, count).ToArray();
                raw = Median(images, cancellationToken);
                break;
            case "weighted":
                effectiveWeights = ResolveWeights(count, weights, normalizeWeights);
                raw = WeightedSum(images, effectiveWeights);
                break;
            case "diff":
                effectiveWeights = new double[count];
                effectiveWeights[0] = 1.0;
                for (var i = 1; i < count; i++) effectiveWeights[i] = -1.0 / (count - 1);
                raw = Diff(images, diffMode);
                break;
            default: // "mean"
                effectiveWeights = Enumerable.Repeat(1.0 / count, count).ToArray();
                raw = Mean(images);
                break;
        }

        try
        {
            var (overflowCount, clippedRatio) = MeasureOverflow(raw, targetDepth);
            var targetType = MatType.MakeType(targetDepth, raw.Channels());
            var converted = new Mat();
            try
            {
                if (raw.Type() == targetType)
                    raw.CopyTo(converted);
                else
                    raw.ConvertTo(converted, targetType);

                if (mask is not null)
                {
                    using var zero = new Mat(converted.Size(), converted.Type(), Scalar.All(0));
                    using var masked = new Mat();
                    zero.CopyTo(masked);
                    converted.CopyTo(masked, mask);
                    masked.CopyTo(converted);
                }

                return new FuseResult(converted, effectiveWeights, overflowCount, clippedRatio);
            }
            catch
            {
                converted.Dispose();
                throw;
            }
        }
        finally
        {
            raw.Dispose();
        }
    }

    private static double[] ResolveWeights(int count, double[]? weights, bool normalizeWeights)
    {
        if (weights is null || weights.Length == 0)
            return Enumerable.Repeat(1.0 / count, count).ToArray();
        if (weights.Length != count)
            throw new InvalidOperationException($"image.fuse weights count ({weights.Length}) must match input image count ({count}).");
        for (var i = 0; i < count; i++)
        {
            if (!double.IsFinite(weights[i]))
                throw new InvalidOperationException($"image.fuse weight[{i}] must be finite.");
        }
        if (!normalizeWeights)
            return (double[])weights.Clone();

        var sum = weights.Sum();
        if (Math.Abs(sum) < 1e-12)
            throw new InvalidOperationException("image.fuse weights sum must be non-zero when normalizeWeights=true.");
        return weights.Select(w => w / sum).ToArray();
    }

    private static Mat WeightedSum(List<VisionImage> images, double[] weights)
    {
        var depth = images[0].Mat.Depth();
        var accDepth = (depth == MatType.CV_64F || depth == MatType.CV_32F || depth == MatType.CV_32S)
            ? MatType.CV_64F
            : MatType.CV_32F;
        using var accumulator = new Mat();
        images[0].Mat.ConvertTo(accumulator, accDepth, weights[0]);
        for (var index = 1; index < images.Count; index++)
        {
            using var weighted = new Mat();
            images[index].Mat.ConvertTo(weighted, accDepth, weights[index]);
            Cv2.Add(accumulator, weighted, accumulator);
        }
        return accumulator.Clone();
    }

    private static Mat Diff(List<VisionImage> images, string diffMode)
    {
        using var first = new Mat();
        images[0].Mat.ConvertTo(first, MatType.CV_64F);

        using var reference = new Mat();
        if (images.Count == 2)
        {
            images[1].Mat.ConvertTo(reference, MatType.CV_64F);
        }
        else
        {
            var weight = 1.0 / (images.Count - 1);
            images[1].Mat.ConvertTo(reference, MatType.CV_64F, weight);
            for (var i = 2; i < images.Count; i++)
            {
                using var part = new Mat();
                images[i].Mat.ConvertTo(part, MatType.CV_64F, weight);
                Cv2.Add(reference, part, reference);
            }
        }

        var result = new Mat();
        try
        {
            if (diffMode == "signed")
                Cv2.Subtract(first, reference, result);
            else
                Cv2.Absdiff(first, reference, result);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static (long OverflowCount, double ClippedRatio) MeasureOverflow(Mat raw, int targetDepth)
    {
        if (raw.Empty()) return (0, 0);
        double minVal, maxVal;
        if (targetDepth == MatType.CV_8U) { minVal = 0; maxVal = 255; }
        else if (targetDepth == MatType.CV_16U) { minVal = 0; maxVal = 65535; }
        else if (targetDepth == MatType.CV_16S) { minVal = short.MinValue; maxVal = short.MaxValue; }
        else if (targetDepth == MatType.CV_32S) { minVal = int.MinValue; maxVal = int.MaxValue; }
        else return (0, 0);

        using var flat = raw.Channels() == 1 ? null : raw.Reshape(1);
        var src = flat ?? raw;
        using var low = new Mat();
        using var high = new Mat();
        using var oob = new Mat();
        Cv2.Compare(src, new Scalar(minVal), low, CmpTypes.LT);
        Cv2.Compare(src, new Scalar(maxVal), high, CmpTypes.GT);
        Cv2.BitwiseOr(low, high, oob);
        var overflowCount = (long)Cv2.CountNonZero(oob);
        var total = (long)src.Rows * src.Cols;
        return (overflowCount, total > 0 ? (double)overflowCount / total : 0.0);
    }

    private static Mat Mean(List<VisionImage> images)
    {
        using var accumulator = new Mat();
        if (images[0].Mat.Depth() == MatType.CV_64F || images[0].Mat.Depth() == MatType.CV_32F ||
            images[0].Mat.Depth() == MatType.CV_32S)
        {
            var weight = 1.0 / images.Count;
            images[0].Mat.ConvertTo(accumulator, MatType.CV_64F, weight);
            for (var index = 1; index < images.Count; index++)
            {
                using var weighted = new Mat();
                images[index].Mat.ConvertTo(weighted, MatType.CV_64F, weight);
                Cv2.Add(accumulator, weighted, accumulator);
            }
            return accumulator.Clone();
        }

        images[0].Mat.ConvertTo(accumulator, MatType.CV_32F);
        for (var index = 1; index < images.Count; index++)
        {
            using var current = new Mat();
            images[index].Mat.ConvertTo(current, MatType.CV_32F);
            Cv2.Add(accumulator, current, accumulator);
        }
        Cv2.Multiply(accumulator, 1.0 / images.Count, accumulator);
        return accumulator.Clone();
    }

    private static Mat Fold(List<VisionImage> images, Action<Mat, Mat, Mat> combine)
    {
        var output = images[0].Mat.Clone();
        try
        {
            for (var index = 1; index < images.Count; index++)
            {
                var next = new Mat();
                try { combine(output, images[index].Mat, next); }
                catch { next.Dispose(); throw; }
                output.Dispose();
                output = next;
            }
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private static Mat Median(List<VisionImage> images, CancellationToken cancellationToken)
    {
        var reference = images[0].Mat;
        if (reference.Depth() != MatType.CV_8U)
            throw new InvalidOperationException(
                $"image.fuse median supports 8-bit images only; received {reference.Depth()}. Use mean/min/max for 16-bit data.");

        var rows = reference.Rows;
        var cols = reference.Cols;
        var channels = reference.Channels();
        var planes = new List<Mat[]>(images.Count);
        var outputPlanes = new Mat[channels];
        try
        {
            foreach (var image in images) planes.Add(Cv2.Split(image.Mat));
            for (var channel = 0; channel < channels; channel++)
            {
                var outputPlane = outputPlanes[channel] = new Mat(rows, cols, MatType.CV_8UC1);
                var medianIndex = images.Count / 2;
                var evenCount = images.Count % 2 == 0;
                Parallel.For(0, rows, new ParallelOptions { CancellationToken = cancellationToken },
                    () => new MedianRowBuffers(images.Count, cols),
                    (y, _, local) =>
                    {
                        for (var index = 0; index < images.Count; index++)
                            Marshal.Copy(planes[index][channel].Ptr(y), local.Samples[index], 0, cols);
                        var output = local.Output;
                        for (var x = 0; x < cols; x++)
                        {
                            for (var index = 0; index < images.Count; index++)
                                local.Sort[index] = local.Samples[index][x];
                            SortBytes(local.Sort);
                            output[x] = evenCount
                                ? (byte)((local.Sort[medianIndex - 1] + local.Sort[medianIndex]) / 2)
                                : local.Sort[medianIndex];
                        }
                        Marshal.Copy(output, 0, outputPlane.Ptr(y), cols);
                        return local;
                    },
                    local => local.Dispose());
            }

            var output = new Mat();
            try { Cv2.Merge(outputPlanes, output); return output; }
            catch { output.Dispose(); throw; }
        }
        finally
        {
            foreach (var plane in planes)
                foreach (var channel in plane) channel.Dispose();
            foreach (var plane in outputPlanes) plane?.Dispose();
        }
    }

    /// <summary>Per-worker row buffers: one managed copy per image row instead of one native call per pixel.</summary>
    private sealed class MedianRowBuffers : IDisposable
    {
        public byte[][] Samples { get; }
        public byte[] Output { get; }
        public byte[] Sort { get; }

        public MedianRowBuffers(int sampleCount, int cols)
        {
            Samples = new byte[sampleCount][];
            for (var index = 0; index < sampleCount; index++)
                Samples[index] = ArrayPool<byte>.Shared.Rent(cols);
            Output = ArrayPool<byte>.Shared.Rent(cols);
            Sort = new byte[sampleCount];
        }

        public void Dispose()
        {
            foreach (var sample in Samples) ArrayPool<byte>.Shared.Return(sample);
            ArrayPool<byte>.Shared.Return(Output);
        }
    }

    private static void SortBytes(byte[] values)
    {
        // 常规 2..8 路用插入排序；FrameSet 可到 64 路，改用框架排序避免每像素 O(N²)。
        if (values.Length > 16)
        {
            Array.Sort(values);
            return;
        }
        for (var index = 1; index < values.Length; index++)
        {
            var current = values[index];
            var cursor = index - 1;
            while (cursor >= 0 && values[cursor] > current)
            {
                values[cursor + 1] = values[cursor];
                cursor--;
            }
            values[cursor + 1] = current;
        }
    }
}
