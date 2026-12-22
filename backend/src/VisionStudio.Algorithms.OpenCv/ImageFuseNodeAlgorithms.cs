using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// image.fuse 的 OpenCV 实现细节：有效区域掩膜二值化与颜色/位深统一转换。
/// 节点层只负责参数解析、输入输出装配和校验。
/// </summary>
internal static class ImageFuseNodeAlgorithms
{
    public static Mat PrepareBinaryMask(Mat source)
    {
        using var grayMask = new Mat();
        if (source.Channels() == 1)
            source.CopyTo(grayMask);
        else
            Cv2.CvtColor(source, grayMask, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        var mask = new Mat();
        try
        {
            Cv2.Threshold(grayMask, mask, 0, 255, ThresholdTypes.Binary);
            if (mask.Depth() != MatType.CV_8U)
            {
                using var m8 = new Mat();
                mask.ConvertTo(m8, MatType.CV_8U);
                m8.CopyTo(mask);
            }
            return mask;
        }
        catch
        {
            mask.Dispose();
            throw;
        }
    }

    public static Mat ConvertToCommonFormat(Mat source, int targetDepth, int targetChannels, string srcColorSpace, string targetColorSpace)
    {
        using var colorAdjusted = new Mat();
        var srcCh = source.Channels();
        if (srcCh == targetChannels)
        {
            if (srcCh == 3 && string.Equals(srcColorSpace, "rgb", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(targetColorSpace, "bgr", StringComparison.OrdinalIgnoreCase))
                Cv2.CvtColor(source, colorAdjusted, ColorConversionCodes.RGB2BGR);
            else if (srcCh == 3 && string.Equals(srcColorSpace, "bgr", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(targetColorSpace, "rgb", StringComparison.OrdinalIgnoreCase))
                Cv2.CvtColor(source, colorAdjusted, ColorConversionCodes.BGR2RGB);
            else
                source.CopyTo(colorAdjusted);
        }
        else if (srcCh == 1 && targetChannels == 3)
        {
            Cv2.CvtColor(source, colorAdjusted, ColorConversionCodes.GRAY2BGR);
        }
        else if (srcCh == 1 && targetChannels == 4)
        {
            Cv2.CvtColor(source, colorAdjusted, ColorConversionCodes.GRAY2BGRA);
        }
        else if (srcCh == 3 && targetChannels == 4)
        {
            Cv2.CvtColor(source, colorAdjusted, ColorConversionCodes.BGR2BGRA);
        }
        else
        {
            source.CopyTo(colorAdjusted);
        }

        var srcDepth = colorAdjusted.Depth();
        var outMat = new Mat();
        try
        {
            if (srcDepth == targetDepth)
            {
                colorAdjusted.CopyTo(outMat);
            }
            else
            {
                double alpha = 1.0;
                if (srcDepth == MatType.CV_8U && targetDepth == MatType.CV_16U) alpha = 257.0;
                else if (srcDepth == MatType.CV_8U && (targetDepth == MatType.CV_32F || targetDepth == MatType.CV_64F)) alpha = 1.0 / 255.0;
                else if (srcDepth == MatType.CV_16U && (targetDepth == MatType.CV_32F || targetDepth == MatType.CV_64F)) alpha = 1.0 / 65535.0;
                colorAdjusted.ConvertTo(outMat, targetDepth, alpha);
            }
            return outMat;
        }
        catch
        {
            outMat.Dispose();
            throw;
        }
    }
}
