using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class LineGeometryConvert
{
    public static LineGeometry FromCoordinateLine2D(VisionCoordinateLine2D line, bool infinite)
    {
        ValidatePoint2D(line.Start, "line2D.start");
        ValidatePoint2D(line.End, "line2D.end");
        CoordinateValidation.RequireFrameUnitMatch(line.Start.Frame, line.Start.Unit, line.End.Frame, line.End.Unit, "coordinate.transformLine");
        var start = new LineVec3(line.Start.X, line.Start.Y, 0);
        var end = new LineVec3(line.End.X, line.End.Y, 0);
        var delta = end - start;
        LineJsonParser.RequireDirection(delta, "line2D");
        return infinite
            ? LineGeometry.CreateInfinite(2, start, delta, delta.Length, line.Start.Frame, line.Start.Unit)
            : LineGeometry.CreateSegment(2, start, end, delta.Length, line.Start.Frame, line.Start.Unit);
    }

    public static LineGeometry FromCoordinateLine3D(VisionCoordinateLine3D line, bool infinite)
    {
        ValidatePoint3D(line.Start, "line3D.start");
        ValidatePoint3D(line.End, "line3D.end");
        if (!string.Equals(line.Start.Frame, line.End.Frame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformLine.frameMismatch: line3D start frame '{line.Start.Frame}' differs from end frame '{line.End.Frame}'.");
        if (!string.Equals(line.Start.Unit, line.End.Unit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformLine.unitMismatch: line3D start unit '{line.Start.Unit}' differs from end unit '{line.End.Unit}'.");
        var start = new LineVec3(line.Start.X, line.Start.Y, line.Start.Z);
        var end = new LineVec3(line.End.X, line.End.Y, line.End.Z);
        var delta = end - start;
        LineJsonParser.RequireDirection(delta, "line3D");
        return infinite
            ? LineGeometry.CreateInfinite(3, start, delta, delta.Length, line.Start.Frame, line.Start.Unit)
            : LineGeometry.CreateSegment(3, start, end, delta.Length, line.Start.Frame, line.Start.Unit);
    }

    public static LineGeometry FromParsedLineJson(ParsedLineJson parsed, string sourceFrame, string sourceUnit)
    {
        if (!string.IsNullOrEmpty(parsed.DeclaredFrame) && !string.Equals(parsed.DeclaredFrame, sourceFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformLine.frameMismatch: lineJson frame '{parsed.DeclaredFrame}' does not match transform sourceFrame '{sourceFrame}'.");
        if (!string.IsNullOrEmpty(parsed.DeclaredUnit) && !string.Equals(parsed.DeclaredUnit, sourceUnit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformLine.unitMismatch: lineJson unit '{parsed.DeclaredUnit}' does not match transform source unit '{sourceUnit}'.");
        return parsed.Geometry.WithFrameUnit(sourceFrame, sourceUnit);
    }

    public static bool InInterval(LineGeometry geometry, double t, double tolerance = 1e-9)
        => geometry.IsInfinite || (t >= -tolerance && t <= geometry.Length + tolerance);

    public static double ClampInterval(LineGeometry geometry, double t)
        => geometry.IsInfinite ? t : Math.Clamp(t, 0, geometry.Length);

    private static void ValidatePoint2D(VisionCoordinatePoint2D p, string label)
    {
        CoordinateValidation.RequireFrame(p.Frame, label + ".frame");
        CoordinateValidation.RequireUnit(p.Unit, label + ".unit", "mm", "cm", "m", "um", "in", "px");
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
            throw new InvalidOperationException($"coordinate.transformLine.invalidInput: {label} coordinates must be finite.");
    }

    private static void ValidatePoint3D(VisionCoordinatePoint3D p, string label)
    {
        CoordinateValidation.RequireFrame(p.Frame, label + ".frame");
        CoordinateValidation.RequireUnit(p.Unit, label + ".unit", "mm", "cm", "m", "um", "in");
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z))
            throw new InvalidOperationException($"coordinate.transformLine.invalidInput: {label} coordinates must be finite.");
    }
}
