using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ContourFromPointsNode : IVisionNodeExecutor
{
    public string Type => "contour.fromPoints";

    private static List<(VisionPoint2D Point, int OriginalIndex)> DeduplicateAll(
        IReadOnlyList<VisionPoint2D> raw,
        out int duplicateCount)
    {
        var result = new List<(VisionPoint2D Point, int OriginalIndex)>(raw.Count);
        var seen = new List<VisionPoint2D>(raw.Count);
        duplicateCount = 0;
        const double epsSq = 1e-18;
        for (var i = 0; i < raw.Count; i++)
        {
            var pt = raw[i];
            var isDup = false;
            for (var j = 0; j < seen.Count; j++)
            {
                var dx = pt.X - seen[j].X;
                var dy = pt.Y - seen[j].Y;
                if (dx * dx + dy * dy <= epsSq)
                {
                    isDup = true;
                    break;
                }
            }
            if (isDup)
            {
                duplicateCount++;
                continue;
            }
            seen.Add(pt);
            result.Add((pt, i));
        }
        return result;
    }

    private static List<(VisionPoint2D Point, int OriginalIndex)> ComputeConvexHull(
        List<(VisionPoint2D Point, int OriginalIndex)> items)
    {
        if (items.Count <= 2) return items.ToList();
        var sorted = items
            .OrderBy(x => x.Point.X)
            .ThenBy(x => x.Point.Y)
            .ToList();

        static double Cross(VisionPoint2D o, VisionPoint2D a, VisionPoint2D b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var lower = new List<(VisionPoint2D Point, int OriginalIndex)>();
        foreach (var p in sorted)
        {
            while (lower.Count >= 2 && Cross(lower[^2].Point, lower[^1].Point, p.Point) <= 0)
                lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }

        var upper = new List<(VisionPoint2D Point, int OriginalIndex)>();
        for (var i = sorted.Count - 1; i >= 0; i--)
        {
            var p = sorted[i];
            while (upper.Count >= 2 && Cross(upper[^2].Point, upper[^1].Point, p.Point) <= 0)
                upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    private static List<(VisionPoint2D Point, int OriginalIndex)> ComputeNearestNeighbor(
        List<(VisionPoint2D Point, int OriginalIndex)> items,
        bool startFromFirst,
        CancellationToken cancellationToken)
    {
        if (items.Count <= 2) return items.ToList();
        var remaining = new List<(VisionPoint2D Point, int OriginalIndex)>(items);
        var startIdx = 0;
        if (!startFromFirst)
        {
            for (var i = 1; i < remaining.Count; i++)
            {
                if (remaining[i].Point.X < remaining[startIdx].Point.X ||
                    (Math.Abs(remaining[i].Point.X - remaining[startIdx].Point.X) < 1e-12 &&
                     remaining[i].Point.Y < remaining[startIdx].Point.Y))
                {
                    startIdx = i;
                }
            }
        }

        var ordered = new List<(VisionPoint2D Point, int OriginalIndex)>(items.Count) { remaining[startIdx] };
        remaining.RemoveAt(startIdx);

        while (remaining.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cur = ordered[^1].Point;
            var bestIdx = 0;
            var bestDist = double.MaxValue;
            for (var i = 0; i < remaining.Count; i++)
            {
                var dx = remaining[i].Point.X - cur.X;
                var dy = remaining[i].Point.Y - cur.Y;
                var d = dx * dx + dy * dy;
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }
            ordered.Add(remaining[bestIdx]);
            remaining.RemoveAt(bestIdx);
        }

        return ordered;
    }

    private static List<(VisionPoint2D Point, int OriginalIndex)> ComputeAlphaShape(
        List<(VisionPoint2D Point, int OriginalIndex)> items,
        double alpha,
        CancellationToken cancellationToken)
    {
        if (items.Count <= 3)
            return ComputeConvexHull(items);

        var minX = items.Min(p => p.Point.X);
        var minY = items.Min(p => p.Point.Y);
        var maxX = items.Max(p => p.Point.X);
        var maxY = items.Max(p => p.Point.Y);
        var pad = Math.Max(10d, Math.Max(maxX - minX, maxY - minY) * 0.1d);

        var rect = new Rect(
            (int)Math.Floor(minX - pad),
            (int)Math.Floor(minY - pad),
            (int)Math.Ceiling(maxX - minX + 2 * pad) + 2,
            (int)Math.Ceiling(maxY - minY + 2 * pad) + 2);

        using var subdiv = new Subdiv2D(rect);
        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            subdiv.Insert(new Point2f((float)items[i].Point.X, (float)items[i].Point.Y));
        }

        var triangleList = subdiv.GetTriangleList();
        int FindNearestIndex(float x, float y)
        {
            var best = -1;
            var bestD = double.MaxValue;
            for (var i = 0; i < items.Count; i++)
            {
                var dx = items[i].Point.X - x;
                var dy = items[i].Point.Y - y;
                var d = dx * dx + dy * dy;
                if (d < bestD)
                {
                    bestD = d;
                    best = i;
                }
            }
            return bestD <= 1e-2 ? best : -1;
        }

        var triangles = new List<(int A, int B, int C, double Circumradius)>();
        foreach (var tri in triangleList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ia = FindNearestIndex(tri.Item0, tri.Item1);
            var ib = FindNearestIndex(tri.Item2, tri.Item3);
            var ic = FindNearestIndex(tri.Item4, tri.Item5);
            if (ia < 0 || ib < 0 || ic < 0 || ia == ib || ib == ic || ia == ic) continue;

            var pa = items[ia].Point;
            var pb = items[ib].Point;
            var pc = items[ic].Point;
            var a = Math.Sqrt((pb.X - pc.X) * (pb.X - pc.X) + (pb.Y - pc.Y) * (pb.Y - pc.Y));
            var b = Math.Sqrt((pa.X - pc.X) * (pa.X - pc.X) + (pa.Y - pc.Y) * (pa.Y - pc.Y));
            var c = Math.Sqrt((pa.X - pb.X) * (pa.X - pb.X) + (pa.Y - pb.Y) * (pa.Y - pb.Y));
            var area2 = Math.Abs((pb.X - pa.X) * (pc.Y - pa.Y) - (pc.X - pa.X) * (pb.Y - pa.Y));
            if (area2 <= 1e-9) continue;
            var r = (a * b * c) / (2d * area2);
            triangles.Add((ia, ib, ic, r));
        }

        if (triangles.Count == 0)
            return ComputeConvexHull(items);

        var effectiveAlpha = alpha > 0d
            ? alpha
            : triangles.Select(t => t.Circumradius).OrderBy(r => r).ElementAt(triangles.Count / 2) * 2.0d;

        var edgeCounts = new Dictionary<(int Min, int Max), (int U, int V, int Count)>();
        void AddEdge(int u, int v)
        {
            var key = u < v ? (u, v) : (v, u);
            edgeCounts[key] = edgeCounts.TryGetValue(key, out var existing)
                ? (existing.U, existing.V, existing.Count + 1)
                : (u, v, 1);
        }

        var keptTriangles = 0;
        foreach (var t in triangles)
        {
            if (t.Circumradius > effectiveAlpha) continue;
            keptTriangles++;
            AddEdge(t.A, t.B);
            AddEdge(t.B, t.C);
            AddEdge(t.C, t.A);
        }

        if (keptTriangles == 0)
            return ComputeConvexHull(items);

        var adj = new Dictionary<int, List<int>>();
        foreach (var (_, edge) in edgeCounts)
        {
            if (edge.Count != 1) continue;
            if (!adj.TryGetValue(edge.U, out var lu)) adj[edge.U] = lu = [];
            if (!adj.TryGetValue(edge.V, out var lv)) adj[edge.V] = lv = [];
            lu.Add(edge.V);
            lv.Add(edge.U);
        }

        if (adj.Count < 3)
            return ComputeConvexHull(items);

        // Extract largest boundary loop.
        var visited = new HashSet<int>();
        List<int>? bestLoop = null;
        foreach (var start in adj.Keys)
        {
            if (visited.Contains(start)) continue;
            var loop = new List<int> { start };
            visited.Add(start);
            var cur = start;
            var prev = -1;
            while (true)
            {
                var next = adj[cur].FirstOrDefault(n => n != prev && (!visited.Contains(n) || (n == start && loop.Count >= 3)), -1);
                if (next < 0 || next == start) break;
                loop.Add(next);
                visited.Add(next);
                prev = cur;
                cur = next;
            }
            if (bestLoop is null || loop.Count > bestLoop.Count)
                bestLoop = loop;
        }

        return bestLoop is { Count: >= 3 }
            ? bestLoop.Select(idx => items[idx]).ToList()
            : ComputeConvexHull(items);
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var closed = node.GetBool("closed", true);
        var pointsOrdered = node.GetBool("pointsOrdered", true);
        var generationMode = node.GetString("generationMode", "sequential").Trim();
        if (generationMode is not ("sequential" or "convexHull" or "alphaShape" or "nearestNeighbor"))
            throw new InvalidOperationException("contour.fromPoints generationMode must be sequential, convexHull, alphaShape or nearestNeighbor.");
        var alpha = node.GetDouble("alpha", 0);
        if (!double.IsFinite(alpha) || alpha < 0)
            throw new InvalidOperationException("contour.fromPoints alpha must be finite and >= 0.");

        if (!pointsOrdered && generationMode == "sequential")
            throw new InvalidOperationException("contour.fromPoints unordered point sets (pointsOrdered=false) cannot use sequential mode; select convexHull, alphaShape or nearestNeighbor.");

        VisionPoint2D[] raw;
        var source = context.TryGetValue("pointList", out var wired) ? "pointList-port" : context.TryGetValue("pointsJson", out _) ? "pointsJson-port" : "pointsJson-parameter";
        if (source == "pointList-port")
        {
            // 断链修复：轮廓/检测点集可以直连，不再强制走 JSON 文本
            var list = wired.Require<IReadOnlyList<VisionPoint2D>>("pointList");
            if (list.Count > ToleranceGeometry.MaxPoints) throw new InvalidOperationException("Contour requires at most 20000 points.");
            raw = list.ToArray();
        }
        else
        {
            var json = context.TryGetValue("pointsJson", out var input) ? input.Require<string>("pointsJson") : node.GetString("pointsJson", "[[100,100],[200,100],[200,200],[100,200]]");
            if (json.Length > 2_097_152) throw new InvalidOperationException("Contour JSON exceeds 2 MiB of text.");
            List<double[]> data;
            try { data = JsonSerializer.Deserialize<List<double[]>>(json) ?? throw new JsonException("null points"); }
            catch (JsonException ex) { throw new InvalidOperationException("Contour points JSON must be an array of [x,y] pairs.", ex); }
            if (data.Count > ToleranceGeometry.MaxPoints || data.Any(p => p is null || p.Length != 2)) throw new InvalidOperationException("Contour requires at most 20000 [x,y] pairs.");
            raw = data.Select(p => new VisionPoint2D(p[0], p[1])).ToArray();
        }

        VisionPoint2D[] points;
        List<int> sourceIndices;
        int duplicateCount;

        if (generationMode == "sequential")
        {
            points = ToleranceGeometry.Points(raw, closed);
            duplicateCount = raw.Length - points.Length;
            sourceIndices = [];
            for (var i = 0; i < raw.Length; i++)
            {
                if (sourceIndices.Count == 0 || raw[i] != points[sourceIndices.Count - 1])
                {
                    sourceIndices.Add(i);
                    if (sourceIndices.Count == points.Length) break;
                }
            }
            if (sourceIndices.Count != points.Length)
            {
                sourceIndices = [];
                for (var i = 0; i < raw.Length && sourceIndices.Count < points.Length; i++)
                    if (raw[i] == points[sourceIndices.Count]) sourceIndices.Add(i);
            }
        }
        else
        {
            foreach (var p in raw)
            {
                if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || Math.Abs(p.X) > 100_000_000 || Math.Abs(p.Y) > 100_000_000)
                    throw new InvalidOperationException("Contour point coordinates must be finite within +/-100000000.");
            }
            var deduped = DeduplicateAll(raw, out duplicateCount);
            var ordered = generationMode switch
            {
                "convexHull" => ComputeConvexHull(deduped),
                "alphaShape" => ComputeAlphaShape(deduped, alpha, cancellationToken),
                "nearestNeighbor" => ComputeNearestNeighbor(deduped, pointsOrdered, cancellationToken),
                _ => deduped
            };
            points = ordered.Select(x => x.Point).ToArray();
            sourceIndices = ordered.Select(x => x.OriginalIndex).ToList();
        }

        var indexMap = JsonSerializer.Serialize(sourceIndices);
        var distinctCount = points.Distinct().Count();
        // 闭合轮廓至少需要 3 个不同点才有多边形面积；两点只能作为开放折线输出。
        if (distinctCount < 2 || (closed && distinctCount < 3))
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, closed && distinctCount == 2 ? "closed-contour-needs-three-distinct-points" : "insufficient-points", new()
            {
                ["contours"] = VisionValue.Contours([]),
                ["count"] = VisionValue.Integer(0),
                ["warningCount"] = VisionValue.Integer(duplicateCount),
                ["duplicateCount"] = VisionValue.Integer(duplicateCount),
                ["sourceIndicesJson"] = VisionValue.String(indexMap),
                ["inputSource"] = VisionValue.String(source),
                ["distinctPointCount"] = VisionValue.Integer(distinctCount),
                ["closed"] = VisionValue.Boolean(closed),
                ["generationMode"] = VisionValue.String(generationMode),
                ["pointsOrdered"] = VisionValue.Boolean(pointsOrdered),
                ["orderedPointsJson"] = VisionValue.String("[]"),
                ["selfIntersecting"] = VisionValue.Boolean(false)
            }, nodeType: Type));

        using var curve = ToleranceGeometryJl.Curve(points, closed);
        using var length = curve.LengthXld();
        var area = closed && points.Length >= 3 ? Math.Abs(curve.AreaCenterXld(out double _, out double _, out string _)) : 0;
        curve.SmallestRectangle1Xld(out double top, out double left, out double bottom, out double right);
        curve.SmallestCircleXld(out double row, out double col, out double radius);
        var perimeter = length.D;

        var rawContour = new VisionContour(0, points, -1, false, area, perimeter, perimeter > 0 ? Math.Min(1, 4 * Math.PI * area / (perimeter * perimeter)) : 0,
            new(left, top, right - left, bottom - top), new(col, row, radius))
        {
            ContourId = $"{node.Id}:contour-0",
            SourceId = node.Id,
            Closed = closed,
            IsClosed = closed,
            IsOrdered = true,
            PixelOrSubpixel = ContourPrecision.Subpixel
        };
        var contour = ContourCanonicalizer.Canonicalize(
            rawContour,
            sourceId: node.Id,
            pixelOrSubpixel: ContourPrecision.Subpixel,
            cancellationToken: cancellationToken);
        var selfIntersecting = ContourCanonicalizer.FindSelfIntersection(contour.Points, closed, cancellationToken) is not null;
        var orderedPointsJson = JsonSerializer.Serialize(contour.Points.Select(p => new[] { p.X, p.Y }));

        cancellationToken.ThrowIfCancellationRequested();
        var diag = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", contour.Points.Count), ("area", area),
            ("perimeter", perimeter), ("closed", closed), ("boundingWidth", right - left), ("boundingHeight", bottom - top),
            ("inputSource", source), ("inputCount", raw.Length), ("removedCount", duplicateCount), ("duplicateCount", duplicateCount),
            ("generationMode", generationMode), ("pointsOrdered", pointsOrdered), ("selfIntersecting", selfIntersecting),
            ("isValid", contour.IsValid), ("orientation", contour.Orientation), ("sourceIndices", sourceIndices));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["contours"] = VisionValue.Contours([contour]),
            ["found"] = VisionValue.Boolean(true),
            ["count"] = VisionValue.Integer(1),
            ["sampleCount"] = VisionValue.Integer(contour.Points.Count),
            ["warningCount"] = VisionValue.Integer(duplicateCount),
            ["duplicateCount"] = VisionValue.Integer(duplicateCount),
            ["sourceIndicesJson"] = VisionValue.String(indexMap),
            ["inputSource"] = VisionValue.String(source),
            ["closed"] = VisionValue.Boolean(closed),
            ["distinctPointCount"] = VisionValue.Integer(distinctCount),
            ["generationMode"] = VisionValue.String(generationMode),
            ["pointsOrdered"] = VisionValue.Boolean(pointsOrdered),
            ["orderedPointsJson"] = VisionValue.String(orderedPointsJson),
            ["selfIntersecting"] = VisionValue.Boolean(selfIntersecting),
            ["diagnostics"] = VisionValue.String(diag)
        },
            new Dictionary<string, object?>
            {
                ["found"] = true,
                ["sampleCount"] = contour.Points.Count,
                ["area"] = area,
                ["perimeter"] = perimeter,
                ["closed"] = closed,
                ["generationMode"] = generationMode,
                ["pointsOrdered"] = pointsOrdered,
                ["selfIntersecting"] = selfIntersecting,
                ["duplicateCount"] = duplicateCount,
                ["isValid"] = contour.IsValid,
                ["algorithmBackend"] = "jlvision",
                ["diagnostics"] = diag
            },
            [new("point-contour", VisionOverlayType.Contour, Points: (closed ? contour.Points.Append(contour.Points[0]) : contour.Points).Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray())]));
    }
}

