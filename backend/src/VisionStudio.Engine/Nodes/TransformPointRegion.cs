using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

internal sealed record RegionCheck(bool Checked, bool Within, string Source, double? OutsideDistancePx, string? Detail);

internal static class TransformPointRegion
{
    public static RegionCheck Check(double calX, double calY, int width, int height, string regionJson)
    {
        var any = false;
        var within = true;
        double? outside = null;
        var sources = new List<string>();
        string? detail = null;
        if (width > 0 && height > 0)
        {
            any = true;
            sources.Add("calibrationImage");
            const double half = 0.5;
            var dx = calX < -half ? -half - calX : calX > width - half ? calX - (width - half) : 0;
            var dy = calY < -half ? -half - calY : calY > height - half ? calY - (height - half) : 0;
            if (dx > 0 || dy > 0)
            {
                within = false;
                var distance = double.Hypot(dx, dy);
                outside = Math.Max(outside ?? 0, distance);
                detail = $"outside calibration image extent [-0.5,{width - 0.5}] x [-0.5,{height - 0.5}] by {distance:0.###} px";
            }
        }
        if (regionJson.Length > 0)
        {
            any = true;
            sources.Add("calibrationRegionJson");
            var (inside, distance, shape) = EvaluateRegion(regionJson, calX, calY);
            if (!inside)
            {
                within = false;
                if (distance.HasValue) outside = Math.Max(outside ?? 0, distance.Value);
                detail = detail is null ? $"outside calibrationRegionJson {shape}" : detail + $"; outside calibrationRegionJson {shape}";
            }
            else detail ??= $"inside calibrationRegionJson {shape}";
        }
        return new RegionCheck(any, any && within, sources.Count == 0 ? "unchecked" : string.Join("+", sources), outside, detail);
    }

    private static (bool Inside, double? Distance, string Shape) EvaluateRegion(string json, double x, double y)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidOperationException($"coordinate.transformPoint.regionInvalid: calibrationRegionJson is not valid JSON: {ex.Message}", ex); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var polygon = ReadPolygon(root);
                return (PointInPolygon(polygon, x, y), DistanceToPolygon(polygon, x, y), "polygon");
            }
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("coordinate.transformPoint.regionInvalid: calibrationRegionJson must be a polygon array or an object with polygon/minX/maxX/minY/maxY.");
            if (root.TryGetProperty("polygon", out var polygonElement))
            {
                var polygon = ReadPolygon(polygonElement);
                return (PointInPolygon(polygon, x, y), DistanceToPolygon(polygon, x, y), "polygon");
            }
            if (root.TryGetProperty("minX", out _) && root.TryGetProperty("maxX", out _) && root.TryGetProperty("minY", out _) && root.TryGetProperty("maxY", out _))
            {
                var minX = Number(root, "minX"); var maxX = Number(root, "maxX"); var minY = Number(root, "minY"); var maxY = Number(root, "maxY");
                if (minX >= maxX || minY >= maxY) throw new InvalidOperationException("coordinate.transformPoint.regionInvalid: calibrationRegionJson rectangle requires minX < maxX and minY < maxY.");
                var dx = x < minX ? minX - x : x > maxX ? x - maxX : 0;
                var dy = y < minY ? minY - y : y > maxY ? y - maxY : 0;
                return (dx <= 0 && dy <= 0, dx > 0 || dy > 0 ? double.Hypot(dx, dy) : 0, "rectangle");
            }
            throw new InvalidOperationException("coordinate.transformPoint.regionInvalid: calibrationRegionJson object requires polygon or minX/maxX/minY/maxY.");
        }
    }

    private static List<(double X, double Y)> ReadPolygon(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() < 3)
            throw new InvalidOperationException("coordinate.transformPoint.regionInvalid: polygon must contain at least 3 points.");
        var points = new List<(double X, double Y)>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 2)
                points.Add((NumberValue(item[0], "polygon[x]"), NumberValue(item[1], "polygon[y]")));
            else if (item.ValueKind == JsonValueKind.Object)
            {
                if (!item.TryGetProperty("x", out var xEl) || !item.TryGetProperty("y", out var yEl))
                    throw new InvalidOperationException("coordinate.transformPoint.regionInvalid: polygon point object requires x and y.");
                points.Add((NumberValue(xEl, "polygon.x"), NumberValue(yEl, "polygon.y")));
            }
            else throw new InvalidOperationException("coordinate.transformPoint.regionInvalid: polygon points must be [x,y] arrays or {x,y} objects.");
        }
        return points;
    }

    private static bool PointInPolygon(List<(double X, double Y)> polygon, double x, double y)
    {
        var inside = false;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i]; var b = polygon[(i + 1) % polygon.Count];
            if (PointOnSegment(a, b, x, y)) return true;
            if ((a.Y > y) != (b.Y > y))
            {
                var crossX = a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y);
                if (x < crossX) inside = !inside;
            }
        }
        return inside;
    }

    private static bool PointOnSegment((double X, double Y) a, (double X, double Y) b, double x, double y)
    {
        var dx = b.X - a.X; var dy = b.Y - a.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-15) return Math.Sqrt((x - a.X) * (x - a.X) + (y - a.Y) * (y - a.Y)) <= 1e-9;
        var cross = (x - a.X) * dy - (y - a.Y) * dx;
        if (Math.Abs(cross) / length > 1e-9) return false;
        var dot = (x - a.X) * dx + (y - a.Y) * dy;
        return dot >= -1e-9 && dot <= length * length + 1e-9;
    }

    private static double DistanceToPolygon(List<(double X, double Y)> polygon, double x, double y)
    {
        var best = double.PositiveInfinity;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i]; var b = polygon[(i + 1) % polygon.Count];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var length2 = dx * dx + dy * dy;
            var t = length2 <= 1e-30 ? 0 : Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / length2, 0, 1);
            var px = a.X + t * dx; var py = a.Y + t * dy;
            best = Math.Min(best, double.Hypot(x - px, y - py));
        }
        return best;
    }

    private static double Number(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var element)) throw new InvalidOperationException($"coordinate.transformPoint.regionInvalid: missing '{name}'.");
        return NumberValue(element, name);
    }

    private static double NumberValue(JsonElement element, string label)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value) || !double.IsFinite(value))
            throw new InvalidOperationException($"coordinate.transformPoint.regionInvalid: {label} must be a finite number.");
        return value;
    }
}
