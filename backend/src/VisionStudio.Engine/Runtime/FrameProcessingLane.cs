using System.Threading.Channels;

namespace VisionStudio.Engine.Runtime;

public enum FrameAdmissionDecision
{
    Accepted,
    DroppedOldest,
    DroppedNewest,
    RejectedBackpressure,
    RejectedMemory,
    RejectedDisk,
    RejectedCancelled
}

public enum FrameLifecycleEventKind
{
    Received,
    Queued,
    Dropped,
    Started,
    Completed,
    TimedOut,
    Rejected,
    Retried,
    Cancelled
}

public sealed record FrameLifecycleEvent(
    FrameLifecycleEventKind Kind,
    string FrameId,
    long Sequence,
    FrameAdmissionDecision? Decision = null,
    string? Reason = null,
    string? Detail = null,
    string? RecipeVersion = null,
    string? BatchId = null,
    string? StationId = null,
    string? CameraId = null,
    string? ProductId = null,
    DateTimeOffset Timestamp = default);

public sealed record FrameAdmission(FrameAdmissionDecision Decision, long Sequence, string? Detail);

public sealed record OrderedFrameResult<TResult>(
    long Sequence,
    string FrameId,
    string? RecipeVersion,
    long? DeviceTimestampNs,
    int Priority,
    bool Success,
    TResult? Value,
    string? Error,
    string? ErrorCode,
    double DurationMs,
    long MemoryBefore,
    long MemoryAfter);

public sealed record FrameLaneStats(
    long Accepted,
    long DroppedOldest,
    long DroppedNewest,
    long RejectedBackpressure,
    long RejectedMemory,
    long RejectedDisk,
    long RejectedCancelled,
    long Completed,
    long TimedOut,
    long Cancelled,
    long Failed,
    int Queued,
    int Inflight,
    long ReservedBytes)
{
    public long TotalDropped => DroppedOldest + DroppedNewest;
    public long TotalRejected => RejectedBackpressure + RejectedMemory + RejectedDisk + RejectedCancelled;
    public long TotalReceived => Accepted + DroppedNewest + TotalRejected;
    public double DropRate => TotalReceived > 0 ? (double)(TotalDropped + TotalRejected) / TotalReceived : 0.0;
}

/// <summary>
/// 把相机采集和算法处理拆开的有界车道。
/// 采集侧只调用 <see cref="SubmitAsync"/>；算法在固定数量的工人里跑。
/// 队列、内存、磁盘和取消都在入队时决定，抓图线程不会被算法拖住，除非策略明确要求短暂阻塞。
/// <see cref="RealtimeResourcePolicy.PreserveResultOrder"/> 为真时，先完成的高优先级帧也会按采集顺序交出。
/// </summary>
public sealed class FrameProcessingLane<TFrame, TResult> : IAsyncDisposable
{
    private readonly RealtimeResourcePolicy _policy;
    private readonly Func<AdmittedWork<TFrame>, CancellationToken, ValueTask<TResult>> _process;
    private readonly Action<TFrame>? _release;
    private readonly Func<long?>? _freeDiskBytes;
    private readonly Action<FrameLifecycleEvent>? _onLifecycleEvent;
    private readonly object _gate = new();
    private readonly LinkedList<Slot> _queued = new();
    private readonly SortedDictionary<long, OrderedFrameResult<TResult>> _ready = new();
    private readonly Channel<OrderedFrameResult<TResult>> _results = Channel.CreateUnbounded<OrderedFrameResult<TResult>>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
    private readonly SemaphoreSlim _work = new(0);
    private readonly SemaphoreSlim _space = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _workers;
    private long _sequence;
    private long _nextEmit = 1;
    private int _inflight;
    private long _reservedBytes;
    private long _accepted;
    private long _droppedOldest;
    private long _droppedNewest;
    private long _rejectedBackpressure;
    private long _rejectedMemory;
    private long _rejectedDisk;
    private long _rejectedCancelled;
    private long _completed;
    private long _timedOut;
    private long _cancelled;
    private long _failed;
    private int _disposed;

