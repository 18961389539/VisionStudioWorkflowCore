using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class RealtimeResourceTests
{
    [Fact]
    public void DiskAndMemoryGates_RefuseOnlyAtTheConfiguredReserve()
    {
        Assert.True(DiskSpaceGate.TryAdmit(10, 0, out _));
        Assert.True(DiskSpaceGate.TryAdmit(11, 10, out _));
        Assert.False(DiskSpaceGate.TryAdmit(10, 10, out var disk));
        Assert.Contains("10", disk);

        Assert.True(MemoryBudget.TryAdmit(50, 0, out _));
        Assert.True(MemoryBudget.TryAdmit(50, 50, out _));
        Assert.False(MemoryBudget.TryAdmit(51, 50, out var memory));
        Assert.Contains("51", memory);
    }

    [Fact]
    public void Policy_RejectsValuesThatDisableTheWatchdogOrInvertTheQueue()
    {
        var policy = new RealtimeResourcePolicy { MaxQueueLength = -1 };
        Assert.Throws<ArgumentOutOfRangeException>(() => policy.Validate());
        policy.MaxQueueLength = 4;
        policy.RunTimeoutMs = NodeTimeoutPolicy.AbsoluteMaxTimeoutMs + 1;
        Assert.Throws<ArgumentOutOfRangeException>(() => policy.Validate());
    }

    [Fact]
    public void Camera_ReconnectsUntilTheBudgetThenHolds_AndAHealthyLinkClearsIt()
    {
        var recovery = new DeviceLinkRecovery(new RealtimeResourcePolicy { CameraReconnectAttempts = 2 });

        var first = recovery.Observe(DeviceLinkKind.Camera, DeviceLinkEvent.Disconnected);
        Assert.Equal(DeviceRecoveryAction.Reconnect, first.Action);
        Assert.Equal(DeviceLinkState.Recovering, first.State);

        var second = recovery.Observe(DeviceLinkKind.Camera, DeviceLinkEvent.TimedOut);
        Assert.Equal(DeviceRecoveryAction.Reconnect, second.Action);

        var exhausted = recovery.Observe(DeviceLinkKind.Camera, DeviceLinkEvent.Disconnected);
        Assert.Equal(DeviceRecoveryAction.Hold, exhausted.Action);
        Assert.Equal(DeviceLinkState.Faulted, exhausted.State);

        var back = recovery.Observe(DeviceLinkKind.Camera, DeviceLinkEvent.Reconnected);
        Assert.Equal(DeviceRecoveryAction.Continue, back.Action);
        Assert.Equal(DeviceLinkState.Healthy, recovery.CameraState);
    }

    [Fact]
    public void Plc_BriefSilenceIsRetried_ButAnUnconfirmedCommandIsNeverResent()
    {
        var recovery = new DeviceLinkRecovery(new RealtimeResourcePolicy { PlcRetryAttempts = 1 });

        var brief = recovery.Observe(DeviceLinkKind.Plc, DeviceLinkEvent.TimedOut);
        Assert.Equal(DeviceRecoveryAction.Retry, brief.Action);
        Assert.Equal(DeviceLinkState.Unresponsive, brief.State);

        var held = recovery.Observe(DeviceLinkKind.Plc, DeviceLinkEvent.TimedOut);
        Assert.Equal(DeviceRecoveryAction.Hold, held.Action);

        var unconfirmed = new DeviceLinkRecovery(new RealtimeResourcePolicy { PlcRetryAttempts = 3 })
            .Observe(DeviceLinkKind.Plc, DeviceLinkEvent.CommandUnconfirmed);
        Assert.Equal(DeviceRecoveryAction.Hold, unconfirmed.Action);
        Assert.Equal(0, unconfirmed.Attempt);
    }

    [Fact]
    public void BranchPriority_RunsHigherFirst_AndLeavesUntaggedGraphsAlone()
    {
        var data = new VisionWorkflowData
        {
            Definition = new WorkflowDefinition("priority", "priority",
            [
                Node("low", -2),
                Node("normal", 0),
                Node("high", 8)
            ], [])
        };

        var order = NodePriority.TryExecutionOrder(data,
        [
            new PipelineBranchWork("low", ["low"]),
            new PipelineBranchWork("normal", ["normal"]),
            new PipelineBranchWork("high", ["high"])
        ]);

        Assert.NotNull(order);
        Assert.Equal(new[] { 2, 1, 0 }, order);
        Assert.Null(NodePriority.TryExecutionOrder(data,
        [
            new PipelineBranchWork("normal", ["normal"])
        ]));
    }

    [Fact]
    public async Task CaptureLane_DropsOldestWhenFull_AndKeepsGrabOffTheAlgorithm()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = 0;
        await using var lane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy { MaxQueueLength = 1, MaxParallelism = 1, MemoryBudgetBytes = 0, Backpressure = BackpressureMode.Drop, FrameDrop = FrameDropPolicy.DropOldest },
            async (work, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return work.Payload;
            },
            _ => Interlocked.Increment(ref released));

        var first = await lane.SubmitAsync(Work("a", 10));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = await lane.SubmitAsync(Work("b", 10));
        var third = await lane.SubmitAsync(Work("c", 10));
        release.TrySetResult();

        Assert.Equal(FrameAdmissionDecision.Accepted, first.Decision);
        Assert.Equal(FrameAdmissionDecision.Accepted, second.Decision);
        Assert.Equal(FrameAdmissionDecision.Accepted, third.Decision);
        Assert.Contains("dropping", third.Detail);

        var results = await lane.DrainAsync(3, CancellationToken.None);
        Assert.Equal(VisionRunErrorCodes.FrameDropped, results[1].ErrorCode);
        Assert.Equal("b", results[1].FrameId);
        Assert.Equal("a", results[0].Value);
        Assert.Equal("c", results[2].Value);
        Assert.True(Volatile.Read(ref released) >= 3);
        var stats = lane.Snapshot();
        Assert.Equal(0, stats.Queued);
        Assert.Equal(0, stats.ReservedBytes);
        Assert.True(stats.DroppedOldest >= 1);
    }

    [Fact]
    public async Task Backpressure_WaitsThenStillProtectsTheGrabThread()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy
            {
                MaxQueueLength = 1,
                MaxParallelism = 1,
                Backpressure = BackpressureMode.Block,
                BackpressureWaitMs = 80,
                FrameDrop = FrameDropPolicy.None
            },
            async (work, token) =>
            {
                await release.Task.WaitAsync(token);
                return work.Payload;
            });

        await lane.SubmitAsync(Work("a", 1));
        await WaitUntilAsync(() => lane.Snapshot().Inflight == 1);
        await lane.SubmitAsync(Work("b", 1));
        await WaitUntilAsync(() => lane.Snapshot().Queued == 1);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var rejected = await lane.SubmitAsync(Work("c", 1));
        started.Stop();
        release.TrySetResult();

        Assert.Equal(FrameAdmissionDecision.RejectedBackpressure, rejected.Decision);
        Assert.InRange(started.ElapsedMilliseconds, 40, 2000);
    }

    [Fact]
    public async Task LargeFrames_StopAtTheMemoryBudgetInsteadOfQueuingWithoutBound()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lane = new FrameProcessingLane<byte[], string>(
            new RealtimeResourcePolicy
            {
                MaxQueueLength = 8,
                MaxParallelism = 1,
                MemoryBudgetBytes = 1_000,
                Backpressure = BackpressureMode.Reject,
                FrameDrop = FrameDropPolicy.None
            },
            async (work, token) =>
            {
                await release.Task.WaitAsync(token);
                return work.FrameId;
            });

        var first = await lane.SubmitAsync(Work(new byte[800], 800, "big-1"));
        var second = await lane.SubmitAsync(Work(new byte[800], 800, "big-2"));
        release.TrySetResult();

        Assert.Equal(FrameAdmissionDecision.Accepted, first.Decision);
        Assert.Equal(FrameAdmissionDecision.RejectedMemory, second.Decision);
        Assert.Equal(1, lane.Snapshot().RejectedMemory);
    }

    [Fact]
    public async Task DiskReserve_RefusesFramesWhenTheVolumeIsLow()
    {
        var released = 0;
        await using var lane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy { MinFreeDiskBytes = 100, MaxParallelism = 1 },
            (work, _) => ValueTask.FromResult(work.Payload),
            _ => Interlocked.Increment(ref released),
            freeDiskBytes: () => 40);

        var admission = await lane.SubmitAsync(Work("frame", 1));
        Assert.Equal(FrameAdmissionDecision.RejectedDisk, admission.Decision);
        Assert.Equal(1, Volatile.Read(ref released));
        Assert.Equal(0, lane.Snapshot().Accepted);
    }

    [Fact]
    public async Task PriorityChangesWhoRunsNext_ButResultsStayInCaptureOrder()
    {
        var started = new ConcurrentQueue<string>();
        var holdFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy { MaxQueueLength = 8, MaxParallelism = 1, PreserveResultOrder = true, Backpressure = BackpressureMode.Reject },
            async (work, token) =>
            {
                started.Enqueue(work.FrameId);
                if (work.FrameId == "first")
                    await holdFirst.Task.WaitAsync(token);
                return work.Payload;
            });

        await lane.SubmitAsync(Work("first", 1, priority: 0));
        await WaitUntilAsync(() => started.Contains("first"));
        await lane.SubmitAsync(Work("low", 1, priority: 0));
        await lane.SubmitAsync(Work("high", 1, priority: 10));
        holdFirst.TrySetResult();

        var results = await lane.DrainAsync(3, CancellationToken.None);
        Assert.Equal(new[] { "first", "high", "low" }, started.ToArray());
        Assert.Equal(new[] { "first", "low", "high" }, results.Select(result => result.FrameId).ToArray());
        Assert.Equal([1L, 2L, 3L], results.Select(result => result.Sequence).ToArray());
    }

    [Fact]
    public async Task RecipeSwitch_DoesNotLetTheNewVersionOvertakeAnOlderFrame()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy { MaxParallelism = 2, MaxQueueLength = 4, PreserveResultOrder = true },
            async (work, token) =>
            {
                if (work.RecipeVersion == "v1")
                    await hold.Task.WaitAsync(token);
                return work.RecipeVersion!;
            });

        await lane.SubmitAsync(Work("f1", 1, recipe: "v1"));
        await lane.SubmitAsync(Work("f2", 1, recipe: "v2"));
        await WaitUntilAsync(() => lane.Snapshot().Completed >= 1 && lane.Snapshot().Inflight >= 1);
        Assert.False(lane.Results.TryRead(out _));
        hold.TrySetResult();

        var results = await lane.DrainAsync(2, CancellationToken.None);
        Assert.Equal(new[] { "v1", "v2" }, results.Select(result => result.RecipeVersion).ToArray());
        Assert.Equal(new[] { "f1", "f2" }, results.Select(result => result.FrameId).ToArray());
    }

    [Fact]
    public async Task MultiCamera_KeepsOneAdmissionOrderAcrossCameras()
    {
        await using var lane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy { MaxParallelism = 4, MaxQueueLength = 8, PreserveResultOrder = true },
            (work, _) => ValueTask.FromResult(work.Payload));

        string[] cameras = ["cam-a", "cam-b", "cam-c"];
        for (var index = 0; index < 30; index++)
            await lane.SubmitAsync(Work(cameras[index % cameras.Length], 8, frameId: $"{cameras[index % cameras.Length]}:{index}"));

        var results = await lane.DrainAsync(30, CancellationToken.None);
        Assert.Equal(Enumerable.Range(1, 30).Select(value => (long)value), results.Select(result => result.Sequence));
        Assert.Equal("cam-b:1", results[1].FrameId);
    }

    [Fact]
    public async Task StuckNode_IsTimedOutAndTheNextFrameStillRuns()
    {
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy { MaxParallelism = 1, MaxQueueLength = 2, RunTimeoutMs = 80, Backpressure = BackpressureMode.Reject },
            async (work, token) =>
            {
                if (work.FrameId == "stuck")
                    await Task.Delay(Timeout.Infinite, token);
                secondStarted.TrySetResult();
                return work.FrameId;
            });

        await lane.SubmitAsync(Work("stuck", 1));
        await lane.SubmitAsync(Work("next", 1));
        var results = await lane.DrainAsync(2, CancellationToken.None);

        Assert.Equal(VisionRunErrorCodes.NodeTimeout, results[0].ErrorCode);
        Assert.Equal("next", results[1].Value);
        Assert.True(secondStarted.Task.IsCompleted);
        Assert.True(results[0].MemoryBefore > 0);
        Assert.True(results[1].MemoryAfter > 0);
    }

    [Fact]
    public async Task Cancellation_ReachesTheRunningFrameAndTheFramesStillQueued()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy { MaxParallelism = 1, MaxQueueLength = 4, RunTimeoutMs = 0 },
            async (work, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return work.FrameId;
            });

        await lane.SubmitAsync(Work("running", 1));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await lane.SubmitAsync(Work("queued", 1));
        var draining = lane.DrainAsync(2, CancellationToken.None);
        await lane.DisposeAsync();
        var results = await draining.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.All(results, result => Assert.Equal(VisionRunErrorCodes.Cancelled, result.ErrorCode));
        Assert.Equal(new[] { "running", "queued" }, results.Select(result => result.FrameId).ToArray());
    }

    [Fact]
    public async Task RunTrace_StampsRecipeFrameAndMemoryOnTheNodeAndTheRun()
    {
        await using var provider = BuildProvider(new StampExecutor());
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var workflow = new WorkflowDefinition("trace", "trace",
            [new NodeDefinition("n1", StampExecutor.NodeType, "n1", null, null)], []);

        var result = await runner.RunAsync(workflow, new VisionRunOptions(TimeoutMs: 5000)
        {
            Trace = new ExecutionTraceContext("recipe-7", "frame-42", 123456789, DateTimeOffset.Parse("2026-12-18T08:00:00Z"))
        }, runId: "run-trace");

        Assert.True(result.Success, result.Error);
        Assert.Equal("recipe-7", result.RecipeVersion);
        Assert.Equal("frame-42", result.FrameId);
        Assert.Equal(123456789, result.DeviceTimestampNs);
        Assert.True(result.MemoryBeforeBytes > 0);
        Assert.True(result.MemoryAfterBytes > 0);
        var report = Assert.Single(result.NodeReports);
        Assert.Equal("run-trace:n1:1", report.NodeExecutionId);
        Assert.Equal("recipe-7", report.RecipeVersion);
        Assert.Equal("frame-42", report.FrameId);
        Assert.Equal(123456789, report.DeviceTimestampNs);
        Assert.Equal("managed", report.AlgorithmBackend);
        Assert.True(report.MemoryBeforeBytes > 0);
        Assert.True(report.MemoryAfterBytes > 0);
        Assert.Equal(DateTimeOffset.Parse("2026-12-18T08:00:00Z"), result.HostTimestamp);
        Assert.True(report.HostTimestamp >= DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task DefaultNodeTimeout_AppliesWhenTheNodeDoesNotCarryItsOwnBudget()
    {
        var blocking = new BlockingExecutor();
        await using var provider = BuildProvider(blocking);
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var workflow = new WorkflowDefinition("budget", "budget",
            [new NodeDefinition("n1", BlockingExecutor.NodeType, "n1", null, null)], []);

        var pending = runner.RunAsync(workflow, new VisionRunOptions(TimeoutMs: 30000)
        {
            Realtime = new RealtimeResourcePolicy { DefaultNodeTimeoutMs = 200 }
        });
        await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(VisionRunErrorCodes.NodeTimeout, result.ErrorCode);
        Assert.Contains("200 ms", result.Error);
    }

    [Fact]
    [Trait("Category", "Soak")]
    public async Task ContinuousCadence_StaysInsideQueueAndMemory()
    {
        var frames = ReadIterations("VISION_SOAK_FRAMES", 2_000, 100, 1_000_000);
        var hours = ReadIterations("VISION_SOAK_HOURS", 0, 0, 48);
        if (hours > 0)
            frames = Math.Max(frames, Math.Min(1_000_000, hours * 3_600));

        await using var lane = new FrameProcessingLane<int, int>(
            new RealtimeResourcePolicy
            {
                MaxQueueLength = 8,
                MaxParallelism = 4,
                MemoryBudgetBytes = 64 * 1024,
                Backpressure = BackpressureMode.Drop,
                FrameDrop = FrameDropPolicy.DropOldest,
                PreserveResultOrder = true
            },
            (work, _) => ValueTask.FromResult(work.Payload));

        var highest = 0L;
        for (var index = 0; index < frames; index++)
        {
            var camera = index % 4;
            var admission = await lane.SubmitAsync(new AdmittedWork<int>
            {
                FrameId = $"cam-{camera}:{index}",
                RecipeVersion = index % 50 == 0 ? "v-next" : "v-current",
                DeviceTimestampNs = index,
                ByteSize = 1024,
                Payload = camera
            });
            if (admission.Decision == FrameAdmissionDecision.Accepted)
                highest = admission.Sequence;
            if ((index & 63) == 0)
            {
                var mid = lane.Snapshot();
                Assert.InRange(mid.Queued, 0, 8);
                Assert.InRange(mid.ReservedBytes, 0, 64 * 1024);
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var stats = lane.Snapshot();
            if (stats.Queued == 0 && stats.Inflight == 0 &&
                stats.Completed + stats.DroppedOldest + stats.TimedOut + stats.Cancelled + stats.Failed == stats.Accepted)
                break;
            await Task.Delay(5);
        }

        var final = lane.Snapshot();
        Assert.Equal(0, final.Queued);
        Assert.Equal(0, final.Inflight);
        Assert.Equal(0, final.ReservedBytes);
        Assert.True(highest > 0);
        Assert.Equal(final.Accepted, final.Completed + final.DroppedOldest + final.TimedOut + final.Cancelled + final.Failed);
    }

    private static async Task WaitUntilAsync(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!ready() && DateTime.UtcNow < deadline)
            await Task.Delay(5);
        Assert.True(ready());
    }

    private static AdmittedWork<T> Work<T>(T payload, int bytes, string? frameId = null, int priority = 0, string? recipe = null) => new()
    {
        Payload = payload,
        FrameId = frameId ?? payload?.ToString() ?? "",
        ByteSize = bytes,
        Priority = priority,
        RecipeVersion = recipe
    };

    private static NodeDefinition Node(string id, int priority) => new(
        id, "test.priority", id, null,
        new Dictionary<string, JsonElement> { [NodePriority.ParameterName] = JsonSerializer.SerializeToElement(priority) });

    private static int ReadIterations(string name, int fallback, int min, int max)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? Math.Clamp(value, min, max) : fallback;

    private static ServiceProvider BuildProvider(IVisionNodeExecutor executor)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        services.AddWorkflowDSL();
        var registry = new VisionNodeRegistry();
        registry.Register(new NodeCatalogItem(executor.Type, executor.Type, "Test", [], [], [], PluginId: "test",
            Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore)), executor, "test");
        services.AddSingleton(registry);
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();
        services.AddSingleton<WorkflowPlanCache>();
        services.AddTransient<WorkflowCoreVisionRunner>();
        return services.BuildServiceProvider();
    }

    private sealed class StampExecutor : IVisionNodeExecutor
    {
        public const string NodeType = "test.realtime.stamp";
        public string Type => NodeType;

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(),
                new Dictionary<string, object?> { [NodeSummaryKeys.AlgorithmBackend] = "managed" }));
    }

    private sealed class BlockingExecutor : IVisionNodeExecutor
    {
        public const string NodeType = "test.realtime.blocking";
        public string Type => NodeType;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }
}
