using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class TransformPosePlanar
{
    public static ValueTask<NodeExecutorResult> Execute(
        NodeDefinition node,
        TransformPoseOptions options,
        string sourceKind,
        VisionValue poseValue,
        VisionValue transformValue,
        bool hasCalibration,
        double? reprojectionRms)
    {
        var pose = poseValue.Require<VisionPose2D>("pose");
        CoordinateValidation.RequireFinite(pose.X, "pose.x");
        CoordinateValidation.RequireFinite(pose.Y, "pose.y");
        CoordinateValidation.RequireFinite(pose.ThetaDeg, "pose.thetaDeg");
        var transform = transformValue.Require<VisionTransform2D>("transform");
        var determinant = CoordinateValidation.ValidateTransform(transform, "transform");
        var conditionNumber = CoordinateValidation.ConditionNumber(transform);
        var handednessChanged = determinant < 0;
        if (handednessChanged && !options.AllowReflection)
            throw new InvalidOperationException($"coordinate.transformPose.handednessChanged: determinant {determinant:0.####} is negative, so the transform mirrors orientation. Set allowReflection=true only when the mirror is intentional.");
        var calibration = hasCalibration ? TransformPoseImplementation.LoadCalibration(options.CalibrationJson, required: false) : null;
        var binding = TransformPointCalibration.ResolveBinding(calibration, options.CalibrationAsset, options.CalibrationVersion);
        var distortionMode = CameraDistortion.ResolveMode(calibration, options.DistortionMode);
        var internalInputTheta = TransformPoseImplementation.InternalInputTheta(options, pose.ThetaDeg);
        var rawPoint = new VisionPoint2D(pose.X, pose.Y);
        var mapped = TransformPoseImplementation.MapPixel(options, calibration, distortionMode, rawPoint);
        var radians = internalInputTheta * Math.PI / 180.0;
        var rawDirectionPoint = new VisionPoint2D(pose.X + Math.Cos(radians), pose.Y + Math.Sin(radians));
        var mappedDirection = TransformPoseImplementation.MapPixel(options, calibration, distortionMode, rawDirectionPoint);
        var undistortedTheta = Math.Atan2(mappedDirection.UndistY - mapped.UndistY, mappedDirection.UndistX - mapped.UndistX) * 180.0 / Math.PI;
        if (!double.IsFinite(undistortedTheta))
            throw new InvalidOperationException("coordinate.transformPose.poseMapDegenerate: pixel undistortion mapping produced a degenerate local direction; the pose angle is undefined.");
        var point = CoordinateValidation.RequireFinitePoint(transform.Apply(new VisionPoint2D(mapped.UndistX, mapped.UndistY)), "transformed pose");
        CoordinateValidation.RequireMagnitude(point.X, "transformed pose.x", 1e12);
        CoordinateValidation.RequireMagnitude(point.Y, "transformed pose.y", 1e12);
        var geometricTheta = TransformPoseImplementation.NormalizeSigned(transform.ApplyAngleDeg(new VisionPoint2D(mapped.UndistX, mapped.UndistY), undistortedTheta));
        CoordinateValidation.RequireFinite(geometricTheta, "transformed pose.thetaDeg");
        var reportedTheta = TransformPoseImplementation.ReportedTheta(options, geometricTheta);
        var confidence = TransformPoseImplementation.CheckConfidence(options);
        var timestamp = CoordinateLiteral.ReadTimestamp(node, "coordinate.transformPose");
        var transformId = CoordinateValidation.RequireNonEmpty(node.Id, "transformId");
        var chain = $"{transform.SourceFrame} -> {transform.TargetFrame}";
        var outcome = new PoseTransformOutcome(
            options, "planar", sourceKind, "Pose2D", pose, false,
            point.X, point.Y, 0, 0, 0, 0, 0, reportedTheta, geometricTheta,
            0, 0, 0, "", "", "",
            determinant, conditionNumber, CoordinateValidation.MatrixType(transform), handednessChanged, true,
            transform.TargetFrame, transform.TargetUnit, transform.SourceFrame, chain,
            calibration, binding, distortionMode, true, mapped.CalX, mapped.CalY, mapped.UndistX, mapped.UndistY,
            confidence.Confidence, confidence.Known, reprojectionRms, null, false, timestamp, transformId);
        return ValueTask.FromResult(TransformPoseOutputs.Build(outcome));
    }
}
