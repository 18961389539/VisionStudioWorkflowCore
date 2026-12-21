using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record ParsedLineJson(LineGeometry Geometry, string? DeclaredFrame, string? DeclaredUnit);

internal static class LineJsonParser
{
    public static ParsedLineJson ParseLine(string json, string optionKind)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidOperationException($"coordinate.transformLine.invalidJson: lineJson is not valid JSON: {ex.Message}", ex); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("coordinate.transformLine.invalidJson: lineJson must be a JSON object.");
            var frame = OptionalString(root, "frame");
            var unit = OptionalString(root, "unit");
            var declaredDim = OptionalInt(root, "dimension");
            if (declaredDim is not (null or 2 or 3))
                throw new InvalidOperationException("coordinate.transformLine.lineInvalid: lineJson dimension must be 2 or 3.");
            var declaredKind = NormalizeKind(OptionalString(root, "kind"));
            var hasEndpoints = root.TryGetProperty("start", out var startEl) || root.TryGetProperty("end", out var endEl);
            var hasPointDirection = root.TryGetProperty("point", out var pointEl) || root.TryGetProperty("direction", out var directionEl);
            var hasStandard = root.TryGetProperty("standard", out var standardEl) || (root.TryGetProperty("a", out _) && root.TryGetProperty("b", out _) && root.TryGetProperty("c", out _));
            var hasPlanes = root.TryGetProperty("planes", out var planesEl);
            var formCount = (hasEndpoints ? 1 : 0) + (hasPointDirection ? 1 : 0) + (hasStandard ? 1 : 0) + (hasPlanes ? 1 : 0);
            if (formCount != 1)
                throw new InvalidOperationException("coordinate.transformLine.lineInvalid: lineJson must specify exactly one form: start+end, point+direction, 2D standard (a,b,c) or 3D planes[2].");

            var formInfinite = !hasEndpoints;
            if (declaredKind is not null && optionKind != "auto" && optionKind != declaredKind)
                throw new InvalidOperationException($"coordinate.transformLine.conflictingInputs: lineJson kind '{declaredKind}' conflicts with lineKind parameter '{optionKind}'.");
            if (declaredKind is null && optionKind == "segment" && formInfinite)
                throw new InvalidOperationException("coordinate.transformLine.lineInvalid: lineKind=segment requires start and end endpoints; point-direction and standard forms describe infinite lines.");
            var kind = declaredKind ?? (optionKind != "auto" ? optionKind : formInfinite ? "infiniteLine" : "segment");
            if (kind == "segment" && formInfinite)
                throw new InvalidOperationException("coordinate.transformLine.lineInvalid: a finite segment requires start and end endpoints, not point-direction/standard form.");

            LineGeometry geometry;
            if (hasEndpoints)
            {
                if (!root.TryGetProperty("start", out startEl) || !root.TryGetProperty("end", out endEl))
                    throw new InvalidOperationException("coordinate.transformLine.lineInvalid: lineJson endpoints form requires both start and end.");
                var (start, startDim) = ReadVector(startEl, "lineJson.start");
                var (end, endDim) = ReadVector(endEl, "lineJson.end");
                var dim = RequireConsistentDimension(declaredDim, startDim, endDim, "lineJson");
                var delta = end - start; var length = delta.Length;
                if (!double.IsFinite(length) || length < 1e-9)
                    throw new InvalidOperationException("coordinate.transformLine.directionInvalid: line direction vector length must be finite and >= 1e-9 (start and end must differ).");
                geometry = kind == "segment"
                    ? LineGeometry.CreateSegment(dim, start, end, length, "", "")
                    : LineGeometry.CreateInfinite(dim, start, delta, length, "", "");
            }
            else if (hasPointDirection)
            {
                if (!root.TryGetProperty("point", out pointEl) || !root.TryGetProperty("direction", out directionEl))
                    throw new InvalidOperationException("coordinate.transformLine.lineInvalid: lineJson point-direction form requires both point and direction.");
                var (point, pointDim) = ReadVector(pointEl, "lineJson.point");
                var (direction, dirDim) = ReadVector(directionEl, "lineJson.direction");
                var dim = RequireConsistentDimension(declaredDim, pointDim, dirDim, "lineJson");
                RequireDirection(direction, "lineJson.direction");
                geometry = LineGeometry.CreateInfinite(dim, point, direction, direction.Length, "", "");
            }
            else if (hasStandard)
            {
                if (declaredDim == 3)
                    throw new InvalidOperationException("coordinate.transformLine.lineInvalid: 3D standard form requires planes[2]; a,b,c is only valid for 2D lines.");
                double a, b, c;
                if (root.TryGetProperty("standard", out standardEl))
                {
                    if (standardEl.ValueKind == JsonValueKind.Array && standardEl.GetArrayLength() == 3)
                    {
                        a = Number(standardEl[0], "standard[0]"); b = Number(standardEl[1], "standard[1]"); c = Number(standardEl[2], "standard[2]");
                    }
                    else if (standardEl.ValueKind == JsonValueKind.Object)
                    {
                        a = RequireNumber(standardEl, "a"); b = RequireNumber(standardEl, "b"); c = RequireNumber(standardEl, "c");
                    }
                    else throw new InvalidOperationException("coordinate.transformLine.lineInvalid: standard must be [a,b,c] or {a,b,c}.");
                }
                else { a = RequireNumber(root, "a"); b = RequireNumber(root, "b"); c = RequireNumber(root, "c"); }
                geometry = FromStandard2D(a, b, c);
            }
            else geometry = FromPlanes(planesEl, declaredDim);

