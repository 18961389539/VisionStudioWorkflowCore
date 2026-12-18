// 2026-12-17 从 Engine/Nodes/SurfaceNodes.cs 的 SurfaceNode/SurfaceRun 抽到算法层。
//
// 为什么单独成类：这 9 个轮廓/表面缺陷节点带 JLVision 原生与 OpenCV 回退两条路径，
// 回退路径是纯像素操作（二值化、连通域、分水岭、修复、局部对比度、局部熵、反射填充），
// 与节点调度、端口装配无关。留在节点文件里会触发"节点执行器直调 Cv2"的门禁，
// 也不利于在无 JLVision 的 Linux 环境下单独验证回退实现。

using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class SurfaceDetectionAlgorithms
{
    /// <summary>把掩膜/标记图二值化到调用方提供的 destination（复用缓冲区）。</summary>
    public static void BinarizeMask(Mat source, Mat destination) =>
        Cv2.Threshold(source, destination, 0, 255, ThresholdTypes.Binary);

    public static int CountForeground(Mat mask) => Cv2.CountNonZero(mask);

    /// <summary>返回前景连通域数量（不含背景标签 0）。</summary>
    public static int CountComponents(Mat mask, Mat labels) => Cv2.ConnectedComponents(mask, labels) - 1;

    /// <summary>OpenCV 分水岭：labels 必须是连通域输出的 CV_32S 标记图，结果转成 8 位标签写入 destination。</summary>
    public static void WatershedByteLabels(Mat gray, Mat labels, Mat destination)
    {
        using var color = new Mat();
        Cv2.CvtColor(gray, color, ColorConversionCodes.GRAY2BGR);
        Cv2.Watershed(color, labels);
        labels.ConvertTo(destination, MatType.CV_8UC1);
    }

    public static void InpaintTelea(Mat gray, Mat mask, Mat destination, int radius) =>
        Cv2.Inpaint(gray, mask, destination, radius, InpaintTypes.Telea);

    /// <summary>低于阈值的像素置 255（缺陷为前景），其余置 0。</summary>
    public static void ThresholdBelow(Mat source, double threshold, Mat destination) =>
        Cv2.Compare(source, Scalar.All(threshold), destination, CmpTypes.LT);

    /// <summary>均值滤波差分阈值：light=true 取亮异常，否则取暗异常。</summary>
    public static void LocalContrastMask(Mat gray, Mat destination, int window, double contrast, bool light)
    {
        using var mean = new Mat();
        using var diff = new Mat();
        Cv2.Blur(gray, mean, new Size(window, window));
        Cv2.Subtract(light ? gray : mean, light ? mean : gray, diff);
        Cv2.Threshold(diff, destination, contrast - 1, 255, ThresholdTypes.Binary);
    }

    /// <summary>反射边界填充，供滑窗局部熵扫描使用；调用方负责释放。</summary>
    public static Mat PadReflect(Mat source, int radius)
    {
        var padded = new Mat();
        try
        {
            Cv2.CopyMakeBorder(source, padded, radius, radius, radius, radius, BorderTypes.Reflect101);
            return padded;
        }
        catch
        {
            padded.Dispose();
            throw;
        }
    }
}
