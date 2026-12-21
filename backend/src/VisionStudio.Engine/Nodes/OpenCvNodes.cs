using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class SyntheticImageNode : IVisionNodeExecutor
{
    private const int PatternRectangleWidth = 115;
    private const int PatternRectangleHeight = 70;
    private const int PatternCircleRadius = 80;
    private const double RectangleOffsetX = -250;
    private const double RectangleOffsetY = -175;
    private const double LineStartOffsetX = -280;
    private const double LineStartOffsetY = 180;
    private const double LineEndOffsetX = 280;
    private const double LineEndOffsetY = 145;

    public string Type => "image.synthetic";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var width = node.GetInt("width", 1280);
        var height = node.GetInt("height", 960);
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 10_000 or > 500_000_000)
            throw new InvalidOperationException("image.synthetic maxPixels must be within 10000..500000000.");
        if ((long)width * height > maxPixels)
            throw new InvalidOperationException(
                $"image.synthetic.pixelBudgetExceeded: {width}x{height} needs {(long)width * height} pixels, above maxPixels={maxPixels}.");
        var centerX = node.GetInt("centerX", width / 2);
        var centerY = node.GetInt("centerY", height / 2);
        var radius = node.GetInt("radius", PatternCircleRadius);
        var placementMode = node.GetString("placementMode", "fixed");
        var sampleIndex = node.GetInt("sampleIndex", 0);
        var offsetStepX = node.GetDouble("offsetStepX", 20);
        var offsetStepY = node.GetDouble("offsetStepY", 0);
        var angleStepDeg = node.GetDouble("angleStepDeg", 5);
        var randomSeed = node.GetInt("randomSeed", 1);
        var maxOffsetX = node.GetDouble("maxOffsetX", 160);
        var maxOffsetY = node.GetDouble("maxOffsetY", 100);
        var maxAngleDeg = node.GetDouble("maxAngleDeg", 15);

        if (width is < 1 or > 16384 || height is < 1 or > 16384 || radius is < 1 or > 10000)
            throw new InvalidOperationException("Synthetic image width/height must be 1..16384 and radius must be 1..10000.");
        if (!double.IsFinite(centerX) || !double.IsFinite(centerY))
            throw new InvalidOperationException("Synthetic image centre coordinates must be finite.");
        if (sampleIndex is < 0 or > 10_000)
            throw new InvalidOperationException("Sample Index must be between 0 and 10000.");
        if (new[] { offsetStepX, offsetStepY, angleStepDeg, maxOffsetX, maxOffsetY, maxAngleDeg }.Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("Synthetic image placement parameters must be finite numbers.");
        if (maxOffsetX < 0 || maxOffsetY < 0 || maxAngleDeg < 0 || maxAngleDeg > 180)
            throw new InvalidOperationException("Random shift ranges must be non-negative and maximum angle must be between 0 and 180 degrees.");

        var offsetX = 0d;
        var offsetY = 0d;
        var angleDeg = 0d;
        var effectiveRandomSeed = randomSeed;
        switch (placementMode)
        {
            case "fixed":
                break;
            case "sequence":
                offsetX = sampleIndex * offsetStepX;
                offsetY = sampleIndex * offsetStepY;
                angleDeg = sampleIndex * angleStepDeg;
                break;
            case "seededRandom":
            {
                var state = unchecked((uint)randomSeed) ^ unchecked((uint)sampleIndex * 0x9E3779B9u) ^ 0xA341316Cu;
                if (state == 0) state = 0x6D2B79F5u;
                offsetX = (NextUnit(ref state) * 2 - 1) * maxOffsetX;
                offsetY = (NextUnit(ref state) * 2 - 1) * maxOffsetY;
                angleDeg = (NextUnit(ref state) * 2 - 1) * maxAngleDeg;
                break;
            }
            case "randomEachRun":
            {
                effectiveRandomSeed = Random.Shared.Next(0, int.MaxValue);
                var random = new Random(effectiveRandomSeed);
                var placementFound = false;
                for (var attempt = 0; attempt < 2048; attempt++)
                {
                    offsetX = (random.NextDouble() * 2 - 1) * maxOffsetX;
                    offsetY = (random.NextDouble() * 2 - 1) * maxOffsetY;
                    angleDeg = (random.NextDouble() * 2 - 1) * maxAngleDeg;
                    if (!FitsImage(width, height, centerX, centerY, radius, offsetX, offsetY, angleDeg))
                        continue;

                    placementFound = true;
                    break;
                }

                if (!placementFound)
                    throw new InvalidOperationException($"Could not place a random pattern inside the {width}×{height} image. Reduce the random shift/angle ranges or enlarge the image.");
                break;
            }
            default:
                throw new InvalidOperationException($"Unsupported synthetic image placement mode '{placementMode}'.");
        }

        // Fixed mode validates the circle but keeps legacy canvas clipping for decorative
        // rectangles/lines; diagnostics still report placement and circle visibility.
        if (placementMode == "fixed" && !CircleFitsImage(width, height, centerX, centerY, radius))
            throw new InvalidOperationException($"Fixed synthetic circle is outside the {width}x{height} canvas. Reduce radius or move centerX/centerY inside the canvas.");

        var anchorX = centerX + offsetX;
        var anchorY = centerY + offsetY;
        var radians = angleDeg * Math.PI / 180d;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        (double X, double Y) Transform(double x, double y) =>
            (anchorX + cos * x + sin * y, anchorY - sin * x + cos * y);
        var rectangle = new[]
        {
            Transform(RectangleOffsetX, RectangleOffsetY),
            Transform(RectangleOffsetX + PatternRectangleWidth - 1, RectangleOffsetY),
            Transform(RectangleOffsetX + PatternRectangleWidth - 1, RectangleOffsetY + PatternRectangleHeight - 1),
            Transform(RectangleOffsetX, RectangleOffsetY + PatternRectangleHeight - 1)
        };
        var lineStart = Transform(LineStartOffsetX, LineStartOffsetY);
        var lineEnd = Transform(LineEndOffsetX, LineEndOffsetY);

        var requestedOffsetX = offsetX;
        var requestedOffsetY = offsetY;
        var placementAdjusted = false;
        if (placementMode != "fixed")
        {
            if (!FitsImage(width, height, centerX, centerY, radius, offsetX, offsetY, angleDeg))
            {
                if (!TryFitWithinImage(width, height, centerX, centerY, radius, angleDeg, ref offsetX, ref offsetY))
                    throw new InvalidOperationException($"The rotated synthetic pattern cannot fit inside the {width}×{height} image. Reduce its angle or enlarge the image.");

                placementAdjusted = true;
                anchorX = centerX + offsetX;
                anchorY = centerY + offsetY;
                radians = angleDeg * Math.PI / 180d;
                cos = Math.Cos(radians);
                sin = Math.Sin(radians);
                (double X, double Y) AdjustedTransform(double x, double y) =>
                    (anchorX + cos * x + sin * y, anchorY - sin * x + cos * y);
                for (var i = 0; i < rectangle.Length; i++)
                {
                    var localX = i is 1 or 2 ? RectangleOffsetX + PatternRectangleWidth - 1 : RectangleOffsetX;
                    var localY = i is 2 or 3 ? RectangleOffsetY + PatternRectangleHeight - 1 : RectangleOffsetY;
                    rectangle[i] = AdjustedTransform(localX, localY);
                }
                lineStart = AdjustedTransform(LineStartOffsetX, LineStartOffsetY);
                lineEnd = AdjustedTransform(LineEndOffsetX, LineEndOffsetY);
            }
        }

        var visibleAreaRatio = CircleVisibleAreaRatio(width, height, anchorX, anchorY, radius);
        var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(28));
        Cv2.Circle(mat, new Point((int)Math.Round(anchorX), (int)Math.Round(anchorY)), radius, Scalar.All(225), -1, LineTypes.AntiAlias);
        if (Math.Abs(angleDeg % 360d) < 1e-9)
            Cv2.Rectangle(mat, new Rect((int)Math.Round(anchorX + RectangleOffsetX), (int)Math.Round(anchorY + RectangleOffsetY), PatternRectangleWidth, PatternRectangleHeight), Scalar.All(95), -1);
        else
            Cv2.FillConvexPoly(mat, rectangle.Select(ToPixel).ToArray(), Scalar.All(95), LineTypes.AntiAlias);
        Cv2.Line(mat, ToPixel(lineStart), ToPixel(lineEnd), Scalar.All(125), 5, LineTypes.AntiAlias);
        var image = VisionImage.Own(mat);
        image.SetMetadata(new Dictionary<string, string>
        {
            ["placementMode"] = placementMode,
            ["sampleIndex"] = sampleIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["randomSeed"] = effectiveRandomSeed.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["offsetX"] = offsetX.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            ["offsetY"] = offsetY.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            ["angleDeg"] = angleDeg.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            ["centerX"] = anchorX.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            ["centerY"] = anchorY.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            ["radius"] = radius.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["visibleAreaRatio"] = visibleAreaRatio.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)
        });

        var overlays = new List<VisionOverlay>();
        if (Math.Abs(angleDeg % 360d) < 1e-9)
            overlays.Add(new("synthetic-rect", VisionOverlayType.Rectangle,
                X: anchorX + RectangleOffsetX, Y: anchorY + RectangleOffsetY,
                Width: PatternRectangleWidth, Height: PatternRectangleHeight, Stroke: "#40a9ff", StrokeWidth: 1.5));
        else
            overlays.Add(new("synthetic-rect", VisionOverlayType.Polygon,
                Points: rectangle.Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray(), Stroke: "#40a9ff", StrokeWidth: 1.5));
        overlays.Add(new("synthetic-line", VisionOverlayType.Line,
            X: lineStart.X, Y: lineStart.Y, X2: lineEnd.X, Y2: lineEnd.Y, Stroke: "#9254de", StrokeWidth: 1.5));

        var synthMat = image.Mat;
        JLVisionOperators.MinMax(synthMat, out double synthMin, out double synthMax);
        var synthMean = JLVisionOperators.Mean(synthMat);
        var synthDiag = CoordinateValidation.Diagnostics(Type, ("width", width), ("height", height), ("channels", synthMat.Channels()),
            ("placementMode", placementMode), ("sampleIndex", sampleIndex), ("randomSeed", effectiveRandomSeed),
            ("offsetX", offsetX), ("offsetY", offsetY), ("angleDeg", angleDeg),
            ("requestedOffsetX", requestedOffsetX), ("requestedOffsetY", requestedOffsetY),
            ("placementAdjusted", placementAdjusted), ("visibleAreaRatio", visibleAreaRatio),
            ("meanIntensity", synthMean), ("minIntensity", synthMin), ("maxIntensity", synthMax));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image), ["width"] = VisionValue.Integer(width), ["height"] = VisionValue.Integer(height), ["channels"] = VisionValue.Integer(synthMat.Channels()), ["meanIntensity"] = VisionValue.Double(synthMean), ["minIntensity"] = VisionValue.Double(synthMin), ["maxIntensity"] = VisionValue.Double(synthMax), ["diagnostics"] = VisionValue.String(synthDiag) },
            new Dictionary<string, object?>
            {
                ["size"] = $"{width}x{height}",
                ["circle"] = $"({anchorX:0.##},{anchorY:0.##}) r={radius}",
                ["placementMode"] = placementMode,
                ["sampleIndex"] = sampleIndex,
                ["randomSeed"] = effectiveRandomSeed,
                ["offsetX"] = Math.Round(offsetX, 3),
                ["offsetY"] = Math.Round(offsetY, 3),
                ["angleDeg"] = Math.Round(angleDeg, 3),
                ["placementAdjusted"] = placementAdjusted,
                ["requestedOffsetX"] = Math.Round(requestedOffsetX, 3),
                ["requestedOffsetY"] = Math.Round(requestedOffsetY, 3),
                ["visibleAreaRatio"] = visibleAreaRatio,
                ["metadata"] = image.Metadata
            },
            overlays));
    }

    private static bool CircleFitsImage(int width, int height, double centerX, double centerY, int radius)
        => centerX - radius >= 0 && centerY - radius >= 0
            && centerX + radius <= width - 1 && centerY + radius <= height - 1;

    private static double CircleVisibleAreaRatio(int width, int height, double centerX, double centerY, int radius)
    {
        if (CircleFitsImage(width, height, centerX, centerY, radius)) return 1;
        var left = Math.Max(0, centerX - radius);
        var right = Math.Min(width - 1, centerX + radius);
        if (right <= left) return 0;
        const int slices = 1024;
        var step = (right - left) / slices;
        var visibleArea = 0d;
        for (var i = 0; i < slices; i++)
        {
            var x = left + (i + 0.5) * step;
            var half = Math.Sqrt(Math.Max(0, radius * radius - (x - centerX) * (x - centerX)));
            var top = Math.Max(0, centerY - half);
            var bottom = Math.Min(height - 1, centerY + half);
            visibleArea += Math.Max(0, bottom - top) * step;
        }
        return Math.Clamp(visibleArea / (Math.PI * radius * radius), 0, 1);
    }

    private static Point ToPixel((double X, double Y) point)
        => new((int)Math.Round(point.X), (int)Math.Round(point.Y));

    private static bool FitsImage(int width, int height, int centerX, int centerY, int radius,
        double offsetX, double offsetY, double angleDeg)
    {
        const double margin = 3;
        var bounds = GetPatternBounds(centerX, centerY, radius, offsetX, offsetY, angleDeg);
        var maxX = width - 1 - margin;
        var maxY = height - 1 - margin;
        return bounds.MinX >= margin && bounds.MinY >= margin
            && bounds.MaxX <= maxX && bounds.MaxY <= maxY;
    }

    private static bool TryFitWithinImage(int width, int height, int centerX, int centerY, int radius,
        double angleDeg, ref double offsetX, ref double offsetY)
    {
        const double margin = 3;
        const double roundingSafety = 1e-6;
        var maxX = width - 1 - margin;
        var maxY = height - 1 - margin;
        var bounds = GetPatternBounds(centerX, centerY, radius, offsetX, offsetY, angleDeg);
        if (!double.IsFinite(bounds.MinX) || !double.IsFinite(bounds.MinY)
            || !double.IsFinite(bounds.MaxX) || !double.IsFinite(bounds.MaxY)
            || bounds.MaxX - bounds.MinX > maxX - margin
            || bounds.MaxY - bounds.MinY > maxY - margin)
            return false;

        var shiftX = bounds.MinX < margin ? margin - bounds.MinX + roundingSafety
            : bounds.MaxX > maxX ? maxX - bounds.MaxX - roundingSafety : 0;
        var shiftY = bounds.MinY < margin ? margin - bounds.MinY + roundingSafety
            : bounds.MaxY > maxY ? maxY - bounds.MaxY - roundingSafety : 0;
        offsetX += shiftX;
        offsetY += shiftY;
        return FitsImage(width, height, centerX, centerY, radius, offsetX, offsetY, angleDeg);
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) GetPatternBounds(
        int centerX, int centerY, int radius, double offsetX, double offsetY, double angleDeg)
    {
        var anchorX = centerX + offsetX;
        var anchorY = centerY + offsetY;
        var radians = angleDeg * Math.PI / 180d;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        (double X, double Y) Transform(double x, double y) =>
            (anchorX + cos * x + sin * y, anchorY - sin * x + cos * y);

        var points = new[]
        {
            Transform(RectangleOffsetX, RectangleOffsetY),
            Transform(RectangleOffsetX + PatternRectangleWidth - 1, RectangleOffsetY),
            Transform(RectangleOffsetX + PatternRectangleWidth - 1, RectangleOffsetY + PatternRectangleHeight - 1),
            Transform(RectangleOffsetX, RectangleOffsetY + PatternRectangleHeight - 1),
            Transform(LineStartOffsetX, LineStartOffsetY),
            Transform(LineEndOffsetX, LineEndOffsetY)
        };
        return (
            Math.Min(anchorX - radius, points.Min(point => point.X)),
            Math.Min(anchorY - radius, points.Min(point => point.Y)),
            Math.Max(anchorX + radius, points.Max(point => point.X)),
            Math.Max(anchorY + radius, points.Max(point => point.Y)));
    }

    private static double NextUnit(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return (state & 0x00FFFFFFu) / 16777216d;
    }
}