    public FrameProcessingLane(
        RealtimeResourcePolicy policy,
        Func<AdmittedWork<TFrame>, CancellationToken, ValueTask<TResult>> process,
        Action<TFrame>? release = null,
        Func<long?>? freeDiskBytes = null,
        Action<FrameLifecycleEvent>? onLifecycleEvent = null)
    {
        _policy = (policy ?? throw new ArgumentNullException(nameof(policy))).MaterializeForLane();
        _process = process ?? throw new ArgumentNullException(nameof(process));
        _release = release;
        _freeDiskBytes = freeDiskBytes;
        _onLifecycleEvent = onLifecycleEvent;
        _workers = new Task[_policy.MaxParallelism];
        for (var index = 0; index < _workers.Length; index++)
            _workers[index] = Task.Run(WorkerLoop);
    }

    public ChannelReader<OrderedFrameResult<TResult>> Results => _results.Reader;

    public FrameLaneStats Snapshot()
    {
        lock (_gate)
        {
            return new FrameLaneStats(
                _accepted, _droppedOldest, _droppedNewest, _rejectedBackpressure, _rejectedMemory, _rejectedDisk,
                _rejectedCancelled, _completed, _timedOut, _cancelled, _failed, _queued.Count, _inflight, _reservedBytes);
        }
    }

    public ValueTask<FrameAdmission> SubmitAsync(AdmittedWork<TFrame> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        EmitLifecycle(FrameLifecycleEventKind.Received, work);
        if (Volatile.Read(ref _disposed) != 0 || _cts.IsCancellationRequested)
            return ValueTask.FromResult(Reject(work, FrameAdmissionDecision.RejectedCancelled, ref _rejectedCancelled, "Lane is shutting down."));

        if (_policy.Backpressure == BackpressureMode.Block && _policy.BackpressureWaitMs > 0)
            return WaitThenAdmitAsync(work, cancellationToken);

        return ValueTask.FromResult(AdmitNow(work));
    }

    public async Task<IReadOnlyList<OrderedFrameResult<TResult>>> DrainAsync(int count, CancellationToken cancellationToken = default)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        var list = new List<OrderedFrameResult<TResult>>(count);
        while (list.Count < count)
        {
            while (list.Count < count && _results.Reader.TryRead(out var ready))
                list.Add(ready);
            if (list.Count >= count) break;
            if (!await _results.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                break;
        }
        return list;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        try { _work.Release(_workers.Length); } catch (SemaphoreFullException) { /* 工人已被唤醒 */ }
        try { _space.Release(_workers.Length + 1); } catch (SemaphoreFullException) { /* 提交侧已被唤醒 */ }
        var finished = Task.WhenAll(_workers);
        var completed = await Task.WhenAny(finished, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        if (completed != finished)
        {
            // 不观察取消的算法会占住工人。车道到这里停止接收，避免关闭路径无限等待。
        }

        List<Slot>? leftover = null;
        lock (_gate)
        {
            if (_queued.Count > 0)
            {
                leftover = new List<Slot>(_queued.Count);
                foreach (var slot in _queued) leftover.Add(slot);
                _queued.Clear();
            }
        }
        if (leftover is not null)
        {
            foreach (var slot in leftover)
            {
                Release(slot.Work.Payload);
                EmitLifecycle(FrameLifecycleEventKind.Cancelled, slot.Work, FrameAdmissionDecision.RejectedCancelled,
                    "Cancelled", "Lane shut down before this frame was processed.");
                Publish(CancelledResult(slot, "Lane shut down before this frame was processed."));
            }
        }
        _results.Writer.TryComplete();
        _cts.Dispose();
        _work.Dispose();
        _space.Dispose();
    }

    private async ValueTask<FrameAdmission> WaitThenAdmitAsync(AdmittedWork<TFrame> work, CancellationToken cancellationToken)
    {
        var deadline = Environment.TickCount64 + _policy.BackpressureWaitMs;
        while (true)
        {
            var immediate = TryAdmitIfRoom(work);
            if (immediate is not null) return immediate;
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) return AdmitNow(work);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            try
            {
                if (!await _space.WaitAsync(TimeSpan.FromMilliseconds(remaining), linked.Token).ConfigureAwait(false))
                    return AdmitNow(work);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Reject(work, FrameAdmissionDecision.RejectedCancelled, ref _rejectedCancelled, "Lane was cancelled while waiting for queue space.");
            }
        }
    }

