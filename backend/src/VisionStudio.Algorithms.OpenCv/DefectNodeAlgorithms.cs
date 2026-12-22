using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// image.difference 的 OpenCV 实现细节：多参考图求平均、亮度对齐、形态学后处理与掩膜合并。
/// 节点层只负责参数解析、输入输出装配和校验。
/// </summary>
internal static class DefectNodeAlgorithms
{
    public static void AccumulateFloat32(Mat accumulator, Mat source)
    {
        using var converted = new Mat();
        source.ConvertTo(converted, MatType.CV_32FC1);
        Cv2.Add(accumulator, converted, accumulator);
    }

    public static void ScaleInPlace(Mat target, double factor)
        => Cv2.Multiply(target, new Scalar(factor), target);

    public static Mat AlignBrightness(Mat source, Mat reference)
    {
        var srcMean = Cv2.Mean(source).Val0; var refMean = Cv2.Mean(reference).Val0;
        Cv2.MeanStdDev(source, out _, out var srcStd);
        Cv2.MeanStdDev(reference, out _, out var refStd);
        var gain = srcStd.Val0 > 1e-6 && refStd.Val0 > 1e-6 ? srcStd.Val0 / refStd.Val0 : 1.0;
        var aligned = new Mat();
        try
        {
            reference.ConvertTo(aligned, MatType.CV_32FC1, gain, srcMean - refMean * gain);
            return aligned;
        }
        catch
        {
            aligned.Dispose();
            throw;
        }
    }

    public static void MorphologyRect(Mat mask, MorphTypes type, int size)
    {
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(size, size));
        Cv2.MorphologyEx(mask, mask, type, kernel);
    }

    public static void BitwiseAndInPlace(Mat target, Mat mask)
    {
        using var combined = new Mat();
        Cv2.BitwiseAnd(target, mask, combined);
        combined.CopyTo(target);
    }
}
