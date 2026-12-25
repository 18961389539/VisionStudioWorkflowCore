using OpenCvSharp;
using VisionStudio.Algorithms;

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
        try
        {
            return PreprocessNodeAlgorithms.EnhanceDetectionImage(source, mode, gamma);
        }
        catch (ArgumentException) when (mode == "clahe")
        {
            throw DetectionReasons.Error(DetectionReasons.InvalidImage, "Detection CLAHE enhancement supports 1 or 3 channel images.");
        }
        catch (ArgumentOutOfRangeException)
        {
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, $"Detection enhance mode '{mode}' is not supported.");
        }
    }

    public static DetectionImageQuality ComputeQuality(Mat source)
    {
        var (brightness, min, max, contrast, saturationRatio, darkRatio, sharpness) =
            PreprocessNodeAlgorithms.ComputeDetectionQuality(source);
        // 启发式评分：亮度居中、对比度充足、边缘清晰各占权重；仅用于趋势/门控参考。
        var brightnessScore = 1 - Math.Clamp(Math.Abs(brightness - 128) / 128, 0, 1);
        var contrastScore = Math.Clamp(contrast / 64, 0, 1);
        var sharpnessScore = sharpness / (sharpness + 200);
        var score = Math.Clamp(0.3 * brightnessScore + 0.3 * contrastScore + 0.4 * sharpnessScore, 0, 1);
        return new DetectionImageQuality(brightness, min, max, contrast, saturationRatio, darkRatio, sharpness, score);
    }
}
