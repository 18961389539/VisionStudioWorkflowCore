using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// 基础 OpenCV 节点（image.synthetic / threshold 等）的统计与二值化算法封装。
/// </summary>
internal static class OpenCvNodeAlgorithms
{
    public static void MinMaxLoc(Mat source, out double minVal, out double maxVal)
        => Cv2.MinMaxLoc(source, out minVal, out maxVal);

    public static double MeanVal0(Mat source) => Cv2.Mean(source).Val0;

    public static long CountNonZero(Mat source) => Cv2.CountNonZero(source);

    public static void ThresholdBinary(Mat source, Mat destination, double threshold, double maxValue, bool invert)
        => Cv2.Threshold(source, destination, threshold, maxValue, invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary);
}