public sealed class ThresholdNode : IVisionNodeExecutor
{
    /// <summary>手动阈值选中比例低于/高于这两个门限时视为配置异常（0.05% / 99.95%）。</summary>
    internal const double ExtremeLowRatio = 0.0005;
    internal const double ExtremeHighRatio = 0.9995;

    public string Type => "image.threshold";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var mode = node.GetString("mode", "manual").Trim().ToLowerInvariant();
        var computeDomain = NativeThresholdCore.ParseComputeDomain(node, Type);
        var inputBitDepth = PreprocessImageHelpers.InputBitDepth(node, Type);
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(DefaultBackend: "jlvision"), cancellationToken: cancellationToken);
        // 原生位深只在 16 位/浮点输入上启用；8 位输入本来就是原生精度，继续走 legacy 路径避免行为漂移。
        if (computeDomain == NativeThresholdCore.Native && (mode is "adaptive" or "manual" or "otsu"))
        {
            var probe = ctx.SourceMat;
            if (probe.Depth() != MatType.CV_8U)
            {
                var native = NativeThresholdCore.Execute(context, node, mode, cancellationToken);
                return ValueTask.FromResult(EnrichThresholdResult(ctx, native, mode, node.GetBool("invert", false), cancellationToken));
            }
        }
        if (mode == "adaptive")
        {
            // 自适应与 Otsu 已合并为阈值模式的取值：直接调用内部实现，输出由本节点统一补齐。
            var adaptive = AdaptiveThresholdCore.Execute(context, node, Type, cancellationToken);
            return ValueTask.FromResult(EnrichThresholdResult(ctx, adaptive, "adaptive", node.GetBool("invert", false), cancellationToken));
        }
        if (mode == "otsu")
        {
            var otsu = OtsuThresholdCore.Execute(context, node, Type, cancellationToken);
            return ValueTask.FromResult(EnrichThresholdResult(ctx, otsu, "otsu", node.GetBool("invert", false), cancellationToken));
        }
        if (mode != "manual") throw new InvalidOperationException($"Unsupported threshold mode '{mode}'.");

        var sourceImage = ctx.Source;
        var source = ctx.SourceMat;
        var threshold = node.GetDouble("threshold", 128);
        if (!double.IsFinite(threshold) || threshold is < 0 or > 255)
            throw new InvalidOperationException("Manual threshold must be finite in 0..255.");
        var maxValue = node.GetDouble("maxValue", 255);
        if (!double.IsFinite(maxValue) || maxValue is < 1 or > 255)
            throw new InvalidOperationException("image.threshold maxValue (foreground value) must be finite in 1..255.");
        var invert = node.GetBool("invert", false);
        var roi = ctx.Roi;
        var byteScale = source.Depth() == MatType.CV_16U ? PreprocessImageHelpers.ByteScale(inputBitDepth) : 1d;
        var started = Stopwatch.StartNew();

        var gray = PreprocessImageHelpers.ToGray8(source, out var converted, out var ownedGray, inputBitDepth);
        Mat? output = null;
        try
        {
            using var domain = ThresholdStatisticsDomain.Create(gray, roi, cancellationToken);
            var thresholded = ImageTransformOutput.Create(target =>
                JLVisionOperators.Threshold(gray, target, threshold, maxValue, invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary));
            output = PreprocessImageHelpers.ApplyMask(thresholded, domain.Mask, cancellationToken);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(VisionImage.Own(output)),
                ["threshold"] = VisionValue.Double(threshold)
            };
            var summary = new Dictionary<string, object?>
            {
                ["mode"] = "manual",
                ["threshold"] = threshold,
                ["maxValue"] = maxValue,
                ["invert"] = invert,
                ["autoGray"] = converted,
                ["inputBitDepth"] = inputBitDepth?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "auto",
                ["byteScale"] = byteScale,
                ["roi"] = roi?.Type.ToString() ?? "FullImage"
            };
            var (clipped, nonFinite) = PreprocessP1Diagnostics.ConversionStats(source, inputBitDepth, byteScale);
            DefectNodeHelpers.AttachByteStats(outputs, summary, output, Type,
                [
                    ("schemaVersion", PreprocessP1Diagnostics.SchemaVersion),
                    ("algorithm", "manual"),
                    .. PreprocessP1Diagnostics.DepthFields(source, output, inputBitDepth, byteScale,
                        clippedPixelCount: clipped, nonFinitePixelCount: nonFinite),
                    ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                    ("computeDomain", computeDomain),
                    ("thresholdUnits", NativeThresholdCore.UnitsLabel(computeDomain, source)),
                    ("mode", "manual"),
                    ("threshold", threshold),
                    ("invert", invert),
                    ("autoGray", converted),
                    ("inputBitDepthUsed", inputBitDepth?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? (source.Depth() == MatType.CV_16U ? "16" : "8")),
                    ("byteScale", byteScale),
                    ("roiBounds", $"{domain.Rect.X},{domain.Rect.Y},{domain.Rect.Width},{domain.Rect.Height}"),
                    ("foregroundDenominator", "ROI pixels; empty ROI fails before thresholding")
                ]);
            outputs["nonZeroCount"] = VisionValue.Integer(Convert.ToInt64(summary["nonZeroCount"]!));
            // 分母必须是 ROI 像素数：ROI 外已清零但仍占面积，用整图面积会让 ROI 越小、占比越接近 0。
            // 分子是 long，必须显式转 double，否则 10000/20000 走整除得 0。
            var nonZeroCount = Convert.ToInt64(summary["nonZeroCount"]!);
            var fgRatio = domain.PixelCount > 0 ? (double)nonZeroCount / domain.PixelCount : 0d;
            outputs["foregroundRatio"] = VisionValue.Double(fgRatio);
            summary["foregroundRatio"] = Math.Round(fgRatio, 6);
            summary["domainPixels"] = domain.PixelCount;
            var warnings = new List<string>();
            // 自检：手动阈值选中几乎为空或几乎全选，通常是阈值/极性/ROI 配错。此时额外算一次 Otsu 给出对照值，
            // 正常取值不付这份代价。前景占比已含 ROI 口径，所以告警对 ROI 同样成立。
            if (fgRatio <= ThresholdNode.ExtremeLowRatio || fgRatio >= ThresholdNode.ExtremeHighRatio)
            {
                var suggested = OtsuThresholdCore.Level(gray, domain, cancellationToken);
                var warning = $"manual threshold {threshold:0.###} selected {fgRatio * 100:0.###}% of the domain ({nonZeroCount} px of {domain.PixelCount}); Otsu suggests {suggested:0.###}. Check the level, invert, or the ROI.";
                warnings.Add(fgRatio == 0 ? "all-black-output" : fgRatio >= 1.0 - 1e-12 ? "all-white-output" : "extreme-foreground-ratio");
                outputs["warningCount"] = VisionValue.Integer(warnings.Count);
                summary["warningCount"] = warnings.Count;
                summary["thresholdWarning"] = warning;
                summary["suggestedThreshold"] = suggested;
            }

            var statsJson = JsonSerializer.Serialize(new
            {
                mode = "manual",
                computeDomain,
                units = NativeThresholdCore.UnitsLabel(computeDomain, source),
                threshold,
                invert,
                foregroundRatio = Math.Round(fgRatio, 6),
                nonZeroCount,
                domainPixels = domain.PixelCount,
                nonFinitePixelCount = ctx.NonFinitePixelCount,
                allBlack = nonZeroCount == 0,
                allWhite = domain.PixelCount > 0 && nonZeroCount >= domain.PixelCount
            });
            outputs["thresholdStatsJson"] = VisionValue.String(statsJson);
            summary["thresholdStatsJson"] = statsJson;

            summary["processingTimeMs"] = started.Elapsed.TotalMilliseconds;
            cancellationToken.ThrowIfCancellationRequested();
            var outImg = outputs["image"].Require<VisionImage>("image");
            return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(outputs, summary),
                outputImage: outImg, outputColorSpace: "gray", algorithmBackend: "jlvision", warnings: warnings));
        }
        catch
        {
            output?.Dispose();
            throw;
        }
        finally
        {
            ownedGray?.Dispose();
        }
    }

    private static NodeExecutorResult EnrichThresholdResult(PreprocessContext ctx, NodeExecutorResult inner, string mode, bool invert, CancellationToken cancellationToken)
    {
        var outputs = new Dictionary<string, VisionValue>(inner.Outputs);
        var summary = new Dictionary<string, object?>(inner.Summary) { ["mode"] = mode, ["invert"] = invert };
        if (!outputs.TryGetValue("image", out var imageValue))
            return inner with { Summary = summary };
        var owned = imageValue.Require<VisionImage>("image");
        try
        {
            var existingDiag = outputs.TryGetValue("diagnostics", out var diagValue) ? diagValue.Require<string>("diagnostics") : "{}";
            DefectNodeHelpers.AttachByteStats(outputs, summary, owned.Mat, "image.threshold",
                ("schemaVersion", PreprocessP1Diagnostics.SchemaVersion), ("algorithm", mode), ("mode", mode), ("invert", invert));
            // AttachByteStats 会用“只有字节统计”的新诊断覆盖核心诊断；把核心字段并回来，
            // 否则 Otsu/自适应的 threshold、domainPixels、位深映射和耗时在输出端全部丢失。
            if (outputs.TryGetValue("diagnostics", out var rebuilt) && rebuilt.Value is string rebuiltJson)
            {
                var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
                using (var existing = JsonDocument.Parse(existingDiag))
                    foreach (var property in existing.RootElement.EnumerateObject())
                        merged[property.Name] = property.Value.Clone();
                using (var current = JsonDocument.Parse(rebuiltJson))
                    foreach (var property in current.RootElement.EnumerateObject())
                        merged[property.Name] = property.Value.Clone();
                var mergedJson = JsonSerializer.Serialize(merged);
                outputs["diagnostics"] = VisionValue.String(mergedJson);
                summary["diagnostics"] = mergedJson;
            }
            outputs["nonZeroCount"] = VisionValue.Integer(Convert.ToInt64(summary["nonZeroCount"]!));
            // foregroundRatio 只由 adaptive/Otsu 核心在统计域内产出（分母是 ROI 像素数）。这里不再兜底，
            // 否则会多出一个"分母是整图面积"的第二真值来源，ROI 越小占比越偏。
            if (!outputs.ContainsKey("threshold") && summary.TryGetValue("threshold", out var thr) && thr is double d)
                outputs["threshold"] = VisionValue.Double(d);

            var warnings = new List<string>();
            var nonZero = Convert.ToInt64(summary["nonZeroCount"]!);
            var domainPixels = summary.TryGetValue("domainPixels", out var dp) && dp is not null ? Convert.ToInt64(dp) : (long)owned.Mat.Total();
            var fgRatio = outputs.TryGetValue("foregroundRatio", out var fgVal) && fgVal.Value is double fgd
                ? fgd
                : (domainPixels > 0 ? (double)nonZero / domainPixels : 0d);
            if (fgRatio <= ThresholdNode.ExtremeLowRatio)
                warnings.Add(nonZero == 0 ? "all-black-output" : "extreme-low-foreground-ratio");
            else if (fgRatio >= ThresholdNode.ExtremeHighRatio)
                warnings.Add(domainPixels > 0 && nonZero >= domainPixels ? "all-white-output" : "extreme-high-foreground-ratio");

            if (warnings.Count > 0)
            {
                outputs["warningCount"] = VisionValue.Integer(warnings.Count);
                summary["warningCount"] = warnings.Count;
            }

            var computeDomain = summary.TryGetValue("computeDomain", out var cd) && cd is string cds ? cds : "normalized8";
            var statsJson = JsonSerializer.Serialize(new
            {
                mode,
                computeDomain,
                units = NativeThresholdCore.UnitsLabel(computeDomain, ctx.SourceMat),
                threshold = outputs.TryGetValue("threshold", out var tv) && tv.Value is double td ? (double?)td : null,
                invert,
                foregroundRatio = Math.Round(fgRatio, 6),
                nonZeroCount = nonZero,
                domainPixels,
                nonFinitePixelCount = ctx.NonFinitePixelCount,
                allBlack = nonZero == 0,
                allWhite = domainPixels > 0 && nonZero >= domainPixels
            });
            outputs["thresholdStatsJson"] = VisionValue.String(statsJson);
            summary["thresholdStatsJson"] = statsJson;

            cancellationToken.ThrowIfCancellationRequested();
            return PreprocessContract.Finish(ctx, inner with { Outputs = outputs, Summary = summary },
                outputImage: owned, outputColorSpace: "gray", algorithmBackend: "jlvision", warnings: warnings);
        }
        catch
        {
            owned.Dispose();
            throw;
        }
    }
}
