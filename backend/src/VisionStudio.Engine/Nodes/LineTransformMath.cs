using System.Collections.Immutable;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record LineTransformOutcome(LineGeometry Target, double WStart, double WEnd, double? ExcludedPoleT, string IntervalKind);

internal static class LineTransformMath
{
    public static LineTransformOutcome Transform2D(VisionTransform2D t, LineGeometry source)
    {
        if (source.IsSegment)
        {
            var wStart = t.H20 * source.Start.X + t.H21 * source.Start.Y + t.H22;
            var wEnd = t.H20 * source.End.X + t.H21 * source.End.Y + t.H22;
            if (!double.IsFinite(wStart) || !double.IsFinite(wEnd) || wStart == 0 || wEnd == 0 || Math.Sign(wStart) != Math.Sign(wEnd))
                throw new InvalidOperationException(
                    $"coordinate.transformLine.projectivePoleCrossing: the segment crosses the line at infinity (w={wStart:0.####e0}..{wEnd:0.####e0}); endpoint interpolation cannot represent the complete image. Split the line or use an affine transform.");
            var a = CoordinateValidation.RequireFinitePoint(t.Apply(new VisionPoint2D(source.Start.X, source.Start.Y)), "transformed line.start");
            var b = CoordinateValidation.RequireFinitePoint(t.Apply(new VisionPoint2D(source.End.X, source.End.Y)), "transformed line.end");
            var target = Build2DSegment(a, b, t.TargetFrame, t.TargetUnit);
            return new LineTransformOutcome(target, wStart, wEnd, null, "finite");
        }

        var point = source.Point;
        var direction = source.Direction;
        var w0 = t.H20 * point.X + t.H21 * point.Y + t.H22;
        var wd = t.H20 * direction.X + t.H21 * direction.Y;
        if (Math.Abs(w0) < 1e-12 && Math.Abs(wd) < 1e-12)
            throw new InvalidOperationException(
                $"coordinate.transformLine.projectivePoleCrossing: the infinite line maps to the line at infinity (w(t) is identically zero: w0={w0:0.####e0}, wd={wd:0.####e0}); it has no finite Euclidean image. Use an affine transform.");

        var transformed = new List<VisionPoint2D>(2);
        foreach (var tau in new[] { 0d, 1, -1, 2, -2, 0.5, 3 })
        {
            var w = w0 + wd * tau;
            if (Math.Abs(w) < 1e-12) continue;
            var candidate = CoordinateValidation.RequireFinitePoint(t.Apply(new VisionPoint2D(point.X + direction.X * tau, point.Y + direction.Y * tau)), "transformed line point");
            if (transformed.Count == 0 || double.Hypot(candidate.X - transformed[0].X, candidate.Y - transformed[0].Y) > 1e-9)
            {
                transformed.Add(candidate);
                if (transformed.Count == 2) break;
            }
        }
        if (transformed.Count < 2)
            throw new InvalidOperationException("coordinate.transformLine.projectivePoleCrossing: could not find two finite distinct points on the transformed infinite line.");
        var delta = new LineVec3(transformed[1].X - transformed[0].X, transformed[1].Y - transformed[0].Y, 0);
        var length = delta.Length;
        if (!double.IsFinite(length) || length < 1e-9)
            throw new InvalidOperationException("coordinate.transformLine produced a degenerate transformed line.");
        var line = LineGeometry.CreateInfinite(2, new LineVec3(transformed[0].X, transformed[0].Y, 0), delta, length, t.TargetFrame, t.TargetUnit);
        double? excludedPoleT = Math.Abs(wd) > 1e-12 ? -w0 / wd : null;
        return new LineTransformOutcome(line, w0, w0 + wd, excludedPoleT, excludedPoleT is null ? "unbounded" : "splitAtPole");
    }

    private static LineGeometry Build2DSegment(VisionPoint2D a, VisionPoint2D b, string frame, string unit)
    {
        var delta = new LineVec3(b.X - a.X, b.Y - a.Y, 0);
        var length = delta.Length;
        if (!double.IsFinite(length) || length < 1e-9)
            throw new InvalidOperationException("coordinate.transformLine produced a degenerate transformed line.");
        return LineGeometry.CreateSegment(2, new LineVec3(a.X, a.Y, 0), new LineVec3(b.X, b.Y, 0), length, frame, unit);
    }

    public static LineTransformOutcome Transform3D(VisionTransform3D t, LineGeometry source)
    {
        if (!string.Equals(source.Frame, t.SourceFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformLine.frameMismatch: line frame '{source.Frame}' does not match transform3D sourceFrame '{t.SourceFrame}'.");
        if (!string.Equals(source.Unit, t.Unit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformLine.unitMismatch: line unit '{source.Unit}' does not match transform3D unit '{t.Unit}'.");
        if (t.Matrix.Length != 16 || t.Matrix.Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException("coordinate.transformLine.matrixInvalid: transform3D.matrix must be a finite row-major 4x4 matrix.");
        var m = t.Matrix;
        LineVec3 Apply(LineVec3 p) => new(
            m[0] * p.X + m[1] * p.Y + m[2] * p.Z + m[3],
            m[4] * p.X + m[5] * p.Y + m[6] * p.Z + m[7],
            m[8] * p.X + m[9] * p.Y + m[10] * p.Z + m[11]);

        if (source.IsSegment)
        {
            var a = Apply(source.Start); var b = Apply(source.End);
            if (!a.IsFinite || !b.IsFinite) throw new InvalidOperationException("coordinate.transformLine produced a non-finite transformed line endpoint.");
            var delta = b - a; var length = delta.Length;
            if (!double.IsFinite(length) || length < 1e-9) throw new InvalidOperationException("coordinate.transformLine produced a degenerate transformed line.");
            return new LineTransformOutcome(LineGeometry.CreateSegment(3, a, b, length, t.TargetFrame, t.Unit), 1, 1, null, "finite");
        }

        var p0 = Apply(source.Point); var p1 = Apply(source.Point + source.Direction);
        if (!p0.IsFinite || !p1.IsFinite) throw new InvalidOperationException("coordinate.transformLine produced a non-finite transformed line point.");
        var direction = p1 - p0; var dirLength = direction.Length;
        if (!double.IsFinite(dirLength) || dirLength < 1e-9)
            throw new InvalidOperationException($"coordinate.transformLine.directionInvalid: transformed direction vector length must be finite and >= 1e-9 (got {dirLength:0.######e0}).");
        return new LineTransformOutcome(LineGeometry.CreateInfinite(3, p0, direction, dirLength, t.TargetFrame, t.Unit), 1, 1, null, "unbounded");
    }

    public static double AzimuthDeg(LineVec3 direction) => VisionTransform2D.NormalizeAngleDeg(Math.Atan2(direction.Y, direction.X) * 180.0 / Math.PI);
    public static double ElevationDeg(LineVec3 direction) => Math.Asin(Math.Clamp(direction.Z, -1, 1)) * 180.0 / Math.PI;

    public static double AngleBetweenDeg(LineVec3 a, LineVec3 b)
    {
        var dot = Math.Clamp(a.Dot(b), -1, 1);
        return Math.Acos(dot) * 180.0 / Math.PI;
    }

    public static ImmutableArray<double> TransformPoint2D(VisionTransform2D t, LineVec3 point)
    {
        var p = CoordinateValidation.RequireFinitePoint(t.Apply(new VisionPoint2D(point.X, point.Y)), "intersection point");
        return ImmutableArray.Create(p.X, p.Y, 0d);
    }
}
