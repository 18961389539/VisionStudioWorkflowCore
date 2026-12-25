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

    public static void ConvertColor(Mat source, Mat destination, ColorConversionCodes code)
        => Cv2.CvtColor(source, destination, code);

    public static Mat ApplyExifOrientation(Mat source, int orientation)
    {
        if (orientation is <= 1 or > 8 || source.Empty()) return source;
        var result = new Mat();
        try
        {
            switch (orientation)
            {
                case 2: Cv2.Flip(source, result, FlipMode.Y); break;
                case 3: Cv2.Rotate(source, result, RotateFlags.Rotate180); break;
                case 4: Cv2.Flip(source, result, FlipMode.X); break;
                case 5: Cv2.Transpose(source, result); break;
                case 6: Cv2.Rotate(source, result, RotateFlags.Rotate90Clockwise); break;
                case 7:
                    Cv2.Transpose(source, result);
                    using (var transposed = result)
                    {
                        result = new Mat();
                        Cv2.Flip(transposed, result, FlipMode.XY);
                    }
                    break;
                case 8: Cv2.Rotate(source, result, RotateFlags.Rotate90Counterclockwise); break;
            }
            source.Dispose();
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
