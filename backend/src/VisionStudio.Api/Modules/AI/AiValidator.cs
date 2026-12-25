using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.AI;

public sealed class AiValidator
{
    public WorkflowDefinition ValidateWorkflowRequest(WorkflowValidateRequest request)
    {
        if (request is null || request.Workflow is null)
            throw new ApiValidationException("Workflow is required.");

        return request.Workflow;
    }

    public string[]? NormalizeNodeTypes(string? nodeType)
        => string.IsNullOrWhiteSpace(nodeType) ? null : [nodeType.Trim()];
}
