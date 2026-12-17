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
            var emptyDiag = CoordinateValidation.Diagnostics(nodeType,
                ("operation", operation), ("emptyPolicy", emptyPolicy), ("emptyResult", true),
                ("nonZeroCount", 0), ("meanIntensity", 0d), ("maxIntensity", 0d), ("minIntensity", 0d), ("stdIntensity", 0d));
            return new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(VisionImage.Own(emptyMat)),
                    ["meanIntensity"] = VisionValue.Double(0), ["maxIntensity"] = VisionValue.Double(0),
                    ["minIntensity"] = VisionValue.Double(0), ["stdIntensity"] = VisionValue.Double(0),
                    ["nonZeroCount"] = VisionValue.Integer(0), ["diagnostics"] = VisionValue.String(emptyDiag)
                },
                new Dictionary<string, object?>
                {
                    ["operation"] = operation, ["emptyPolicy"] = emptyPolicy, ["emptyResult"] = true,
                    ["nonZeroCount"] = 0, ["algorithmBackend"] = "jlvision", ["diagnostics"] = emptyDiag
                });
        }
        if (source.Width > 16384 || source.Height > 16384)
            throw new InvalidOperationException($"{nodeType} image must be at most 16384 pixels per axis.");
        PreprocessP1Diagnostics.RequirePixelBudget(node, nodeType, source.Mat);
        if (source.Mat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException($"{nodeType} requires an 8-bit image (color is converted to gray).");
        var width = node.GetInt("kernelWidth", 15); var height = node.GetInt("kernelHeight", 15);
        if (width is < 1 or > 255 || height is < 1 or > 255 || width % 2 == 0 || height % 2 == 0)
            throw new InvalidOperationException($"{nodeType} kernel dimensions must be odd in 1..255.");
        if (width > source.Width * 2 + 1 || height > source.Height * 2 + 1)
            throw new InvalidOperationException($"{nodeType} kernel is unreasonably large for the image dimensions.");
        if (width > source.Width && height > source.Height)
            throw new InvalidOperationException($"{nodeType} kernel exceeds the image on both axes; choose a smaller structuring element.");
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
        var outputMat = JLVisionImages.ToMat(output);
        outputMat = PreprocessImageHelpers.ApplyRoiMask(outputMat, applyRoi ? PreprocessP1Diagnostics.ResolveRoi(context, node) : null, token);
        if (outputMat.Empty() || outputMat.Width != source.Width || outputMat.Height != source.Height)
            throw new InvalidOperationException($"{nodeType} produced an unexpected empty or resized result.");
        var total = outputMat.Total();
        var nonZeroCount = total > 0 ? JLVisionOperators.CountNonZero(outputMat) : 0;
        var fgRatio = total > 0 ? (double)nonZeroCount / total : 0;
        JLVisionOperators.MinMax(outputMat, out double minIntensity, out double maxIntensity, out Point minLoc, out Point maxLoc);
        var meanIntensity = JLVisionOperators.Mean(outputMat, out double stdIntensity);
        var energy = meanIntensity * total; // sum of intensities (mean * pixel count)
        var kernelArea = (long)width * height;
        var diag = PreprocessP1Diagnostics.Diagnostics(nodeType, "gray-morphology",
            [
                .. PreprocessP1Diagnostics.DepthFields(source.Mat, outputMat, null, 1d),
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("operation", operation), ("kernelWidth", width), ("kernelHeight", height), ("kernelArea", kernelArea),
                ("inputMode", "gray"), ("colorToGray", "BGR(A)->BT.601 gray"), ("kernelAnchor", "center"),
                ("borderType", "JLVision native default"), ("roiOutsidePreserved", applyRoi),
                ("statisticsIncludeRoiOutside", !applyRoi),
                ("nonZeroRatio", fgRatio), ("nonZeroCount", nonZeroCount),
                ("meanIntensity", meanIntensity), ("maxIntensity", maxIntensity), ("minIntensity", minIntensity), ("stdIntensity", stdIntensity),
                ("energy", energy), ("peakX", maxLoc.X), ("peakY", maxLoc.Y), ("minX", minLoc.X), ("minY", minLoc.Y),
                ("width", outputMat.Width), ("height", outputMat.Height),
                ("sourceWidth", source.Width), ("sourceHeight", source.Height), ("sourceChannels", source.Mat.Channels()),
                ("emptyResult", nonZeroCount == 0)
            ]);
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(VisionImage.Own(outputMat)),
                ["meanIntensity"] = VisionValue.Double(meanIntensity),
                ["maxIntensity"] = VisionValue.Double(maxIntensity),
                ["minIntensity"] = VisionValue.Double(minIntensity),
                ["stdIntensity"] = VisionValue.Double(stdIntensity),
                ["nonZeroCount"] = VisionValue.Integer(nonZeroCount),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["operation"] = operation, ["kernelWidth"] = width, ["kernelHeight"] = height, ["kernelArea"] = kernelArea,
                ["meanIntensity"] = meanIntensity, ["maxIntensity"] = maxIntensity, ["minIntensity"] = minIntensity,
                ["stdIntensity"] = stdIntensity, ["nonZeroCount"] = nonZeroCount, ["nonZeroRatio"] = fgRatio,
                ["energy"] = energy, ["peakX"] = maxLoc.X, ["peakY"] = maxLoc.Y, ["emptyResult"] = nonZeroCount == 0,
                ["algorithmBackend"] = "jlvision", ["diagnostics"] = diag
            });
    }
}

