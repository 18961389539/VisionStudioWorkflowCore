using System.IO.Compression;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VisionStudio.Api;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Tests.Storage;

public sealed class StorageGovernanceAndArchiveTests
{
    [Fact]
    public void CapacityForecaster_ComputesBurnRateAndTriggersEarlyWarning()
    {
        var forecaster = new StorageCapacityForecaster();
        var t0 = DateTimeOffset.UtcNow.AddHours(-2);
        var t1 = DateTimeOffset.UtcNow;

        // 2 GiB consumed in 2 hours => 1 GiB/h burn rate
        forecaster.RecordSample(t0, availableFreeBytes: 10L * 1024 * 1024 * 1024, trackedUsedBytes: 1L * 1024 * 1024 * 1024, TimeSpan.FromHours(24));
        forecaster.RecordSample(t1, availableFreeBytes: 8L * 1024 * 1024 * 1024, trackedUsedBytes: 3L * 1024 * 1024 * 1024, TimeSpan.FromHours(24));

        var forecast = forecaster.ComputeForecast(
            availableFreeBytes: 8L * 1024 * 1024 * 1024,
            warningFreeBytes: 2L * 1024 * 1024 * 1024,
            criticalFreeBytes: 512L * 1024 * 1024,
            forecastWarningHours: 12,
            now: t1);

        Assert.True(forecast.BurnRateBytesPerHour > 0);
        Assert.NotNull(forecast.EstimatedHoursToWarning);
        Assert.True(forecast.EstimatedHoursToWarning <= 6.1);
        Assert.True(forecast.EarlyWarningActive);
    }

    [Fact]
    public void HierarchicalRetentionPolicy_PrecedenceIsProductOverStationOverJobOverGlobal()
    {
        var options = new TraceRetentionOptions
        {
            OkArtifactRetentionDays = 7,
            NgArtifactRetentionDays = 90,
            JobRules =
            {
                ["job-1"] = new RetentionPolicyRule { OkArtifactRetentionDays = 14, RawArtifactRetentionDays = 3 }
            },
            StationRules =
            {
                ["station-a"] = new RetentionPolicyRule { OkArtifactRetentionDays = 21 }
            },
            ProductRules =
            {
                ["prod-x"] = new RetentionPolicyRule { OkArtifactRetentionDays = 30, NgArtifactRetentionDays = 180 }
            }
        };

        Assert.Equal(7, options.Resolve("other", "other", "other").OkArtifactRetentionDays);
        Assert.Equal(14, options.Resolve("job-1", "other", "other").OkArtifactRetentionDays);
        Assert.Equal(3, options.Resolve("job-1", "station-a", "other").RawArtifactRetentionDays);
        Assert.Equal(21, options.Resolve("job-1", "station-a", "other").OkArtifactRetentionDays);
        var prodEffective = options.Resolve("job-1", "station-a", "prod-x");
        Assert.Equal(30, prodEffective.OkArtifactRetentionDays);
        Assert.Equal(180, prodEffective.NgArtifactRetentionDays);
        Assert.Equal("Product:prod-x", prodEffective.MatchedScope);
    }

    [Fact]
    public async Task TieringAndArchive_MovesTiersTransparentlyAndExportsValidArchive()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        var dbFactory = new VisionStudioDbFactory(db);

