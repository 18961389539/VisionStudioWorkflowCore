using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// 二值斑点检测（measure.blobs）的像素预处理与二值判定内核，从 DetectionNodes.MultiBlobNode 抽到算法层。
/// </summary>
internal static class BlobAnalysisAlgorithms
{
    public static void ThresholdBinaryInPlace(Mat source, double threshold)
        => Cv2.Threshold(source, source, threshold, 255, ThresholdTypes.Binary);

    public static void ThresholdBinary(Mat source, Mat destination, double threshold)
        => Cv2.Threshold(source, destination, threshold, 255, ThresholdTypes.Binary);

    /// <summary>判断每个通道是否只包含两种取值（0 与非 0 二值图或任意双值图）。</summary>
    public static bool IsBinary(Mat source)
    {
        if (source.Empty()) return false;
        using var value = new Mat();
        using var equal = new Mat();
        for (var channel = 0; channel < source.Channels(); channel++)
        {
            Cv2.ExtractChannel(source, value, channel);
            Cv2.MinMaxLoc(value, out double min, out double max);
            if (double.IsNaN(min) || double.IsNaN(max) || double.IsInfinity(min) || double.IsInfinity(max) || min < 0) return false;
            if (min == max) continue;
            Cv2.Compare(value, min, equal, CmpTypes.EQ);
            var atMinimum = Cv2.CountNonZero(equal);
            Cv2.Compare(value, max, equal, CmpTypes.EQ);
            if (atMinimum + Cv2.CountNonZero(equal) != value.Rows * value.Cols) return false;
        }
        return true;
    }
}
