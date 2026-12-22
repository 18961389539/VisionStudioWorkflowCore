using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ContourConvexityNode : IVisionNodeExecutor
{
    public string Type => "contour.convexity";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var closed = node.GetBool("closed", true);
        if (!closed) return ValueTask.FromResult(ToleranceGeometry.Missing(0, "open-contour-not-evaluated", new(){["closed"]=VisionValue.Boolean(false),["withinTolerance"]=VisionValue.Boolean(false),["evaluationState"]=VisionValue.String("not-evaluated-open-contour")},nodeType:Type));
        var minDepth = node.GetDouble("minDefectDepth", .5);
        if (!double.IsFinite(minDepth) || minDepth < 0) throw new InvalidOperationException("contour.convexity minDefectDepth must be finite and >= 0.");
        var maxDepth = node.GetDouble("maxDefectDepth", 0);
        if (!double.IsFinite(maxDepth) || maxDepth < 0) throw new InvalidOperationException("contour.convexity maxDefectDepth must be finite and >= 0 (0 disables the gate).");
        if (maxDepth > 0 && maxDepth < minDepth) throw new InvalidOperationException($"contour.convexity maxDefectDepth ({maxDepth}) must be >= minDefectDepth ({minDepth}) when enabled.");

        var analysisScope = node.GetString("analysisScope", "global").Trim().ToLowerInvariant();
        if (analysisScope is not ("global" or "local"))
            throw new InvalidOperationException("contour.convexity analysisScope must be global or local.");
        var localWindowPoints = node.GetInt("localWindowPoints", 15);
        if (localWindowPoints is < 3 or > 500)
            throw new InvalidOperationException("contour.convexity localWindowPoints must be within 3..500.");
        var noiseMinWidth = node.GetDouble("noiseMinWidth", 0);
        if (!double.IsFinite(noiseMinWidth) || noiseMinWidth < 0)
            throw new InvalidOperationException("contour.convexity noiseMinWidth must be finite and >= 0.");
        var noiseMinPoints = node.GetInt("noiseMinPoints", 1);
        if (noiseMinPoints is < 1 or > 10000)
            throw new InvalidOperationException("contour.convexity noiseMinPoints must be within 1..10000.");

        var points = ToleranceGeometry.Select(context, node, closed: true);
        if (points.Length < 4) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));

        var hull = RegionGapMath.ConvexHull(points);
        if (hull.Length < 3) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "degenerate-hull", nodeType: Type));

        var area = RegionGapMath.PolygonArea(points);
        var hullArea = RegionGapMath.PolygonArea(hull);
        if (hullArea < 1e-9) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "degenerate-hull", nodeType: Type));
        var convexity = Math.Clamp(area / hullArea, 0, 1);

        // 逐点×每条凸包边的距离是 O(n·h)；大轮廓先按预算拒绝，避免无界 CPU 占用。
        var distanceEvaluations = analysisScope == "global"
            ? (long)points.Length * hull.Length
            : (long)points.Length;
        var maxDistanceEvaluations = node.GetInt("maxDistanceEvaluations", 4_000_000);
        if (maxDistanceEvaluations is < 10000 or > 100_000_000)
            throw new InvalidOperationException("contour.convexity maxDistanceEvaluations must be within 10000..100000000.");
        if (distanceEvaluations > maxDistanceEvaluations)
            throw new InvalidOperationException(
                $"contour.convexity stage=distance-budget: pointCount={points.Length}, hullPointCount={hull.Length}, evaluations={distanceEvaluations}, limit={maxDistanceEvaluations}. Simplify the contour or raise maxDistanceEvaluations.");

        // 逐点求凹陷深度：global 相对于全局凸包边界；local 相对于局部滑窗弦（仅统计向内凹陷侧）
        var depths = new double[points.Length];
        var orientationSign = ContourCanonicalizer.ComputeSignedArea(points) >= 0d ? 1d : -1d; // Y-down CW => +1
        var deepest = 0.0; var deepestIndex = 0;
        var effectiveWindow = Math.Min(localWindowPoints, Math.Max(1, (points.Length - 1) / 2));
        for (var i = 0; i < points.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (analysisScope == "global")
            {
                depths[i] = RegionGapMath.DistanceToBoundary(points[i], hull);
            }
            else
            {
                var pPrev = points[(i - effectiveWindow + points.Length) % points.Length];
                var pNext = points[(i + effectiveWindow) % points.Length];
                var pCur = points[i];
                var cdx = pNext.X - pPrev.X;
                var cdy = pNext.Y - pPrev.Y;
                var clen = Math.Sqrt(cdx * cdx + cdy * cdy);
                if (clen > 1e-9)
                {
                    // In Y-down CW, inward normal relative to chord (pPrev->pNext) has positive cross product
                    var signedCross = (cdx * (pCur.Y - pPrev.Y) - cdy * (pCur.X - pPrev.X)) * orientationSign;
                    depths[i] = signedCross > 0d ? signedCross / clen : 0d;
                }
            }
            if (depths[i] > deepest) { deepest = depths[i]; deepestIndex = i; }
        }

        var rawDefects = new List<(int Start, int End, double Depth, VisionPoint2D Apex)>();
        var currentStart = -1; var currentDepth = 0.0; var currentApexIndex = -1;
        for (var i = 0; i < points.Length; i++)
        {
            if (depths[i] > minDepth)
            {
                if (currentStart < 0) { currentStart = i; currentDepth = 0; currentApexIndex = -1; }
                if (depths[i] > currentDepth) { currentDepth = depths[i]; currentApexIndex = i; }
            }
            else if (currentStart >= 0)
            {
                if (currentApexIndex >= 0) rawDefects.Add((currentStart, i - 1, currentDepth, points[currentApexIndex]));
                currentStart = -1;
            }
        }
        if (currentStart >= 0 && currentApexIndex >= 0) rawDefects.Add((currentStart, points.Length - 1, currentDepth, points[currentApexIndex]));

        // 闭环轮廓的同一缺口可能跨索引 0：首段与尾段必须合并，否则同一个缺口会被拆成两个缺陷。
        if (rawDefects.Count > 1 && rawDefects[0].Start == 0 && rawDefects[^1].End == points.Length - 1)
        {
            var first = rawDefects[0];
            var last = rawDefects[^1];
            var mergedDepth = Math.Max(first.Depth, last.Depth);
            var mergedApex = first.Depth >= last.Depth ? first.Apex : last.Apex;
            rawDefects.RemoveAt(rawDefects.Count - 1);
            rawDefects[0] = (last.Start, first.End, mergedDepth, mergedApex);
        }

        static List<VisionPoint2D> SlicePoints(VisionPoint2D[] pts, int start, int end)
        {
            var list = new List<VisionPoint2D>();
            var n = pts.Length;
            var cur = start;
            for (var guard = 0; guard < n; guard++)
            {
                list.Add(pts[cur]);
                if (cur == end) break;
                cur = (cur + 1) % n;
            }
            return list;
        }

        var evaluatedDefects = rawDefects.Select(d =>
        {
            var startPt = points[(d.Start - 1 + points.Length) % points.Length];
            var endPt = points[(d.End + 1) % points.Length];
            var width = Math.Sqrt((endPt.X - startPt.X) * (endPt.X - startPt.X) + (endPt.Y - startPt.Y) * (endPt.Y - startPt.Y));
            var slice = SlicePoints(points, d.Start, d.End);
            var spanCount = slice.Count;
            var defectPoly = new List<VisionPoint2D>(slice.Count + 2) { startPt };
            defectPoly.AddRange(slice);
            defectPoly.Add(endPt);
            var defectArea = defectPoly.Count >= 3 ? RegionGapMath.PolygonArea(defectPoly.ToArray()) : 0d;

            var midX = 0.5d * (startPt.X + endPt.X);
            var midY = 0.5d * (startPt.Y + endPt.Y);
            var dirAngleDeg = Math.Atan2(d.Apex.Y - midY, d.Apex.X - midX) * 180d / Math.PI;
            var isRealDefect = spanCount >= noiseMinPoints && width >= noiseMinWidth;
            return new
            {
                startIndex = d.Start,
                endIndex = d.End,
                pointSpan = spanCount,
                startPoint = new { x = Math.Round(startPt.X, 4), y = Math.Round(startPt.Y, 4) },
                endPoint = new { x = Math.Round(endPt.X, 4), y = Math.Round(endPt.Y, 4) },
                depth = Math.Round(d.Depth, 4),
                defectDepth = Math.Round(d.Depth, 4),
                defectWidth = Math.Round(width, 4),
                defectArea = Math.Round(defectArea, 4),
                defectPosition = new { x = Math.Round(d.Apex.X, 4), y = Math.Round(d.Apex.Y, 4) },
                x = Math.Round(d.Apex.X, 4),
                y = Math.Round(d.Apex.Y, 4),
                directionDeg = Math.Round(dirAngleDeg, 3),
                classification = isRealDefect ? "real-defect" : "sampling-noise",
                isRealDefect,
                RawApex = d.Apex,
                RawDepth = d.Depth,
                RawWidth = width,
                RawArea = defectArea,
                RawDirectionDeg = dirAngleDeg
            };
        }).ToList();

        var realDefects = evaluatedDefects.Where(d => d.isRealDefect).ToList();
        var noiseCount = evaluatedDefects.Count - realDefects.Count;
        var primary = realDefects.OrderByDescending(d => d.RawDepth).FirstOrDefault();
        var effectiveMaxDepth = primary?.RawDepth ?? (realDefects.Count == 0 && noiseCount > 0 ? 0d : deepest);
        var effectiveMaxPoint = primary?.RawApex ?? points[deepestIndex];
        var primaryWidth = primary?.RawWidth ?? 0d;
        var primaryArea = primary?.RawArea ?? 0d;
        var primaryDirectionDeg = primary?.RawDirectionDeg ?? 0d;

        var hullPerimeter = 0d;
        for (var i = 0; i < hull.Length; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Length];
            hullPerimeter += Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        }
        var hullMinX = hull.Min(p => p.X);
        var hullMinY = hull.Min(p => p.Y);
        var hullMaxX = hull.Max(p => p.X);
        var hullMaxY = hull.Max(p => p.Y);
        var hullContour = ContourCanonicalizer.Canonicalize(
            new VisionContour(
                0,
                hull,
                -1,
                false,
                hullArea,
                hullPerimeter,
                hullPerimeter > 1e-9 ? Math.Min(1d, 4 * Math.PI * hullArea / (hullPerimeter * hullPerimeter)) : 0d,
                new VisionRectangle2D(hullMinX, hullMinY, hullMaxX - hullMinX, hullMaxY - hullMinY),
                new VisionCircle((hullMinX + hullMaxX) / 2d, (hullMinY + hullMaxY) / 2d, Math.Max(hullMaxX - hullMinX, hullMaxY - hullMinY) / 2d))
            {
                ContourId = $"{node.Id}:hull-0",
                SourceId = node.Id,
                IsClosed = true,
                PixelOrSubpixel = ContourPrecision.Subpixel
            },
            sourceId: node.Id,
            pixelOrSubpixel: ContourPrecision.Subpixel,
            cancellationToken: cancellationToken);

        var within = maxDepth <= 0 || effectiveMaxDepth <= maxDepth;
        var defectJson = JsonSerializer.Serialize(evaluatedDefects.Select(d => new
        {
            d.startIndex,
            d.endIndex,
            d.pointSpan,
            d.startPoint,
            d.endPoint,
            d.depth,
            d.defectDepth,
            d.defectWidth,
            d.defectArea,
            d.defectPosition,
            d.x,
            d.y,
            d.directionDeg,
            d.classification
        }));
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("pointCount", points.Length),
            ("hullPointCount", hull.Length), ("area", area), ("hullArea", hullArea), ("convexity", convexity),
            ("analysisScope", analysisScope), ("localWindowPoints", localWindowPoints),
            ("noiseMinWidth", noiseMinWidth), ("noiseMinPoints", noiseMinPoints), ("noiseCount", noiseCount),
            ("maxDefectDepth", effectiveMaxDepth), ("defectCount", realDefects.Count),
            ("defectDepth", effectiveMaxDepth), ("defectWidth", primaryWidth), ("defectArea", primaryArea),
            ("defectDirectionDeg", primaryDirectionDeg),
            ("withinTolerance", within),
            ("closed", true), ("minDefectDepth", minDepth), ("maxDefectDepthConfigured", maxDepth), ("maxDefectDepthEnabled", maxDepth > 0), ("maxDefectDepthEffective", maxDepth > 0 ? maxDepth : double.PositiveInfinity),
            ("distanceEvaluations", distanceEvaluations), ("maxDistanceEvaluations", maxDistanceEvaluations));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["closed"] = VisionValue.Boolean(true),
                ["pointCount"] = VisionValue.Integer(points.Length),
                ["hullPointCount"] = VisionValue.Integer(hull.Length),
                ["hullContour"] = VisionValue.Contours([hullContour]),
                ["area"] = VisionValue.Double(area),
                ["hullArea"] = VisionValue.Double(hullArea),
                ["convexity"] = VisionValue.Double(convexity),
                ["maxDefectDepth"] = VisionValue.Double(effectiveMaxDepth),
                ["maxDefectPoint"] = VisionValue.Point(effectiveMaxPoint),
                ["defectDepth"] = VisionValue.Double(effectiveMaxDepth),
                ["defectWidth"] = VisionValue.Double(primaryWidth),
                ["defectArea"] = VisionValue.Double(primaryArea),
                ["defectPosition"] = VisionValue.Point(effectiveMaxPoint),
                ["defectDirectionDeg"] = VisionValue.Double(primaryDirectionDeg),
                ["defectCount"] = VisionValue.Integer(realDefects.Count),
                ["noiseCount"] = VisionValue.Integer(noiseCount),
                ["defectsJson"] = VisionValue.String(defectJson),
                ["withinTolerance"] = VisionValue.Boolean(within),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["pointCount"] = points.Length, ["hullPointCount"] = hull.Length,
                ["area"] = area, ["hullArea"] = hullArea, ["convexity"] = convexity,
                ["analysisScope"] = analysisScope, ["noiseCount"] = noiseCount,
                ["maxDefectDepth"] = effectiveMaxDepth, ["defectDepth"] = effectiveMaxDepth,
                ["defectWidth"] = primaryWidth, ["defectArea"] = primaryArea, ["defectDirectionDeg"] = primaryDirectionDeg,
                ["defectCount"] = realDefects.Count, ["withinTolerance"] = within,
                ["unit"] = "px", ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            },
            [
                new("convex-hull", VisionOverlayType.Contour, Points: hull.Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray()),
                new("max-defect", VisionOverlayType.Point, X: effectiveMaxPoint.X, Y: effectiveMaxPoint.Y,
                    Label: $"depth {effectiveMaxDepth:0.###}")
            ]));
    }
}