    private FrameAdmission? TryAdmitIfRoom(AdmittedWork<TFrame> work)
    {
        List<TFrame>? released = null;
        FrameAdmission? admission;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _cts.IsCancellationRequested)
                admission = RejectLocked(work, FrameAdmissionDecision.RejectedCancelled, ref _rejectedCancelled, "Lane is shutting down.", ref released);
            else
            {
                var disk = CheckDisk();
                if (disk is not null)
                    admission = RejectLocked(work, FrameAdmissionDecision.RejectedDisk, ref _rejectedDisk, disk, ref released);
                else if (_queued.Count >= _policy.MaxQueueLength)
                    admission = null;
                else if (!MemoryFits(work.ByteSize) && !CanFreeMemory(work.ByteSize))
                    admission = null;
                else
                {
                    if (!MemoryFits(work.ByteSize))
                        DropOldestUntil(work.ByteSize, ref released);
                    admission = MemoryFits(work.ByteSize) ? AcceptLocked(work) : null;
                }
            }
        }
        ReleaseAll(released);
        return admission;
    }

    private FrameAdmission AdmitNow(AdmittedWork<TFrame> work)
    {
        List<TFrame>? released = null;
        FrameAdmission admission;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _cts.IsCancellationRequested)
                admission = RejectLocked(work, FrameAdmissionDecision.RejectedCancelled, ref _rejectedCancelled, "Lane is shutting down.", ref released);
            else
            {
                var disk = CheckDisk();
                if (disk is not null)
                    admission = RejectLocked(work, FrameAdmissionDecision.RejectedDisk, ref _rejectedDisk, disk, ref released);
                else
                {
                    var incoming = Math.Max(0, work.ByteSize);
                    if (!MemoryFits(incoming))
                    {
                        if (_policy.FrameDrop == FrameDropPolicy.DropOldest || _policy.Backpressure == BackpressureMode.Drop)
                            DropOldestUntil(incoming, ref released);
                    }

                    if (!MemoryFits(incoming))
                        admission = RejectLocked(work, FrameAdmissionDecision.RejectedMemory, ref _rejectedMemory,
                            $"Admitting {incoming} bytes would exceed the {_policy.MemoryBudgetBytes} byte frame budget.", ref released);
                    else if (_queued.Count >= _policy.MaxQueueLength)
                    {
                        if (_policy.FrameDrop == FrameDropPolicy.DropOldest ||
                            (_policy.Backpressure == BackpressureMode.Drop && _policy.FrameDrop != FrameDropPolicy.DropNewest))
                        {
                            if (!DropOldestOne(ref released))
                                admission = RejectLocked(work, FrameAdmissionDecision.RejectedBackpressure, ref _rejectedBackpressure,
                                    "Queue is full and no queued frame can be dropped.", ref released);
                            else
                                admission = AcceptLocked(work, droppedOldest: true);
                        }
                        else if (_policy.FrameDrop == FrameDropPolicy.DropNewest || _policy.Backpressure == BackpressureMode.Drop)
                            admission = RejectLocked(work, FrameAdmissionDecision.DroppedNewest, ref _droppedNewest,
                                "Queue is full. The newest frame was dropped so the camera grab thread is not blocked.", ref released);
                        else
                            admission = RejectLocked(work, FrameAdmissionDecision.RejectedBackpressure, ref _rejectedBackpressure,
                                $"Queue is full (limit {_policy.MaxQueueLength}).", ref released);
                    }
                    else
                        admission = AcceptLocked(work);
                }
            }
        }
        ReleaseAll(released);
        return admission;
    }

    private FrameAdmission AcceptLocked(AdmittedWork<TFrame> work, bool droppedOldest = false)
    {
        var sequence = ++_sequence;
        work.Sequence = sequence;
        var bytes = Math.Max(0, work.ByteSize);
        _reservedBytes += bytes;
        _queued.AddLast(new Slot(work, bytes));
        _accepted++;
        _work.Release();
        EmitLifecycle(FrameLifecycleEventKind.Queued, work, FrameAdmissionDecision.Accepted);
        return new FrameAdmission(
            FrameAdmissionDecision.Accepted,
            sequence,
            droppedOldest ? "Accepted after dropping the oldest queued frame." : null);
    }

    private bool MemoryFits(long incoming) =>
        _policy.MemoryBudgetBytes <= 0 || _reservedBytes + Math.Max(0, incoming) <= _policy.MemoryBudgetBytes;

    private bool CanFreeMemory(long incoming)
    {
        if (_policy.MemoryBudgetBytes <= 0 || MemoryFits(incoming)) return true;
        if (_policy.FrameDrop != FrameDropPolicy.DropOldest && _policy.Backpressure != BackpressureMode.Drop) return false;
        long reserved = _reservedBytes;
        foreach (var slot in _queued)
        {
            reserved -= slot.Bytes;
            if (reserved + Math.Max(0, incoming) <= _policy.MemoryBudgetBytes) return true;
        }
        return false;
    }

    private void DropOldestUntil(long incoming, ref List<TFrame>? released)
    {
        while (!MemoryFits(incoming) && DropOldestOne(ref released))
        {
        }
    }

    private bool DropOldestOne(ref List<TFrame>? released)
    {
        var node = _queued.First;
        if (node is null) return false;
        _queued.RemoveFirst();
        _reservedBytes -= node.Value.Bytes;
        _droppedOldest++;
        var dropped = node.Value;
        PublishLocked(DropResult(dropped));
        EmitLifecycle(FrameLifecycleEventKind.Dropped, dropped.Work, FrameAdmissionDecision.DroppedOldest,
            "DropOldest", "Frame was dropped from queue to keep the capture queue inside its limit.");
        (released ??= new List<TFrame>()).Add(dropped.Work.Payload);
        try { _space.Release(); } catch (SemaphoreFullException) { /* 没有提交侧在等 */ }
        return true;
    }

    private string? CheckDisk()
    {
        if (_policy.MinFreeDiskBytes <= 0 || _freeDiskBytes is null) return null;
        long? free;
        try { free = _freeDiskBytes(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Free disk could not be measured ({ex.GetType().Name}). New frames are refused.";
        }
        if (free is null) return "Free disk could not be measured. New frames are refused.";
        return DiskSpaceGate.TryAdmit(free.Value, _policy.MinFreeDiskBytes, out var reason) ? null : reason;
    }

    private FrameAdmission Reject(AdmittedWork<TFrame> work, FrameAdmissionDecision decision, ref long counter, string detail)
    {
        List<TFrame>? released = null;
        FrameAdmission admission;
        lock (_gate) admission = RejectLocked(work, decision, ref counter, detail, ref released);
        ReleaseAll(released);
        return admission;
    }

    private FrameAdmission RejectLocked(AdmittedWork<TFrame> work, FrameAdmissionDecision decision, ref long counter, string detail, ref List<TFrame>? released)
    {
        counter++;
        (released ??= new List<TFrame>()).Add(work.Payload);
        var kind = decision == FrameAdmissionDecision.DroppedNewest
            ? FrameLifecycleEventKind.Dropped
            : FrameLifecycleEventKind.Rejected;
        var reason = decision == FrameAdmissionDecision.DroppedNewest ? "DropNewest" : decision.ToString();
        EmitLifecycle(kind, work, decision, reason, detail);
        return new FrameAdmission(decision, 0, detail);
    }

    private void ReleaseAll(List<TFrame>? released)
    {
        if (released is null) return;
        foreach (var payload in released) Release(payload);
    }

    private async Task WorkerLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            Slot? slot = null;
            lock (_gate) slot = DequeueHighest();
            if (slot is null)
            {
                try { await _work.WaitAsync(_cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            await ProcessAsync(slot).ConfigureAwait(false);
        }
    }

    private Slot? DequeueHighest()
    {
        if (_queued.Count == 0) return null;
        LinkedListNode<Slot>? best = null;
        for (var node = _queued.First; node is not null; node = node.Next)
        {
            if (best is null) { best = node; continue; }
            var priority = node.Value.Work.Priority.CompareTo(best.Value.Work.Priority);
            if (priority > 0 || (priority == 0 && node.Value.Work.Sequence < best.Value.Work.Sequence))
                best = node;
        }

        var chosen = best!.Value;
        _queued.Remove(best);
        _inflight++;
        return chosen;
    }

    private async Task ProcessAsync(Slot slot)
    {
        EmitLifecycle(FrameLifecycleEventKind.Started, slot.Work);
        var memoryBefore = ExecutionDiagnostics.SampleWorkingSet();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var item = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var timeoutMs = _policy.ResolveItemTimeoutMs();
        if (timeoutMs > 0) item.CancelAfter(timeoutMs);
        OrderedFrameResult<TResult> result;
        try
        {
            var value = await _process(slot.Work, item.Token).ConfigureAwait(false);
            if (!_cts.IsCancellationRequested && item.IsCancellationRequested)
                result = Failure(slot, memoryBefore, started, VisionRunErrorCodes.NodeTimeout,
                    $"Frame processing exceeded its {timeoutMs} ms budget.", timedOut: true);
            else
                result = Success(slot, value, memoryBefore, started);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            result = Failure(slot, memoryBefore, started, VisionRunErrorCodes.Cancelled, "Frame processing was cancelled.", cancelled: true);
        }
        catch (OperationCanceledException) when (item.IsCancellationRequested)
        {
            result = Failure(slot, memoryBefore, started, VisionRunErrorCodes.NodeTimeout,
                $"Frame processing exceeded its {timeoutMs} ms budget.", timedOut: true);
        }
        catch (Exception ex)
        {
            result = Failure(slot, memoryBefore, started, VisionRunErrorCodes.NodeFailure, ex.Message, failed: true);
        }
        finally
        {
            Release(slot.Work.Payload);
        }

        lock (_gate)
        {
            _inflight--;
            _reservedBytes -= slot.Bytes;
            if (_reservedBytes < 0) _reservedBytes = 0;
            PublishLocked(result);
            try { _space.Release(); } catch (SemaphoreFullException) { /* 没有提交侧在等 */ }
        }
    }

    private void Publish(OrderedFrameResult<TResult> result)
    {
        lock (_gate) PublishLocked(result);
    }

    private void PublishLocked(OrderedFrameResult<TResult> result)
    {
        if (!_policy.PreserveResultOrder)
        {
            _results.Writer.TryWrite(result);
            return;
        }

        _ready[result.Sequence] = result;
        while (_ready.TryGetValue(_nextEmit, out var next))
        {
            _ready.Remove(_nextEmit);
            _nextEmit++;
            _results.Writer.TryWrite(next);
        }
    }

    private OrderedFrameResult<TResult> Success(Slot slot, TResult value, long memoryBefore, long started)
    {
        lock (_gate) _completed++;
        EmitLifecycle(FrameLifecycleEventKind.Completed, slot.Work);
        return new OrderedFrameResult<TResult>(
            slot.Work.Sequence, slot.Work.FrameId, slot.Work.RecipeVersion, slot.Work.DeviceTimestampNs, slot.Work.Priority,
            true, value, null, null, Elapsed(started), memoryBefore, ExecutionDiagnostics.SampleWorkingSet());
    }

    private OrderedFrameResult<TResult> Failure(
        Slot slot, long memoryBefore, long started, string code, string error,
        bool timedOut = false, bool cancelled = false, bool failed = false)
    {
        lock (_gate)
        {
            if (timedOut) _timedOut++;
            else if (cancelled) _cancelled++;
            else if (failed) _failed++;
        }
        if (timedOut)
            EmitLifecycle(FrameLifecycleEventKind.TimedOut, slot.Work, reason: code, detail: error);
        else if (cancelled)
            EmitLifecycle(FrameLifecycleEventKind.Cancelled, slot.Work, reason: code, detail: error);
        return new OrderedFrameResult<TResult>(
            slot.Work.Sequence, slot.Work.FrameId, slot.Work.RecipeVersion, slot.Work.DeviceTimestampNs, slot.Work.Priority,
            false, default, error, code, Elapsed(started), memoryBefore, ExecutionDiagnostics.SampleWorkingSet());
    }

    private static OrderedFrameResult<TResult> DropResult(Slot slot) => new(
        slot.Work.Sequence, slot.Work.FrameId, slot.Work.RecipeVersion, slot.Work.DeviceTimestampNs, slot.Work.Priority,
        false, default, "Frame was dropped to keep the capture queue inside its limit.", VisionRunErrorCodes.FrameDropped,
        0, 0, 0);

    private static OrderedFrameResult<TResult> CancelledResult(Slot slot, string error) => new(
        slot.Work.Sequence, slot.Work.FrameId, slot.Work.RecipeVersion, slot.Work.DeviceTimestampNs, slot.Work.Priority,
        false, default, error, VisionRunErrorCodes.Cancelled, 0, 0, 0);

    private void EmitLifecycle(
        FrameLifecycleEventKind kind,
        AdmittedWork<TFrame> work,
        FrameAdmissionDecision? decision = null,
        string? reason = null,
        string? detail = null)
    {
        var handler = _onLifecycleEvent;
        if (handler is null) return;
        try
        {
            handler(new FrameLifecycleEvent(
                Kind: kind,
                FrameId: work.FrameId,
                Sequence: work.Sequence,
                Decision: decision,
                Reason: reason,
                Detail: detail,
                RecipeVersion: work.RecipeVersion,
                BatchId: work.BatchId,
                StationId: work.StationId,
                CameraId: work.CameraId,
                ProductId: work.ProductId,
                Timestamp: DateTimeOffset.UtcNow));
        }
        catch
        {
            // Telemetry observer failures must never disrupt frame acquisition or processing.
        }
    }

    private void Release(TFrame payload)
    {
        try { _release?.Invoke(payload); }
        catch { /* 释放失败不能挡住下一次采集 */ }
    }

    private static double Elapsed(long started) => System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private sealed class Slot(AdmittedWork<TFrame> work, long bytes)
    {
        public AdmittedWork<TFrame> Work { get; } = work;
        public long Bytes { get; } = bytes;
    }
}

public sealed class AdmittedWork<TFrame>
{
    public long Sequence { get; internal set; }
    public string FrameId { get; init; } = "";
    public string? RecipeVersion { get; init; }
    public long? DeviceTimestampNs { get; init; }
    public int Priority { get; init; }
    public long ByteSize { get; init; }
    public string? BatchId { get; init; }
    public string? StationId { get; init; }
    public string? CameraId { get; init; }
    public string? ProductId { get; init; }
    public required TFrame Payload { get; init; }
}
