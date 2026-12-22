namespace VisionStudio.AI.RootCause;

/// <summary>
/// AI 生产异常根因分析主服务：
/// 串联时间线构建 → 变点检测 → 图像质量/相机/工艺趋势分析 → 配方/标定变更分析 → 相关性排序 → 证据收集 → 报告生成。
/// </summary>
public sealed class RootCauseAnalysisService(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public RootCauseReport Analyze(RootCauseAnalysisRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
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
        var evidence = EvidenceCollector.Collect(anomaly, trends, changes);
        var suspects = CorrelationAnalyzer.RankSuspects(trends, changes, evidence);

        return RootCauseReportBuilder.Build(
            question,
            changePoint,
            suspects,
            evidence,
            changes.UnchangedControls,
            _clock.GetUtcNow());
    }
}
