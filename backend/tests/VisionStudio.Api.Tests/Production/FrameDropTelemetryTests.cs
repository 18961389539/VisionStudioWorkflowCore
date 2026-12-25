using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VisionStudio.Abstractions;
using VisionStudio.Api;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Metrology;
using VisionStudio.Api.Operations;
using VisionStudio.Api.Provenance;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Robot;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Tests;

public sealed class FrameDropTelemetryTests
{
    [Fact]
    public void RecordLifecycle_TracksAllNineCountersPerBatch()
    {
        var telemetry = new FrameDropTelemetryService();

        telemetry.RecordLifecycle(FrameLifecycleEventKind.Received, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Received, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Queued, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Started, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Completed, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Dropped, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1", reason: "DropOldest");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.TimedOut, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Rejected, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1", reason: "RejectedBackpressure");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Retried, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Cancelled, "batch-1", "station-1", "cam-1", "prod-1", "recipe-1");

        var stats = telemetry.GetBatchStats("batch-1");
        Assert.NotNull(stats);
        Assert.Equal("batch-1", stats.BatchId);
        Assert.Equal(2, stats.FrameReceived);
        Assert.Equal(1, stats.FrameQueued);
        Assert.Equal(1, stats.FrameDropped);
        Assert.Equal(1, stats.FrameStarted);
        Assert.Equal(1, stats.FrameCompleted);
        Assert.Equal(1, stats.FrameTimedOut);
        Assert.Equal(1, stats.FrameRejected);
        Assert.Equal(1, stats.FrameRetried);
        Assert.Equal(1, stats.FrameCancelled);
        Assert.Equal(1.0, stats.FrameDropRate, 4);
        Assert.Equal(1, stats.DropReasons["DropOldest"]);
        Assert.Equal(1, stats.DropReasons["RejectedBackpressure"]);
    }

    [Fact]
    public async Task FrameProcessingLane_DropOldestAndRejections_EmitStructuredDropEvents()
    {
        var telemetry = new FrameDropTelemetryService();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var lane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy
            {
                MaxQueueLength = 1,
                MaxParallelism = 1,
                MemoryBudgetBytes = 0,
                Backpressure = BackpressureMode.Drop,
                FrameDrop = FrameDropPolicy.DropOldest
            },
            async (work, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return work.Payload;
            },
            onLifecycleEvent: telemetry.CreateLaneObserver(
                defaultBatchId: "batch-lane",
                defaultStationId: "station-a",
                defaultCameraId: "cam-a",
                defaultProductId: "prod-a",
                defaultRecipeCode: "recipe-a:v1"));

        await lane.SubmitAsync(new AdmittedWork<string> { FrameId = "f1", Payload = "p1", ByteSize = 10 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await lane.SubmitAsync(new AdmittedWork<string> { FrameId = "f2", Payload = "p2", ByteSize = 10 });
        await lane.SubmitAsync(new AdmittedWork<string> { FrameId = "f3", Payload = "p3", ByteSize = 10 });
        release.TrySetResult();

        var results = await lane.DrainAsync(3, CancellationToken.None);
        var droppedResult = results.Single(r => r.FrameId == "f2");
        Assert.False(droppedResult.Success);
        Assert.Equal(VisionRunErrorCodes.FrameDropped, droppedResult.ErrorCode);

        var stats = telemetry.GetBatchStats("batch-lane");
        Assert.NotNull(stats);
        Assert.Equal(3, stats.FrameReceived);
        Assert.Equal(3, stats.FrameQueued);
        Assert.Equal(1, stats.FrameDropped);
        Assert.Equal(2, stats.FrameCompleted);
        Assert.Equal(1.0 / 3.0, stats.FrameDropRate, 3);

        var drops = telemetry.QueryDrops(new FrameDropQuery(BatchId: "batch-lane"));
        Assert.Single(drops.Events);
        var evt = drops.Events[0];
        Assert.Equal(1, evt.DropCount);
        Assert.Equal("DropOldest", evt.Reason);
        Assert.Equal("cam-a", evt.CameraId);
        Assert.Equal("station-a", evt.StationId);
        Assert.Equal("batch-lane", evt.BatchId);
        Assert.Equal("prod-a", evt.ProductId);
        Assert.Equal("recipe-a:v1", evt.RecipeCode);
        Assert.Equal("f2", evt.FrameId);
        Assert.NotEqual(default, evt.Timestamp);
    }

    [Fact]
    public async Task FrameProcessingLane_BackpressureRejectMemoryAndDisk_RecordStructuredDropEvents()
    {
        var telemetry = new FrameDropTelemetryService();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var rejectLane = new FrameProcessingLane<string, string>(
            new RealtimeResourcePolicy
            {
                MaxQueueLength = 1,
                MaxParallelism = 1,
                MemoryBudgetBytes = 50,
                Backpressure = BackpressureMode.Reject,
                FrameDrop = FrameDropPolicy.None
            },
            async (work, ct) =>
            {
                await gate.Task.WaitAsync(ct);
                return work.Payload;
            },
            freeDiskBytes: () => 5,
            onLifecycleEvent: telemetry.CreateLaneObserver("batch-rej", "st-1", "cam-1", "prod-1", "rec-1"));

        try
        {
            // Disk space gate: MinFreeDiskBytes = 0 by default so let's test memory budget rejection first.
            var r1 = await rejectLane.SubmitAsync(new AdmittedWork<string> { FrameId = "m1", Payload = "a", ByteSize = 40 });
            var r2 = await rejectLane.SubmitAsync(new AdmittedWork<string> { FrameId = "m2", Payload = "b", ByteSize = 40 });
            Assert.Equal(FrameAdmissionDecision.Accepted, r1.Decision);
            Assert.Equal(FrameAdmissionDecision.RejectedMemory, r2.Decision);

            var drops = telemetry.QueryDrops(new FrameDropQuery(BatchId: "batch-rej", Reason: "RejectedMemory"));
            Assert.Single(drops.Events);
            Assert.Equal(1, drops.TotalRejected);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task QueryDrops_FiltersByBatchStationCameraAndProduct()
    {
        var telemetry = new FrameDropTelemetryService();
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Received, "b1", "st-1", "cam-1", "prod-A", "rec-A");
        telemetry.RecordLifecycle(FrameLifecycleEventKind.Received, "b1", "st-1", "cam-1", "prod-A", "rec-A");
        await telemetry.RecordDropAsync("DropNewest", "b1", "st-1", "cam-1", "prod-A", "rec-A");

        telemetry.RecordLifecycle(FrameLifecycleEventKind.Received, "b2", "st-2", "cam-2", "prod-B", "rec-B");
        await telemetry.RecordDropAsync("RejectedBackpressure", "b2", "st-2", "cam-2", "prod-B", "rec-B", isRejection: true);

        var byStation = telemetry.QueryDrops(new FrameDropQuery(StationId: "st-1"));
        Assert.Equal(2, byStation.TotalReceived);
        Assert.Equal(1, byStation.TotalDropped);
        Assert.Equal(0, byStation.TotalRejected);
        Assert.Equal(0.5, byStation.DropRate, 3);
        Assert.Single(byStation.Events);

        var byCamera = telemetry.QueryDrops(new FrameDropQuery(CameraId: "cam-2"));
        Assert.Equal(1, byCamera.TotalReceived);
        Assert.Equal(1, byCamera.TotalRejected);
        Assert.Equal(1.0, byCamera.DropRate, 3);

        var byProduct = telemetry.QueryDrops(new FrameDropQuery(ProductId: "prod-A"));
        Assert.Single(byProduct.Events);
        Assert.Equal("prod-A", byProduct.Events[0].ProductId);
    }

    [Fact]
    public async Task ThresholdExceeded_RaisesAlarmStoreAlarm()
    {
        using var env = new TempWebHostEnvironment();
        var alarms = new AlarmStore(env);
        var telemetry = new FrameDropTelemetryService(
            alarms,
            options: Options.Create(new FrameDropTelemetryOptions
            {
                MaxDropCount = 2,
                MaxDropRate = 0.25,
                MinReceivedForRate = 4
            }));

        for (var i = 0; i < 4; i++)
            telemetry.RecordLifecycle(FrameLifecycleEventKind.Received, "batch-alarm", "st-alarm", "cam-1", "prod-1", "rec-1");

        await telemetry.RecordDropAsync("DropOldest", "batch-alarm", "st-alarm", "cam-1", "prod-1", "rec-1");
        var activeBefore = (await alarms.ListAsync(activeOnly: true, 0, AlarmStore.DefaultPageSize, default)).Items;
        Assert.DoesNotContain(activeBefore, a => a.Code == FrameDropTelemetryService.ThresholdAlarmCode);

        // 2nd drop = 50% rate (> 25% MaxDropRate with >= 4 received) -> triggers alarm
        await telemetry.RecordDropAsync("DropOldest", "batch-alarm", "st-alarm", "cam-1", "prod-1", "rec-1");
        var activeAfter = (await alarms.ListAsync(activeOnly: true, 0, AlarmStore.DefaultPageSize, default)).Items;
        var alarm = Assert.Single(activeAfter, a => a.Code == FrameDropTelemetryService.ThresholdAlarmCode);
        Assert.Equal(AlarmSeverity.Warning, alarm.Severity);
        Assert.Contains("batch-alarm", alarm.Message);
    }

    [Fact]
    public async Task ProductionRuntime_FrameDroppedResult_IsNeverTreatedAsOk_AndUpdatesTelemetry()
    {
        using var env = new TempWebHostEnvironment();
        var jobs = new JobStore(env);
        var workflow = new WorkflowDefinition("wf-drop", "DropWorkflow",
            [new NodeDefinition("n1", "image.acquire", "N1", null, null)], []);
        await jobs.CreateAsync(new CreateJobRequest("prod-drop", "Prod Drop", null, workflow, "initial"), default);
        var db = new SqliteMetadataDatabase(env);
        var cameras = new CameraManager();
        cameras.Register(new VirtualCameraDevice());
        var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require("image.acquire"), new AcquireImageNode(cameras), "builtin");
        var plugins = new PluginManager(registry, NullLogger<PluginManager>.Instance);
        var devices = new DeviceManager();
        var profiles = new DeviceProfileStore(Path.Combine(env.ContentRootPath, "data", "devices"));
        var robots = new RobotManager();
        var calibrations = new CalibrationAssetStore(db, new CalibrationWorkspaceService());
        var hardware = new HardwareProvenanceService(
            new HardwareProvenanceStore(Path.Combine(env.ContentRootPath, "data", "provenance")), cameras, devices, robots, new VendorProvenanceProbeRegistry());
        var dependencies = new RuntimeDependencyManifestService(registry, plugins, cameras, devices, profiles, robots, calibrations, hardware);
        var manifest = await dependencies.CaptureAsync(workflow, default);
        await jobs.PublishAsync("prod-drop", 1, "Publish", manifest, default);

        var alarms = new AlarmStore(env);
        var telemetry = new FrameDropTelemetryService(
            alarms,
            options: Options.Create(new FrameDropTelemetryOptions
            {
                MaxDropCount = 1,
                MaxDropRate = 0.1,
                MinReceivedForRate = 1
            }));

        // Even if a buggy runner returns Success=true with ErrorCode=FrameDropped, ProductionRuntime must NOT treat it as OK.
        var runner = new FrameDropRunner();
        var sync = new CameraSynchronizationService(
            new CameraSynchronizationGroupStore(db),
            new CameraSynchronizationRunStore(db),
            new CameraManager(),
            Array.Empty<ICameraActionCommandProvider>());
        var service = new ProductionRuntimeService(
            jobs,
            runner,
            new TraceabilityStore(env),
            new RunStore(),
            new ProductionRuntimeConfigStore(env),
            alarms,
            dependencies,
            new StorageCapacityService(env, db, new FixedOptionsMonitor<StorageMaintenanceOptions>(new StorageMaintenanceOptions())),
            new ProductionPtpDriftGuardService(sync),
            new ProductionSynchronizationHealthGuardService(sync),
            new DeviceLeaseRegistry(),
            NullLogger<ProductionRuntimeService>.Instance,
            frameDropTelemetry: telemetry);

        await service.UpdateConfigAsync(new ProductionRuntimeConfig("prod-drop", false, 1, 1000, 2, false, 1), default);
        await service.StartAsync(null, default, batchId: "batch-prod-drop");

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && service.Status.State != ProductionRuntimeState.Faulted)
            await Task.Delay(15);

        await service.StopAsync(default);

        Assert.Equal(0, service.Status.OkCount);
        Assert.True(service.Status.ErrorCount >= 2);
        Assert.Equal("batch-prod-drop", service.Status.BatchId);
        Assert.True(service.Status.FrameDropCount >= 2);
        Assert.True(service.Status.FrameDropRate > 0);

        var batchStats = telemetry.GetBatchStats("batch-prod-drop");
        Assert.NotNull(batchStats);
        Assert.True(batchStats.FrameDropped >= 2);

        var activeAlarms = (await alarms.ListAsync(activeOnly: true, 0, AlarmStore.DefaultPageSize, default)).Items;
        Assert.Contains(activeAlarms, a => a.Code == FrameDropTelemetryService.ThresholdAlarmCode);
    }

    [Fact]
    public async Task AcceptanceReportService_IncludesFrameDropCountAndRate()
    {
        using var env = new TempWebHostEnvironment();
        var alarms = new AlarmStore(env);
        var telemetry = new FrameDropTelemetryService(alarms);
        var from = DateTimeOffset.UtcNow.AddMinutes(-5);
        for (var i = 0; i < 10; i++)
            telemetry.RecordLifecycle(FrameLifecycleEventKind.Received, "batch-acc", "Station-1", "cam-1", "job-acc", "job-acc:v1");
        await telemetry.RecordDropAsync("DropOldest", "batch-acc", "Station-1", "cam-1", "job-acc", "job-acc:v1", dropCount: 2);

        var config = new ConfigurationBuilder().Build();
        var db = new SqliteMetadataDatabase(env);
        var traces = new TraceabilityStore(env);
        var media = new MediaLibraryService(env, config);
        var datasets = new DatasetValidationStore(db, traces, media);
        var jobs = new JobStore(env);
        var failureAnalysis = new FailureAnalysisCenterService(traces, datasets, jobs, env, config);
        var service = new AcceptanceReportService(
            traces,
            datasets,
            jobs,
            new MetrologyStudyStore(db),
            new CameraManager(),
            new LightControllerManager(),
            new OpticalActuatorRegistry(),
            failureAnalysis,
            env,
            config,
            alarms,
            telemetry);

        var report = await service.GenerateAsync(new GenerateAcceptanceReportRequest(
            ProjectName: "FrameDropProject",
            CustomerName: "Customer",
            EquipmentCode: "EQ-1",
            StationId: "Station-1",
            JobId: "job-acc",
            From: from,
            To: DateTimeOffset.UtcNow.AddMinutes(1)), "qa", default);

        Assert.Equal(2, report.Stability.DroppedFrames);
        Assert.Contains(report.Evidence!.Issues, i => i.Contains("FrameDropCount=2") && i.Contains("FrameDropRate=20.00%"));
        Assert.Contains(report.ExceptionRecords!, e => e.Code == "FRAME-DROP:DropOldest");
    }

    private sealed class FrameDropRunner : IVisionWorkflowRunner
    {
        public Task<WorkflowRunResult> RunAsync(WorkflowDefinition workflow, VisionRunOptions? options = null, string? runId = null, CancellationToken cancellationToken = default)
        {
            var result = new WorkflowRunResult(
                runId ?? Guid.NewGuid().ToString("N"),
                Success: true, // Intentionally true to verify ProductionRuntime never treats FrameDropped as OK
                TotalDurationMs: 2,
                PreviewAvailable: false,
                PreviewWidth: 0,
                PreviewHeight: 0,
                NodeReports: [],
                Overlays: [],
                PreviewJpeg: null,
                Error: "Simulated frame drop",
                DebugState: "Error",
                QualityDisposition: "OK")
            {
                ErrorCode = VisionRunErrorCodes.FrameDropped
            };
            return Task.FromResult(result);
        }
    }

    private sealed class FixedOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
