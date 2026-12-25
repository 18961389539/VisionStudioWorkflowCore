using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;

namespace VisionStudio.Api;

public sealed class TraceabilityStore
{
    private readonly TraceArtifactStore _artifacts;
    private readonly TraceQueryService _queries;
    private readonly TraceRunLifecycleStore _lifecycle;
    private readonly TraceRetentionSweeper _sweeper;
    private readonly TraceOperatorPreviewService _operatorPreview;

    public long SnapshotSkippedPreviews => _artifacts.SnapshotSkippedPreviews;
    public long SnapshotSkippedReplays => _artifacts.SnapshotSkippedReplays;

    public TraceabilityStore(SqliteMetadataDatabase db, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention, StorageCapacityService capacity)
        : this(new VisionStudioDbFactory(db), env, retention, capacity) { }

    public TraceabilityStore(IVisionStudioDbFactory dbFactory, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention, StorageCapacityService capacity)
        : this(dbFactory, env, retention, capacity, maintenance: null) { }

    public TraceabilityStore(SqliteMetadataDatabase db, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention, StorageCapacityService capacity, StorageMaintenanceCoordinator maintenance)
        : this(new VisionStudioDbFactory(db), env, retention, capacity, maintenance) { }

    public TraceabilityStore(IVisionStudioDbFactory dbFactory, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention, StorageCapacityService? capacity, StorageMaintenanceCoordinator? maintenance, ArtifactTieringService? tiering = null, IExternalTraceSink? externalSink = null)
    {
        var db = dbFactory.Database;
        var artifactRoot = Path.Combine(db.DataRoot, "artifacts");
        Directory.CreateDirectory(artifactRoot);

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            Converters = { new JsonStringEnumConverter() }
        };

        _artifacts = new TraceArtifactStore(dbFactory, artifactRoot, retention, capacity, maintenance);
        _queries = new TraceQueryService(dbFactory, db, _artifacts, retention, capacity, json, tiering);
        _lifecycle = new TraceRunLifecycleStore(dbFactory, _artifacts, _queries, json, externalSink);
        _sweeper = new TraceRetentionSweeper(dbFactory, _artifacts, retention, maintenance, tiering);
        _operatorPreview = new TraceOperatorPreviewService(dbFactory);
    }

    public TraceabilityStore(SqliteMetadataDatabase db, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention)
        : this(new VisionStudioDbFactory(db), env, retention) { }

    public TraceabilityStore(IVisionStudioDbFactory dbFactory, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention)
        : this(dbFactory, env, retention, capacity: null, maintenance: null) { }

    public TraceabilityStore(IWebHostEnvironment env)
        : this(new SqliteMetadataDatabase(env), env, new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions())) { }

    public Task BeginAsync(string runId, DateTimeOffset startedAt, WorkflowDefinition workflow, RunTraceContext context, CancellationToken ct, bool strongDurability = false)
        => _lifecycle.BeginAsync(runId, startedAt, workflow, context, ct, strongDurability);

    public Task<RunTraceRecord> RecordAsync(WorkflowRunResult result, WorkflowDefinition workflow, RunTraceContext context, CancellationToken ct, bool strongDurability = false)
        => _lifecycle.RecordAsync(result, workflow, context, ct, strongDurability);

    public Task<int> SweepStaleRunsAsync(TimeSpan maximumAge, CancellationToken ct)
        => _lifecycle.SweepStaleRunsAsync(maximumAge, ct);

    public Task<IReadOnlyList<RunTraceRecord>> ListAsync(int take, string? jobId, string? disposition, CancellationToken ct)
        => _queries.ListAsync(take, jobId, disposition, ct);

    public Task<TracePage> PageAsync(TraceQuery query, CancellationToken ct)
        => _queries.PageAsync(query, ct);

    public Task<RunTraceRecord?> GetAsync(string runId, CancellationToken ct)
        => _queries.GetAsync(runId, ct);

    public Task<RunTraceRecord> UpdateDispositionAsync(string runId, UpdateDispositionRequest request, CancellationToken ct, string? actor = null)
        => _lifecycle.UpdateDispositionAsync(runId, request, ct, actor);

    public Task<TraceStats> StatsAsync(TraceQuery query, CancellationToken ct)
        => _queries.StatsAsync(query, ct);

    public Task<TraceStats> StatsAsync(int days, CancellationToken ct)
        => _queries.StatsAsync(days, ct);

    public Task<WorkflowDefinition?> GetWorkflowSnapshotAsync(string runId, CancellationToken ct)
        => _queries.GetWorkflowSnapshotAsync(runId, ct);

    public Task<RuntimeDependencyManifest?> GetDependencyManifestAsync(string runId, CancellationToken ct)
        => _queries.GetDependencyManifestAsync(runId, ct);

    public Task<IReadOnlyList<VisionOverlay>?> GetOverlaysAsync(string runId, CancellationToken ct)
        => _queries.GetOverlaysAsync(runId, ct);

    public string? FindPreviewPath(string runId)
        => _queries.FindPreviewPath(runId);

    public string? FindReplayInputPath(string runId)
        => _queries.FindReplayInputPath(runId);

    public string? FindReplayFrameSetManifestPath(string runId)
        => _queries.FindReplayFrameSetManifestPath(runId);

    public Task<TraceStorageStatus> StorageStatusAsync(CancellationToken ct)
        => _queries.StorageStatusAsync(ct);

    public RunArtifactOptions GetArtifactOptions(long maxRawBytes, long? maxFrameSetRawBytes = null)
        => _artifacts.GetArtifactOptions(maxRawBytes, maxFrameSetRawBytes);

    public Task<int> CleanupAsync(CancellationToken ct)
        => _sweeper.CleanupAsync(ct);

    internal Task<ProductionOperatorPreview?> GetOperatorPreviewAsync(string jobId, int jobVersion, DateTimeOffset sessionStartedAt, CancellationToken ct, bool ngOnly = false, string source = "ProductionRuntime")
        => _operatorPreview.GetOperatorPreviewAsync(jobId, jobVersion, sessionStartedAt, ct, ngOnly, source);
}
