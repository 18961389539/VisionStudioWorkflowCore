using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

internal static class LinePlaneParser
{
    public static PlaneGeometry ParsePlane(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidOperationException($"coordinate.transformLine.planeInvalid: planeJson is not valid JSON: {ex.Message}", ex); }
        using (doc) return ParsePlaneElement(doc.RootElement, "planeJson");
    }

    public static PlaneGeometry ParsePlaneElement(JsonElement el, string label)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"coordinate.transformLine.planeInvalid: {label} must be a JSON object.");
        var frame = LineJsonParser.OptionalString(el, "frame");
        var unit = LineJsonParser.OptionalString(el, "unit");
        LineVec3 normal;
        double offset;
        if (el.TryGetProperty("a", out _) || el.TryGetProperty("b", out _) || el.TryGetProperty("c", out _))
        {
            normal = new LineVec3(Require(el, "a", label), Require(el, "b", label), Require(el, "c", label));
            offset = Require(el, "d", label);
        }
        else if (el.TryGetProperty("nx", out _) || el.TryGetProperty("ny", out _) || el.TryGetProperty("nz", out _))
        {
            normal = new LineVec3(Require(el, "nx", label), Require(el, "ny", label), Require(el, "nz", label));
            offset = Require(el, "d", label);
        }
        else if (el.TryGetProperty("normal", out var normalEl))
        {
            var (n, dim) = LineJsonParser.ReadVector(normalEl, label + ".normal");
            if (dim != 3) throw new InvalidOperationException($"coordinate.transformLine.planeInvalid: {label}.normal must be a 3D vector [nx,ny,nz] or {{x,y,z}}.");
            normal = n;
            if (el.TryGetProperty("point", out var pointEl))
            {
                var (p, pDim) = LineJsonParser.ReadVector(pointEl, label + ".point");
                if (pDim != 3) throw new InvalidOperationException($"coordinate.transformLine.planeInvalid: {label}.point must be a 3D point [x,y,z] or {{x,y,z}}.");
                offset = -normal.Dot(p);
            }
            else if (el.TryGetProperty("d", out _)) offset = Require(el, "d", label);
            else throw new InvalidOperationException($"coordinate.transformLine.planeInvalid: {label} with normal must also provide point or d.");
        }
        else throw new InvalidOperationException($"coordinate.transformLine.planeInvalid: {label} must be {{a,b,c,d}}, {{nx,ny,nz,d}} or {{normal,point|d}}.");

        if (!normal.IsFinite || normal.Length < 1e-9)
            throw new InvalidOperationException($"coordinate.transformLine.planeInvalid: {label} plane normal length must be finite and >= 1e-9.");
        var length = normal.Length;
        return new PlaneGeometry(normal * (1 / length), offset / length, frame, unit);
    }

    private static double Require(JsonElement obj, string name, string label)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number || !prop.TryGetDouble(out var value) || !double.IsFinite(value))
            throw new InvalidOperationException($"coordinate.transformLine.planeInvalid: {label}.{name} must be a finite number.");
        return value;
    }
}