public sealed class GrayHistogramNode : IVisionNodeExecutor
{
    public string Type => "measure.grayHistogram";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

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

public sealed class RegionFromRoiNode : IVisionNodeExecutor
{
    public string Type => "region.fromRoi";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var width = node.GetInt("canvasWidth", 512); var height = node.GetInt("canvasHeight", 384);
        var canvasSource = "canvasParameters";
        if (context.TryGetValue("image", out var image)) { var source = image.Require<VisionImage>("image"); width = source.Width; height = source.Height; canvasSource = "image"; }
        if (width is < 1 or > 16384 || height is < 1 or > 16384 || (long)width * height > 64_000_000)
            throw new InvalidOperationException("ROI canvas must be 1..16384 per axis and at most 64000000 pixels.");
        var roi = context.TryGetValue("roi", out var input) ? input.Require<VisionRoi>("roi") : node.GetRoi();
        if (roi is null) throw new InvalidOperationException("Connect a ROI or configure a valid roi parameter.");
        var maxRoiPoints = node.GetInt("maxRoiPoints", 100_000);
        if (maxRoiPoints is < 1 or > 1_000_000)
            throw new InvalidOperationException("region.fromRoi maxRoiPoints must be within 1..1000000.");
        var maxBrushOperations = node.GetInt("maxBrushOperations", 10_000);
        if (maxBrushOperations is < 0 or > 100_000)
            throw new InvalidOperationException("region.fromRoi maxBrushOperations must be within 0..100000.");
        var polygonPoints = roi.Points?.Count ?? 0;
        var brushPoints = roi.Strokes?.Sum(stroke => stroke.Points?.Count ?? 0) ?? 0;
        var brushOperations = roi.Strokes?.Count ?? 0;
        if (polygonPoints + brushPoints > maxRoiPoints)
            throw new InvalidOperationException(
                $"region.fromRoi.rasterizationBudgetExceeded: roi has {polygonPoints + brushPoints} point(s) (polygon={polygonPoints}, brush={brushPoints}), above maxRoiPoints={maxRoiPoints}.");
        if (brushOperations > maxBrushOperations)
            throw new InvalidOperationException(
                $"region.fromRoi.rasterizationBudgetExceeded: roi has {brushOperations} brush stroke(s), above maxBrushOperations={maxBrushOperations}.");
        var originalBounds = RoiBounds(roi);
        var brushWarnings = new List<object>();
        var brushAudit = roi.Type == VisionRoiType.Brush ? AuditBrush(roi, width, height, cancellationToken, brushWarnings) : [];
        // Native region generation clips to the most recently initialized image
        // extent. Establish this canvas before rasterizing so the first run does
        // not inherit a smaller image from another node on this worker thread.
        using var nativeCanvas = new JlImage("byte", width, height);
        using var native = Rasterize(roi, width, height, cancellationToken);
        var rasterizedArea = native.AreaCenter(out double _, out double _);
        using var bounds = new JlRegion(0d, 0d, (double)height - 1, (double)width - 1);
        using var clipped = native.Intersection(bounds);
        var clippedRegion = JLVisionRegions.FromNative(clipped, width, height, cancellationToken);
        var clippedBounds = RegionBounds(clippedRegion);
        using var inverted = node.GetBool("invert", false) ? bounds.Difference(clipped) : null;
        var result = RegionShapeProcessing.Result(inverted ?? clipped, width, height, cancellationToken);
        var outputRegion = result.Outputs["region"].Require<VisionRegion>("region");
        var outputArea = JLVisionRegions.PixelArea(outputRegion);
        var clippedPixels = Math.Max(0d, rasterizedArea - JLVisionRegions.PixelArea(clippedRegion));
        var clippedRatio = rasterizedArea > 0 ? clippedPixels / rasterizedArea : 0d;
        var outputBounds = RegionBounds(outputRegion);
        var warnings = new List<object>(brushWarnings);
        if (roi.Type == VisionRoiType.Brush && outputArea == 0)
            warnings.Add(new { code = "brush-erased-all", message = "All brush pixels were erased; found=false." });
        if (rasterizedArea <= 0)
            warnings.Add(new { code = "roi-outside-canvas", message = $"ROI type {roi.Type} intersects no canvas pixel; found=false." });
        else if (clippedRatio > 0.5)
            warnings.Add(new { code = "roi-clipped", clippedRatio, clippedPixels, message = "More than half of the ROI lies outside the canvas; enlarge the canvas or move the ROI." });
        var warningArray = warnings.ToArray();
        var auditJson = JsonSerializer.Serialize(brushAudit);
        var warningsJson = JsonSerializer.Serialize(warningArray);
        var diagnostics = CoordinateValidation.Diagnostics(Type, new (string Key, object? Value)[]
        {
            ("found", outputArea > 0), ("width", width), ("height", height),
            ("canvasSource", canvasSource), ("originalBounds", originalBounds), ("clippedBounds", clippedBounds),
            ("effectiveBounds", outputBounds),
            ("rasterizedArea", rasterizedArea), ("clippedPixels", clippedPixels), ("clippedRatio", clippedRatio),
            ("invert", node.GetBool("invert", false)), ("complementArea", node.GetBool("invert", false) ? outputArea : 0),
            ("brushOperationCount", brushAudit.Count), ("roiPointCount", polygonPoints + brushPoints),
            ("maxRoiPoints", maxRoiPoints), ("brushStrokeCount", brushOperations), ("maxBrushOperations", maxBrushOperations),
            ("warningCount", warningArray.Length)
        });
        var outputs = new Dictionary<string, VisionValue>(result.Outputs)
        {
            ["diagnostics"] = VisionValue.String(diagnostics), ["brushAudit"] = VisionValue.String(auditJson),
            ["warningsJson"] = VisionValue.String(warningsJson), ["warningCount"] = VisionValue.Integer(warningArray.Length)
        };
        var summary = new Dictionary<string, object?>(result.Summary)
        {
            ["canvasSource"] = canvasSource, ["originalBounds"] = originalBounds, ["clippedBounds"] = clippedBounds,
            ["effectiveBounds"] = outputBounds,
            ["rasterizedArea"] = rasterizedArea, ["clippedPixels"] = clippedPixels, ["clippedRatio"] = clippedRatio,
            ["complementArea"] = node.GetBool("invert", false) ? outputArea : 0,
            ["brushOperationCount"] = brushAudit.Count, ["brushAudit"] = brushAudit,
            ["warningCount"] = warningArray.Length, ["warnings"] = warningArray, ["diagnostics"] = diagnostics
        };
        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }

