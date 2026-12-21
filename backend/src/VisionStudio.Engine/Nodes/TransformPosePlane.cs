using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class TransformPosePlane
{
    public static ValueTask<NodeExecutorResult> Execute(
        NodeDefinition node,
        TransformPoseOptions options,
        string sourceKind,
        VisionValue poseValue,
        bool hasExtrinsicInput,
        VisionValue extrinsicsValue,
        double? reprojectionRms)
    {
        var pose = poseValue.Require<VisionPose2D>("pose");
        CoordinateValidation.RequireFinite(pose.X, "pose.x");
        CoordinateValidation.RequireFinite(pose.Y, "pose.y");
        CoordinateValidation.RequireFinite(pose.ThetaDeg, "pose.thetaDeg");
        var calibration = TransformPoseImplementation.LoadCalibration(options.CalibrationJson, required: true)!;
        var binding = TransformPointCalibration.ResolveBinding(calibration, options.CalibrationAsset, options.CalibrationVersion);
        var distortionMode = CameraDistortion.ResolveMode(calibration, options.DistortionMode);
        var extrinsics = hasExtrinsicInput
            ? TransformPointExtrinsics.FromTransform(extrinsicsValue.Require<VisionTransform3D>("extrinsics"))
            : TransformPointExtrinsics.ParseJson(options.ExtrinsicsJson);
        var internalInputTheta = TransformPoseImplementation.InternalInputTheta(options, pose.ThetaDeg);
        var mapped = TransformPoseImplementation.MapPixel(options, calibration, distortionMode, new VisionPoint2D(pose.X, pose.Y));
        (double X, double Y, double RayScale) origin;
        try { origin = TransformPointExtrinsics.PixelToPlane(calibration, mapped.UndistX, mapped.UndistY, extrinsics); }
        catch (InvalidOperationException error) { throw new InvalidOperationException($"coordinate.transformPose.rayParallelToPlane: {error.Message}", error); }
        var radians = internalInputTheta * Math.PI / 180.0;
        var endX = mapped.UndistX + Math.Cos(radians);
        var endY = mapped.UndistY + Math.Sin(radians);
        (double X, double Y, double RayScale) directionEnd;
        try { directionEnd = TransformPointExtrinsics.PixelToPlane(calibration, endX, endY, extrinsics); }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException($"coordinate.transformPose.planeOrientationDegenerate: the pose local-X direction step leaves the calibration plane: {error.Message}", error);
        }
        var dx = directionEnd.X - origin.X; var dy = directionEnd.Y - origin.Y;
        var directionLength = Math.Sqrt(dx * dx + dy * dy);
        if (!double.IsFinite(directionLength) || directionLength < 1e-12)
            throw new InvalidOperationException($"coordinate.transformPose.planeOrientationDegenerate: mapped plane direction length is {directionLength:0.###e0}; orientation on the plane is undefined.");
        var planeAngle = TransformPoseImplementation.NormalizeSigned(Math.Atan2(dy, dx) * 180.0 / Math.PI);
        CoordinateValidation.RequireFinite(planeAngle, "plane constrained thetaDeg");
        var rawQuaternion = VisionRotation3D.EulerToQuaternion("ZYX", VisionRotation3D.Intrinsic, 0, 0, planeAngle);
        var quaternion = VisionRotation3D.NormalizeQuaternion(rawQuaternion.W, rawQuaternion.X, rawQuaternion.Y, rawQuaternion.Z, "plane constrained pose");
        var (eulerX, eulerY, eulerZ) = VisionRotation3D.QuaternionToEuler(quaternion.W, quaternion.X, quaternion.Y, quaternion.Z, "ZYX", VisionRotation3D.Intrinsic);
        var composition = VisionRotation3D.Composition("ZYX", VisionRotation3D.Intrinsic);
        var reportedTheta = TransformPoseImplementation.ReportedTheta(options, planeAngle);
        var confidence = TransformPoseImplementation.CheckConfidence(options);
        var timestamp = CoordinateLiteral.ReadTimestamp(node, "coordinate.transformPose");
        var transformId = CoordinateValidation.RequireNonEmpty(node.Id, "transformId");
        var chain = $"{extrinsics.CameraFrame} -> {extrinsics.PlaneFrame}";
        var outcome = new PoseTransformOutcome(
            options, "planeConstraint", sourceKind, "Pose2D-planeConstraint", pose, true,
            origin.X, origin.Y, 0, quaternion.W, quaternion.X, quaternion.Y, quaternion.Z,
            reportedTheta, planeAngle, eulerX, eulerY, eulerZ, "ZYX", VisionRotation3D.Intrinsic, composition,
            1, 1, "rayPlane", false, false, extrinsics.PlaneFrame, extrinsics.Unit, extrinsics.CameraFrame, chain,
            calibration, binding, distortionMode, true, mapped.CalX, mapped.CalY, mapped.UndistX, mapped.UndistY,
            confidence.Confidence, confidence.Known, reprojectionRms, origin.RayScale, true, timestamp, transformId);
        return ValueTask.FromResult(TransformPoseOutputs.Build(outcome));
    }
}
