using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 分割·轮廓·特征补全批的公共算量：ROI 构造、轮廓光栅化、凸包与凸性缺陷。
/// 这一批不引入新算法，做的是"数据形态"转换——所以实现重点是边界校验与坐标语义，
/// 而不是数学。
/// </summary>
internal static class RegionGapMath
{
    public const int MaxPolygonPoints = 1000;

    public static VisionRoiPoint[] PolygonPoints(string json)
    {
        if (json.Length > 2_097_152) throw new InvalidOperationException("Polygon JSON exceeds 2 MiB of text.");
        List<double[]>? data;
        try { data = JsonSerializer.Deserialize<List<double[]>>(json); }
        catch (JsonException ex) { throw new InvalidOperationException("Polygon points JSON must be an array of [x,y] pairs.", ex); }
        data ??= [];
        if (data.Count is < 3 or > MaxPolygonPoints)
            throw new InvalidOperationException($"A polygon needs 3..{MaxPolygonPoints} [x,y] pairs.");
        var points = new VisionRoiPoint[data.Count];
        for (var i = 0; i < data.Count; i++)
        {
            var pair = data[i];
            if (pair is null || pair.Length != 2) throw new InvalidOperationException("Polygon points JSON must be an array of [x,y] pairs.");
            if (!double.IsFinite(pair[0]) || !double.IsFinite(pair[1]) || Math.Abs(pair[0]) > 1e8 || Math.Abs(pair[1]) > 1e8)
                throw new InvalidOperationException("Polygon coordinates must be finite within +/-100000000 px.");
            points[i] = new VisionRoiPoint(pair[0], pair[1]);
        }
        return points;
    }

    /// <summary>多边形按质心缩放做近似外扩：Roi 没有轮廓偏置语义，这里只保证"方向正确、幅度近似"。</summary>
    public static VisionRoiPoint[] ScalePolygon(VisionRoiPoint[] points, double expand)
    {
        if (Math.Abs(expand) < 1e-9) return points;
        var cx = points.Average(p => p.X); var cy = points.Average(p => p.Y);
        var radius = points.Average(p => MeasurementMath.Hypot(p.X - cx, p.Y - cy));
        if (radius < 1e-6) return points;
        var scale = Math.Max(.05, (radius + expand) / radius);
        return points.Select(p => new VisionRoiPoint(cx + (p.X - cx) * scale, cy + (p.Y - cy) * scale)).ToArray();
    }

