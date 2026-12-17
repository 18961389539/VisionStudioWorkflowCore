using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

/// <summary>检测节点输入质量指标（全部基于 8 位图像；qualityScore 是 0..1 的启发式综合分，不是标定指标）。</summary>
internal sealed record DetectionImageQuality(
    double Brightness, double Min, double Max, double Contrast,
    double SaturationRatio, double DarkRatio, double Sharpness, double QualityScore);

/// <summary>检测节点的可选预处理增强与输入质量诊断。增强只作用于模型输入副本，不改上游图像。</summary>
internal static class DetectionPreprocess
{
    public static Mat? Enhance(Mat source, string mode, double gamma)
    {
        if (mode == "none") return null;
        if (source.Depth() != MatType.CV_8U)
            throw DetectionReasons.Error(DetectionReasons.InvalidImage, "Detection image enhancement requires an 8-bit image.");
        var output = new Mat();
        try
        {
            switch (mode)
            {
                case "gamma":
                {
                    var lut = new byte[256];
                    for (var i = 0; i < 256; i++)
                        lut[i] = (byte)Math.Clamp(Math.Round(255 * Math.Pow(i / 255d, 1d / gamma)), 0, 255);
                    Cv2.LUT(source, lut, output);
                    break;
                }
                case "autoContrast":
                    Cv2.Normalize(source, output, 0, 255, NormTypes.MinMax);
                    break;
                case "clahe":
                {
                    using var clahe = Cv2.CreateCLAHE(2.0, new Size(8, 8));
                    if (source.Channels() == 1) clahe.Apply(source, output);
                    else if (source.Channels() == 3)
                    {
                        using var lab = new Mat();
                        Cv2.CvtColor(source, lab, ColorConversionCodes.BGR2Lab);
                        Cv2.Split(lab, out var planes);
                        try
                        {
                            clahe.Apply(planes[0], planes[0]);
                            Cv2.Merge(planes, lab);
                            Cv2.CvtColor(lab, output, ColorConversionCodes.Lab2BGR);
                        }
                        finally { foreach (var plane in planes) plane.Dispose(); }
                    }
                    else throw DetectionReasons.Error(DetectionReasons.InvalidImage, "Detection CLAHE enhancement supports 1 or 3 channel images.");
                    break;
                }
                case "sharpen":
                {
                    using var blurred = new Mat();
                    Cv2.GaussianBlur(source, blurred, new Size(0, 0), 1.0);
                    Cv2.AddWeighted(source, 1.5, blurred, -0.5, 0, output);
                    break;
                }
                default:
                    throw DetectionReasons.Error(DetectionReasons.InvalidParameters, $"Detection enhance mode '{mode}' is not supported.");
            }
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    public static DetectionImageQuality ComputeQuality(Mat source)
    {
        using var gray = new Mat();
        if (source.Channels() == 1) source.CopyTo(gray);
        else Cv2.CvtColor(source, gray, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        double min = 0, max = 0;
        Cv2.MinMaxLoc(gray, out min, out max);
        Cv2.MeanStdDev(gray, out var mean, out var std);
        using var laplacian = new Mat();
        Cv2.Laplacian(gray, laplacian, MatType.CV_64F);
        Cv2.MeanStdDev(laplacian, out _, out var lapStd);
        var sharpness = lapStd.Val0 * lapStd.Val0;
        var pixels = Math.Max(1, gray.Rows * gray.Cols);
        using var saturated = new Mat();
        using var dark = new Mat();
        Cv2.Threshold(gray, saturated, 249, 255, ThresholdTypes.Binary);
        Cv2.Threshold(gray, dark, 5, 255, ThresholdTypes.BinaryInv);
        var saturationRatio = Cv2.CountNonZero(saturated) / (double)pixels;
        var darkRatio = Cv2.CountNonZero(dark) / (double)pixels;
        var brightness = mean.Val0;
        var contrast = std.Val0;
        // 启发式评分：亮度居中、对比度充足、边缘清晰各占权重；仅用于趋势/门控参考。
        var brightnessScore = 1 - Math.Clamp(Math.Abs(brightness - 128) / 128, 0, 1);
        var contrastScore = Math.Clamp(contrast / 64, 0, 1);
        var sharpnessScore = sharpness / (sharpness + 200);
        var score = Math.Clamp(0.3 * brightnessScore + 0.3 * contrastScore + 0.4 * sharpnessScore, 0, 1);
        return new DetectionImageQuality(brightness, min, max, contrast, saturationRatio, darkRatio, sharpness, score);
    }
}
