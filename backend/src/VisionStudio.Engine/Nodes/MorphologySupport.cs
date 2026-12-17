using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal readonly record struct MorphologyKernel(
    int Width,
    int Height,
    string Shape,
    int Iterations,
    int RequestedWidth,
    int RequestedHeight,
    bool WidthAdjusted,
    bool HeightAdjusted,
    string ParameterSource,
    int? LegacyRequestedSize)
{
    public bool Adjusted => WidthAdjusted || HeightAdjusted;
    public int Area => Width * Height;
}

internal readonly record struct MorphologyIntensityStats(
    long PixelCount,
    double Mean,
    double StdDev,
    double Min,
    double Max,
    long NonZeroCount,
    double ForegroundRatio);

/// <summary>
/// image.morphology 的公共内核解析、全图/ROI 统计与诊断字段。
/// 旧配方在目录里被物化过未生效的 kernelWidth/kernelHeight 默认值，因此只要显式存在
/// kernelSize 就继续按旧方形核解释；新配方移除了 kernelSize，才使用独立的宽高。
/// 形态学先在整幅图上计算，再按 ROI 清零外部像素，所以 ROI 外像素仍参与 ROI 内邻域计算。
/// </summary>
internal static class MorphologySupport
{
    public static MorphologyKernel ResolveBinaryKernel(NodeDefinition node, string shape, int iterations)
    {
        var hasLegacy = node.Parameters?.TryGetValue("kernelSize", out var legacyValue) == true
            && legacyValue.ValueKind != JsonValueKind.Null;
        if (hasLegacy)
        {
            var requested = node.GetInt("kernelSize", 3);
            var effective = PreprocessImageHelpers.OddKernel(requested, 1, 31);
            var adjusted = effective != requested;
            return new MorphologyKernel(effective, effective, shape, iterations, requested, requested,
                adjusted, adjusted, "legacyKernelSize", requested);
        }
        var requestedWidth = node.GetInt("kernelWidth", 3);
        var requestedHeight = node.GetInt("kernelHeight", 3);
        var width = NormalizeBinaryWidth(requestedWidth, "kernelWidth");
        var height = NormalizeBinaryWidth(requestedHeight, "kernelHeight");
        return new MorphologyKernel(width, height, shape, iterations, requestedWidth, requestedHeight,
            width != requestedWidth, height != requestedHeight, "kernelWidthHeight", null);
    }

    private static int NormalizeBinaryWidth(int requested, string name)
    {
        if (requested is < 1 or > 255)
            throw new InvalidOperationException($"image.morphology {name} must be within 1..255; got {requested}.");
        if (requested % 2 == 1) return requested;
        return requested + 1 <= 255 ? requested + 1 : requested - 1;
    }

    /// <summary>
    /// 统计输出图：legacy 端口（meanIntensity/stdIntensity/...）仍按整张输出图计算，
    /// 包含 ROI 外被清零的像素；roi* 统计只在 ROI 掩膜内计算，未设 ROI 时等于整图。
    /// </summary>
    public static (MorphologyIntensityStats Full, MorphologyIntensityStats Roi, Rect RoiBounds, bool RoiApplied) Measure(
        Mat output,
        Mat? mask,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JLVisionOperators.MinMax(output, out var fullMin, out var fullMax);
        var fullMean = JLVisionOperators.Mean(output, out var fullStd);
        using var convertedGray = output.Channels() == 1 ? null : new Mat();
        var gray = output;
        if (output.Channels() != 1)
        {
            JLVisionOperators.CvtColor(output, convertedGray!, ColorConversionCodes.BGR2GRAY);
            gray = convertedGray!;
        }
        var total = (long)output.Total();
        var fullNonZero = JLVisionOperators.CountNonZero(gray);
        var full = new MorphologyIntensityStats(total, fullMean, fullStd, fullMin, fullMax, fullNonZero,
            total > 0 ? (double)fullNonZero / total : 0);
        if (mask is null)
            return (full, full, new Rect(0, 0, output.Width, output.Height), false);

        var maskCount = (long)JLVisionOperators.CountNonZero(mask);
        var bounds = maskCount > 0 ? VisionRoiOpenCvExtensions.BoundsOf(mask) : new Rect(0, 0, 0, 0);
        if (maskCount == 0)
            return (full, new MorphologyIntensityStats(0, 0, 0, 0, 0, 0, 0), bounds, true);

        var roiStats = PreprocessGapMath.Stats(gray, mask);
        var roi = new MorphologyIntensityStats(maskCount, roiStats.Mean, roiStats.StdDev, roiStats.Min, roiStats.Max,
            roiStats.NonZeroCount, roiStats.NonZeroRatio);
        return (full, roi, bounds, true);
    }

