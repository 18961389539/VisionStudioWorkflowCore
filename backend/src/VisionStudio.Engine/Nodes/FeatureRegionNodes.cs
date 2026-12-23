using System.Text.Json;
using System.Runtime.InteropServices;
using System.Diagnostics;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal static class GrayMorphology
{
    public static NodeExecutorResult Execute(string nodeType, NodeExecutionContext context, NodeDefinition node, string operation, CancellationToken token, bool applyRoi = false)
    {
        token.ThrowIfCancellationRequested();
        if (operation is not ("topHat" or "bottomHat" or "gradient"))
            throw new InvalidOperationException($"{nodeType} unsupported gray-morphology operation '{operation}'.");
        if (node is null) throw new InvalidOperationException($"{nodeType} requires a node definition.");
        var emptyPolicy = (node.GetString("emptyPolicy", "fail") ?? "fail").Trim().ToLowerInvariant();
        if (emptyPolicy is not ("fail" or "passthrough"))
            throw new InvalidOperationException($"{nodeType} emptyPolicy must be fail or passthrough.");
        var source = context.RequireImage("image");
        if (source.Mat.Empty() || source.Width < 1 || source.Height < 1)
        {
            if (emptyPolicy == "fail")
                throw new InvalidOperationException($"{nodeType} requires a non-empty image.");
            var emptyMat = new Mat(Math.Max(1, source.Height), Math.Max(1, source.Width), MatType.CV_8UC1, Scalar.All(0));
            var emptyStats = new MorphologyIntensityStats(0, 0, 0, 0, 0, 0, 0);
            var emptyDiag = PreprocessP1Diagnostics.Diagnostics(nodeType, "gray-morphology",
                [
                    ("operation", operation), ("emptyPolicy", emptyPolicy), ("emptyResult", true),
                    .. MorphologySupport.StatisticsDiagnosticFields(emptyStats, emptyStats, new Rect(0, 0, 0, 0), false)
                ]);
            var emptyOutputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(emptyMat)), ["diagnostics"] = VisionValue.String(emptyDiag) };
            var emptySummary = new Dictionary<string, object?>
            {
                ["operation"] = operation, ["emptyPolicy"] = emptyPolicy, ["emptyResult"] = true,
                ["algorithmBackend"] = "jlvision", ["diagnostics"] = emptyDiag
            };
            MorphologySupport.AddStatisticsOutputs(emptyOutputs, emptySummary, emptyStats, emptyStats);
            return new NodeExecutorResult(emptyOutputs, emptySummary);
        }
        if (source.Width > 16384 || source.Height > 16384)
            throw new InvalidOperationException($"{nodeType} image must be at most 16384 pixels per axis.");
        PreprocessP1Diagnostics.RequirePixelBudget(node, nodeType, source.Mat);
        if (source.Mat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException($"{nodeType} operation '{operation}' requires an 8-bit image; color input is converted to gray, but 16-bit/float input must be converted first (e.g. image.depthScale).");
        var width = node.GetInt("kernelWidth", 15); var height = node.GetInt("kernelHeight", 15);
        if (width is < 1 or > 255 || height is < 1 or > 255 || width % 2 == 0 || height % 2 == 0)
            throw new InvalidOperationException($"{nodeType} kernelWidth/kernelHeight must be odd integers in 1..255; received {width}x{height}. Top-hat/bottom-hat/gradient reject even kernels (binary erode/dilate/open/close adjust even sizes to odd).");
        if (width > source.Width * 2 + 1 || height > source.Height * 2 + 1)
            throw new InvalidOperationException($"{nodeType} kernel is unreasonably large for the image dimensions.");
        if (width > source.Width && height > source.Height)
            throw new InvalidOperationException($"{nodeType} kernel exceeds the image on both axes; choose a smaller structuring element.");
        var roi = applyRoi ? PreprocessP1Diagnostics.ResolveRoi(context, node) : null;
        using var mask = roi?.BuildMask(source.Mat.Size(), token);
        using var gray = ColorChannels.Gray(source);
        var started = Stopwatch.StartNew();
        using var first = operation switch
        {
            "topHat" => gray.GrayOpeningRect(width, height),
            "bottomHat" => gray.GrayClosingRect(width, height),
            _ => gray.GrayDilationRect(width, height)
        };
        using var second = operation == "gradient" ? gray.GrayErosionRect(width, height) : null;
        using var output = operation == "topHat" ? gray.SubImage(first, 1d, 0d) : first.SubImage(second ?? gray, 1d, 0d);
        token.ThrowIfCancellationRequested();
        var outputMat = PreprocessImageHelpers.ApplyMask(JLVisionImages.ToMat(output), mask, token);
        if (outputMat.Empty() || outputMat.Width != source.Width || outputMat.Height != source.Height)
            throw new InvalidOperationException($"{nodeType} produced an unexpected empty or resized result.");
        var (full, roiStats, roiBounds, roiApplied) = MorphologySupport.Measure(outputMat, mask, token);
        JLVisionOperators.MinMax(outputMat, out _, out _, out Point minLoc, out Point maxLoc);
        var total = (long)outputMat.Total();
        var energy = full.Mean * total; // sum of intensities (mean * pixel count)
        var kernelArea = (long)width * height;
        var diag = PreprocessP1Diagnostics.Diagnostics(nodeType, "gray-morphology",
            [
                .. PreprocessP1Diagnostics.DepthFields(source.Mat, outputMat, null, 1d),
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("operation", operation), ("kernelWidth", width), ("kernelHeight", height), ("kernelArea", kernelArea),
                ("kernelShape", "rect"), ("requestedKernelWidth", width), ("requestedKernelHeight", height),
                ("kernelAdjusted", false), ("kernelParameterSource", "kernelWidthHeight"),
                ("inputMode", "gray"), ("colorToGray", "BGR(A)->BT.601 gray"), ("kernelAnchor", "center"),
                ("borderType", "JLVision native default"),
                .. MorphologySupport.StatisticsDiagnosticFields(full, roiStats, roiBounds, roiApplied),
                ("nonZeroRatio", full.ForegroundRatio), ("energy", energy), ("peakX", maxLoc.X), ("peakY", maxLoc.Y), ("minX", minLoc.X), ("minY", minLoc.Y),
                ("width", outputMat.Width), ("height", outputMat.Height),
                ("sourceWidth", source.Width), ("sourceHeight", source.Height), ("sourceChannels", source.Mat.Channels()),
                ("emptyResult", full.NonZeroCount == 0)
            ]);
        var outputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(outputMat)),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>
        {
            ["operation"] = operation, ["kernelWidth"] = width, ["kernelHeight"] = height, ["kernelArea"] = kernelArea,
            ["nonZeroRatio"] = full.ForegroundRatio, ["energy"] = energy, ["peakX"] = maxLoc.X, ["peakY"] = maxLoc.Y,
            ["emptyResult"] = full.NonZeroCount == 0, ["algorithmBackend"] = "jlvision", ["diagnostics"] = diag
        };
        MorphologySupport.AddStatisticsOutputs(outputs, summary, full, roiStats);
        return new NodeExecutorResult(outputs, summary);
    }
}

