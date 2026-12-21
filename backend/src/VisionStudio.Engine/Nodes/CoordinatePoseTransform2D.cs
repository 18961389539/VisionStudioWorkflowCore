using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static partial class CoordinatePoseTransformImplementation
{
    public static ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var has2D = context.TryGetValue("pose", out var pose2DValue);
        var has3D = context.TryGetValue("pose3D", out var pose3DValue);
        if (has2D && has3D)
            throw new InvalidOperationException("coordinate.transformCoordinatePose.conflictingInputs: connect exactly one of pose (CoordinatePose2D) or pose3D (CoordinatePose3D).");
        if (!has2D && !has3D)
            throw new InvalidOperationException("coordinate.transformCoordinatePose.poseRequired: connect pose (CoordinatePose2D) or pose3D (CoordinatePose3D).");
        var has2DTransform = context.TryGetValue("transform", out var transform2DValue);
        var has3DTransform = context.TryGetValue("transform3D", out var transform3DValue);
        var options = ReadRobotOptions(node);
        if (has2D)
        {
            if (has3DTransform)
                throw new InvalidOperationException("coordinate.transformCoordinatePose.conflictingInputs: pose (CoordinatePose2D) requires transform (Transform2D), not transform3D.");
            if (!has2DTransform)
                throw new InvalidOperationException("coordinate.transformCoordinatePose.transformRequired: connect transform (Transform2D) for pose (CoordinatePose2D).");
            return Execute2D(context, node, pose2DValue, transform2DValue, options);
        }
        if (has2DTransform)
            throw new InvalidOperationException("coordinate.transformCoordinatePose.conflictingInputs: pose3D (CoordinatePose3D) requires transform3D (Transform3D), not transform.");
        if (!has3DTransform)
            throw new InvalidOperationException("coordinate.transformCoordinatePose.transformRequired: connect transform3D (Transform3D) for pose3D (CoordinatePose3D).");
        return Execute3D(context, node, pose3DValue, transform3DValue, options);
    }

    private static ValueTask<NodeExecutorResult> Execute2D(NodeExecutionContext context, NodeDefinition node, VisionValue poseValue, VisionValue transformValue, RobotOptions options)
    {
        var pose = CoordinateValidation.RequireFinitePose(poseValue.Require<VisionCoordinatePose2D>("pose"), "pose");
        CoordinateValidation.RequireMagnitude(pose.X, "pose.x", 1e12);
        CoordinateValidation.RequireMagnitude(pose.Y, "pose.y", 1e12);
        var transform = transformValue.Require<VisionTransform2D>("transform");
        var det = CoordinateValidation.ValidateTransform(transform, "transform");
        var conditionNumber = CoordinateValidation.ConditionNumber(transform);
        if (!double.IsFinite(conditionNumber) || conditionNumber > 1e12)
            throw new InvalidOperationException($"coordinate.transformCoordinatePose condition number {conditionNumber:0.####e0} exceeds 1e12; the local Jacobian is too distorted to orient the pose.");
        CoordinateValidation.RequireFrameUnitMatch(pose.Frame, pose.Unit, transform.SourceFrame, transform.SourceUnit, "coordinate.transformCoordinatePose");
        var q = CoordinateValidation.RequireFinitePose(VisionTransform2DMath.Apply(transform, pose), "transformed pose");
        CoordinateValidation.RequireMagnitude(q.X, "transformed pose.x", 1e12);
        CoordinateValidation.RequireMagnitude(q.Y, "transformed pose.y", 1e12);
        var jacobianX = new[] { transform.H00, transform.H10 };
        var jacobianY = new[] { transform.H01, transform.H11 };
        var jacobianXLength = double.Hypot(jacobianX[0], jacobianX[1]);
        var jacobianYLength = double.Hypot(jacobianY[0], jacobianY[1]);
        if (!double.IsFinite(jacobianXLength) || jacobianXLength < 1e-12)
            throw new InvalidOperationException("coordinate.transformCoordinatePose local X-axis Jacobian is degenerate; orientation is undefined.");
        var matrixType = CoordinateValidation.MatrixType(transform);
        var (path, pathNodesJson, hopCount, resolvedFromTree) = ResolvePath(context, pose.Frame, q.Frame);
        var positionErrorX = q.X - pose.X;
        var positionErrorY = q.Y - pose.Y;
        var positionError = double.Hypot(positionErrorX, positionErrorY);
        var signedAngleErrorDeg = VisionTransform2D.NormalizeAngleDeg(q.ThetaDeg - pose.ThetaDeg);
        var orientationErrorDeg = Math.Abs(signedAngleErrorDeg);
        var (baseFrame, toolFrame) = ResolveRobotFrames(options, q.Frame, transform.SourceFrame);
        var radians = q.ThetaDeg * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var robotTcpX = q.X + cos * options.TcpOffsetX - sin * options.TcpOffsetY;
        var robotTcpY = q.Y + sin * options.TcpOffsetX + cos * options.TcpOffsetY;
        var robotTcpZ = q.Z + options.TcpOffsetZ;
        CoordinateValidation.RequireMagnitude(robotTcpX, "robotTcpX", 1e12);
        CoordinateValidation.RequireMagnitude(robotTcpY, "robotTcpY", 1e12);
        CoordinateValidation.RequireMagnitude(robotTcpZ, "robotTcpZ", 1e12);
        var workspace = ValidateWorkspace(options, robotTcpX, robotTcpY, null, false, q.Unit);
        var handedness = det < 0 ? "leftHandedMirrored" : "rightHanded";
        const string rotationCompositionOrder = "transformAfterPose";
        const string rotationComposition = "R_target = R_transform * R_pose (column vectors; rigid 2D: theta_target = theta_transform + theta_pose, CCW-positive degrees); non-rigid uses the normalized Jacobian local-X-axis mapping";
        var rotationMatrixJson = JsonSerializer.Serialize(new[] { cos, -sin, sin, cos });
        var coordinateJson = q.ToUnified().ToJson();
        var robotTarget = new VisionRobotTarget2D(robotTcpX, robotTcpY, q.ThetaDeg, q.Frame, q.Unit, options.Robot, options.GuidanceMode, robotTcpZ, q.Timestamp, q.Valid, q.Uncertainty);
        var comparisonJson = JsonSerializer.Serialize(new
        {
            poseType = "Pose2D",
            before = new { frame = pose.Frame, unit = pose.Unit, x = pose.X, y = pose.Y, z = pose.Z, thetaDeg = pose.ThetaDeg },
            after = new { frame = q.Frame, unit = q.Unit, x = q.X, y = q.Y, z = q.Z, thetaDeg = q.ThetaDeg },
            delta = new { positionErrorX, positionErrorY, positionError, signedAngleErrorDeg, orientationErrorDeg },
            convention = "after - before; source and target coordinates are compared numerically; rigid same-scale transforms are directly comparable"
        });
        var tcpOffsetJson = JsonSerializer.Serialize(new { x = options.TcpOffsetX, y = options.TcpOffsetY, z = options.TcpOffsetZ, unit = q.Unit, appliedIn = "tool-local; rotated by output pose orientation" });
        var robotTargetJson = JsonSerializer.Serialize(new
        {
            poseType = "Pose2D", x = robotTcpX, y = robotTcpY, z = robotTcpZ, thetaDeg = q.ThetaDeg, frame = q.Frame, unit = q.Unit,
            robot = options.Robot, guidanceMode = options.GuidanceMode, baseFrame, toolFrame,
            tcpOffset = new { x = options.TcpOffsetX, y = options.TcpOffsetY, z = options.TcpOffsetZ, unit = q.Unit },
            calibrationAsset = options.CalibrationAsset, calibrationVersion = options.CalibrationVersion, calibrationStatus = options.CalibrationStatus,
            workspace = new { enforced = options.EnforceWorkspace, workspace.Checked, workspace.Valid, boundsJson = workspace.BoundsJson }
        });
        return Finish2D(pose, q, transform, det, conditionNumber, matrixType, jacobianX, jacobianY, jacobianXLength, jacobianYLength, options, path, pathNodesJson, hopCount, resolvedFromTree, positionError, positionErrorX, positionErrorY, orientationErrorDeg, signedAngleErrorDeg, handedness, rotationCompositionOrder, rotationComposition, rotationMatrixJson, coordinateJson, comparisonJson, tcpOffsetJson, robotTargetJson, robotTarget, robotTcpX, robotTcpY, robotTcpZ, baseFrame, toolFrame, workspace);
    }

    private static ValueTask<NodeExecutorResult> Finish2D(VisionCoordinatePose2D pose, VisionCoordinatePose2D q, VisionTransform2D transform, double det, double conditionNumber, string matrixType, double[] jacobianX, double[] jacobianY, double jacobianXLength, double jacobianYLength, RobotOptions options, string path, string pathNodesJson, int hopCount, bool resolvedFromTree, double positionError, double positionErrorX, double positionErrorY, double orientationErrorDeg, double signedAngleErrorDeg, string handedness, string rotationCompositionOrder, string rotationComposition, string rotationMatrixJson, string coordinateJson, string comparisonJson, string tcpOffsetJson, string robotTargetJson, VisionRobotTarget2D robotTarget, double robotTcpX, double robotTcpY, double robotTcpZ, string baseFrame, string toolFrame, (bool Checked, bool Valid, string BoundsJson) workspace)
    {
        var diag = CoordinateValidation.Diagnostics("coordinate.transformCoordinatePose",
            ("poseType", "Pose2D"), ("poseFrame", pose.Frame), ("transformSourceFrame", transform.SourceFrame), ("poseUnit", pose.Unit), ("transformSourceUnit", transform.SourceUnit),
            ("inputX", pose.X), ("inputY", pose.Y), ("inputThetaDeg", pose.ThetaDeg), ("outputX", q.X), ("outputY", q.Y), ("outputThetaDeg", q.ThetaDeg),
            ("determinant", det), ("conditionNumber", conditionNumber), ("jacobianX", jacobianX), ("jacobianY", jacobianY),
            ("jacobianXLength", jacobianXLength), ("jacobianYLength", jacobianYLength), ("targetFrame", q.Frame), ("unit", q.Unit),
            ("orientationRule", "Jacobian local-X-axis mapping"), ("angleUnit", "deg"), ("angleInterval", "(-180,180]"), ("angleDirection", "CCW-positive"),
            ("handedness", handedness), ("rotationCompositionOrder", rotationCompositionOrder), ("rotationComposition", rotationComposition),
            ("transformType", matrixType), ("orientationDistorted", matrixType != "rigid"), ("path", path), ("hopCount", hopCount), ("resolvedFromTree", resolvedFromTree),
            ("positionError", positionError), ("positionErrorX", positionErrorX), ("positionErrorY", positionErrorY),
            ("orientationErrorDeg", orientationErrorDeg), ("signedAngleErrorDeg", signedAngleErrorDeg),
            ("baseFrame", baseFrame), ("toolFrame", toolFrame), ("tcpOffsetX", options.TcpOffsetX), ("tcpOffsetY", options.TcpOffsetY), ("tcpOffsetZ", options.TcpOffsetZ), ("tcpOffsetUnit", q.Unit),
            ("robotTcpX", robotTcpX), ("robotTcpY", robotTcpY), ("robotTcpZ", robotTcpZ), ("robot", options.Robot), ("guidanceMode", options.GuidanceMode),
            ("calibrationAsset", options.CalibrationAsset), ("calibrationVersion", options.CalibrationVersion), ("calibrationStatus", options.CalibrationStatus),
            ("workspaceChecked", workspace.Checked), ("workspaceValid", workspace.Valid), ("workspaceBoundsJson", workspace.BoundsJson),
            ("timestamp", q.Timestamp?.ToString("o") ?? ""), ("valid", q.Valid), ("uncertaintyPropagated", pose.Uncertainty is not null));
        var envelope = new CoordinateEnvelope
        {
            Valid = q.Valid, SourceFrame = pose.Frame, TargetFrame = q.Frame, Unit = q.Unit, TransformPath = path, ConditionNumber = conditionNumber,
            Warnings = CoordinateWarnings.Collect((!q.Valid, CoordinateWarnings.InvalidCoordinate), (matrixType != "rigid", CoordinateWarnings.NonRigidTransform), (det < 0, CoordinateWarnings.HandednessChanged))
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["pose"] = VisionValue.CoordinatePose(q), ["poseType"] = VisionValue.String("Pose2D"), ["x"] = VisionValue.Double(q.X), ["y"] = VisionValue.Double(q.Y),
            ["thetaDeg"] = VisionValue.Double(q.ThetaDeg), ["frame"] = VisionValue.String(q.Frame), ["unit"] = VisionValue.String(q.Unit),
            ["determinant"] = VisionValue.Double(det), ["conditionNumber"] = VisionValue.Double(conditionNumber), ["coordinateJson"] = VisionValue.String(coordinateJson),
            ["angleUnit"] = VisionValue.String("deg"), ["angleDirection"] = VisionValue.String("CCW-positive"), ["handedness"] = VisionValue.String(handedness),
            ["rotationCompositionOrder"] = VisionValue.String(rotationCompositionOrder), ["rotationComposition"] = VisionValue.String(rotationComposition),
            ["rotationMatrixJson"] = VisionValue.String(rotationMatrixJson), ["path"] = VisionValue.String(path), ["pathNodes"] = VisionValue.String(pathNodesJson), ["hopCount"] = VisionValue.Integer(hopCount), ["resolvedFromTree"] = VisionValue.Boolean(resolvedFromTree),
            ["positionError"] = VisionValue.Double(positionError), ["positionErrorX"] = VisionValue.Double(positionErrorX), ["positionErrorY"] = VisionValue.Double(positionErrorY),
            ["orientationErrorDeg"] = VisionValue.Double(orientationErrorDeg), ["signedAngleErrorDeg"] = VisionValue.Double(signedAngleErrorDeg), ["comparisonJson"] = VisionValue.String(comparisonJson),
            ["robotTarget"] = VisionValue.RobotTarget(robotTarget), ["robotTargetJson"] = VisionValue.String(robotTargetJson), ["robotTcpX"] = VisionValue.Double(robotTcpX), ["robotTcpY"] = VisionValue.Double(robotTcpY), ["robotTcpZ"] = VisionValue.Double(robotTcpZ), ["robotTargetRDeg"] = VisionValue.Double(q.ThetaDeg),
            ["baseFrame"] = VisionValue.String(baseFrame), ["toolFrame"] = VisionValue.String(toolFrame),
            ["tcpOffsetX"] = VisionValue.Double(options.TcpOffsetX), ["tcpOffsetY"] = VisionValue.Double(options.TcpOffsetY), ["tcpOffsetZ"] = VisionValue.Double(options.TcpOffsetZ), ["tcpOffsetUnit"] = VisionValue.String(q.Unit), ["tcpOffsetJson"] = VisionValue.String(tcpOffsetJson),
            ["calibrationAsset"] = VisionValue.String(options.CalibrationAsset), ["calibrationVersion"] = VisionValue.String(options.CalibrationVersion), ["calibrationStatus"] = VisionValue.String(options.CalibrationStatus),
            ["workspaceChecked"] = VisionValue.Boolean(workspace.Checked), ["workspaceValid"] = VisionValue.Boolean(workspace.Valid), ["workspaceBoundsJson"] = VisionValue.String(workspace.BoundsJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>
        {
            ["pose"] = $"X={q.X:0.###}, Y={q.Y:0.###}, R={q.ThetaDeg:0.###}", ["poseType"] = "Pose2D", ["frame"] = q.Frame, ["unit"] = q.Unit,
            ["path"] = path, ["positionError"] = positionError, ["orientationErrorDeg"] = orientationErrorDeg, ["baseFrame"] = baseFrame, ["toolFrame"] = toolFrame,
            ["calibrationAsset"] = options.CalibrationAsset, ["calibrationVersion"] = options.CalibrationVersion, ["workspaceChecked"] = workspace.Checked,
            ["robotTargetJson"] = robotTargetJson, ["comparisonJson"] = comparisonJson, ["coordinateJson"] = coordinateJson, ["diagnostics"] = diag
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish("coordinate.transformCoordinatePose", new NodeExecutorResult(outputs, summary), envelope));
    }
}
