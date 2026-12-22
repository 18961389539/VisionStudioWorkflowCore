using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Fusion;

public sealed record SpecularFusionResult(
    Mat Fused,
    Mat SourceIndexMap,
    Mat ValidMask,
    double SaturatedRatioBefore,
    double SaturatedRatioAfter,
    long UnrecoverableArea) : IDisposable
{
    public void Dispose()
    {
        Fused.Dispose();
        SourceIndexMap.Dispose();
        ValidMask.Dispose();
    }
}

public static class SpecularFusion
{
    public static SpecularFusionResult Fuse(
        IReadOnlyList<Mat> frames,
        Mat? domainMask = null,
        double saturationThreshold = 250.0,
        double underexposureThreshold = 5.0,
        IReadOnlyList<string>? partIds = null,
        CancellationToken cancellationToken = default)
    {
        if (frames.Count < 2)
            throw new ArgumentException("SpecularFusion requires at least 2 frames.");

        if (partIds is not null && partIds.Count > 1)
        {
            var firstPart = partIds[0]?.Trim();
            if (!string.IsNullOrEmpty(firstPart))
            {
                for (var i = 1; i < partIds.Count; i++)
                {
                    if (!string.Equals(firstPart, partIds[i]?.Trim(), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"SpecularFusion rejected: mixed part IDs '{firstPart}' and '{partIds[i]}'.");
                }
            }
        }

        var rows = frames[0].Rows;
        var cols = frames[0].Cols;
        var channels = frames[0].Channels();
        var depth = frames[0].Depth();
        var maxScale = depth == MatType.CV_16U ? 65535.0 : 255.0;
        var satThresh = depth == MatType.CV_16U && saturationThreshold <= 255.0
            ? saturationThreshold / 255.0 * 65535.0
            : saturationThreshold;
        var underThresh = depth == MatType.CV_16U && underexposureThreshold <= 255.0
            ? underexposureThreshold / 255.0 * 65535.0
            : underexposureThreshold;

        // Convert frames to float32 grayscale for sharpness/exposure reliability scoring
        var floatFrames = new List<Mat>(frames.Count);
        var sharpnessMaps = new List<Mat>(frames.Count);
        try
        {
            for (var i = 0; i < frames.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var f = frames[i];
                if (f.Rows != rows || f.Cols != cols || f.Channels() != channels || f.Depth() != depth)
                    throw new ArgumentException("All frames must have identical size, channels, and depth.");

                var f32 = new Mat();
                f.ConvertTo(f32, MatType.CV_32F);
                floatFrames.Add(f32);

                using var gray = new Mat();
                if (channels == 1) f32.CopyTo(gray);
                else Cv2.CvtColor(f32, gray, channels == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);

                using var lap = new Mat();
                Cv2.Laplacian(gray, lap, MatType.CV_32F, 3);
                using var absLap = new Mat();
                Cv2.Absdiff(lap, Scalar.All(0), absLap);
                var sharp = new Mat();
                Cv2.GaussianBlur(absLap, sharp, new Size(5, 5), 0);
                sharpnessMaps.Add(sharp);
            }

            var fusedF32 = new Mat(rows, cols, MatType.CV_32FC(channels), Scalar.All(0));
            var sourceIndexMap = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));
            var validMask = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));

            long totalMaskPixels = 0;
            long satBeforeCount = 0;
            long totalSamplesBefore = 0;
            long satAfterCount = 0;
            long unrecoverable = 0;

            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (var x = 0; x < cols; x++)
                {
                    if (domainMask is not null && domainMask.At<byte>(y, x) == 0) continue;
                    totalMaskPixels++;

                    var weightSum = 0.0;
                    var bestWeight = -1.0;
                    var bestIdx = 0;
                    var acc0 = 0.0;
                    var acc1 = 0.0;
                    var acc2 = 0.0;
                    var acc3 = 0.0;
                    var validCount = 0;

                    for (var k = 0; k < frames.Count; k++)
                    {
                        totalSamplesBefore++;
                        var ff = floatFrames[k];
                        double maxChVal;
                        double minChVal;
                        double v0 = 0, v1 = 0, v2 = 0, v3 = 0;

                        if (channels == 1)
                        {
                            v0 = ff.At<float>(y, x);
                            maxChVal = minChVal = v0;
                        }
                        else if (channels == 3)
                        {
                            var px = ff.At<Vec3f>(y, x);
                            v0 = px.Item0; v1 = px.Item1; v2 = px.Item2;
                            maxChVal = Math.Max(v0, Math.Max(v1, v2));
                            minChVal = Math.Min(v0, Math.Min(v1, v2));
                        }
                        else
                        {
                            var px = ff.At<Vec4f>(y, x);
                            v0 = px.Item0; v1 = px.Item1; v2 = px.Item2; v3 = px.Item3;
                            maxChVal = Math.Max(Math.Max(v0, v1), Math.Max(v2, v3));
                            minChVal = Math.Min(Math.Min(v0, v1), Math.Min(v2, v3));
                        }

                        var isSat = maxChVal >= satThresh;
                        if (isSat) satBeforeCount++;
                        var isUnder = minChVal <= underThresh;
                        if (isSat || isUnder) continue;

                        validCount++;
                        var normMid = 1.0 - Math.Abs((maxChVal / maxScale) - 0.5) * 1.4;
                        var brightnessWeight = Math.Clamp(normMid, 0.1, 1.0);
                        var sharp = 1.0 + sharpnessMaps[k].At<float>(y, x) / (maxScale * 0.05);
                        var w = brightnessWeight * sharp;

                        weightSum += w;
                        if (w > bestWeight)
                        {
                            bestWeight = w;
                            bestIdx = k;
                        }

                        acc0 += w * v0;
                        if (channels >= 3) { acc1 += w * v1; acc2 += w * v2; }
                        if (channels == 4) acc3 += w * v3;
                    }

                    if (validCount == 0 || weightSum <= 1e-12)
                    {
                        unrecoverable++;
                        satAfterCount++;
                        // Keep validMask=0; do NOT mark saturated regions as valid
                        continue;
                    }

                    validMask.Set(y, x, (byte)255);
                    sourceIndexMap.Set(y, x, (byte)Math.Min(255, bestIdx));
                    var invW = 1.0 / weightSum;
                    if (channels == 1)
                    {
                        fusedF32.Set(y, x, (float)(acc0 * invW));
                    }
                    else if (channels == 3)
                    {
                        fusedF32.Set(y, x, new Vec3f((float)(acc0 * invW), (float)(acc1 * invW), (float)(acc2 * invW)));
                    }
                    else
                    {
                        fusedF32.Set(y, x, new Vec4f((float)(acc0 * invW), (float)(acc1 * invW), (float)(acc2 * invW), (float)(acc3 * invW)));
                    }
                }
            }

            var fusedOut = new Mat();
            fusedF32.ConvertTo(fusedOut, frames[0].Type());
            fusedF32.Dispose();

            var satBeforeRatio = totalSamplesBefore > 0 ? (double)satBeforeCount / totalSamplesBefore : 0.0;
            var satAfterRatio = totalMaskPixels > 0 ? (double)satAfterCount / totalMaskPixels : 0.0;

            return new SpecularFusionResult(
                Fused: fusedOut,
                SourceIndexMap: sourceIndexMap,
                ValidMask: validMask,
                SaturatedRatioBefore: satBeforeRatio,
                SaturatedRatioAfter: satAfterRatio,
                UnrecoverableArea: unrecoverable);
        }
        finally
        {
            foreach (var m in floatFrames) m.Dispose();
            foreach (var s in sharpnessMaps) s.Dispose();
        }
    }
}
