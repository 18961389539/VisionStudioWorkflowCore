namespace VisionStudio.Algorithms;

/// <summary>
/// Validation and family matching for <see cref="CameraWorkingProfile"/>. A profile is required
/// before an intrinsic model can be published, and its resolution/lens family must match the
/// solved model so a model calibrated for one ROI or lens cannot be silently published as another.
/// </summary>
public static class CameraWorkingProfileRules
{
    public const string FullSensor = "fullSensor";

    public static string NormalizeRoiMode(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        return normalized switch
        {
            "fullsensor" or "full" or "full-sensor" => FullSensor,
            "roi" => "roi",
            "crop" => "crop",
            _ => normalized
        };
    }

    public static string ExpectedLensType(CameraCalibrationModel model)
        => model.LensModel == "opencv_fisheye"
            ? "fisheye"
            : model.NativeCameraType == "area_scan_telecentric_polynomial"
                ? "telecentric"
                : "pinhole";

    public static string ExpectedLensType(string cameraModel)
        => (cameraModel ?? "").Trim().ToLowerInvariant() switch
        {
            "fisheye" => "fisheye",
            "telecentric" => "telecentric",
            _ => "pinhole"
        };

    public static bool IsNativePolynomialDistortionActive(CameraCalibrationModel model)
        => (model.NativeCameraType is "area_scan_polynomial" or "area_scan_telecentric_polynomial")
            && model.NativeCameraParameters is { Length: 12 }
            && model.NativeCameraParameters.Skip(1).Take(5).Any(value => Math.Abs(value) > 1e-12);

    public static bool IsTelecentricModel(CameraCalibrationModel model)
        => model.NativeCameraType == "area_scan_telecentric_polynomial";

    /// <summary>Returns null when valid; otherwise a user-facing validation message.</summary>
    public static string? Validate(CameraWorkingProfile? profile, int expectedImageWidth = 0, int expectedImageHeight = 0, string? expectedLensType = null)
    {
        if (profile is null) return "Camera working profile is required: record working mode, ROI/crop, resolution and lens settings before publishing.";
        var workingMode = (profile.WorkingMode ?? "").Trim();
        if (workingMode.Length is < 1 or > 64) return "workingMode must be 1..64 characters (for example freeRun, softwareTrigger, hardwareTrigger).";
        var roiMode = NormalizeRoiMode(profile.RoiMode);
        if (roiMode is not (FullSensor or "roi" or "crop")) return "roiMode must be fullSensor, roi or crop.";
        if (profile.RoiOffsetX < 0 || profile.RoiOffsetY < 0) return "roiOffsetX and roiOffsetY must be non-negative.";
        if (roiMode == FullSensor && (profile.RoiOffsetX != 0 || profile.RoiOffsetY != 0))
            return "roiOffsetX and roiOffsetY must be 0 when roiMode is fullSensor.";
        if (profile.ImageWidth is < 16 or > 32768 || profile.ImageHeight is < 16 or > 32768)
            return "imageWidth and imageHeight must each be between 16 and 32768 pixels.";
        if (profile.RoiWidth is < 16 or > 32768 || profile.RoiHeight is < 16 or > 32768)
            return "roiWidth and roiHeight must each be between 16 and 32768 pixels.";
        if (profile.RoiWidth != profile.ImageWidth || profile.RoiHeight != profile.ImageHeight)
            return "roiWidth/roiHeight must equal the calibrated imageWidth/imageHeight: the calibration images are the recorded ROI/crop.";
        if (expectedImageWidth > 0 && expectedImageHeight > 0
            && (profile.ImageWidth != expectedImageWidth || profile.ImageHeight != expectedImageHeight))
            return $"working profile resolution {profile.ImageWidth}x{profile.ImageHeight} does not match calibration resolution {expectedImageWidth}x{expectedImageHeight}.";
        var lensType = (profile.LensType ?? "").Trim().ToLowerInvariant();
        if (lensType is not ("pinhole" or "fisheye" or "telecentric"))
            return "lensType must be pinhole, fisheye or telecentric.";
        if (!string.IsNullOrEmpty(expectedLensType) && !string.Equals(lensType, expectedLensType, StringComparison.OrdinalIgnoreCase))
            return $"working profile lensType '{lensType}' does not match the calibrated camera model family '{expectedLensType}'.";
        var lensSetting = (profile.LensSetting ?? "").Trim();
        if (lensSetting.Length is < 1 or > 256)
            return "lensSetting must be 1..256 characters (for example focal length, aperture and focus lock state).";
        if (profile.LensFocalLengthMm is { } focal && (!double.IsFinite(focal) || focal is < 0.1 or > 10000))
            return "lensFocalLengthMm must be finite and between 0.1 and 10000 mm.";
        if (profile.LensWorkingDistanceMm is { } distance && (!double.IsFinite(distance) || distance is < 0.1 or > 100000))
            return "lensWorkingDistanceMm must be finite and between 0.1 and 100000 mm.";
        if (profile.TelecentricMagnification is { } magnification && (!double.IsFinite(magnification) || magnification is < 0.001 or > 10))
            return "telecentricMagnification must be finite and between 0.001 and 10.";
        if (profile.PixelSizeUm is { } pixelSize && (!double.IsFinite(pixelSize) || pixelSize is < 0.1 or > 100))
            return "pixelSizeUm must be finite and between 0.1 and 100.";
        if (lensType == "telecentric" && (profile.TelecentricMagnification is null || profile.PixelSizeUm is null))
            return "A telecentric working profile must record telecentricMagnification and pixelSizeUm.";
        if (profile.Note is { Length: > 500 }) return "note must be at most 500 characters.";
        return null;
    }

    public static void RequireValid(CameraWorkingProfile? profile, int expectedImageWidth = 0, int expectedImageHeight = 0, string? expectedLensType = null)
    {
        if (Validate(profile, expectedImageWidth, expectedImageHeight, expectedLensType) is { } error)
            throw new InvalidOperationException(error);
    }
}
