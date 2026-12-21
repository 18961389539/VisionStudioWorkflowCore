using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static partial class LineTransformImplementation
{
    private static ValueTask<NodeExecutorResult> Execute3D(
        NodeExecutionContext context,
        NodeDefinition node,
        LineTransformOptions options,
        bool hasLine3D,
        VisionValue line3DValue,
        ParsedLineJson? parsed,
        VisionValue transform3DValue)
    {
        var transform = transform3DValue.Require<VisionTransform3D>("transform3D");
        var source = PrepareSource3D(options, transform, hasLine3D, line3DValue, parsed);
        var outcome = LineTransformMath.Transform3D(transform, source);
        var target = outcome.Target;
        if (!double.IsFinite(target.Direction.Length) || target.Direction.Length < 1e-9)
            throw new InvalidOperationException($"coordinate.transformLine.directionInvalid: transformed direction vector length must be finite and >= 1e-9 (got {target.Direction.Length:0.######e0}).");
        if (target.IsSegment && options.MinLength > 0 && target.Length < options.MinLength)
            throw new InvalidOperationException($"coordinate.transformLine produced length {target.Length:0.###} {target.Unit}, below minLength {options.MinLength:0.###}.");

        foreach (var name in new[] { "otherLine", "circle", "contour" })
            if (context.TryGetValue(name, out _))
                throw new InvalidOperationException($"coordinate.transformLine.conflictingInputs: '{name}' is 2D-only and cannot be used with a 3D line; use otherLine3D or planeJson for 3D intersections.");

        var entries = new List<Dictionary<string, object?>>();
        var statuses = new List<string>();
        double? lineDistance = null;
        double? planeDistance = null;
        var hasOtherLine = context.TryGetValue("otherLine3D", out var otherLineValue);
        var planeJson = context.TryGetValue("planeJson", out var planeValue) ? planeValue.Require<string>("planeJson").Trim() : options.PlaneJson;
        var hasPlane = planeJson.Length > 0;
        if (hasOtherLine)
        {
            var otherRaw = otherLineValue.Require<VisionCoordinateLine3D>("otherLine3D");
            var other = LineGeometryConvert.FromCoordinateLine3D(otherRaw, options.OtherLineKind == "infiniteLine");
            CoordinateValidation.RequireFrameUnitMatch(target.Frame, target.Unit, other.Frame, other.Unit, "coordinate.transformLine");
            var result = LineIntersections3D.LineLine(target, other);
            lineDistance = result.Distance;
            statuses.Add(result.Status);
            foreach (var point in result.Points) entries.Add(HitEntry(point, target, "line-line", null, null));
        }
        if (hasPlane)
        {
            var plane = LinePlaneParser.ParsePlane(planeJson);
            if (!string.IsNullOrEmpty(plane.Frame) && !string.Equals(plane.Frame, target.Frame, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"coordinate.transformLine.frameMismatch: planeJson frame '{plane.Frame}' does not match target frame '{target.Frame}'.");
            if (!string.IsNullOrEmpty(plane.Unit) && !string.Equals(plane.Unit, target.Unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"coordinate.transformLine.unitMismatch: planeJson unit '{plane.Unit}' does not match target unit '{target.Unit}'.");
            var result = LineIntersections3D.LinePlane(target, plane);
            planeDistance = result.Distance;
            statuses.Add(result.Status);
            foreach (var point in result.Points) entries.Add(HitEntry(point, target, "line-plane", null, null));
        }

        var inputAzimuth = LineTransformMath.AzimuthDeg(source.Direction);
        var inputElevation = LineTransformMath.ElevationDeg(source.Direction);
        var outputAzimuth = LineTransformMath.AzimuthDeg(target.Direction);
        var outputElevation = LineTransformMath.ElevationDeg(target.Direction);
        var directionAngleChange = LineTransformMath.AngleBetweenDeg(source.Direction, target.Direction);
        var directionChanged = directionAngleChange > 1e-9;
        var lengthChanged = target.IsSegment && source.IsSegment && Math.Abs(target.Length / source.Length - 1) > 1e-9;
        var determinant = Determinant3(transform.Matrix);

        var outputs = new Dictionary<string, VisionValue>();
        var lineFormJson = AddCoreGeometryOutputs(outputs, source, target, outcome);
        if (target.IsSegment)
        {
            var start = new VisionCoordinatePoint3D(target.Start.X, target.Start.Y, target.Start.Z, target.Frame, target.Unit);
            var end = new VisionCoordinatePoint3D(target.End.X, target.End.Y, target.End.Z, target.Frame, target.Unit);
            outputs["line3D"] = VisionValue.CoordinateLine3D(new VisionCoordinateLine3D(start, end));
        }
        outputs["azimuthDeg"] = VisionValue.Double(outputAzimuth);
        outputs["elevationDeg"] = VisionValue.Double(outputElevation);
        outputs["inputAzimuthDeg"] = VisionValue.Double(inputAzimuth);
        outputs["inputElevationDeg"] = VisionValue.Double(inputElevation);
        outputs["directionAngleChangeDeg"] = VisionValue.Double(directionAngleChange);
        outputs["nonRigidTransform"] = VisionValue.Boolean(false);
        outputs["nonRigidLineDistortion"] = VisionValue.Boolean(false);
        outputs["directionChanged"] = VisionValue.Boolean(directionChanged);
        outputs["determinant"] = VisionValue.Double(determinant);
        outputs["frame"] = VisionValue.String(target.Frame);
        outputs["unit"] = VisionValue.String(target.Unit);
        if (planeDistance.HasValue) outputs["planeDistance"] = VisionValue.Double(planeDistance.Value);
        AddIntersectionOutputs(outputs, hasOtherLine || hasPlane, entries, statuses, lineDistance);

        var diag = CoordinateValidation.Diagnostics("coordinate.transformLine",
            ("dimension", 3), ("lineKind", target.Kind), ("inputLength", target.IsSegment || source.IsSegment ? source.Length : null), ("outputLength", target.IsSegment ? target.Length : null),
            ("inputDirectionLength", source.DirectionLength), ("outputDirectionLength", target.Direction.Length), ("directionNormalized", true),
            ("minLength", options.MinLength), ("minLengthStage", "target"), ("inputAzimuthDeg", inputAzimuth), ("inputElevationDeg", inputElevation),
            ("azimuthDeg", outputAzimuth), ("elevationDeg", outputElevation), ("directionAngleChangeDeg", directionAngleChange),
            ("angleInterval", "(-180,180]"), ("endpointOrder", "Start->End"), ("determinant", determinant), ("conditionNumber", 1d),
            ("matrixType", "rigid3D"), ("nonRigidTransform", false), ("nonRigidLineDistortion", false), ("directionMayChange", false), ("lengthMayChange", false),
            ("directionChanged", directionChanged), ("lengthChanged", lengthChanged),
            ("distortionNote", "Rigid 3D transform: line direction and segment length are preserved up to numeric tolerance."),
            ("effectiveIntervalKind", outcome.IntervalKind), ("intersectionStatus", outputs["intersectionStatus"].Require<string>("intersectionStatus")),
            ("targetFrame", target.Frame), ("unit", target.Unit), ("lineFormJson", lineFormJson));
        outputs["diagnostics"] = VisionValue.String(diag);
        var envelope = new CoordinateEnvelope
        {
            Valid = true, SourceFrame = source.Frame, TargetFrame = target.Frame, Unit = target.Unit,
            TransformPath = $"{source.Frame} -> {target.Frame}", ConditionNumber = 1d,
            Warnings = CoordinateWarnings.Collect((lengthChanged, CoordinateWarnings.LineLengthChanged), (directionChanged, CoordinateWarnings.LineDirectionChanged))
        };
        var summary = new Dictionary<string, object?>
        {
            ["length"] = target.IsSegment ? Math.Round(target.Length, 4) : null, ["unit"] = target.Unit, ["frame"] = target.Frame,
            ["lineKind"] = target.Kind, ["dimension"] = 3, ["azimuthDeg"] = Math.Round(outputAzimuth, 4), ["elevationDeg"] = Math.Round(outputElevation, 4),
            ["directionAngleChangeDeg"] = Math.Round(directionAngleChange, 4),
            ["intersectionStatus"] = outputs["intersectionStatus"].Require<string>("intersectionStatus"), ["diagnostics"] = diag
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish("coordinate.transformLine", new NodeExecutorResult(outputs, summary), envelope));
    }

    private static double Determinant3(System.Collections.Immutable.ImmutableArray<double> m)
        => m[0] * (m[5] * m[10] - m[6] * m[9]) - m[1] * (m[4] * m[10] - m[6] * m[8]) + m[2] * (m[4] * m[9] - m[5] * m[8]);
}