    private static object RoiBounds(VisionRoi roi)
    {
        if (roi.Type == VisionRoiType.Rectangle)
        {
            var x = roi.X ?? 0; var y = roi.Y ?? 0; var w = roi.Width ?? 0; var h = roi.Height ?? 0;
            return new { x, y, width = w, height = h };
        }
        if (roi.Type == VisionRoiType.Circle)
        {
            var x = roi.X ?? 0; var y = roi.Y ?? 0; var r = roi.Radius ?? 0;
            return new { x = x - r, y = y - r, width = r * 2, height = r * 2 };
        }
        var points = roi.Type == VisionRoiType.Polygon ? roi.Points ?? [] : roi.Strokes?.SelectMany(s => s.Points ?? []).ToArray() ?? [];
        if (points.Count == 0) return new { x = 0d, y = 0d, width = 0d, height = 0d };
        var minX = points.Min(p => p.X); var maxX = points.Max(p => p.X); var minY = points.Min(p => p.Y); var maxY = points.Max(p => p.Y);
        return new { x = minX, y = minY, width = maxX - minX, height = maxY - minY };
    }

    private static object RegionBounds(VisionRegion region)
    {
        if (region.Components.Count == 0) return new { x = 0, y = 0, width = 0, height = 0 };
        var left = region.Components.Min(c => c.Runs.Min(r => r.StartColumn));
        var right = region.Components.Max(c => c.Runs.Max(r => r.EndColumn));
        var top = region.Components.Min(c => c.Runs.Min(r => r.Row));
        var bottom = region.Components.Max(c => c.Runs.Max(r => r.Row));
        return new { x = left, y = top, width = right - left + 1, height = bottom - top + 1 };
    }