public sealed class WallThicknessNode : IVisionNodeExecutor
{
    public string Type => "measure.wallThickness";

    private readonly record struct RadialSample(VisionPoint2D Inner, VisionPoint2D Outer, double ThicknessPx);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var inner = ToleranceGeometry.Circle(context, "inner");
        var outer = ToleranceGeometry.Circle(context, "outer");
        if (outer.Radius <= inner.Radius)
            throw new InvalidOperationException("measure.wallThickness requires outer.radius > inner.radius.");
        var count = node.GetInt("sampleCount", 360);
        var start = node.GetDouble("startAngleDeg", 0);
        if (count is < 8 or > 4096 || !double.IsFinite(start) || start is < -3600 or > 3600)
            throw new InvalidOperationException("Wall samples must be 8..4096 and start angle -3600..3600 degrees.");
        var thicknessMode = node.GetString("thicknessMode", "radial").Trim().ToLowerInvariant();
        if (thicknessMode is not ("radial" or "diametral"))
            throw new InvalidOperationException("measure.wallThickness thicknessMode must be radial or diametral.");

        VisionTransform2D? calibration = null;
        var unit = "px";
        var calibrationSource = "pixel-uncalibrated";
        if (context.TryGetValue("calibration", out var calibrationValue))
        {
            calibration = calibrationValue.Require<VisionTransform2D>("calibration");
            ThicknessCalibration.Validate(calibration, "measure.wallThickness.calibration");
            unit = calibration.TargetUnit;
            calibrationSource = $"transform:{calibration.SourceFrame}->{calibration.TargetFrame}";
        }

