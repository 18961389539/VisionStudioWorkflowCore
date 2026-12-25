using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.ModelPackage;

public sealed class ModelPackageValidator
{
    public void ValidateGcApply(GcApplyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Confirm)
            throw new ApiValidationException("Reclaiming versions requires confirm=true; call gc/preview first and review the candidate list.");
    }

    public void ValidateRegisterOnnxModelVersion(RegisterOnnxModelVersionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.PackageId))
            throw new ApiValidationException("packageId is required.");
        if (string.IsNullOrWhiteSpace(request.ModelName))
            throw new ApiValidationException("modelName is required.");
        if (string.IsNullOrWhiteSpace(request.Version))
            throw new ApiValidationException("version is required.");
        if (string.IsNullOrWhiteSpace(request.ExpectedSha256))
            throw new ApiValidationException("expectedSha256 is required.");
    }

    public void ValidateCreateShadowComparison(CreateOnnxShadowComparisonRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.PrimaryModelId) || string.IsNullOrWhiteSpace(request.ShadowModelId))
            throw new ApiValidationException("primaryModelId and shadowModelId are required.");
        if (string.IsNullOrWhiteSpace(request.SampleRef))
            throw new ApiValidationException("sampleRef is required.");
    }
}
