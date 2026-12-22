namespace VisionStudio.AI.RootCause;

public sealed record ProductionTimelineWindow(
    IReadOnlyList<RootCauseObservationSample> Samples,
    IReadOnlyList<RootCauseTimelineEvent> Events);

/// <summary>按时间窗口过滤并排序生产样本与系统事件，构建统一的时间线。</summary>
public static class ProductionEventTimeline
{
    public static ProductionTimelineWindow Build(
        IReadOnlyList<RootCauseObservationSample>? samples,
        IReadOnlyList<RootCauseTimelineEvent>? events,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null)
    {
        var filteredSamples = (samples ?? [])
            .Where(s => (!from.HasValue || s.Timestamp >= from.Value) && (!to.HasValue || s.Timestamp <= to.Value))
            .OrderBy(s => s.Timestamp)
            .ThenBy(s => s.RunId, StringComparer.Ordinal)
            .ToArray();

        var filteredEvents = (events ?? [])
            .Where(e => (!from.HasValue || e.Timestamp >= from.Value) && (!to.HasValue || e.Timestamp <= to.Value))
            .OrderBy(e => e.Timestamp)
            .ThenBy(e => e.EventId, StringComparer.Ordinal)
            .ToArray();

        return new ProductionTimelineWindow(filteredSamples, filteredEvents);
    }
}