        var dx = outer.X - inner.X;
        var dy = outer.Y - inner.Y;
        var distance = MeasurementMath.Hypot(dx, dy);
        if (distance + inner.Radius > outer.Radius)
        {
            var missDiag = CoordinateValidation.Diagnostics(Type, ("found", false), ("reason", "inner-disk-not-contained"),
                ("contained", false), ("centerDistance", distance), ("innerRadius", inner.Radius), ("outerRadius", outer.Radius),
                ("thicknessMode", thicknessMode), ("unit", unit), ("calibrationSource", calibrationSource));
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "inner-disk-not-contained", new()
            {
                ["contained"] = VisionValue.Boolean(false),
                ["centerDistance"] = VisionValue.Double(distance),
                ["toleranceEnabled"] = VisionValue.Boolean(false),
                ["samplesJson"] = VisionValue.String("[]"),
                ["diagnostics"] = VisionValue.String(missDiag),
                ["thicknessMode"] = VisionValue.String(thicknessMode),
                ["unit"] = VisionValue.String(unit),
                ["qualityPassed"] = VisionValue.Boolean(false),
                ["nestedValid"] = VisionValue.Boolean(false),
                ["outerContourValid"] = VisionValue.Boolean(true),
                ["innerContourValid"] = VisionValue.Boolean(true),
                ["intersectionCount"] = VisionValue.Integer(2),
                ["correspondenceScore"] = VisionValue.Double(0)
            }, nodeType: Type));
        }

        var radialLimitMin = Math.Max(0, outer.Radius - inner.Radius - distance);
        var radialLimitMax = outer.Radius - inner.Radius + distance;

        RadialSample RadialAt(double angleDeg)
        {
            var radians = angleDeg * Math.PI / 180;
            var ux = Math.Cos(radians);
            var uy = Math.Sin(radians);
            var projection = dx * ux + dy * uy;
            var t = projection + Math.Sqrt(Math.Max(0, outer.Radius * outer.Radius - distance * distance + projection * projection));
            var a = new VisionPoint2D(inner.X + inner.Radius * ux, inner.Y + inner.Radius * uy);
            var b = new VisionPoint2D(inner.X + t * ux, inner.Y + t * uy);
            return new RadialSample(a, b, Math.Max(0, t - inner.Radius));
        }

        double RadialThicknessPx(double angleDeg)
        {
            var radians = angleDeg * Math.PI / 180;
            var ux = Math.Cos(radians);
            var uy = Math.Sin(radians);
            var projection = dx * ux + dy * uy;
            var t = projection + Math.Sqrt(Math.Max(0, outer.Radius * outer.Radius - distance * distance + projection * projection));
            return Math.Max(0, t - inner.Radius);
        }

        double DiametralThicknessPx(double angleDeg, out VisionPoint2D innerPlus, out VisionPoint2D innerMinus,
            out VisionPoint2D outerPlus, out VisionPoint2D outerMinus)
        {
            var radians = angleDeg * Math.PI / 180;
            var ux = Math.Cos(radians);
            var uy = Math.Sin(radians);
            var projection = dx * ux + dy * uy;
            var root = Math.Sqrt(Math.Max(0, outer.Radius * outer.Radius - distance * distance + projection * projection));
            var tPlus = projection + root;
            var tMinus = -projection + root;
            innerPlus = new VisionPoint2D(inner.X + inner.Radius * ux, inner.Y + inner.Radius * uy);
            innerMinus = new VisionPoint2D(inner.X - inner.Radius * ux, inner.Y - inner.Radius * uy);
            outerPlus = new VisionPoint2D(inner.X + tPlus * ux, inner.Y + tPlus * uy);
            outerMinus = new VisionPoint2D(inner.X - tMinus * ux, inner.Y - tMinus * uy);
            return Math.Max(0, tPlus + tMinus - 2 * inner.Radius);
        }

        double ValuePx(double angleDeg)
            => thicknessMode == "radial"
                ? RadialThicknessPx(angleDeg)
                : DiametralThicknessPx(angleDeg, out _, out _, out _, out _);

        double ValueUnit(double angleDeg)
        {
            if (thicknessMode == "radial")
            {
                var radial = RadialAt(angleDeg);
                return calibration is null
                    ? radial.ThicknessPx
                    : ThicknessCalibration.MapLength(calibration, radial.Inner, radial.Outer);
            }
            var px = DiametralThicknessPx(angleDeg, out var innerPlus, out var innerMinus, out var outerPlus, out var outerMinus);
            if (calibration is null) return px;
            var outerChord = ThicknessCalibration.MapLength(calibration, outerMinus, outerPlus);
            var innerDiameter = ThicknessCalibration.MapLength(calibration, innerMinus, innerPlus);
            return Math.Max(0, outerChord - innerDiameter);
        }

        var values = new double[count];
        var rawPxValues = new double[count];
        var samples = new List<object>(count);
        var overlays = new List<VisionOverlay>();
        var stride = Math.Max(1, (int)Math.Ceiling(count / 200d));

        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var angle = start + 360d * i / count;
            var value = ValueUnit(angle);
            values[i] = value;
            rawPxValues[i] = ValuePx(angle);
            var radial = RadialAt(angle);
            var a = radial.Inner;
            var b = radial.Outer;
            VisionPoint2D oppositeInner = default;
            VisionPoint2D oppositeOuter = default;
            if (thicknessMode == "diametral")
            {
                DiametralThicknessPx(angle, out _, out var innerMinus, out _, out var outerMinus);
                oppositeInner = innerMinus;
                oppositeOuter = outerMinus;
            }
            samples.Add(new
            {
                Index = i,
                AngleDeg = angle,
                AngleUnit = "deg",
                AngleDirection = "image-y-down; increasing atan2 angle is clockwise on screen",
                CoordinateBasis = "image-pixel",
                ReferenceCenter = "inner-circle-center",
                Inner = a,
                Outer = b,
                Thickness = value,
                ThicknessPx = rawPxValues[i],
                ThicknessMode = thicknessMode,
                ContourPosition = i / (double)count,
                Valid = true,
                Confidence = 1d,
                Unit = unit,
                OppositeInner = thicknessMode == "diametral" ? oppositeInner : (VisionPoint2D?)null,
                OppositeOuter = thicknessMode == "diametral" ? oppositeOuter : (VisionPoint2D?)null
            });
            if (i % stride == 0)
            {
                overlays.Add(ToleranceGeometry.Segment($"wall-{i}", new(a, b)));
                if (thicknessMode == "diametral")
                    overlays.Add(ToleranceGeometry.Segment($"wall-opposite-{i}", new(oppositeInner, oppositeOuter)));
            }
        }

        var weights = Enumerable.Repeat(1d, count).ToArray();
        var allValid = Enumerable.Repeat(true, count).ToArray();
        var filterModeRaw = node.GetString("outlierFilter", "none").Trim().ToLowerInvariant();
        var filterMode = filterModeRaw switch
        {
            "" or "none" => "none",
            "mad" => "mad",
            "huber" => "huber",
            "medianwindow" or "median" => "medianWindow",
            _ => throw new InvalidOperationException("measure.wallThickness outlierFilter must be one of [none, mad, huber, medianWindow].")
        };
        var outlierThreshold = node.GetDouble("outlierThreshold", 3);
        if (!double.IsFinite(outlierThreshold) || outlierThreshold < 0)
            throw new InvalidOperationException("measure.wallThickness outlierThreshold must be finite and >= 0.");
        var medianWindowValue = node.GetDouble("medianWindowSize", 5);
        if (!double.IsFinite(medianWindowValue) || medianWindowValue is < 3 or > 101 || medianWindowValue != Math.Truncate(medianWindowValue))
            throw new InvalidOperationException("measure.wallThickness medianWindowSize must be an integer within 3..101.");
        var filtered = ThicknessStatistics.Filter(values, weights, allValid,
            new ThicknessFilterOptions(filterMode, outlierThreshold, (int)medianWindowValue), cyclic: true);
        var summary = filtered.Summary;
        var rawSummary = filtered.RawSummary;

        var fineCount = Math.Max(4096, count * 8);
        double fineSum = 0;
        for (var i = 0; i < fineCount; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            fineSum += ValueUnit(start + 360d * i / fineCount);
        }
        var meanAnalytic = fineSum / fineCount;

        double analyticMinUnit;
        double analyticMaxUnit;
        double analyticMinAngle;
        double analyticMaxAngle;
        var similarity = calibration is null || ThicknessCalibration.IsSimilarity(calibration, out _);
        var scaleEstimate = ThicknessCalibration.ScaleEstimate(calibration);
        var similarityScale = 1d;
        if (calibration is not null && ThicknessCalibration.IsSimilarity(calibration, out var similarityValue))
            similarityScale = similarityValue;
        if (calibration is null) similarityScale = 1d;

        double NormalizeAngle(double angle)
        {
            angle %= 360;
            if (angle < 0) angle += 360;
            return angle;
        }
        double AngleOfVector(double x, double y) => NormalizeAngle(Math.Atan2(y, x) * 180d / Math.PI);

        if (thicknessMode == "radial")
        {
            analyticMinUnit = radialLimitMin * similarityScale;
            analyticMaxUnit = radialLimitMax * similarityScale;
            analyticMinAngle = distance > 1e-12 ? AngleOfVector(-dx, -dy) : 0;
            analyticMaxAngle = distance > 1e-12 ? AngleOfVector(dx, dy) : 0;
        }
        else
        {
            var diametralMinPx = Math.Max(0, 2 * (Math.Sqrt(Math.Max(0, outer.Radius * outer.Radius - distance * distance)) - inner.Radius));
            var diametralMaxPx = 2 * (outer.Radius - inner.Radius);
            analyticMinUnit = diametralMinPx * similarityScale;
            analyticMaxUnit = diametralMaxPx * similarityScale;
            analyticMinAngle = distance > 1e-12 ? AngleOfVector(-dy, dx) : 0;
            analyticMaxAngle = distance > 1e-12 ? AngleOfVector(dx, dy) : 0;
        }

        double primaryMin;
        double primaryMax;
        double minAngleDeg;
        double maxAngleDeg;
        var minMaxSource = "analytic-closed-form";
        if (filterMode == "none" && similarity)
        {
            primaryMin = analyticMinUnit;
            primaryMax = analyticMaxUnit;
            minAngleDeg = analyticMinAngle;
            maxAngleDeg = analyticMaxAngle;
        }
        else
        {
            primaryMin = summary.Min;
            primaryMax = summary.Max;
            minAngleDeg = summary.MinIndex >= 0 ? NormalizeAngle(start + 360d * summary.MinIndex / count) : 0;
            maxAngleDeg = summary.MaxIndex >= 0 ? NormalizeAngle(start + 360d * summary.MaxIndex / count) : 0;
            minMaxSource = filterMode != "none" ? "filtered-samples" : "calibrated-samples";
        }

        var mean = summary.Mean;
        var deviation = summary.Std;
        var median = summary.Median;
        var p01 = summary.P01;
        var p99 = summary.P99;
        var variation = primaryMax - primaryMin;
        var cv = Math.Abs(mean) > 1e-12 ? deviation / Math.Abs(mean) : 0;
        var uniformity = mean > 1e-12 ? Math.Max(0, 1 - variation / mean) : 0;
        var meanApproximationError = Math.Abs(mean - meanAnalytic);
        var angularStepDeg = 360d / count;
        var samplingPhaseDeg = ((start % 360) + 360) % 360;

        var maxMeanApproximationError = node.GetDouble("maxMeanApproximationError", 0);
        if (!double.IsFinite(maxMeanApproximationError) || maxMeanApproximationError < 0)
            throw new InvalidOperationException("measure.wallThickness maxMeanApproximationError must be finite and >= 0 (0 disables).");
        var samplingDensitySufficient = maxMeanApproximationError <= 0 || meanApproximationError <= maxMeanApproximationError;
        var nominal = node.GetDouble("nominalThickness", 0);
        var tolerance = node.GetDouble("tolerance", 0);
        if (!double.IsFinite(nominal) || nominal < 0) throw new InvalidOperationException("nominalThickness must be finite and >= 0 (0 disables the gate).");
        if (!double.IsFinite(tolerance) || tolerance < 0) throw new InvalidOperationException("tolerance must be finite and >= 0.");
        if (nominal > 0 && tolerance <= 0) throw new InvalidOperationException("tolerance must be > 0 when nominalThickness is set.");
        var minimumLimit = node.GetDouble("minThicknessLimit", 0);
        var maximumLimit = node.GetDouble("maxThicknessLimit", 0);
        if (!double.IsFinite(minimumLimit) || minimumLimit < 0 || !double.IsFinite(maximumLimit) || maximumLimit < 0
            || maximumLimit > 0 && maximumLimit < minimumLimit)
            throw new InvalidOperationException("Wall thickness extrema limits must be finite, non-negative and ordered.");
        var maxVariationLimit = node.GetDouble("maxThicknessVariation", 0);
        var maxStdLimit = node.GetDouble("maxStdThickness", 0);
        if (!double.IsFinite(maxVariationLimit) || maxVariationLimit < 0 || !double.IsFinite(maxStdLimit) || maxStdLimit < 0)
            throw new InvalidOperationException("Wall thickness variation/std limits must be finite and non-negative.");
        var innerUncertaintyPx = node.GetDouble("innerUncertaintyPx", 0.5);
        var outerUncertaintyPx = node.GetDouble("outerUncertaintyPx", 0.5);
        var calibrationUncertaintyLimit = node.GetDouble("calibrationUncertainty", 0);
        if (!double.IsFinite(innerUncertaintyPx) || innerUncertaintyPx < 0
            || !double.IsFinite(outerUncertaintyPx) || outerUncertaintyPx < 0
            || !double.IsFinite(calibrationUncertaintyLimit) || calibrationUncertaintyLimit < 0)
            throw new InvalidOperationException("Wall thickness uncertainty parameters must be finite and non-negative.");

        var meanWithin = nominal <= 0 || Math.Abs(mean - nominal) <= tolerance;
        var variationWithin = maxVariationLimit <= 0 || variation <= maxVariationLimit + 1e-9;
        var stdWithin = maxStdLimit <= 0 || deviation <= maxStdLimit + 1e-9;
        var within = meanWithin
            && (minimumLimit <= 0 || primaryMin >= minimumLimit)
            && (maximumLimit <= 0 || primaryMax <= maximumLimit)
            && variationWithin && stdWithin
            && samplingDensitySufficient;
        var gatesEnabled = nominal > 0 || minimumLimit > 0 || maximumLimit > 0 || maxMeanApproximationError > 0
            || maxVariationLimit > 0 || maxStdLimit > 0;
        var reason = !meanWithin ? "mean-thickness-exceeded"
            : minimumLimit > 0 && primaryMin < minimumLimit ? "min-thickness-below-limit"
            : maximumLimit > 0 && primaryMax > maximumLimit ? "max-thickness-above-limit"
            : !variationWithin ? "thickness-variation-exceeded"
            : !stdWithin ? "std-thickness-exceeded"
            : !samplingDensitySufficient ? "sampling-density-insufficient"
            : "ok";
        var evaluationState = !gatesEnabled ? "not-evaluated" : within ? "pass" : "fail";

        var outerCenter = calibration is null
            ? new VisionPoint2D(outer.X, outer.Y)
            : calibration.Apply(new VisionPoint2D(outer.X, outer.Y));
        var innerCenter = calibration is null
            ? new VisionPoint2D(inner.X, inner.Y)
            : calibration.Apply(new VisionPoint2D(inner.X, inner.Y));
        if (!double.IsFinite(outerCenter.X) || !double.IsFinite(outerCenter.Y)
            || !double.IsFinite(innerCenter.X) || !double.IsFinite(innerCenter.Y))
            throw new InvalidOperationException("Calibration transform produced a non-finite centre.");
        var centerOffsetX = outerCenter.X - innerCenter.X;
        var centerOffsetY = outerCenter.Y - innerCenter.Y;
        var centerDistance = MeasurementMath.Hypot(centerOffsetX, centerOffsetY);
        var outerRadius = outer.Radius * scaleEstimate;
        var innerRadius = inner.Radius * scaleEstimate;
        var radialThickness = outerRadius - innerRadius;
        var diametralThickness = 2 * radialThickness;
        var concentricity = radialThickness > 1e-12 ? centerDistance / radialThickness : 0;

        var samplingUncertainty = Math.Sqrt(
            (count > 0 ? deviation * deviation / count : 0)
            + meanApproximationError * meanApproximationError) * scaleEstimate;
        var uncertainty = ThicknessStatistics.CombineUncertainty(
            innerUncertaintyPx * scaleEstimate,
            outerUncertaintyPx * scaleEstimate,
            samplingUncertainty,
            calibration is null ? 0 : calibrationUncertaintyLimit);

        var anomalies = filtered.Anomalies;
        var anomaliesJson = JsonSerializer.Serialize(anomalies.Select(item => new
        {
            index = item.Index,
            angleDeg = item.Index >= 0 && item.Index < count ? NormalizeAngle(start + 360d * item.Index / count) : 0,
            rawThickness = item.RawThickness,
            filteredThickness = item.FilteredThickness,
            threshold = item.Threshold,
            reason = item.Reason
        }));

        var samplesJson = JsonSerializer.Serialize(samples.Select((item, index) => new
        {
            Index = index,
            AngleDeg = start + 360d * index / count,
            AngleUnit = "deg",
            AngleDirection = "image-y-down; increasing atan2 angle is clockwise on screen",
            CoordinateBasis = "image-pixel",
            ReferenceCenter = "inner-circle-center",
            Inner = RadialAt(start + 360d * index / count).Inner,
            Outer = RadialAt(start + 360d * index / count).Outer,
            Thickness = values[index],
            ThicknessPx = rawPxValues[index],
            ThicknessMode = thicknessMode,
            FilteredThickness = index < filtered.FilteredValues.Count && double.IsFinite(filtered.FilteredValues[index])
                ? filtered.FilteredValues[index] : values[index],
            ContourPosition = index / (double)count,
            Valid = filtered.Valid[index],
            Outlier = filtered.Outlier[index],
            Confidence = filtered.Outlier[index] ? 0.3d : 1d,
            Unit = unit
        }));

        var minRadial = RadialAt(minAngleDeg);
        var maxRadial = RadialAt(maxAngleDeg);
        overlays.Add(new("wall-minimum", VisionOverlayType.Line,
            X: minRadial.Inner.X, Y: minRadial.Inner.Y, X2: minRadial.Outer.X, Y2: minRadial.Outer.Y,
            Stroke: within ? "#faad14" : "#f5222d", StrokeWidth: 4, Label: $"min={primaryMin:0.###} {unit}"));
        overlays.Add(new("wall-maximum", VisionOverlayType.Line,
            X: maxRadial.Inner.X, Y: maxRadial.Inner.Y, X2: maxRadial.Outer.X, Y2: maxRadial.Outer.Y,
            Stroke: "#fa541c", StrokeWidth: 3, Label: $"max={primaryMax:0.###} {unit}"));
        for (var i = 0; i < count; i += stride)
        {
            var radial = RadialAt(start + 360d * i / count);
            var normalized = primaryMax > primaryMin + 1e-12
                ? Math.Clamp((values[i] - primaryMin) / (primaryMax - primaryMin), 0, 1)
                : 0.5;
            overlays.Add(new($"wall-heat-{i}", VisionOverlayType.Line,
                X: radial.Inner.X, Y: radial.Inner.Y, X2: radial.Outer.X, Y2: radial.Outer.Y,
                Stroke: ThicknessPalette.HeatColor(normalized), StrokeWidth: 1.5));
        }

        var diag = CoordinateValidation.Diagnostics(Type,
            ("found", true), ("contained", true), ("sampleCount", count), ("centerDistance", distance),
            ("thicknessMode", thicknessMode), ("unit", unit), ("calibrationSource", calibrationSource),
            ("minThickness", primaryMin), ("maxThickness", primaryMax), ("meanThickness", mean),
            ("medianThickness", median), ("stdDev", deviation), ("stdThickness", deviation),
            ("p01Thickness", p01), ("p99Thickness", p99),
            ("variation", variation), ("cv", cv), ("uniformity", uniformity),
            ("minAngleDeg", minAngleDeg), ("maxAngleDeg", maxAngleDeg),
            ("centerOffsetX", centerOffsetX), ("centerOffsetY", centerOffsetY),
            ("outerRadius", outerRadius), ("innerRadius", innerRadius),
            ("radialThickness", radialThickness), ("diametralThickness", diametralThickness),
            ("concentricity", concentricity),
            ("nominalThickness", nominal), ("tolerance", tolerance),
            ("minThicknessLimit", minimumLimit), ("maxThicknessLimit", maximumLimit),
            ("maxThicknessVariation", maxVariationLimit), ("maxStdThickness", maxStdLimit),
            ("meanWithinTolerance", meanWithin), ("withinTolerance", within), ("qualityPassed", within),
            ("reason", reason), ("minMaxSource", minMaxSource), ("integrationMethod", "midpoint-uniform-angle"),
            ("meanIsApproximate", true), ("angularStepDeg", angularStepDeg), ("samplingPhaseDeg", samplingPhaseDeg),
            ("meanAnalytic", meanAnalytic), ("meanApproximationError", meanApproximationError),
            ("samplingDensitySufficient", samplingDensitySufficient),
            ("gatesEnabled", gatesEnabled), ("evaluationState", evaluationState),
            ("outlierFilter", filterMode), ("outlierCount", anomalies.Count),
            ("thicknessUncertainty", uncertainty.TotalUncertainty),
            ("confidenceInterval95", uncertainty.ConfidenceInterval95),
            ("angleDirection", "image-y-down; increasing atan2 angle is clockwise on screen"));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true),
            ["contained"] = VisionValue.Boolean(true),
            ["sampleCount"] = VisionValue.Integer(count),
            ["centerDistance"] = VisionValue.Double(centerDistance),
            ["minThickness"] = VisionValue.Double(primaryMin),
            ["maxThickness"] = VisionValue.Double(primaryMax),
            ["meanThickness"] = VisionValue.Double(mean),
            ["medianThickness"] = VisionValue.Double(median),
            ["variation"] = VisionValue.Double(variation),
            ["stdDev"] = VisionValue.Double(deviation),
            ["stdThickness"] = VisionValue.Double(deviation),
            ["thicknessStdDev"] = VisionValue.Double(deviation),
            ["p01Thickness"] = VisionValue.Double(p01),
            ["p99Thickness"] = VisionValue.Double(p99),
            ["minAngleDeg"] = VisionValue.Double(minAngleDeg),
            ["maxAngleDeg"] = VisionValue.Double(maxAngleDeg),
            ["centerOffsetX"] = VisionValue.Double(centerOffsetX),
            ["centerOffsetY"] = VisionValue.Double(centerOffsetY),
            ["concentricity"] = VisionValue.Double(concentricity),
            ["outerRadius"] = VisionValue.Double(outerRadius),
            ["innerRadius"] = VisionValue.Double(innerRadius),
            ["radialThickness"] = VisionValue.Double(radialThickness),
            ["diametralThickness"] = VisionValue.Double(diametralThickness),
            ["thicknessMode"] = VisionValue.String(thicknessMode),
            ["unit"] = VisionValue.String(unit),
            ["cv"] = VisionValue.Double(cv),
            ["uniformity"] = VisionValue.Double(uniformity),
            ["withinTolerance"] = VisionValue.Boolean(within),
            ["qualityPassed"] = VisionValue.Boolean(within),
            ["reason"] = VisionValue.String(reason),
            ["toleranceEnabled"] = VisionValue.Boolean(gatesEnabled),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["angleDirection"] = VisionValue.String("image-y-down; increasing atan2 angle is clockwise on screen"),
            ["minMaxSource"] = VisionValue.String(minMaxSource),
            ["integrationMethod"] = VisionValue.String("midpoint-uniform-angle"),
            ["meanIsApproximate"] = VisionValue.Boolean(true),
            ["angularStepDeg"] = VisionValue.Double(angularStepDeg),
            ["samplingPhaseDeg"] = VisionValue.Double(samplingPhaseDeg),
            ["meanAnalytic"] = VisionValue.Double(meanAnalytic),
            ["meanApproximationError"] = VisionValue.Double(meanApproximationError),
            ["samplingDensitySufficient"] = VisionValue.Boolean(samplingDensitySufficient),
            ["rawMinThickness"] = VisionValue.Double(rawSummary.Min),
            ["rawMaxThickness"] = VisionValue.Double(rawSummary.Max),
            ["rawMeanThickness"] = VisionValue.Double(rawSummary.Mean),
            ["rawStdThickness"] = VisionValue.Double(rawSummary.Std),
            ["outlierCount"] = VisionValue.Integer(anomalies.Count),
            ["anomaliesJson"] = VisionValue.String(anomaliesJson),
            ["innerContourUncertainty"] = VisionValue.Double(uncertainty.InnerContourUncertainty),
            ["outerContourUncertainty"] = VisionValue.Double(uncertainty.OuterContourUncertainty),
            ["samplingUncertainty"] = VisionValue.Double(uncertainty.SamplingUncertainty),
            ["calibrationUncertainty"] = VisionValue.Double(uncertainty.CalibrationUncertainty),
            ["thicknessUncertainty"] = VisionValue.Double(uncertainty.TotalUncertainty),
            ["confidenceInterval95"] = VisionValue.Double(uncertainty.ConfidenceInterval95),
            ["outerContourValid"] = VisionValue.Boolean(true),
            ["innerContourValid"] = VisionValue.Boolean(true),
            ["nestedValid"] = VisionValue.Boolean(true),
            ["intersectionCount"] = VisionValue.Integer(0),
            ["correspondenceScore"] = VisionValue.Double(1),
            ["samplesJson"] = VisionValue.String(samplesJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summaryDict = new Dictionary<string, object?>
        {
            ["found"] = true,
            ["contained"] = true,
            ["thicknessMode"] = thicknessMode,
            ["unit"] = unit,
            ["calibrationSource"] = calibrationSource,
            ["minThickness"] = primaryMin,
            ["maxThickness"] = primaryMax,
            ["meanThickness"] = mean,
            ["medianThickness"] = median,
            ["stdDev"] = deviation,
            ["stdThickness"] = deviation,
            ["p01Thickness"] = p01,
            ["p99Thickness"] = p99,
            ["variation"] = variation,
            ["minAngleDeg"] = minAngleDeg,
            ["maxAngleDeg"] = maxAngleDeg,
            ["centerDistance"] = centerDistance,
            ["centerOffsetX"] = centerOffsetX,
            ["centerOffsetY"] = centerOffsetY,
            ["concentricity"] = concentricity,
            ["outerRadius"] = outerRadius,
            ["innerRadius"] = innerRadius,
            ["radialThickness"] = radialThickness,
            ["diametralThickness"] = diametralThickness,
            ["meanAnalytic"] = meanAnalytic,
            ["meanApproximationError"] = meanApproximationError,
            ["angularStepDeg"] = angularStepDeg,
            ["samplingPhaseDeg"] = samplingPhaseDeg,
            ["sampleCount"] = count,
            ["withinTolerance"] = within,
            ["qualityPassed"] = within,
            ["reason"] = reason,
            ["toleranceEnabled"] = gatesEnabled,
            ["evaluationState"] = evaluationState,
            ["diagnostics"] = diag
        };
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summaryDict, overlays));
    }
}

