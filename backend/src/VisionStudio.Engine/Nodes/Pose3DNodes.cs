using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Explicit 3D pose literal (<c>coordinate.pose3D</c>). Pose2D and Pose3D are separate node types and
/// separate port types (CoordinatePose2D / CoordinatePose3D) so a wiring mistake cannot silently pass
/// a 2D pose where a 3D pose is expected.
/// </summary>
public sealed class CoordinatePose3DNode : IVisionNodeExecutor
{
    public string Type => "coordinate.pose3D";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var x = ReadNumber("x", 0);
        var y = ReadNumber("y", 0);
        var z = ReadNumber("z", 0);
        if (Math.Abs(x) > 1e9 || Math.Abs(y) > 1e9 || Math.Abs(z) > 1e9)
            throw new InvalidOperationException("coordinate.pose3D translation must be within +/-1e9.");

        var rotationMode = node.GetString("rotationMode", "euler").Trim().ToLowerInvariant();
        if (rotationMode is not ("euler" or "quaternion"))
            throw new InvalidOperationException(
                $"coordinate.pose3D rotationMode '{rotationMode}' is not supported; allowed: euler, quaternion.");
        var eulerOrder = VisionRotation3D.RequireEulerOrder(node.GetString("eulerOrder", "ZYX"));
        var eulerConvention = VisionRotation3D.RequireEulerConvention(node.GetString("eulerConvention", "intrinsic"));
        var eulerComposition = VisionRotation3D.Composition(eulerOrder, eulerConvention);

        (double W, double X, double Y, double Z) quaternion;
        double eulerXDeg, eulerYDeg, eulerZDeg;
        if (rotationMode == "euler")
        {
            var rawX = ReadNumber("eulerXDeg", 0);
            var rawY = ReadNumber("eulerYDeg", 0);
            var rawZ = ReadNumber("eulerZDeg", 0);
            quaternion = VisionRotation3D.EulerToQuaternion(eulerOrder, eulerConvention, rawX, rawY, rawZ);
            // Keep the reported Euler angles exactly the normalized inputs; the quaternion is built from
            // the same rotation, so there is no decomposition ambiguity (including gimbal lock).
            eulerXDeg = VisionRotation3D.NormalizeAngleDeg(rawX);
            eulerYDeg = VisionRotation3D.NormalizeAngleDeg(rawY);
            eulerZDeg = VisionRotation3D.NormalizeAngleDeg(rawZ);
        }
        else
        {
            var qw = ReadNumber("qw", 1);
            var qx = ReadNumber("qx", 0);
            var qy = ReadNumber("qy", 0);
            var qz = ReadNumber("qz", 0);
            quaternion = VisionRotation3D.NormalizeQuaternion(qw, qx, qy, qz, "coordinate.pose3D quaternion");
            (eulerXDeg, eulerYDeg, eulerZDeg) = VisionRotation3D.QuaternionToEuler(
                quaternion.W, quaternion.X, quaternion.Y, quaternion.Z, eulerOrder, eulerConvention);
        }

        var frame = CoordinateValidation.RequireFrame(node.GetString("frame", "Workpiece"), "coordinate.pose3D frame");
        var unit = CoordinateValidation.RequireUnit(node.GetString("unit", "mm"), "coordinate.pose3D unit", "mm", "cm", "m");
        CoordinateValidation.RequireFrameAndUnitConsistent(frame, unit, Type);

