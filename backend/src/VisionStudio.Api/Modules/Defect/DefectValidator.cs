using System.Text.Json;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.Defect;

public sealed class DefectValidator
{
    public string ValidateCreateThreshold(CreateDefectThresholdRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RecipeId))
            throw new ApiValidationException("recipeId is required.");

        var thresholdJson = string.IsNullOrWhiteSpace(request.ThresholdJson) ? "{}" : request.ThresholdJson.Trim();
        try
        {
            using var _ = JsonDocument.Parse(thresholdJson);
        }
        catch (JsonException ex)
        {
            throw new ApiValidationException($"thresholdJson must be valid JSON: {ex.Message}");
        }

        return thresholdJson;
    }

    public void ValidateCreateReview(CreateDefectReviewItemRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SampleRef))
            throw new ApiValidationException("sampleRef is required.");
    }

    public string ValidateAndNormalizeDecision(DecideDefectReviewRequest request) => request.Decision?.Trim() switch
    {
        "ConfirmedDefect" => "ConfirmedDefect",
        "FalsePositive" => "FalsePositive",
        "MissedDefect" => "MissedDefect",
        _ => throw new ApiValidationException("decision must be 'ConfirmedDefect', 'FalsePositive', or 'MissedDefect'.")
    };
}
