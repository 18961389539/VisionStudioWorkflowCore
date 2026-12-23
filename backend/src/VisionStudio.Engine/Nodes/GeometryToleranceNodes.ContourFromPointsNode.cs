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
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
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