        var tieringOpts = new FixedOptionsMonitor<StorageTieringOptions>(new StorageTieringOptions
        {
            Enabled = true,
            HotToWarmOkHours = 1,
            PreserveNgAndErrorInHotDays = 7,
            WarmToColdDays = 1
        });
        var objectStore = new LocalFilesystemArtifactObjectStore(db, tieringOpts);
        var tiering = new ArtifactTieringService(dbFactory, objectStore, tieringOpts);
        var retention = new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions { OkPreviewSampleEvery = 1 });
        var capacity = new StorageCapacityService(env, db, new FixedOptionsMonitor<StorageMaintenanceOptions>(new StorageMaintenanceOptions()));
        var traces = new TraceabilityStore(dbFactory, env, retention, capacity, null, tiering, new NoOpExternalTraceSink(new FixedOptionsMonitor<ExternalStorageOptions>(new ExternalStorageOptions())));

        var oldStartedAt = DateTimeOffset.UtcNow.AddHours(-5);
        var wf = new WorkflowDefinition("wf-tier", "Tier WF", [], []);
        var result = new WorkflowRunResult(
            "run-tier-1",
            Success: true,
            TotalDurationMs: 12.0,
            PreviewAvailable: true,
            PreviewWidth: 64,
            PreviewHeight: 64,
            NodeReports: [],
            Overlays: [],
            PreviewJpeg: [0xFF, 0xD8, 0xFF, 0xD9],
            QualityDisposition: "OK")
        {
            StartedAt = oldStartedAt
        };
        await traces.RecordAsync(result, wf, new RunTraceContext("ProductionRuntime", "job-t", 1, StationId: "st-1", ProductCode: "p-1"), CancellationToken.None);

        // Initially in Hot
        Assert.NotNull(traces.FindPreviewPath("run-tier-1"));

        var migrated = await tiering.MigrateAsync(CancellationToken.None);
        Assert.Equal(1, migrated.MovedToWarm);

        // Still transparently readable after moving to Warm
        var warmPath = traces.FindPreviewPath("run-tier-1");
        Assert.NotNull(warmPath);
        Assert.Contains("artifacts-warm", warmPath, StringComparison.OrdinalIgnoreCase);

        // Export & Archive
        var archiveService = new TraceArchiveService(dbFactory, traces, tiering, new NoOpExternalTraceSink(new FixedOptionsMonitor<ExternalStorageOptions>(new ExternalStorageOptions())));
        var descriptor = await archiveService.ExportOrArchiveAsync(new TraceExportRequest(
            Filter: new TraceQuery(StationId: "st-1"),
            IncludeArtifacts: true,
            MarkAsArchived: true,
            PurgeLocalArtifactsAfterArchive: false), CancellationToken.None);

        Assert.Equal(1, descriptor.TraceCount);
        Assert.True(descriptor.ArchiveBytes > 0);
        var archivePath = archiveService.FindArchivePath(descriptor.ArchiveId);
        Assert.NotNull(archivePath);

        using var zip = ZipFile.OpenRead(archivePath!);
        Assert.NotNull(zip.GetEntry("traces.jsonl"));
        Assert.NotNull(zip.GetEntry("traces.csv"));
        Assert.NotNull(zip.GetEntry("manifest.json"));

        var updated = await traces.GetAsync("run-tier-1", CancellationToken.None);
        Assert.Equal("Cold", updated!.StorageTier);
        Assert.NotNull(updated.ArchivedAt);
    }

    [Fact]
    public async Task BackpressurePolicy_TieredDegradeDropsOkArtifactsAndAllowsNg()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();

        var drive = new DriveInfo(Path.GetPathRoot(db.DataRoot)!);
        // Force Warning level by setting WarningFreeBytes > current free space, CriticalFreeBytes < current free space
        var opts = new StorageMaintenanceOptions
        {
            WarningFreeBytes = drive.AvailableFreeSpace + 1024L * 1024 * 1024,
            CriticalFreeBytes = 1024L * 1024,
            BackpressurePolicy = StorageBackpressurePolicy.TieredDegrade
        };
        var monitor = new FixedOptionsMonitor<StorageMaintenanceOptions>(opts);
        var capacity = new StorageCapacityService(env, db, monitor);
        var status = await capacity.RefreshAsync();

        Assert.Equal(StorageCapacityLevel.Warning, status.Level);
        Assert.Equal(StorageBackpressureDecision.DropNonCriticalArtifacts, capacity.EvaluateBackpressure(isCriticalArtifact: false));
        Assert.Equal(StorageBackpressureDecision.Allow, capacity.EvaluateBackpressure(isCriticalArtifact: true));
        Assert.False(capacity.CanPersistArtifact(1024, isCriticalArtifact: false));
        Assert.True(capacity.CanPersistArtifact(1024, isCriticalArtifact: true));
    }

    [Fact]
    public async Task RestoreDrill_VerifiesBackupInIsolatedSandboxWithoutTouchingLiveData()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        var dbFactory = new VisionStudioDbFactory(db);
        var retention = new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions { OkPreviewSampleEvery = 1 });
        var capacity = new StorageCapacityService(env, db, new FixedOptionsMonitor<StorageMaintenanceOptions>(new StorageMaintenanceOptions()));
        var traces = new TraceabilityStore(dbFactory, env, retention, capacity);

        var wf = new WorkflowDefinition("wf-drill", "Drill WF", [], []);
        var result = new WorkflowRunResult("run-drill-1", true, 5.0, true, 32, 32, [], [], [0xFF, 0xD8, 0xFF, 0xD9], "OK");
        await traces.RecordAsync(result, wf, new RunTraceContext("ProductionRuntime", "job-d", 1, StationId: "st-d"), CancellationToken.None);

        var maintenance = new StorageMaintenanceCoordinator(
            Path.Combine(db.DataRoot, ".storage-maintenance", "failure-lock.json"),
            NullLogger<StorageMaintenanceCoordinator>.Instance);
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var jobs = new JobStore(env);
        var alarms = new AlarmStore(dbFactory, env, NullLogger<AlarmStore>.Instance);
        var cameras = new VisionStudio.Engine.Camera.CameraManager();
        var devices = new VisionStudio.Engine.Device.DeviceManager();
        var robots = new VisionStudio.Engine.Robot.RobotManager();
        var registry = new VisionNodeRegistry();
        var pluginManager = new PluginManager(registry, NullLogger<PluginManager>.Instance);
        var hardware = new VisionStudio.Api.Provenance.HardwareProvenanceService(
            new VisionStudio.Api.Provenance.HardwareProvenanceStore(Path.Combine(db.DataRoot, "provenance")),
            cameras, devices, robots, new VisionStudio.Api.Provenance.VendorProvenanceProbeRegistry());
        var deps = new RuntimeDependencyManifestService(
            registry, pluginManager, cameras, devices,
            new VisionStudio.Engine.Device.DeviceProfileStore(Path.Combine(db.DataRoot, "devices")),
            robots,
            new CalibrationAssetStore(db, new CalibrationWorkspaceService()),
            hardware);
        var sync = new CameraSynchronizationService(
            new CameraSynchronizationGroupStore(db),
            new CameraSynchronizationRunStore(db),
            cameras, []);
        var safety = new DeviceActionSafetyStore(env, config, NullLogger<DeviceActionSafetyStore>.Instance);
        var intents = new ManualActionIntentStore(env, config, NullLogger<ManualActionIntentStore>.Instance);
        var production = new ProductionRuntimeService(
            jobs,
            new StubWorkflowRunner(),
            traces,
            new RunStore(),
            new ProductionRuntimeConfigStore(env, config),
            alarms,
            deps,
            capacity,
            new ProductionPtpDriftGuardService(sync),
            new ProductionSynchronizationHealthGuardService(sync),
            new DeviceLeaseRegistry(),
            NullLogger<ProductionRuntimeService>.Instance,
            safetyStore: safety);

        var backupService = new StorageBackupService(
            db, capacity, maintenance, production, env, config,
            Microsoft.Extensions.Options.Options.Create(new StorageMaintenanceOptions()),
            safety, intents);

        var backup = await backupService.CreateAsync(includeArtifacts: true, CancellationToken.None);
        var report = await backupService.RunRestoreDrillAsync(backup.BackupId, CancellationToken.None);

        Assert.True(report.Passed, string.Join("; ", report.Errors));
        Assert.Equal("ok", report.SqliteIntegrityResult, ignoreCase: true);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, report.VerifiedSchemaVersion);
        Assert.True(report.SampleTracesRead >= 1);
        Assert.True(report.ArtifactsVerified >= 1);
        Assert.False(maintenance.IsFailureLocked);
    }

    [Fact]
    public async Task IntegrityHashes_VerifyRunAndArchiveAndDetectTampering()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        var dbFactory = new VisionStudioDbFactory(db);

        var tieringOpts = new FixedOptionsMonitor<StorageTieringOptions>(new StorageTieringOptions { Enabled = true });
        var objectStore = new LocalFilesystemArtifactObjectStore(db, tieringOpts);
        var tiering = new ArtifactTieringService(dbFactory, objectStore, tieringOpts);
        var retention = new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions { OkPreviewSampleEvery = 1, OkReplaySampleEvery = 1 });
        var capacity = new StorageCapacityService(env, db, new FixedOptionsMonitor<StorageMaintenanceOptions>(new StorageMaintenanceOptions()));
        var traces = new TraceabilityStore(dbFactory, env, retention, capacity, maintenance: null, tiering: tiering);
        var integrity = new TraceIntegrityService(dbFactory, tiering, objectStore);
        var archiveService = new TraceArchiveService(dbFactory, traces, tiering, new NoOpExternalTraceSink(new FixedOptionsMonitor<ExternalStorageOptions>(new ExternalStorageOptions())));

        var wf = new WorkflowDefinition("wf-int", "Integrity WF", [], []);
        var previewBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0xFF, 0xD9 };
        var replayBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var result = new WorkflowRunResult("run-int-1", true, 12.5, true, 64, 64, [], [], previewBytes, null, QualityDisposition: "NG")
        {
            ReplayInput = new ReplayInputArtifact(replayBytes, "node-1", 64, 64)
        };
        var recorded = await traces.RecordAsync(result, wf, new RunTraceContext("ProductionRuntime", "job-int", 1, StationId: "ST-1", ProductCode: "SN-999"), CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(recorded.PreviewSha256));
        Assert.False(string.IsNullOrWhiteSpace(recorded.ReplaySha256));
        Assert.False(string.IsNullOrWhiteSpace(recorded.RecordSha256));

        var runReport = await integrity.VerifyRunAsync("run-int-1");
        Assert.True(runReport.IsValid);
        Assert.True(runReport.RecordHashValid);
        Assert.True(runReport.PreviewValid);
        Assert.True(runReport.ReplayValid);

        // Export & verify archive
        var desc = await archiveService.ExportOrArchiveAsync(new TraceExportRequest(ExportMode: "NgOnly", Redact: true));
        Assert.True(desc.Redacted);
        Assert.Equal("NgOnly", desc.ExportMode);
        var archiveVerify = await archiveService.VerifyArchiveAsync(desc.ArchiveId);
        Assert.True(archiveVerify.IsValid);
        Assert.True(archiveVerify.VerifiedEntries >= 3);

        // Verify redaction inside traces.jsonl
        var archivePath = archiveService.FindArchivePath(desc.ArchiveId)!;
        using (var zip = ZipFile.OpenRead(archivePath))
        {
            Assert.NotNull(zip.GetEntry("ng-summary.json"));
            using var sr = new StreamReader(zip.GetEntry("traces.jsonl")!.Open());
            var jsonl = await sr.ReadToEndAsync();
            Assert.DoesNotContain("SN-999", jsonl, StringComparison.Ordinal);
            Assert.Contains("[REDACTED-PRODUCT]", jsonl, StringComparison.Ordinal);
        }

        // Tamper with preview file on disk -> integrity check must detect hash mismatch
        var previewPath = traces.FindPreviewPath("run-int-1")!;
        await File.WriteAllBytesAsync(previewPath, [0x00, 0x01, 0x02]);
        var tamperedReport = await integrity.VerifyRunAsync("run-int-1");
        Assert.False(tamperedReport.IsValid);
        Assert.False(tamperedReport.PreviewValid);
        Assert.Contains(tamperedReport.Issues, i => i.Code == "PREVIEW_HASH_MISMATCH" || i.Code == "PREVIEW_SIZE_MISMATCH");
    }

    [Fact]
    public async Task SingleRunExport_DebugPackage_And_DeletionAudit_WorkEndToEnd()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        var dbFactory = new VisionStudioDbFactory(db);

        var tieringOpts = new FixedOptionsMonitor<StorageTieringOptions>(new StorageTieringOptions { Enabled = true });
        var objectStore = new LocalFilesystemArtifactObjectStore(db, tieringOpts);
        var tiering = new ArtifactTieringService(dbFactory, objectStore, tieringOpts);
        var retention = new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions { MetadataRetentionDays = 1, OkPreviewSampleEvery = 1 });
        var capacity = new StorageCapacityService(env, db, new FixedOptionsMonitor<StorageMaintenanceOptions>(new StorageMaintenanceOptions()));
        var traces = new TraceabilityStore(dbFactory, env, retention, capacity, maintenance: null, tiering: tiering);
        var observability = new RunObservabilityService(dbFactory, traces);
        var analysis = new TraceAnalysisService(dbFactory, traces, observability);
        var debugPkg = new TraceDebugPackageService(dbFactory, traces, analysis, tiering);
        var archiveService = new TraceArchiveService(dbFactory, traces, tiering, new NoOpExternalTraceSink(new FixedOptionsMonitor<ExternalStorageOptions>(new ExternalStorageOptions())));

        var wf = new WorkflowDefinition("wf-exp", "Export WF", [], []);
        var oldTime = DateTimeOffset.UtcNow.AddDays(-5);
        var result = new WorkflowRunResult("run-exp-1", true, 9.0, true, 32, 32, [], [], [0xFF, 0xD8, 0xFF, 0xD9], "OK")
        {
            StartedAt = oldTime
        };
        await traces.RecordAsync(result, wf, new RunTraceContext("ProductionRuntime", StationId: "ST-A", ProductCode: "PROD-1"), CancellationToken.None);

        var singleDesc = await archiveService.ExportSingleRunAsync("run-exp-1", new TraceSingleRunExportRequest(IncludeArtifacts: true, Redact: true));
        Assert.Equal(1, singleDesc.TraceCount);
        Assert.True((await archiveService.VerifyArchiveAsync(singleDesc.ArchiveId)).IsValid);

        var (pkgBytes, fileName) = await debugPkg.CreateAsync("run-exp-1", new TraceDebugPackageRequest(Redact: true));
        Assert.Contains("run-exp-1-redacted", fileName, StringComparison.Ordinal);
        using (var ms = new MemoryStream(pkgBytes))
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            Assert.NotNull(zip.GetEntry("trace.json"));
            Assert.NotNull(zip.GetEntry("node-reports.json"));
            Assert.NotNull(zip.GetEntry("replay-manifest.json"));
        }

        // Cleanup expired metadata -> should write deletion audit
        var changed = await traces.CleanupAsync(CancellationToken.None);
        Assert.True(changed >= 1);
        var status = await traces.StorageStatusAsync(CancellationToken.None);
        Assert.NotNull(status.TierBreakdown);
        Assert.True(status.TierBreakdown!.DeletedCount >= 1);
    }

    private sealed class StubWorkflowRunner : IVisionWorkflowRunner
    {
        public Task<WorkflowRunResult> RunAsync(WorkflowDefinition workflow, VisionRunOptions? options = null, string? runId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new WorkflowRunResult(runId ?? "stub", true, 1.0, false, 0, 0, [], [], null, null, "OK"));
    }
}
