using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Surface;

public sealed record PeriodicTextureResult(
    double PeriodPx,
    double OrientationDeg,
    double PeakRatio,
    double PeriodCountAlongAxis,
    bool Reliable,
    string Reason,
    Mat PhaseMap,
    Mat ResidualImage,
    Mat ValidMask,
    byte[] DefectMask) : IDisposable
{
    public void Dispose()
    {
        PhaseMap.Dispose();
        ResidualImage.Dispose();
        ValidMask.Dispose();
    }
}

public static class PeriodicTexture
{
    public static PeriodicTextureResult Analyze(
        Mat grayFloat,
        Mat? domainMask,
        double minPeriodPx = 4.0,
        double maxPeriodPx = 64.0,
        double minAngleDeg = -90.0,
        double maxAngleDeg = 90.0,
        double minPeakRatio = 0.25,
        double residualThreshold = 25.0,
        int minPeriodsRequired = 4,
        CancellationToken cancellationToken = default)
    {
        if (grayFloat.Empty())
            throw new ArgumentException("PeriodicTexture requires a non-empty grayscale image.");
        if (minPeriodPx < 2.0 || maxPeriodPx <= minPeriodPx)
            throw new ArgumentException("minPeriodPx >= 2 and maxPeriodPx > minPeriodPx are required.");

        var w = grayFloat.Cols;
        var h = grayFloat.Rows;

        // 1. Remove slow brightness trend and apply Hann window
        var kSize = Math.Clamp((int)Math.Round(maxPeriodPx * 1.5) | 1, 15, 201);
        using var lowFreq = new Mat();
        Cv2.GaussianBlur(grayFloat, lowFreq, new Size(kSize, kSize), 0);
        using var detrended = new Mat();
        Cv2.Subtract(grayFloat, lowFreq, detrended);

        using var hann = new Mat();
        Cv2.CreateHanningWindow(hann, new Size(w, h), MatType.CV_32FC1);
        using var windowed = new Mat();
        Cv2.Multiply(detrended, hann, windowed);

        // 2. 2D FFT magnitude spectrum
        var optH = Cv2.GetOptimalDFTSize(h);
        var optW = Cv2.GetOptimalDFTSize(w);
        using var padded = new Mat(optH, optW, MatType.CV_32FC1, Scalar.All(0));
        using (var roi = new Mat(padded, new Rect(0, 0, w, h)))
            windowed.CopyTo(roi);

        using var complex = new Mat();
        using var zeros = new Mat(optH, optW, MatType.CV_32FC1, Scalar.All(0));
        Cv2.Merge([padded, zeros], complex);
        Cv2.Dft(complex, complex);

        var planes = Cv2.Split(complex);
        using var mag = new Mat();
        Cv2.Magnitude(planes[0], planes[1], mag);
        planes[0].Dispose();
        planes[1].Dispose();

        // Search FFT half-plane for strongest fundamental candidates within period & angle bounds
        var candidates = new List<(double Period, double AngleDeg, double Power, int Fx, int Fy)>();
        var totalPower = 0.0;
        var maxMag = 0.0;

        for (var fy = -optH / 2 + 1; fy < optH / 2; fy++)
        {
            var py = fy < 0 ? optH + fy : fy;
            for (var fx = 0; fx <= optW / 2; fx++)
            {
                if (fx == 0 && fy <= 0) continue;
                var val = (double)mag.At<float>(py, fx);
                var pwr = val * val;
                totalPower += pwr;

                var freqX = (double)fx / optW;
                var freqY = (double)fy / optH;
                var freqMag = Math.Sqrt(freqX * freqX + freqY * freqY);
                if (freqMag <= 1e-9) continue;

                var period = 1.0 / freqMag;
                if (period < minPeriodPx || period > maxPeriodPx) continue;

                var ang = Math.Atan2(freqY, freqX) * 180.0 / Math.PI;
                if (ang > 90.0) ang -= 180.0;
                if (ang < -90.0) ang += 180.0;
                if (ang < minAngleDeg || ang > maxAngleDeg) continue;

                if (val > maxMag) maxMag = val;
                candidates.Add((period, ang, pwr, fx, fy));
            }
        }

        var topCandidates = candidates.OrderByDescending(c => c.Power).Take(8).ToList();
        // Sub-bin parabolic refinement for the strongest FFT peak
        if (topCandidates.Count > 0)
        {
            var top = topCandidates[0];
            var py0 = top.Fy < 0 ? optH + top.Fy : top.Fy;
            var pyL = (py0 - 1 + optH) % optH;
            var pyR = (py0 + 1) % optH;
            var pC = (double)mag.At<float>(py0, top.Fx);
            var dfx = 0.0;
            if (top.Fx > 0 && top.Fx < optW / 2)
            {
                var pXl = (double)mag.At<float>(py0, top.Fx - 1);
                var pXr = (double)mag.At<float>(py0, top.Fx + 1);
                var d = pXl - 2 * pC + pXr;
                if (Math.Abs(d) > 1e-9) dfx = Math.Clamp(0.5 * (pXl - pXr) / d, -0.5, 0.5);
            }
            var pYl = (double)mag.At<float>(pyL, top.Fx);
            var pYr = (double)mag.At<float>(pyR, top.Fx);
            var dyDen = pYl - 2 * pC + pYr;
            var dfy = Math.Abs(dyDen) > 1e-9 ? Math.Clamp(0.5 * (pYl - pYr) / dyDen, -0.5, 0.5) : 0.0;

            var rfx = (top.Fx + dfx) / optW;
            var rfy = (top.Fy + dfy) / optH;
            var rFreq = Math.Sqrt(rfx * rfx + rfy * rfy);
            if (rFreq > 1e-9)
            {
                var rPeriod = 1.0 / rFreq;
                var rAng = Math.Atan2(rfy, rfx) * 180.0 / Math.PI;
                if (rAng > 90.0) rAng -= 180.0;
                if (rAng < -90.0) rAng += 180.0;
                topCandidates[0] = (rPeriod, rAng, top.Power, top.Fx, top.Fy);
            }
        }
        var peakRatio = (totalPower > 1e-9 && topCandidates.Count > 0)
            ? topCandidates[0].Power / (totalPower / Math.Max(1.0, candidates.Count * 0.05))
            : 0.0;

        // Normalize peakRatio into [0, 1] via max candidate power / total spectral energy
        var normPeakRatio = totalPower > 1e-9 && topCandidates.Count > 0
            ? Math.Sqrt(topCandidates[0].Power / totalPower) * Math.Sqrt(optW * optH * 0.25)
            : 0.0;
        // Better scale-invariant metric: ratio of top peak power to mean background power in annulus
        var meanPower = candidates.Count > 0 ? candidates.Average(c => c.Power) : 0.0;
        var snrRatio = meanPower > 1e-12 && topCandidates.Count > 0
            ? topCandidates[0].Power / (meanPower * candidates.Count * 0.02 + topCandidates[0].Power)
            : 0.0;

        // 3. Disambiguate fundamental vs 2nd harmonic using autocorrelation along candidate axis
        var chosenPeriod = 0.0;
        var chosenAngle = 0.0;
        if (topCandidates.Count > 0)
        {
            var bestCand = topCandidates[0];
            chosenPeriod = bestCand.Period;
            chosenAngle = bestCand.AngleDeg;

            // Check if 2x period (half frequency) has comparable autocorrelation (meaning bestCand was 2nd harmonic)
            var rad = chosenAngle * Math.PI / 180.0;
            var ac1 = NormalizedAutocorrAtLag(detrended, Math.Cos(rad) * chosenPeriod, Math.Sin(rad) * chosenPeriod);
            if (chosenPeriod * 2.0 <= maxPeriodPx)
            {
                var ac2 = NormalizedAutocorrAtLag(detrended, Math.Cos(rad) * chosenPeriod * 2.0, Math.Sin(rad) * chosenPeriod * 2.0);
                // Check if 1.0*period is a sub-peak compared to 2.0*period? Actually if fundamental is 2*P, then lag P has lower autocorr than lag 2*P!
                if (ac2 > ac1 + 0.05)
                {
                    chosenPeriod *= 2.0;
                }
            }
        }

        // Compute span along wave vector
        var wRad = chosenAngle * Math.PI / 180.0;
        var ux = Math.Cos(wRad);
        var uy = Math.Sin(wRad);
        var spanAlongAxis = Math.Abs(ux) * w + Math.Abs(uy) * h;
        var periodCount = chosenPeriod > 1e-6 ? spanAlongAxis / chosenPeriod : 0.0;

        var reliable = topCandidates.Count > 0
            && snrRatio >= minPeakRatio
            && periodCount >= minPeriodsRequired;

        var reason = !reliable
            ? (topCandidates.Count == 0 ? "no-spectral-candidate"
                : periodCount < minPeriodsRequired ? "insufficient-periods"
                : "low-spectral-peak-ratio")
            : "ok";

        var phaseMap = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));
        var residualImg = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));
        var validMask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        var defectMask = new byte[w * h];

        if (reliable)
        {
            var stepX = ux * chosenPeriod;
            var stepY = uy * chosenPeriod;
            var margin = (int)Math.Ceiling(chosenPeriod * 2) + 1;

            var neighOffsets = new[] { -2, -1, 1, 2 };
            var vals = new float[4];

            for (var y = 0; y < h; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var x = 0; x < w; x++)
                {
                    if (domainMask is not null && domainMask.At<byte>(y, x) == 0) continue;

                    // Phase along primary wave vector in [0, 2*pi)
                    var proj = x * ux + y * uy;
                    var ph = (float)((proj % chosenPeriod + chosenPeriod) % chosenPeriod / chosenPeriod * 2.0 * Math.PI);
                    phaseMap.Set(y, x, ph);

                    // Local median template from neighboring normal periods (-2, -1, +1, +2) using bilinear interpolation
                    var validN = 0;
                    foreach (var k in neighOffsets)
                    {
                        var sx = x + k * stepX;
                        var sy = y + k * stepY;
                        if (sx >= 0 && sx < w - 1 && sy >= 0 && sy < h - 1)
                        {
                            vals[validN++] = SampleBilinearFloat(detrended, sx, sy);
                        }
                    }
                    if (validN < 2) continue;

                    Array.Sort(vals, 0, validN);
                    var median = (validN % 2 == 1)
                        ? vals[validN / 2]
                        : 0.5f * (vals[validN / 2 - 1] + vals[validN / 2]);

                    var res = Math.Abs(detrended.At<float>(y, x) - median);
                    residualImg.Set(y, x, res);
                    validMask.Set(y, x, (byte)255);
                    if (res > residualThreshold)
                    {
                        defectMask[y * w + x] = 255;
                    }
                }
            }
        }

        return new PeriodicTextureResult(
            PeriodPx: chosenPeriod,
            OrientationDeg: chosenAngle,
            PeakRatio: snrRatio,
            PeriodCountAlongAxis: periodCount,
            Reliable: reliable,
            Reason: reason,
            PhaseMap: phaseMap,
            ResidualImage: residualImg,
            ValidMask: validMask,
            DefectMask: defectMask);
    }

    private static float SampleBilinearFloat(Mat mat, double x, double y)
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

    private static double NormalizedAutocorrAtLag(Mat detrended, double lagX, double lagY)
    {
        var w = detrended.Cols;
        var h = detrended.Rows;
        var dx = (int)Math.Round(lagX);
        var dy = (int)Math.Round(lagY);
        double num = 0, denA = 0, denB = 0;

        for (var y = 0; y < h; y += 2)
        {
            var ny = y + dy;
            if (ny < 0 || ny >= h) continue;
            for (var x = 0; x < w; x += 2)
            {
                var nx = x + dx;
                if (nx < 0 || nx >= w) continue;
                var a = detrended.At<float>(y, x);
                var b = detrended.At<float>(ny, nx);
                num += a * b;
                denA += a * a;
                denB += b * b;
            }
        }
        var denom = Math.Sqrt(denA * denB);
        return denom > 1e-9 ? num / denom : 0.0;
    }
}
