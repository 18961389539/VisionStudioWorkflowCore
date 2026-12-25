using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// 掩膜转 Vision 结果（region.fromMask / contour.fromMask）的 OpenCV 细节。
/// 节点执行层只保留参数解析、输出转换与诊断，阈值/连通域/轮廓面积等像素计算集中在此。
/// </summary>
internal static class MaskToVisionAlgorithms
{
    public static int ConnectedComponents(Mat binary, Mat labels, PixelConnectivity connectivity)
        => Cv2.ConnectedComponents(binary, labels, connectivity, MatType.CV_32S);

    public static void InRange(Mat source, double min, double max, Mat destination)
        => Cv2.InRange(source, Scalar.All(min), Scalar.All(max), destination);

    /// <summary>所有像素都在 [min, max] 内（复用 scratch 输出范围掩膜，不额外分配）。</summary>
    public static bool AllPixelsInRange(Mat source, double min, double max, Mat scratch)
    {
        InRange(source, min, max, scratch);
        return Cv2.CountNonZero(scratch) == source.Total();
    }

    public static int CountNonZero(Mat source) => Cv2.CountNonZero(source);

    public static double ContourArea(Point[] contour) => Cv2.ContourArea(contour);

    public static void ThresholdBinary(Mat source, Mat destination, double threshold, double maxValue)
        => Cv2.Threshold(source, destination, threshold, maxValue, ThresholdTypes.Binary);

    public static void BitwiseNot(Mat source, Mat destination) => Cv2.BitwiseNot(source, destination);
}