public sealed class ConcentricityNode : IVisionNodeExecutor
{
    public string Type => "measure.concentricity";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

        var eccentricityMode = (node.GetString("eccentricityMode", "radial") ?? "radial").Trim().ToLowerInvariant();
        if (eccentricityMode is not ("radial" or "diametral" or "coaxial"))
            throw new InvalidOperationException("measure.concentricity eccentricityMode must be radial, diametral or coaxial.");
        var axisDirectionParam = node.GetDouble("axisDirectionDeg", 0);
        if (!double.IsFinite(axisDirectionParam))
            throw new InvalidOperationException("measure.concentricity axisDirectionDeg must be finite.");
        // 参考圆（基准）与实测圆：支持新语义 datumCircle/measuredCircle，同时兼容旧 circleA/circleB。
        var hasDatumCircle = context.TryGetValue("datumCircle", out var datumCircleValue);
        var hasMeasuredCircle = context.TryGetValue("measuredCircle", out var measuredCircleValue);
        var hasLegacyA = context.TryGetValue("circleA", out _);
        var hasLegacyB = context.TryGetValue("circleB", out _);
        VisionCircle circleA, circleB;
        string referenceRole, measuredRole;
        bool legacyCircleInputs;
        if (hasDatumCircle || hasMeasuredCircle)
        {
            if (!hasDatumCircle || !hasMeasuredCircle)
                throw new InvalidOperationException("measure.concentricity datumCircle and measuredCircle inputs must be provided together.");
            if (hasLegacyA || hasLegacyB)
                throw new InvalidOperationException("measure.concentricity accepts either datumCircle/measuredCircle or circleA/circleB, not both.");
            circleA = datumCircleValue.Require<VisionCircle>("datumCircle");
            circleB = measuredCircleValue.Require<VisionCircle>("measuredCircle");
            ValidateCircle(circleA, "datumCircle");
            ValidateCircle(circleB, "measuredCircle");
            referenceRole = "datumCircle";
            measuredRole = "measuredCircle";
            legacyCircleInputs = false;
        }
        else
        {
            circleA = ToleranceGeometry.Circle(context, "circleA");
            circleB = ToleranceGeometry.Circle(context, "circleB");
            referenceRole = "circleA";
            measuredRole = "circleB";
            legacyCircleInputs = true;
        }

