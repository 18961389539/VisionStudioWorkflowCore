using VisionStudio.Api.Contracts;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.Camera;

public sealed class CameraValidator
{
    public void ValidateVendorRegistration(VendorCameraRegistrationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Driver) || string.IsNullOrWhiteSpace(request.Id))
            throw new ApiValidationException("Driver and Id are required.");
    }

    public string ValidateFileRegistration(FileCameraRegistrationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Id))
            throw new ApiValidationException("Id is required.");

        var requestedSource = !string.IsNullOrWhiteSpace(request.Source) ? request.Source : request.Path;
        if (string.IsNullOrWhiteSpace(requestedSource))
            throw new ApiValidationException("Source is required. Use a media:// reference from the Media Library.");

        return requestedSource;
    }

    public void ValidateFeatureKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ApiValidationException("Feature key is required.");
    }

    public void ValidateProfileDriverMatch(string profileId, string expectedDriver, string cameraId, string actualDriver)
    {
        if (!string.Equals(expectedDriver, actualDriver, StringComparison.OrdinalIgnoreCase))
            throw new ApiConflictException($"Profile '{profileId}' targets driver '{expectedDriver}' but camera '{cameraId}' uses '{actualDriver}'.");
    }
}
