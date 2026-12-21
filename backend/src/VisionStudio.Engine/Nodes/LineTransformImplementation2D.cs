using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static partial class LineTransformImplementation
{
    private static ValueTask<NodeExecutorResult> Execute2D(
        NodeExecutionContext context,
        NodeDefinition node,
        LineTransformOptions options,
        bool hasLine,
        VisionValue lineValue,
        ParsedLineJson? parsed,
        VisionValue transformValue)
    {
        var transform = transformValue.Require<VisionTransform2D>("transform");
        var determinant = CoordinateValidation.ValidateTransform(transform, "transform");
        var conditionNumber = CoordinateValidation.ConditionNumber(transform);
        var source = PrepareSource2D(options, transform, hasLine, lineValue, parsed);
        var outcome = LineTransformMath.Transform2D(transform, source);
        var target = outcome.Target;
        if (!double.IsFinite(target.Direction.Length) || target.Direction.Length < 1e-9)
            throw new InvalidOperationException($"coordinate.transformLine.directionInvalid: transformed direction vector length must be finite and >= 1e-9 (got {target.Direction.Length:0.######e0}).");
        if (target.IsSegment && options.MinLength > 0 && target.Length < options.MinLength)
            throw new InvalidOperationException($"coordinate.transformLine produced length {target.Length:0.###} {transform.TargetUnit}, below minLength {options.MinLength:0.###}.");

        if (context.TryGetValue("otherLine3D", out _))
            throw new InvalidOperationException("coordinate.transformLine.conflictingInputs: otherLine3D requires a 3D line and transform3D; it cannot be used with a 2D line.");
        var planeJson = context.TryGetValue("planeJson", out var planeValue) ? planeValue.Require<string>("planeJson").Trim() : options.PlaneJson;
        if (planeJson.Length > 0)
            throw new InvalidOperationException("coordinate.transformLine.conflictingInputs: planeJson line-plane intersection requires a 3D line and transform3D; it cannot be used with a 2D line.");

        var entries = new List<Dictionary<string, object?>>();
        var statuses = new List<string>();
        double? lineDistance = null;
        var hasOtherLine = context.TryGetValue("otherLine", out var otherLineValue);
        var hasCircle = context.TryGetValue("circle", out var circleValue);
        var hasContour = context.TryGetValue("contour", out var contourValue);
        if (hasOtherLine)
        {
            var otherRaw = otherLineValue.Require<VisionCoordinateLine2D>("otherLine");
            var other = LineGeometryConvert.FromCoordinateLine2D(otherRaw, options.OtherLineKind == "infiniteLine");
            CoordinateValidation.RequireFrameUnitMatch(target.Frame, target.Unit, other.Frame, other.Unit, "coordinate.transformLine");
            var result = LineIntersections2D.LineLine(target, other);
            lineDistance = result.Distance;
            statuses.Add(result.Status);
            foreach (var point in result.Points) entries.Add(HitEntry(point, target, "line-line", null, null));
        }
        if (hasCircle)
        {
            var circle = circleValue.Require<VisionCircle>("circle");
            var result = LineIntersections2D.Circle(source, circle);
            statuses.Add(result.Status);
            foreach (var hit in result.Hits)
                entries.Add(HitEntry(TransformSourcePoint(transform, hit.Point), target, "line-circle", hit.Parameter, "source"));
        }
        if (hasContour)
        {
            var contours = contourValue.Require<IReadOnlyList<VisionContour>>("contour");
            var result = LineIntersections2D.Contour(source, contours);
            statuses.Add(result.Status);
            foreach (var hit in result.Hits)
                entries.Add(HitEntry(TransformSourcePoint(transform, hit.Point), target, "line-contour", hit.Parameter, "source", hit.ContourIndex, hit.EdgeIndex));
        }

        var inputAngle = LineTransformMath.AzimuthDeg(source.Direction);
        var outputAngle = LineTransformMath.AzimuthDeg(target.Direction);
        var angleChange = VisionTransform2D.NormalizeAngleDeg(outputAngle - inputAngle);
        var directionAngleChange = LineTransformMath.AngleBetweenDeg(source.Direction, target.Direction);
        var matrixType = CoordinateValidation.MatrixType(transform);
        var nonRigid = matrixType != "rigid";
        var directionChanged = Math.Abs(angleChange) > 1e-9;
        var lengthChanged = target.IsSegment && source.IsSegment && Math.Abs(target.Length / source.Length - 1) > 1e-9;

        var outputs = new Dictionary<string, VisionValue>();
        var lineFormJson = AddCoreGeometryOutputs(outputs, source, target, outcome);
        if (target.IsSegment)
        {
            var start = new VisionCoordinatePoint2D(target.Start.X, target.Start.Y, target.Frame, target.Unit);
            var end = new VisionCoordinatePoint2D(target.End.X, target.End.Y, target.Frame, target.Unit);
            outputs["line"] = VisionValue.CoordinateLine(new VisionCoordinateLine2D(start, end));
        }
        outputs["angleDeg"] = VisionValue.Double(outputAngle);
        outputs["inputAngleDeg"] = VisionValue.Double(inputAngle);
        outputs["angleChangeDeg"] = VisionValue.Double(angleChange);
        outputs["directionAngleChangeDeg"] = VisionValue.Double(directionAngleChange);
        outputs["determinant"] = VisionValue.Double(determinant);
        outputs["nonRigidTransform"] = VisionValue.Boolean(nonRigid);
        outputs["nonRigidLineDistortion"] = VisionValue.Boolean(nonRigid);
        outputs["directionChanged"] = VisionValue.Boolean(directionChanged);
        outputs["frame"] = VisionValue.String(target.Frame);
        outputs["unit"] = VisionValue.String(target.Unit);
        AddIntersectionOutputs(outputs, hasOtherLine || hasCircle || hasContour, entries, statuses, lineDistance);

        var note = nonRigid
            ? "Non-rigid affine/projective transform: line direction and segment length may change; outputs and effective interval reflect the transformed geometry, not a rigid motion."
            : "Rigid transform: line direction and segment length are preserved.";
        var diag = CoordinateValidation.Diagnostics("coordinate.transformLine",
            ("dimension", 2), ("lineKind", target.Kind), ("inputLength", target.IsSegment || source.IsSegment ? source.Length : null), ("outputLength", target.IsSegment ? target.Length : null),
            ("inputDirectionLength", source.DirectionLength), ("outputDirectionLength", target.Direction.Length), ("directionNormalized", true),
            ("minLength", options.MinLength), ("minLengthStage", "target"), ("angleDeg", outputAngle), ("inputAngleDeg", inputAngle), ("angleChangeDeg", angleChange),
            ("directionAngleChangeDeg", directionAngleChange), ("angleInterval", "(-180,180]"), ("endpointOrder", "Start->End"), ("determinant", determinant),
            ("conditionNumber", conditionNumber), ("matrixType", matrixType), ("nonRigidTransform", nonRigid), ("nonRigidLineDistortion", nonRigid),
            ("directionMayChange", nonRigid), ("lengthMayChange", nonRigid), ("directionChanged", directionChanged), ("lengthChanged", lengthChanged),
            ("distortionNote", note), ("effectiveIntervalKind", outcome.IntervalKind), ("projectiveWStart", outcome.WStart), ("projectiveWEnd", outcome.WEnd),
            ("excludedPoleT", outcome.ExcludedPoleT.HasValue ? outcome.ExcludedPoleT.Value : null), ("intersectionStatus", outputs["intersectionStatus"].Require<string>("intersectionStatus")),
            ("targetFrame", target.Frame), ("unit", target.Unit), ("lineFormJson", lineFormJson));
        outputs["diagnostics"] = VisionValue.String(diag);
        var envelope = new CoordinateEnvelope
        {
            Valid = true, SourceFrame = source.Frame, TargetFrame = target.Frame, Unit = target.Unit,
            TransformPath = $"{source.Frame} -> {target.Frame}", ConditionNumber = conditionNumber,
            Warnings = CoordinateWarnings.Collect((nonRigid, CoordinateWarnings.NonRigidTransform), (nonRigid, CoordinateWarnings.NonRigidLineDistortion),
                (directionChanged, CoordinateWarnings.LineDirectionChanged), (lengthChanged, CoordinateWarnings.LineLengthChanged))
        };
        var summary = new Dictionary<string, object?>
        {
            ["length"] = target.IsSegment ? Math.Round(target.Length, 4) : null, ["unit"] = target.Unit, ["frame"] = target.Frame,
            ["lineKind"] = target.Kind, ["dimension"] = 2, ["angleDeg"] = Math.Round(outputAngle, 4), ["angleChangeDeg"] = Math.Round(angleChange, 4),
            ["nonRigidLineDistortion"] = nonRigid, ["intersectionStatus"] = outputs["intersectionStatus"].Require<string>("intersectionStatus"), ["diagnostics"] = diag
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish("coordinate.transformLine", new NodeExecutorResult(outputs, summary), envelope));
    }
}
