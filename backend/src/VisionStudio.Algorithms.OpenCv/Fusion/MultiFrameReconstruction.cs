using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Fusion;

public sealed record MultiFrameSrResult(
    Mat Reconstructed,
    Mat SamplingCoverageMap,
    Mat ValidMask,
    double BackProjectionResidual,
    bool Degraded,
    string DegradeReason,
    int AcceptedFrameCount) : IDisposable
{
    public void Dispose()
    {
        Reconstructed.Dispose();
        SamplingCoverageMap.Dispose();
        ValidMask.Dispose();
    }
}

public static class MultiFrameReconstruction
{
    public static MultiFrameSrResult Reconstruct2x(
        IReadOnlyList<Mat> frames,
        IReadOnlyList<(double Dx, double Dy)>? knownShifts = null,
        int maxIterations = 8,
        double minPhaseSpread = 0.15,
        double maxMotionOutlierRatio = 0.25,
        long maxPixelsBudget = 4_000_000,
        CancellationToken cancellationToken = default)
    {
        if (frames.Count is < 4 or > 8)
            throw new ArgumentException($"MultiFrameReconstruction v1 requires 4..8 frames; got {frames.Count}.");

        var lrH = frames[0].Rows;
        var lrW = frames[0].Cols;
        var channels = frames[0].Channels();
        if (channels != 1)
            throw new ArgumentException("MultiFrameReconstruction v1 requires single-channel grayscale frames.");

        var hrW = lrW * 2;
        var hrH = lrH * 2;
        if ((long)hrW * hrH > maxPixelsBudget)
            throw new InvalidOperationException($"Output size {hrW}x{hrH} exceeds maxPixelsBudget={maxPixelsBudget}.");

        var fFrames = new List<Mat>(frames.Count);
        try
        {
            for (var i = 0; i < frames.Count; i++)
            {
                if (frames[i].Rows != lrH || frames[i].Cols != lrW || frames[i].Channels() != 1)
                    throw new ArgumentException("All frames must have identical size and single channel.");
                var f32 = new Mat();
                frames[i].ConvertTo(f32, MatType.CV_32FC1);
                fFrames.Add(f32);
            }

            // 1. Estimate or validate shifts (shift of frame k relative to frame 0 in LR pixels)
            var shifts = new List<(double Dx, double Dy)>(frames.Count);
            using var hanning = new Mat();
            Cv2.CreateHanningWindow(hanning, new Size(lrW, lrH), MatType.CV_32FC1);

            for (var k = 0; k < fFrames.Count; k++)
            {
                if (knownShifts is not null && k < knownShifts.Count)
                {
                    shifts.Add(knownShifts[k]);
                }
                else if (k == 0)
                {
                    shifts.Add((0.0, 0.0));
                }
                else
                {
                    var p = Cv2.PhaseCorrelate(fFrames[0], fFrames[k], hanning, out var resp);
                    if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || resp < 0.05)
                        shifts.Add((double.NaN, double.NaN));
                    else
                        shifts.Add((p.X, p.Y));
                }
            }

            // 2. Reject motion/occlusion outliers by comparing each shifted frame to frame 0
            var accepted = new List<(int Index, double Dx, double Dy)>();
            Cv2.MeanStdDev(fFrames[0], out _, out var refStd);
            var motionTol = Math.Max(8.0, refStd.Val0 * 0.6);

            for (var k = 0; k < fFrames.Count; k++)
            {
                var (dx, dy) = shifts[k];
                if (!double.IsFinite(dx) || !double.IsFinite(dy)) continue;

                if (k == 0)
                {
                    accepted.Add((k, dx, dy));
                    continue;
                }

                // Warp frame k back to frame 0: frame_k(x) = frame_0(x + dx) => dst(x) = src(x - dx) => tx = dx
                using var warp = new Mat(2, 3, MatType.CV_64FC1);
                warp.Set(0, 0, 1.0); warp.Set(0, 1, 0.0); warp.Set(0, 2, dx);
                warp.Set(1, 0, 0.0); warp.Set(1, 1, 1.0); warp.Set(1, 2, dy);
                using var aligned = new Mat();
                Cv2.WarpAffine(fFrames[k], aligned, warp, new Size(lrW, lrH), InterpolationFlags.Linear, BorderTypes.Replicate);

                var outliers = 0L;
                var total = 0L;
                for (var y = 2; y < lrH - 2; y++)
                {
                    for (var x = 2; x < lrW - 2; x++)
                    {
                        total++;
                        if (Math.Abs(aligned.At<float>(y, x) - fFrames[0].At<float>(y, x)) > motionTol)
                            outliers++;
                    }
                }
                var outlierRatio = total > 0 ? (double)outliers / total : 1.0;
                if (outlierRatio <= maxMotionOutlierRatio)
                    accepted.Add((k, dx, dy));
            }

            // 3. Check horizontal & vertical subpixel phase diversity
            var fracX = accepted.Select(a => ((a.Dx % 1.0) + 1.0) % 1.0).ToArray();
            var fracY = accepted.Select(a => ((a.Dy % 1.0) + 1.0) % 1.0).ToArray();
            var spreadX = fracX.Length > 1 ? fracX.Max() - fracX.Min() : 0.0;
            var spreadY = fracY.Length > 1 ? fracY.Max() - fracY.Min() : 0.0;

            if (accepted.Count < 4 || spreadX < minPhaseSpread || spreadY < minPhaseSpread)
            {
                // Degraded bicubic preview — explicitly marked degraded, never claims new detail
                var bicubic = new Mat();
                Cv2.Resize(fFrames[0], bicubic, new Size(hrW, hrH), 0, 0, InterpolationFlags.Cubic);
                var cov = new Mat(hrH, hrW, MatType.CV_32FC1, Scalar.All(accepted.Count));
                var vm = new Mat(hrH, hrW, MatType.CV_8UC1, Scalar.All(0));
                var reason = accepted.Count < 4 ? "insufficient-valid-frames" : "insufficient-subpixel-phase";
                var bicubicOut = new Mat();
                bicubic.ConvertTo(bicubicOut, frames[0].Type());
                bicubic.Dispose();
                return new MultiFrameSrResult(bicubicOut, cov, vm, double.NaN, true, reason, accepted.Count);
            }

            // 4. Initial HR estimate: weighted shift-and-add projection (with bicubic fallback fill)
            var hrSum = new Mat(hrH, hrW, MatType.CV_32FC1, Scalar.All(0));
            var hrWeight = new Mat(hrH, hrW, MatType.CV_32FC1, Scalar.All(0));

            foreach (var (k, dx, dy) in accepted)
            {
                var mat = fFrames[k];
                for (var y = 0; y < lrH; y++)
                {
                    for (var x = 0; x < lrW; x++)
                    {
                        var hx = (x + dx) * 2.0;
                        var hy = (y + dy) * 2.0;
                        var ix = (int)Math.Round(hx);
                        var iy = (int)Math.Round(hy);
                        if (ix >= 0 && ix < hrW && iy >= 0 && iy < hrH)
                        {
                            hrSum.Set(iy, ix, hrSum.At<float>(iy, ix) + mat.At<float>(y, x));
                            hrWeight.Set(iy, ix, hrWeight.At<float>(iy, ix) + 1.0f);
                        }
                    }
                }
            }

            var hrEst = new Mat();
            Cv2.Resize(fFrames[0], hrEst, new Size(hrW, hrH), 0, 0, InterpolationFlags.Cubic);
            var validMask = new Mat(hrH, hrW, MatType.CV_8UC1, Scalar.All(0));
            for (var y = 0; y < hrH; y++)
            {
                for (var x = 0; x < hrW; x++)
                {
                    var w = hrWeight.At<float>(y, x);
                    if (w > 0)
                    {
                        hrEst.Set(y, x, hrSum.At<float>(y, x) / w);
                        validMask.Set(y, x, (byte)255);
                    }
                }
            }
            hrSum.Dispose();

            // 5. Iterative Back-Projection (IBP) with early stopping if residual worsens
            var prevResidual = double.PositiveInfinity;
            var bestHr = hrEst.Clone();
            var stepSize = 0.5f;

            for (var iter = 0; iter < maxIterations; iter++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var errAccum = new Mat(hrH, hrW, MatType.CV_32FC1, Scalar.All(0));
                using var errCount = new Mat(hrH, hrW, MatType.CV_32FC1, Scalar.All(0));
                var rss = 0.0;
                var nSamples = 0L;

                foreach (var (k, dx, dy) in accepted)
                {
                    // Simulate LR observation from current HR estimate: blur + shift + 2x downsample
                    using var blurred = new Mat();
                    Cv2.GaussianBlur(hrEst, blurred, new Size(3, 3), 0.6);

                    var mat = fFrames[k];
                    for (var y = 1; y < lrH - 1; y++)
                    {
                        for (var x = 1; x < lrW - 1; x++)
                        {
                            var hx = (x + dx) * 2.0;
                            var hy = (y + dy) * 2.0;
                            if (hx < 0 || hx >= hrW - 1 || hy < 0 || hy >= hrH - 1) continue;

                            var sim = SampleBilinear(blurred, hx, hy);
                            var diff = mat.At<float>(y, x) - sim;
                            rss += diff * diff;
                            nSamples++;

                            var ix = Math.Clamp((int)Math.Round(hx), 0, hrW - 1);
                            var iy = Math.Clamp((int)Math.Round(hy), 0, hrH - 1);
                            errAccum.Set(iy, ix, errAccum.At<float>(iy, ix) + (float)diff);
                            errCount.Set(iy, ix, errCount.At<float>(iy, ix) + 1.0f);
                        }
                    }
                }

                var rms = nSamples > 0 ? Math.Sqrt(rss / nSamples) : double.PositiveInfinity;
                if (rms > prevResidual)
                {
                    // Residual worsened -> stop and keep bestHr
                    break;
                }
                prevResidual = rms;
                bestHr.Dispose();
                bestHr = hrEst.Clone();

                // Back-project smoothed error onto HR grid
                using var normErr = new Mat(hrH, hrW, MatType.CV_32FC1, Scalar.All(0));
                for (var y = 0; y < hrH; y++)
                    for (var x = 0; x < hrW; x++)
                    {
                        var c = errCount.At<float>(y, x);
                        if (c > 0) normErr.Set(y, x, errAccum.At<float>(y, x) / c);
                    }
                using var smoothErr = new Mat();
                Cv2.GaussianBlur(normErr, smoothErr, new Size(3, 3), 0.6);
                Cv2.ScaleAdd(smoothErr, stepSize, hrEst, hrEst);
            }

            hrEst.Dispose();
            var finalOut = new Mat();
            bestHr.ConvertTo(finalOut, frames[0].Type());
            bestHr.Dispose();

            return new MultiFrameSrResult(finalOut, hrWeight, validMask, prevResidual, false, "ok", accepted.Count);
        }
        finally
        {
            foreach (var f in fFrames) f.Dispose();
        }
    }

    private static float SampleBilinear(Mat mat, double x, double y)
    {
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var fx = (float)(x - x0);
        var fy = (float)(y - y0);
        var v00 = mat.At<float>(y0, x0);
        var v10 = mat.At<float>(y0, x0 + 1);
        var v01 = mat.At<float>(y0 + 1, x0);
        var v11 = mat.At<float>(y0 + 1, x0 + 1);
        return (v00 * (1 - fx) + v10 * fx) * (1 - fy) + (v01 * (1 - fx) + v11 * fx) * fy;
    }
}
