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

    public static void ThresholdBinary(Mat source, Mat destination, double threshold, double maxValue, bool invert = false) =>
        Cv2.Threshold(source, destination, threshold, maxValue, invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary);

    public static double MeanVal0(Mat source) => Cv2.Mean(source).Val0;

    public static void MinEnclosingCircle(IEnumerable<Point2f> points, out Point2f center, out float radius) =>
        Cv2.MinEnclosingCircle(points, out center, out radius);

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

    public static void InpaintTelea(Mat gray, Mat mask, Mat destination, double radius) =>
        Cv2.Inpaint(gray, mask, destination, radius, InpaintTypes.Telea);

    public static void InpaintNs(Mat gray, Mat mask, Mat destination, double radius) =>
        Cv2.Inpaint(gray, mask, destination, radius, InpaintTypes.NS);

    /// <summary>可移植的迭代 Laplace 调和插值回退（无 JLVision 时使用）。</summary>
    public static void HarmonicInterpolationFallback(Mat gray, Mat mask, Mat destination, CancellationToken token)
    {
        using var f = new Mat();
        gray.ConvertTo(f, MatType.CV_32F);
        using var invMask = new Mat();
        Cv2.BitwiseNot(mask, invMask);
        using var lapKernel = new Mat(3, 3, MatType.CV_32F);
        lapKernel.SetArray(new float[] { 0, 0.25f, 0, 0.25f, 0, 0.25f, 0, 0.25f, 0 });
        using var next = new Mat();
        for (var iter = 0; iter < 60; iter++)
        {
            token.ThrowIfCancellationRequested();
            Cv2.Filter2D(f, next, MatType.CV_32F, lapKernel);
            next.CopyTo(f, mask);
        }
        f.ConvertTo(destination, MatType.CV_8UC1);
    }

    /// <summary>修复边界掩膜与统计：mask 的形态学梯度作为边界，返回边界图与面积/边界长度指标。</summary>
    public static (Mat BoundaryMask, long AreaPx, double AreaRatio, long BoundaryLengthPx) MeasureRepairBoundary(Mat mask)
    {
        using var boundaryKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        var boundaryMat = new Mat();
        try
        {
            Cv2.MorphologyEx(mask, boundaryMat, MorphTypes.Gradient, boundaryKernel);
            var areaPx = (long)Cv2.CountNonZero(mask);
            var totalPx = (long)mask.Rows * mask.Cols;
            var areaRatio = totalPx > 0 ? (double)areaPx / totalPx : 0.0;
            var boundaryLenPx = (long)Cv2.CountNonZero(boundaryMat);
            return (boundaryMat, areaPx, areaRatio, boundaryLenPx);
        }
        catch
        {
            boundaryMat.Dispose();
            throw;
        }
    }

    /// <summary>光照不均检测的多尺度局部均值背景（较大窗口优先），其余像素统计使用固定基准偏移。</summary>
    public static (double StdValue, double Unevenness) BuildUnevenLightBackground(
        Mat gray, Mat background, int[] windows, double fixedBaseline, CancellationToken token)
    {
        int h = gray.Height, w = gray.Width;
        foreach (var win in windows)
        {
            token.ThrowIfCancellationRequested();
            using var mean = new Mat();
            Cv2.BoxFilter(gray, mean, MatType.CV_32FC1, new Size(win, win));
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var v = mean.At<float>(y, x);
                // 多尺度取更平滑的背景（较大窗口优先）
                if (win == windows[0] || v > background.At<float>(y, x))
                    background.Set(y, x, v);
            }
        }
        // 固定照明基准：叠加全局偏移
        if (fixedBaseline != 0)
            Cv2.Add(background, new Scalar(fixedBaseline), background);

        // 光照不均匀度：背景的标准差 / 动态范围
        Cv2.MeanStdDev(background, out _, out var bgStd);
        Cv2.MinMaxLoc(background, out double bgMin, out double bgMax);
        var unevenness = (bgMax - bgMin) > 1e-9 ? bgStd.Val0 / (bgMax - bgMin) : 0;
        return (bgStd.Val0, unevenness);
    }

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
