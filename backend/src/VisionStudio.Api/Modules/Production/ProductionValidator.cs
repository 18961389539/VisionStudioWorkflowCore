using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Modules.Production;

public sealed class ProductionValidator(
    VisionWorkflowCompiler compiler,
    WorkflowModuleExpander modules)
{
    public async Task ValidateWorkflowAsync(WorkflowDefinition workflow, CancellationToken ct)
    {
        try
        {
            var expanded = await modules.ExpandAsync(workflow, ct);
            compiler.Compile(expanded.Workflow);
        }
        catch (InvalidOperationException ex)
        {
            throw new ApiValidationException(ex.Message, ex);
        }
    }

    public string NormalizeOperatorCallMessage(string? message)
    {
        var normalized = (message ?? string.Empty).Trim();
        if (normalized.Length == 0)
            normalized = "Operator requested engineering support.";
        if (normalized.Length > 500)
            normalized = normalized[..500];
        return normalized;
    }

    public void ValidateDeliveryTarget(StationRecipeDelivery request, string? configuredStationId)
    {
        if (configuredStationId is null)
            throw new ApiNotFoundException("The receiving station identity is not configured.");
        if (!string.Equals(request.StationId, configuredStationId, StringComparison.Ordinal))
            throw new ApiConflictException("The delivery was addressed to a different station.");
    }

    public void ValidateDeliveryPublishRevision(DateTimeOffset expectedUpdatedAt)
    {
        if (expectedUpdatedAt == default)
            throw new ApiValidationException("Review the received recipe and supply its current revision.");
    }
}
