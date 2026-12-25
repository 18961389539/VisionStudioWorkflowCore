namespace VisionStudio.Api.Modules.Defect;

public sealed record CreateDefectThresholdRequest(
    string RecipeId,
    string? NodeId,
    string ThresholdJson,
    string? Author = null,
    string? Note = null,
    bool Activate = false,
    string? ApprovalId = null,
    string? ApprovedBy = null,
    string? ApprovalReason = null);

public sealed record ActivateDefectThresholdRequest(
    string? ApprovalId = null,
    string? ApprovedBy = null,
    string? Reason = null);

public sealed record CreateDefectReviewItemRequest(
    string SampleRef,
    string? ImagePath = null,
    string? DatasetName = null,
    double Confidence = 0.0,
    string PredictedLabel = "Defect",
    string? SampleSource = null,
    string? ModelVersion = null,
    string? ThresholdVersion = null,
    string? TrainingSetVersion = null,
    string? DefectType = null,
    bool HardSample = false,
    string? EvidenceJson = null);

public sealed record DecideDefectReviewRequest(
    string Decision,
    string? Reviewer = null,
    string? Note = null,
    bool FeedBackToDataset = false,
    string? TargetDatasetName = null);

public sealed record DefectErrorRateSummary(
    long TruePositiveCount,
    long FalsePositiveCount,
    long TrueNegativeCount,
    long FalseNegativeCount,
    double FalsePositiveRate,
    double FalseNegativeRate,
    double TargetFalsePositiveRate,
    double TargetFalseNegativeRate,
    bool FalsePositiveRateMet,
    bool FalseNegativeRateMet,
    long PendingReviewCount,
    long HardSampleCount,
    long TotalReviewedCount);
