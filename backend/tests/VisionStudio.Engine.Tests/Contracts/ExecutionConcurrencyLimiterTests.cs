using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>CPU/GPU 并发闸门：限制同时执行的节点数、支持超时与取消、未配置时不限制。</summary>
public sealed class ExecutionConcurrencyLimiterTests
{
    [Fact]
    public async Task CpuLimit_CapsConcurrentHolders_AndTimeoutRejectsExtra()
    {
        using var limiter = new ExecutionConcurrencyLimiter(cpuLimit: 1, gpuLimit: 0);
        using var first = await limiter.AcquireAsync(ExecutionResourceKind.Cpu);

        var start = DateTime.UtcNow;
        var timeout = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await limiter.AcquireAsync(ExecutionResourceKind.Cpu, timeoutMs: 50));
        Assert.Contains("Cpu", timeout.Message);
        Assert.True(DateTime.UtcNow - start >= TimeSpan.FromMilliseconds(30));
    }

    [Fact]
    public async Task GpuAndCpuLanes_AreIndependent()
    {
        using var limiter = new ExecutionConcurrencyLimiter(cpuLimit: 1, gpuLimit: 1);
        using var cpu = await limiter.AcquireAsync(ExecutionResourceKind.Cpu);
        // CPU 已占满，但 GPU 车道不应受影响。
        using var gpu = await limiter.AcquireAsync(ExecutionResourceKind.Gpu);
    }

    [Fact]
    public async Task Unlimited_ReturnsSlotWithoutBlocking()
    {
        using var limiter = new ExecutionConcurrencyLimiter(cpuLimit: 0, gpuLimit: 0);
        Assert.False(limiter.IsBounded);
        var slots = new List<IExecutionSlot>();
        for (var i = 0; i < 8; i++) slots.Add(await limiter.AcquireAsync(ExecutionResourceKind.Cpu));
        foreach (var slot in slots) slot.Dispose();
    }

    [Fact]
    public async Task Cancellation_StopsWaitingForSlot()
    {
        using var limiter = new ExecutionConcurrencyLimiter(cpuLimit: 1, gpuLimit: 0);
        using var held = await limiter.AcquireAsync(ExecutionResourceKind.Cpu);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await limiter.AcquireAsync(ExecutionResourceKind.Cpu, cts.Token));
    }

    [Fact]
    public async Task ConcurrentHolders_NeverExceedLimit()
    {
        const int limit = 2;
        using var limiter = new ExecutionConcurrencyLimiter(limit, 0);
        var current = 0;
        var peak = 0;

        var tasks = Enumerable.Range(0, 12).Select(async _ =>
        {
            using var slot = await limiter.AcquireAsync(ExecutionResourceKind.Cpu);
            var now = Interlocked.Increment(ref current);
            InterlockedMax(ref peak, now);
            await Task.Delay(20);
            Interlocked.Decrement(ref current);
        });
        await Task.WhenAll(tasks);
        Assert.True(peak <= limit, $"peak concurrency {peak} exceeded limit {limit}");
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int snapshot;
        while (value > (snapshot = Volatile.Read(ref target)))
            Interlocked.CompareExchange(ref target, value, snapshot);
    }
}