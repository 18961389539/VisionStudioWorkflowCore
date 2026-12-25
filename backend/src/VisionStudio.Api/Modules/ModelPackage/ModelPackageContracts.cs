namespace VisionStudio.Api.Modules.ModelPackage;

public sealed record UpdateShapeModelAssetRequest(string? Name = null, string? Description = null);

public sealed record ShapeModelAssetReference(string WorkflowId, string NodeId);

public sealed record GcApplyRequest(bool Confirm = false);

public sealed record ExtractShapeModelAssetRequest(
    string WorkflowId,
    string NodeId,
    string? Name = null,
    string? SourceImageSha256 = null,
    string? CreatedBy = null);

public sealed record ExtractShapeModelAssetResponse(
    string AssetId,
    int Version,
    string Sha256,
    long SizeBytes,
    string Revision,
    bool RevisionRecordDeferred);

public sealed record RegisterOnnxModelVersionRequest(
    string PackageId,
    string ModelName,
    string Version,
    string ExpectedSha256,
    bool Activate = false,
    string? Author = null,
    string? Note = null,
    string? TrainingSetVersion = null,
    string? SampleSource = null);

public sealed record CompareOnnxModelRequest(
    string? BaselineModelId = null,
    double? CandidateFalsePositiveRate = null,
    double? CandidateFalseNegativeRate = null,
    double? CandidateAccuracy = null,
    double? CandidateLatencyMs = null,
    double MaxFalsePositiveRate = 0.05,
    double MaxFalseNegativeRate = 0.02);

public sealed record ModelSha256VerificationResult(
    string Id,
    string PackageId,
    string ModelName,
    string Version,
    string ExpectedSha256,
    string? ActualSha256,
    bool Verified,
    bool IsTampered,
    DateTimeOffset CheckedAt,
    string Details);

public sealed record CreateOnnxShadowComparisonRequest(
    string PrimaryModelId,
    string ShadowModelId,
    string SampleRef,
    string PrimaryLabel,
    string ShadowLabel,
    double PrimaryConfidence,
    double ShadowConfidence,
    double PrimaryLatencyMs = 0,
    double ShadowLatencyMs = 0,
    bool? Agreed = null);

public sealed record TemplateAssetReference(string WorkflowId, string NodeId);
