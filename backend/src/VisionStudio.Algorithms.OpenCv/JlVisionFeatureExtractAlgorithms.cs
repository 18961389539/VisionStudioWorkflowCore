// 2026-12-22 从 Engine/Nodes/JLVisionAdvancedNodes.cs 的 JLVisionFeatureExtractNode
// 抽到算法层：特征提取的浮点灰度准备、Sobel 梯度与噪声底估计。

using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class JlVisionFeatureExtractAlgorithms
{
    /// <summary>准备浮点灰度源：彩色按 BT.601 转灰；单通道按原深度缩放（16 位按 255/65535）。</summary>
    public static Mat ToFloatSource(Mat source, bool is16Bit)
    {
        var floatSource = new Mat();
        try
        {
            if (source.Channels() == 3)
            {
                using var g8 = new Mat();
                Cv2.CvtColor(source, g8, ColorConversionCodes.BGR2GRAY);
                g8.ConvertTo(floatSource, MatType.CV_32F);
            }
            else
            {
                source.ConvertTo(floatSource, MatType.CV_32F, is16Bit ? (255.0 / 65535.0) : 1.0);
            }
            return floatSource;
        }
        catch
        {
            floatSource.Dispose();
            throw;
        }
    }

    public static void ComputeGradients(Mat floatSource, Mat gradX, Mat gradY, Mat gradMag)
    {
        Cv2.Sobel(floatSource, gradX, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(floatSource, gradY, MatType.CV_32F, 0, 1, 3);
        Cv2.Magnitude(gradX, gradY, gradMag);
    }

    public static double EstimateNoiseFloor(Mat floatSource)
    {
        using var lap = new Mat();
        Cv2.Laplacian(floatSource, lap, MatType.CV_32F);
        Cv2.MeanStdDev(lap, out _, out var stdDev);
        return Math.Max(0.5d, stdDev.Val0 / Math.Sqrt(20d));
    }
}
