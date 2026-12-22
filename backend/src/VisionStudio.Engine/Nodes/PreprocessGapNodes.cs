using OpenCvSharp;
using System.Diagnostics;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class ClaheNode : IVisionNodeExecutor
{
    public string Type => "image.clahe";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var requestedClipLimit = node.GetDouble("clipLimit", 2);
        var autoClipLimit = node.GetBool("autoClipLimit", false) || requestedClipLimit == 0;
        if (!autoClipLimit && (!double.IsFinite(requestedClipLimit) || requestedClipLimit is < .1 or > 40))
            throw new InvalidOperationException("image.clahe clipLimit must be 0 (auto) or within 0.1..40.");
        var tilesX = node.GetInt("tilesX", 8);
        var tilesY = node.GetInt("tilesY", 8);
        if (tilesX is < 1 or > 64 || tilesY is < 1 or > 64)
            throw new InvalidOperationException("image.clahe tiles must be within 1..64.");
        var colorMode = node.GetString("colorMode", "luminance").Trim().ToLowerInvariant();
        if (colorMode is not ("luminance" or "gray"))
            throw new InvalidOperationException($"image.clahe colorMode '{colorMode}' is not supported (luminance | gray).");
        var inputColorSpace = node.GetString("inputColorSpace", "srgb").Trim().ToLowerInvariant();
        if (inputColorSpace is "auto" or "") inputColorSpace = "srgb";
        if (inputColorSpace is not ("srgb" or "linear"))
            throw new InvalidOperationException("image.clahe inputColorSpace must be srgb or linear.");

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedChannels: [1, 3], AllowedDepths: [MatType.CV_8U, MatType.CV_16U], DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var sourceMat = ctx.SourceMat;
        if (colorMode == "luminance" && sourceMat.Channels() == 3 && inputColorSpace == "linear")
            throw new InvalidOperationException("image.clahe luminance Lab conversion requires sRGB input; linear RGB must be explicitly encoded to sRGB first.");

        Mat? combinedMask = null;
        if (context.TryGetValue("mask", out var maskPortVal))
        {
            var inputMask = maskPortVal.Require<VisionImage>("mask").Mat;
            if (inputMask.Empty() || inputMask.Size() != sourceMat.Size() || inputMask.Type() != MatType.CV_8UC1)
                throw new InvalidOperationException(
                    $"image.clahe mask must be a non-empty CV_8UC1 mask matching {sourceMat.Width}x{sourceMat.Height}.");
            combinedMask = new Mat();
            if (ctx.RoiMask is not null) Cv2.BitwiseAnd(ctx.RoiMask, inputMask, combinedMask);
            else inputMask.CopyTo(combinedMask);
        }

        try
        {
            var roi = ctx.Roi;
            var mask = combinedMask ?? ctx.RoiMask;
            var roiStats = PreprocessP1Diagnostics.Roi(mask, sourceMat.Size());
            if (roiStats.Count <= 0)
                throw new InvalidOperationException("image.clahe.emptyMask: mask/ROI selects no pixels.");
            if (tilesX > roiStats.Bounds.Width || tilesY > roiStats.Bounds.Height)
                throw new InvalidOperationException($"image.clahe tiles {tilesX}x{tilesY} exceed ROI dimensions {roiStats.Bounds.Width}x{roiStats.Bounds.Height}; reduce tiles or enlarge the ROI.");
            var tileWidth = (int)Math.Ceiling(roiStats.Bounds.Width / (double)tilesX);
            var tileHeight = (int)Math.Ceiling(roiStats.Bounds.Height / (double)tilesY);
            var started = Stopwatch.StartNew();
            var reportQualityDelta = ctx.ReportQualityDelta;
            var beforeSnapshot = PreprocessP1Diagnostics.MeasureQuality(sourceMat, mask, cancellationToken);
            var qualityBefore = reportQualityDelta ? beforeSnapshot : (PreprocessP1Diagnostics.QualitySnapshot?)null;

            var clipLimit = autoClipLimit
                ? EstimateClipLimit(beforeSnapshot)
                : requestedClipLimit;
            var localContrastBefore = MeasureLocalTileContrast(sourceMat, mask, roiStats.Bounds, tilesX, tilesY);

            Mat? output = null;
            try
            {
                output = PreprocessEnhancementAlgorithms.Clahe(sourceMat, mask, clipLimit, tilesX, tilesY, colorMode, ctx.ExplicitInputBitDepth);
                cancellationToken.ThrowIfCancellationRequested();
                var image = VisionImage.Own(output);
                output = null;
                var validMaskOut = mask is not null ? VisionImage.Own(mask.Clone()) : null;
                return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
                {
                    var luminanceClipRatio = 0d;
                    if (colorMode == "luminance" && image.Mat.Channels() == 3 && image.Mat.Depth() == MatType.CV_8U)
                    {
                        using var lab = new Mat();
                        Cv2.CvtColor(image.Mat, lab, ColorConversionCodes.BGR2Lab);
                        using var luminance = new Mat();
                        Cv2.ExtractChannel(lab, luminance, 0);
                        using var low = new Mat();
                        using var high = new Mat();
                        Cv2.Compare(luminance, Scalar.All(0), low, CmpTypes.LE);
                        Cv2.Compare(luminance, Scalar.All(255), high, CmpTypes.GE);
                        using var clipped = new Mat();
                        Cv2.BitwiseOr(low, high, clipped);
                        if (mask is not null) Cv2.BitwiseAnd(clipped, mask, clipped);
                        luminanceClipRatio = roiStats.Count == 0 ? 0 : (double)Cv2.CountNonZero(clipped) / roiStats.Count;
                    }
                    var afterSnapshot = PreprocessP1Diagnostics.MeasureQuality(image.Mat, mask, cancellationToken);
                    var noiseAmplification = beforeSnapshot.NoiseSigma > 1e-9
                        ? afterSnapshot.NoiseSigma / beforeSnapshot.NoiseSigma
                        : (afterSnapshot.NoiseSigma > 1e-9 ? afterSnapshot.NoiseSigma : 1d);
                    var globalContrastRatio = beforeSnapshot.Contrast > 1e-9
                        ? afterSnapshot.Contrast / beforeSnapshot.Contrast
                        : 1d;
                    var localContrastAfter = MeasureLocalTileContrast(image.Mat, mask, roiStats.Bounds, tilesX, tilesY);
                    var localContrastRatio = localContrastBefore > 1e-9
                        ? localContrastAfter / localContrastBefore
                        : 1d;

                    var qualityFields = qualityBefore is { } before
                        ? PreprocessP1Diagnostics.QualityDeltaFields(before, afterSnapshot,
                            roi is null && combinedMask is null ? "full image" : "ROI/mask pixels")
                        : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
                    var diagnostics = PreprocessP1Diagnostics.Diagnostics(Type, "clahe",
                        [
                            .. PreprocessP1Diagnostics.DepthFields(sourceMat, image.Mat, ctx.ExplicitInputBitDepth, 1d),
                            .. qualityFields,
                            ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                            ("clipLimit", clipLimit),
                            ("clipLimitMode", autoClipLimit ? "auto" : "manual"),
                            ("tilesX", tilesX), ("tilesY", tilesY), ("colorMode", colorMode),
                            ("noiseAmplification", noiseAmplification),
                            ("localContrastBefore", localContrastBefore),
                            ("localContrastAfter", localContrastAfter),
                            ("localContrastRatio", localContrastRatio),
                            ("globalContrastBefore", beforeSnapshot.Contrast),
                            ("globalContrastAfter", afterSnapshot.Contrast),
                            ("globalContrastRatio", globalContrastRatio),
                            ("inputColorSpace", inputColorSpace), ("labWhitePoint", colorMode == "luminance" ? "D65" : null),
                            ("labLRange", colorMode == "luminance" ? (image.Mat.Depth() == MatType.CV_16U ? "0..65535 (16-bit L*)" : "0..255 (8-bit Lab)") : null),
                            ("labRounding", colorMode == "luminance" ? "OpenCV fixed-point nearest" : null),
                            ("luminanceClipRatio", luminanceClipRatio),
                            ("roiApplied", roi is not null), ("maskApplied", combinedMask is not null),
                            ("roiPixelCount", roiStats.Count),
                            ("roiBounds", $"{roiStats.Bounds.X},{roiStats.Bounds.Y},{roiStats.Bounds.Width},{roiStats.Bounds.Height}"),
                            ("roiHalfOpen", true), ("tileWidth", tileWidth), ("tileHeight", tileHeight),
                            ("width", image.Width), ("height", image.Height),
                            ("channels", image.Mat.Channels())
                        ]);
                    return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                        new Dictionary<string, VisionValue>
                        {
                            ["image"] = VisionValue.Image(image),
                            ["width"] = VisionValue.Integer(image.Width),
                            ["height"] = VisionValue.Integer(image.Height),
                            ["channels"] = VisionValue.Integer(image.Mat.Channels()),
                            ["clipLimit"] = VisionValue.Double(clipLimit),
                            ["tilesX"] = VisionValue.Integer(tilesX),
                            ["tilesY"] = VisionValue.Integer(tilesY),
                            ["noiseAmplification"] = VisionValue.Double(noiseAmplification),
                            ["localContrastRatio"] = VisionValue.Double(localContrastRatio),
                            ["globalContrastRatio"] = VisionValue.Double(globalContrastRatio),
                            ["diagnostics"] = VisionValue.String(diagnostics)
                        },
                        new Dictionary<string, object?>
                        {
                            ["clipLimit"] = clipLimit, ["clipLimitMode"] = autoClipLimit ? "auto" : "manual",
                            ["tilesX"] = tilesX, ["tilesY"] = tilesY,
                            ["colorMode"] = colorMode, ["roiApplied"] = roi is not null, ["maskApplied"] = combinedMask is not null,
                            ["noiseAmplification"] = noiseAmplification,
                            ["localContrastRatio"] = localContrastRatio,
                            ["globalContrastRatio"] = globalContrastRatio,
                            ["width"] = image.Width, ["height"] = image.Height,
                            ["channels"] = image.Mat.Channels(), ["algorithmBackend"] = "opencv",
                            ["diagnostics"] = diagnostics
                        }), outputImage: image, validMaskImage: validMaskOut, algorithmBackend: "opencv");
                }, cancellationToken));
            }
            finally
            {
                output?.Dispose();
            }
        }
        finally
        {
            combinedMask?.Dispose();
        }
    }

    private static double EstimateClipLimit(PreprocessP1Diagnostics.QualitySnapshot before)
    {
        // High noise -> lower clipLimit to avoid amplifying flat-field grain; low contrast + low noise -> higher clipLimit.
        var noisePenalty = Math.Clamp(before.NoiseSigma / 12.0, 0.0, 1.0);
        var contrastNeed = 1.0 - Math.Clamp(before.Contrast / 180.0, 0.0, 1.0);
        var estimated = 1.2 + (2.8 * contrastNeed) * (1.0 - 0.65 * noisePenalty);
        return Math.Round(Math.Clamp(estimated, 0.5, 8.0), 3);
    }

    private static double MeasureLocalTileContrast(Mat source, Mat? mask, Rect bounds, int tilesX, int tilesY)
    {
        var gray8 = PreprocessImageHelpers.ToGray8(source, out _, out var owned, null);
        try
        {
            var tw = Math.Max(1, bounds.Width / tilesX);
            var th = Math.Max(1, bounds.Height / tilesY);
            double sumStd = 0;
            int count = 0;
            for (var ty = 0; ty < tilesY; ty++)
            {
                var y0 = bounds.Y + ty * th;
                var h = ty == tilesY - 1 ? bounds.Bottom - y0 : Math.Min(th, bounds.Bottom - y0);
                if (h <= 0) continue;
                for (var tx = 0; tx < tilesX; tx++)
                {
                    var x0 = bounds.X + tx * tw;
                    var w = tx == tilesX - 1 ? bounds.Right - x0 : Math.Min(tw, bounds.Right - x0);
                    if (w <= 0) continue;
                    var tileRect = new Rect(x0, y0, w, h);
                    using var patch = new Mat(gray8, tileRect);
                    using var maskPatch = mask is null ? null : new Mat(mask, tileRect);
                    if (maskPatch is not null && Cv2.CountNonZero(maskPatch) == 0) continue;
                    Scalar mean, std;
                    if (maskPatch is null) Cv2.MeanStdDev(patch, out mean, out std);
                    else Cv2.MeanStdDev(patch, out mean, out std, maskPatch);
                    sumStd += std.Val0;
                    count++;
                }
            }
            return count == 0 ? 0d : sumStd / count;
        }
        finally
        {
            owned?.Dispose();
        }
    }
}

