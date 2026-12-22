using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class ImageGeometryAlgorithms
{
    internal sealed record GradientResult(
        Mat Magnitude, Mat? Direction, double Mean, double Maximum, double Percentile99,
        int ZeroGradientPixels, double OutputScale);

    internal sealed record DistanceResult(Mat Image, int ForegroundCount, double Maximum, double Mean,
        int BorderTouchingCount, double BorderAffectedRatio, Point MaxLocation);

    internal static Mat Flip(Mat source, FlipMode mode)
    {
        var result = new Mat();
        try
        {
            Cv2.Flip(source, result, mode);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    internal static GradientResult Gradient(
        Mat source, string op, int kernelSize, string scaleMode, bool emitDirection, CancellationToken cancellationToken)
        => GradientEx(source, op, kernelSize, scaleMode, emitDirection, "magnitude", "0_360", BorderTypes.Reflect101, 8, false, cancellationToken).Base;

    internal sealed record ExtendedGradientResult(
        GradientResult Base,
        Mat? GradX,
        Mat? GradY,
        double EdgeDensity,
        double[] DirectionHistogram,
        double DominantAngleDeg);

    internal static ExtendedGradientResult GradientEx(
        Mat source, string op, int kernelSize, string scaleMode, bool emitDirection,
        string component, string angleRange, BorderTypes borderType, int histogramBins, bool emitComponents,
        CancellationToken cancellationToken)
    {
        using var gray = ToGrayCopy(source);
        using var gray32 = new Mat();
        gray.ConvertTo(gray32, MatType.CV_32F, 1, 0);
        using var dx = new Mat();
        using var dy = new Mat();
        using var magnitude = new Mat();
        if (op == "laplacian")
        {
            using var lap = new Mat();
            Cv2.Laplacian(gray32, lap, MatType.CV_32F, kernelSize, 1, 0, borderType);
            Cv2.Absdiff(lap, Scalar.All(0), magnitude);
            lap.CopyTo(dx);
            dy.Create(gray32.Size(), MatType.CV_32F);
            dy.SetTo(Scalar.All(0));
        }
        else if (op == "scharr")
        {
            Cv2.Scharr(gray32, dx, MatType.CV_32F, 1, 0, 1, 0, borderType);
            Cv2.Scharr(gray32, dy, MatType.CV_32F, 0, 1, 1, 0, borderType);
            if (component == "x") Cv2.Absdiff(dx, Scalar.All(0), magnitude);
            else if (component == "y") Cv2.Absdiff(dy, Scalar.All(0), magnitude);
            else Cv2.Magnitude(dx, dy, magnitude);
        }
        else
        {
            Cv2.Sobel(gray32, dx, MatType.CV_32F, 1, 0, kernelSize, 1, 0, borderType);
            Cv2.Sobel(gray32, dy, MatType.CV_32F, 0, 1, kernelSize, 1, 0, borderType);
            if (component == "x") Cv2.Absdiff(dx, Scalar.All(0), magnitude);
            else if (component == "y") Cv2.Absdiff(dy, Scalar.All(0), magnitude);
            else Cv2.Magnitude(dx, dy, magnitude);
        }

        cancellationToken.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(magnitude, out var minimum, out var maximum, out _, out _);
        var mean = Cv2.Mean(magnitude).Val0;
        var percentile = HistogramPercentile(magnitude, 0.99, minimum, maximum);

        var magnitudeOut = new Mat();
        Mat? directionOut = null;
        Mat? gradXOut = null;
        Mat? gradYOut = null;
        try
        {
            if (scaleMode == "stretch")
            {
                var divisor = percentile > 1e-9 ? percentile : 1d;
                using var scaled = new Mat();
                magnitude.ConvertTo(scaled, MatType.CV_32F, 255d / divisor, 0);
                scaled.ConvertTo(magnitudeOut, MatType.CV_8UC1);
            }
            else
            {
                magnitude.ConvertTo(magnitudeOut, source.Depth() == MatType.CV_32F ? MatType.CV_32F : source.Depth());
            }

            if (emitComponents)
            {
                gradXOut = dx.Clone();
                gradYOut = dy.Clone();
            }

            using var phase = new Mat();
            if (op == "laplacian")
            {
                phase.Create(gray32.Size(), MatType.CV_32F);
                phase.SetTo(Scalar.All(0));
            }
            else
            {
                Cv2.Phase(dx, dy, phase, angleInDegrees: true);
                using var negativeMask = new Mat();
                Cv2.Compare(phase, Scalar.All(0), negativeMask, CmpTypes.LT);
                using var shifted = new Mat();
                Cv2.Add(phase, Scalar.All(360), shifted);
                shifted.CopyTo(phase, negativeMask);
                if (angleRange == "0_180")
                {
                    using var ge180 = new Mat();
                    Cv2.Compare(phase, Scalar.All(180), ge180, CmpTypes.GE);
                    using var folded = new Mat();
                    Cv2.Subtract(phase, Scalar.All(180), folded);
                    folded.CopyTo(phase, ge180);
                }
                using var zeroGradient = new Mat();
                Cv2.Compare(magnitude, Scalar.All(0), zeroGradient, CmpTypes.LE);
                phase.SetTo(0, zeroGradient);
            }

            if (emitDirection)
                directionOut = phase.Clone();

            var hist = new double[histogramBins];
            var maxAngle = angleRange == "0_180" ? 180.0 : 360.0;
            using var magCont = magnitude.IsContinuous() ? null : magnitude.Clone();
            using var phaCont = phase.IsContinuous() ? null : phase.Clone();
            (magCont ?? magnitude).GetArray(out float[] magVals);
            (phaCont ?? phase).GetArray(out float[] phaVals);
            long edgeCount = 0;
            var edgeThresh = Math.Max(1e-6, percentile * 0.25);
            for (var i = 0; i < magVals.Length; i++)
            {
                var m = magVals[i];
                if (!float.IsFinite(m) || m <= 0) continue;
                if (m >= edgeThresh) edgeCount++;
                var bin = Math.Clamp((int)(phaVals[i] / maxAngle * histogramBins), 0, histogramBins - 1);
                hist[bin] += m;
            }
            var histSum = hist.Sum();
            var bestBin = 0;
            if (histSum > 0)
            {
                for (var b = 0; b < histogramBins; b++)
                {
                    if (hist[b] > hist[bestBin]) bestBin = b;
                    hist[b] /= histSum;
                }
            }
            var dominantAngle = (bestBin + 0.5) * (maxAngle / histogramBins);
            var edgeDensity = magVals.Length == 0 ? 0d : (double)edgeCount / magVals.Length;

            var zeroGradientPixels = 0;
            using (var zero = new Mat())
            {
                Cv2.Compare(magnitude, Scalar.All(0), zero, CmpTypes.LE);
                zeroGradientPixels = Cv2.CountNonZero(zero);
            }
            var outputScale = scaleMode == "stretch" ? (percentile > 1e-9 ? 255d / percentile : 255d) : 1d;
            var baseRes = new GradientResult(magnitudeOut, directionOut, mean, maximum, percentile, zeroGradientPixels, outputScale);
            return new ExtendedGradientResult(baseRes, gradXOut, gradYOut, edgeDensity, hist, dominantAngle);
        }
        catch
        {
            magnitudeOut.Dispose();
            directionOut?.Dispose();
            gradXOut?.Dispose();
            gradYOut?.Dispose();
            throw;
        }
    }

    internal static DistanceResult DistanceTransform(
        Mat source, string mode, DistanceTypes metric, int maskSize, BorderTypes padding, CancellationToken cancellationToken)
    {
        using var mask = new Mat();
        if (mode == "background") Cv2.BitwiseNot(source, mask);
        else source.CopyTo(mask);
        var foregroundCount = Cv2.CountNonZero(mask);
        var borderTouchingCount = 0;
        if (foregroundCount > 0)
        {
            borderTouchingCount += Cv2.CountNonZero(mask.Row(0)) + Cv2.CountNonZero(mask.Row(mask.Rows - 1))
                + Cv2.CountNonZero(mask.Col(0)) + Cv2.CountNonZero(mask.Col(mask.Cols - 1));
            // SubMat uses exclusive rowEnd/colEnd, not a height/width pair.
            // Dispose each corner view so the diagnostic scan does not retain image buffers.
            using var topLeft = mask.SubMat(0, 1, 0, 1);
            using var topRight = mask.SubMat(0, 1, mask.Cols - 1, mask.Cols);
            using var bottomLeft = mask.SubMat(mask.Rows - 1, mask.Rows, 0, 1);
            using var bottomRight = mask.SubMat(mask.Rows - 1, mask.Rows, mask.Cols - 1, mask.Cols);
            borderTouchingCount -= Cv2.CountNonZero(topLeft) + Cv2.CountNonZero(topRight)
                + Cv2.CountNonZero(bottomLeft) + Cv2.CountNonZero(bottomRight);
        }
        using var padded = new Mat();
        Cv2.CopyMakeBorder(mask, padded, 1, 1, 1, 1, padding, Scalar.All(0));
        using var distance = new Mat();
        Cv2.DistanceTransform(padded, distance, metric, (DistanceTransformMasks)maskSize);
        using var cropped = new Mat(distance, new Rect(1, 1, source.Width, source.Height));
        cancellationToken.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(cropped, out _, out var maximum, out _, out var maxLocation);
        var mean = foregroundCount > 0 ? Cv2.Mean(cropped, mask).Val0 : 0d;
        var borderAffectedRatio = foregroundCount == 0 ? 0 : (double)borderTouchingCount / foregroundCount;
        return new DistanceResult(cropped.Clone(), foregroundCount, maximum, mean, borderTouchingCount, borderAffectedRatio, maxLocation);
    }

    private static Mat ToGrayCopy(Mat source)
    {
        if (source.Channels() == 1) return source.Clone();
        var gray = new Mat();
        try
        {
            var code = source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY;
            Cv2.CvtColor(source, gray, code);
            return gray;
        }
        catch
        {
            gray.Dispose();
            throw;
        }
    }

    private static double HistogramPercentile(Mat single32, double fraction, double knownMin, double knownMax)
    {
        if (single32.Empty() || !(knownMax > knownMin)) return knownMax;
        var range = new Rangef((float)knownMin, (float)knownMax);
        using var hist = new Mat();
        using var noMask = new Mat();
        Cv2.CalcHist([single32], [0], noMask, hist, 1, [256], [range]);
        var target = single32.Total() * fraction;
        var accumulated = 0d;
        for (var bin = 0; bin < 256; bin++)
        {
            accumulated += hist.At<float>(bin);
            if (accumulated >= target)
                return knownMin + (knownMax - knownMin) * (bin + 1) / 256d;
        }
        return knownMax;
    }
}