    public static void ValidatePolygon(VisionRoiPoint[] points)
    {
        if (points.Length is < 3 or > MaxPolygonPoints)
            throw new InvalidOperationException($"A polygon needs 3..{MaxPolygonPoints} points to match region.fromRoi's rasterization contract.");
        double twiceArea = 0;
        for (var i = 0; i < points.Length; i++)
        {
            var p = points[i];
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || Math.Abs(p.X) > 1e8 || Math.Abs(p.Y) > 1e8)
                throw new InvalidOperationException($"Polygon point {i} must be finite within +/-100000000 px.");
            var q = points[(i + 1) % points.Length];
            twiceArea += p.X * q.Y - q.X * p.Y;
        }
        if (!double.IsFinite(twiceArea) || Math.Abs(twiceArea) < 1e-6)
            throw new InvalidOperationException("Polygon points must enclose a finite non-zero area.");
    }

    public static VisionRegion RegionFromMask(Mat binary, CancellationToken cancellationToken)
    {
        var (components, _) = RegionFromMaskNode.BuildComponents(binary, cancellationToken);
        return new VisionRegion(binary.Width, binary.Height, components);
    }

    public static long RegionArea(VisionRegion region)
        => region.Components.Sum(component => component.Runs.Sum(run => (long)(run.EndColumn - run.StartColumn + 1)));

    /// <summary>Andrew 单调链凸包；返回逆时针、不重复首点的顶点序列。</summary>
    public static VisionPoint2D[] ConvexHull(IReadOnlyList<VisionPoint2D> points)
    {
        var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (sorted.Length < 3) return sorted;
        var hull = new List<VisionPoint2D>(sorted.Length * 2);
        static double Cross(VisionPoint2D o, VisionPoint2D a, VisionPoint2D b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        foreach (var point in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }
        var lower = hull.Count + 1;
        for (var i = sorted.Length - 2; i >= 0; i--)
        {
            var point = sorted[i];
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }
        hull.RemoveAt(hull.Count - 1);
        return hull.ToArray();
    }

    public static double PolygonArea(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count < 3) return 0;
        var area = 0.0;
        for (var i = 0; i < points.Count; i++)
        {
            var a = points[i]; var b = points[(i + 1) % points.Count];
            area += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(area) / 2;
    }

    /// <summary>扫描线查找首个非相邻边自交点；返回 null 表示无自交。可取消。</summary>
    public static (int First, int Second)? FindSelfIntersection(IReadOnlyList<VisionPoint2D> points, CancellationToken cancellationToken)
    {
        if (points.Count < 4) return null;
        var edges = new (int Index, double MinX, double MaxX, double MinY, double MaxY)[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            var a = points[i]; var b = points[(i + 1) % points.Count];
            edges[i] = (i, Math.Min(a.X, b.X), Math.Max(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y));
        }
        var ordered = Enumerable.Range(0, edges.Length)
            .OrderBy(index => edges[index].MinX)
            .ThenBy(index => edges[index].MinY)
            .ToArray();
        for (var position = 0; position < ordered.Length; position++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var i = ordered[position];
            var first = edges[i];
            for (var next = position + 1; next < ordered.Length; next++)
            {
                var j = ordered[next];
                var second = edges[j];
                if (second.MinX > first.MaxX) break;
                if (second.MinY > first.MaxY || second.MaxY < first.MinY) continue;
                if (j == i || j == (i + 1) % points.Count || i == (j + 1) % points.Count) continue;
                var a = points[i]; var b = points[(i + 1) % points.Count];
                var c = points[j]; var d = points[(j + 1) % points.Count];
                if (SegmentsIntersect(a, b, c, d)) return (i, j);
            }
        }
        return null;
    }

    private static bool SegmentsIntersect(VisionPoint2D a, VisionPoint2D b, VisionPoint2D c, VisionPoint2D d)
    {
        static double Cross(VisionPoint2D p, VisionPoint2D q, VisionPoint2D r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        static bool OnSegment(VisionPoint2D p, VisionPoint2D q, VisionPoint2D r)
            => Math.Abs(Cross(p, q, r)) < 1e-9 && r.X >= Math.Min(p.X, q.X) - 1e-9 && r.X <= Math.Max(p.X, q.X) + 1e-9
                && r.Y >= Math.Min(p.Y, q.Y) - 1e-9 && r.Y <= Math.Max(p.Y, q.Y) + 1e-9;
        var abC = Cross(a, b, c); var abD = Cross(a, b, d); var cdA = Cross(c, d, a); var cdB = Cross(c, d, b);
        return (abC * abD < 0 && cdA * cdB < 0) || OnSegment(a, b, c) || OnSegment(a, b, d) || OnSegment(c, d, a) || OnSegment(c, d, b);
    }

    /// <summary>点到多边形边界的最近距离（点在边界上时为 0）。</summary>
    public static double DistanceToBoundary(VisionPoint2D point, IReadOnlyList<VisionPoint2D> polygon)
    {
        var minimum = double.MaxValue;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i]; var b = polygon[(i + 1) % polygon.Count];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var lengthSquared = dx * dx + dy * dy;
            var t = lengthSquared > 1e-12 ? Math.Clamp(((point.X - a.X) * dx + (point.Y - a.Y) * dy) / lengthSquared, 0, 1) : 0;
            var distance = MeasurementMath.Hypot(point.X - (a.X + t * dx), point.Y - (a.Y + t * dy));
            if (distance < minimum) minimum = distance;
        }
        return minimum == double.MaxValue ? 0 : minimum;
    }
}