        var frameValidation = "unverified";
        if (context.TryGetValue("tree", out var treeValue))
        {
            var tree = treeValue.Require<VisionFrameTree2D>("tree");
            var known = tree.Transforms
                .SelectMany(transform => new[] { transform.SourceFrame, transform.TargetFrame })
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (!known.Any(name => name.Equals(frame, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"coordinate.pose3D frame '{frame}' is not in the connected frame tree. Known frames: {string.Join(", ", known)}.");
            frameValidation = "verified";
        }
        if (frameValidation == "unverified" && node.GetBool("requireVerifiedFrame", false))
            throw new InvalidOperationException(
                $"coordinate.pose3D frame '{frame}' is unverified because no frame tree is connected; connect a tree or disable requireVerifiedFrame.");

        var poseSource = CoordinateLiteral.PoseSource(context, node, Type);
        var metadata = CoordinateLiteral.ReadMetadata(node, frame, unit, Type);
        var pose = new VisionCoordinatePose3D(
            x, y, z, quaternion.W, quaternion.X, quaternion.Y, quaternion.Z,
            frame, unit, metadata.Timestamp, metadata.Valid, metadata.Uncertainty);
        CoordinateValidation.RequireFinitePose(pose, "pose");

        var rotationMatrix = VisionRotation3D.QuaternionToRotationMatrix(quaternion.W, quaternion.X, quaternion.Y, quaternion.Z);
        var homogeneousMatrix = VisionRotation3D.ToHomogeneousMatrix(rotationMatrix, x, y, z);
        var rotationMatrixJson = JsonSerializer.Serialize(rotationMatrix);
        var homogeneousMatrixJson = JsonSerializer.Serialize(homogeneousMatrix);
        var quaternionJson = JsonSerializer.Serialize(new
        {
            w = quaternion.W,
            x = quaternion.X,
            y = quaternion.Y,
            z = quaternion.Z,
            order = "wxyz",
            convention = "Hamilton; active rotation; maps local motion axes to frame axes"
        });

        var outputs = new Dictionary<string, VisionValue>
        {
            ["pose"] = VisionValue.CoordinatePose3D(pose),
            ["x"] = VisionValue.Double(x),
            ["y"] = VisionValue.Double(y),
            ["z"] = VisionValue.Double(z),
            ["qw"] = VisionValue.Double(quaternion.W),
            ["qx"] = VisionValue.Double(quaternion.X),
            ["qy"] = VisionValue.Double(quaternion.Y),
            ["qz"] = VisionValue.Double(quaternion.Z),
            ["eulerXDeg"] = VisionValue.Double(eulerXDeg),
            ["eulerYDeg"] = VisionValue.Double(eulerYDeg),
            ["eulerZDeg"] = VisionValue.Double(eulerZDeg),
            ["eulerOrder"] = VisionValue.String(eulerOrder),
            ["eulerConvention"] = VisionValue.String(eulerConvention),
            ["eulerComposition"] = VisionValue.String(eulerComposition),
            ["rotationMode"] = VisionValue.String(rotationMode),
            ["angleUnit"] = VisionValue.String(VisionRotation3D.AngleUnit),
            ["rotationMatrixJson"] = VisionValue.String(rotationMatrixJson),
            ["homogeneousMatrixJson"] = VisionValue.String(homogeneousMatrixJson),
            ["quaternionJson"] = VisionValue.String(quaternionJson),
            ["frame"] = VisionValue.String(frame),
            ["unit"] = VisionValue.String(unit),
            ["frameValidation"] = VisionValue.String(frameValidation),
            ["poseSource"] = VisionValue.String(poseSource),
            ["coordinateJson"] = VisionValue.String(pose.ToUnified().ToJson()),
            ["frameContractJson"] = VisionValue.String(metadata.FrameContract?.ToJson() ?? ""),
            ["diagnostics"] = VisionValue.String("")
        };

        var usedInputs = rotationMode == "euler"
            ? new[] { "x", "y", "z", "eulerXDeg", "eulerYDeg", "eulerZDeg", "poseSource" }
            : new[] { "x", "y", "z", "qw", "qx", "qy", "qz", "poseSource" };
        var errorFields = new List<(string Key, object? Value)>();
        if (context.TryGetValue("referencePose", out var referenceValue))
        {
            var reference = CoordinateValidation.RequireFinitePose(
                referenceValue.Require<VisionCoordinatePose3D>("referencePose"), "referencePose");
            CoordinateValidation.RequireFrame(reference.Frame, "referencePose.frame");
            CoordinateValidation.RequireUnit(reference.Unit, "referencePose.unit", "mm", "cm", "m");
            var mismatches = new List<string>();
            if (!string.Equals(reference.Frame, frame, StringComparison.OrdinalIgnoreCase)) mismatches.Add("frame");
            if (!string.Equals(reference.Unit, unit, StringComparison.OrdinalIgnoreCase)) mismatches.Add("unit");
            if (mismatches.Count > 0)
                throw new InvalidOperationException(
                    $"coordinate.pose3D.referenceMismatch mismatch ({string.Join(",", mismatches)}): reference frame='{reference.Frame}' unit='{reference.Unit}' differs from pose frame='{frame}' unit='{unit}'. Automatic conversion is not allowed.");
            var dx = x - reference.X;
            var dy = y - reference.Y;
            var dz = z - reference.Z;
            var positionError = double.Hypot(double.Hypot(dx, dy), dz);
            var angleErrorDeg = VisionRotation3D.RotationErrorDeg(
                quaternion.W, quaternion.X, quaternion.Y, quaternion.Z,
                reference.Qw, reference.Qx, reference.Qy, reference.Qz);
            if (!double.IsFinite(positionError) || !double.IsFinite(angleErrorDeg))
                throw new InvalidOperationException("coordinate.pose3D produced a non-finite position or angle error.");
            outputs["positionError"] = VisionValue.Double(positionError);
            outputs["positionErrorX"] = VisionValue.Double(dx);
            outputs["positionErrorY"] = VisionValue.Double(dy);
            outputs["positionErrorZ"] = VisionValue.Double(dz);
            outputs["angleErrorDeg"] = VisionValue.Double(angleErrorDeg);
            errorFields.AddRange([
                ("referenceProvided", true), ("referenceX", reference.X), ("referenceY", reference.Y), ("referenceZ", reference.Z),
                ("positionErrorX", dx), ("positionErrorY", dy), ("positionErrorZ", dz),
                ("positionError", positionError), ("angleErrorDeg", angleErrorDeg),
                ("positionErrorConvention", "pose - reference"),
                ("angleErrorConvention", "geodesic 2*acos(|dot(q, q_ref)|), [0,180]")
            ]);
        }
        else
        {
            errorFields.Add(("referenceProvided", false));
        }

        var diagnosticFields = new List<(string Key, object? Value)>
        {
            ("x", x), ("y", y), ("z", z),
            ("qw", quaternion.W), ("qx", quaternion.X), ("qy", quaternion.Y), ("qz", quaternion.Z),
            ("eulerXDeg", eulerXDeg), ("eulerYDeg", eulerYDeg), ("eulerZDeg", eulerZDeg),
            ("eulerOrder", eulerOrder), ("eulerConvention", eulerConvention), ("eulerComposition", eulerComposition),
            ("rotationMode", rotationMode),
            ("rotationConvention", "active; column-vector; R maps local pose axes to frame axes"),
            ("quaternionConvention", "Hamilton (w,x,y,z), unit, canonical w>=0"),
            ("matrixLayout", "row-major flat"),
            ("angleUnit", VisionRotation3D.AngleUnit), ("angleInterval", VisionRotation3D.AngleRange),
            ("gimbalLockPolicy", "middle-axis angle at +/-90 deg: redundant angle set to 0"),
            ("poseType", "Pose3D"),
            ("frame", frame), ("unit", unit), ("frameValidation", frameValidation),
            ("poseSource", poseSource), ("sources", CoordinateLiteral.Sources(context, usedInputs)),
            ("timestamp", pose.Timestamp?.ToString("o") ?? ""), ("valid", pose.Valid),
            ("frameContractDefined", metadata.FrameContract is not null)
        };
        diagnosticFields.AddRange(errorFields);
        var diagnostics = CoordinateValidation.Diagnostics(Type, [.. diagnosticFields]);
        outputs["diagnostics"] = VisionValue.String(diagnostics);

        var provenanceJson = JsonSerializer.Serialize(new
        {
            poseType = "Pose3D",
            poseSource,
            nodeId = node.Id,
            nodeType = Type,
            frame,
            unit,
            frameValidation,
            angleUnit = VisionRotation3D.AngleUnit,
            angleRange = VisionRotation3D.AngleRange,
            rotationMode,
            eulerOrder,
            eulerConvention,
            eulerComposition,
            rotationConvention = "active; column-vector; R maps local pose axes to frame axes",
            quaternionOrder = "wxyz",
            matrixLayout = "row-major flat",
            inputSources = CoordinateLiteral.Sources(context, usedInputs),
            timestamp = pose.Timestamp?.ToString("o") ?? "",
            valid = pose.Valid
        });
        outputs["provenanceJson"] = VisionValue.String(provenanceJson);

        var summary = new Dictionary<string, object?>
        {
            ["pose"] = $"X={x:0.###}, Y={y:0.###}, Z={z:0.###}, Q=({quaternion.W:0.####},{quaternion.X:0.####},{quaternion.Y:0.####},{quaternion.Z:0.####})",
            ["frame"] = frame,
            ["unit"] = unit,
            ["frameValidation"] = frameValidation,
            ["poseSource"] = poseSource,
            ["rotationMode"] = rotationMode,
            ["eulerOrder"] = eulerOrder,
            ["eulerConvention"] = eulerConvention,
            ["angleUnit"] = VisionRotation3D.AngleUnit,
            ["coordinateJson"] = pose.ToUnified().ToJson(),
            ["provenanceJson"] = provenanceJson,
            ["diagnostics"] = diagnostics
        };
        if (outputs.TryGetValue("positionError", out var positionErrorValue)) summary["positionError"] = positionErrorValue.Value;
        if (outputs.TryGetValue("angleErrorDeg", out var angleErrorValue)) summary["angleErrorDeg"] = angleErrorValue.Value;

        var envelope = new CoordinateEnvelope
        {
            Valid = pose.Valid, SourceFrame = frame, TargetFrame = frame, Unit = unit, TransformPath = frame,
            Warnings = CoordinateWarnings.Collect((frameValidation == "unverified", CoordinateWarnings.UnverifiedFrame),
                (!pose.Valid, CoordinateWarnings.InvalidCoordinate))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));

        double ReadNumber(string name, double fallback)
        {
            var value = context.TryGetValue(name, out _) ? context.RequireNumber(name) : node.GetDouble(name, fallback);
            if (!double.IsFinite(value) || Math.Abs(value) > 1e9)
                throw new InvalidOperationException($"coordinate.pose3D {name} must be finite and within +/-1e9.");
            return value;
        }
    }
}
