using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.Workflow;

public sealed class WorkflowValidator
{
    public void ValidateExpectedRevision(string? expectedRevision)
    {
        if (expectedRevision is null)
        {
            throw new ApiValidationException(
                "expectedRevision is required for interactive saves. " +
                "Load the latest version to obtain the baseline, or use the administrator force-overwrite endpoint with a reason.");
        }
    }

    public string ValidateForceOverwriteReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ApiValidationException("A non-empty reason is required for a forced overwrite.");
        return reason.Trim();
    }
}
