using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using VisionStudio.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Metrology;
using VisionStudio.Api.Operations;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Tests.AI;

public sealed class DeliveryAndAcceptanceAiTests
{
    private static ClaimsPrincipal CreateEngineerPrincipal(string name = "release-eng") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    private static RuntimeDependencyManifest CreateManifest(WorkflowDefinition workflow) =>
        new(
            SchemaVersion: 1,
            ManifestHash: WorkflowFingerprint.Compute(workflow),
            CapturedAt: DateTimeOffset.UtcNow,
            Engine: new EngineRuntimeDependency("VisionStudio.Engine", "1.0.0", "1.0.0", "sha-engine"),
            Plugins: [],
            Cameras: [],
            Devices: [],
            Robots: [],
            Calibrations: []);

    private static (
        AcceptanceReportService AcceptanceService,
        PluginBenchmarkStore BenchmarkStore,
        JobStore Jobs,
        DatasetValidationStore Datasets,
        TraceabilityStore Traces,
        SqliteMetadataDatabase Database) CreateAcceptanceStack(TempWebHostEnvironment env)
    {
        var config = new ConfigurationBuilder().Build();
        var database = new SqliteMetadataDatabase(env);
        var dbFactory = new VisionStudioDbFactory(database);
        var traces = new TraceabilityStore(
            dbFactory,
            env,
            new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions()));
        var media = new MediaLibraryService(env, config);
        var datasets = new DatasetValidationStore(database, traces, media);
        var jobs = new JobStore(database);
        var metrology = new MetrologyStudyStore(database);
        var cameras = new CameraManager();
        var lights = new LightControllerManager();
        var actuators = new OpticalActuatorRegistry();
        var failureAnalysis = new FailureAnalysisCenterService(traces, datasets, jobs, env, config);
        var acceptanceService = new AcceptanceReportService(
            traces,
            datasets,
            jobs,
            metrology,
            cameras,
            lights,
            actuators,
            failureAnalysis,
            env,
            config);
        var benchmarkStore = new PluginBenchmarkStore(dbFactory);
        return (acceptanceService, benchmarkStore, jobs, datasets, traces, database);
    }

    [Fact]
    public async Task DeliveryRisk_Evaluate_DetectsVersionDriftLatencyBottleneckAndUnvalidatedDelivery_WithoutAutoPublishing()
    {
        using var env = new TempWebHostEnvironment();
        try
        {
            var database = new SqliteMetadataDatabase(env);
            await database.EnsureInitializedAsync();

            var jobs = new JobStore(database);
            var nodeStats = new NodeDurationStatistics();
            var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
            var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-delivery-audit.json"));
            var service = new DeliveryRiskAiService(jobs, nodeStats, providers, auditStore);

            var wfV1 = new WorkflowDefinition("wf-v1", "Workflow V1", [], []);
            var wfV2 = new WorkflowDefinition(
                "wf-v2",
                "Workflow V2",
                [new NodeDefinition("n1", "vision.ocr", "OCR", null, new())],
                []);
            var hashV1 = WorkflowFingerprint.Compute(wfV1);
            var hashV2 = WorkflowFingerprint.Compute(wfV2);

            await jobs.ReceiveDeliveryAsync(new StationRecipeDelivery(
                StationId: "Station-A",
                JobId: "job-prod-1",
                JobName: "Prod Job",
                SourceVersion: 1,
                WorkflowHash: hashV1,
                RequiresValidation: false,
                Workflow: wfV1), default);

            await jobs.ReceiveDeliveryAsync(new StationRecipeDelivery(
                StationId: "Station-B",
                JobId: "job-prod-1",
                JobName: "Prod Job",
                SourceVersion: 2,
                WorkflowHash: hashV2,
                RequiresValidation: true,
                Workflow: wfV2), default);

            for (var i = 0; i < 25; i++)
            {
                nodeStats.Record("vision.ocr", elapsedMs: 620.0, configuredTimeoutMs: 500, timedOut: i == 0);
            }

            var result = await service.EvaluateAsync(
                new DeliveryRiskEvaluateRequest(JobId: "job-prod-1", UseAiNarrative: false),
                CreateEngineerPrincipal("alice"));

            Assert.Equal("High", result.RiskLevel);
            Assert.Equal(2, result.TotalDeliveriesEvaluated);
            Assert.Equal(2, result.StationCount);
            Assert.True(result.HasVersionDrift);
            Assert.Equal(2, result.PendingConfirmationCount);
            Assert.Equal(1, result.UnvalidatedDeliveryCount);
            Assert.True(result.HighLatencyNodeCount >= 1);
            Assert.True(result.TimeoutRiskNodeCount >= 1);
            Assert.Contains(result.Factors, f => f.Category == "VersionDrift");
            Assert.Contains(result.Factors, f => f.Category == "UnvalidatedDelivery");
            Assert.Contains(result.Factors, f => f.Category == "NodeLatencyBottleneck");
            Assert.Contains(result.Factors, f => f.Category == "NodeTimeout");
            Assert.NotEmpty(result.PrePublishChecklist);
            Assert.Equal("local-rules", result.ProviderId);

            // 绝不自动发布配方
            var jobDescriptor = await jobs.GetAsync("job-prod-1", default);
            Assert.NotNull(jobDescriptor);
            Assert.Null(jobDescriptor.PublishedVersion);

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("recipe-delivery-risk-evaluate", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.NotEmpty(trace.ToolCalls);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task DeliveryRisk_Evaluate_ReturnsLowRisk_WhenAlignedPublishedAndFast()
    {
        using var env = new TempWebHostEnvironment();
        try
        {
            var database = new SqliteMetadataDatabase(env);
            await database.EnsureInitializedAsync();

            var jobs = new JobStore(database);
            var nodeStats = new NodeDurationStatistics();
            var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
            var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-delivery-low-audit.json"));
            var service = new DeliveryRiskAiService(jobs, nodeStats, providers, auditStore);

            var wf = new WorkflowDefinition("wf-clean", "Clean Workflow", [], []);
            var hash = WorkflowFingerprint.Compute(wf);
            await jobs.ReceiveDeliveryAsync(new StationRecipeDelivery(
                StationId: "Station-1",
                JobId: "job-clean-1",
                JobName: "Clean Job",
                SourceVersion: 1,
                WorkflowHash: hash,
                RequiresValidation: false,
                Workflow: wf), default);

            await jobs.PublishAsync("job-clean-1", 1, "Manual publish", CreateManifest(wf), default);

            for (var i = 0; i < 20; i++)
            {
                nodeStats.Record("vision.roi", elapsedMs: 18.0, configuredTimeoutMs: 200, timedOut: false);
            }

            var result = await service.EvaluateAsync(
                new DeliveryRiskEvaluateRequest(JobId: "job-clean-1", StationId: "Station-1", UseAiNarrative: false),
                CreateEngineerPrincipal("bob"));

            Assert.Equal("Low", result.RiskLevel);
            Assert.False(result.HasVersionDrift);
            Assert.Equal(0, result.PendingConfirmationCount);
            Assert.Equal(0, result.UnvalidatedDeliveryCount);
            Assert.Equal(0, result.HighLatencyNodeCount);
            Assert.Equal(0, result.TimeoutRiskNodeCount);
            Assert.Empty(result.Factors);

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("recipe-delivery-risk-evaluate", trace.Purpose);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task AcceptanceBenchmark_SummarizeAcceptance_GeneratesAndReadsReport_AndWritesAudit()
    {
        using var env = new TempWebHostEnvironment();
        try
        {
            var (acceptanceService, benchmarkStore, jobs, datasets, traces, db) = CreateAcceptanceStack(env);
            await db.EnsureInitializedAsync();

            var suffix = Guid.NewGuid().ToString("N")[..8];
            var jobId = $"ai-acc-job-{suffix}";
            var stationId = $"Station-AI-{suffix}";
            var workflow = new WorkflowDefinition($"ai-acc-wf-{suffix}", "AI Acceptance Workflow", [], []);

            await jobs.CreateAsync(new CreateJobRequest(jobId, "AI Acceptance Job", null, workflow, "v1"), default);
            await jobs.PublishAsync(jobId, 1, "Publish", CreateManifest(workflow), default);

            var dataset = await datasets.CreateDatasetAsync(new CreateValidationDatasetRequest($"AI Acc Dataset {suffix}"), default);
            var items = new (string ItemId, string Expected)[]
            {
                ("ok-1", "OK"),
                ("ng-1", "NG")
            };
            await using (var conn = await db.OpenConnectionAsync())
            {
                var now = DateTimeOffset.UtcNow.ToString("O");
                var order = 0;
                foreach (var item in items)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
INSERT INTO validation_dataset_items
(dataset_id, item_id, source_kind, source_ref, expected_disposition, note, sort_order, added_at, defect_annotations_json)
VALUES($dataset, $item, 'MEDIA', $ref, $expected, NULL, $order, $added, '[]');
""";
                    cmd.Parameters.AddWithValue("$dataset", dataset.Dataset.Id);
                    cmd.Parameters.AddWithValue("$item", item.ItemId);
                    cmd.Parameters.AddWithValue("$ref", $"{suffix}/{item.ItemId}.png");
                    cmd.Parameters.AddWithValue("$expected", item.Expected);
                    cmd.Parameters.AddWithValue("$order", order++);
                    cmd.Parameters.AddWithValue("$added", now);
                    await cmd.ExecuteNonQueryAsync();
                }
            }

            var run = await datasets.CreateRunAsync(dataset.Dataset.Id, "ai-acc-src", workflow, items.Length, default);
            foreach (var item in items)
            {
                var cls = item.Expected == "OK" ? "TRUE_OK" : "TRUE_NG";
                await datasets.AddResultAsync(new ValidationResultRecord(
                    run.RunId, item.ItemId, "MEDIA", $"{suffix}/{item.ItemId}.png",
                    item.Expected, item.Expected, cls, null, true, 90, [], null, DateTimeOffset.UtcNow), default);
            }
            await datasets.CompleteRunAsync(run.RunId, "Completed", null, default);

            var from = DateTimeOffset.UtcNow.AddHours(-1);
            var to = DateTimeOffset.UtcNow.AddMinutes(5);
            var wfHash = WorkflowFingerprint.Compute(workflow);
            for (var i = 0; i < 2; i++)
            {
                var traceResult = new WorkflowRunResult(
                    RunId: $"ai-acc-trace-{suffix}-{i}",
                    Success: true,
                    TotalDurationMs: 120.0,
                    PreviewAvailable: false,
                    PreviewWidth: 0,
                    PreviewHeight: 0,
                    NodeReports: [],
                    Overlays: [],
                    PreviewJpeg: null,
                    QualityDisposition: "OK")
                {
                    StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5 + i)
                };
                await traces.RecordAsync(
                    traceResult,
                    workflow,
                    new RunTraceContext(
                        Source: $"ProductionRuntime:{stationId}",
                        JobId: jobId,
                        JobVersion: 1,
                        WorkflowHash: wfHash,
                        StationId: stationId),
                    default);
            }

            var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
            var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-acc-audit.json"));
            var sut = new AcceptanceBenchmarkAiService(acceptanceService, benchmarkStore, providers, auditStore);

            var passSummary = await sut.SummarizeAcceptanceAsync(
                new AcceptanceSummaryAiRequest(
                    GenerateRequest: new GenerateAcceptanceReportRequest(
                        ProjectName: "AI FAT Project",
                        CustomerName: "ACME Fab",
                        EquipmentCode: $"EQ-{suffix}",
                        StationId: stationId,
                        JobId: jobId,
                        DatasetId: dataset.Dataset.Id,
                        ValidationRunId: run.RunId,
                        TargetTaktMs: 500,
                        RecipeVersion: 1,
                        From: from,
                        To: to,
                        ReportType: "FAT")),
                CreateEngineerPrincipal("carol"));

            Assert.Equal("FAT", passSummary.ReportType);
            Assert.Contains(passSummary.Conclusion, new[] { "PASS", "CONDITIONAL_PASS" });
            Assert.Equal(100.0, passSummary.PassRatePercent);
            Assert.True(passSummary.MeetsTakt);
            Assert.Empty(passSummary.Blockers);
            Assert.Contains("FAT", passSummary.CustomerSummary);

            var passTrace = await auditStore.GetAsync(passSummary.AuditTraceId);
            Assert.NotNull(passTrace);
            Assert.Equal("acceptance-report-summarize", passTrace.Purpose);
            Assert.Equal("carol", passTrace.Actor);

            // 读取已生成的 FAIL 报告（缺少 JobId 绑定），验证阻断项与遗留风险提取
            var failedReport = await acceptanceService.GenerateAsync(
                new GenerateAcceptanceReportRequest(
                    ProjectName: "AI SAT Project",
                    CustomerName: "ACME Fab",
                    EquipmentCode: $"EQ-SAT-{suffix}",
                    StationId: $"Missing-{suffix}",
                    ReportType: "SAT"),
                "carol");

            var failSummary = await sut.SummarizeAcceptanceAsync(
                new AcceptanceSummaryAiRequest(ReportId: failedReport.Project.ReportId),
                CreateEngineerPrincipal("carol"));

            Assert.Equal("SAT", failSummary.ReportType);
            Assert.Equal("FAIL", failSummary.Conclusion);
            Assert.NotEmpty(failSummary.Blockers);
            Assert.NotEmpty(failSummary.RemainingRisks);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task AcceptanceBenchmark_ExplainBenchmarks_IdentifiesDegradationAndFailures_AndWritesAudit()
    {
        using var env = new TempWebHostEnvironment();
        try
        {
            var (acceptanceService, benchmarkStore, _, datasets, _, db) = CreateAcceptanceStack(env);
            await db.EnsureInitializedAsync();

            var benchWf = new WorkflowDefinition("wf-bench", "Benchmark Workflow", [], []);
            var benchDataset = await datasets.CreateDatasetAsync(new CreateValidationDatasetRequest("Benchmark Dataset"), default);
            var benchValidation = await datasets.CreateRunAsync(benchDataset.Dataset.Id, "bench-src", benchWf, 0, default);
            await datasets.CompleteRunAsync(benchValidation.RunId, "Completed", null, default);

            var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
            var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-bench-audit.json"));
            var sut = new AcceptanceBenchmarkAiService(acceptanceService, benchmarkStore, providers, auditStore);

            // 1. 退化且存在失败率的插件基准
            var degradedRun = await benchmarkStore.CreateAsync(
                new StartPluginBenchmarkRequest(benchDataset.Dataset.Id, benchValidation.RunId, "plugin.ocr.slow"),
                pluginVersion: "1.2.0",
                assemblyHash: "sha-slow",
                workflowHash: "wf-slow",
                poolSizes: [2],
                itemCount: 20,
                warmupCount: 2,
                concurrency: 2,
                default);

            var slowLatency = new PluginWorkerLatencyDistribution(210, 195, 320, 380, 410);
            var slowProfile = new PluginWorkerPerformanceProfile(
                PluginId: "plugin.ocr.slow",
                PoolSize: 2,
                WindowCapacity: 64,
                SampleCount: 20,
                SuccessCount: 18,
                FailureCount: 2,
                WindowStartedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
                WindowEndedAt: DateTimeOffset.UtcNow,
                RequestsPerSecond: 8.5,
                EstimatedPoolUtilization: 0.92,
                QueuePressureRatio: 0.35,
                DominantStage: "PluginExecute",
                RecommendedPoolSize: 2,
                RecommendationReady: true,
                Recommendation: "Fix failures before resizing.",
                HostInputEncode: slowLatency,
                QueueWait: slowLatency,
                IpcRoundTrip: slowLatency,
                IpcOverhead: slowLatency,
                WorkerInputDecode: slowLatency,
                PluginExecute: slowLatency,
                WorkerOutputEncode: slowLatency,
                HostOutputDecode: slowLatency,
                Total: slowLatency,
                Tools: []);

            await benchmarkStore.AddPoolResultAsync(
                degradedRun.RunId,
                new PluginBenchmarkPoolResult(
                    PoolSize: 2,
                    ItemCount: 20,
                    SuccessCount: 18,
                    FailureCount: 2,
                    FailureRate: 0.10,
                    TotalDurationMs: 2400,
                    ThroughputPerSecond: 8.33,
                    ObservedWorkingSetBytes: 512L * 1024 * 1024,
                    WorkflowDuration: slowLatency,
                    WorkerPerformance: slowProfile),
                default);

            await benchmarkStore.CompleteAsync(
                degradedRun.RunId,
                status: "Completed",
                recommendation: new PluginBenchmarkRecommendation(2, "Keep pool 2 after fixing errors.", 8.33, 8.33, 320),
                regression: new PluginBenchmarkRegressionGate(
                    Status: "FAIL",
                    BaselineRunId: "base-1",
                    ComparedPoolSize: 2,
                    P95DeltaPercent: 35.0,
                    P99DeltaPercent: 40.0,
                    ThroughputRatio: 0.72,
                    WorkingSetDeltaPercent: 42.0,
                    CandidateFailureRate: 0.10,
                    Reasons: ["p95 latency regressed 35.0%", "Working set increased 42.0%", "Failure rate is 10.00%"]),
                error: null,
                default);

            // 2. 正常插件基准
            var healthyRun = await benchmarkStore.CreateAsync(
                new StartPluginBenchmarkRequest(benchDataset.Dataset.Id, benchValidation.RunId, "plugin.roi.fast"),
                pluginVersion: "1.0.0",
                assemblyHash: "sha-fast",
                workflowHash: "wf-fast",
                poolSizes: [2],
                itemCount: 20,
                warmupCount: 2,
                concurrency: 2,
                default);

            var fastLatency = new PluginWorkerLatencyDistribution(12, 11, 16, 18, 20);
            var fastProfile = slowProfile with
            {
                PluginId = "plugin.roi.fast",
                SuccessCount = 20,
                FailureCount = 0,
                DominantStage = "IpcRoundTrip",
                HostInputEncode = fastLatency,
                QueueWait = fastLatency,
                IpcRoundTrip = fastLatency,
                IpcOverhead = fastLatency,
                WorkerInputDecode = fastLatency,
                PluginExecute = fastLatency,
                WorkerOutputEncode = fastLatency,
                HostOutputDecode = fastLatency,
                Total = fastLatency
            };

            await benchmarkStore.AddPoolResultAsync(
                healthyRun.RunId,
                new PluginBenchmarkPoolResult(
                    PoolSize: 2,
                    ItemCount: 20,
                    SuccessCount: 20,
                    FailureCount: 0,
                    FailureRate: 0.0,
                    TotalDurationMs: 240,
                    ThroughputPerSecond: 83.33,
                    ObservedWorkingSetBytes: 64L * 1024 * 1024,
                    WorkflowDuration: fastLatency,
                    WorkerPerformance: fastProfile),
                default);

            await benchmarkStore.CompleteAsync(
                healthyRun.RunId,
                status: "Completed",
                recommendation: new PluginBenchmarkRecommendation(2, "Pool 2 delivers optimal throughput.", 83.33, 83.33, 16),
                regression: new PluginBenchmarkRegressionGate(
                    Status: "PASS",
                    BaselineRunId: "base-2",
                    ComparedPoolSize: 2,
                    P95DeltaPercent: -2.0,
                    P99DeltaPercent: -1.0,
                    ThroughputRatio: 1.02,
                    WorkingSetDeltaPercent: 1.5,
                    CandidateFailureRate: 0.0,
                    Reasons: []),
                error: null,
                default);

            var result = await sut.ExplainBenchmarksAsync(
                new BenchmarkExplainAiRequest(MaxRuns: 20, UseAiNarrative: false),
                CreateEngineerPrincipal("dave"));

            Assert.Equal(2, result.EvaluatedRunCount);
            Assert.Equal(1, result.DegradedPluginCount);
            Assert.Equal(1, result.HighFailurePluginCount);

            var slowFinding = Assert.Single(result.Findings, f => f.PluginId == "plugin.ocr.slow");
            Assert.True(slowFinding.HasLatencyRegression);
            Assert.True(slowFinding.HasMemoryRegression);
            Assert.True(slowFinding.HasHighFailureRate);
            Assert.NotEmpty(slowFinding.Issues);
            Assert.NotEmpty(slowFinding.Recommendations);

            var fastFinding = Assert.Single(result.Findings, f => f.PluginId == "plugin.roi.fast");
            Assert.False(fastFinding.HasLatencyRegression);
            Assert.False(fastFinding.HasMemoryRegression);
            Assert.False(fastFinding.HasHighFailureRate);

            Assert.NotEmpty(result.OptimizationSuggestions);

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("plugin-benchmark-explain", trace.Purpose);
            Assert.Equal("dave", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }
}
