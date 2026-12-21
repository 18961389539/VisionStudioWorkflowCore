using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static partial class LineTransformImplementation
{
    private static Dictionary<string, object?> HitEntry(LineVec3 point, LineGeometry target, string kind, double? parameter, string? parameterSpace, int? contourIndex = null, int? edgeIndex = null)
    {
        var entry = new Dictionary<string, object?>
        {
            ["dimension"] = target.Dimension, ["x"] = point.X, ["y"] = point.Y, ["z"] = point.Z,
            ["frame"] = target.Frame, ["unit"] = target.Unit, ["kind"] = kind
        };
        if (parameter.HasValue)
        {
            entry["parameter"] = parameter.Value;
            entry["parameterSpace"] = parameterSpace ?? "target";
        }
        if (contourIndex.HasValue) entry["contourIndex"] = contourIndex.Value;
        if (edgeIndex.HasValue) entry["edgeIndex"] = edgeIndex.Value;
        return entry;
    }

    private static LineVec3 TransformSourcePoint(VisionTransform2D transform, LineVec3 sourcePoint)
    {
        var p = CoordinateValidation.RequireFinitePoint(transform.Apply(new VisionPoint2D(sourcePoint.X, sourcePoint.Y)), "line intersection point");
        return new LineVec3(p.X, p.Y, 0);
    }

    private static string AggregateIntersectionStatus(IReadOnlyList<string> statuses, int pointCount)
    {
        if (statuses.Count == 0) return "notRequested";
        if (statuses.Contains("intersecting") || pointCount > 0 && !statuses.Contains("tangent")) return "intersecting";
        if (statuses.Contains("tangent")) return "tangent";
        foreach (var candidate in new[] { "coincident", "contained", "parallel", "skew", "disjoint" })
            if (statuses.Contains(candidate)) return candidate;
        return "disjoint";
    }

    private static string AddCoreGeometryOutputs(Dictionary<string, VisionValue> outputs, LineGeometry source, LineGeometry target, LineTransformOutcome outcome)
    {
        var intervalJson = LineTransformFormat.EffectiveIntervalJson(target, outcome);
        var lineFormJson = LineTransformFormat.LineFormJson(target, intervalJson);
        outputs["lineKind"] = VisionValue.String(target.Kind);
        outputs["dimension"] = VisionValue.Integer(target.Dimension);
        outputs["lineFormJson"] = VisionValue.String(lineFormJson);
        outputs["standardFormJson"] = VisionValue.String(JsonSerializer.Serialize(LineTransformFormat.StandardForm(target)));
        outputs["effectiveIntervalJson"] = VisionValue.String(intervalJson);
        outputs["intervalKind"] = VisionValue.String(outcome.IntervalKind);
        outputs["pointX"] = VisionValue.Double(target.Point.X);
        outputs["pointY"] = VisionValue.Double(target.Point.Y);
        if (target.Dimension == 3) outputs["pointZ"] = VisionValue.Double(target.Point.Z);
        outputs["directionX"] = VisionValue.Double(target.Direction.X);
        outputs["directionY"] = VisionValue.Double(target.Direction.Y);
        if (target.Dimension == 3) outputs["directionZ"] = VisionValue.Double(target.Direction.Z);
        outputs["directionLength"] = VisionValue.Double(target.Direction.Length);
        outputs["inputDirectionLength"] = VisionValue.Double(source.DirectionLength);
        outputs["directionNormalized"] = VisionValue.Boolean(true);
        if (target.IsSegment)
        {
            outputs["length"] = VisionValue.Measurement(new VisionMeasurement(target.Length, target.Unit, "Distance"));
            outputs["lengthValue"] = VisionValue.Double(target.Length);
            outputs["outputLength"] = VisionValue.Double(target.Length);
            outputs["inputLength"] = VisionValue.Double(source.IsSegment ? source.Length : source.DirectionLength);
            var scale = source.IsSegment && source.Length > 1e-12 ? target.Length / source.Length : 1d;
            outputs["lengthScale"] = VisionValue.Double(scale);
            outputs["lengthChanged"] = VisionValue.Boolean(Math.Abs(scale - 1) > 1e-9);
            outputs["startX"] = VisionValue.Double(target.Start.X);
            outputs["startY"] = VisionValue.Double(target.Start.Y);
            outputs["endX"] = VisionValue.Double(target.End.X);
            outputs["endY"] = VisionValue.Double(target.End.Y);
            if (target.Dimension == 3)
            {
                outputs["startZ"] = VisionValue.Double(target.Start.Z);
                outputs["endZ"] = VisionValue.Double(target.End.Z);
            }
        }
        else outputs["lengthChanged"] = VisionValue.Boolean(false);
        return lineFormJson;
    }

    private static void AddIntersectionOutputs(Dictionary<string, VisionValue> outputs, bool requested, List<Dictionary<string, object?>> entries, List<string> statuses, double? lineDistance)
    {
        outputs["intersectionRequested"] = VisionValue.Boolean(requested);
        outputs["intersectionStatus"] = VisionValue.String(AggregateIntersectionStatus(statuses, entries.Count));
        outputs["intersectionCount"] = VisionValue.Integer(entries.Count);
        outputs["intersectionsJson"] = VisionValue.String(JsonSerializer.Serialize(entries));
        if (lineDistance.HasValue) outputs["lineDistance"] = VisionValue.Double(lineDistance.Value);
    }
}
