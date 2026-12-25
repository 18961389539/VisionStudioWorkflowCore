using System.Collections.Concurrent;
using System.Diagnostics;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Engine.Runtime;

public sealed record StationResourceBudget(
    int CpuConcurrency = 4,
    int GpuConcurrency = 1,
    int CameraCaptureConcurrency = 2,
    long MemoryBudgetMb = 512,
    long FileWriteBytesPerSecond = 50 * 1024 * 1024,
    int MaxQueueDepth = 64);

public sealed record StationResourceSnapshot(
    string StationId,
    int ActiveCpu,
    int ActiveGpu,
    int ActiveCameraCaptures,
    long ReservedMemoryMb,
    int QueueDepth,
    long RejectedCount,
    double LastWaitMs);

/// <summary>
/// 工站级资源隔离器：为每个工站独立限制 CPU 并发、GPU 并发、相机采集并发、内存预算、
/// 文件写入速率与算法队列长度，确保单个高负载或异常工站不会占满共享资源或拖垮其他工站。
/// </summary>
public sealed class StationResourceGovernor : IDisposable
{
    private readonly StationResourceBudget _defaultBudget;
    private readonly ConcurrentDictionary<string, StationBucket> _buckets = new(StringComparer.OrdinalIgnoreCase);

    public StationResourceGovernor(StationResourceBudget? defaultBudget = null)
    {
        _defaultBudget = defaultBudget ?? new StationResourceBudget();
    }

