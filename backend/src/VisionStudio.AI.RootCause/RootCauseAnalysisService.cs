using System.Collections.Concurrent;

namespace VisionStudio.AI.RootCause;

/// <summary>
/// AI 生产异常根因分析主服务：
/// 串联时间线构建 → 变点检测 → 图像质量/相机/工艺趋势分析 → 配方/标定变更分析 → 四级证据相关性排序 → 证据收集 → 报告生成，
/// 并支持 L3 历史图像回放验证与 L4 受控复验/工程师确认闭环。
/// </summary>
public sealed class RootCauseAnalysisService(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (RootCauseAnalysisRequest Request, RootCauseReport Report)> _sessions = new(StringComparer.Ordinal);

    public RootCauseReport Analyze(RootCauseAnalysisRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reportId = $"rc-{Guid.NewGuid():N}";
        var report = AnalyzeInternal(request, reportId);
        _sessions[report.ReportId] = (request, report);
        return report;
    }

    public RootCauseReport? GetReport(string reportId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        return _sessions.TryGetValue(reportId, out var session) ? session.Report : null;
    }

    public RootCauseReport? ApplyReplayVerification(string reportId, ReplayVerificationResult verification)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        ArgumentNullException.ThrowIfNull(verification);

        if (!_sessions.TryGetValue(reportId, out var session))
            return null;

        var verified = verification with { VerifiedAt = verification.VerifiedAt ?? _clock.GetUtcNow() };
        var existing = (session.Request.ReplayVerifications ?? [])
            .Where(r => !string.Equals(r.SuspectId, verified.SuspectId, StringComparison.OrdinalIgnoreCase))
            .Append(verified)
            .ToArray();

        var updatedRequest = session.Request with { ReplayVerifications = existing };
        var updatedReport = AnalyzeInternal(updatedRequest, reportId);
        _sessions[reportId] = (updatedRequest, updatedReport);
        return updatedReport;
    }

    public RootCauseReport? ConfirmSuspect(string reportId, RootCauseConfirmation confirmation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        ArgumentNullException.ThrowIfNull(confirmation);

        if (!_sessions.TryGetValue(reportId, out var session))
            return null;

        var normalized = confirmation with { ConfirmedAt = confirmation.ConfirmedAt ?? _clock.GetUtcNow() };
        var existing = (session.Request.Confirmations ?? [])
            .Where(c => !string.Equals(c.SuspectId, normalized.SuspectId, StringComparison.OrdinalIgnoreCase))
            .Append(normalized)
            .ToArray();

        var updatedRequest = session.Request with { Confirmations = existing };
        var updatedReport = AnalyzeInternal(updatedRequest, reportId);
        _sessions[reportId] = (updatedRequest, updatedReport);
        return updatedReport;
    }

    private RootCauseReport AnalyzeInternal(RootCauseAnalysisRequest request, string reportId)
    {
        var question = string.IsNullOrWhiteSpace(request.Question)
            ? "生产异常根因分析"
            : request.Question.Trim();

        var timeline = ProductionEventTimeline.Build(request.Samples, request.Events, request.From, request.To);
        var changePoint = ChangePointDetector.Detect(timeline.Samples);

        IReadOnlyList<RootCauseObservationSample> baseline;
        IReadOnlyList<RootCauseObservationSample> anomaly;
        if (changePoint.Detected && changePoint.SplitIndex > 0 && changePoint.SplitIndex < timeline.Samples.Count)
        {
            baseline = timeline.Samples.Take(changePoint.SplitIndex).ToArray();
            anomaly = timeline.Samples.Skip(changePoint.SplitIndex).ToArray();
        }
        else
        {
            var mid = timeline.Samples.Count / 2;
            baseline = timeline.Samples.Take(mid).ToArray();
            anomaly = timeline.Samples.Skip(mid).ToArray();
        }

        var trends = ImageQualityTrendAnalyzer.Analyze(baseline, anomaly);
        var changes = RecipeChangeAnalyzer.Analyze(baseline, anomaly, timeline.Events, trends, changePoint.AnomalyStartedAt);
        var evidence = EvidenceCollector.Collect(anomaly, trends, changes, request.ReplayVerifications, request.Confirmations);
        var suspects = CorrelationAnalyzer.RankSuspects(
            trends,
            changes,
            evidence,
            changePoint,
            request.ReplayVerifications,
            request.Confirmations);

        return RootCauseReportBuilder.Build(
            question,
            changePoint,
            suspects,
            evidence,
            changes.UnchangedControls,
            _clock.GetUtcNow(),
            changes.PostAnomalyChanges,
            reportId);
    }
}
