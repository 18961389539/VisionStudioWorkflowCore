using System.Runtime.InteropServices;
using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionFromRoiNode : IVisionNodeExecutor
{
    public string Type => "region.fromRoi";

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

        var width = node.GetInt("canvasWidth", 512);
        var height = node.GetInt("canvasHeight", 384);
        var maxCanvasPixels = node.GetInt("maxCanvasPixels", 64_000_000);
        if (maxCanvasPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("region.fromRoi maxCanvasPixels must be within 1000..500000000.");
        var canvasSource = "canvasParameters";
        if (context.TryGetValue("image", out var image))
        {
            var source = image.Require<VisionImage>("image");
            width = source.Width; height = source.Height; canvasSource = "image";
        }
        if (width is < 1 or > 32768 || height is < 1 or > 32768)
            throw new InvalidOperationException("ROI canvas must be 1..32768 per axis.");
        var canvasPixels = checked((long)width * height);
        if (canvasPixels > maxCanvasPixels)
            throw new InvalidOperationException(
                $"region.fromRoi.canvasBudgetExceeded: canvas is {width}x{height} ({canvasPixels} px), above maxCanvasPixels={maxCanvasPixels}.");

        var roi = context.TryGetValue("roi", out var input) ? input.Require<VisionRoi>("roi") : node.GetRoi();
        if (roi is null) throw new InvalidOperationException("Connect a ROI or configure a valid roi parameter.");

        var coordinateSystemRaw = (node.GetString("roiCoordinateSystem", "imagePixelCenter") ?? "imagePixelCenter").Trim();
        var coordinateSystem = coordinateSystemRaw.ToLowerInvariant() switch
        {
            "imagepixelcenter" or "image-pixel-center" or "image-pixel-center-v1" => RoiRasterOps.ImagePixelCenter,
            "imagepixelcorner" or "image-pixel-corner" or "image-pixel-corner-v1" => RoiRasterOps.ImagePixelCorner,
            _ => throw new InvalidOperationException("region.fromRoi roiCoordinateSystem must be imagePixelCenter or imagePixelCorner.")
        };
        var coordinateFrame = !string.IsNullOrWhiteSpace(roi.CoordinateFrame)
            ? roi.CoordinateFrame!.Trim()
            : (node.GetString("coordinateFrame", "image") ?? "image").Trim();
        if (string.IsNullOrWhiteSpace(coordinateFrame))
            throw new InvalidOperationException("region.fromRoi coordinateFrame must not be empty.");
        var rotationOverride = node.GetDouble("rotationDeg", 0);
        if (!double.IsFinite(rotationOverride) || rotationOverride is < -3600 or > 3600)
            throw new InvalidOperationException("region.fromRoi rotationDeg must be finite within -3600..3600.");
        var effectiveRotation = RoiRasterOps.EffectiveRotation(roi, rotationOverride);
        var invert = node.GetBool("invert", false);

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

        var legacyShape = effectiveRotation == 0 && coordinateSystem == RoiRasterOps.ImagePixelCenter &&
            roi.Type is VisionRoiType.Rectangle or VisionRoiType.Circle or VisionRoiType.Polygon or VisionRoiType.Brush;

        var originalBounds = RoiBounds(roi, effectiveRotation);
        var brushWarnings = new List<object>();
        var brushAudit = roi.Type == VisionRoiType.Brush ? AuditBrush(roi, width, height, cancellationToken, brushWarnings) : [];

        NodeExecutorResult result;
        double rasterizedArea, rawInsideArea, clippedArea, clippedRatio;
        if (legacyShape)
        {
            using var nativeCanvas = new JlImage("byte", width, height);
            using var native = Rasterize(roi, width, height, cancellationToken);
            using var bounds = new JlRegion(0d, 0d, (double)height - 1, (double)width - 1);
            using var clipped = native.Intersection(bounds);
            var clippedRegion = JLVisionRegions.FromNative(clipped, width, height, cancellationToken);
            using var inverted = invert ? bounds.Difference(clipped) : null;
            result = RegionShapeProcessing.Result(inverted ?? clipped, width, height, cancellationToken);
            rawInsideArea = JLVisionRegions.PixelArea(clippedRegion);
            var totalPixels = RoiRasterOps.CountShapePixels(roi, coordinateSystem, rotationOverride, cancellationToken);
            if (roi.Type == VisionRoiType.Brush || totalPixels <= 0)
            {
                rasterizedArea = rawInsideArea;
                clippedArea = 0;
            }
            else
            {
                rasterizedArea = totalPixels;
                clippedArea = Math.Max(0d, totalPixels - rawInsideArea);
            }
            clippedRatio = rasterizedArea > 0 ? clippedArea / rasterizedArea : 0d;
        }
        else
        {
            using var raster = RoiRasterOps.Rasterize(roi, width, height, coordinateSystem, rotationOverride, invert, cancellationToken);
            var region = RegionNodeHelpers.MaskRegion(raster.Mask, cancellationToken);
            result = RegionShapeProcessing.Result(region, width, height, cancellationToken);
            rasterizedArea = raster.RasterizedArea;
            rawInsideArea = raster.RawInsideArea;
            clippedArea = raster.ClippedArea;
            clippedRatio = raster.ClippedRatio;
        }

        var outputRegion = result.Outputs["region"].Require<VisionRegion>("region");
        var outputArea = JLVisionRegions.PixelArea(outputRegion);
        var outputBounds = RegionBounds(outputRegion);
        var warnings = new List<object>(brushWarnings);
        if (roi.Type == VisionRoiType.Brush && outputArea == 0)
            warnings.Add(new { code = "brush-erased-all", message = "All brush pixels were erased; found=false." });
        if (rawInsideArea <= 0)
            warnings.Add(new { code = "roi-outside-canvas", message = $"ROI type {roi.Type} intersects no canvas pixel; found=false." });
        else if (clippedRatio > 0.5)
            warnings.Add(new { code = "roi-clipped", clippedRatio, clippedPixels = clippedArea, message = "More than half of the ROI lies outside the canvas; enlarge the canvas or move the ROI." });
        var warningArray = warnings.ToArray();
        var auditJson = JsonSerializer.Serialize(brushAudit);
        var warningsJson = JsonSerializer.Serialize(warningArray);
        var inputPixelRule = coordinateSystem == RoiRasterOps.ImagePixelCenter
            ? RoiRasterOps.PixelCenterRule
            : RoiRasterOps.InputCornerRule;
        var diagnostics = CoordinateValidation.Diagnostics(Type, new (string Key, object? Value)[]
        {
            ("found", outputArea > 0), ("width", width), ("height", height),
            ("canvasSource", canvasSource), ("canvasPixels", canvasPixels), ("maxCanvasPixels", maxCanvasPixels), ("withinCanvasBudget", true),
            ("originalBounds", originalBounds), ("clippedBounds", RoiBounds(roi, effectiveRotation)), ("effectiveBounds", outputBounds),
            ("rasterizedArea", rasterizedArea), ("rawInsideArea", rawInsideArea), ("effectiveArea", outputArea),
            ("clippedArea", clippedArea), ("clippedPixels", clippedArea), ("clippedRatio", clippedRatio),
            ("invert", invert), ("complementArea", invert ? outputArea : 0),
            ("shapeType", roi.Type.ToString()), ("rotationDeg", effectiveRotation),
            ("roiCoordinateSystem", coordinateSystem), ("coordinateFrame", coordinateFrame),
            ("pixelCenterRule", RoiRasterOps.PixelCenterRule), ("inputPixelCenterRule", inputPixelRule),
            ("rasterizer", legacyShape ? "native-jlvision" : "pixel-center-scanline"),
            ("brushOperationCount", brushAudit.Count), ("roiPointCount", polygonPoints + brushPoints),
            ("maxRoiPoints", maxRoiPoints), ("brushStrokeCount", brushOperations), ("maxBrushOperations", maxBrushOperations),
            ("warningCount", warningArray.Length)
        });
        var outputImage = result.Outputs["image"].Require<VisionImage>("image");
        VisionImage? maskImage = null;
        try
        {
            maskImage = VisionImage.Own(outputImage.Mat.Clone());
            var outputs = new Dictionary<string, VisionValue>(result.Outputs)
            {
                ["mask"] = VisionValue.Image(maskImage),
                ["effectiveArea"] = VisionValue.Double(outputArea),
                ["clippedArea"] = VisionValue.Double(clippedArea),
                ["clippedRatio"] = VisionValue.Double(clippedRatio),
                ["rasterizedArea"] = VisionValue.Double(rasterizedArea),
                ["roiCoordinateSystem"] = VisionValue.String(coordinateSystem),
                ["coordinateFrame"] = VisionValue.String(coordinateFrame),
                ["pixelCenterRule"] = VisionValue.String(RoiRasterOps.PixelCenterRule),
                ["rotationDeg"] = VisionValue.Double(effectiveRotation),
                ["shapeType"] = VisionValue.String(roi.Type.ToString()),
                ["diagnostics"] = VisionValue.String(diagnostics),
                ["brushAudit"] = VisionValue.String(auditJson),
                ["warningsJson"] = VisionValue.String(warningsJson),
                ["warningCount"] = VisionValue.Integer(warningArray.Length)
            };
            var summary = new Dictionary<string, object?>(result.Summary)
            {
                ["canvasSource"] = canvasSource, ["canvasPixels"] = canvasPixels, ["maxCanvasPixels"] = maxCanvasPixels,
                ["originalBounds"] = originalBounds, ["clippedBounds"] = RoiBounds(roi, effectiveRotation),
                ["effectiveBounds"] = outputBounds,
                ["rasterizedArea"] = rasterizedArea, ["rawInsideArea"] = rawInsideArea, ["effectiveArea"] = outputArea,
                ["clippedArea"] = clippedArea, ["clippedPixels"] = clippedArea, ["clippedRatio"] = clippedRatio,
                ["complementArea"] = invert ? outputArea : 0,
                ["shapeType"] = roi.Type.ToString(), ["rotationDeg"] = effectiveRotation,
                ["roiCoordinateSystem"] = coordinateSystem, ["coordinateFrame"] = coordinateFrame,
                ["pixelCenterRule"] = RoiRasterOps.PixelCenterRule, ["inputPixelCenterRule"] = inputPixelRule,
                ["rasterizer"] = legacyShape ? "native-jlvision" : "pixel-center-scanline",
                ["brushOperationCount"] = brushAudit.Count, ["brushAudit"] = brushAudit,
                ["warningCount"] = warningArray.Length, ["warnings"] = warningArray, ["diagnostics"] = diagnostics
            };
            return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
        }
        catch
        {
            maskImage?.Dispose();
            throw;
        }
    }

    private static object RoiBounds(VisionRoi roi, double rotationDeg)
    {
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle when Math.Abs(rotationDeg) <= 1e-12:
            {
                var x = roi.X ?? 0; var y = roi.Y ?? 0; var w = roi.Width ?? 0; var h = roi.Height ?? 0;
                return new { x, y, width = w, height = h };
            }
            case VisionRoiType.Rectangle:
            {
                var x = roi.X ?? 0; var y = roi.Y ?? 0; var w = roi.Width ?? 0; var h = roi.Height ?? 0;
                var corners = Corners(x + w / 2, y + h / 2, w, h, rotationDeg);
                return BoundsOf(corners);
            }
            case VisionRoiType.RotatedRectangle:
            {
                var corners = Corners(roi.X ?? 0, roi.Y ?? 0, roi.Width ?? 0, roi.Height ?? 0, rotationDeg);
                return BoundsOf(corners);
            }
            case VisionRoiType.Circle:
            case VisionRoiType.Ring:
            {
                var x = roi.X ?? 0; var y = roi.Y ?? 0; var r = roi.Radius ?? 0;
                return new { x = x - r, y = y - r, width = r * 2, height = r * 2 };
            }
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                if (points.Count == 0) return new { x = 0d, y = 0d, width = 0d, height = 0d };
                if (Math.Abs(rotationDeg) > 1e-12)
                {
                    var cx = points.Average(p => p.X); var cy = points.Average(p => p.Y);
                    points = points.Select(p => Rotate(p.X, p.Y, cx, cy, rotationDeg)).ToArray();
                }
                return BoundsOf(points.ToArray());
            }
            case VisionRoiType.Brush:
            {
                var points = roi.Strokes?.SelectMany(s => s.Points ?? []).ToArray() ?? [];
                if (points.Length == 0) return new { x = 0d, y = 0d, width = 0d, height = 0d };
                return BoundsOf(points);
            }
            default:
                return new { x = 0d, y = 0d, width = 0d, height = 0d };
        }
    }

    private static object BoundsOf(IReadOnlyList<VisionRoiPoint> points)
    {
        var minX = points.Min(p => p.X); var maxX = points.Max(p => p.X);
        var minY = points.Min(p => p.Y); var maxY = points.Max(p => p.Y);
        return new { x = minX, y = minY, width = maxX - minX, height = maxY - minY };
    }

    private static VisionRoiPoint[] Corners(double cx, double cy, double width, double height, double rotationDeg)
    {
        var hw = width / 2d; var hh = height / 2d;
        var corners = new[]
        {
            new VisionRoiPoint(cx - hw, cy - hh), new VisionRoiPoint(cx + hw, cy - hh),
            new VisionRoiPoint(cx + hw, cy + hh), new VisionRoiPoint(cx - hw, cy + hh)
        };
        if (Math.Abs(rotationDeg) <= 1e-12) return corners;
        return corners.Select(p => Rotate(p.X, p.Y, cx, cy, rotationDeg)).ToArray();
    }

    private static VisionRoiPoint Rotate(double x, double y, double cx, double cy, double rotationDeg)
    {
        var rad = rotationDeg * Math.PI / 180d;
        var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        var dx = x - cx; var dy = y - cy;
        return new VisionRoiPoint(cx + dx * cos - dy * sin, cy + dx * sin + dy * cos);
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
            var area = RoiRasterOps.CountNonZero(mask);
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
            if (values.Any(v => !double.IsFinite(v) || Math.Abs(v) > 32768))
                throw new InvalidOperationException("ROI coordinates and sizes must be finite within +/-32768.");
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
                    var left = Math.Ceiling(x); var top = Math.Ceiling(y);
                    var right = Math.Ceiling(x + w) - 1; var bottom = Math.Ceiling(y + h) - 1;
                    if (right < left || bottom < top) result.GenEmptyRegion();
                    else result.GenRectangle1(top, left, bottom, right);
                    break;
                case VisionRoiType.Circle:
                    var radius = roi.Radius ?? 0; Check(x, y, radius);
                    if (radius < 0) throw new InvalidOperationException("ROI radius must be nonnegative.");
                    if (radius == 0) result.GenEmptyRegion(); else result.GenCircle(y, x, radius);
                    break;
                case VisionRoiType.Polygon:
                    var points = roi.Points ?? [];
                    if (points.Count is < 3 or > 1000 || points.Distinct().Count() < 3)
                        throw new InvalidOperationException("ROI polygon requires 3..1000 points and at least three distinct vertices.");
                    foreach (var point in points)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Check(point.X, point.Y);
                    }
                    using (var rows = new JlTuple(points.Select(p => p.Y).ToArray()))
                    using (var cols = new JlTuple(points.Select(p => p.X).ToArray()))
                        result.GenRegionPolygonFilled(rows, cols);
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
                default:
                    throw new InvalidOperationException("Unsupported ROI shape.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
