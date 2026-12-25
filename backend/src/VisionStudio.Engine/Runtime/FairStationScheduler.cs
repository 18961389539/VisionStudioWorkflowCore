using System.Collections.Concurrent;
using System.Diagnostics;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Engine.Runtime;

public enum SchedulePriority
{
    Low = 0,
    Normal = 1,
    High = 2
}

public enum BackpressureRejectPolicy
{
    RejectNewest = 0,
    DegradeLowPriority = 1
}

public sealed record FairSchedulerOptions(
    int MaxTotalQueueDepth = 256,
    int MaxConsecutiveRunsPerStation = 3,
    int TimeoutDegradationThreshold = 2,
    BackpressureRejectPolicy RejectPolicy = BackpressureRejectPolicy.RejectNewest);

public sealed record SchedulerMetricsSnapshot(
    int QueueDepth,
    long EnqueuedCount,
    long ExecutedCount,
    long RejectedCount,
    double LastWaitMs,
    IReadOnlyDictionary<string, int> ConsecutiveTimeoutsByStation);

/// <summary>
/// 公平调度器：结合优先级队列、工站权重、最大连续执行次数防饥饿、超时自动降级与背压拒绝策略，
/// 防止高负载工站长期占满执行资源。
/// </summary>
public sealed class FairStationScheduler
{
    private readonly FairSchedulerOptions _options;
    private readonly object _gate = new();
    private readonly List<QueuedWorkItem> _queue = [];
    private readonly ConcurrentDictionary<string, int> _stationWeights = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _consecutiveTimeouts = new(StringComparer.OrdinalIgnoreCase);

    private string? _lastDispatchedStation;
    private int _consecutiveStationRuns;
    private long _enqueuedCount;
    private long _executedCount;
    private long _rejectedCount;
    private double _lastWaitMs;

    public FairStationScheduler(FairSchedulerOptions? options = null)
    {
        _options = options ?? new FairSchedulerOptions();
    }

