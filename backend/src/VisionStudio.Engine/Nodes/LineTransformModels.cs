namespace VisionStudio.Engine.Nodes;

internal readonly record struct LineVec3(double X, double Y, double Z)
{
    public static LineVec3 operator +(LineVec3 a, LineVec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static LineVec3 operator -(LineVec3 a, LineVec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static LineVec3 operator *(LineVec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static LineVec3 operator -(LineVec3 a) => new(-a.X, -a.Y, -a.Z);
    public double Dot(LineVec3 other) => X * other.X + Y * other.Y + Z * other.Z;
    public LineVec3 Cross(LineVec3 other) => new(Y * other.Z - Z * other.Y, Z * other.X - X * other.Z, X * other.Y - Y * other.X);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
    public LineVec3 StructurallyZero(int dimension) => dimension == 2 ? new(X, Y, 0) : this;
}

internal sealed record LineGeometry(
    int Dimension,
    bool IsInfinite,
    LineVec3 Point,
    LineVec3 Direction,
    LineVec3 Start,
    LineVec3 End,
    double Length,
    double DirectionLength,
    string Frame,
    string Unit)
{
    public string Kind => IsInfinite ? "infiniteLine" : "segment";
    public bool IsSegment => !IsInfinite;
    public double MinT => IsInfinite ? double.NegativeInfinity : 0;
    public double MaxT => IsInfinite ? double.PositiveInfinity : Length;

    public static LineGeometry CreateSegment(int dimension, LineVec3 start, LineVec3 end, double directionLength, string frame, string unit)
    {
        var raw = end - start;
        var length = raw.Length;
        return new LineGeometry(dimension, false, start.StructurallyZero(dimension), (raw * (1 / length)).StructurallyZero(dimension),
            start.StructurallyZero(dimension), end.StructurallyZero(dimension), length, directionLength, frame, unit);
    }

    public static LineGeometry CreateInfinite(int dimension, LineVec3 point, LineVec3 rawDirection, double directionLength, string frame, string unit)
    {
        var direction = (rawDirection * (1 / rawDirection.Length)).StructurallyZero(dimension);
        var p = point.StructurallyZero(dimension);
        var foot = p - direction * p.Dot(direction);
        foot = foot.StructurallyZero(dimension);
        return new LineGeometry(dimension, true, foot, direction, foot, (foot + direction).StructurallyZero(dimension), 0, directionLength, frame, unit);
    }

    public LineGeometry WithFrameUnit(string frame, string unit) => this with { Frame = frame, Unit = unit };
}

internal sealed record LineTransformOptions(string LineKind, string OtherLineKind, double MinLength, string LineJson, string PlaneJson);

internal sealed record PlaneGeometry(LineVec3 Normal, double Offset, string? Frame, string? Unit)
{
    public double SignedDistance(LineVec3 point) => Normal.Dot(point) + Offset;
}

internal static class LineTransformOptionsReader
{
    public static LineTransformOptions Read(NodeDefinition node)
    {
        var rawKind = node.GetString("lineKind", "auto").Trim();
        var kind = rawKind.ToLowerInvariant() switch
        {
            "auto" => "auto",
            "segment" => "segment",
            "infiniteline" or "infinite" => "infiniteLine",
            _ => throw new InvalidOperationException($"coordinate.transformLine.lineKindInvalid: lineKind '{rawKind}' must be auto, segment or infiniteLine.")
        };
        var rawOtherKind = node.GetString("otherLineKind", "segment").Trim();
        var otherKind = rawOtherKind.ToLowerInvariant() switch
        {
            "auto" or "segment" => "segment",
            "infiniteline" or "infinite" => "infiniteLine",
            _ => throw new InvalidOperationException($"coordinate.transformLine.lineKindInvalid: otherLineKind '{rawOtherKind}' must be auto, segment or infiniteLine.")
        };
        var minLength = node.GetDouble("minLength", 0);
        if (!double.IsFinite(minLength) || minLength < 0)
            throw new InvalidOperationException("coordinate.transformLine.minLength must be finite and >= 0.");
        return new LineTransformOptions(kind, otherKind, minLength, node.GetString("lineJson", "").Trim(), node.GetString("planeJson", "").Trim());
    }
}
