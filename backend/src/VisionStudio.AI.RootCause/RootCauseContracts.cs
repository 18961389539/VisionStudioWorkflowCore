using VisionStudio.Abstractions;

namespace VisionStudio.AI.RootCause;

/// <summary>区分“相关性嫌疑”与“已确认原因”，避免把统计学相关误报成确定性因果。</summary>
public enum RootCauseConclusionKind
{
    CorrelatedSuspect,
    ConfirmedCause
}

/// <summary>可点击跳转的证据项（追溯 RunId、配方版本、报警或诊断指标）。</summary>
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
    double Confidence,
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
    IReadOnlyList<string>? DefectTypes = null)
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
    IReadOnlyList<RootCauseTimelineEvent>? Events = null);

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
    DateTimeOffset GeneratedAt);
