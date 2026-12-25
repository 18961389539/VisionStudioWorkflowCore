using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.Traceability;

public sealed class TraceabilityValidator
{
    public void ValidateRunId(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
            throw new ApiValidationException("runId is required.");
    }
}
