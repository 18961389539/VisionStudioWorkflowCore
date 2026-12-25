using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Algorithms.Contracts;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.Metrology;

public sealed class MetrologyValidator
{
    public void ValidateThreeDDeviationRequest(ThreeDDeviationReportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ApiValidationException("name is required.");
        if (request.MeasuredPoints is null || request.MeasuredPoints.Count == 0)
            throw new ApiValidationException("measuredPoints must contain at least 1 point.");
        if (request.ReferencePoints is null || request.ReferencePoints.Count == 0)
            throw new ApiValidationException("referencePoints must contain at least 1 point.");
    }

    public string ValidateCreateOcrTemplate(CreateOcrTemplateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.TemplateName))
            throw new ApiValidationException("templateName is required.");
        return ValidateExpectedPositionsJson(request.ExpectedPositionsJson);
    }

    public string ValidateExpectedPositionsJson(string? rawJson)
    {
        var positionsJson = string.IsNullOrWhiteSpace(rawJson) ? "[]" : rawJson.Trim();
        try
        {
            using var _ = JsonDocument.Parse(positionsJson);
        }
        catch (JsonException ex)
        {
            throw new ApiValidationException($"expectedPositionsJson must be valid JSON: {ex.Message}");
        }

        return positionsJson;
    }

    public (string NodeType, MatchingAutoTuneProfile Profile) ValidateMatchingRequest(MatchingAutoTuneHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.TemplatePath))
            throw new ApiValidationException("templatePath is required (inline/base64 templates are not supported yet).");

        var nodeType = NormalizeMatchingNodeType(request.NodeType);
        var profile = ParseMatchingProfile(request.Profile);
        return (nodeType, profile);
    }

    public string NormalizeMatchingNodeType(string? nodeType)
    {
        var value = string.IsNullOrWhiteSpace(nodeType) ? BuiltInNodeTypes.MatchShape : nodeType.Trim().ToLowerInvariant();
        return value switch
        {
            BuiltInNodeTypes.MatchShape or BuiltInNodeTypes.MatchTemplate => value,
            _ => throw new ApiValidationException($"nodeType must be match.shape or match.template (got '{nodeType}').")
        };
    }

    public MatchingAutoTuneProfile ParseMatchingProfile(string? profile)
        => (profile ?? "balanced").Trim().ToLowerInvariant() switch
        {
            "balanced" => MatchingAutoTuneProfile.Balanced,
            "speed" => MatchingAutoTuneProfile.Speed,
            "accuracy" => MatchingAutoTuneProfile.Accuracy,
            _ => throw new ApiValidationException($"profile must be balanced|speed|accuracy (got '{profile}').")
        };
}