        // 两圆可来自不同坐标系：各自可选 Transform2D 映射到同一比较坐标系后再求偏移。
        VisionTransform2D? referenceTransform = null;
        VisionTransform2D? measuredTransform = null;
        if (context.TryGetValue("referenceTransform", out var referenceTransformValue))
            referenceTransform = referenceTransformValue.Require<VisionTransform2D>("referenceTransform");
        if (context.TryGetValue("measuredTransform", out var measuredTransformValue))
            measuredTransform = measuredTransformValue.Require<VisionTransform2D>("measuredTransform");
        if (referenceTransform is not null && measuredTransform is not null &&
            (!string.Equals(referenceTransform.TargetFrame, measuredTransform.TargetFrame, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(referenceTransform.TargetUnit, measuredTransform.TargetUnit, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("measure.concentricity referenceTransform/measuredTransform must target the same frame and unit.");
        var comparisonFrame = referenceTransform?.TargetFrame ?? measuredTransform?.TargetFrame ?? "image";
        var comparisonUnit = referenceTransform?.TargetUnit ?? measuredTransform?.TargetUnit ?? "px";
        var (mappedA, referenceFrameScale) = MapCircle(circleA, referenceTransform);
        var (mappedB, measuredFrameScale) = MapCircle(circleB, measuredTransform);
        var referenceCenter = new VisionPoint2D(mappedA.X, mappedA.Y);
        var measuredCenter = new VisionPoint2D(mappedB.X, mappedB.Y);
        var offset = new VisionPoint2D(measuredCenter.X - referenceCenter.X, measuredCenter.Y - referenceCenter.Y);
        var distance = MeasurementMath.Hypot(offset.X, offset.Y);
        if (!double.IsFinite(distance) || !double.IsFinite(offset.X) || !double.IsFinite(offset.Y)
            || !double.IsFinite(mappedA.Radius) || !double.IsFinite(mappedB.Radius))
            throw new InvalidOperationException("measure.concentricity produced non-finite output.");
        var limit = node.GetDouble("maxCenterDistance", 0);
        if (!double.IsFinite(limit) || limit < 0)
            throw new InvalidOperationException("measure.concentricity maxCenterDistance must be finite and >= 0 (0 disables the tolerance).");
        var requireQualityKnown = node.GetBool("requireQualityKnown", false);
        var requireReferenceQuality = node.GetBool("requireReferenceQuality", false);
        var maxFitError = node.GetDouble("maxFitError", 0);
        var minSampleCount = node.GetInt("minSampleCount", 0);
        var minCoverageDeg = node.GetDouble("minCoverageDeg", 0);
        var maxReferenceFitError = node.GetDouble("maxReferenceFitError", 0);
        var minReferenceSampleCount = node.GetInt("minReferenceSampleCount", 0);
        var minReferenceCoverageDeg = node.GetDouble("minReferenceCoverageDeg", 0);
        if (!double.IsFinite(maxFitError) || maxFitError < 0)
            throw new InvalidOperationException("measure.concentricity maxFitError must be finite and >= 0 (0 disables the gate).");
        if (minSampleCount < 0)
            throw new InvalidOperationException("measure.concentricity minSampleCount must be >= 0 (0 disables the gate).");
        if (!double.IsFinite(minCoverageDeg) || minCoverageDeg is < 0 or > 360)
            throw new InvalidOperationException("measure.concentricity minCoverageDeg must be within 0..360 (0 disables the gate).");
        var maxCenterUncertainty = node.GetDouble("maxCenterUncertainty", 0);
        if (!double.IsFinite(maxCenterUncertainty) || maxCenterUncertainty < 0)
            throw new InvalidOperationException("measure.concentricity maxCenterUncertainty must be finite and >= 0 (0 disables the gate).");
        if (!double.IsFinite(maxReferenceFitError) || maxReferenceFitError < 0)
            throw new InvalidOperationException("measure.concentricity maxReferenceFitError must be finite and >= 0 (0 disables the gate).");
        if (minReferenceSampleCount < 0)
            throw new InvalidOperationException("measure.concentricity minReferenceSampleCount must be >= 0 (0 disables the gate).");
        if (!double.IsFinite(minReferenceCoverageDeg) || minReferenceCoverageDeg is < 0 or > 360)
            throw new InvalidOperationException("measure.concentricity minReferenceCoverageDeg must be within 0..360 (0 disables the gate).");

        // 轴线同心度扩展：datumAxis 提供轴线方向，或 axisDirectionDeg 定义通过参考圆心的轴线方向。
        var axisSource = "referenceCenterDirection";
        var axisDirectionDegValue = NormalizeAngle360(axisDirectionParam);
        var axisRadians = axisDirectionDegValue * Math.PI / 180;
        double referenceAxisOffset, measuredAxisOffset;
        if (context.TryGetValue("datumAxis", out var datumAxisValue))
        {
            var axisLine = datumAxisValue.Require<VisionLine2D>("datumAxis");
            var (lineGeometry, ux, uy, _) = ToleranceGeometry.Line(axisLine);
            axisSource = "datumAxis";
            axisRadians = Math.Atan2(uy, ux);
            axisDirectionDegValue = NormalizeAngle360(axisRadians * 180 / Math.PI);
            var normalX = -Math.Sin(axisRadians);
            var normalY = Math.Cos(axisRadians);
            referenceAxisOffset = (referenceCenter.X - lineGeometry.Start.X) * normalX + (referenceCenter.Y - lineGeometry.Start.Y) * normalY;
            measuredAxisOffset = (measuredCenter.X - lineGeometry.Start.X) * normalX + (measuredCenter.Y - lineGeometry.Start.Y) * normalY;
        }
        else
        {
            var normalX = -Math.Sin(axisRadians);
            var normalY = Math.Cos(axisRadians);
            referenceAxisOffset = 0;
            measuredAxisOffset = offset.X * normalX + offset.Y * normalY;
        }
        var axisUnitX = Math.Cos(axisRadians);
        var axisUnitY = Math.Sin(axisRadians);
        var axisSignedOffset = measuredAxisOffset - referenceAxisOffset;
        var axisRadialOffset = Math.Abs(axisSignedOffset);
        var axisAlongOffset = offset.X * axisUnitX + offset.Y * axisUnitY;
        var axisCoaxiality = 2 * axisRadialOffset;

        var qualityA = legacyCircleInputs
            ? ReadFirstQuality(context, referenceRole, "qualityA", "referenceQuality")
            : ReadFirstQuality(context, referenceRole, "referenceQuality", "qualityA");
        var qualityB = legacyCircleInputs
            ? ReadFirstQuality(context, measuredRole, "qualityB", "measuredQuality")
            : ReadFirstQuality(context, measuredRole, "measuredQuality", "qualityB");
        // 质量门一旦配置就必须有证据：缺少元数据时不得给出合格结论。基准圆可单独启用更严格的门限。
        var referenceMaxFitError = StricterUpperLimit(maxFitError, maxReferenceFitError);
        var referenceMinSampleCount = Math.Max(minSampleCount, minReferenceSampleCount);
        var referenceMinCoverageDeg = Math.Max(minCoverageDeg, minReferenceCoverageDeg);
        var referenceQualityFailure = EvaluateQuality(qualityA, referenceRole, requireQualityKnown || requireReferenceQuality,
            referenceMaxFitError, referenceMinSampleCount, referenceMinCoverageDeg);
        var measuredQualityFailure = EvaluateQuality(qualityB, measuredRole, requireQualityKnown,
            maxFitError, minSampleCount, minCoverageDeg);
        var qualityFailure = referenceQualityFailure ?? measuredQualityFailure;
        var qualityOk = qualityFailure is null;
        var (uncertaintyA, uncertaintySourceA) = ResolveCenterUncertainty(qualityA, referenceFrameScale);
        var (uncertaintyB, uncertaintySourceB) = ResolveCenterUncertainty(qualityB, measuredFrameScale);
        double? centerUncertainty = uncertaintyA is { } ua && uncertaintyB is { } ub ? Math.Sqrt(ua * ua + ub * ub) : null;
        var uncertaintyAvailable = centerUncertainty.HasValue;
        var uncertaintySource = !uncertaintyAvailable ? "unavailable"
            : uncertaintySourceA == uncertaintySourceB ? uncertaintySourceA : "mixed";
        double? offsetStdDevX = qualityA?.CenterStdDevX is { } xA && qualityB?.CenterStdDevX is { } xB
            ? Math.Sqrt(xA * referenceFrameScale * xA * referenceFrameScale + xB * measuredFrameScale * xB * measuredFrameScale) : null;
        double? offsetStdDevY = qualityA?.CenterStdDevY is { } yA && qualityB?.CenterStdDevY is { } yB
            ? Math.Sqrt(yA * referenceFrameScale * yA * referenceFrameScale + yB * measuredFrameScale * yB * measuredFrameScale) : null;
        double? referenceRadiusUncertainty = qualityA?.RadiusStdDev is { } rA ? rA * referenceFrameScale : null;
        double? measuredRadiusUncertainty = qualityB?.RadiusStdDev is { } rB ? rB * measuredFrameScale : null;
        var uncertaintyOk = maxCenterUncertainty <= 0 || centerUncertainty is { } u && u <= maxCenterUncertainty;
        var offsetUpperBound = distance + (centerUncertainty ?? 0);
        double selectedValue, selectedUpperBound;
        if (eccentricityMode == "diametral")
        {
            selectedValue = 2 * distance;
            selectedUpperBound = 2 * offsetUpperBound;
        }
        else if (eccentricityMode == "coaxial")
        {
            selectedValue = axisCoaxiality;
            selectedUpperBound = 2 * (axisRadialOffset + (centerUncertainty ?? 0));
        }
        else
        {
            selectedValue = distance;
            selectedUpperBound = offsetUpperBound;
        }
        var toleranceEnabled = limit > 0;
        var within = toleranceEnabled && selectedUpperBound <= limit + 1e-9 && qualityOk && uncertaintyOk;
        var evaluationState = !toleranceEnabled ? "not-evaluated"
            : !qualityOk ? "quality-insufficient"
            : !uncertaintyOk ? "uncertainty-exceeded"
            : within ? "pass" : "fail";
        var reason = !toleranceEnabled ? "not-evaluated"
            : !qualityOk ? qualityFailure!
            : !uncertaintyOk ? "center-uncertainty-exceeded"
            : within ? "ok" : eccentricityMode == "coaxial" ? "axis-coaxiality-exceeded" : "center-distance-exceeded";
        // 参考圆是基准：centerOffset = measured - reference。图像 y 向下，Atan2(dy,dx) 的正角在屏幕上顺时针。
        var angle = Math.Atan2(offset.Y, offset.X) * 180 / Math.PI;
        var offsetDirectionDeg = NormalizeAngle360(angle);
        var directionDefined = distance > 1e-12;
        var offsetUnitX = directionDefined ? offset.X / distance : 0;
        var offsetUnitY = directionDefined ? offset.Y / distance : 0;
        var referenceQualityOk = referenceQualityFailure is null;
        var measuredQualityOk = measuredQualityFailure is null;
        var angleDirectionText = "image-y-down; positive atan2 angle is clockwise on screen";
        var diag = CoordinateValidation.Diagnostics(Type,
            ("centerDistance", distance), ("diametralOffset", 2 * distance), ("eccentricity", distance),
            ("concentricity", 2 * distance), ("eccentricityMode", eccentricityMode),
            ("measuredValue", selectedValue), ("toleranceUpperBound", selectedUpperBound),
            ("offsetAngleDeg", angle), ("offsetDirectionDeg", offsetDirectionDeg),
            ("directionDefined", directionDefined), ("offsetUnitX", offsetUnitX), ("offsetUnitY", offsetUnitY),
            ("angleDirection", angleDirectionText), ("angleMathDeg", -angle),
            ("centerUncertaintyPx", centerUncertainty), ("offsetUpperBound", offsetUpperBound),
            ("uncertaintyAvailable", uncertaintyAvailable), ("uncertaintySource", uncertaintySource),
            ("referenceCenterUncertainty", uncertaintyA), ("measuredCenterUncertainty", uncertaintyB),
            ("maxCenterUncertainty", maxCenterUncertainty), ("uncertaintyOk", uncertaintyOk),
            ("deltaX", offset.X), ("deltaY", offset.Y), ("referenceCircle", referenceRole),
            ("measuredCircle", measuredRole), ("referenceCenterX", referenceCenter.X), ("referenceCenterY", referenceCenter.Y),
            ("measuredCenterX", measuredCenter.X), ("measuredCenterY", measuredCenter.Y),
            ("referenceRadius", mappedA.Radius), ("measuredRadius", mappedB.Radius),
            ("coordinateTransformApplied", referenceTransform is not null || measuredTransform is not null),
            ("referenceTransformApplied", referenceTransform is not null), ("measuredTransformApplied", measuredTransform is not null),
            ("comparisonFrame", comparisonFrame), ("comparisonUnit", comparisonUnit),
            ("referenceFrameScale", referenceFrameScale), ("measuredFrameScale", measuredFrameScale),
            ("axisSource", axisSource), ("axisDirectionDeg", axisDirectionDegValue),
            ("axisUnitX", axisUnitX), ("axisUnitY", axisUnitY), ("axisSignedOffset", axisSignedOffset),
            ("axisRadialOffset", axisRadialOffset), ("axisAlongOffset", axisAlongOffset), ("axisCoaxiality", axisCoaxiality),
            ("referenceAxisOffset", referenceAxisOffset), ("measuredAxisOffset", measuredAxisOffset),
            ("maxCenterDistance", limit), ("toleranceEnabled", toleranceEnabled),
            ("requireQualityKnown", requireQualityKnown), ("requireReferenceQuality", requireReferenceQuality),
            ("referenceQualityOk", referenceQualityOk), ("referenceQualityReason", referenceQualityFailure ?? "ok"),
            ("measuredQualityOk", measuredQualityOk), ("measuredQualityReason", measuredQualityFailure ?? "ok"),
            ("maxFitError", maxFitError), ("minSampleCount", minSampleCount), ("minCoverageDeg", minCoverageDeg),
            ("maxReferenceFitError", maxReferenceFitError), ("minReferenceSampleCount", minReferenceSampleCount),
            ("minReferenceCoverageDeg", minReferenceCoverageDeg),
            ("fitErrorA", qualityA?.FitError), ("fitErrorB", qualityB?.FitError),
            ("sampleCountA", qualityA?.SampleCount), ("sampleCountB", qualityB?.SampleCount),
            ("coverageDegA", qualityA?.CoverageDeg), ("coverageDegB", qualityB?.CoverageDeg),
            ("evaluationState", evaluationState), ("reason", reason), ("withinTolerance", within));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["centerDistance"] = VisionValue.Double(distance), ["diametralOffset"] = VisionValue.Double(2 * distance),
            ["eccentricity"] = VisionValue.Double(distance), ["concentricity"] = VisionValue.Double(2 * distance),
            ["eccentricityMode"] = VisionValue.String(eccentricityMode),
            ["measuredValue"] = VisionValue.Double(selectedValue),
            ["toleranceBasis"] = VisionValue.String(eccentricityMode), ["toleranceLimit"] = VisionValue.Double(limit),
            ["toleranceUpperBound"] = VisionValue.Double(selectedUpperBound),
            ["centerOffset"] = VisionValue.Point(offset), ["deltaX"] = VisionValue.Double(offset.X), ["deltaY"] = VisionValue.Double(offset.Y),
            ["offsetX"] = VisionValue.Double(offset.X), ["offsetY"] = VisionValue.Double(offset.Y),
            ["offsetDistance"] = VisionValue.Double(distance), ["offsetAngleDeg"] = VisionValue.Double(angle),
            ["offsetDirectionDeg"] = VisionValue.Double(offsetDirectionDeg),
            ["offsetUnitX"] = VisionValue.Double(offsetUnitX), ["offsetUnitY"] = VisionValue.Double(offsetUnitY),
            ["directionDefined"] = VisionValue.Boolean(directionDefined),
            ["referenceCircle"] = VisionValue.String(referenceRole), ["measuredCircle"] = VisionValue.String(measuredRole),
            ["referenceCenter"] = VisionValue.Point(referenceCenter), ["measuredCenter"] = VisionValue.Point(measuredCenter),
            ["referenceRadius"] = VisionValue.Double(mappedA.Radius), ["measuredRadius"] = VisionValue.Double(mappedB.Radius),
            ["unit"] = VisionValue.String(comparisonUnit),
            ["coordinateTransformApplied"] = VisionValue.Boolean(referenceTransform is not null || measuredTransform is not null),
            ["referenceTransformApplied"] = VisionValue.Boolean(referenceTransform is not null),
            ["measuredTransformApplied"] = VisionValue.Boolean(measuredTransform is not null),
            ["comparisonFrame"] = VisionValue.String(comparisonFrame), ["comparisonUnit"] = VisionValue.String(comparisonUnit),
            ["referenceFrameScale"] = VisionValue.Double(referenceFrameScale), ["measuredFrameScale"] = VisionValue.Double(measuredFrameScale),
            ["axisSource"] = VisionValue.String(axisSource), ["axisDirectionDeg"] = VisionValue.Double(axisDirectionDegValue),
            ["axisDirectionUnitX"] = VisionValue.Double(axisUnitX), ["axisDirectionUnitY"] = VisionValue.Double(axisUnitY),
            ["axisSignedOffset"] = VisionValue.Double(axisSignedOffset), ["axisRadialOffset"] = VisionValue.Double(axisRadialOffset),
            ["axisAlongOffset"] = VisionValue.Double(axisAlongOffset), ["axisCoaxiality"] = VisionValue.Double(axisCoaxiality),
            ["referenceAxisOffset"] = VisionValue.Double(referenceAxisOffset), ["measuredAxisOffset"] = VisionValue.Double(measuredAxisOffset),
            ["angleDirection"] = VisionValue.String(angleDirectionText),
            ["angleMathDeg"] = VisionValue.Double(-angle),
            ["centerUncertaintyPx"] = VisionValue.Double(centerUncertainty ?? 0),
            ["uncertaintyAvailable"] = VisionValue.Boolean(uncertaintyAvailable),
            ["uncertaintySource"] = VisionValue.String(uncertaintySource),
            ["referenceCenterUncertainty"] = VisionValue.Double(uncertaintyA ?? 0),
            ["measuredCenterUncertainty"] = VisionValue.Double(uncertaintyB ?? 0),
            ["offsetUpperBound"] = VisionValue.Double(offsetUpperBound),
            ["uncertaintyOk"] = VisionValue.Boolean(uncertaintyOk),
            ["withinTolerance"] = VisionValue.Boolean(within), ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled),
            ["qualityStatusA"] = VisionValue.String(qualityA is null ? "unknown" : "known"),
            ["qualityStatusB"] = VisionValue.String(qualityB is null ? "unknown" : "known"),
            ["referenceQualityStatus"] = VisionValue.String(qualityA is null ? "unknown" : "known"),
            ["measuredQualityStatus"] = VisionValue.String(qualityB is null ? "unknown" : "known"),
            ["referenceQualityOk"] = VisionValue.Boolean(referenceQualityOk),
            ["measuredQualityOk"] = VisionValue.Boolean(measuredQualityOk),
            ["referenceQualityReason"] = VisionValue.String(referenceQualityFailure ?? "ok"),
            ["measuredQualityReason"] = VisionValue.String(measuredQualityFailure ?? "ok"),
            ["evaluationState"] = VisionValue.String(evaluationState), ["reason"] = VisionValue.String(reason),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (offsetStdDevX is { } stdX) outputs["offsetStdDevX"] = VisionValue.Double(stdX);
        if (offsetStdDevY is { } stdY) outputs["offsetStdDevY"] = VisionValue.Double(stdY);
        if (referenceRadiusUncertainty is { } radiusUncertaintyA) outputs["referenceRadiusUncertainty"] = VisionValue.Double(radiusUncertaintyA);
        if (measuredRadiusUncertainty is { } radiusUncertaintyB) outputs["measuredRadiusUncertainty"] = VisionValue.Double(radiusUncertaintyB);
        if (qualityA?.FitError is { } errorA) outputs["fitErrorA"] = VisionValue.Double(errorA);
        if (qualityB?.FitError is { } errorB) outputs["fitErrorB"] = VisionValue.Double(errorB);
        if (qualityA?.SampleCount is { } countA) outputs["sampleCountA"] = VisionValue.Integer(countA);
        if (qualityB?.SampleCount is { } countB) outputs["sampleCountB"] = VisionValue.Integer(countB);
        if (qualityA?.CoverageDeg is { } coverageA) outputs["coverageDegA"] = VisionValue.Double(coverageA);
        if (qualityB?.CoverageDeg is { } coverageB) outputs["coverageDegB"] = VisionValue.Double(coverageB);
        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["centerDistance"] = distance, ["diametralOffset"] = 2 * distance, ["eccentricity"] = distance,
                ["concentricity"] = 2 * distance, ["eccentricityMode"] = eccentricityMode,
                ["measuredValue"] = selectedValue, ["toleranceUpperBound"] = selectedUpperBound,
                ["unit"] = comparisonUnit,
                ["offsetX"] = offset.X, ["offsetY"] = offset.Y, ["offsetDistance"] = distance,
                ["offsetDirectionDeg"] = offsetDirectionDeg, ["directionDefined"] = directionDefined,
                ["offsetAngleDeg"] = angle, ["referenceCircle"] = referenceRole, ["measuredCircle"] = measuredRole,
                ["referenceRadius"] = mappedA.Radius, ["measuredRadius"] = mappedB.Radius,
                ["comparisonFrame"] = comparisonFrame, ["comparisonUnit"] = comparisonUnit,
                ["referenceTransformApplied"] = referenceTransform is not null,
                ["measuredTransformApplied"] = measuredTransform is not null,
                ["axisSource"] = axisSource, ["axisDirectionDeg"] = axisDirectionDegValue,
                ["axisRadialOffset"] = axisRadialOffset, ["axisAlongOffset"] = axisAlongOffset,
                ["axisCoaxiality"] = axisCoaxiality,
                ["angleDirection"] = angleDirectionText,
                ["angleMathDeg"] = -angle, ["centerUncertaintyPx"] = centerUncertainty,
                ["uncertaintyAvailable"] = uncertaintyAvailable, ["uncertaintySource"] = uncertaintySource,
                ["offsetUpperBound"] = offsetUpperBound, ["uncertaintyOk"] = uncertaintyOk,
                ["withinTolerance"] = within, ["toleranceEnabled"] = toleranceEnabled,
                ["qualityStatusA"] = qualityA is null ? "unknown" : "known",
                ["qualityStatusB"] = qualityB is null ? "unknown" : "known",
                ["referenceQualityOk"] = referenceQualityOk, ["measuredQualityOk"] = measuredQualityOk,
                ["referenceQualityReason"] = referenceQualityFailure ?? "ok",
                ["measuredQualityReason"] = measuredQualityFailure ?? "ok",
                ["evaluationState"] = evaluationState, ["reason"] = reason, ["diagnostics"] = diag
            },
            [ToleranceGeometry.Segment("circle-centre-offset", new(referenceCenter, measuredCenter))]));
    }

    /// <summary>上游圆拟合的可选质量证据：缺省表示调用方没有提供，不等于质量合格。</summary>
    private sealed record FitQuality(double? FitError, int? SampleCount, double? CoverageDeg,
        double? CenterStdDevX = null, double? CenterStdDevY = null, double? CenterStdDev = null,
        double? CenterUncertainty = null, double? RadiusStdDev = null);

    private static void ValidateCircle(VisionCircle circle, string port)
    {
        if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y) || !double.IsFinite(circle.Radius)
            || Math.Abs(circle.X) > 100_000_000 || Math.Abs(circle.Y) > 100_000_000 || Math.Abs(circle.Radius) > 100_000_000)
            throw new InvalidOperationException($"measure.concentricity {port} must be finite within +/-100000000 px.");
        if (circle.Radius <= 0)
            throw new InvalidOperationException($"measure.concentricity {port} radius must be positive.");
    }

    private static (VisionCircle Circle, double Scale) MapCircle(VisionCircle circle, VisionTransform2D? transform)
    {
        if (transform is null) return (circle, 1d);
        var center = transform.Apply(new VisionPoint2D(circle.X, circle.Y));
        var px = transform.Apply(new VisionPoint2D(circle.X + 1, circle.Y));
        var py = transform.Apply(new VisionPoint2D(circle.X, circle.Y + 1));
        var sx = MeasurementMath.Hypot(px.X - center.X, px.Y - center.Y);
        var sy = MeasurementMath.Hypot(py.X - center.X, py.Y - center.Y);
        var scale = Math.Sqrt(sx * sy);
        if (!double.IsFinite(scale) || scale <= 0 || !double.IsFinite(center.X) || !double.IsFinite(center.Y))
            throw new InvalidOperationException("measure.concentricity circle transform produced a non-finite or degenerate mapping.");
        var mapped = new VisionCircle(center.X, center.Y, circle.Radius * scale);
        ValidateCircle(mapped, "mapped circle");
        return (mapped, scale);
    }

    private static double NormalizeAngle360(double angle)
    {
        var value = angle % 360;
        return value < 0 ? value + 360 : value;
    }

    private static double StricterUpperLimit(double first, double second)
    {
        if (first <= 0) return second;
        if (second <= 0) return first;
        return Math.Min(first, second);
    }

    private static string? EvaluateQuality(
        FitQuality? quality, string role, bool requireKnown,
        double maxFitError, int minSampleCount, double minCoverageDeg)
    {
        if (quality is null) return requireKnown ? "quality-unknown:" + role : null;
        if (maxFitError > 0)
        {
            if (quality.FitError is not { } fitError) return "quality-unknown:" + role;
            if (fitError > maxFitError + 1e-12) return "quality-insufficient:" + role;
        }
        if (minSampleCount > 0)
        {
            if (quality.SampleCount is not { } sampleCount) return "quality-unknown:" + role;
            if (sampleCount < minSampleCount) return "quality-insufficient:" + role;
        }
        if (minCoverageDeg > 0)
        {
            if (quality.CoverageDeg is not { } coverageDeg) return "quality-unknown:" + role;
            if (coverageDeg < minCoverageDeg) return "quality-insufficient:" + role;
        }
        return null;
    }

    private static (double? Value, string Source) ResolveCenterUncertainty(FitQuality? quality, double frameScale)
    {
        if (quality is null) return (null, "unavailable");
        if (quality.CenterStdDevX is { } stdX && quality.CenterStdDevY is { } stdY)
            return (Math.Sqrt(stdX * stdX + stdY * stdY) * frameScale, "quality-center-stddev");
        if (quality.CenterStdDev is { } std) return (std * frameScale, "quality-center-stddev");
        if (quality.CenterUncertainty is { } uncertainty) return (uncertainty * frameScale, "quality-center-stddev");
        if (quality.FitError is { } fitError)
        {
            var coverage = quality.CoverageDeg ?? 360;
            var lever = Math.Max(1e-9, 1 - Math.Cos(Math.Max(1e-9, coverage / 2 * Math.PI / 180)));
            return (fitError / lever * frameScale, "quality-fit-error-coverage");
        }
        return (null, "unavailable");
    }

    private static FitQuality? ReadFirstQuality(NodeExecutionContext context, string label, params string[] ports)
    {
        foreach (var port in ports)
            if (context.TryGetValue(port, out _)) return ReadQuality(context, label, port);
        return null;
    }

    private static FitQuality? ReadQuality(NodeExecutionContext context, string label, string port)
    {
        if (!context.TryGetValue(port, out var value)) return null;
        var json = value.Require<string>(port);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"{label} quality '{port}' must be a JSON object with fitError/sampleCount/coverageDeg.");
            double? fitError = null; int? sampleCount = null; double? coverageDeg = null;
            double? centerStdDevX = null; double? centerStdDevY = null; double? centerStdDev = null;
            double? centerUncertainty = null; double? radiusStdDev = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var key = property.Name;
                if (key.Equals("fitError", StringComparison.OrdinalIgnoreCase) || key.Equals("rmsError", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("residualPx", StringComparison.OrdinalIgnoreCase) || key.Equals("inlierResidualRms", StringComparison.OrdinalIgnoreCase))
                    fitError = property.Value.GetDouble();
                else if (key.Equals("sampleCount", StringComparison.OrdinalIgnoreCase) || key.Equals("inlierCount", StringComparison.OrdinalIgnoreCase))
                    sampleCount = property.Value.GetInt32();
                else if (key.Equals("coverageDeg", StringComparison.OrdinalIgnoreCase))
                    coverageDeg = property.Value.GetDouble();
                else if (key.Equals("centerStdDevX", StringComparison.OrdinalIgnoreCase))
                    centerStdDevX = property.Value.GetDouble();
                else if (key.Equals("centerStdDevY", StringComparison.OrdinalIgnoreCase))
                    centerStdDevY = property.Value.GetDouble();
                else if (key.Equals("centerStdDev", StringComparison.OrdinalIgnoreCase) || key.Equals("centerStdDevPx", StringComparison.OrdinalIgnoreCase))
                    centerStdDev = property.Value.GetDouble();
                else if (key.Equals("centerUncertaintyPx", StringComparison.OrdinalIgnoreCase) || key.Equals("centerUncertainty", StringComparison.OrdinalIgnoreCase))
                    centerUncertainty = property.Value.GetDouble();
                else if (key.Equals("radiusStdDev", StringComparison.OrdinalIgnoreCase) || key.Equals("radiusUncertainty", StringComparison.OrdinalIgnoreCase))
                    radiusStdDev = property.Value.GetDouble();
            }
            if (fitError is < 0 || sampleCount is < 0 || coverageDeg is < 0 or > 360
                || centerStdDevX is < 0 || centerStdDevY is < 0 || centerStdDev is < 0
                || centerUncertainty is < 0 || radiusStdDev is < 0)
                throw new InvalidOperationException($"{label} quality '{port}' has out-of-range values.");
            return new FitQuality(fitError, sampleCount, coverageDeg,
                centerStdDevX, centerStdDevY, centerStdDev, centerUncertainty, radiusStdDev);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{label} quality '{port}' is not valid JSON: {ex.Message}");
        }
    }
}

