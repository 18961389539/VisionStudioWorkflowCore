using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed record LoadedCalibration(
    CameraCalibrationModel Model,
    string? EmbeddedAssetId,
    string? EmbeddedVersion,
    string Hash,
    string LensModel);

internal sealed record CalibrationBinding(string Asset, string Version, string Status);

internal static class TransformPointCalibration
{
    public static LoadedCalibration Load(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidOperationException($"coordinate.transformPoint.calibrationInvalid: calibrationJson is not valid JSON: {ex.Message}", ex); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("coordinate.transformPoint.calibrationInvalid: calibrationJson must be a JSON object.");
            var embeddedAsset = OptionalText(root, "assetId") ?? OptionalText(root, "calibrationAsset") ?? OptionalText(root, "intrinsicsAssetId");
            var embeddedVersion = OptionalText(root, "version") ?? OptionalText(root, "calibrationVersion") ?? OptionalText(root, "assetVersion") ?? OptionalText(root, "intrinsicsAssetVersion");
            var modelElement = root.TryGetProperty("model", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested
                : root.TryGetProperty("calibration", out nested) && nested.ValueKind == JsonValueKind.Object ? nested
                : root;
            CameraCalibrationModel? model;
            try { model = JsonSerializer.Deserialize<CameraCalibrationModel>(modelElement.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
            catch (JsonException ex) { throw new InvalidOperationException($"coordinate.transformPoint.calibrationInvalid: calibration model cannot be read: {ex.Message}", ex); }
            if (model is null || model.ImageWidth < 1 || model.ImageHeight < 1
                || model.CameraMatrix is not { Length: 3 } || model.CameraMatrix.Any(row => row is not { Length: 3 } || row.Any(v => !double.IsFinite(v)))
                || model.DistCoeffs is null || model.DistCoeffs.Length is not (4 or 5 or 8 or 12 or 14) || model.DistCoeffs.Any(v => !double.IsFinite(v))
                || model.CameraMatrix[0][0] <= 0 || model.CameraMatrix[1][1] <= 0
                || Math.Abs(model.CameraMatrix[1][0]) > 1e-12 || Math.Abs(model.CameraMatrix[2][0]) > 1e-12 || Math.Abs(model.CameraMatrix[2][1]) > 1e-12 || Math.Abs(model.CameraMatrix[2][2] - 1) > 1e-9
                || !double.IsFinite(model.Rms) || !HasValidLensModel(model))
                throw new InvalidOperationException("coordinate.transformPoint.calibrationInvalid: calibrationJson must contain positive image size, a finite 3x3 cameraMatrix with positive fx/fy, 4/5/8/12/14 finite distCoeffs and a valid lens model.");
            if (model.WorkingProfile is not null && CameraWorkingProfileRules.Validate(model.WorkingProfile, model.ImageWidth, model.ImageHeight, CameraWorkingProfileRules.ExpectedLensType(model)) is { } profileError)
                throw new InvalidOperationException($"coordinate.transformPoint.calibrationInvalid: calibration working profile is invalid: {profileError}");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
            return new LoadedCalibration(model, embeddedAsset, embeddedVersion, hash, model.LensModel ?? model.NativeCameraType ?? "brown_conrady");
        }
    }

    public static CalibrationBinding ResolveBinding(LoadedCalibration? calibration, string pinnedAsset, string pinnedVersion)
    {
        var embeddedAsset = calibration?.EmbeddedAssetId ?? "";
        var embeddedVersion = calibration?.EmbeddedVersion ?? "";
        if ((embeddedAsset.Length == 0) != (embeddedVersion.Length == 0))
            throw new InvalidOperationException("coordinate.transformPoint.calibrationAssetIncomplete: embedded calibration assetId and version must be provided together.");
        if ((pinnedAsset.Length == 0) != (pinnedVersion.Length == 0))
            throw new InvalidOperationException("coordinate.transformPoint.calibrationAssetIncomplete: calibrationAsset and calibrationVersion must be provided together so a calibration version cannot be silently ignored.");
        if (pinnedAsset.Length > 0 && embeddedAsset.Length > 0 && !string.Equals(pinnedAsset, embeddedAsset, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformPoint.assetMismatch: pinned calibrationAsset '{pinnedAsset}' differs from calibrationJson assetId '{embeddedAsset}'.");
        if (pinnedVersion.Length > 0 && embeddedVersion.Length > 0 && !string.Equals(pinnedVersion, embeddedVersion, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformPoint.assetMismatch: pinned calibrationVersion '{pinnedVersion}' differs from calibrationJson version '{embeddedVersion}'.");
        var asset = pinnedAsset.Length > 0 ? pinnedAsset : embeddedAsset;
        var version = pinnedVersion.Length > 0 ? pinnedVersion : embeddedVersion;
        return new CalibrationBinding(asset, version, asset.Length == 0 && version.Length == 0 ? "unbound" : "bound");
    }

    private static bool HasValidLensModel(CameraCalibrationModel model)
    {
        if (model.NativeCameraType is not null && (model.NativeCameraType is not ("area_scan_polynomial" or "area_scan_telecentric_polynomial") || model.NativeCameraParameters is not { Length: 12 } || model.NativeCameraParameters.Any(v => !double.IsFinite(v)))) return false;
        if (model.NativeCameraType is null && model.NativeCameraParameters is not null) return false;
        return model.LensModel switch
        {
            "opencv_fisheye" => model.DistCoeffs.Length == 4 && model.NativeCameraType is null && model.NativeCameraParameters is null,
            "area_scan_polynomial" => model.NativeCameraType == "area_scan_polynomial" && model.NativeCameraParameters is { Length: 12 },
            "area_scan_telecentric_polynomial" => model.NativeCameraType is "area_scan_telecentric_polynomial" && model.NativeCameraParameters is { Length: 12 },
            "brown_conrady" => model.NativeCameraType is null,
            null => true,
            _ => false
        };
    }

    private static string? OptionalText(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString()!.Trim(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }
}
