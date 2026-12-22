// 2026-12-22 从 Engine/Nodes/ImageLoadNode.cs 下沉到算法层：
// 视频帧/DNG 彩色图按 colorMode=gray 转为单通道灰度。

using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class ImageIoNodeAlgorithms
{
    /// <summary>BGR → 单通道灰度（BT.601，OpenCV 默认系数）；返回新 Mat 由调用方持有。</summary>
    public static Mat GrayFromBgr(Mat source)
    {
        var gray = new Mat();
        try
        {
            Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
            return gray;
        }
        catch
        {
            gray.Dispose();
            throw;
        }
    }
}
