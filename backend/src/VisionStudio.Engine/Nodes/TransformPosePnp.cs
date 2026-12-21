using System.Collections.Immutable;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class TransformPosePnp
{
    public static ValueTask<NodeExecutorResult> Execute(
        NodeDefinition node,
        TransformPoseOptions options,
        string sourceKind,
        VisionValue pnpValue,
        VisionValue? cameraToTargetValue,
        bool hasCameraToTarget,
        double? reprojectionRms)
    {
        var pnpPose = pnpValue.Require<VisionTransform3D>("pnpPose");
        var calibration = TransformPoseImplementation.LoadCalibration(options.CalibrationJson, required: true)!;
        var binding = TransformPointCalibration.ResolveBinding(calibration, options.CalibrationAsset, options.CalibrationVersion);
        var pnp = TransformPointExtrinsics.FromTransform(pnpPose);
        var sourceFrame = pnp.PlaneFrame;
        var targetFrame = pnp.CameraFrame;
        var unit = pnp.Unit;
        var matrix = pnp.Matrix;
        var extrinsicsUsed = false;
        if (hasCameraToTarget)
        {
            var cameraToTarget = TransformPointExtrinsics.FromTransform(cameraToTargetValue!.Require<VisionTransform3D>("cameraToTarget"));
            if (!cameraToTarget.PlaneFrame.Equals(pnp.CameraFrame, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"coordinate.transformPose.frameMismatch: cameraToTarget sourceFrame '{cameraToTarget.PlaneFrame}' must match pnpPose targetFrame '{pnp.CameraFrame}'.");
            if (!cameraToTarget.Unit.Equals(pnp.Unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"coordinate.transformPose.unitMismatch: cameraToTarget unit '{cameraToTarget.Unit}' must match pnpPose unit '{pnp.Unit}'.");
            matrix = Multiply(cameraToTarget.Matrix, pnp.Matrix);
            targetFrame = cameraToTarget.CameraFrame;
            unit = cameraToTarget.Unit;
            extrinsicsUsed = true;
        }
        var validated = TransformPointExtrinsics.FromTransform(new VisionTransform3D(sourceFrame, targetFrame, unit, ImmutableArray.CreateRange(matrix)));
        matrix = validated.Matrix;
        var x = matrix[3]; var y = matrix[7]; var z = matrix[11];
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
            throw new InvalidOperationException("coordinate.transformPose.rangeExceeded: PnP pose translation is not finite.");
        CoordinateValidation.RequireMagnitude(x, "transformed pose.x", 1e12);
        CoordinateValidation.RequireMagnitude(y, "transformed pose.y", 1e12);
        CoordinateValidation.RequireMagnitude(z, "transformed pose.z", 1e12);
        var rawQuaternion = VisionRotation3D.RotationMatrixToQuaternion([matrix[0], matrix[1], matrix[2], matrix[4], matrix[5], matrix[6], matrix[8], matrix[9], matrix[10]]);
        var quaternion = VisionRotation3D.NormalizeQuaternion(rawQuaternion.W, rawQuaternion.X, rawQuaternion.Y, rawQuaternion.Z, "pnp pose quaternion");
        var (ex, ey, ez) = VisionRotation3D.QuaternionToEuler(quaternion.W, quaternion.X, quaternion.Y, quaternion.Z, "ZYX", VisionRotation3D.Intrinsic);
        var composition = VisionRotation3D.Composition("ZYX", VisionRotation3D.Intrinsic);
        var geometricTheta = TransformPoseImplementation.NormalizeSigned(ez);
        var reportedTheta = TransformPoseImplementation.ReportedTheta(options, geometricTheta);
        var confidence = TransformPoseImplementation.CheckConfidence(options);
        var timestamp = CoordinateLiteral.ReadTimestamp(node, "coordinate.transformPose");
        var transformId = CoordinateValidation.RequireNonEmpty(node.Id, "transformId");
        var chain = extrinsicsUsed ? $"{pnp.PlaneFrame} -> {pnp.CameraFrame} -> {targetFrame}" : $"{sourceFrame} -> {targetFrame}";
        var outcome = new PoseTransformOutcome(
            options, "pnp", sourceKind, "Transform3D-PnP", null, true,
            x, y, z, quaternion.W, quaternion.X, quaternion.Y, quaternion.Z,
            reportedTheta, geometricTheta, ex, ey, ez, "ZYX", VisionRotation3D.Intrinsic, composition,
            1, 1, "rigid3D", false, false, targetFrame, unit, sourceFrame, chain,
            calibration, binding, "none", false, 0, 0, 0, 0,
            confidence.Confidence, confidence.Known, reprojectionRms, null, extrinsicsUsed, timestamp, transformId);
        return ValueTask.FromResult(TransformPoseOutputs.Build(outcome));
    }

    private static double[] Multiply(double[] left, double[] right)
    {
        var result = new double[16];
        for (var r = 0; r < 4; r++)
        for (var c = 0; c < 4; c++)
        {
            var sum = 0d;
            for (var k = 0; k < 4; k++) sum += left[r * 4 + k] * right[k * 4 + c];
            result[r * 4 + c] = sum;
        }
        return result;
    }
}
