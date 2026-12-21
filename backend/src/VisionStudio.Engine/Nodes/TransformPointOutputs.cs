using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

internal static class TransformPointOutputs
{
    public static NodeExecutorResult Build(PointTransformOutcome o)
    {
        var world = new VisionCoordinatePoint2D(o.X, o.Y, o.TargetFrame, o.TargetUnit, 0, o.Timestamp, true, default);
        var coordinateJson = world.ToUnified().ToJson();
        var distortionApplied = o.DistortionMode != "none";
        var within = o.Region.Checked && o.Region.Within;
        var extrapolationWarning = o.Region.Checked && !o.Region.Within;
        var calibrationUsed = o.Calibration is not null;
        var assetUnbound = calibrationUsed && o.Binding.Status == "unbound";
        var physicalErrorSource = o.PhysicalErrorKnown
            ? $"{(o.Options.ReprojectionRmsPx > 0 ? "reprojectionRmsPx" : "calibration.model.rms")} x local pixel-to-target scale"
            : o.RmsPx <= 0 ? "unknown: no calibration RMS (set reprojectionRmsPx or supply a model with rms)" : "unknown: local pixel-to-target scale unavailable";
        var fx = o.Calibration?.Model.CameraMatrix[0][0];
        var fy = o.Calibration?.Model.CameraMatrix[1][1];
        var cx = o.Calibration?.Model.CameraMatrix[0][2];
        var cy = o.Calibration?.Model.CameraMatrix[1][2];
        var skew = o.Calibration?.Model.CameraMatrix[0][1];
        var diag = CoordinateValidation.Diagnostics("coordinate.transformPoint",
            ("inputX", o.RawPoint.X), ("inputY", o.RawPoint.Y), ("centerPixelX", o.CenterX), ("centerPixelY", o.CenterY),
            ("pixelConvention", o.Options.PixelConvention), ("pixelConventionApplied", o.Options.PixelConvention == "corner"),
            ("roiOffsetX", o.Options.RoiOffsetX), ("roiOffsetY", o.Options.RoiOffsetY), ("imageScaleX", o.Options.ImageScaleX), ("imageScaleY", o.Options.ImageScaleY),
            ("calibrationPixelX", o.CalX), ("calibrationPixelY", o.CalY), ("undistortedPixelX", o.UndistX), ("undistortedPixelY", o.UndistY),
            ("transformMode", o.TransformMode), ("distortionMode", o.DistortionMode), ("distortionApplied", distortionApplied),
            ("outputX", o.X), ("outputY", o.Y), ("determinant", o.Determinant), ("conditionNumber", o.ConditionNumber),
            ("transformType", o.TransformType), ("sourceFrame", o.SourceFrame), ("targetFrame", o.TargetFrame), ("unit", o.TargetUnit),
            ("sourceImageId", o.SourceImageId), ("transformId", o.TransformId), ("provenanceComplete", o.ProvenanceComplete), ("timestamp", o.Timestamp?.ToString("o") ?? ""),
            ("calibrationRegionChecked", o.Region.Checked), ("withinCalibrationRegion", within), ("calibrationRegionSource", o.Region.Source),
            ("regionOutsideDistancePx", o.Region.OutsideDistancePx.HasValue ? (object)o.Region.OutsideDistancePx.Value : null),
            ("calibrationRegionDetail", o.Region.Detail ?? ""), ("extrapolationWarning", extrapolationWarning),
            ("physicalErrorKnown", o.PhysicalErrorKnown), ("physicalErrorPx", o.RmsPx), ("physicalErrorEstimate", o.PhysicalErrorEstimate),
            ("physicalErrorUnit", o.TargetUnit), ("physicalErrorSource", physicalErrorSource), ("localScaleUnitsPerPixel", o.LocalScale),
            ("calibrationAsset", o.Binding.Asset), ("calibrationVersion", o.Binding.Version), ("calibrationStatus", o.Binding.Status),
            ("calibrationHash", o.Calibration?.Hash ?? ""), ("calibrationLensModel", o.Calibration?.LensModel ?? ""),
            ("calibrationImageWidth", o.Calibration?.Model.ImageWidth), ("calibrationImageHeight", o.Calibration?.Model.ImageHeight),
            ("calibrationRms", o.Calibration?.Model.Rms), ("intrinsicFx", fx), ("intrinsicFy", fy), ("intrinsicCx", cx), ("intrinsicCy", cy), ("intrinsicSkew", skew),
            ("distCoeffCount", o.Calibration?.Model.DistCoeffs.Length ?? 0),
            ("extrinsicsUsed", o.ExtrinsicsUsed), ("extrinsicsPlaneFrame", o.Extrinsics?.PlaneFrame ?? ""), ("extrinsicsCameraFrame", o.Extrinsics?.CameraFrame ?? ""),
            ("extrinsicsUnit", o.Extrinsics?.Unit ?? ""), ("extrinsicsRotationDeterminant", o.RotationDet.HasValue ? (object)o.RotationDet.Value : null),
            ("rayScale", o.RayScale.HasValue ? (object)o.RayScale.Value : null));
        var warnings = CoordinateWarnings.Collect(
            (!o.ProvenanceComplete, CoordinateWarnings.ProvenanceIncomplete),
            (o.TransformMode == "planar" && o.TransformType != "rigid", CoordinateWarnings.NonRigidTransform),
            (extrapolationWarning, CoordinateWarnings.CalibrationExtrapolation),
            (assetUnbound, CoordinateWarnings.CalibrationAssetUnbound));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["point"] = VisionValue.CoordinatePoint(world), ["x"] = VisionValue.Double(o.X), ["y"] = VisionValue.Double(o.Y),
            ["frame"] = VisionValue.String(o.TargetFrame), ["unit"] = VisionValue.String(o.TargetUnit),
            ["sourceImageId"] = VisionValue.String(o.SourceImageId), ["sourcePixelX"] = VisionValue.Double(o.RawPoint.X), ["sourcePixelY"] = VisionValue.Double(o.RawPoint.Y),
            ["transformId"] = VisionValue.String(o.TransformId), ["provenanceComplete"] = VisionValue.Boolean(o.ProvenanceComplete), ["coordinateJson"] = VisionValue.String(coordinateJson),
            ["transformMode"] = VisionValue.String(o.TransformMode), ["pixelConvention"] = VisionValue.String(o.Options.PixelConvention),
            ["calibrationPixelX"] = VisionValue.Double(o.CalX), ["calibrationPixelY"] = VisionValue.Double(o.CalY),
            ["undistortedPixelX"] = VisionValue.Double(o.UndistX), ["undistortedPixelY"] = VisionValue.Double(o.UndistY),
            ["distortionModel"] = VisionValue.String(o.DistortionMode), ["distortionApplied"] = VisionValue.Boolean(distortionApplied),
            ["withinCalibrationRegion"] = VisionValue.Boolean(within), ["calibrationRegionChecked"] = VisionValue.Boolean(o.Region.Checked),
            ["extrapolationWarning"] = VisionValue.Boolean(extrapolationWarning),
            ["physicalErrorEstimate"] = VisionValue.Double(o.PhysicalErrorKnown ? o.PhysicalErrorEstimate : 0), ["physicalErrorPx"] = VisionValue.Double(o.RmsPx),
            ["physicalErrorKnown"] = VisionValue.Boolean(o.PhysicalErrorKnown), ["physicalErrorUnit"] = VisionValue.String(o.TargetUnit), ["physicalErrorSource"] = VisionValue.String(physicalErrorSource),
            ["calibrationAsset"] = VisionValue.String(o.Binding.Asset), ["calibrationVersion"] = VisionValue.String(o.Binding.Version),
            ["calibrationStatus"] = VisionValue.String(o.Binding.Status), ["extrinsicsUsed"] = VisionValue.Boolean(o.ExtrinsicsUsed),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (o.Calibration is not null) outputs["calibrationHash"] = VisionValue.String(o.Calibration.Hash);
        if (o.RayScale.HasValue) outputs["rayScale"] = VisionValue.Double(o.RayScale.Value);
        var envelope = new CoordinateEnvelope
        {
            Valid = world.Valid, SourceFrame = o.SourceFrame, TargetFrame = o.TargetFrame, Unit = o.TargetUnit,
            TransformPath = $"{o.SourceFrame} -> {o.TargetFrame}", ConditionNumber = o.ConditionNumber, Warnings = warnings
        };
        var summary = new Dictionary<string, object?>
        {
            ["point"] = $"({o.X:0.###},{o.Y:0.###}) {o.TargetUnit}", ["frame"] = o.TargetFrame, ["unit"] = o.TargetUnit,
            ["sourceImageId"] = o.SourceImageId, ["transformId"] = o.TransformId, ["provenanceComplete"] = o.ProvenanceComplete,
            ["transformMode"] = o.TransformMode, ["pixelConvention"] = o.Options.PixelConvention, ["distortionModel"] = o.DistortionMode,
            ["withinCalibrationRegion"] = within, ["extrapolationWarning"] = extrapolationWarning, ["physicalErrorKnown"] = o.PhysicalErrorKnown,
            ["physicalErrorEstimate"] = o.PhysicalErrorKnown ? Math.Round(o.PhysicalErrorEstimate, 6) : null,
            ["calibrationAsset"] = o.Binding.Asset, ["calibrationVersion"] = o.Binding.Version, ["calibrationStatus"] = o.Binding.Status,
            ["coordinateJson"] = coordinateJson, ["diagnostics"] = diag
        };
        return CoordinateNodeDiagnostics.Finish("coordinate.transformPoint", new NodeExecutorResult(outputs, summary), envelope);
    }
}