    public void SetStationWeight(string stationId, int weight)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stationId);
        _stationWeights[stationId] = Math.Clamp(weight, 1, 100);
    }

    public void RecordTimeout(string stationId)
    {
        _consecutiveTimeouts.AddOrUpdate(stationId, 1, (_, cur) => cur + 1);
    }

    public void RecordSuccess(string stationId)
    {
        _consecutiveTimeouts.TryRemove(stationId, out _);
    }

    public bool TryEnqueue(
        string stationId,
        SchedulePriority priority,
        Func<CancellationToken, Task> work,
        out Task completion,
        out string? rejectionReason)
    {
        var normalizedStation = string.IsNullOrWhiteSpace(stationId) ? "default" : stationId.Trim();
        lock (_gate)
        {
            if (_queue.Count >= _options.MaxTotalQueueDepth)
            {
                if (_options.RejectPolicy == BackpressureRejectPolicy.DegradeLowPriority && priority > SchedulePriority.Low)
                {
                    var lowIdx = _queue.FindLastIndex(q => q.EffectivePriority == SchedulePriority.Low);
                    if (lowIdx >= 0)
                    {
                        var dropped = _queue[lowIdx];
                        _queue.RemoveAt(lowIdx);
                        Interlocked.Increment(ref _rejectedCount);
                        dropped.Tcs.TrySetException(new InvalidOperationException($"Dropped low-priority task for station '{dropped.StationId}' due to backpressure."));
                    }
                    else
                    {
                        Interlocked.Increment(ref _rejectedCount);
                        ObservabilitySignals.RecordQueueWait("scheduler:global", Volatile.Read(ref _lastWaitMs), _queue.Count);
                        completion = Task.CompletedTask;
                        rejectionReason = $"Scheduler queue full ({_queue.Count}/{_options.MaxTotalQueueDepth}).";
                        return false;
                    }
                }
                else
                {
                    Interlocked.Increment(ref _rejectedCount);
                    ObservabilitySignals.RecordQueueWait("scheduler:global", Volatile.Read(ref _lastWaitMs), _queue.Count);
                    completion = Task.CompletedTask;
                    rejectionReason = $"Scheduler queue full ({_queue.Count}/{_options.MaxTotalQueueDepth}).";
                    return false;
                }
            }

            var timeouts = _consecutiveTimeouts.TryGetValue(normalizedStation, out var t) ? t : 0;
            var effectivePriority = timeouts >= _options.TimeoutDegradationThreshold && priority > SchedulePriority.Low
                ? priority - 1
                : priority;

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(new QueuedWorkItem(
                normalizedStation,
                effectivePriority,
                _stationWeights.TryGetValue(normalizedStation, out var w) ? w : 1,
                Stopwatch.GetTimestamp(),
                work,
                tcs));
            Interlocked.Increment(ref _enqueuedCount);
            ObservabilitySignals.RecordQueueWait("scheduler:global", Volatile.Read(ref _lastWaitMs), _queue.Count);
            completion = tcs.Task;
            rejectionReason = null;
            return true;
        }
    }

    public async Task<bool> DispatchNextAsync(CancellationToken ct = default)
    {
        QueuedWorkItem? next;
        lock (_gate)
        {
            if (_queue.Count == 0) return false;

            var mustYield = _lastDispatchedStation is not null
                && _consecutiveStationRuns >= _options.MaxConsecutiveRunsPerStation
                && _queue.Any(q => !string.Equals(q.StationId, _lastDispatchedStation, StringComparison.OrdinalIgnoreCase));

            var candidates = mustYield
                ? _queue.Where(q => !string.Equals(q.StationId, _lastDispatchedStation, StringComparison.OrdinalIgnoreCase))
                : _queue;

            next = candidates
                .OrderByDescending(q => (int)q.EffectivePriority)
                .ThenByDescending(q => q.Weight)
                .ThenBy(q => q.EnqueuedAt)
                .First();

            _queue.Remove(next);

            if (string.Equals(_lastDispatchedStation, next.StationId, StringComparison.OrdinalIgnoreCase))
                _consecutiveStationRuns++;
            else
            {
                _lastDispatchedStation = next.StationId;
                _consecutiveStationRuns = 1;
            }
        }

        var waitMs = Stopwatch.GetElapsedTime(next.EnqueuedAt).TotalMilliseconds;
        Volatile.Write(ref _lastWaitMs, waitMs);
        ObservabilitySignals.RecordQueueWait($"scheduler:{next.StationId}", waitMs, GetQueueDepth());

        try
        {
            await next.Work(ct).ConfigureAwait(false);
            RecordSuccess(next.StationId);
            Interlocked.Increment(ref _executedCount);
            next.Tcs.TrySetResult();
        }
        catch (TimeoutException ex)
        {
            RecordTimeout(next.StationId);
            next.Tcs.TrySetException(ex);
        }
        catch (OperationCanceledException ex)
        {
            next.Tcs.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            next.Tcs.TrySetException(ex);
        }
        return true;
    }

    public int GetQueueDepth()
    {
        lock (_gate) return _queue.Count;
    }

    public SchedulerMetricsSnapshot GetMetrics()
    {
        lock (_gate)
        {
            return new SchedulerMetricsSnapshot(
                _queue.Count,
                Interlocked.Read(ref _enqueuedCount),
                Interlocked.Read(ref _executedCount),
                Interlocked.Read(ref _rejectedCount),
                Volatile.Read(ref _lastWaitMs),
                new Dictionary<string, int>(_consecutiveTimeouts, StringComparer.OrdinalIgnoreCase));
        }
    }

    private sealed record QueuedWorkItem(
        string StationId,
        SchedulePriority EffectivePriority,
        int Weight,
        long EnqueuedAt,
        Func<CancellationToken, Task> Work,
        TaskCompletionSource Tcs);
}