public sealed class GrayHistogramNode : IVisionNodeExecutor
{
    public string Type => "measure.grayHistogram";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var low = node.GetDouble("lowPercent", 5); var high = node.GetDouble("highPercent", 95);
        if (!double.IsFinite(low) || !double.IsFinite(high) || low < 0 || high > 100 || low > high)
            throw new InvalidOperationException("Histogram percentiles must satisfy 0 <= lowPercent <= highPercent <= 100.");
        var percentileMethod = (node.GetString("percentileMethod", "nearestRank") ?? "nearestRank").Trim().ToLowerInvariant();
        if (percentileMethod is not ("nearestrank" or "linear"))
            throw new InvalidOperationException("measure.grayHistogram percentileMethod must be nearestRank or linear.");
        var (source, scoped) = RegionNodeHelpers.Source(context);
        if (source.Width < 1 || source.Height < 1) throw new InvalidOperationException("measure.grayHistogram requires a non-empty image.");
        var sourceBitDepth = source.Mat.ElemSize() * 8 / source.Mat.Channels();
        if (source.Mat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException($"measure.grayHistogram supports 8-bit images only; received {sourceBitDepth}-bit input. 16-bit input is rejected, never truncated or implicitly scaled.");
        const string scaleMode = "identity-8bit";
        using var gray = ColorChannels.Gray(source);
        using var domain = DefectNodeHelpers.Domain(gray, source.Width, source.Height, scoped, context);
        var count = domain.AreaCenter(out double _, out double _);
        // 统计口径证据：统计的是哪张图、ROI/域是否真正生效、源像素与有效像素各是多少。
        var sourceKind = context.TryGetValue("domainImage", out _) ? "domainImage" : "image";
        var regionApplied = scoped is not null || context.TryGetValue("region", out _);
        var sourcePixelCount = (long)source.Width * source.Height;
        var grayConversion = source.Mat.Channels() == 1 ? "identity-8bit"
            : source.Mat.Channels() == 4 ? "bgra-to-gray-8bit" : "bgr-to-gray-8bit";
        var bins = new long[256]; var cdf = new double[256];
        if (count > 0)
        {
            using var absolute = gray.GrayHisto(domain, out var relative);
            using (relative)
            {
                if (absolute.Length != 256) throw new InvalidOperationException("Expected a 256-bin byte histogram.");
                for (var i = 0; i < bins.Length; i++) bins[i] = absolute[i].L;
            }
            if (bins.Sum() != count || bins.Any(v => v < 0)) throw new InvalidOperationException("Native histogram count mismatch.");
        }
        long cumulative = 0;
        for (var i = 0; i < bins.Length; i++) { cumulative += bins[i]; cdf[i] = count == 0 ? 0 : (double)cumulative / count; }
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(count > 0), ["pixelCount"] = VisionValue.Integer(count),
            ["binsJson"] = VisionValue.String(JsonSerializer.Serialize(bins)), ["cdfJson"] = VisionValue.String(JsonSerializer.Serialize(cdf)),
            // 强类型数组 + schema：下游不必再猜 JSON 是计数还是概率，bin 边界固定为 [0,255]。
            ["bins"] = VisionValue.NumberList(bins.Select(value => (double)value).ToArray()),
            ["cdf"] = VisionValue.NumberList(cdf),
            ["histogramSchemaVersion"] = VisionValue.Integer(1),
            ["binMin"] = VisionValue.Double(0), ["binMax"] = VisionValue.Double(255),
            ["cdfLast"] = VisionValue.Double(cdf[^1]),
            ["percentileMethod"] = VisionValue.String(percentileMethod == "linear" ? "linear" : "nearestRank"),
            ["percentileDefinition"] = VisionValue.String(percentileMethod == "linear"
                ? "linear: order statistic at p*(n-1), interpolated between floor/ceil ranks"
                : "nearestRank: ceil(p*n)-th sample value (1-based)"),
            ["sourceKind"] = VisionValue.String(sourceKind),
            ["sourceBitDepth"] = VisionValue.Integer(sourceBitDepth), ["scaleMode"] = VisionValue.String(scaleMode),
            ["bitDepthContract"] = VisionValue.String("8-bit-only; 16-bit input rejected without scaling"),
            ["regionApplied"] = VisionValue.Boolean(regionApplied),
            ["domainPixelCount"] = VisionValue.Integer(count),
            ["sourcePixelCount"] = VisionValue.Integer(sourcePixelCount),
            ["grayConversion"] = VisionValue.String(grayConversion)
        };
        var summary = new Dictionary<string, object?>
        {
            ["found"] = count > 0, ["pixelCount"] = count, ["algorithmBackend"] = "jlvision",
            ["histogramSchemaVersion"] = 1, ["percentileMethod"] = percentileMethod,
            ["sourceKind"] = sourceKind, ["regionApplied"] = regionApplied,
            ["sourceBitDepth"] = sourceBitDepth, ["scaleMode"] = scaleMode,
            ["domainPixelCount"] = count, ["sourcePixelCount"] = sourcePixelCount, ["grayConversion"] = grayConversion
        };
        double? meanOut = null, stdOut = null, lowOut = null, highOut = null;
        if (count > 0)
        {
            var mean = bins.Select((v, i) => (double)v * i).Sum() / count;
            var variance = bins.Select((v, i) => v * (i - mean) * (i - mean)).Sum() / count;
            var entropy = -bins.Where(v => v > 0).Sum(v => { var p = (double)v / count; return p * Math.Log2(p); });
            var stats = new Dictionary<string, double> { ["mean"] = mean, ["stdDev"] = Math.Sqrt(variance), ["minGray"] = Quantile(0), ["maxGray"] = Quantile(100),
                ["median"] = Quantile(50), ["entropy"] = entropy, ["percentileLow"] = Quantile(low), ["percentileHigh"] = Quantile(high) };
            foreach (var (key, value) in stats) { outputs[key] = VisionValue.Double(value); summary[key] = value; }
            meanOut = mean; stdOut = Math.Sqrt(variance); lowOut = stats["percentileLow"]; highOut = stats["percentileHigh"];
        }
        var diag = CoordinateValidation.Diagnostics(Type, ("found", count > 0), ("pixelCount", count), ("lowPercent", low), ("highPercent", high),
            ("mean", meanOut), ("stdDev", stdOut), ("percentileLow", lowOut), ("percentileHigh", highOut),
            ("percentileMethod", percentileMethod),
            ("percentileDefinition", percentileMethod == "linear"
                ? "linear: order statistic at p*(n-1), interpolated between floor/ceil ranks"
                : "nearestRank: ceil(p*n)-th sample value (1-based)"),
            ("histogramSchemaVersion", 1),
            ("binMin", 0), ("binMax", 255), ("cdfLast", cdf[^1]),
            ("sourceKind", sourceKind), ("regionApplied", regionApplied),
            ("sourceBitDepth", sourceBitDepth), ("scaleMode", scaleMode),
            ("domainPixelCount", count), ("sourcePixelCount", sourcePixelCount),
            ("grayConversion", grayConversion),
            ("width", source.Width), ("height", source.Height));
        outputs["diagnostics"] = VisionValue.String(diag);
        summary["diagnostics"] = diag;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));

        double Quantile(double percent)
        {
            if (count == 0) return 0;
            if (percentileMethod != "linear")
            {
                // nearestRank：第 ceil(p*n) 个（1 基）样本值。
                var rank = Math.Max(1d, Math.Ceiling(percent / 100d * count));
                long cumulativeRank = 0;
                for (var i = 0; i < bins.Length; i++)
                {
                    cumulativeRank += bins[i];
                    if (cumulativeRank >= rank) return i;
                }
                return 255;
            }
            // linear：按 (n-1) 插值口径：position=p*(n-1)，在第 floor/ceil 两个顺序统计量之间线性插值。
            var position = percent / 100d * (count - 1);
            var lowerRank = (long)Math.Floor(position);
            var upperRank = Math.Min(count - 1, lowerRank + 1);
            var fraction = position - lowerRank;
            var lowerValue = OrderStatistic(lowerRank);
            var upperValue = OrderStatistic(upperRank);
            return Math.Clamp(lowerValue + fraction * (upperValue - lowerValue), 0, 255);
        }

        double OrderStatistic(long zeroBasedRank)
        {
            long cumulative = 0;
            for (var i = 0; i < bins.Length; i++)
            {
                cumulative += bins[i];
                if (cumulative > zeroBasedRank) return i;
            }
            return 255;
        }
    }
}

