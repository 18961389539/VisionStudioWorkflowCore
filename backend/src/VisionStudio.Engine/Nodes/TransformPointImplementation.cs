using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class TransformPointImplementation
{
    public static ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException("coordinate.transformPoint requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard("coordinate.transformPoint", () => ExecuteCore(context, node, cancellationToken));
    }

    private static ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var options = TransformPointOptions.Read(context, node);
        var rawPoint = CoordinateValidation.RequireFinitePoint(context.Require<VisionPoint2D>("point"), "point");
        var hasTransform = context.TryGetValue("transform", out var transformValue);
        var hasExtrinsicInput = context.TryGetValue("extrinsics", out var extrinsicsValue);
        var hasExtrinsics = hasExtrinsicInput || options.ExtrinsicsJson.Length > 0;
        if (hasTransform && hasExtrinsics)
            throw new InvalidOperationException("coordinate.transformPoint.conflictingInputs: connect either transform (planar calibration Transform2D) or extrinsics/Transform3D or extrinsicsJson (intrinsics+extrinsics ray-plane), not both.");
        if (!hasTransform && !hasExtrinsics)
            throw new InvalidOperationException("coordinate.transformPoint.transformRequired: connect transform (planar calibration) or extrinsics (Transform3D) / extrinsicsJson (camera plane-to-camera extrinsic).");
        if (hasExtrinsics && options.CalibrationJson.Length == 0)
            throw new InvalidOperationException("coordinate.transformPoint.calibrationRequired: intrinsics+extrinsics mode requires calibrationJson with cameraMatrix and distCoeffs.");

        LoadedCalibration? calibration = options.CalibrationJson.Length > 0 ? TransformPointCalibration.Load(options.CalibrationJson) : null;
        var binding = TransformPointCalibration.ResolveBinding(calibration, options.CalibrationAsset, options.CalibrationVersion);
        var distortionMode = CameraDistortion.ResolveMode(calibration, options.DistortionMode);

        var centerX = rawPoint.X - (options.PixelConvention == "corner" ? 0.5 : 0);
        var centerY = rawPoint.Y - (options.PixelConvention == "corner" ? 0.5 : 0);
        var calX = options.RoiOffsetX + centerX / options.ImageScaleX;
        var calY = options.RoiOffsetY + centerY / options.ImageScaleY;
        if (!double.IsFinite(calX) || !double.IsFinite(calY))
            throw new InvalidOperationException("coordinate.transformPoint.rangeExceeded: ROI/scale compensated pixel is not finite.");
        var (undistX, undistY) = CameraDistortion.UndistortPoint(calibration, distortionMode, calX, calY);
        var width = calibration?.Model.ImageWidth ?? options.CalibrationWidth;
        var height = calibration?.Model.ImageHeight ?? options.CalibrationHeight;
        var region = TransformPointRegion.Check(calX, calY, width, height, options.CalibrationRegionJson);
        if (distortionMode != "none" && width > 0 && height > 0)
        {
            var undistortedRegion = TransformPointRegion.Check(undistX, undistY, width, height, "");
            if (!undistortedRegion.Within)
                region = region with
                {
                    Within = false,
                    OutsideDistancePx = Math.Max(region.OutsideDistancePx ?? 0, undistortedRegion.OutsideDistancePx ?? 0),
                    Detail = (region.Detail is null ? "" : region.Detail + "; ") + "undistorted pixel is " + (undistortedRegion.Detail ?? "outside calibration image")
                };
        }

        double x, y, determinant, conditionNumber, localScale;
        string sourceFrame, targetFrame, targetUnit, transformType;
        double? rayScale = null;
        double? rotationDet = null;
        ExtrinsicMapping? extrinsic = null;
        if (hasTransform)
        {
            var transform = transformValue.Require<VisionTransform2D>("transform");
            determinant = CoordinateValidation.ValidateTransform(transform, "transform");
            conditionNumber = CoordinateValidation.ConditionNumber(transform);
            var mapped = CoordinateValidation.RequireFinitePoint(transform.Apply(new VisionPoint2D(undistX, undistY)), "transformed point");
            x = mapped.X; y = mapped.Y;
            targetFrame = transform.TargetFrame; targetUnit = transform.TargetUnit; sourceFrame = transform.SourceFrame;
            transformType = CoordinateValidation.MatrixType(transform);
            localScale = PlanarLocalScale(transform, undistX, undistY);
        }
        else
        {
            extrinsic = hasExtrinsicInput
                ? TransformPointExtrinsics.FromTransform(extrinsicsValue.Require<VisionTransform3D>("extrinsics"))
                : TransformPointExtrinsics.ParseJson(options.ExtrinsicsJson);
            var projected = TransformPointExtrinsics.PixelToPlane(calibration!, undistX, undistY, extrinsic);
            x = projected.X; y = projected.Y; rayScale = projected.RayScale;
            sourceFrame = extrinsic.CameraFrame; targetFrame = extrinsic.PlaneFrame; targetUnit = extrinsic.Unit;
            determinant = 1; conditionNumber = 1; transformType = "rayPlane";
            rotationDet = Determinant3(extrinsic.Matrix);
            localScale = RayPlaneLocalScale(calibration!, extrinsic, undistX, undistY);
        }
        CoordinateValidation.RequireMagnitude(x, "transformed point.x", 1e12);
        CoordinateValidation.RequireMagnitude(y, "transformed point.y", 1e12);

        var rmsPx = options.ReprojectionRmsPx > 0 ? options.ReprojectionRmsPx : calibration?.Model.Rms > 0 ? calibration.Model.Rms : 0;
        var physicalErrorKnown = rmsPx > 0 && double.IsFinite(localScale) && localScale > 0;
        var physicalError = physicalErrorKnown ? rmsPx * localScale : 0;
        var timestamp = CoordinateLiteral.ReadTimestamp(node, "coordinate.transformPoint");
        var transformId = CoordinateValidation.RequireNonEmpty(node.Id, "transformId");
        var provenanceComplete = !options.SourceImageId.Equals("unattributed", StringComparison.OrdinalIgnoreCase);
        var outcome = new PointTransformOutcome(
            rawPoint, centerX, centerY, calX, calY, undistX, undistY, options, calibration, binding, distortionMode, region,
            hasTransform ? "planar" : "intrinsicsExtrinsics", hasExtrinsics, rayScale, x, y, determinant, conditionNumber,
            sourceFrame, targetFrame, targetUnit, transformType, rotationDet, localScale, rmsPx, physicalErrorKnown, physicalError,
            options.SourceImageId, transformId, provenanceComplete, timestamp, extrinsic);
        return ValueTask.FromResult(TransformPointOutputs.Build(outcome));
    }

    private static double PlanarLocalScale(VisionTransform2D transform, double u, double v)
    {
        try
        {
            const double h = 1e-3;
            var p0 = transform.Apply(new VisionPoint2D(u, v));
            var px = transform.Apply(new VisionPoint2D(u + h, v));
            var py = transform.Apply(new VisionPoint2D(u, v + h));
            var sx = double.Hypot(px.X - p0.X, px.Y - p0.Y) / h;
            var sy = double.Hypot(py.X - p0.X, py.Y - p0.Y) / h;
            var scale = Math.Max(sx, sy);
            return double.IsFinite(scale) && scale > 0 ? scale : 0;
        }
        catch (InvalidOperationException) { return 0; }
    }

    private static double RayPlaneLocalScale(LoadedCalibration calibration, ExtrinsicMapping extrinsic, double u, double v)
    {
        try
        {
            const double h = 1e-3;
            var p0 = TransformPointExtrinsics.PixelToPlane(calibration, u, v, extrinsic);
            var px = TransformPointExtrinsics.PixelToPlane(calibration, u + h, v, extrinsic);
            var py = TransformPointExtrinsics.PixelToPlane(calibration, u, v + h, extrinsic);
            var sx = double.Hypot(px.X - p0.X, px.Y - p0.Y) / h;
            var sy = double.Hypot(py.X - p0.X, py.Y - p0.Y) / h;
            var scale = Math.Max(sx, sy);
            return double.IsFinite(scale) && scale > 0 ? scale : 0;
        }
        catch (InvalidOperationException) { return 0; }
    }

    private static double Determinant3(double[] m)
        => m[0] * (m[5] * m[10] - m[6] * m[9]) - m[1] * (m[4] * m[10] - m[6] * m[8]) + m[2] * (m[4] * m[9] - m[5] * m[8]);
}

internal sealed record PointTransformOutcome(
    VisionPoint2D RawPoint, double CenterX, double CenterY, double CalX, double CalY, double UndistX, double UndistY,
    TransformPointOptions Options, LoadedCalibration? Calibration, CalibrationBinding Binding, string DistortionMode, RegionCheck Region,
    string TransformMode, bool ExtrinsicsUsed, double? RayScale, double X, double Y, double Determinant, double ConditionNumber,
    string SourceFrame, string TargetFrame, string TargetUnit, string TransformType, double? RotationDet, double LocalScale,
    double RmsPx, bool PhysicalErrorKnown, double PhysicalErrorEstimate, string SourceImageId, string TransformId,
    bool ProvenanceComplete, DateTimeOffset? Timestamp, ExtrinsicMapping? Extrinsics);