    public static void AddStatisticsOutputs(
        Dictionary<string, VisionValue> outputs,
        Dictionary<string, object?> summary,
        MorphologyIntensityStats full,
        MorphologyIntensityStats roi)
    {
        outputs["meanIntensity"] = VisionValue.Double(full.Mean);
        outputs["minIntensity"] = VisionValue.Double(full.Min);
        outputs["maxIntensity"] = VisionValue.Double(full.Max);
        outputs["stdIntensity"] = VisionValue.Double(full.StdDev);
        outputs["nonZeroCount"] = VisionValue.Integer(full.NonZeroCount);
        outputs["foregroundRatio"] = VisionValue.Double(full.ForegroundRatio);
        outputs["roiPixelCount"] = VisionValue.Integer(roi.PixelCount);
        outputs["roiMeanIntensity"] = VisionValue.Double(roi.Mean);
        outputs["roiMinIntensity"] = VisionValue.Double(roi.Min);
        outputs["roiMaxIntensity"] = VisionValue.Double(roi.Max);
        outputs["roiStdIntensity"] = VisionValue.Double(roi.StdDev);
        outputs["roiNonZeroCount"] = VisionValue.Integer(roi.NonZeroCount);
        outputs["roiForegroundRatio"] = VisionValue.Double(roi.ForegroundRatio);
        summary["meanIntensity"] = full.Mean;
        summary["minIntensity"] = full.Min;
        summary["maxIntensity"] = full.Max;
        summary["stdIntensity"] = full.StdDev;
        summary["nonZeroCount"] = full.NonZeroCount;
        summary["roiMeanIntensity"] = roi.Mean;
        summary["roiNonZeroCount"] = roi.NonZeroCount;
    }

    public static (string Key, object? Value)[] StatisticsDiagnosticFields(
        MorphologyIntensityStats full,
        MorphologyIntensityStats roi,
        Rect roiBounds,
        bool roiApplied)
        =>
        [
            ("roiApplied", roiApplied),
            ("roiPixelCount", roi.PixelCount),
            ("roiBounds", $"{roiBounds.X},{roiBounds.Y},{roiBounds.Width},{roiBounds.Height}"),
            ("roiOutsidePolicy", "clearedToZero"),
            ("roiOutsidePreserved", false),
            ("neighborhoodIncludesRoiOutside", true),
            ("roiMaskingOrder", "fullImageMorphologyThenRoiOutsideCleared"),
            ("statisticsScope", "fullOutputImage"),
            ("statisticsIncludeRoiOutside", true),
            ("roiStatisticsScope", roiApplied ? "roiPixels" : "fullImageNoRoi"),
            ("meanIntensity", full.Mean),
            ("minIntensity", full.Min),
            ("maxIntensity", full.Max),
            ("stdIntensity", full.StdDev),
            ("nonZeroCount", full.NonZeroCount),
            ("foregroundRatio", full.ForegroundRatio),
            ("roiMeanIntensity", roi.Mean),
            ("roiMinIntensity", roi.Min),
            ("roiMaxIntensity", roi.Max),
            ("roiStdIntensity", roi.StdDev),
            ("roiNonZeroCount", roi.NonZeroCount),
            ("roiForegroundRatio", roi.ForegroundRatio)
        ];
}