public sealed class PolarUnwrapNode : IVisionNodeExecutor
{
    public string Type => "image.polarUnwrap";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var sourceMat = ctx.SourceMat;

        var width = sourceMat.Width; var height = sourceMat.Height;
        var cx = node.GetDouble("centerX", 0); var cy = node.GetDouble("centerY", 0);
        var hasCircle = context.TryGetValue("circle", out var circleValue);
        var circle = hasCircle ? circleValue.Require<VisionCircle>("circle") : default;
        if (hasCircle)
        {
            if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y) || !double.IsFinite(circle.Radius) || circle.Radius <= 0)
                throw new InvalidOperationException("image.polarUnwrap circle must have finite center and a positive radius.");
            cx = circle.X; cy = circle.Y;
        }
        var centerOffsetX = node.GetDouble("centerOffsetX", 0);
        var centerOffsetY = node.GetDouble("centerOffsetY", 0);
        if (!double.IsFinite(centerOffsetX) || !double.IsFinite(centerOffsetY))
            throw new InvalidOperationException("image.polarUnwrap centerOffsetX/centerOffsetY must be finite.");
        cx += centerOffsetX;
        cy += centerOffsetY;
        if (!double.IsFinite(cx) || !double.IsFinite(cy))
            throw new InvalidOperationException("image.polarUnwrap center must be finite.");

        var inner = node.GetDouble("innerRadius", 0);
        var outer = node.GetDouble("outerRadius", 0);
        if (!double.IsFinite(inner) || inner < 0) throw new InvalidOperationException("image.polarUnwrap innerRadius must be finite and >= 0.");
        if (!double.IsFinite(outer) || outer < 0) throw new InvalidOperationException("image.polarUnwrap outerRadius must be finite and >= 0 (0 derives it).");
        var imageRadiusLimit = PreprocessGapMath.AutoOuterRadius(cx, cy, width, height);
        var autoOuterLimit = hasCircle ? Math.Min(circle.Radius, imageRadiusLimit) : imageRadiusLimit;
        if (outer <= 0) outer = autoOuterLimit;
        if (outer <= inner + 1e-6) throw new InvalidOperationException("image.polarUnwrap requires outerRadius > innerRadius.");
        if (outer > Math.Max(width, height) * 4.0)
            throw new InvalidOperationException("image.polarUnwrap outerRadius is far outside the image; check the center.");

        var startAngle = node.GetDouble("angleStartDeg", 0);
        var sweep = node.GetDouble("angleSweepDeg", 360);
        if (!double.IsFinite(startAngle) || startAngle is < -3600 or > 3600)
            throw new InvalidOperationException("image.polarUnwrap angleStartDeg must be within -3600..3600.");
        if (!double.IsFinite(sweep) || sweep is < 1 or > 360)
            throw new InvalidOperationException("image.polarUnwrap angleSweepDeg must be within 1..360.");
        var direction = node.GetString("direction", "counterClockwise").Trim().ToLowerInvariant();
        if (direction is not ("counterclockwise" or "clockwise"))
            throw new InvalidOperationException($"image.polarUnwrap direction '{direction}' is not supported (counterClockwise | clockwise).");
        var interpolation = node.GetString("interpolation", "linear").Trim().ToLowerInvariant();
        var inter = interpolation switch
        {
            "nearest" => InterpolationFlags.Nearest,
            "linear" => InterpolationFlags.Linear,
            "cubic" => InterpolationFlags.Cubic,
            _ => throw new InvalidOperationException($"image.polarUnwrap interpolation '{interpolation}' is not supported (nearest | linear | cubic).")
        };

        var band = outer - inner;
        var radial = node.GetInt("radialSamples", 0);
        if (radial < 0) throw new InvalidOperationException("image.polarUnwrap radialSamples must be 0 (auto) or positive.");
        if (radial == 0) radial = (int)Math.Clamp(Math.Round(band), 2, 4096);
        if (radial is < 2 or > 4096) throw new InvalidOperationException("image.polarUnwrap radialSamples must be within 2..4096.");
        var midRadius = inner + band / 2;
        var angular = node.GetInt("angularSamples", 0);
        if (angular < 0) throw new InvalidOperationException("image.polarUnwrap angularSamples must be 0 (auto) or positive.");
        if (angular == 0) angular = (int)Math.Clamp(Math.Round(2 * Math.PI * midRadius * (sweep / 360.0)), 16, 8192);
        if (angular is < 8 or > 8192) throw new InvalidOperationException("image.polarUnwrap angularSamples must be within 8..8192.");

        var total = (long)angular * radial;
        if (total > 16_000_000) throw new InvalidOperationException($"image.polarUnwrap would allocate {total} pixels; lower the sample counts.");

        Mat? output = null;
        Mat? validMask = null;
        try
        {
            var unwrap = PreprocessEnhancementAlgorithms.UnwrapPolar(
                sourceMat, cx, cy, inner, outer, startAngle, sweep, direction, radial, angular, inter, cancellationToken);
            output = unwrap.Image;
            validMask = unwrap.ValidMask;
            cancellationToken.ThrowIfCancellationRequested();
            var image = VisionImage.Own(output);
            output = null;
            var validMaskImage = VisionImage.Own(validMask);
            validMask = null;
            var validRatio = unwrap.ValidRatio;
            var outOfBoundsSamples = unwrap.OutOfBoundsSamples;
            var sign = direction == "clockwise" ? 1 : -1;
            var radialResolutionPx = band / radial;
            var angularResolutionDeg = sweep / angular;
            var sourceAngles = Enumerable.Range(0, angular)
                .Select(x => startAngle + sign * sweep * (x + .5) / angular)
                .ToArray();
            var sourceAnglesJson = System.Text.Json.JsonSerializer.Serialize(sourceAngles);
            var inverseMapJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                centerX = cx,
                centerY = cy,
                centerOffsetX,
                centerOffsetY,
                innerRadius = inner,
                outerRadius = outer,
                angleStartDeg = startAngle,
                angleSweepDeg = sweep,
                sign,
                angularSamples = angular,
                radialSamples = radial,
                radialResolutionPx,
                angularResolutionDeg,
                formula = "angle = angleStartDeg + sign * angleSweepDeg * (u + 0.5) / angularSamples; r = innerRadius + (outerRadius - innerRadius) * (v + 0.5) / radialSamples; x = centerX + r * cos(angle); y = centerY + r * sin(angle)"
            });

            IReadOnlyList<VisionPoint2D>? sourcePoints = null;
            if (context.TryGetValue("stripPoints", out var stripVal) && stripVal.Value is IReadOnlyList<VisionPoint2D> pts)
            {
                var mapped = new VisionPoint2D[pts.Count];
                for (var i = 0; i < pts.Count; i++)
                {
                    var u = pts[i].X;
                    var v = pts[i].Y;
                    if (!double.IsFinite(u) || !double.IsFinite(v))
                        throw new InvalidOperationException($"image.polarUnwrap stripPoints[{i}] must be finite.");
                    var angRad = (startAngle + sign * sweep * (u + 0.5) / angular) * Math.PI / 180.0;
                    var r = inner + band * (v + 0.5) / radial;
                    mapped[i] = new VisionPoint2D(cx + r * Math.Cos(angRad), cy + r * Math.Sin(angRad));
                }
                sourcePoints = mapped;
            }

            var radialVariationPx = MeasureRadialCentroidVariation(image.Mat, validMaskImage.Mat, radialResolutionPx);
            var warnings = new List<string>();
            if (radialVariationPx > Math.Max(2.5, band * 0.08))
                warnings.Add($"non-circular-or-offcenter-target:radialVariation={radialVariationPx:0.##}px");
            if (validRatio < 0.95)
                warnings.Add($"partial-valid-coverage:validRatio={validRatio:0.###}");

            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var diagnostics = CoordinateValidation.Diagnostics(Type, ("centerX", cx), ("centerY", cy),
                    ("centerOffsetX", centerOffsetX), ("centerOffsetY", centerOffsetY),
                    ("innerRadius", inner), ("outerRadius", outer), ("angleStartDeg", startAngle),
                    ("angleSweepDeg", sweep), ("direction", direction), ("interpolation", interpolation),
                    ("radialResolutionPx", radialResolutionPx), ("angularResolutionDeg", angularResolutionDeg),
                    ("radialVariationPx", radialVariationPx),
                    ("angleConvention", "y-down; +angle from +x toward +y is clockwise"),
                    ("angleNormalization", "source angles are not wrapped; output columns are left-to-right samples"),
                    ("autoOuterLimit", autoOuterLimit), ("autoOuterRule", hasCircle ? "min(circle.radius, nearest-image-border)" : "nearest-image-border"),
                    ("radialSamples", radial), ("angularSamples", angular), ("pixelBudget", total),
                    ("validRatio", validRatio), ("outOfBoundsSamples", outOfBoundsSamples),
                    ("inversePointsMapped", sourcePoints?.Count ?? 0),
                    ("validMaskRule", "255 where the sampled source coordinate is inside the image; outside samples are filled with 0, not replicated"),
                    ("width", angular), ("height", radial));
                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(image),
                    ["validMask"] = VisionValue.Image(validMaskImage),
                    ["validRatio"] = VisionValue.Double(validRatio),
                    ["outOfBoundsSamples"] = VisionValue.Integer(outOfBoundsSamples),
                    ["width"] = VisionValue.Integer(angular),
                    ["height"] = VisionValue.Integer(radial),
                    ["centerX"] = VisionValue.Double(cx), ["centerY"] = VisionValue.Double(cy),
                    ["innerRadius"] = VisionValue.Double(inner), ["outerRadius"] = VisionValue.Double(outer),
                    ["angleStartDeg"] = VisionValue.Double(startAngle), ["angleSweepDeg"] = VisionValue.Double(sweep),
                    ["radialResolutionPx"] = VisionValue.Double(radialResolutionPx),
                    ["angularResolutionDeg"] = VisionValue.Double(angularResolutionDeg),
                    ["sourceAnglesJson"] = VisionValue.String(sourceAnglesJson),
                    ["inverseMapJson"] = VisionValue.String(inverseMapJson),
                    ["warningCount"] = VisionValue.Integer(warnings.Count),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                };
                if (sourcePoints is not null) outputs["sourcePoints"] = VisionValue.PointList(sourcePoints);

                return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                    outputs,
                    new Dictionary<string, object?>
                    {
                        ["centerX"] = cx, ["centerY"] = cy,
                        ["centerOffsetX"] = centerOffsetX, ["centerOffsetY"] = centerOffsetY,
                        ["innerRadius"] = inner, ["outerRadius"] = outer,
                        ["angleStartDeg"] = startAngle, ["angleSweepDeg"] = sweep, ["direction"] = direction,
                        ["radialResolutionPx"] = radialResolutionPx, ["angularResolutionDeg"] = angularResolutionDeg,
                        ["radialVariationPx"] = radialVariationPx,
                        ["sourceAnglesJson"] = sourceAnglesJson, ["inverseMapJson"] = inverseMapJson,
                        ["angleConvention"] = "y-down-clockwise-positive",
                        ["validRatio"] = validRatio, ["outOfBoundsSamples"] = outOfBoundsSamples,
                        ["interpolation"] = interpolation, ["width"] = angular, ["height"] = radial,
                        ["warningCount"] = warnings.Count,
                        ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
                    }), outputImage: image, validMaskImage: validMaskImage, algorithmBackend: "opencv", warnings: warnings);
            }, cancellationToken));
        }
        finally
        {
            output?.Dispose();
            validMask?.Dispose();
        }
    }

    private static double MeasureRadialCentroidVariation(Mat strip, Mat validMask, double radialResolutionPx)
    {
        if (strip.Empty() || strip.Rows < 2 || strip.Cols < 4) return 0d;
        var gray8 = PreprocessImageHelpers.ToGray8(strip, out _, out var owned, null);
        try
        {
            var gRows = gray8.AsRows<byte>();
            var mRows = validMask.AsRows<byte>();
            var centroids = new List<double>(strip.Cols);
            for (var x = 0; x < strip.Cols; x++)
            {
                double wSum = 0, ySum = 0;
                for (var y = 0; y < strip.Rows; y++)
                {
                    if (mRows[y][x] == 0) continue;
                    var w = (double)gRows[y][x];
                    wSum += w;
                    ySum += y * w;
                }
                if (wSum > 1e-6) centroids.Add(ySum / wSum);
            }
            if (centroids.Count < 4) return 0d;
            var mean = centroids.Average();
            var sq = centroids.Sum(c => (c - mean) * (c - mean));
            return Math.Sqrt(sq / centroids.Count) * radialResolutionPx;
        }
        finally
        {
            owned?.Dispose();
        }
    }
}

