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
}
