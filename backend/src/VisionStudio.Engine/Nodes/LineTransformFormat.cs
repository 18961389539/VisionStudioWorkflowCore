using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class LineTransformFormat
{
    public static Dictionary<string, object?> Vec(LineVec3 p) => new() { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z };

    public static object StandardForm(LineGeometry g)
    {
        if (g.Dimension == 2)
        {
            var normal = new LineVec3(-g.Direction.Y, g.Direction.X, 0);
            var c = -normal.Dot(g.Point);
            return new Dictionary<string, object?> { ["a"] = normal.X, ["b"] = normal.Y, ["c"] = c };
        }
        var axis = Math.Abs(g.Direction.X) <= Math.Abs(g.Direction.Y) && Math.Abs(g.Direction.X) <= Math.Abs(g.Direction.Z)
            ? new LineVec3(1, 0, 0)
            : Math.Abs(g.Direction.Y) <= Math.Abs(g.Direction.Z) ? new LineVec3(0, 1, 0) : new LineVec3(0, 0, 1);
        var n1 = g.Direction.Cross(axis);
        n1 = n1 * (1 / n1.Length);
        var n2 = g.Direction.Cross(n1);
        n2 = n2 * (1 / n2.Length);
        return new[]
        {
            new Dictionary<string, object?> { ["a"] = n1.X, ["b"] = n1.Y, ["c"] = n1.Z, ["d"] = -n1.Dot(g.Point) },
            new Dictionary<string, object?> { ["a"] = n2.X, ["b"] = n2.Y, ["c"] = n2.Z, ["d"] = -n2.Dot(g.Point) }
        };
    }

    public static string EffectiveIntervalJson(LineGeometry g, LineTransformOutcome outcome)
    {
        Dictionary<string, object?> payload;
        if (g.IsSegment)
            payload = new()
            {
                ["kind"] = "finite", ["min"] = 0d, ["max"] = g.Length, ["unit"] = g.Unit, ["openStart"] = false, ["openEnd"] = false,
                ["includesEndpoints"] = true, ["parameter"] = "arc-length t in target unit from line.start along output direction"
            };
        else if (outcome.IntervalKind == "splitAtPole")
            payload = new()
            {
                ["kind"] = "splitAtPole", ["min"] = null, ["max"] = null, ["unit"] = g.Unit, ["excludedInputParameter"] = outcome.ExcludedPoleT,
                ["openStart"] = false, ["openEnd"] = false,
                ["note"] = "projective transform: the input line has a pole parameter where the point maps to infinity; the finite image is the full line split into two unbounded branches at the excluded input parameter."
            };
        else
            payload = new()
            {
                ["kind"] = "unbounded", ["min"] = null, ["max"] = null, ["unit"] = g.Unit, ["openStart"] = false, ["openEnd"] = false,
                ["includesEndpoints"] = false, ["note"] = "full real line; no finite bounds"
            };
        return JsonSerializer.Serialize(payload);
    }

    public static string LineFormJson(LineGeometry g, string effectiveIntervalJson)
    {
        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["form"] = "pointDirection+standardForm", ["dimension"] = g.Dimension,
            ["kind"] = g.Kind, ["isInfinite"] = g.IsInfinite, ["frame"] = g.Frame, ["unit"] = g.Unit,
            ["point"] = Vec(g.Point), ["direction"] = Vec(g.Direction), ["directionNormalized"] = true,
            ["directionLength"] = 1d, ["inputDirectionLength"] = g.DirectionLength, ["standardForm"] = StandardForm(g)
        };
        if (g.IsSegment)
            payload["segment"] = new Dictionary<string, object?>
            {
                ["start"] = Vec(g.Start), ["end"] = Vec(g.End), ["length"] = g.Length, ["unit"] = g.Unit, ["direction"] = Vec(g.Direction)
            };
        payload["effectiveInterval"] = JsonSerializer.Deserialize<JsonElement>(effectiveIntervalJson);
        return JsonSerializer.Serialize(payload);
    }
}
