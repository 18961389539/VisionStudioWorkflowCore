namespace VisionStudio.Api.Shadow;

public sealed record ShadowResourceStatus(
    bool PausedDueToResourcePressure,
    string? PauseReason,
    int ActiveRuns,
    int QueuedRuns,
    long SkippedCount,
    double AvailableMemoryMb);

/// <summary>
/// 影子运行资源限制器：
/// 绝不抢占正式生产资源；当并发饱和、队列满或可用内存不足时优先自动暂停/跳过影子运行，确保不影响正式产线节拍。
/// </summary>
public sealed class ShadowResourceLimiter(
    int maxConcurrentRuns = 1,
    int maxQueueDepth = 64,
    double minAvailableMemoryMb = 256.0,
    Func<double>? availableMemoryMbProvider = null)
{
    private readonly SemaphoreSlim _concurrencyGate = new(Math.Max(1, maxConcurrentRuns), Math.Max(1, maxConcurrentRuns));
    private readonly int _maxQueueDepth = Math.Max(1, maxQueueDepth);
    private readonly double _minAvailableMemoryMb = Math.Max(0, minAvailableMemoryMb);
    private readonly Func<double> _memoryProvider = availableMemoryMbProvider ?? DefaultAvailableMemoryMb;
    private int _queuedRuns;
    private int _activeRuns;
    private long _skippedCount;
    private volatile bool _paused;
    private volatile string? _pauseReason;

    public bool TryEnqueue()
    {
        var availableMb = _memoryProvider();
        if (availableMb < _minAvailableMemoryMb)
        {
            _paused = true;
            _pauseReason = $"可用内存 {availableMb:0.#} MB 低于影子运行阈值 {_minAvailableMemoryMb:0.#} MB，已自动暂停影子运行。";
            Interlocked.Increment(ref _skippedCount);
            return false;
        }

        if (Volatile.Read(ref _queuedRuns) >= _maxQueueDepth)
        {
            _paused = true;
            _pauseReason = $"影子队列已满（{_maxQueueDepth}），已自动暂停新影子任务以保护正式生产。";
            Interlocked.Increment(ref _skippedCount);
            return false;
        }

        _paused = false;
        _pauseReason = null;
        Interlocked.Increment(ref _queuedRuns);
        return true;
    }

    public bool TryEnterExecution()
    {
        Interlocked.Decrement(ref _queuedRuns);
        if (!_concurrencyGate.Wait(0))
        {
            _paused = true;
            _pauseReason = "影子并发槽位已满，跳过本帧以保护正式生产。";
            Interlocked.Increment(ref _skippedCount);
            return false;
        }
        Interlocked.Increment(ref _activeRuns);
        return true;
    }

    public void CancelQueued()
    {
        Interlocked.Decrement(ref _queuedRuns);
    }

    public void ExitExecution()
    {
        Interlocked.Decrement(ref _activeRuns);
        _concurrencyGate.Release();
    }

    public ShadowResourceStatus Status() => new(
        _paused,
        _pauseReason,
        Volatile.Read(ref _activeRuns),
        Volatile.Read(ref _queuedRuns),
        Interlocked.Read(ref _skippedCount),
        _memoryProvider());

    private static double DefaultAvailableMemoryMb()
    {
        var info = GC.GetGCMemoryInfo();
        var availableBytes = Math.Max(0, info.TotalAvailableMemoryBytes - info.MemoryLoadBytes);
        return availableBytes / (1024.0 * 1024.0);
    }
}
