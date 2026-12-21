using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class TransformPoseImplementation
{
    public static ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException("coordinate.transformPose requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard("coordinate.transformPose", () => ExecuteCore(context, node, cancellationToken));
    }

    private static ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var options = TransformPoseOptions.Read(context, node);
        var sourceKind = TransformPoseOptions.SourceKind(options.PoseSource);
        var hasPose = context.TryGetValue("pose", out var poseValue);
        var hasPnp = context.TryGetValue("pnpPose", out var pnpValue);
        var hasTransform = context.TryGetValue("transform", out var transformValue);
        var hasExtrinsicInput = context.TryGetValue("extrinsics", out var extrinsicsValue);
        var hasExtrinsics = hasExtrinsicInput || options.ExtrinsicsJson.Length > 0;
        var hasCalibration = options.CalibrationJson.Length > 0;
        var hasCameraToTarget = context.TryGetValue("cameraToTarget", out var cameraToTargetValue);
        double? reprojectionRms = null;
        if (context.TryGetValue("reprojectionRms", out var reprojectionValue))
        {
            reprojectionRms = reprojectionValue.Require<double>("reprojectionRms");
            if (!double.IsFinite(reprojectionRms.Value) || reprojectionRms.Value < 0)
                throw new InvalidOperationException("coordinate.transformPose.invalidParameter: reprojectionRms must be finite and >= 0.");
        }
        if (hasPose && hasPnp)
            throw new InvalidOperationException("coordinate.transformPose.conflictingInputs: connect either pose (Pose2D) or pnpPose (Transform3D), not both.");
        if (!hasPose && !hasPnp)
            throw new InvalidOperationException("coordinate.transformPose.poseRequired: connect pose (Pose2D) or pnpPose (Transform3D from match.pose3d).");

        if (hasPnp)
        {
            if (sourceKind != "pnp")
                throw new InvalidOperationException($"coordinate.transformPose.poseSourceMismatch: pnpPose requires a PnP poseSource label such as match.pose3d:<nodeId>, got '{options.PoseSource}' ({sourceKind}).");
            if (hasTransform || hasExtrinsics)
                throw new InvalidOperationException("coordinate.transformPose.conflictingInputs: pnpPose mode cannot use transform (Transform2D) or extrinsics/extrinsicsJson (2D plane lift); use cameraToTarget for camera-to-target composition.");
            if (!hasCalibration)
                throw new InvalidOperationException("coordinate.transformPose.calibrationRequired: pnpPose mode requires calibrationJson camera intrinsics so the pose carries a calibration basis.");
            return TransformPosePnp.Execute(node, options, sourceKind, pnpValue, hasCameraToTarget ? cameraToTargetValue : null, hasCameraToTarget, reprojectionRms);
        }

        if (sourceKind == "pnp")
            throw new InvalidOperationException($"coordinate.transformPose.poseSourceMismatch: poseSource '{options.PoseSource}' describes a PnP pose but no pnpPose input is connected; connect match.pose3d.pose to pnpPose or correct poseSource.");
        if (hasCameraToTarget)
            throw new InvalidOperationException("coordinate.transformPose.conflictingInputs: cameraToTarget is only valid with pnpPose mode.");
        if (hasTransform && hasExtrinsics)
            throw new InvalidOperationException("coordinate.transformPose.conflictingInputs: connect either transform (Transform2D planar) or extrinsics/extrinsicsJson (calibrationJson intrinsics+extrinsics plane lift), not both.");
        if (!hasTransform && !hasExtrinsics)
            throw new InvalidOperationException("coordinate.transformPose.transformRequired: connect transform (planar Transform2D) or calibrationJson+extrinsics/extrinsicsJson (2D-to-3D plane constraint).");
        if (hasExtrinsics && !hasCalibration)
            throw new InvalidOperationException("coordinate.transformPose.calibrationRequired: 2D-to-3D plane constraint requires calibrationJson with cameraMatrix and distCoeffs.");
        if (hasTransform)
            return TransformPosePlanar.Execute(node, options, sourceKind, poseValue, transformValue, hasCalibration, reprojectionRms);
        return TransformPosePlane.Execute(node, options, sourceKind, poseValue, hasExtrinsicInput, extrinsicsValue, reprojectionRms);
    }

    internal static LoadedCalibration? LoadCalibration(string json, bool required)
    {
        if (json.Length == 0)
        {
            if (required) throw new InvalidOperationException("coordinate.transformPose.calibrationRequired: calibrationJson is required for this mode.");
            return null;
        }
        return TransformPointCalibration.Load(json);
    }

    internal static (double CalX, double CalY, double UndistX, double UndistY) MapPixel(TransformPoseOptions options, LoadedCalibration? calibration, string distortionMode, VisionPoint2D point)
    {
        var centerX = point.X - (options.PixelConvention == "corner" ? 0.5 : 0);
        var centerY = point.Y - (options.PixelConvention == "corner" ? 0.5 : 0);
        var calX = options.RoiOffsetX + centerX / options.ImageScaleX;
        var calY = options.RoiOffsetY + centerY / options.ImageScaleY;
        var (undistX, undistY) = CameraDistortion.UndistortPoint(calibration, distortionMode, calX, calY);
        return (calX, calY, undistX, undistY);
    }

    internal static double InternalInputTheta(TransformPoseOptions options, double thetaDeg)
        => options.RotationDirection == "cw" ? -thetaDeg : thetaDeg;

    internal static double NormalizeSigned(double angleDeg) => VisionTransform2D.NormalizeAngleDeg(angleDeg);

    internal static double ReportedTheta(TransformPoseOptions options, double internalCcwDeg)
    {
        var angle = options.RotationDirection == "cw" ? -internalCcwDeg : internalCcwDeg;
        angle = VisionTransform2D.NormalizeAngleDeg(angle);
        if (options.AngleRange == "unsigned360" && angle < 0) angle += 360;
        if (Math.Abs(angle) < 1e-12) angle = 0;
        return angle;
    }

    internal static (double? Confidence, bool Known) CheckConfidence(TransformPoseOptions options)
    {
        if (options.Confidence < 0) return (null, false);
        if (options.MinConfidence > 0 && options.Confidence < options.MinConfidence)
            throw new InvalidOperationException($"coordinate.transformPose.confidenceTooLow: pose confidence {options.Confidence:0.####} is below minConfidence {options.MinConfidence:0.####}.");
        return (options.Confidence, true);
    }

    internal static string ResolveBaseFrame(TransformPoseOptions options, string targetFrame)
    {
        if (options.BaseFrame.Length == 0) return targetFrame;
        if (!options.BaseFrame.Equals(targetFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformPose.baseFrameMismatch: configured baseFrame '{options.BaseFrame}' does not match transformed pose frame '{targetFrame}'.");
        return options.BaseFrame;
    }

    internal static string ResolveToolFrame(TransformPoseOptions options, string sourceFrame)
        => options.ToolFrame.Length == 0 ? sourceFrame : CoordinateValidation.RequireFrame(options.ToolFrame, "toolFrame");

    internal static (bool Checked, bool Valid, string BoundsJson) ValidateWorkspace(TransformPoseOptions options, double x, double y, double? z, string unit)
    {
        if (!options.EnforceWorkspace) return (false, true, "");
        var includeZ = z.HasValue;
        if (options.WorkspaceMinX >= options.WorkspaceMaxX || options.WorkspaceMinY >= options.WorkspaceMaxY || (includeZ && options.WorkspaceMinZ >= options.WorkspaceMaxZ))
            throw new InvalidOperationException($"coordinate.transformPose.invalidWorkspace: workspace bounds must have min < max for every enforced axis (X=[{options.WorkspaceMinX},{options.WorkspaceMaxX}], Y=[{options.WorkspaceMinY},{options.WorkspaceMaxY}]{(includeZ ? $", Z=[{options.WorkspaceMinZ},{options.WorkspaceMaxZ}]" : "")}).");
        var valid = x >= options.WorkspaceMinX && x <= options.WorkspaceMaxX && y >= options.WorkspaceMinY && y <= options.WorkspaceMaxY;
        if (includeZ && z.HasValue) valid &= z.Value >= options.WorkspaceMinZ && z.Value <= options.WorkspaceMaxZ;
        var boundsJson = includeZ
            ? JsonSerializer.Serialize(new { minX = options.WorkspaceMinX, maxX = options.WorkspaceMaxX, minY = options.WorkspaceMinY, maxY = options.WorkspaceMaxY, minZ = options.WorkspaceMinZ, maxZ = options.WorkspaceMaxZ, unit })
            : JsonSerializer.Serialize(new { minX = options.WorkspaceMinX, maxX = options.WorkspaceMaxX, minY = options.WorkspaceMinY, maxY = options.WorkspaceMaxY, unit });
        if (!valid)
            throw new InvalidOperationException($"coordinate.transformPose.workspaceOutOfBounds: robot TCP target ({x:0.###}, {y:0.###}{(includeZ && z.HasValue ? $", {z.Value:0.###}" : "")}) {unit} is outside the configured workspace bounds.");
        return (true, true, boundsJson);
    }
}
