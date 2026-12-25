// 2026-12-22 从 Engine/Nodes/JLVisionOperatorNodes.cs 的 JLVisionImageOpNode
// 抽到算法层：ROI/Domain 掩膜合成、域外像素回填与 OpenCV 回归对比。

using System.Text.Json;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class JlVisionOperatorNodeAlgorithms
{
    public static int CountNonZero(Mat mask) => Cv2.CountNonZero(mask);

    public static Mat NormalizePreview8U(Mat source)
    {
        if (source.Depth() == MatType.CV_8U)
            return source.Clone();
        var target = source.Channels() == 1 ? MatType.CV_8UC1 : MatType.CV_8UC3;
        using var scaled = new Mat();
        var preview = new Mat();
        try
        {
            Cv2.Normalize(source, scaled, 0, 255, NormTypes.MinMax);
            scaled.ConvertTo(preview, target);
            return preview;
        }
        catch
        {
            preview.Dispose();
            throw;
        }
    }

    public static Mat ToBgrOverlay(Mat background)
    {
        var bgr = new Mat();
        try
        {
            if (background.Channels() == 1)
                Cv2.CvtColor(background, bgr, ColorConversionCodes.GRAY2BGR);
            else
                background.CopyTo(bgr);
            return bgr;
        }
        catch
        {
            bgr.Dispose();
            throw;
        }
    }

    public static Mat? BuildCombinedDomainMask(Size canvas, Mat? roiMask, VisionRegion? domain)
    {
        if (roiMask is null && domain is null) return null;
        var mask = roiMask is not null
            ? roiMask.Clone()
            : new Mat(canvas.Height, canvas.Width, MatType.CV_8UC1, Scalar.All(255));
        if (domain is null) return mask;

        using var domMask = new Mat(canvas.Height, canvas.Width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var comp in domain.Components)
        {
            foreach (var run in comp.Runs)
            {
                if (run.Row < 0 || run.Row >= canvas.Height) continue;
                var c0 = Math.Max(0, run.StartColumn);
                var c1 = Math.Min(canvas.Width - 1, run.EndColumn);
                if (c1 >= c0)
                    Cv2.Line(domMask, new Point(c0, run.Row), new Point(c1, run.Row), Scalar.All(255), 1);
            }
        }
        Cv2.BitwiseAnd(mask, domMask, mask);
        return mask;
    }

    public static Mat ApplyDomainMask(Mat output, Mat? source, Mat? domainMask)
    {
        if (domainMask is null || source is null || output.Size() != source.Size() || output.Type() != source.Type())
            return output.Clone();
        var masked = source.Clone();
        output.CopyTo(masked, domainMask);
        return masked;
    }

    public static string? ComputeOpenCvComparison(string key, Mat src1, Mat? src2, Mat jlOut, double size, double mult, double offset)
    {
        using var ocv = new Mat();
        switch (key)
        {
            case "invert":
                Cv2.BitwiseNot(src1, ocv);
                break;
            case "absDiff" when src2 is not null && src2.Size() == src1.Size() && src2.Type() == src1.Type():
                Cv2.Absdiff(src1, src2, ocv);
                break;
            case "min" when src2 is not null && src2.Size() == src1.Size() && src2.Type() == src1.Type():
                Cv2.Min(src1, src2, ocv);
                break;
            case "max" when src2 is not null && src2.Size() == src1.Size() && src2.Type() == src1.Type():
                Cv2.Max(src1, src2, ocv);
                break;
            case "gauss":
                var k = Math.Max(3, ((int)Math.Round(size)) | 1);
                Cv2.GaussianBlur(src1, ocv, new Size(k, k), 0);
                break;
            default:
                return JsonSerializer.Serialize(new { compared = false, @operator = key, reason = "no-direct-opencv-reference" });
        }

        if (ocv.Size() != jlOut.Size() || ocv.Type() != jlOut.Type())
            return JsonSerializer.Serialize(new { compared = false, @operator = key, reason = "output-type-mismatch" });

        using var diff = new Mat();
        Cv2.Absdiff(jlOut, ocv, diff);
        var mean = Cv2.Mean(diff);
        Cv2.MinMaxLoc(diff.Channels() == 1 ? diff : diff.Reshape(1), out double _, out double maxDiff);
        var mae = diff.Channels() == 1 ? mean.Val0 : (mean.Val0 + mean.Val1 + mean.Val2) / 3.0;
        return JsonSerializer.Serialize(new { compared = true, @operator = key, mae, maxAbsDiff = maxDiff });
    }
}
