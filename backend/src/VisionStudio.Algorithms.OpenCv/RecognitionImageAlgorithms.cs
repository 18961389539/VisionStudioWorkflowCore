using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>识别节点共享的灰度归一化内核：通道→灰度、16U/浮点缩放/饱和到 8U。</summary>
internal static class RecognitionImageAlgorithms
{
    public static Mat ToGray8(Mat source)
    {
        if (source.Empty()) throw new InvalidOperationException("Recognition requires a non-empty image.");
        Mat? gray = null;
        try
        {
            if (source.Channels() == 1)
            {
                gray = source.Clone();
            }
            else
            {
                var code = source.Channels() switch
                {
                    3 => ColorConversionCodes.BGR2GRAY,
                    4 => ColorConversionCodes.BGRA2GRAY,
                    _ => throw new InvalidOperationException($"Recognition supports 1, 3, or 4 channel images; received {source.Channels()}.")
                };
                Cv2.CvtColor(source, gray = new Mat(), code);
            }

            if (gray.Depth() == MatType.CV_8U) return gray;
            var output = new Mat();
            try
            {
                var scale = gray.Depth() == MatType.CV_16U ? 1d / 257d : 1d;
                gray.ConvertTo(output, MatType.CV_8UC1, scale);
            }
            catch
            {
                output.Dispose();
                throw;
            }
            gray.Dispose();
            gray = null;
            return output;
        }
        catch
        {
            gray?.Dispose();
            throw;
        }
    }

    public static void BitwiseNot(Mat source, Mat destination) => Cv2.BitwiseNot(source, destination);

    public static void ThresholdOtsu(Mat source, Mat destination)
        => Cv2.Threshold(source, destination, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);

    public static void AdaptiveThreshold(
        Mat source,
        Mat destination,
        double maxValue,
        AdaptiveThresholdTypes adaptiveMethod,
        ThresholdTypes thresholdType,
        int blockSize,
        double c)
        => Cv2.AdaptiveThreshold(source, destination, maxValue, adaptiveMethod, thresholdType, blockSize, c);

    public static int CountNonZero(Mat source) => Cv2.CountNonZero(source);

    public static void ResizeCubic(Mat source, Mat destination, Size dsize)
        => Cv2.Resize(source, destination, dsize, 0, 0, InterpolationFlags.Cubic);

    public static void ApplyClahe(Mat source, Mat destination, double clipLimit = 2.5, int tileGridSize = 8)
    {
        using var clahe = Cv2.CreateCLAHE(clipLimit, new Size(tileGridSize, tileGridSize));
        clahe.Apply(source, destination);
    }

