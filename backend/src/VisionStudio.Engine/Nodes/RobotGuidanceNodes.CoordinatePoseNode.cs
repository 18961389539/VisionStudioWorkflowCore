using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class CoordinatePoseNode : IVisionNodeExecutor
{
    public string Type => "coordinate.pose";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var rawTheta = context.TryGetValue("thetaDeg", out _) ? context.RequireNumber("thetaDeg") : node.GetDouble("thetaDeg", 0);
        CoordinateValidation.RequireFinite(rawTheta, "thetaDeg");
        var literal = CoordinateLiteral.Pose(context, node);
        var metadata = CoordinateLiteral.ReadMetadata(node, literal.Frame, literal.Unit, Type);
        var pose = literal with
        {
            Timestamp = metadata.Timestamp,
            Valid = metadata.Valid,
            Uncertainty = metadata.Uncertainty
        };
        CoordinateValidation.RequireFinitePose(pose, "pose");
        if (Math.Abs(pose.X) > 1e9 || Math.Abs(pose.Y) > 1e9)
            throw new InvalidOperationException("coordinate.pose translation must be within +/-1e9.");
        var frameValidation = CoordinateLiteral.FrameValidationState(context, pose.Frame);
        if (frameValidation == "unverified" && node.GetBool("requireVerifiedFrame", false))
            throw new InvalidOperationException(
                $"coordinate.pose frame '{pose.Frame}' is unverified because no frame tree is connected; connect a tree or disable requireVerifiedFrame.");
        var poseSource = CoordinateLiteral.PoseSource(context, node, Type);

        // 2D pose matrices are explicit row-major flat arrays with the same active/column-vector
        // convention as the 3D node, so pose -> transform conversions cannot flip rotation direction silently.
        var radians = pose.ThetaDeg * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var rotationMatrixJson = JsonSerializer.Serialize(new[] { cos, -sin, sin, cos });
        var homogeneousMatrixJson = JsonSerializer.Serialize(new[] { cos, -sin, pose.X, sin, cos, pose.Y, 0d, 0d, 1d });
        const string rotationConvention = "active; column-vector; R = [[cos,-sin],[sin,cos]] maps local pose axes to frame axes";
        const string matrixLayout = "row-major flat";

        var outputs = new Dictionary<string, VisionValue>
        {
            ["pose"] = VisionValue.CoordinatePose(pose),
            ["x"] = VisionValue.Double(pose.X),
            ["y"] = VisionValue.Double(pose.Y),
            ["thetaDeg"] = VisionValue.Double(pose.ThetaDeg),
            ["frame"] = VisionValue.String(pose.Frame),
            ["unit"] = VisionValue.String(pose.Unit),
            ["frameValidation"] = VisionValue.String(frameValidation),
            ["angleUnit"] = VisionValue.String("deg"),
            ["rotationMatrixJson"] = VisionValue.String(rotationMatrixJson),
            ["homogeneousMatrixJson"] = VisionValue.String(homogeneousMatrixJson),
            ["poseSource"] = VisionValue.String(poseSource),
            ["coordinateJson"] = VisionValue.String(pose.ToUnified().ToJson()),
            ["frameContractJson"] = VisionValue.String(metadata.FrameContract?.ToJson() ?? ""),
            ["diagnostics"] = VisionValue.String("")
        };
        var diagnosticFields = new List<(string Key, object? Value)>
        {
            ("x", pose.X), ("y", pose.Y), ("thetaDeg", rawTheta), ("normalizedThetaDeg", pose.ThetaDeg),
            ("frame", pose.Frame), ("unit", pose.Unit), ("frameValidation", frameValidation),
            ("poseType", "Pose2D"), ("poseSource", poseSource),
            ("sources", CoordinateLiteral.Sources(context, "x", "y", "thetaDeg", "poseSource")),
            ("angleUnit", "deg"), ("angleInterval", "(-180,180]"),
            ("rotationConvention", rotationConvention), ("matrixLayout", matrixLayout),
            ("timestamp", pose.Timestamp?.ToString("o") ?? ""), ("valid", pose.Valid),
            ("frameContractDefined", metadata.FrameContract is not null)
        };
        if (context.TryGetValue("referencePose", out var referenceValue))
        {
            var reference = CoordinateValidation.RequireFinitePose(
                referenceValue.Require<VisionCoordinatePose2D>("referencePose"), "referencePose");
            var mismatches = new List<string>();
            if (!string.Equals(reference.Frame, pose.Frame, StringComparison.OrdinalIgnoreCase)) mismatches.Add("frame");
            if (!string.Equals(reference.Unit, pose.Unit, StringComparison.OrdinalIgnoreCase)) mismatches.Add("unit");
            if (mismatches.Count > 0)
                throw new InvalidOperationException(
                    $"coordinate.pose.referenceMismatch mismatch ({string.Join(",", mismatches)}): reference frame='{reference.Frame}' unit='{reference.Unit}' differs from pose frame='{pose.Frame}' unit='{pose.Unit}'. Automatic conversion is not allowed.");
            var positionErrorX = pose.X - reference.X;
            var positionErrorY = pose.Y - reference.Y;
            var positionError = double.Hypot(positionErrorX, positionErrorY);
            var signedAngleErrorDeg = VisionTransform2D.NormalizeAngleDeg(pose.ThetaDeg - reference.ThetaDeg);
            var angleErrorDeg = Math.Abs(signedAngleErrorDeg);
            if (!double.IsFinite(positionError) || !double.IsFinite(angleErrorDeg))
                throw new InvalidOperationException("coordinate.pose produced a non-finite position or angle error.");
            outputs["positionError"] = VisionValue.Double(positionError);
            outputs["positionErrorX"] = VisionValue.Double(positionErrorX);
            outputs["positionErrorY"] = VisionValue.Double(positionErrorY);
            outputs["angleErrorDeg"] = VisionValue.Double(angleErrorDeg);
            outputs["signedAngleErrorDeg"] = VisionValue.Double(signedAngleErrorDeg);
            diagnosticFields.AddRange([
                ("referenceProvided", true),
                ("referenceX", reference.X), ("referenceY", reference.Y), ("referenceThetaDeg", reference.ThetaDeg),
                ("positionErrorX", positionErrorX), ("positionErrorY", positionErrorY), ("positionError", positionError),
                ("angleErrorDeg", angleErrorDeg), ("signedAngleErrorDeg", signedAngleErrorDeg),
                ("positionErrorConvention", "pose - reference"),
                ("angleErrorConvention", "pose - reference wrapped to (-180,180]; angleErrorDeg is |signedAngleErrorDeg|")
            ]);
        }
        else
        {
            diagnosticFields.Add(("referenceProvided", false));
        }
        var diag = CoordinateValidation.Diagnostics(Type, [.. diagnosticFields]);
        outputs["diagnostics"] = VisionValue.String(diag);
        var coordinateJson = pose.ToUnified().ToJson();
        var frameContractJson = metadata.FrameContract?.ToJson() ?? "";
        var provenanceJson = JsonSerializer.Serialize(new
        {
            poseType = "Pose2D",
            poseSource,
            nodeId = node.Id,
            nodeType = Type,
            frame = pose.Frame,
            unit = pose.Unit,
            frameValidation,
            angleUnit = "deg",
            angleRange = "(-180,180]",
            rotationConvention,
            matrixLayout,
            inputSources = CoordinateLiteral.Sources(context, "x", "y", "thetaDeg", "poseSource"),
            timestamp = pose.Timestamp?.ToString("o") ?? "",
            valid = pose.Valid
        });
        outputs["provenanceJson"] = VisionValue.String(provenanceJson);
        var summary = new Dictionary<string, object?>
        {
            ["pose"] = $"X={pose.X:0.###}, Y={pose.Y:0.###}, R={pose.ThetaDeg:0.###}",
            ["frame"] = pose.Frame, ["unit"] = pose.Unit, ["frameValidation"] = frameValidation,
            ["angleUnit"] = "deg", ["poseSource"] = poseSource,
            ["coordinateJson"] = coordinateJson, ["frameContractJson"] = frameContractJson,
            ["provenanceJson"] = provenanceJson, ["diagnostics"] = diag
        };
        if (outputs.TryGetValue("positionError", out var positionErrorValue)) summary["positionError"] = positionErrorValue.Value;
        if (outputs.TryGetValue("angleErrorDeg", out var angleErrorValue)) summary["angleErrorDeg"] = angleErrorValue.Value;
        var envelope = new CoordinateEnvelope
        {
            Valid = pose.Valid, SourceFrame = pose.Frame, TargetFrame = pose.Frame, Unit = pose.Unit, TransformPath = pose.Frame,
            Warnings = CoordinateWarnings.Collect((frameValidation == "unverified", CoordinateWarnings.UnverifiedFrame),
                (!pose.Valid, CoordinateWarnings.InvalidCoordinate))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));
    }
}
