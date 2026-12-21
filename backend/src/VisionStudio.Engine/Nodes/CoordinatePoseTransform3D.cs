using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static partial class CoordinatePoseTransformImplementation
{
    private static ValueTask<NodeExecutorResult> Execute3D(NodeExecutionContext context, NodeDefinition node, VisionValue poseValue, VisionValue transformValue, RobotOptions options)
    {
        var pose = CoordinateValidation.RequireFinitePose(poseValue.Require<VisionCoordinatePose3D>("pose3D"), "pose3D");
        CoordinateValidation.RequireMagnitude(pose.X, "pose3D.x", 1e12);
        CoordinateValidation.RequireMagnitude(pose.Y, "pose3D.y", 1e12);
        CoordinateValidation.RequireMagnitude(pose.Z, "pose3D.z", 1e12);
        var transform = transformValue.Require<VisionTransform3D>("transform3D");
        var rigid = ValidateRigidTransform3D(transform);
        CoordinateValidation.RequireFrameUnitMatch(pose.Frame, pose.Unit, transform.SourceFrame, transform.Unit, "coordinate.transformCoordinatePose");
        var m = transform.Matrix;
        var x = m[0] * pose.X + m[1] * pose.Y + m[2] * pose.Z + m[3];
        var y = m[4] * pose.X + m[5] * pose.Y + m[6] * pose.Z + m[7];
        var z = m[8] * pose.X + m[9] * pose.Y + m[10] * pose.Z + m[11];
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) || Math.Abs(x) > 1e12 || Math.Abs(y) > 1e12 || Math.Abs(z) > 1e12)
            throw new InvalidOperationException("coordinate.transformCoordinatePose.rangeExceeded: transformed coordinates are non-finite or beyond +/-1e12.");
        var transformRotation = VisionRotation3D.RotationMatrixToQuaternion([m[0], m[1], m[2], m[4], m[5], m[6], m[8], m[9], m[10]]);
        var poseQuaternion = VisionRotation3D.NormalizeQuaternion(pose.Qw, pose.Qx, pose.Qy, pose.Qz, "pose3D quaternion");
        // Explicit composition order: transform after pose. Column vectors: R_target = R_transform * R_pose, q_target = q_transform (x) q_pose.
        var product = VisionRotation3D.Multiply(transformRotation, poseQuaternion);
        var qOut = VisionRotation3D.NormalizeQuaternion(product.W, product.X, product.Y, product.Z, "composed rotation");
        VisionCoordinateUncertainty? uncertainty = null;
        if (pose.Uncertainty is { } u)
        {
            var sx2 = u.SigmaX * u.SigmaX; var sy2 = u.SigmaY * u.SigmaY; var sz2 = u.SigmaZ * u.SigmaZ;
            uncertainty = new VisionCoordinateUncertainty(
                Math.Sqrt(m[0] * m[0] * sx2 + m[1] * m[1] * sy2 + m[2] * m[2] * sz2),
                Math.Sqrt(m[4] * m[4] * sx2 + m[5] * m[5] * sy2 + m[6] * m[6] * sz2),
                Math.Sqrt(m[8] * m[8] * sx2 + m[9] * m[9] * sy2 + m[10] * m[10] * sz2), u.Confidence);
        }
        var result = new VisionCoordinatePose3D(x, y, z, qOut.W, qOut.X, qOut.Y, qOut.Z, transform.TargetFrame, transform.Unit, pose.Timestamp, pose.Valid, uncertainty);
        CoordinateValidation.RequireFinitePose(result, "transformed pose3D");
        var eulerOrder = VisionRotation3D.RequireEulerOrder(node.GetString("eulerOrder", "ZYX"));
        var eulerConvention = VisionRotation3D.RequireEulerConvention(node.GetString("eulerConvention", "intrinsic"));
        var eulerComposition = VisionRotation3D.Composition(eulerOrder, eulerConvention);
        var (ex, ey, ez) = VisionRotation3D.QuaternionToEuler(qOut.W, qOut.X, qOut.Y, qOut.Z, eulerOrder, eulerConvention);
        var rotationMatrix = VisionRotation3D.QuaternionToRotationMatrix(qOut.W, qOut.X, qOut.Y, qOut.Z);
        var rotationMatrixJson = JsonSerializer.Serialize(rotationMatrix);
        var quaternionJson = JsonSerializer.Serialize(new { w = qOut.W, x = qOut.X, y = qOut.Y, z = qOut.Z, order = "wxyz", convention = "Hamilton; active rotation; maps local pose axes to frame axes" });
        var (path, pathNodesJson, hopCount, resolvedFromTree) = ResolvePath(context, pose.Frame, result.Frame);
        var positionErrorX = x - pose.X; var positionErrorY = y - pose.Y; var positionErrorZ = z - pose.Z;
        var positionError = Math.Sqrt(positionErrorX * positionErrorX + positionErrorY * positionErrorY + positionErrorZ * positionErrorZ);
        var orientationErrorDeg = VisionRotation3D.RotationErrorDeg(pose.Qw, pose.Qx, pose.Qy, pose.Qz, qOut.W, qOut.X, qOut.Y, qOut.Z);
        var (baseFrame, toolFrame) = ResolveRobotFrames(options, result.Frame, transform.SourceFrame);
        var robotTcpX = x + rotationMatrix[0] * options.TcpOffsetX + rotationMatrix[1] * options.TcpOffsetY + rotationMatrix[2] * options.TcpOffsetZ;
        var robotTcpY = y + rotationMatrix[3] * options.TcpOffsetX + rotationMatrix[4] * options.TcpOffsetY + rotationMatrix[5] * options.TcpOffsetZ;
        var robotTcpZ = z + rotationMatrix[6] * options.TcpOffsetX + rotationMatrix[7] * options.TcpOffsetY + rotationMatrix[8] * options.TcpOffsetZ;
        CoordinateValidation.RequireMagnitude(robotTcpX, "robotTcpX", 1e12);
        CoordinateValidation.RequireMagnitude(robotTcpY, "robotTcpY", 1e12);
        CoordinateValidation.RequireMagnitude(robotTcpZ, "robotTcpZ", 1e12);
        var workspace = ValidateWorkspace(options, robotTcpX, robotTcpY, robotTcpZ, true, result.Unit);
        const string rotationCompositionOrder = "transformAfterPose";
        const string rotationComposition = "R_target = R_transform * R_pose (column vectors; transform rotation applied after pose rotation; quaternion q_target = q_transform (x) q_pose)";
        var coordinateJson = result.ToUnified().ToJson();
        var comparisonJson = JsonSerializer.Serialize(new
        {
            poseType = "Pose3D",
            before = new { frame = pose.Frame, unit = pose.Unit, x = pose.X, y = pose.Y, z = pose.Z, qw = pose.Qw, qx = pose.Qx, qy = pose.Qy, qz = pose.Qz },
            after = new { frame = result.Frame, unit = result.Unit, x, y, z, qw = qOut.W, qx = qOut.X, qy = qOut.Y, qz = qOut.Z },
            delta = new { positionErrorX, positionErrorY, positionErrorZ, positionError, orientationErrorDeg },
            convention = "after - before; source/target coordinates compared numerically; orientation error is geodesic 2*acos(|dot(q_before,q_after)|) in [0,180]"
        });
        var tcpOffsetJson = JsonSerializer.Serialize(new { x = options.TcpOffsetX, y = options.TcpOffsetY, z = options.TcpOffsetZ, unit = result.Unit, appliedIn = "tool-local; rotated by output pose rotation" });
        var robotTargetJson = JsonSerializer.Serialize(new
        {
            poseType = "Pose3D", x = robotTcpX, y = robotTcpY, z = robotTcpZ, qw = qOut.W, qx = qOut.X, qy = qOut.Y, qz = qOut.Z,
            eulerXDeg = ex, eulerYDeg = ey, eulerZDeg = ez, eulerOrder, eulerConvention, eulerComposition,
            frame = result.Frame, unit = result.Unit, robot = options.Robot, guidanceMode = options.GuidanceMode, baseFrame, toolFrame,
            tcpOffset = new { x = options.TcpOffsetX, y = options.TcpOffsetY, z = options.TcpOffsetZ, unit = result.Unit },
            calibrationAsset = options.CalibrationAsset, calibrationVersion = options.CalibrationVersion, calibrationStatus = options.CalibrationStatus,
            workspace = new { enforced = options.EnforceWorkspace, workspace.Checked, workspace.Valid, boundsJson = workspace.BoundsJson }
        });
        var diag = CoordinateValidation.Diagnostics("coordinate.transformCoordinatePose",
            ("poseType", "Pose3D"), ("poseFrame", pose.Frame), ("transformSourceFrame", transform.SourceFrame), ("poseUnit", pose.Unit), ("transformSourceUnit", transform.Unit),
            ("inputX", pose.X), ("inputY", pose.Y), ("inputZ", pose.Z), ("outputX", x), ("outputY", y), ("outputZ", z),
            ("qw", qOut.W), ("qx", qOut.X), ("qy", qOut.Y), ("qz", qOut.Z), ("eulerXDeg", ex), ("eulerYDeg", ey), ("eulerZDeg", ez),
            ("eulerOrder", eulerOrder), ("eulerConvention", eulerConvention), ("eulerComposition", eulerComposition), ("rotationRepresentation", "quaternion"),
            ("determinant", rigid.Determinant), ("conditionNumber", 1), ("rigidValidation", rigid), ("targetFrame", result.Frame), ("unit", result.Unit),
            ("angleUnit", "deg"), ("angleInterval", "(-180,180]"), ("angleDirection", "CCW-positive"), ("handedness", "rightHanded"),
            ("rotationCompositionOrder", rotationCompositionOrder), ("rotationComposition", rotationComposition),
            ("path", path), ("hopCount", hopCount), ("resolvedFromTree", resolvedFromTree),
            ("positionError", positionError), ("positionErrorX", positionErrorX), ("positionErrorY", positionErrorY), ("positionErrorZ", positionErrorZ), ("orientationErrorDeg", orientationErrorDeg),
            ("baseFrame", baseFrame), ("toolFrame", toolFrame), ("tcpOffsetX", options.TcpOffsetX), ("tcpOffsetY", options.TcpOffsetY), ("tcpOffsetZ", options.TcpOffsetZ), ("tcpOffsetUnit", result.Unit),
            ("robotTcpX", robotTcpX), ("robotTcpY", robotTcpY), ("robotTcpZ", robotTcpZ), ("robot", options.Robot), ("guidanceMode", options.GuidanceMode),
            ("calibrationAsset", options.CalibrationAsset), ("calibrationVersion", options.CalibrationVersion), ("calibrationStatus", options.CalibrationStatus),
            ("workspaceChecked", workspace.Checked), ("workspaceValid", workspace.Valid), ("workspaceBoundsJson", workspace.BoundsJson),
            ("timestamp", result.Timestamp?.ToString("o") ?? ""), ("valid", result.Valid), ("uncertaintyPropagated", pose.Uncertainty is not null));
        var envelope = new CoordinateEnvelope
        {
            Valid = result.Valid, SourceFrame = pose.Frame, TargetFrame = result.Frame, Unit = result.Unit, TransformPath = path,
            ConditionNumber = 1, Residual = rigid.Residual, Warnings = CoordinateWarnings.Collect((!result.Valid, CoordinateWarnings.InvalidCoordinate))
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["pose3D"] = VisionValue.CoordinatePose3D(result), ["poseType"] = VisionValue.String("Pose3D"), ["x"] = VisionValue.Double(x), ["y"] = VisionValue.Double(y), ["z"] = VisionValue.Double(z),
            ["qw"] = VisionValue.Double(qOut.W), ["qx"] = VisionValue.Double(qOut.X), ["qy"] = VisionValue.Double(qOut.Y), ["qz"] = VisionValue.Double(qOut.Z), ["quaternionJson"] = VisionValue.String(quaternionJson),
            ["eulerXDeg"] = VisionValue.Double(ex), ["eulerYDeg"] = VisionValue.Double(ey), ["eulerZDeg"] = VisionValue.Double(ez), ["eulerOrder"] = VisionValue.String(eulerOrder), ["eulerConvention"] = VisionValue.String(eulerConvention), ["eulerComposition"] = VisionValue.String(eulerComposition),
            ["rotationRepresentation"] = VisionValue.String("quaternion"), ["angleUnit"] = VisionValue.String("deg"), ["angleDirection"] = VisionValue.String("CCW-positive"), ["handedness"] = VisionValue.String("rightHanded"),
            ["rotationCompositionOrder"] = VisionValue.String(rotationCompositionOrder), ["rotationComposition"] = VisionValue.String(rotationComposition), ["rotationMatrixJson"] = VisionValue.String(rotationMatrixJson),
            ["frame"] = VisionValue.String(result.Frame), ["unit"] = VisionValue.String(result.Unit), ["determinant"] = VisionValue.Double(rigid.Determinant), ["conditionNumber"] = VisionValue.Double(1), ["coordinateJson"] = VisionValue.String(coordinateJson),
            ["path"] = VisionValue.String(path), ["pathNodes"] = VisionValue.String(pathNodesJson), ["hopCount"] = VisionValue.Integer(hopCount), ["resolvedFromTree"] = VisionValue.Boolean(resolvedFromTree),
            ["positionError"] = VisionValue.Double(positionError), ["positionErrorX"] = VisionValue.Double(positionErrorX), ["positionErrorY"] = VisionValue.Double(positionErrorY), ["positionErrorZ"] = VisionValue.Double(positionErrorZ), ["orientationErrorDeg"] = VisionValue.Double(orientationErrorDeg),
            ["comparisonJson"] = VisionValue.String(comparisonJson), ["robotTargetJson"] = VisionValue.String(robotTargetJson), ["robotTcpX"] = VisionValue.Double(robotTcpX), ["robotTcpY"] = VisionValue.Double(robotTcpY), ["robotTcpZ"] = VisionValue.Double(robotTcpZ), ["robotTargetRDeg"] = VisionValue.Double(0),
            ["baseFrame"] = VisionValue.String(baseFrame), ["toolFrame"] = VisionValue.String(toolFrame),
            ["tcpOffsetX"] = VisionValue.Double(options.TcpOffsetX), ["tcpOffsetY"] = VisionValue.Double(options.TcpOffsetY), ["tcpOffsetZ"] = VisionValue.Double(options.TcpOffsetZ), ["tcpOffsetUnit"] = VisionValue.String(result.Unit), ["tcpOffsetJson"] = VisionValue.String(tcpOffsetJson),
            ["calibrationAsset"] = VisionValue.String(options.CalibrationAsset), ["calibrationVersion"] = VisionValue.String(options.CalibrationVersion), ["calibrationStatus"] = VisionValue.String(options.CalibrationStatus),
            ["workspaceChecked"] = VisionValue.Boolean(workspace.Checked), ["workspaceValid"] = VisionValue.Boolean(workspace.Valid), ["workspaceBoundsJson"] = VisionValue.String(workspace.BoundsJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>
        {
            ["pose"] = $"X={x:0.###}, Y={y:0.###}, Z={z:0.###}, Q=({qOut.W:0.####},{qOut.X:0.####},{qOut.Y:0.####},{qOut.Z:0.####})", ["poseType"] = "Pose3D", ["frame"] = result.Frame, ["unit"] = result.Unit,
            ["path"] = path, ["positionError"] = positionError, ["orientationErrorDeg"] = orientationErrorDeg, ["baseFrame"] = baseFrame, ["toolFrame"] = toolFrame,
            ["calibrationAsset"] = options.CalibrationAsset, ["calibrationVersion"] = options.CalibrationVersion, ["workspaceChecked"] = workspace.Checked,
            ["robotTargetJson"] = robotTargetJson, ["comparisonJson"] = comparisonJson, ["coordinateJson"] = coordinateJson, ["diagnostics"] = diag
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish("coordinate.transformCoordinatePose", new NodeExecutorResult(outputs, summary), envelope));
    }
}
