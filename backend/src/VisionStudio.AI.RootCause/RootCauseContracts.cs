using VisionStudio.Abstractions;

namespace VisionStudio.AI.RootCause;

/// <summary>区分“已观测变化”“相关性嫌疑”与“已确认根因”，仅 L4 才允许判定为 ConfirmedCause。</summary>
public enum RootCauseConclusionKind
{
    ObservedChange,
    CorrelatedSuspect,
    ConfirmedCause
}

/// <summary>四级证据体系：L1 仅检测到变化；L2 统计相关；L3 历史图像回放验证；L4 受控复验或工程师确认。</summary>
public enum EvidenceLevel
{
    L1_ChangeDetected = 1,
    L2_StatisticallyCorrelated = 2,
    L3_ReplayVerified = 3,
    L4_Confirmed = 4
}

public enum RootCauseConfirmationMethod
{
    ControlledReVerification,
    EngineerConfirmed
}

/// <summary>证据评分分项明细，确保评分有明确依据而非黑盒概率。</summary>
public sealed record EvidenceScoreFactor(
    string Name,
    int Points,
    int MaxPoints,
    string Basis);

/// <summary>L3 历史图像回放验证结果（例如使用旧配方重新回放同一批异常图像）。</summary>
public sealed record ReplayVerificationResult(
    string SuspectId,
    string? TargetBaselineVersion = null,
    int ReplayedSampleCount = 0,
    double OriginalNgRate = 0,
    double ReplayedNgRate = 0,
    bool Improved = false,
    string? Summary = null,
    IReadOnlyList<string>? RunIds = null,
    DateTimeOffset? VerifiedAt = null);

/// <summary>L4 受控复验或工程师确认记录。</summary>
public sealed record RootCauseConfirmation(
    string SuspectId,
    RootCauseConfirmationMethod Method,
    string? ConfirmedBy = null,
    string? Notes = null,
    DateTimeOffset? ConfirmedAt = null);

/// <summary>可点击跳转的证据项（追溯 RunId、配方版本、报警、回放或确认记录）。</summary>
public sealed record RootCauseEvidenceItem(
    string EvidenceId,
    string Category,
    string Summary,
    string? TargetType = null,
    string? TargetId = null,
    string? LinkUrl = null,
    DateTimeOffset? ObservedAt = null,
    double? DeltaPercent = null,
    string? MetricName = null,
    double? BaselineValue = null,
    double? AnomalyValue = null);

public sealed record RootCauseSuspect(
    string SuspectId,
    string Title,
    RootCauseConclusionKind ConclusionKind,
    EvidenceLevel EvidenceLevel,
    int EvidenceScore,
    IReadOnlyList<EvidenceScoreFactor> ScoreBreakdown,
    string ScoreSummary,
    string Explanation,
    IReadOnlyList<RootCauseEvidenceItem> SupportingEvidence,
    IReadOnlyList<string> RecommendedActions);

public sealed record RootCauseObservationSample(
    string RunId,
    DateTimeOffset Timestamp,
    string Disposition,
    double? CameraExposureUs = null,
    double? MeanBrightness = null,
    double? Sharpness = null,
    double? EdgeStrength = null,
    double? CircleInliers = null,
    double? TemplateMatchScore = null,
    double? PartOffsetX = null,
    double? PartOffsetY = null,
    double? CycleTimeMs = null,
    double? PlcCycleTimeMs = null,
    int DroppedFrames = 0,
    string? JobId = null,
    int? JobVersion = null,
    string? CalibrationVersion = null,
    IReadOnlyList<string>? DefectTypes = null,
    double? CameraGain = null)
{
    public bool IsNg => QualityDispositions.Parse(Disposition) == QualityDisposition.Ng;
}

public sealed record RootCauseTimelineEvent(
    string EventId,
    DateTimeOffset Timestamp,
    string EventType,
    string Summary,
    string? TargetType = null,
    string? TargetId = null,
    string? LinkUrl = null,
    string? PreviousValue = null,
    string? CurrentValue = null);

public sealed record RootCauseAnalysisRequest(
    string Question,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    string? JobId = null,
    string? StationId = null,
    IReadOnlyList<RootCauseObservationSample>? Samples = null,
    IReadOnlyList<RootCauseTimelineEvent>? Events = null,
    IReadOnlyList<ReplayVerificationResult>? ReplayVerifications = null,
    IReadOnlyList<RootCauseConfirmation>? Confirmations = null);

public sealed record RootCauseReport(
    string ReportId,
    string Question,
    DateTimeOffset? AnomalyStartedAt,
    double BaselineNgRate,
    double AnomalyNgRate,
    RootCauseSuspect? PrimarySuspect,
    IReadOnlyList<RootCauseSuspect> Suspects,
    IReadOnlyList<RootCauseEvidenceItem> AllEvidence,
    IReadOnlyList<string> UnchangedControls,
    IReadOnlyList<string> RecommendedChecks,
    string Summary,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<RootCauseTimelineEvent>? PostAnomalyChanges = null);