public sealed class RoundnessNode : IVisionNodeExecutor
{
    public string Type => "measure.roundness";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var coverageLimit = node.GetDouble("minCoverageDeg", 270);
        if (!double.IsFinite(coverageLimit) || coverageLimit is < 0 or > 360) throw new InvalidOperationException("Minimum angular coverage must be 0..360 degrees.");
        var maxDeviation = node.GetDouble("maxDeviation", 0);
        if (!double.IsFinite(maxDeviation) || maxDeviation < 0)
            throw new InvalidOperationException("measure.roundness maxDeviation must be finite and >= 0 (0 disables the tolerance).");
        var maxAngularGapDeg = node.GetDouble("maxAngularGapDeg", 0);
        var minPointsPerSector = node.GetInt("minPointsPerSector", 0);
        var maxRobustShift = node.GetDouble("maxRobustShift", 0);
        if (!double.IsFinite(maxAngularGapDeg) || maxAngularGapDeg is < 0 or > 360 ||
            minPointsPerSector is < 0 or > 100000 ||
            !double.IsFinite(maxRobustShift) || maxRobustShift < 0)
            throw new InvalidOperationException("measure.roundness sampling/robustness gates are invalid (0 disables each).");
        var points = ToleranceGeometry.Select(context, node);
        if (points.Distinct().Count() < 6) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));
        var mx = points.Average(p => p.X); var my = points.Average(p => p.Y);
        var xx = points.Sum(p => (p.X - mx) * (p.X - mx)); var yy = points.Sum(p => (p.Y - my) * (p.Y - my)); var xy = points.Sum(p => (p.X - mx) * (p.Y - my));
        if (xx * yy - xy * xy <= (xx + yy) * (xx + yy) * 1e-12) throw new InvalidOperationException("Circle samples are collinear or ill-conditioned.");
        var circle = JLVisionPointFitting.Circle(points); ToleranceGeometry.Finite(circle.X, circle.Y, circle.Radius);
        var angles = points.Select(p => Math.Atan2(p.Y - circle.Y, p.X - circle.X) * 180 / Math.PI).Order().ToArray();
        var gap = angles[0] + 360 - angles[^1]; for (var i = 1; i < angles.Length; i++) gap = Math.Max(gap, angles[i] - angles[i - 1]);
        var coverage = 360 - gap;
        if (coverage + 1e-8 < coverageLimit)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-angular-coverage", new() { ["coverageDeg"] = VisionValue.Double(coverage) }, nodeType: Type));

        // 总覆盖够不代表采样均匀：8 个 45° 扇区里只要出现空洞，径向残差就会被少数弧段支配。
        var sectorCounts = new int[8];
        foreach (var angle in angles)
        {
            var normalized = ((angle % 360) + 360) % 360;
            var sector = Math.Min(7, (int)Math.Floor(normalized / 45));
            sectorCounts[sector]++;
        }
        var minSectorPointCount = sectorCounts.Min();
        var emptySectorCount = sectorCounts.Count(count => count == 0);
        var meanAngularStepDeg = angles.Length > 1 ? coverage / (angles.Length - 1) : 0;
        var samplingUniformityOk =
            (maxAngularGapDeg <= 0 && minPointsPerSector <= 0) ||
            ((maxAngularGapDeg <= 0 || gap <= maxAngularGapDeg + 1e-9) &&
             (minPointsPerSector <= 0 || minSectorPointCount >= minPointsPerSector));
        if (!samplingUniformityOk)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "uneven-angular-sampling", new()
            {
                ["coverageDeg"] = VisionValue.Double(coverage),
                ["maxGapDeg"] = VisionValue.Double(gap),
                ["minSectorPointCount"] = VisionValue.Integer(minSectorPointCount),
                ["emptySectorCount"] = VisionValue.Integer(emptySectorCount)
            }, nodeType: Type));

        var radii = points.Select(p => MeasurementMath.Hypot(p.X - circle.X, p.Y - circle.Y)).ToArray();
        var minimum = radii.Min(); var maximum = radii.Max(); var rms = Math.Sqrt(radii.Average(v => (v - circle.Radius) * (v - circle.Radius)));
        cancellationToken.ThrowIfCancellationRequested();
        var deviation = maximum - minimum;
        var toleranceEnabled = maxDeviation > 0;
        var outOfRoundPct = circle.Radius > 1e-12 ? 100 * deviation / circle.Radius : 0;
        var relativeRms = circle.Radius > 1e-12 ? rms / circle.Radius : 0;
        if (circle.Radius < 1e-9)
            throw new InvalidOperationException("measure.roundness fitted circle radius is degenerate.");

        // 最小二乘圆对单个毛刺敏感：用 MAD 剔除离群点后再拟一次，两套结果的圆心/半径差就是放行风险。
        var robustCircle = RobustCircle(points, circle, out var robustSampleCount);
        var robustCenterShift = MeasurementMath.Hypot(robustCircle.X - circle.X, robustCircle.Y - circle.Y);
        var robustRadiusShift = Math.Abs(robustCircle.Radius - circle.Radius);
        var robustAgreement = maxRobustShift <= 0 || Math.Max(robustCenterShift, robustRadiusShift) <= maxRobustShift + 1e-9;
        var within = toleranceEnabled && deviation <= maxDeviation && robustAgreement;
        var resultReleasable = within && samplingUniformityOk && robustAgreement;
        var physicalCoverage = Math.Min(360, coverage + meanAngularStepDeg);
        var evaluationState = !toleranceEnabled ? "not-evaluated" : within ? "pass" : "fail";

        var peakOut = maximum - circle.Radius;
        var peakIn = circle.Radius - minimum;
        // 按角度排序的径向残差保留谐波形态（三瓣、偏心），避免只看到极差却无法复核。
        var radialResiduals = Enumerable.Range(0, points.Length)
            .Select(index =>
            {
                var radius = MeasurementMath.Hypot(points[index].X - circle.X, points[index].Y - circle.Y);
                var angleDeg = Math.Atan2(points[index].Y - circle.Y, points[index].X - circle.X) * 180 / Math.PI;
                return new
                {
                    Index = index,
                    AngleDeg = ((angleDeg % 360) + 360) % 360,
                    Radius = radius,
                    SignedResidual = radius - circle.Radius
                };
            })
            .OrderBy(item => item.AngleDeg)
            .ToArray();
        var radialResidualsJson = JsonSerializer.Serialize(radialResiduals.Select(item => new
        {
            index = item.Index,
            angleDeg = Math.Round(item.AngleDeg, 6),
            radius = Math.Round(item.Radius, 6),
            signedResidual = Math.Round(item.SignedResidual, 6)
        }));
        var diag = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", points.Length), ("coverageDeg", coverage),
            ("radius", circle.Radius), ("minRadius", minimum), ("maxRadius", maximum), ("deviation", deviation), ("rms", rms),
            ("outOfRoundPct", outOfRoundPct), ("relativeRms", relativeRms),
            ("peakOutward", peakOut), ("peakInward", peakIn), ("maxGapDeg", gap),
            ("minSectorPointCount", minSectorPointCount), ("emptySectorCount", emptySectorCount),
            ("meanAngularStepDeg", meanAngularStepDeg), ("samplingUniformityOk", samplingUniformityOk),
            ("robustCenterShift", robustCenterShift), ("robustRadiusShift", robustRadiusShift),
            ("robustSampleCount", robustSampleCount), ("robustAgreement", robustAgreement),
            ("resultReleasable", resultReleasable), ("maxDeviation", maxDeviation), ("withinTolerance", within),
            ("toleranceEnabled", toleranceEnabled), ("evaluationState", evaluationState),
            ("sampleCoverageDeg", coverage), ("physicalCoverageDeg", physicalCoverage),
            ("coverageDefinition", "sample points: 360-maxGap; physical: sample coverage + one mean angular step"),
            ("measurementDefinition", "image-sampled radial range; not a certified roundness instrument"),
            ("fitMethod", "leastSquares"), ("unit", "px"), ("radialResidualCount", radialResiduals.Length));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(points.Length), ["coverageDeg"] = VisionValue.Double(coverage),
                ["circle"] = VisionValue.Circle(circle), ["center"] = VisionValue.Point(new(circle.X, circle.Y)), ["radius"] = VisionValue.Double(circle.Radius),
                ["minRadius"] = VisionValue.Double(minimum), ["maxRadius"] = VisionValue.Double(maximum), ["deviation"] = VisionValue.Double(deviation),
                ["rms"] = VisionValue.Double(rms), ["outOfRoundPct"] = VisionValue.Double(outOfRoundPct), ["relativeRms"] = VisionValue.Double(relativeRms),
                ["maxGapDeg"] = VisionValue.Double(gap), ["minSectorPointCount"] = VisionValue.Integer(minSectorPointCount),
                ["emptySectorCount"] = VisionValue.Integer(emptySectorCount), ["meanAngularStepDeg"] = VisionValue.Double(meanAngularStepDeg),
                ["samplingUniformityOk"] = VisionValue.Boolean(samplingUniformityOk),
                ["robustCircle"] = VisionValue.Circle(robustCircle), ["robustCenterShift"] = VisionValue.Double(robustCenterShift),
                ["robustRadiusShift"] = VisionValue.Double(robustRadiusShift), ["robustSampleCount"] = VisionValue.Integer(robustSampleCount),
                ["robustAgreement"] = VisionValue.Boolean(robustAgreement), ["resultReleasable"] = VisionValue.Boolean(resultReleasable),
                ["fitMethod"] = VisionValue.String("leastSquares"), ["unit"] = VisionValue.String("px"),
                ["radialResidualsJson"] = VisionValue.String(radialResidualsJson),
                ["sampleCoverageDeg"] = VisionValue.Double(coverage), ["physicalCoverageDeg"] = VisionValue.Double(physicalCoverage),
                ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled), ["evaluationState"] = VisionValue.String(evaluationState),
                ["withinTolerance"] = VisionValue.Boolean(within), ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["deviation"] = deviation, ["rms"] = rms, ["outOfRoundPct"] = outOfRoundPct, ["relativeRms"] = relativeRms,
                ["peakOutward"] = peakOut, ["peakInward"] = peakIn,
                ["radius"] = circle.Radius, ["sampleCount"] = points.Length, ["coverageDeg"] = coverage,
                ["maxGapDeg"] = gap, ["minSectorPointCount"] = minSectorPointCount, ["emptySectorCount"] = emptySectorCount,
                ["meanAngularStepDeg"] = meanAngularStepDeg, ["samplingUniformityOk"] = samplingUniformityOk,
                ["robustCenterShift"] = robustCenterShift, ["robustRadiusShift"] = robustRadiusShift,
                ["robustSampleCount"] = robustSampleCount, ["robustAgreement"] = robustAgreement,
                ["resultReleasable"] = resultReleasable,
                ["withinTolerance"] = within, ["maxDeviation"] = maxDeviation, ["unit"] = "px",
                ["algorithmBackend"] = "jlvision", ["diagnostics"] = diag
            },
            [new("roundness-fit", VisionOverlayType.Circle, X: circle.X, Y: circle.Y, Radius: circle.Radius, Label: $"radial range={deviation:0.###}"),
             new("roundness-robust", VisionOverlayType.Circle, X: robustCircle.X, Y: robustCircle.Y, Radius: robustCircle.Radius, Label: "robust")]));
    }

    /// <summary>MAD 剔除离群点后重拟的对照圆，用于判断 LS 结果是否被单个毛刺拉动。</summary>
    private static VisionCircle RobustCircle(VisionPoint2D[] points, VisionCircle seed, out int inlierCount)
    {
        var residuals = points.Select(p => Math.Abs(MeasurementMath.Hypot(p.X - seed.X, p.Y - seed.Y) - seed.Radius))
            .OrderBy(value => value).ToArray();
        var median = residuals[residuals.Length / 2];
        var mad = residuals.Select(value => Math.Abs(value - median)).OrderBy(value => value).ToArray()[residuals.Length / 2];
        var threshold = Math.Max(3 * 1.4826 * mad, 1e-9);
        var inliers = points.Where(p => Math.Abs(MeasurementMath.Hypot(p.X - seed.X, p.Y - seed.Y) - seed.Radius) <= threshold).ToArray();
        if (inliers.Length < 3 || inliers.Length == points.Length)
        {
            inlierCount = inliers.Length;
            return seed;
        }
        inlierCount = inliers.Length;
        return JLVisionPointFitting.Circle(inliers);
    }
}
