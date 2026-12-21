using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record TransformPointOptions(
    string SourceImageId,
    string PixelConvention,
    double RoiOffsetX,
    double RoiOffsetY,
    double ImageScaleX,
    double ImageScaleY,
    string CalibrationJson,
    string DistortionMode,
    string CalibrationAsset,
    string CalibrationVersion,
    string ExtrinsicsJson,
    double ReprojectionRmsPx,
    int CalibrationWidth,
    int CalibrationHeight,
    string CalibrationRegionJson)
{
    public static TransformPointOptions Read(NodeExecutionContext context, NodeDefinition node)
    {
        var sourceImageId = CoordinateValidation.RequireNonEmpty(
            context.TryGetValue("sourceImageId", out var sourceValue) ? sourceValue.Require<string>("sourceImageId") : node.GetString("sourceImageId", "unattributed"), "sourceImageId");
        var rawConvention = node.GetString("pixelConvention", "center").Trim().ToLowerInvariant();
        var convention = rawConvention switch
        {
            "center" or "pixelcenter" or "pixel-center" => "center",
            "corner" or "pixelcorner" or "pixel-corner" => "corner",
            _ => throw new InvalidOperationException($"coordinate.transformPoint.pixelConventionInvalid: pixelConvention '{rawConvention}' must be center or corner.")
        };
        var roiOffsetX = RequireFinite(node.GetDouble("roiOffsetX", 0), "roiOffsetX");
        var roiOffsetY = RequireFinite(node.GetDouble("roiOffsetY", 0), "roiOffsetY");
        var imageScaleX = RequireFinite(node.GetDouble("imageScaleX", 1), "imageScaleX");
        var imageScaleY = RequireFinite(node.GetDouble("imageScaleY", 1), "imageScaleY");
        if (imageScaleX <= 0 || imageScaleY <= 0 || imageScaleX > 1000 || imageScaleY > 1000)
            throw new InvalidOperationException("coordinate.transformPoint.imageScaleInvalid: imageScaleX and imageScaleY are source pixels per calibration pixel and must be > 0 and <= 1000.");
        var rawMode = node.GetString("distortionMode", "auto").Trim().ToLowerInvariant();
        var distortionMode = rawMode switch
        {
            "auto" => "auto",
            "none" or "off" => "none",
            "brownconrady" or "brown_conrady" or "brown-conrady" => "brown_conrady",
            "fisheye" or "opencv_fisheye" or "opencv-fisheye" => "opencv_fisheye",
            _ => throw new InvalidOperationException($"coordinate.transformPoint.distortionModeInvalid: distortionMode '{rawMode}' must be auto, brownConrady, fisheye or none.")
        };
        var calibrationJson = context.TryGetValue("calibrationJson", out var calValue)
            ? calValue.Require<string>("calibrationJson").Trim()
            : node.GetString("calibrationJson", "").Trim();
        var extrinsicsJson = context.TryGetValue("extrinsicsJson", out var extValue)
            ? extValue.Require<string>("extrinsicsJson").Trim()
            : node.GetString("extrinsicsJson", "").Trim();
        var reprojectionRms = RequireFinite(node.GetDouble("reprojectionRmsPx", 0), "reprojectionRmsPx");
        if (reprojectionRms < 0) throw new InvalidOperationException("coordinate.transformPoint.invalidParameter: reprojectionRmsPx must be >= 0 (0 uses the calibration model RMS when present).");
        var width = node.GetInt("calibrationWidth", 0);
        var height = node.GetInt("calibrationHeight", 0);
        if (width < 0 || height < 0 || (width == 0) != (height == 0))
            throw new InvalidOperationException("coordinate.transformPoint.invalidParameter: calibrationWidth and calibrationHeight must both be positive or both be 0.");
        return new TransformPointOptions(
            sourceImageId, convention, roiOffsetX, roiOffsetY, imageScaleX, imageScaleY,
            calibrationJson, distortionMode,
            node.GetString("calibrationAsset", "").Trim(), node.GetString("calibrationVersion", "").Trim(),
            extrinsicsJson, reprojectionRms, width, height, node.GetString("calibrationRegionJson", "").Trim());
    }

    private static double RequireFinite(double value, string name)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > 1e9)
            throw new InvalidOperationException($"coordinate.transformPoint.invalidParameter: {name} must be finite and within +/-1e9.");
        return value;
    }
}