            if (declaredDim is { } expected && geometry.Dimension != expected)
                throw new InvalidOperationException($"coordinate.transformLine.lineInvalid: lineJson dimension={expected} does not match coordinate dimension {geometry.Dimension}.");
            return new ParsedLineJson(geometry, frame, unit);
        }
    }

    private static LineGeometry FromStandard2D(double a, double b, double c)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b) || !double.IsFinite(c))
            throw new InvalidOperationException("coordinate.transformLine.lineInvalid: standard form coefficients a,b,c must be finite.");
        var norm = double.Hypot(a, b);
        if (!double.IsFinite(norm) || norm < 1e-9)
            throw new InvalidOperationException("coordinate.transformLine.directionInvalid: standard form line normal length must be finite and >= 1e-9 (a and b cannot both be zero).");
        var foot = new LineVec3(-a * c / (norm * norm), -b * c / (norm * norm), 0);
        var direction = new LineVec3(-b, a, 0);
        return LineGeometry.CreateInfinite(2, foot, direction, norm, "", "");
    }

    private static LineGeometry FromPlanes(JsonElement planesEl, int? declaredDim)
    {
        if (declaredDim == 2)
            throw new InvalidOperationException("coordinate.transformLine.lineInvalid: planes[2] standard form is only valid for 3D lines.");
        if (planesEl.ValueKind != JsonValueKind.Array || planesEl.GetArrayLength() != 2)
            throw new InvalidOperationException("coordinate.transformLine.planeInvalid: lineJson planes must be an array of exactly two planes.");
        var p1 = LinePlaneParser.ParsePlaneElement(planesEl[0], "lineJson.planes[0]");
        var p2 = LinePlaneParser.ParsePlaneElement(planesEl[1], "lineJson.planes[1]");
        var direction = p1.Normal.Cross(p2.Normal);
        var d2 = direction.Dot(direction);
        if (!double.IsFinite(d2) || Math.Sqrt(d2) < 1e-12)
            throw new InvalidOperationException("coordinate.transformLine.directionInvalid: the two planes are parallel, so their intersection direction is undefined (normal cross product length must be >= 1e-12).");
        var k1 = -p1.Offset; var k2 = -p2.Offset;
        var point = (p2.Normal.Cross(direction) * k1 - p1.Normal.Cross(direction) * k2) * (1 / d2);
        return LineGeometry.CreateInfinite(3, point, direction, Math.Sqrt(d2), "", "");
    }

    private static int RequireConsistentDimension(int? declared, int a, int b, string label)
    {
        if (a != b) throw new InvalidOperationException($"coordinate.transformLine.lineInvalid: {label} mixes 2D and 3D coordinates ({a}D vs {b}D).");
        if (declared is { } d && d != a) throw new InvalidOperationException($"coordinate.transformLine.lineInvalid: {label} dimension={d} does not match coordinate dimension {a}.");
        return a;
    }

    public static void RequireDirection(LineVec3 vector, string label)
    {
        if (!vector.IsFinite || vector.Length < 1e-9)
            throw new InvalidOperationException($"coordinate.transformLine.directionInvalid: {label} vector length must be finite and >= 1e-9 (got {vector.Length:0.######e0}).");
    }

    public static (LineVec3 Value, int Dimension) ReadVector(JsonElement el, string label)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            var len = el.GetArrayLength();
            if (len is not (2 or 3)) throw new InvalidOperationException($"coordinate.transformLine.lineInvalid: {label} array must contain 2 or 3 numbers.");
            var x = Number(el[0], label + "[0]"); var y = Number(el[1], label + "[1]"); var z = len == 3 ? Number(el[2], label + "[2]") : 0;
            return (new LineVec3(x, y, z), len);
        }
        if (el.ValueKind == JsonValueKind.Object)
        {
            var hasZ = el.TryGetProperty("z", out var zEl);
            var x = RequireNumber(el, "x"); var y = RequireNumber(el, "y"); var z = hasZ ? Number(zEl, label + ".z") : 0;
            return (new LineVec3(x, y, z), hasZ ? 3 : 2);
        }
        throw new InvalidOperationException($"coordinate.transformLine.lineInvalid: {label} must be an array or {{x,y,z}} object.");
    }

    public static string? OptionalString(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString()?.Trim() : null;

    public static int? OptionalInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop)) return null;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var value))
            throw new InvalidOperationException($"coordinate.transformLine.lineInvalid: {name} must be an integer.");
        return value;
    }

    public static double Number(JsonElement el, string label)
    {
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var value) || !double.IsFinite(value))
            throw new InvalidOperationException($"coordinate.transformLine.lineInvalid: {label} must be a finite number.");
        return value;
    }

    public static double RequireNumber(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el))
            throw new InvalidOperationException($"coordinate.transformLine.lineInvalid: missing required numeric field '{name}'.");
        return Number(el, name);
    }

    private static string? NormalizeKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "segment" => "segment",
            "infiniteline" or "infinite" => "infiniteLine",
            _ => throw new InvalidOperationException($"coordinate.transformLine.lineKindInvalid: lineJson kind '{raw}' must be segment or infiniteLine.")
        };
    }
}