/// <summary>双边滤波别名执行器：旧类型 image.bilateral 在加载期迁移为 image.filter(method=bilateral)。</summary>
public sealed class BilateralFilterNode : IVisionNodeExecutor
{
    public string Type => "image.bilateral";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return ValueTask.FromResult(BilateralFilter.Execute(context, node, Type, cancellationToken));
    }
}

/// <summary>双边滤波实现：image.filter(method=bilateral) 与历史别名 image.bilateral 共用。</summary>
internal static class BilateralFilter
{
    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, string nodeType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(nodeType + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        var sourceMat = source.Mat;
        if (sourceMat.Empty()) throw new InvalidOperationException(nodeType + " requires a non-empty image.");
        if (sourceMat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException(nodeType + " requires an 8-bit image; convert 16-bit sources with image.depthScale first.");
        if (sourceMat.Channels() is not (1 or 3))
            throw new InvalidOperationException($"{nodeType} supports 1 or 3 channel images; received {sourceMat.Channels()}.");

        var requestedDiameter = node.GetInt("diameter", 0);
        if (requestedDiameter is < 0 or > 31) throw new InvalidOperationException($"{nodeType} diameter must be within 0..31 (0=auto).");
        var sigmaColor = node.GetDouble("sigmaColor", 25);
        var sigmaSpace = node.GetDouble("sigmaSpace", 25);
        if (!double.IsFinite(sigmaColor) || sigmaColor is < 1 or > 500)
            throw new InvalidOperationException($"{nodeType} sigmaColor must be within 1..500.");
        if (!double.IsFinite(sigmaSpace) || sigmaSpace is < 1 or > 500)
            throw new InvalidOperationException($"{nodeType} sigmaSpace must be within 1..500.");
        var diameter = ResolveDiameter(requestedDiameter, sigmaSpace);
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException($"{nodeType} maxPixels must be within 1000..500000000.");
        var totalInputPixels = (long)sourceMat.Width * sourceMat.Height;
        if (totalInputPixels > maxPixels)
            throw new InvalidOperationException(
                $"{nodeType}.pixelBudgetExceeded: image is {sourceMat.Width}x{sourceMat.Height} ({totalInputPixels} px), above maxPixels={maxPixels}.");

        var roi = context.TryGetValue("roi", out var roiValue) ? roiValue.Require<VisionRoi>("roi") : node.GetRoi();
        using var mask = roi?.BuildMask(sourceMat.Size(), cancellationToken);
        var roiStats = PreprocessP1Diagnostics.Roi(mask, sourceMat.Size());
        if (roiStats.Count <= 0)
            throw new InvalidOperationException($"{nodeType} ROI selects no pixels.");
        var totalPixels = totalInputPixels;
        var roiOutsidePixels = totalPixels - roiStats.Count;
        var effectiveNeighborhoodWidth = Math.Min(diameter, sourceMat.Width);
        var effectiveNeighborhoodHeight = Math.Min(diameter, sourceMat.Height);
        Rect? filterRegion = null;
        if (roi is not null && roiStats.Count < totalPixels)
        {
            // 滤波半径约 diameter/2；halo 取 diameter 保证 ROI 内每个像素的邻居都来自真实源图。
            var halo = Math.Max(1, diameter);
            var bounds = roiStats.Bounds;
            var left = Math.Max(0, bounds.X - halo);
            var top = Math.Max(0, bounds.Y - halo);
            var right = Math.Min(sourceMat.Width, bounds.Right + halo);
            var bottom = Math.Min(sourceMat.Height, bounds.Bottom + halo);
            if (right > left && bottom > top) filterRegion = new Rect(left, top, right - left, bottom - top);
        }
        var filterRegionPixels = filterRegion is { } region ? (long)region.Width * region.Height : totalPixels;
        var started = Stopwatch.StartNew();
        var reportQualityDelta = node.GetBool("reportQualityDelta", false);
        var qualityBefore = reportQualityDelta
            ? PreprocessP1Diagnostics.MeasureQuality(sourceMat, mask, cancellationToken)
            : (PreprocessP1Diagnostics.QualitySnapshot?)null;

        Mat? output = null;
        try
        {
            output = PreprocessEnhancementAlgorithms.Bilateral(sourceMat, mask, diameter, sigmaColor, sigmaSpace, cancellationToken, filterRegion);
            var image = VisionImage.Own(output);
            output = null;
            return NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var qualityFields = qualityBefore is { } before
                    ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                        PreprocessP1Diagnostics.MeasureQuality(image.Mat, mask, cancellationToken),
                        roi is null ? "full image" : "ROI pixels")
                    : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
                var diagnostics = PreprocessP1Diagnostics.Diagnostics(nodeType, "bilateral",
                    [
                        .. PreprocessP1Diagnostics.DepthFields(sourceMat, image.Mat, null, 1d),
                        .. qualityFields,
                        ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                        ("diameter", diameter),
                        ("requestedDiameter", requestedDiameter), ("diameterRule", requestedDiameter == 0 ? "sigmaSpace>=50?9:5" : "manual"),
                        ("sigmaColor", sigmaColor), ("sigmaSpace", sigmaSpace), ("roiApplied", roi is not null),
                        ("roiHalfOpen", true), ("roiBounds", $"{roiStats.Bounds.X},{roiStats.Bounds.Y},{roiStats.Bounds.Width},{roiStats.Bounds.Height}"),
                        ("roiInsidePixels", roiStats.Count), ("roiOutsidePixels", roiOutsidePixels),
                        ("filterRegion", filterRegion is { } filteredRegion ? $"{filteredRegion.X},{filteredRegion.Y},{filteredRegion.Width},{filteredRegion.Height}" : "full-image"),
                        ("filterRegionPixels", filterRegionPixels), ("maxPixels", maxPixels),
                        ("effectiveNeighborhoodWidth", effectiveNeighborhoodWidth), ("effectiveNeighborhoodHeight", effectiveNeighborhoodHeight),
                        ("boundarySampling", filterRegion is null
                            ? "OpenCV BORDER_DEFAULT (reflect101) on the full image"
                            : "OpenCV BORDER_DEFAULT (reflect101) on the ROI+halo crop; the halo keeps real source neighbours for every ROI pixel"),
                        ("width", image.Width), ("height", image.Height), ("channels", image.Mat.Channels())
                    ]);
                return new NodeExecutorResult(
                    new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(image),
                        ["width"] = VisionValue.Integer(image.Width),
                        ["height"] = VisionValue.Integer(image.Height),
                        ["channels"] = VisionValue.Integer(image.Mat.Channels()),
                        ["sigmaColor"] = VisionValue.Double(sigmaColor),
                        ["sigmaSpace"] = VisionValue.Double(sigmaSpace),
                        ["diameter"] = VisionValue.Integer(diameter),
                        ["diagnostics"] = VisionValue.String(diagnostics)
                    },
                    new Dictionary<string, object?>
                    {
                        ["diameter"] = diameter, ["sigmaColor"] = sigmaColor, ["sigmaSpace"] = sigmaSpace,
                        ["roiApplied"] = roi is not null, ["roiInsidePixels"] = roiStats.Count,
                        ["roiOutsidePixels"] = roiOutsidePixels, ["boundarySampling"] = "BORDER_DEFAULT",
                        ["width"] = image.Width, ["height"] = image.Height,
                        ["channels"] = image.Mat.Channels(), ["algorithmBackend"] = "opencv",
                        ["diagnostics"] = diagnostics
                    });
            }, cancellationToken);
        }
        finally
        {
            output?.Dispose();
        }
    }

    /// <summary>
    /// 双边滤波邻域直径的唯一解析口径：0 表示按 sigmaSpace 自动推导（sigmaSpace≥50 取 9，否则取 5），
    /// 非 0 时原样使用。预算估算（image.filter 的 kernelBudget）与真正执行必须共用这一处，
    /// 否则会出现"按 5 估算、按 9 执行"的预算少算。
    /// </summary>
    internal static int ResolveDiameter(int requestedDiameter, double sigmaSpace)
        => requestedDiameter != 0 ? requestedDiameter : (sigmaSpace >= 50 ? 9 : 5);
}
