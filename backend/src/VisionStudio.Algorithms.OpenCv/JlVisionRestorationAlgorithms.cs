// 2026-12-22 从 Engine/Nodes/JLVisionAdvancedImageNodes.cs 的 JLVisionRestorationNode
// 抽到算法层：双边/NLM 去噪、强度混合、ROI 合成、拉普拉斯能量与复原强度度量。
// 节点保留参数解析、校验与输出装配；位深转换、掩膜语义与数值口径保持原样。

using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class JlVisionRestorationAlgorithms
{
    public static Mat RunManagedDenoise(Mat src, string operation, double strength)
    {
        var dst = new Mat();
        try
        {
            if (operation == "denoiseBilateral")
            {
                if (src.Depth() != MatType.CV_8U && src.Depth() != MatType.CV_32F)
                {
                    using var f = new Mat();
                    src.ConvertTo(f, MatType.CV_32F);
                    using var d = new Mat();
                    Cv2.BilateralFilter(f, d, 5, strength * 2.0, strength);
                    d.ConvertTo(dst, src.Type());
                }
                else
                {
                    Cv2.BilateralFilter(src, dst, 5, strength * 2.0, strength);
                }
            }
            else // denoiseNlm
            {
                if (src.Depth() != MatType.CV_8U)
                {
                    using var u8 = new Mat();
                    src.ConvertTo(u8, MatType.CV_8U);
                    using var d8 = new Mat();
                    if (u8.Channels() == 3) Cv2.FastNlMeansDenoisingColored(u8, d8, (float)strength, (float)strength, 7, 21);
                    else Cv2.FastNlMeansDenoising(u8, d8, (float)strength, 7, 21);
                    d8.ConvertTo(dst, src.Type());
                }
                else
                {
                    if (src.Channels() == 3) Cv2.FastNlMeansDenoisingColored(src, dst, (float)strength, (float)strength, 7, 21);
                    else Cv2.FastNlMeansDenoising(src, dst, (float)strength, 7, 21);
                }
            }
            return dst;
        }
        catch
        {
            dst.Dispose();
            throw;
        }
    }

    /// <summary>把 source 按 weight 混合进 managed：result = (1-weight)*source + weight*managed，结果写回 managed。</summary>
    public static void BlendInPlace(Mat source, Mat managed, double weight)
    {
        using var blended = new Mat();
        Cv2.AddWeighted(source, 1.0 - weight, managed, weight, 0.0, blended);
        blended.CopyTo(managed);
    }

    /// <summary>仅把 managed 在 mask 非零处的像素覆盖回 source 副本，再整体写回 managed。</summary>
    public static void CompositeWithMaskInPlace(Mat source, Mat managed, Mat mask)
    {
        using var composited = source.Clone();
        managed.CopyTo(composited, mask);
        composited.CopyTo(managed);
    }

    public static double MeasureLaplacianEnergy(Mat mat, Mat? mask)
    {
        using var gray = new Mat();
        if (mat.Channels() == 1) mat.ConvertTo(gray, MatType.CV_32F);
        else
        {
            using var g = new Mat();
            Cv2.CvtColor(mat, g, mat.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            g.ConvertTo(gray, MatType.CV_32F);
        }
        using var lap = new Mat();
        Cv2.Laplacian(gray, lap, MatType.CV_32F);
        Cv2.Multiply(lap, lap, lap);
        var mean = mask is not null ? Cv2.Mean(lap, mask) : Cv2.Mean(lap);
        return Math.Sqrt(Math.Max(0.0, mean.Val0));
    }

    /// <summary>平均绝对差归一化到 [0,1]；通道、位深与 ROI 口径与原节点实现一致。</summary>
    public static double ComputeRestorationStrength(Mat source, Mat managed, Mat? mask)
    {
        using var diff = new Mat();
        Cv2.Absdiff(source, managed, diff);
        var meanDiff = mask is not null ? Cv2.Mean(diff, mask) : Cv2.Mean(diff);
        var ch = managed.Channels();
        var avgDiff = ch == 1 ? meanDiff.Val0 : (meanDiff.Val0 + meanDiff.Val1 + meanDiff.Val2) / 3.0;
        var scale = managed.Depth() == MatType.CV_16U ? 65535.0 : managed.Depth() == MatType.CV_32F ? 1.0 : 255.0;
        return Math.Clamp(avgDiff / scale, 0.0, 1.0);
    }
}
