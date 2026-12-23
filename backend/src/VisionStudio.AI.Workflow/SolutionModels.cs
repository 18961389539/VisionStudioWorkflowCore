using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Workflow;

public enum InspectionTargetCategory
{
    Localization,
    MissingComponent,
    AlignmentOrAngle,
    HeightOr3D,
    SurfaceDefect,
    Dimension,
    OcrOrCode,
    Generic
}

public sealed record ParsedInspectionTarget(
    string TargetId,
    string Name,
    InspectionTargetCategory Category,
    IReadOnlyList<string> DefectKeywords,
    bool Requires3D = false,
    string? RecommendedLocalization = null,
    IReadOnlyList<string>? RecommendedAlgorithms = null,
    int Priority = 1);

public sealed record RequirementParseResult(
    string Requirement,
    IReadOnlyList<ParsedInspectionTarget> Targets,
    double AllowedRotationDeg,
    double? MaxCycleTimeMs,
    bool ZeroEscapeRequired,
    double MinAccuracy,
    double MaxFalsePositiveRate,
    string ReasoningSource,
    IReadOnlyList<string> Notes);

public sealed record SampleImageQualityMetrics(
    string SampleId,
    int Width,
    int Height,
    double MeanBrightness,
    double ContrastStdDev,
    double SharpnessLaplacian,
    double OverexposedRatio,
    double UnderexposedRatio,
    double EstimatedNoise,
    bool HasDepthChannel = false);

public sealed record ImageQualityReport(
    int AnalyzedCount,
    double AverageBrightness,
    double AverageContrast,
    double AverageSharpness,
    double MaxOverexposedRatio,
    double MaxUnderexposedRatio,
    string QualityGrade,
    IReadOnlyList<string> Issues,
    IReadOnlyList<string> PreprocessingRecommendations,
    IReadOnlyList<SampleImageQualityMetrics> SampleMetrics);

public sealed record AlgorithmRecommendation(
    string TargetId,
    string TargetName,
    string LocalizationAlgorithm,
    IReadOnlyList<string> DetectionAlgorithms,
    string Rationale,
    IReadOnlyDictionary<string, ParameterRange>? SuggestedSearchRanges = null);

public sealed record SolutionAcceptanceCriteria(
    double MinAccuracy = 0.95,
    double MaxFalseNegativeRate = 0.0,
    double MaxFalsePositiveRate = 0.05,
    double? MaxP99CycleTimeMs = null);

public sealed record FailureSampleAttribution(
    string SampleId,
    string ExpectedDisposition,
    string ActualDisposition,
    string FailureKind,
    string SuspectedCause,
    string SuggestedAction,
    double? DurationMs = null,
    string? ErrorMessage = null);

/// <summary>
/// 单个数据集分区（迭代验证集或最终盲测集）的混淆矩阵证据。
/// 零分母比率保持 null；未完成判定（复核/异常/未知/跳过/取消）单列并阻止宣称独立验收通过。
/// </summary>
public sealed record SolutionSetMetrics(
    int SampleCount,
    int JudgedCount,
    double? JudgedAccuracy,
    double? Coverage,
    int FalseNegatives,
    int FalsePositives,
    double? FalseNegativeRate,
    double? FalsePositiveRate,
    int ReviewCount,
    int ErrorCount,
    double? P99CycleTimeMs,
    IReadOnlyList<string> EvidenceIssues);

public sealed record SolutionIterationRecord(
    int IterationIndex,
    string PlanId,
    string CandidateName,
    WorkflowDefinition Workflow,
    IReadOnlyDictionary<string, double> ParameterValues,
    double? TuningAccuracy,
    double? HoldoutAccuracy,
    int FalseNegatives,
    int FalsePositives,
    double? CycleTimeMs,
    double? P99CycleTimeMs,
    bool Accepted,
    string FailureSummary,
    IReadOnlyList<FailureSampleAttribution> FailureAttributions,
    string FailureAnalysisSource,
    DateTimeOffset Timestamp,
    SolutionSetMetrics? ValidationMetrics = null,
    SolutionSetMetrics? FinalAcceptanceMetrics = null,
    string? WorkflowHash = null);

public sealed record SolutionTopologyDiff(
    IReadOnlyList<string> AddedNodes,
    IReadOnlyList<string> RemovedNodes,
    IReadOnlyList<string> ModifiedNodes,
    IReadOnlyList<string> AddedEdges,
    IReadOnlyList<string> RemovedEdges);

public sealed record SolutionParameterDiff(
    string NodeId,
    string ParameterName,
    string? OldValue,
    string? NewValue);

public sealed record SolutionRevisionEntry(
    string RevisionId,
    string Action,
    string Actor,
    string Summary,
    string WorkflowHash,
    WorkflowDefinition? WorkflowSnapshot,
    IReadOnlyList<SolutionParameterDiff> ParameterDiffs,
    SolutionTopologyDiff? TopologyDiff,
    int? IterationIndex,
    int? CreatedJobVersion,
    DateTimeOffset Timestamp);

public enum SolutionSessionStatus
{
    Pending,
    Running,
    AwaitingApproval,
    ShadowRunning,
    Approved,
    NeedsManualReview,
    Rejected,
    RolledBack,
    Failed
}

public sealed record SolutionProposalSession(
    string SessionId,
    string Requirement,
    string? DatasetId,
    string CameraId,
    string? JobId,
    int? BaseJobVersion,
    SolutionSessionStatus Status,
    string CurrentStage,
    int ProgressPercent,
    RequirementParseResult? ParsedRequirement,
    ImageQualityReport? ImageQuality,
    IReadOnlyList<AlgorithmRecommendation> AlgorithmRecommendations,
    SolutionAcceptanceCriteria AcceptanceCriteria,
    IReadOnlyList<SolutionIterationRecord> Iterations,
    string? RecommendedPlanId,
    WorkflowDefinition? RecommendedWorkflow,
    IReadOnlyList<SolutionRevisionEntry> Revisions,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ShadowSessionId = null,
    string? ShadowStationId = null,
    int? AdoptedJobVersion = null,
    string? Summary = null,
    string? Error = null,
    int? AdoptedIterationIndex = null,
    IReadOnlyList<string>? EvidenceIssues = null);