    public void ConfigureStation(string stationId, StationResourceBudget budget)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stationId);
        _buckets[stationId] = new StationBucket(stationId, budget);
    }

    public ValueTask<IDisposable> AcquireCpuAsync(string stationId, CancellationToken ct = default)
        => GetBucket(stationId).AcquireSlotAsync(StationSlotKind.Cpu, ct);

    public ValueTask<IDisposable> AcquireGpuAsync(string stationId, CancellationToken ct = default)
        => GetBucket(stationId).AcquireSlotAsync(StationSlotKind.Gpu, ct);

    public ValueTask<IDisposable> AcquireCameraCaptureAsync(string stationId, CancellationToken ct = default)
        => GetBucket(stationId).AcquireSlotAsync(StationSlotKind.Camera, ct);

    public IDisposable ReserveMemory(string stationId, long memoryMb)
        => GetBucket(stationId).ReserveMemory(memoryMb);

    public ValueTask ThrottleFileWriteAsync(string stationId, long bytes, CancellationToken ct = default)
        => GetBucket(stationId).ThrottleFileWriteAsync(bytes, ct);

    public bool TryEnterQueue(string stationId, out int currentDepth)
        => GetBucket(stationId).TryEnterQueue(out currentDepth);

    public void LeaveQueue(string stationId)
        => GetBucket(stationId).LeaveQueue();

    public StationResourceSnapshot GetSnapshot(string stationId)
        => GetBucket(stationId).GetSnapshot();

    public IReadOnlyList<StationResourceSnapshot> GetAllSnapshots()
        => _buckets.Values.Select(b => b.GetSnapshot()).OrderBy(s => s.StationId, StringComparer.OrdinalIgnoreCase).ToList();

    private StationBucket GetBucket(string stationId)
    {
        var key = string.IsNullOrWhiteSpace(stationId) ? "default" : stationId.Trim();
        return _buckets.GetOrAdd(key, id => new StationBucket(id, _defaultBudget));
    }

    public void Dispose()
    {
        foreach (var bucket in _buckets.Values)
            bucket.Dispose();
        _buckets.Clear();
    }

    private enum StationSlotKind
    {
        Cpu,
        Gpu,
        Camera
    }

    private sealed class StationBucket : IDisposable
    {
        private readonly string _stationId;
        private readonly StationResourceBudget _budget;
        private readonly SemaphoreSlim _cpu;
        private readonly SemaphoreSlim _gpu;
        private readonly SemaphoreSlim _camera;
        private readonly object _rateGate = new();

        private int _activeCpu;
        private int _activeGpu;
        private int _activeCamera;
        private long _reservedMemoryMb;
        private int _queueDepth;
        private long _rejectedCount;
        private double _lastWaitMs;
        private long _windowBytes;
        private long _windowStartTimestamp = Stopwatch.GetTimestamp();

        public StationBucket(string stationId, StationResourceBudget budget)
        {
            _stationId = stationId;
            _budget = budget;
            _cpu = new SemaphoreSlim(Math.Max(1, budget.CpuConcurrency), Math.Max(1, budget.CpuConcurrency));
            _gpu = new SemaphoreSlim(Math.Max(1, budget.GpuConcurrency), Math.Max(1, budget.GpuConcurrency));
            _camera = new SemaphoreSlim(Math.Max(1, budget.CameraCaptureConcurrency), Math.Max(1, budget.CameraCaptureConcurrency));
        }

        public async ValueTask<IDisposable> AcquireSlotAsync(StationSlotKind kind, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var sem = kind switch
            {
                StationSlotKind.Gpu => _gpu,
                StationSlotKind.Camera => _camera,
                _ => _cpu
            };
            await sem.WaitAsync(ct).ConfigureAwait(false);
            sw.Stop();
            var waitMs = sw.Elapsed.TotalMilliseconds;
            Volatile.Write(ref _lastWaitMs, waitMs);
            ObservabilitySignals.RecordQueueWait($"station:{_stationId}:{kind}", waitMs, Volatile.Read(ref _queueDepth));

            switch (kind)
            {
                case StationSlotKind.Gpu: Interlocked.Increment(ref _activeGpu); break;
                case StationSlotKind.Camera: Interlocked.Increment(ref _activeCamera); break;
                default: Interlocked.Increment(ref _activeCpu); break;
            }

            return new SlotLease(this, sem, kind);
        }

        public IDisposable ReserveMemory(long memoryMb)
        {
            if (memoryMb <= 0) return NoopLease.Instance;
            while (true)
            {
                var current = Interlocked.Read(ref _reservedMemoryMb);
                var next = current + memoryMb;
                if (next > _budget.MemoryBudgetMb)
                    throw new InvalidOperationException($"Station '{_stationId}' memory budget exceeded ({next} MB > {_budget.MemoryBudgetMb} MB).");
                if (Interlocked.CompareExchange(ref _reservedMemoryMb, next, current) == current)
                    return new MemoryLease(this, memoryMb);
            }
        }

        public async ValueTask ThrottleFileWriteAsync(long bytes, CancellationToken ct)
        {
            if (bytes <= 0 || _budget.FileWriteBytesPerSecond <= 0) return;
            var delayMs = 0;
            lock (_rateGate)
            {
                var now = Stopwatch.GetTimestamp();
                var elapsedSec = Stopwatch.GetElapsedTime(_windowStartTimestamp, now).TotalSeconds;
                if (elapsedSec >= 1.0)
                {
                    _windowStartTimestamp = now;
                    _windowBytes = 0;
                }
                _windowBytes += bytes;
                if (_windowBytes > _budget.FileWriteBytesPerSecond)
                {
                    var overflowRatio = (double)(_windowBytes - _budget.FileWriteBytesPerSecond) / _budget.FileWriteBytesPerSecond;
                    delayMs = Math.Clamp((int)Math.Ceiling(overflowRatio * 1000.0), 10, 1000);
                }
            }
            if (delayMs > 0)
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }

        public bool TryEnterQueue(out int currentDepth)
        {
            while (true)
            {
                var cur = Volatile.Read(ref _queueDepth);
                if (cur >= _budget.MaxQueueDepth)
                {
                    Interlocked.Increment(ref _rejectedCount);
                    ObservabilitySignals.RecordQueueWait($"station:{_stationId}:queue", Volatile.Read(ref _lastWaitMs), cur);
                    currentDepth = cur;
                    return false;
                }
                var next = cur + 1;
                if (Interlocked.CompareExchange(ref _queueDepth, next, cur) == cur)
                {
                    ObservabilitySignals.RecordQueueWait($"station:{_stationId}:queue", Volatile.Read(ref _lastWaitMs), next);
                    currentDepth = next;
                    return true;
                }
            }
        }

        public void LeaveQueue()
        {
            while (true)
            {
                var cur = Volatile.Read(ref _queueDepth);
                if (cur <= 0) return;
                if (Interlocked.CompareExchange(ref _queueDepth, cur - 1, cur) == cur)
                {
                    ObservabilitySignals.RecordQueueWait($"station:{_stationId}:queue", Volatile.Read(ref _lastWaitMs), cur - 1);
                    return;
                }
            }
        }

        public StationResourceSnapshot GetSnapshot() => new(
            _stationId,
            Volatile.Read(ref _activeCpu),
            Volatile.Read(ref _activeGpu),
            Volatile.Read(ref _activeCamera),
            Interlocked.Read(ref _reservedMemoryMb),
            Volatile.Read(ref _queueDepth),
            Interlocked.Read(ref _rejectedCount),
            Volatile.Read(ref _lastWaitMs));

        public void Dispose()
        {
            _cpu.Dispose();
            _gpu.Dispose();
            _camera.Dispose();
        }

        private sealed class SlotLease(StationBucket owner, SemaphoreSlim semaphore, StationSlotKind kind) : IDisposable
        {
            private SemaphoreSlim? _sem = semaphore;

            public void Dispose()
            {
                var s = Interlocked.Exchange(ref _sem, null);
                if (s is null) return;
                switch (kind)
                {
                    case StationSlotKind.Gpu: Interlocked.Decrement(ref owner._activeGpu); break;
                    case StationSlotKind.Camera: Interlocked.Decrement(ref owner._activeCamera); break;
                    default: Interlocked.Decrement(ref owner._activeCpu); break;
                }
                s.Release();
            }
        }

        private sealed class MemoryLease(StationBucket owner, long bytesMb) : IDisposable
        {
            private long _remaining = bytesMb;

            public void Dispose()
            {
                var val = Interlocked.Exchange(ref _remaining, 0);
                if (val > 0) Interlocked.Add(ref owner._reservedMemoryMb, -val);
            }
        }

        private sealed class NoopLease : IDisposable
        {
            public static readonly NoopLease Instance = new();
            public void Dispose() { }
        }
    }
}