    public static void ApplyDotMatrixPreprocess(Mat source, Mat destination, int kernelSize = 3)
    {
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(kernelSize, kernelSize));
        using var bridged = new Mat();
        // Dark dots on light background: erode expands dark foreground to bridge dot gaps, then Gaussian softens jagged edges.
        Cv2.Erode(source, bridged, kernel);
        Cv2.GaussianBlur(bridged, destination, new Size(3, 3), 0.8);
    }

    public static void ApplyLaserMarkedPreprocess(Mat source, Mat destination, double clipLimit = 2.0)
    {
        using var denoised = new Mat();
        Cv2.BilateralFilter(source, denoised, 5, 35, 35);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(13, 13));
        using var blackHat = new Mat();
        Cv2.MorphologyEx(denoised, blackHat, MorphTypes.BlackHat, kernel);
        using var inverted = new Mat();
        Cv2.BitwiseNot(blackHat, inverted);
        ApplyClahe(inverted, destination, clipLimit, 8);
    }

    /// <summary>
    /// Breaks thin horizontal bridges between touching dark characters on a light background
    /// by dilating the bright background horizontally.
    /// </summary>
    public static void SeparateTouchingChars(Mat source, Mat destination, int kernelSize = 2)
    {
        var k = Math.Clamp(kernelSize, 2, 7);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(k, k));
        Cv2.Dilate(source, destination, kernel);
    }

    /// <summary>
    /// Estimates text skew angle in degrees within [-45, 45] using binary foreground second-order moments.
    /// Returns 0 when insufficient foreground pixels exist.
    /// </summary>
    public static double EstimateTextSkewAngleDeg(Mat gray)
    {
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
        if (Cv2.CountNonZero(binary) < 16) return 0d;

        var m = Cv2.Moments(binary, binaryImage: true);
        var denom = m.Mu20 - m.Mu02;
        if (Math.Abs(denom) < 1e-6 && Math.Abs(m.Mu11) < 1e-6) return 0d;

        var angle = 0.5 * Math.Atan2(2.0 * m.Mu11, denom) * 180.0 / Math.PI;
        while (angle > 45.0) angle -= 90.0;
        while (angle < -45.0) angle += 90.0;
        return Math.Abs(angle) < 0.5 ? 0d : angle;
    }

    /// <summary>
    /// Rotates an 8-bit grayscale image around its center by <paramref name="angleDeg"/> (counter-clockwise)
    /// while expanding bounds so text strokes are not clipped, filling borders with light background.
    /// </summary>
    public static void RotateImage(Mat source, Mat destination, double angleDeg)
    {
        var center = new Point2f(source.Width / 2f, source.Height / 2f);
        using var rot = Cv2.GetRotationMatrix2D(center, angleDeg, 1.0);
        var rad = angleDeg * Math.PI / 180.0;
        var cos = Math.Abs(Math.Cos(rad));
        var sin = Math.Abs(Math.Sin(rad));
        var newW = Math.Max(1, (int)Math.Ceiling(source.Width * cos + source.Height * sin));
        var newH = Math.Max(1, (int)Math.Ceiling(source.Width * sin + source.Height * cos));
        rot.Set(0, 2, rot.At<double>(0, 2) + (newW / 2.0 - center.X));
        rot.Set(1, 2, rot.At<double>(1, 2) + (newH / 2.0 - center.Y));
        Cv2.WarpAffine(source, destination, rot, new Size(newW, newH), InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.All(255));
    }

    /// <summary>
    /// Unwraps curved/arc text along a circular annulus into a horizontal strip using polar remapping.
    /// </summary>
    public static void UnwarpArcText(
        Mat source,
        Mat destination,
        double centerX,
        double centerY,
        double innerRadius,
        double outerRadius,
        double startAngleDeg = 0,
        double endAngleDeg = 360)
    {
        if (!double.IsFinite(outerRadius) || outerRadius <= 1)
            throw new InvalidOperationException("OCR arcOuterRadius must be > 1.");
        if (!double.IsFinite(innerRadius) || innerRadius < 0 || innerRadius >= outerRadius)
            throw new InvalidOperationException("OCR arcInnerRadius must be >= 0 and < arcOuterRadius.");

        var radialBins = Math.Max(16, (int)Math.Ceiling(outerRadius));
        var midRadius = (innerRadius + outerRadius) * 0.5;
        var angularBins = Math.Max(64, (int)Math.Ceiling(2.0 * Math.PI * Math.Max(16, midRadius)));

        using var polar = new Mat();
        Cv2.WarpPolar(
            source,
            polar,
            new Size(radialBins, angularBins),
            new Point2f((float)centerX, (float)centerY),
            outerRadius,
            InterpolationFlags.Cubic,
            WarpPolarMode.Linear);

        var rStart = Math.Clamp((int)Math.Floor(innerRadius / outerRadius * radialBins), 0, radialBins - 1);
        var rWidth = Math.Max(1, radialBins - rStart);

        // Normalize angles into [0, 360) and extract the requested angular span
        static double NormAngle(double deg)
        {
            var m = deg % 360.0;
            return m < 0 ? m + 360.0 : m;
        }

        var span = endAngleDeg - startAngleDeg;
        Mat angularSlice;
        if (Math.Abs(span) >= 359.99 || Math.Abs(span) < 1e-6)
        {
            angularSlice = new Mat(polar, new Rect(rStart, 0, rWidth, angularBins)).Clone();
        }
        else
        {
            var sNorm = NormAngle(startAngleDeg);
            var eNorm = NormAngle(endAngleDeg);
            var yStart = Math.Clamp((int)Math.Floor(sNorm / 360.0 * angularBins), 0, angularBins - 1);
            var yEnd = Math.Clamp((int)Math.Ceiling(eNorm / 360.0 * angularBins), 1, angularBins);
            if (yEnd > yStart)
            {
                angularSlice = new Mat(polar, new Rect(rStart, yStart, rWidth, yEnd - yStart)).Clone();
            }
            else
            {
                using var part1 = new Mat(polar, new Rect(rStart, yStart, rWidth, angularBins - yStart));
                using var part2 = new Mat(polar, new Rect(rStart, 0, rWidth, yEnd));
                angularSlice = new Mat();
                Cv2.VConcat([part1, part2], angularSlice);
            }
        }

        using (angularSlice)
        {
            // Rotate 90 deg CCW so angle runs left-to-right and outer-to-inner radius runs top-to-bottom.
            Cv2.Rotate(angularSlice, destination, RotateFlags.Rotate90Counterclockwise);
        }
    }
}
