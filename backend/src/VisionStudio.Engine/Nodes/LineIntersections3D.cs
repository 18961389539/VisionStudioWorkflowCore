namespace VisionStudio.Engine.Nodes;

internal static class LineIntersections3D
{
    public static LineLineResult LineLine(LineGeometry first, LineGeometry second)
    {
        var p1 = first.Point; var p2 = second.Point; var d1 = first.Direction; var d2 = second.Direction;
        var r = p2 - p1;
        var b = d1.Dot(d2);
        var d = d1.Dot(r);
        var e = d2.Dot(r);
        var denom = 1 - b * b;
        if (denom > 1e-12)
        {
            var t = (d - b * e) / denom;
            var s = (b * d - e) / denom;
            var q1 = p1 + d1 * t;
            var q2 = p2 + d2 * s;
            var distance = (q1 - q2).Length;
            if (LineGeometryConvert.InInterval(first, t) && LineGeometryConvert.InInterval(second, s))
            {
                if (distance <= 1e-9) return new LineLineResult([q1], "intersecting", 0);
                if (first.IsInfinite && second.IsInfinite) return new LineLineResult([], "skew", distance);
            }
            var bounded = CandidateDistance(first, second);
            if (first.IsInfinite && second.IsInfinite) return new LineLineResult([], "skew", distance);
            return new LineLineResult([], "disjoint", bounded);
        }

        var perpendicular = (r - d1 * r.Dot(d1)).Length;
        var parallelLines = perpendicular <= 1e-9;
        if (!first.IsSegment && !second.IsSegment)
            return new LineLineResult([], parallelLines ? "coincident" : "parallel", perpendicular);
        var best = CandidateDistance(first, second);
        if (parallelLines)
            return new LineLineResult([], best <= 1e-9 ? "coincident" : "disjoint", best);
        return new LineLineResult([], "parallel", best);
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
        return best;
    }

    private static double PointDistance(LineVec3 point, LineGeometry line)
    {
        if (line.IsInfinite)
        {
            var t = (point - line.Point).Dot(line.Direction);
            return (point - (line.Point + line.Direction * t)).Length;
        }
        var raw = (point - line.Start).Dot(line.Direction);
        var clamped = Math.Clamp(raw, 0, line.Length);
        return (point - (line.Start + line.Direction * clamped)).Length;
    }

    public static LineLineResult LinePlane(LineGeometry line, PlaneGeometry plane)
    {
        var signedDistance = plane.SignedDistance(line.Point);
        var along = plane.Normal.Dot(line.Direction);
        if (Math.Abs(along) < 1e-12)
            return Math.Abs(signedDistance) <= 1e-9
                ? new LineLineResult([], "contained", 0)
                : new LineLineResult([], "parallel", Math.Abs(signedDistance));
        var t = -signedDistance / along;
        if (LineGeometryConvert.InInterval(line, t))
            return new LineLineResult([line.Point + line.Direction * t], "intersecting", 0);
        var distance = Math.Min(Math.Abs(plane.SignedDistance(line.Start)), Math.Abs(plane.SignedDistance(line.End)));
        return new LineLineResult([], "disjoint", distance);
    }
}
