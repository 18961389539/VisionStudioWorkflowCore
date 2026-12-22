using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Fusion;

public sealed record FocusStackResult(
    Mat Fused,
    Mat FocusIndexMap,
    Mat ConfidenceMap,
    Mat InvalidMask) : IDisposable
{
    public void Dispose()
    {
        Fused.Dispose();
        FocusIndexMap.Dispose();
        ConfidenceMap.Dispose();
        InvalidMask.Dispose();
    }
}

public static class FocusStackFusion
{
    public static FocusStackResult Fuse(
        IReadOnlyList<Mat> frames,
        Mat? domainMask = null,
        double noiseThreshold = 5.0,
        bool alignScaleShift = true,
        CancellationToken cancellationToken = default)
    {
        if (frames.Count < 2)
            throw new ArgumentException("FocusStackFusion requires at least 2 frames.");

        var rows = frames[0].Rows;
        var cols = frames[0].Cols;
        var channels = frames[0].Channels();
        var depth = frames[0].Depth();

        var alignedFloatFrames = new List<Mat>(frames.Count);
        var focusScores = new List<Mat>(frames.Count);

        try
        {
            using var refGray = ToGray32F(frames[0]);

            for (var i = 0; i < frames.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var f = frames[i];
                if (f.Rows != rows || f.Cols != cols || f.Channels() != channels || f.Depth() != depth)
                    throw new ArgumentException("All focus stack frames must have identical size, channels, and depth.");

                var f32 = new Mat();
                f.ConvertTo(f32, MatType.CV_32F);

                if (i > 0 && alignScaleShift)
                {
                    using var curGray = ToGray32F(f);
                    using var hanning = new Mat();
                    Cv2.CreateHanningWindow(hanning, new Size(cols, rows), MatType.CV_32FC1);
                    var shift = Cv2.PhaseCorrelate(refGray, curGray, hanning, out var resp);
                    if (double.IsFinite(shift.X) && double.IsFinite(shift.Y) && resp > 0.1
                        && Math.Abs(shift.X) <= 10 && Math.Abs(shift.Y) <= 10
                        && (Math.Abs(shift.X) > 0.05 || Math.Abs(shift.Y) > 0.05))
                    {
                        using var warp = new Mat(2, 3, MatType.CV_64FC1);
                        warp.Set(0, 0, 1.0); warp.Set(0, 1, 0.0); warp.Set(0, 2, -shift.X);
                        warp.Set(1, 0, 0.0); warp.Set(1, 1, 1.0); warp.Set(1, 2, -shift.Y);
                        var warped = new Mat();
                        Cv2.WarpAffine(f32, warped, warp, new Size(cols, rows), InterpolationFlags.Linear, BorderTypes.Replicate);
                        f32.Dispose();
                        f32 = warped;
                    }
                }

                alignedFloatFrames.Add(f32);

                using var gray = ToGray32F(f32);
                using var lap = new Mat();
                Cv2.Laplacian(gray, lap, MatType.CV_32F, 3);
                using var lapSq = new Mat();
                Cv2.Multiply(lap, lap, lapSq);
                var energy = new Mat();
                Cv2.GaussianBlur(lapSq, energy, new Size(9, 9), 2.0);
                focusScores.Add(energy);
            }

            var focusIndexMap = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));
            var confidenceMap = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            var invalidMask = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));

            // Compute raw soft weights per frame and smooth spatially to prevent ghosting/halos
            var rawWeights = new List<Mat>(frames.Count);
            for (var k = 0; k < frames.Count; k++)
                rawWeights.Add(new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0)));

            var noiseEnergyFloor = noiseThreshold * noiseThreshold;

            try
            {
                for (var y = 0; y < rows; y++)
                {
                    if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                    for (var x = 0; x < cols; x++)
                    {
                        if (domainMask is not null && domainMask.At<byte>(y, x) == 0)
                        {
                            invalidMask.Set(y, x, (byte)255);
                            continue;
                        }

                        var bestScore = -1.0;
                        var bestIdx = 0;
                        var sumScore = 0.0;
                        for (var k = 0; k < frames.Count; k++)
                        {
                            var sc = (double)focusScores[k].At<float>(y, x);
                            sumScore += sc;
                            if (sc > bestScore)
                            {
                                bestScore = sc;
                                bestIdx = k;
                            }
                        }

                        focusIndexMap.Set(y, x, (byte)Math.Min(255, bestIdx));

                        if (bestScore < noiseEnergyFloor)
                        {
                            // All frames are blurry/flat here -> mark low confidence & invalid
                            invalidMask.Set(y, x, (byte)255);
                            confidenceMap.Set(y, x, 0f);
                            var uniform = 1.0f / frames.Count;
                            for (var k = 0; k < frames.Count; k++)
                                rawWeights[k].Set(y, x, uniform);
                        }
                        else
                        {
                            var conf = (float)Math.Clamp(bestScore / (sumScore + 1e-6), 0.0, 1.0);
                            confidenceMap.Set(y, x, conf);
                            for (var k = 0; k < frames.Count; k++)
                            {
                                var sc = (double)focusScores[k].At<float>(y, x);
                                // Sharpness-weighted softmax-like power weight
                                var w = sc >= bestScore * 0.85 ? (float)Math.Pow(sc / bestScore, 4.0) : 0f;
                                rawWeights[k].Set(y, x, w);
                            }
                        }
                    }
                }

                // Multi-scale / Gaussian weight smoothing to avoid edge halos
                var smoothWeights = new List<Mat>(frames.Count);
                for (var k = 0; k < frames.Count; k++)
                {
                    var sw = new Mat();
                    Cv2.GaussianBlur(rawWeights[k], sw, new Size(7, 7), 1.5);
                    smoothWeights.Add(sw);
                }

                var fusedF32 = new Mat(rows, cols, MatType.CV_32FC(channels), Scalar.All(0));
                for (var y = 0; y < rows; y++)
                {
                    for (var x = 0; x < cols; x++)
                    {
                        double wSum = 0;
                        for (var k = 0; k < frames.Count; k++) wSum += smoothWeights[k].At<float>(y, x);
                        if (wSum <= 1e-9)
                        {
                            if (channels == 1) fusedF32.Set(y, x, alignedFloatFrames[0].At<float>(y, x));
                            else if (channels == 3) fusedF32.Set(y, x, alignedFloatFrames[0].At<Vec3f>(y, x));
                            else fusedF32.Set(y, x, alignedFloatFrames[0].At<Vec4f>(y, x));
                            continue;
                        }

                        var invW = 1.0 / wSum;
                        if (channels == 1)
                        {
                            double acc = 0;
                            for (var k = 0; k < frames.Count; k++)
                                acc += smoothWeights[k].At<float>(y, x) * alignedFloatFrames[k].At<float>(y, x);
                            fusedF32.Set(y, x, (float)(acc * invW));
                        }
                        else if (channels == 3)
                        {
                            double a0 = 0, a1 = 0, a2 = 0;
                            for (var k = 0; k < frames.Count; k++)
                            {
                                var w = smoothWeights[k].At<float>(y, x);
                                var px = alignedFloatFrames[k].At<Vec3f>(y, x);
                                a0 += w * px.Item0; a1 += w * px.Item1; a2 += w * px.Item2;
                            }
                            fusedF32.Set(y, x, new Vec3f((float)(a0 * invW), (float)(a1 * invW), (float)(a2 * invW)));
                        }
                        else
                        {
                            double a0 = 0, a1 = 0, a2 = 0, a3 = 0;
                            for (var k = 0; k < frames.Count; k++)
                            {
                                var w = smoothWeights[k].At<float>(y, x);
                                var px = alignedFloatFrames[k].At<Vec4f>(y, x);
                                a0 += w * px.Item0; a1 += w * px.Item1; a2 += w * px.Item2; a3 += w * px.Item3;
                            }
                            fusedF32.Set(y, x, new Vec4f((float)(a0 * invW), (float)(a1 * invW), (float)(a2 * invW), (float)(a3 * invW)));
                        }
                    }
                }

                foreach (var sw in smoothWeights) sw.Dispose();

                var fusedOut = new Mat();
                fusedF32.ConvertTo(fusedOut, frames[0].Type());
                fusedF32.Dispose();

                return new FocusStackResult(fusedOut, focusIndexMap, confidenceMap, invalidMask);
            }
            finally
            {
                foreach (var rw in rawWeights) rw.Dispose();
            }
        }
        finally
        {
            foreach (var f in alignedFloatFrames) f.Dispose();
            foreach (var s in focusScores) s.Dispose();
        }
    }

    private static Mat ToGray32F(Mat src)
    {
        using var f32 = new Mat();
        src.ConvertTo(f32, MatType.CV_32F);
        if (src.Channels() == 1) return f32.Clone();
        var gray = new Mat();
        Cv2.CvtColor(f32, gray, src.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }
}
