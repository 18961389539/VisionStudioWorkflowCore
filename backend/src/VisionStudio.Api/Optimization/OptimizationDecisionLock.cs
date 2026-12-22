using System.Collections.Concurrent;

namespace VisionStudio.Api;

/// <summary>
/// 按优化会话 ID 串行化采纳/拒绝/恢复决策，防止并发请求同时读取 AwaitingApproval 并重复生成配方版本。
/// </summary>
public sealed class OptimizationDecisionLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string sessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var semaphore = _locks.GetOrAdd(sessionId.Trim(), static _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(ct);
        return new Releaser(semaphore);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                semaphore.Release();
        }
    }
}
