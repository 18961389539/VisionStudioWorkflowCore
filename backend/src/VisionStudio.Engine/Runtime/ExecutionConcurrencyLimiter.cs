namespace VisionStudio.Engine.Runtime;

public enum ExecutionResourceKind
{
    Cpu,
    Gpu
}

/// <summary>
/// CPU / GPU 并发闸门（可注入，非全局静态）。
///
/// 用于限制“同时执行的节点数量”：CPU 车道限制并行算法节点，GPU 车道限制同时占用显卡的节点
/// （GPU 显存/上下文通常只允许 1~2 个并发，超发会导致 OOM 或推理抖动）。
/// 限制为 0 表示不限制；宿主按工控机核数/显卡能力在组合根构造并注入
/// <see cref="VisionNodeDispatcher"/>，未注入时保持既有“不额外限制”的行为。
/// </summary>
public sealed class ExecutionConcurrencyLimiter : IDisposable
{
    private readonly SemaphoreSlim? _cpu;
    private readonly SemaphoreSlim? _gpu;

    public ExecutionConcurrencyLimiter(int cpuLimit, int gpuLimit)
    {
        if (cpuLimit is < 0 or > 1024) throw new ArgumentOutOfRangeException(nameof(cpuLimit), cpuLimit, "cpuLimit must be 0..1024.");
        if (gpuLimit is < 0 or > 1024) throw new ArgumentOutOfRangeException(nameof(gpuLimit), gpuLimit, "gpuLimit must be 0..1024.");
        CpuLimit = cpuLimit;
        GpuLimit = gpuLimit;
        _cpu = cpuLimit > 0 ? new SemaphoreSlim(cpuLimit, cpuLimit) : null;
        _gpu = gpuLimit > 0 ? new SemaphoreSlim(gpuLimit, gpuLimit) : null;
    }

    public int CpuLimit { get; }

    public int GpuLimit { get; }

    public bool IsBounded => _cpu is not null || _gpu is not null;

    /// <summary>获取一个执行槽；限制为 0 时立即返回空租约（零开销）。</summary>
    public async ValueTask<IExecutionSlot> AcquireAsync(
        ExecutionResourceKind kind,
        CancellationToken cancellationToken = default,
        int timeoutMs = 0)
    {
        var semaphore = kind == ExecutionResourceKind.Gpu ? _gpu : _cpu;
        if (semaphore is null) return NullSlot.Instance;

        if (timeoutMs > 0)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeoutMs);
            try
            {
                await semaphore.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {timeoutMs} ms waiting for a free {kind} execution slot.", ex);
            }
            return new Slot(semaphore);
        }

        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Slot(semaphore);
    }

    public void Dispose()
    {
        _cpu?.Dispose();
        _gpu?.Dispose();
    }

    private sealed class Slot(SemaphoreSlim semaphore) : IExecutionSlot
    {
        private SemaphoreSlim? _semaphore = semaphore;

        public void Dispose()
            => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }

    private sealed class NullSlot : IExecutionSlot
    {
        public static readonly NullSlot Instance = new();

        public void Dispose()
        {
        }
    }
}

/// <summary>一次并发槽租约；Dispose 即释放槽位。</summary>
public interface IExecutionSlot : IDisposable
{
}