    private static List<object> AuditBrush(VisionRoi roi, int width, int height, CancellationToken cancellationToken, List<object> warnings)
    {
        var audit = new List<object>();
        using var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        var strokes = roi.Strokes ?? [];
        for (var i = 0; i < strokes.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stroke = strokes[i];
            VisionRoiOpenCvExtensions.DrawBrushStrokes(mask, [stroke], cancellationToken: cancellationToken);
            var area = Cv2.CountNonZero(mask);
            object? warning = null;
            if (stroke.Mode == VisionRoiStrokeMode.Erase && area == 0)
                warning = new { code = "brush-erased-all", operationIndex = i, message = "Erase operation removed all pixels." };
            else if (stroke.Mode == VisionRoiStrokeMode.Erase && stroke.Points.Any(p => p.X < 0 || p.Y < 0 || p.X >= width || p.Y >= height))
                warning = new { code = "brush-erase-crosses-canvas", operationIndex = i, message = "Erase operation extends outside the canvas." };
            if (warning is not null) warnings.Add(warning);
            audit.Add(new
            {
                operationIndex = i, mode = stroke.Mode.ToString().ToLowerInvariant(), shape = "brush",
                width = stroke.Width, points = stroke.Points, areaAfter = area, warning
            });
        }
        return audit;
    }
    private static JlRegion Rasterize(VisionRoi roi, int canvasWidth, int canvasHeight, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        static void Check(params double[] values)
        {
            if (values.Any(v => !double.IsFinite(v) || Math.Abs(v) > 32768)) throw new InvalidOperationException("ROI coordinates and sizes must be finite within +/-32768.");
        }
        var result = new JlRegion();
        try
        {
            var x = roi.X ?? 0; var y = roi.Y ?? 0;
            switch (roi.Type)
            {
                case VisionRoiType.Rectangle:
                    var w = roi.Width ?? 0; var h = roi.Height ?? 0; Check(x, y, w, h);
                    if (w < 0 || h < 0) throw new InvalidOperationException("ROI rectangle dimensions must be nonnegative.");
                    var left = Math.Ceiling(x); var top = Math.Ceiling(y); var right = Math.Ceiling(x + w) - 1; var bottom = Math.Ceiling(y + h) - 1;
                    if (right < left || bottom < top) result.GenEmptyRegion(); else result.GenRectangle1(top, left, bottom, right);
                    break;
                case VisionRoiType.Circle:
                    var radius = roi.Radius ?? 0; Check(x, y, radius);
                    if (radius < 0) throw new InvalidOperationException("ROI radius must be nonnegative.");
                    if (radius == 0) result.GenEmptyRegion(); else result.GenCircle(y, x, radius);
                    break;
                case VisionRoiType.Polygon:
                    var points = roi.Points ?? [];
                    if (points.Count is < 3 or > 1000 || points.Distinct().Count() < 3) throw new InvalidOperationException("ROI polygon requires 3..1000 points and at least three distinct vertices.");
                    foreach (var point in points)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Check(point.X, point.Y);
                    }
                    using (var rows = new JlTuple(points.Select(p => p.Y).ToArray()))
                    using (var cols = new JlTuple(points.Select(p => p.X).ToArray())) result.GenRegionPolygonFilled(rows, cols);
                    break;
                case VisionRoiType.Brush:
                {
                    using var mask = roi.BuildMask(new Size(canvasWidth, canvasHeight), cancellationToken);
                    var pixels = new byte[checked(canvasWidth * canvasHeight)];
                    Marshal.Copy(mask.Data, pixels, 0, pixels.Length);
                    var rows = new List<int>();
                    var starts = new List<int>();
                    var ends = new List<int>();
                    for (var row = 0; row < canvasHeight; row++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var column = 0;
                        while (column < canvasWidth)
                        {
                            while (column < canvasWidth && pixels[row * canvasWidth + column] == 0) column++;
                            if (column >= canvasWidth) break;
                            var start = column;
                            while (column < canvasWidth && pixels[row * canvasWidth + column] > 0) column++;
                            rows.Add(row); starts.Add(start); ends.Add(column - 1);
                            if (rows.Count > VisionRegion.MaxRuns)
                                throw new InvalidOperationException("Brush ROI exceeds the 1000000-run limit.");
                        }
                    }
                    if (rows.Count == 0) result.GenEmptyRegion();
                    else
                    {
                        using var nativeRows = new JlTuple(rows.ToArray());
                        using var nativeStarts = new JlTuple(starts.ToArray());
                        using var nativeEnds = new JlTuple(ends.ToArray());
                        result.GenRegionRuns(nativeRows, nativeStarts, nativeEnds);
                    }
                    break;
                }
                default: throw new InvalidOperationException("Unsupported ROI shape.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
