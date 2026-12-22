// 2026-12-22 从 Engine/Nodes/JLVisionThresholdNode.cs 抽到算法层：
// ROI/Domain 掩膜构建、区域栅格化与反栅格化、颜色范围掩膜、连通域统计与 OpenCV 参考掩膜对比。

using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class JlVisionThresholdNodeAlgorithms
{
    public static int CountNonZero(Mat mask) => Cv2.CountNonZero(mask);

    public static Mat? BuildCombinedDomainMask(Size canvas, VisionRoi? roi, VisionRegion? domain, CancellationToken cancellationToken)
    {
        if (roi is null && domain is null) return null;
        Mat? mask = roi?.BuildMask(canvas, cancellationToken);
        if (domain is null) return mask;
        var domMask = RasterizeRegion(domain, canvas.Width, canvas.Height);
        if (mask is null) return domMask;
        Cv2.BitwiseAnd(mask, domMask, mask);
        domMask.Dispose();
        return mask;
    }

    public static Mat RasterizeRegion(VisionRegion region, int width, int height)
    {
        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        var rows = mask.AsRows<byte>();
        foreach (var comp in region.Components)
            foreach (var run in comp.Runs)
            {
                if (run.Row < 0 || run.Row >= height) continue;
                var c0 = Math.Max(0, run.StartColumn);
                var c1 = Math.Min(width - 1, run.EndColumn);
                var rowSpan = rows[run.Row];
                for (var c = c0; c <= c1; c++) rowSpan[c] = 255;
            }
        return mask;
    }

    public static VisionRegion MaskToRegion(Mat mask, CancellationToken cancellationToken)
    {
        var components = new List<VisionRegionComponent>();
        using var labels = new Mat();
        var count = Cv2.ConnectedComponents(mask, labels, PixelConnectivity.Connectivity8);
        if (count <= 1) return new VisionRegion(mask.Width, mask.Height, []);

        var runsByLabel = new List<VisionRegionRun>[count];
        for (var i = 1; i < count; i++) runsByLabel[i] = [];

        var labelRows = labels.AsRows<int>();
        for (var r = 0; r < mask.Rows; r++)
        {
            if ((r & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var row = labelRows[r];
            var c = 0;
            while (c < mask.Cols)
            {
                var lbl = row[c];
                if (lbl <= 0) { c++; continue; }
                var start = c;
                while (c + 1 < mask.Cols && row[c + 1] == lbl) c++;
                runsByLabel[lbl].Add(new VisionRegionRun(r, start, c));
                c++;
            }
        }

        for (var i = 1; i < count; i++)
        {
            var runs = runsByLabel[i];
            if (runs.Count == 0) continue;
            components.Add(new VisionRegionComponent(runs));
        }
        return new VisionRegion(mask.Width, mask.Height, components);
    }

    /// <summary>颜色范围分割掩膜：4 通道先去 alpha，再 InRange；可选按掩膜裁切与取反。</summary>
    public static Mat BuildColorRangeMask(
        Mat source,
        double min1, double max1,
        double min2, double max2,
        double min3, double max3,
        Mat? domainMask,
        bool invert)
    {
        using var bgr = new Mat();
        var colorMat = source;
        if (source.Channels() == 4)
        {
            Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
            colorMat = bgr;
        }
        var rangeMask = new Mat();
        try
        {
            Cv2.InRange(colorMat, new Scalar(min1, min2, min3), new Scalar(max1, max2, max3), rangeMask);
            if (domainMask is not null) Cv2.BitwiseAnd(rangeMask, domainMask, rangeMask);
            if (invert)
            {
                Cv2.BitwiseNot(rangeMask, rangeMask);
                if (domainMask is not null) Cv2.BitwiseAnd(rangeMask, domainMask, rangeMask);
            }
            return rangeMask;
        }
        catch
        {
            rangeMask.Dispose();
            throw;
        }
    }

    /// <summary>按 domainMask 裁切，invert=true 时取反后再按 domainMask 裁切，原地修改 mask。</summary>
    public static void ApplyDomainAndInvertInPlace(Mat mask, Mat? domainMask, bool invert)
    {
        if (domainMask is not null) Cv2.BitwiseAnd(mask, domainMask, mask);
        if (invert)
        {
            Cv2.BitwiseNot(mask, mask);
            if (domainMask is not null) Cv2.BitwiseAnd(mask, domainMask, mask);
        }
    }

    /// <summary>8 连通域计数（包含背景标签，调用方按需要减 1）。</summary>
    public static int CountConnectedComponents8(Mat mask)
    {
        using var labels = new Mat();
        return Cv2.ConnectedComponents(mask, labels, PixelConnectivity.Connectivity8);
    }

    public readonly record struct MaskComparison(
        long IntersectionPixels,
        long UnionPixels,
        long OpenCvArea,
        double Iou);

    public static MaskComparison CompareMasks(Mat jlMask, Mat ocvMask)
    {
        using var inter = new Mat();
        using var uni = new Mat();
        Cv2.BitwiseAnd(jlMask, ocvMask, inter);
        Cv2.BitwiseOr(jlMask, ocvMask, uni);
        var interCount = (long)Cv2.CountNonZero(inter);
        var unionCount = (long)Cv2.CountNonZero(uni);
        var ocvArea = (long)Cv2.CountNonZero(ocvMask);
        var iou = unionCount == 0 ? 1.0 : (double)interCount / unionCount;
        return new MaskComparison(interCount, unionCount, ocvArea, iou);
    }

    public static Mat BuildOpenCvReferenceMask(Mat source, Mat? domainMask, string opKey, double min, double max, bool invert)
    {
        using var gray = source.Channels() == 1 ? null : new Mat();
        var g = source;
        if (gray is not null)
        {
            Cv2.CvtColor(source, gray, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            g = gray;
        }
        var mask = new Mat();
        if (opKey == "binThreshold")
        {
            Cv2.Threshold(g, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        }
        else
        {
            Cv2.InRange(g, Scalar.All(min), Scalar.All(max), mask);
        }
        if (domainMask is not null) Cv2.BitwiseAnd(mask, domainMask, mask);
        if (invert)
        {
            Cv2.BitwiseNot(mask, mask);
            if (domainMask is not null) Cv2.BitwiseAnd(mask, domainMask, mask);
        }
        return mask;
    }
}
