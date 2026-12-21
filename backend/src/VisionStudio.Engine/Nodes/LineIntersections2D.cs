using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record LineLineResult(IReadOnlyList<LineVec3> Points, string Status, double Distance);

internal sealed record SourceHit(LineVec3 Point, double Parameter, int? ContourIndex = null, int? EdgeIndex = null);

internal sealed record SourceHitResult(IReadOnlyList<SourceHit> Hits, string Status);

internal static class LineIntersections2D
{
    private static double Cross2(LineVec3 a, LineVec3 b) => a.X * b.Y - a.Y * b.X;

    public static LineLineResult LineLine(LineGeometry first, LineGeometry second)
    {
        var p1 = first.Point; var p2 = second.Point; var d1 = first.Direction; var d2 = second.Direction;
        var qp = p2 - p1;
        var cross = Cross2(d1, d2);
        if (Math.Abs(cross) > 1e-12)
        {
            var t = Cross2(qp, d2) / cross;
            var s = Cross2(qp, d1) / cross;
            if (LineGeometryConvert.InInterval(first, t) && LineGeometryConvert.InInterval(second, s))
                return new LineLineResult([p1 + d1 * t], "intersecting", 0);
            return new LineLineResult([], "disjoint", CandidateDistance(first, second));
        }

        var perpendicular = Math.Abs(Cross2(qp, d1));
        var coincident = perpendicular <= 1e-9;
        if (!first.IsSegment && !second.IsSegment)
            return new LineLineResult([], coincident ? "coincident" : "parallel", perpendicular);
        var distance = CandidateDistance(first, second);
        if (coincident)
            return new LineLineResult([], distance <= 1e-9 ? "coincident" : "disjoint", distance);
        return new LineLineResult([], "parallel", distance);
    }

    private static double CandidateDistance(LineGeometry first, LineGeometry second)
    {
        var best = PointDistance(first.Point, second);
        if (first.IsSegment)
        {
            best = Math.Min(best, PointDistance(first.Start, second));
            best = Math.Min(best, PointDistance(first.End, second));
        }
        if (second.IsSegment)
        {
            best = Math.Min(best, PointDistance(second.Start, first));
            best = Math.Min(best, PointDistance(second.End, first));
        }
        if (!first.IsSegment || !second.IsSegment)
        {
            if (first.IsSegment)
                best = Math.Min(best, PerpendicularDistance(first.Start, second));
            else
                best = Math.Min(best, PerpendicularDistance(second.Point, first));
        }
        return best;
    }

    private static double PerpendicularDistance(LineVec3 point, LineGeometry line) => Math.Abs(Cross2(point - line.Point, line.Direction));

    private static double PointDistance(LineVec3 point, LineGeometry line)
    {
        if (line.IsInfinite)
        {
            var t = (point - line.Point).Dot(line.Direction);
            var projected = line.Point + line.Direction * t;
            return (point - projected).Length;
        }
        var raw = (point - line.Start).Dot(line.Direction);
        var clamped = Math.Clamp(raw, 0, line.Length);
        return (point - (line.Start + line.Direction * clamped)).Length;
    }

    public static SourceHitResult Circle(LineGeometry sourceLine, VisionCircle circle)
    {
        if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y) || !double.IsFinite(circle.Radius) || circle.Radius <= 0)
            throw new InvalidOperationException("coordinate.transformLine.invalidParameter: circle center must be finite and radius must be finite and > 0.");
        var center = new LineVec3(circle.X, circle.Y, 0);
        var p = sourceLine.Point; var d = sourceLine.Direction;
        var f = p - center;
        var b = f.Dot(d);
        var cc = f.Dot(f) - circle.Radius * circle.Radius;
        var disc = b * b - cc;
        var tolerance = 1e-12 * Math.Max(1, circle.Radius * circle.Radius);
        var hits = new List<SourceHit>(2);
        if (disc < -tolerance) return new SourceHitResult(hits, "disjoint");
        if (Math.Abs(disc) <= tolerance)
        {
            var t = -b;
            if (LineGeometryConvert.InInterval(sourceLine, t))
                hits.Add(new SourceHit(p + d * t, t));
            return new SourceHitResult(hits, hits.Count > 0 ? "tangent" : "disjoint");
        }
        var root = Math.Sqrt(disc);
        foreach (var t in new[] { -b - root, -b + root })
        {
            if (!LineGeometryConvert.InInterval(sourceLine, t)) continue;
            hits.Add(new SourceHit(p + d * t, t));
        }
        return new SourceHitResult(hits, hits.Count > 0 ? "intersecting" : "disjoint");
    }

    public static SourceHitResult Contour(LineGeometry sourceLine, IReadOnlyList<VisionContour> contours)
    {
        var hits = new List<SourceHit>();
        var p = sourceLine.Point; var d = sourceLine.Direction;
        for (var ci = 0; ci < contours.Count; ci++)
        {
            var contour = contours[ci];
            var points = contour?.Points;
            if (points is null || points.Count < 2) continue;
            var edgeCount = contour!.Closed ? points.Count : points.Count - 1;
            for (var ei = 0; ei < edgeCount; ei++)
            {
                var a = new LineVec3(points[ei].X, points[ei].Y, 0);
                var bPoint = points[(ei + 1) % points.Count];
                var e = new LineVec3(bPoint.X - a.X, bPoint.Y - a.Y, 0);
                var denom = Cross2(d, e);
                if (Math.Abs(denom) < 1e-12) continue;
                var qp = a - p;
                var t = Cross2(qp, e) / denom;
                var u = Cross2(qp, d) / denom;
                if (u < -1e-9 || u > 1 + 1e-9 || !LineGeometryConvert.InInterval(sourceLine, t)) continue;
                var hitPoint = p + d * t;
                if (hits.Any(existing => (existing.Point - hitPoint).Length <= 1e-7)) continue;
                hits.Add(new SourceHit(hitPoint, t, contour.Index, ei));
            }
        }
        return new SourceHitResult(hits, hits.Count > 0 ? "intersecting" : "disjoint");
    }
}
