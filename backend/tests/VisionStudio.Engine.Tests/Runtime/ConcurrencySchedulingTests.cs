using System.Diagnostics;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Runtime;
using Xunit;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// CPU/GPU 并发调度（2026-12 完善）：GPU 排队不占用 CPU 名额、队列等待超时独立于节点执行超时，
/// 以及逐节点调度指标（Queue/Execution/Total/Cpu/Gpu/Memory）落到 node.execute span。
/// </summary>
public sealed class ConcurrencySchedulingTests
{
    private sealed class QuickExecutor(string type) : IVisionNodeExecutor
    {
        public string Type { get; } = type;

        public ValueTask<NodeExecutorResult> ExecuteAsync(
            NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(), new Dictionary<string, object?>()));
    }

    private static VisionNodeRegistry Registry(params (string Type, bool Gpu)[] nodes)
    {
        var registry = new VisionNodeRegistry();
        foreach (var (type, gpu) in nodes)
        {
            registry.Register(
                new NodeCatalogItem(
                    type, type, "Test", [], [], [],
                    PluginId: "test",
                    Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore, RequiresGpu: gpu)),
                new QuickExecutor(type),
                "test");
        }
        return registry;
    }

    private static NodeDefinition Node(string id, string type) => new(id, type, null, null, null);

    private static Dictionary<string, VisionValue> Inputs() => new();

    [Fact]
    public async Task GpuQueueWait_DoesNotHoldCpuLane_SoCpuNodeStillRuns()
    {
        using var limiter = new ExecutionConcurrencyLimiter(cpuLimit: 1, gpuLimit: 1);
        using var registry = Registry(("test.cpu", false), ("test.gpu", true));
        var dispatcher = new VisionNodeDispatcher(registry, null, limiter, defaultQueueTimeoutMs: 5000);

        // 外部占住 GPU，让 GPU 节点只能排队；旧逻辑会先占 CPU 再等 GPU，从而饿死 CPU 节点。
        using var gpuHold = await limiter.AcquireAsync(ExecutionResourceKind.Gpu);
        var gpuTask = dispatcher.ExecuteAsync(Node("n-gpu", "test.gpu"), Inputs(), null, CancellationToken.None).AsTask();
        await Task.Delay(100); // 留出时间让 GPU 节点进入 GPU 排队

        // GPU 排队期间不应持有 CPU：CPU 节点应能在队列超时内正常完成。
        await dispatcher.ExecuteAsync(Node("n-cpu", "test.cpu"), Inputs(), null, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(gpuTask.IsCompleted); // GPU 仍被外部占用，GPU 节点仍在排队

        gpuHold.Dispose();
        await gpuTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task QueueTimeout_RejectsWhenLaneSaturated()
    {
        using var limiter = new ExecutionConcurrencyLimiter(cpuLimit: 1, gpuLimit: 0);
        using var registry = Registry(("test.cpu", false));
        var dispatcher = new VisionNodeDispatcher(registry, null, limiter, defaultQueueTimeoutMs: 100);

        using var held = await limiter.AcquireAsync(ExecutionResourceKind.Cpu);
        var start = DateTime.UtcNow;
        var error = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await dispatcher.ExecuteAsync(Node("n-cpu", "test.cpu"), Inputs(), null, CancellationToken.None));
        Assert.Contains("Cpu", error.Message);
        Assert.True(DateTime.UtcNow - start >= TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public async Task Dispatcher_RecordsPerNodeSchedulingMetricsOnSpan()
    {
        var nodeId = "metrics-" + Guid.NewGuid().ToString("N");
        var captured = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == EngineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (string.Equals(activity.GetTagItem("vision.node.id") as string, nodeId, StringComparison.Ordinal))
                    captured.TrySetResult(activity);
            },
        };
        ActivitySource.AddActivityListener(listener);

        using var limiter = new ExecutionConcurrencyLimiter(cpuLimit: 2, gpuLimit: 1);
        using var registry = Registry(("test.metrics", false));
        var dispatcher = new VisionNodeDispatcher(registry, null, limiter);

        await dispatcher.ExecuteAsync(Node(nodeId, "test.metrics"), Inputs(), null, CancellationToken.None);

        var activity = await captured.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(activity.GetTagItem("vision.node.queue_time_ms") is double);
        Assert.True(activity.GetTagItem("vision.node.execution_time_ms") is double);
        Assert.True(activity.GetTagItem("vision.node.total_time_ms") is double);
        Assert.NotNull(activity.GetTagItem("vision.node.cpu_time_ms"));
        Assert.NotNull(activity.GetTagItem("vision.node.gpu_time_ms"));
        Assert.True(activity.GetTagItem("vision.node.memory_allocated_bytes") is long);
    }
}