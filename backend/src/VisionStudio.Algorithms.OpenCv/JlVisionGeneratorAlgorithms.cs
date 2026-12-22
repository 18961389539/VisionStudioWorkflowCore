// 2026-12-22 从 Engine/Nodes/JLVisionGeneratorNodes.cs 的 JLVisionImageGenNode
// 抽到算法层：合成图输出的色彩空间与位深转换。

using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class JlVisionGeneratorAlgorithms
{
    public static string ApplyColorSpaceAndBitDepth(ref VisionImage image, string outputColorSpace, string outputBitDepth)
    {
        var current = image.Mat;
        var currentCh = current.Channels();
        var targetColor = outputColorSpace;

        if (targetColor != "auto")
        {
            var colorMat = new Mat();
            try
            {
                if (targetColor is "gray" && currentCh != 1)
                    Cv2.CvtColor(current, colorMat, currentCh == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
                else if (targetColor is "srgb" or "linear" or "bgr" or "rgb" && currentCh == 1)
                    Cv2.CvtColor(current, colorMat, ColorConversionCodes.GRAY2BGR);
                else if (targetColor is "bgra" or "rgba" && currentCh == 1)
                    Cv2.CvtColor(current, colorMat, ColorConversionCodes.GRAY2BGRA);
                else if (targetColor is "bgra" or "rgba" && currentCh == 3)
                    Cv2.CvtColor(current, colorMat, ColorConversionCodes.BGR2BGRA);
                else
                    current.CopyTo(colorMat);

                var old = image;
                image = VisionImage.Own(colorMat);
                old.Dispose();
                current = image.Mat;
            }
            catch
            {
                colorMat.Dispose();
                throw;
            }
        }
        else
        {
            targetColor = currentCh == 1 ? "gray" : currentCh == 4 ? "bgra" : "bgr";
        }

        if (outputBitDepth is "16" or "32f" or "8")
        {
            var targetDepth = outputBitDepth == "16" ? MatType.CV_16U : outputBitDepth == "32f" ? MatType.CV_32F : MatType.CV_8U;
            if (current.Depth() != targetDepth)
            {
                double alpha = 1.0;
                if (current.Depth() == MatType.CV_8U && targetDepth == MatType.CV_16U) alpha = 257.0;
                else if (current.Depth() == MatType.CV_8U && targetDepth == MatType.CV_32F) alpha = 1.0 / 255.0;
                var depthMat = new Mat();
                try
                {
                    current.ConvertTo(depthMat, targetDepth, alpha);
                    var old = image;
                    image = VisionImage.Own(depthMat);
                    old.Dispose();
                }
                catch
                {
                    depthMat.Dispose();
                    throw;
                }
            }
        }

        return targetColor;
    }
}
