namespace VisionStudio.Api.Modules.Traceability;

public sealed record AnalyzeTraceFailureRequest(
    string? OriginalDisposition = null,
    string? UpdatedDisposition = null);

public sealed record CreateShadowReviewDatasetRequest(
    string? StationId,
    string Name,
    bool ConfirmedOnly = false);
