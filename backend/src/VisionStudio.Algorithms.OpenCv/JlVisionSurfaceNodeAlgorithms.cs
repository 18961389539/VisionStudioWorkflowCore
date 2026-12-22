// 2026-12-22 从 Engine/Nodes/JLVisionAdvancedImageNodes.cs 的 JLVisionSurfaceNode
// 抽到算法层：平场校正与表面噪声估计。

using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class JlVisionSurfaceNodeAlgorithms
{
    /// <summary>对 preparedInput 原地做平场校正：1/3 通道转灰度、除以平场均值、限幅下限 1e-3、转回 8U。</summary>
    public static void ApplyFlatFieldInPlace(Mat preparedInput, Mat flatField)
    {
        using var ffGray = new Mat();
        if (flatField.Channels() == 1) flatField.CopyTo(ffGray);
        else Cv2.CvtColor(flatField, ffGray, ColorConversionCodes.BGR2GRAY);
        using var ffF = new Mat();
        ffGray.ConvertTo(ffF, MatType.CV_32F);
        var meanFf = Math.Max(1e-3, Cv2.Mean(ffF).Val0);
        Cv2.Max(ffF, new Scalar(1e-3), ffF);
        using var srcF = new Mat();
        preparedInput.ConvertTo(srcF, MatType.CV_32F);
        using var correctedF = new Mat();
        Cv2.Divide(srcF, ffF, correctedF, meanFf);
        correctedF.ConvertTo(preparedInput, MatType.CV_8UC1);
    }

    public static double MeasureSurfaceNoise(Mat result)
    {
        using var blurred = new Mat();
        Cv2.GaussianBlur(result, blurred, new Size(3, 3), 0);
        using var residual = new Mat();
        Cv2.Subtract(result, blurred, residual);
        Cv2.Multiply(residual, residual, residual);
        return Math.Sqrt(Math.Max(0.0, Cv2.Mean(residual).Val0));
    }

    /// <summary>表面节点结果的有效极值统计（替代节点层直接调用 Cv2.MinMaxLoc）。</summary>
    public static (double Min, double Max) MinMax(Mat source)
    {
        Cv2.MinMaxLoc(source, out double min, out double max);
        return (min, max);
    }

    /// <summary>
    /// 世界平面应用/投影的有效像素掩膜：行坐标在 [0, height-1]、列坐标在 [0, width-1]，
    /// InRange 会把 NaN/±Inf 自然判为无效，最后按位与合成 8U 掩膜。
    /// </summary>
    public static Mat BuildValidPlaneMask(Mat rows, Mat columns, int sourceWidth, int sourceHeight, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var validRows = new Mat();
        using var validColumns = new Mat();
        Cv2.InRange(rows, Scalar.All(0), Scalar.All(sourceHeight - 1), validRows);
        cancellationToken.ThrowIfCancellationRequested();
        Cv2.InRange(columns, Scalar.All(0), Scalar.All(sourceWidth - 1), validColumns);
        cancellationToken.ThrowIfCancellationRequested();
        var mask = new Mat(rows.Rows, rows.Cols, MatType.CV_8UC1);
        try
        {
            Cv2.BitwiseAnd(validRows, validColumns, mask);
            cancellationToken.ThrowIfCancellationRequested();
            return mask;
        }
        catch
        {
            mask.Dispose();
            throw;
        }
    }
}
