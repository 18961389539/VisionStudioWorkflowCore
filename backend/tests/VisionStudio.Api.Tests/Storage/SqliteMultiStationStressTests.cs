using System.Diagnostics;
using VisionStudio.Api;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;

namespace VisionStudio.Api.Tests.Storage;

public sealed class SqliteMultiStationStressTests
{
    [Fact]
    public async Task EightStations_ConcurrentTraceAndCounterWrites_ZeroDataLossAndBoundedLatency()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        var dbFactory = new VisionStudioDbFactory(db);
        var retention = new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions());
        var capacity = new StorageCapacityService(env, db, new FixedOptionsMonitor<StorageMaintenanceOptions>(new StorageMaintenanceOptions()));
        var traces = new TraceabilityStore(dbFactory, env, retention, capacity);
        var resultRecords = new SqliteResultRecordStore(dbFactory);

        const int stationCount = 8;
        const int runsPerStation = 25;
        var workflow = new WorkflowDefinition("wf-stress", "Stress Workflow", [], []);

        var stationTasks = Enumerable.Range(1, stationCount).Select(async stationIndex =>
        {
            var stationId = $"station-{stationIndex:D2}";
            var jobId = $"job-{stationIndex:D2}";
            var productCode = $"prod-{stationIndex % 3}";

            for (var r = 1; r <= runsPerStation; r++)
            {
                var runId = $"{stationId}-run-{r:D4}";
                var startedAt = DateTimeOffset.UtcNow;
                var ctx = new RunTraceContext(
                    Source: "ProductionRuntime",
                    JobId: jobId,
                    JobVersion: 1,
                    WorkflowHash: "hash-stress",
                    StationId: stationId,
                    ProductCode: productCode);

                await traces.BeginAsync(runId, startedAt, workflow, ctx, CancellationToken.None, strongDurability: false);

                var result = new WorkflowRunResult(
                    runId,
                    Success: true,
                    TotalDurationMs: 5.0 + r,
                    PreviewAvailable: false,
                    PreviewWidth: 0,
                    PreviewHeight: 0,
                    NodeReports: [new NodeRunReport("n1", "vision.noop", true, 1.2, new Dictionary<string, object?>())],
                    Overlays: [],
                    PreviewJpeg: null,
                    QualityDisposition: r % 5 == 0 ? "NG" : "OK");

                await traces.RecordAsync(result, workflow, ctx, CancellationToken.None, strongDurability: false);
                await resultRecords.AppendAsync(new VisionStudio.Abstractions.ResultRecord(
                    Id: $"{runId}-rec",
                    Dataset: stationId,
                    RecordKey: productCode,
                    PayloadJson: "{\"ok\":true}",
                    RunId: runId,
                    WorkflowScope: workflow.Id,
                    NodeId: "n1",
                    CreatedAt: DateTimeOffset.UtcNow), CancellationToken.None);
            }
        }).ToArray();

        await Task.WhenAll(stationTasks);

        // Verify zero data loss across all 8 stations
        var totalExpected = stationCount * runsPerStation;
        var allPage = await traces.PageAsync(new TraceQuery(Offset: 0, Limit: 500, IncludeReports: false), CancellationToken.None);
        Assert.Equal(totalExpected, allPage.Total);

        // Measure per-station query latency
        var latenciesMs = new List<double>();
        for (var s = 1; s <= stationCount; s++)
        {
            var stationId = $"station-{s:D2}";
            var sw = Stopwatch.StartNew();
            var page = await traces.PageAsync(new TraceQuery(Offset: 0, Limit: 50, StationId: stationId, IncludeReports: false), CancellationToken.None);
            sw.Stop();
            latenciesMs.Add(sw.Elapsed.TotalMilliseconds);
            Assert.Equal(runsPerStation, page.Total);
        }

        latenciesMs.Sort();
        var p95 = latenciesMs[(int)Math.Floor((latenciesMs.Count - 1) * 0.95)];
        Assert.True(p95 < 500, $"Expected P95 station query latency < 500ms, actual {p95:F1}ms");

        // Verify WAL checkpoint keeps WAL file bounded
        await capacity.MaintainDatabaseAsync();
        var walPath = db.DatabasePath + "-wal";
        var walBytes = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
        Assert.True(walBytes < 10 * 1024 * 1024, $"Expected bounded WAL size after checkpoint, actual {walBytes} bytes");
    }
}
