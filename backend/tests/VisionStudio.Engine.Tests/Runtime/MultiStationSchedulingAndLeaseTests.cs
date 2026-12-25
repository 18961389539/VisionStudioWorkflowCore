using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests.Runtime;

public sealed class MultiStationSchedulingAndLeaseTests
{
    [Fact]
    public async Task FourStations_IsolatesGpuAndExceptions_SingleStationCannotMonopolizeGpu()
    {
        using var governor = new StationResourceGovernor(new StationResourceBudget(
            CpuConcurrency: 2,
            GpuConcurrency: 1,
            CameraCaptureConcurrency: 1,
            MemoryBudgetMb: 256,
            MaxQueueDepth: 8));

        using var s1Gpu = await governor.AcquireGpuAsync("station-1");
        using var s2Gpu = await governor.AcquireGpuAsync("station-2");
        using var s3Gpu = await governor.AcquireGpuAsync("station-3");
        using var s4Gpu = await governor.AcquireGpuAsync("station-4");

        // Station 1 attempting a second concurrent GPU acquisition must wait (cannot monopolize other stations' GPUs)
        using var shortTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await governor.AcquireGpuAsync("station-1", shortTimeout.Token));

        Assert.Equal(1, governor.GetSnapshot("station-1").ActiveGpu);
        Assert.Equal(1, governor.GetSnapshot("station-2").ActiveGpu);
        Assert.Equal(1, governor.GetSnapshot("station-3").ActiveGpu);
        Assert.Equal(1, governor.GetSnapshot("station-4").ActiveGpu);
    }

    [Fact]
    public async Task FairScheduler_EnforcesMaxConsecutiveRuns_TimeoutDegradation_AndBackpressure()
    {
        var scheduler = new FairStationScheduler(new FairSchedulerOptions(
            MaxTotalQueueDepth: 3,
            MaxConsecutiveRunsPerStation: 2,
            TimeoutDegradationThreshold: 1,
            RejectPolicy: BackpressureRejectPolicy.RejectNewest));

        scheduler.SetStationWeight("heavy", 10);
        scheduler.SetStationWeight("light", 1);

        var order = new List<string>();
        Assert.True(scheduler.TryEnqueue("heavy", SchedulePriority.High, _ => { order.Add("heavy-1"); return Task.CompletedTask; }, out _, out _));
        Assert.True(scheduler.TryEnqueue("heavy", SchedulePriority.High, _ => { order.Add("heavy-2"); return Task.CompletedTask; }, out _, out _));
        Assert.True(scheduler.TryEnqueue("light", SchedulePriority.Normal, _ => { order.Add("light-1"); return Task.CompletedTask; }, out _, out _));

        // 4th task hits backpressure limit and is rejected with metrics recorded
        Assert.False(scheduler.TryEnqueue("heavy", SchedulePriority.High, _ => Task.CompletedTask, out _, out var rejectReason));
        Assert.Contains("queue full", rejectReason, StringComparison.OrdinalIgnoreCase);

        while (await scheduler.DispatchNextAsync()) { }

        // After 2 consecutive runs from heavy, light-1 must run
        Assert.Equal(["heavy-1", "heavy-2", "light-1"], order);

        var metrics = scheduler.GetMetrics();
        Assert.Equal(1, metrics.RejectedCount);
        Assert.Equal(3, metrics.ExecutedCount);

        // Timeout triggers automatic degradation for heavy station
        scheduler.TryEnqueue("heavy", SchedulePriority.High, _ => throw new TimeoutException("gpu timeout"), out var timeoutTask, out _);
        await scheduler.DispatchNextAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => timeoutTask);
        Assert.Equal(1, scheduler.GetMetrics().ConsecutiveTimeoutsByStation["heavy"]);
    }

    [Fact]
    public void ResourceLeaseRegistry_ReleasesOnTimeoutOrDispose_AndBlocksTraceAfterCancellation()
    {
        var registry = new ResourceLeaseRegistry();
        var released = false;

        using (var lease = registry.Acquire(LeasedResourceKind.Gpu, "gpu-0", "node-infer", TimeSpan.FromMilliseconds(20), () => released = true))
        {
            Assert.Equal(1, registry.ActiveCount);
            Assert.Equal("gpu-0", lease.Info.ResourceId);
        }
        Assert.True(released);
        Assert.Equal(0, registry.ActiveCount);

        // Expired lease reclamation
        var expiredReleased = false;
        registry.Acquire(LeasedResourceKind.PlcChannel, "plc-1", "node-plc", TimeSpan.Zero, () => expiredReleased = true);
        Assert.Equal(1, registry.RevokeExpired(DateTimeOffset.UtcNow.AddSeconds(1)));
        Assert.True(expiredReleased);
        Assert.Equal(0, registry.ActiveCount);

        // Cancelled task must not persist trace records
        using var cts = new CancellationTokenSource();
        Assert.True(ResourceLeaseRegistry.CanPersistTrace(cts.Token));
        cts.Cancel();
        Assert.False(ResourceLeaseRegistry.CanPersistTrace(cts.Token));
    }

    [Fact]
    public void ExplainableExecutionPlan_RoundTripsPlanAndResourceConsumption()
    {
        var builder = new ExplainableExecutionPlanBuilder("run-42", "v3", "fp-abc123");
        builder.RecordCacheHit("node-blur-1");
        builder.RecordFusedSegment(["node-blur-1", "node-threshold-2"]);
        builder.RecordNode("node-blur-1", "image.blur", 1.5, 4.2, usedCpu: true, usedGpu: false, cacheHit: true, fusedSegmentId: "seg-1");
        builder.RecordNode("node-infer-3", "inference.onnx", 3.0, 12.8, usedCpu: false, usedGpu: true);
        builder.RecordPeakConcurrency(cpuSlots: 2, gpuSlots: 1);

        var plan = builder.Build();
        var restored = ExplainableExecutionPlan.FromJson(plan.ToJson());

        Assert.NotNull(restored);
        Assert.Equal("v3", restored.PlanVersion);
        Assert.Equal("fp-abc123", restored.CompileFingerprint);
        Assert.Contains("node-blur-1", restored.CacheHits);
        Assert.Single(restored.FusedNodeSegments);
        Assert.Equal(2, restored.NodeTimings.Count);
        Assert.Equal(4.5, restored.TotalWaitMs, 3);
        Assert.Equal(17.0, restored.TotalExecutionMs, 3);
        Assert.Equal(1, restored.PeakGpuSlots);
    }
}
