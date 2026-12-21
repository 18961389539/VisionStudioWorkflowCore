using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class TransformPoseOutputs
{
    public static NodeExecutorResult Build(PoseTransformOutcome o)
    {
        VisionCoordinatePose2D? pose2D = null;
        VisionCoordinatePose3D? pose3D = null;
        string coordinateJson;
        if (o.IsThreeD)
        {
            var pose = new VisionCoordinatePose3D(o.X, o.Y, o.Z, o.Qw, o.Qx, o.Qy, o.Qz, o.Frame, o.Unit, o.Timestamp, true, default);
            pose3D = pose;
            coordinateJson = pose.ToUnified().ToJson();
        }
        else
        {
            var pose = new VisionCoordinatePose2D(o.X, o.Y, o.GeometricThetaDeg, o.Frame, o.Unit, 0, o.Timestamp, true, default);
            pose2D = pose;
            coordinateJson = pose.ToUnified().ToJson();
        }
        var distortionApplied = o.DistortionMode != "none";
        var options = o.Options;
        PoseRobotResult? robot = options.EmitRobotTarget ? TransformPoseRobot.Build(o) : null;
        var workspaceChecked = robot?.WorkspaceChecked ?? false;
        var workspaceValid = robot?.WorkspaceValid ?? true;
        var workspaceBoundsJson = robot?.WorkspaceBoundsJson ?? "";
        var inputPose = o.InputPose;
        var diag = CoordinateValidation.Diagnostics("coordinate.transformPose",
            ("mode", o.Mode), ("inputPoseType", o.InputPoseType),
            ("sourcePixelX", inputPose.HasValue ? (object)inputPose.Value.X : null), ("sourcePixelY", inputPose.HasValue ? (object)inputPose.Value.Y : null),
            ("inputThetaDeg", inputPose.HasValue ? (object)inputPose.Value.ThetaDeg : null),
            ("inputThetaInternalDeg", inputPose.HasValue ? (object)TransformPoseImplementation.InternalInputTheta(options, inputPose.Value.ThetaDeg) : null),
            ("poseSource", options.PoseSource), ("poseSourceKind", o.PoseSourceKind),
            ("confidence", o.Confidence.HasValue ? (object)o.Confidence.Value : null), ("confidenceKnown", o.ConfidenceKnown), ("minConfidence", options.MinConfidence),
            ("rotationDirection", options.RotationDirection), ("angleRange", options.AngleRange),
            ("angleInterval", options.AngleRange == "signed180" ? "(-180,180]" : "[0,360)"),
            ("outputX", o.X), ("outputY", o.Y), ("outputZ", o.IsThreeD ? (object)o.Z : null),
            ("outputThetaDeg", o.ReportedThetaDeg), ("geometricThetaDeg", o.GeometricThetaDeg),
            ("qw", o.IsThreeD ? (object)o.Qw : null), ("qx", o.IsThreeD ? (object)o.Qx : null), ("qy", o.IsThreeD ? (object)o.Qy : null), ("qz", o.IsThreeD ? (object)o.Qz : null),
            ("eulerXDeg", o.IsThreeD ? (object)o.EulerXDeg : null), ("eulerYDeg", o.IsThreeD ? (object)o.EulerYDeg : null), ("eulerZDeg", o.IsThreeD ? (object)o.EulerZDeg : null),
            ("eulerOrder", o.EulerOrder), ("eulerConvention", o.EulerConvention), ("eulerComposition", o.EulerComposition),
            ("determinant", o.Determinant), ("handedness", o.HandednessChanged ? "mirrored" : "preserved"), ("handednessChanged", o.HandednessChanged),
            ("transformType", o.TransformType), ("conditionNumber", o.ConditionNumber), ("transformChain", o.TransformChain),
            ("sourceFrame", o.SourceFrame), ("targetFrame", o.Frame), ("unit", o.Unit), ("transformId", o.TransformId), ("timestamp", o.Timestamp?.ToString("o") ?? ""),
            ("calibrationAsset", o.Binding.Asset), ("calibrationVersion", o.Binding.Version), ("calibrationStatus", o.Binding.Status),
            ("calibrationHash", o.Calibration?.Hash ?? ""), ("calibrationLensModel", o.Calibration?.LensModel ?? ""),
            ("calibrationImageWidth", o.Calibration?.Model.ImageWidth), ("calibrationImageHeight", o.Calibration?.Model.ImageHeight), ("calibrationRms", o.Calibration?.Model.Rms),
            ("distortionModel", o.DistortionMode), ("distortionApplied", distortionApplied), ("pixelConvention", options.PixelConvention),
            ("roiOffsetX", options.RoiOffsetX), ("roiOffsetY", options.RoiOffsetY), ("imageScaleX", options.ImageScaleX), ("imageScaleY", options.ImageScaleY),
            ("calibrationPixelX", o.PixelMapped ? (object)o.CalX : null), ("calibrationPixelY", o.PixelMapped ? (object)o.CalY : null),
            ("undistortedPixelX", o.PixelMapped ? (object)o.UndistX : null), ("undistortedPixelY", o.PixelMapped ? (object)o.UndistY : null),
            ("extrinsicsUsed", o.ExtrinsicsUsed), ("rayScale", o.RayScale.HasValue ? (object)o.RayScale.Value : null),
            ("reprojectionRmsPx", o.ReprojectionRmsPx.HasValue ? (object)o.ReprojectionRmsPx.Value : null),
            ("robotTargetEmitted", robot is not null), ("robot", options.Robot), ("guidanceMode", options.GuidanceMode),
            ("baseFrame", robot?.BaseFrame ?? ""), ("toolFrame", robot?.ToolFrame ?? ""),
            ("robotTcpX", robot?.TcpX), ("robotTcpY", robot?.TcpY), ("robotTcpZ", robot?.TcpZ),
            ("workspaceChecked", workspaceChecked), ("workspaceValid", workspaceValid), ("workspaceBoundsJson", workspaceBoundsJson));

        var warnings = CoordinateWarnings.Collect(
            (o.HandednessChanged, CoordinateWarnings.HandednessChanged),
            (o.Mode == "planar" && o.TransformType != "rigid", CoordinateWarnings.NonRigidTransform),
            (o.Calibration is not null && o.Binding.Status == "unbound", CoordinateWarnings.CalibrationAssetUnbound));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["x"] = VisionValue.Double(o.X), ["y"] = VisionValue.Double(o.Y), ["thetaDeg"] = VisionValue.Double(o.ReportedThetaDeg),
            ["frame"] = VisionValue.String(o.Frame), ["unit"] = VisionValue.String(o.Unit),
            ["inputPoseType"] = VisionValue.String(o.InputPoseType), ["poseSource"] = VisionValue.String(options.PoseSource), ["poseSourceKind"] = VisionValue.String(o.PoseSourceKind),
            ["confidenceKnown"] = VisionValue.Boolean(o.ConfidenceKnown), ["rotationDirection"] = VisionValue.String(options.RotationDirection), ["angleRange"] = VisionValue.String(options.AngleRange),
            ["calibrationAsset"] = VisionValue.String(o.Binding.Asset), ["calibrationVersion"] = VisionValue.String(o.Binding.Version), ["calibrationStatus"] = VisionValue.String(o.Binding.Status),
            ["transformChain"] = VisionValue.String(o.TransformChain), ["distortionModel"] = VisionValue.String(o.DistortionMode), ["distortionApplied"] = VisionValue.Boolean(distortionApplied), ["extrinsicsUsed"] = VisionValue.Boolean(o.ExtrinsicsUsed),
            ["workspaceChecked"] = VisionValue.Boolean(workspaceChecked), ["workspaceValid"] = VisionValue.Boolean(workspaceValid), ["workspaceBoundsJson"] = VisionValue.String(workspaceBoundsJson),
            ["coordinateJson"] = VisionValue.String(coordinateJson), ["diagnostics"] = VisionValue.String(diag)
        };
        if (o.IsThreeD)
        {
            outputs["pose3D"] = VisionValue.CoordinatePose3D(pose3D!.Value);
            outputs["z"] = VisionValue.Double(o.Z); outputs["qw"] = VisionValue.Double(o.Qw); outputs["qx"] = VisionValue.Double(o.Qx); outputs["qy"] = VisionValue.Double(o.Qy); outputs["qz"] = VisionValue.Double(o.Qz);
            outputs["eulerXDeg"] = VisionValue.Double(o.EulerXDeg); outputs["eulerYDeg"] = VisionValue.Double(o.EulerYDeg); outputs["eulerZDeg"] = VisionValue.Double(o.EulerZDeg);
            outputs["eulerOrder"] = VisionValue.String(o.EulerOrder); outputs["eulerConvention"] = VisionValue.String(o.EulerConvention); outputs["eulerComposition"] = VisionValue.String(o.EulerComposition);
        }
        else
        {
            outputs["pose"] = VisionValue.CoordinatePose(pose2D!.Value);
            if (o.HasHandedness) outputs["handednessChanged"] = VisionValue.Boolean(o.HandednessChanged);
        }
        if (o.PixelMapped)
        {
            outputs["calibrationPixelX"] = VisionValue.Double(o.CalX); outputs["calibrationPixelY"] = VisionValue.Double(o.CalY);
            outputs["undistortedPixelX"] = VisionValue.Double(o.UndistX); outputs["undistortedPixelY"] = VisionValue.Double(o.UndistY);
        }
        if (o.RayScale.HasValue) outputs["rayScale"] = VisionValue.Double(o.RayScale.Value);
        if (o.Calibration is not null) outputs["calibrationHash"] = VisionValue.String(o.Calibration.Hash);
        if (o.Confidence.HasValue) outputs["poseConfidence"] = VisionValue.Double(o.Confidence.Value);
        if (o.ReprojectionRmsPx.HasValue) outputs["reprojectionRmsPx"] = VisionValue.Double(o.ReprojectionRmsPx.Value);
        if (robot is not null)
        {
            if (robot.RobotTarget.HasValue) outputs["robotTarget"] = VisionValue.RobotTarget(robot.RobotTarget.Value);
            outputs["robotTargetJson"] = VisionValue.String(robot.RobotTargetJson ?? "");
            outputs["robotTcpX"] = VisionValue.Double(robot.TcpX); outputs["robotTcpY"] = VisionValue.Double(robot.TcpY); outputs["robotTcpZ"] = VisionValue.Double(robot.TcpZ);
            outputs["baseFrame"] = VisionValue.String(robot.BaseFrame); outputs["toolFrame"] = VisionValue.String(robot.ToolFrame);
            outputs["tcpOffsetX"] = VisionValue.Double(options.TcpOffsetX); outputs["tcpOffsetY"] = VisionValue.Double(options.TcpOffsetY); outputs["tcpOffsetZ"] = VisionValue.Double(options.TcpOffsetZ);
        }
        var envelope = new CoordinateEnvelope
        {
            Valid = true, SourceFrame = o.SourceFrame, TargetFrame = o.Frame, Unit = o.Unit,
            TransformPath = o.TransformChain, ConditionNumber = o.ConditionNumber, Warnings = warnings
        };
        var summary = new Dictionary<string, object?>
        {
            ["x"] = Math.Round(o.X, 4), ["y"] = Math.Round(o.Y, 4), ["thetaDeg"] = Math.Round(o.ReportedThetaDeg, 4),
            ["frame"] = o.Frame, ["unit"] = o.Unit, ["inputPoseType"] = o.InputPoseType, ["poseSource"] = options.PoseSource, ["poseSourceKind"] = o.PoseSourceKind,
            ["calibrationAsset"] = o.Binding.Asset, ["calibrationVersion"] = o.Binding.Version, ["calibrationStatus"] = o.Binding.Status, ["transformChain"] = o.TransformChain,
            ["confidenceKnown"] = o.ConfidenceKnown, ["poseConfidence"] = o.Confidence.HasValue ? o.Confidence.Value : null,
            ["handednessChanged"] = o.HandednessChanged, ["robotTargetEmitted"] = robot is not null,
            ["coordinateJson"] = coordinateJson, ["diagnostics"] = diag
        };
        return CoordinateNodeDiagnostics.Finish("coordinate.transformPose", new NodeExecutorResult(outputs, summary), envelope);
    }
}
