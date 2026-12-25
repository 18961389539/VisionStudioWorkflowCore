using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Nodes;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api;

public sealed partial class TraceabilityStore
{
    private readonly IVisionStudioDbFactory _dbFactory;
    private readonly SqliteMetadataDatabase _db;
    private readonly string _artifactRoot;
    /// <summary>
    /// 保留策略来源（2026-12-01 改为 monitor）：现场调整保留天数后，下一轮清理即生效，不必重启。
    /// 通过属性读取 CurrentValue，避免把启动时的快照缓存进实例。
    /// </summary>
    private readonly IOptionsMonitor<TraceRetentionOptions> _retentionMonitor;
    private TraceRetentionOptions _retention => _retentionMonitor.CurrentValue;
    private readonly StorageCapacityService? _capacity;
    private readonly StorageMaintenanceCoordinator? _maintenance;
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private long _snapshotSkippedPreviews;
    private long _snapshotSkippedReplays;

    public long SnapshotSkippedPreviews => Interlocked.Read(ref _snapshotSkippedPreviews);
    public long SnapshotSkippedReplays => Interlocked.Read(ref _snapshotSkippedReplays);

    public TraceabilityStore(SqliteMetadataDatabase db, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention, StorageCapacityService capacity)
        : this(new VisionStudioDbFactory(db), env, retention, capacity) { }

    public TraceabilityStore(IVisionStudioDbFactory dbFactory, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention, StorageCapacityService capacity)
        : this(dbFactory, env, retention)
    {
        _capacity = capacity;
    }

    public TraceabilityStore(SqliteMetadataDatabase db, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention, StorageCapacityService capacity, StorageMaintenanceCoordinator maintenance)
        : this(new VisionStudioDbFactory(db), env, retention, capacity, maintenance) { }

    public TraceabilityStore(IVisionStudioDbFactory dbFactory, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention, StorageCapacityService capacity, StorageMaintenanceCoordinator maintenance)
        : this(dbFactory, env, retention)
    {
        _capacity = capacity;
        _maintenance = maintenance;
    }

    public TraceabilityStore(SqliteMetadataDatabase db, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention)
        : this(new VisionStudioDbFactory(db), env, retention) { }

    public TraceabilityStore(IVisionStudioDbFactory dbFactory, IWebHostEnvironment env, IOptionsMonitor<TraceRetentionOptions> retention)
    {
        _dbFactory = dbFactory;
        _db = dbFactory.Database;
        _artifactRoot = Path.Combine(_db.DataRoot, "artifacts");
        Directory.CreateDirectory(_artifactRoot);
        _retentionMonitor = retention;
    }

    public TraceabilityStore(IWebHostEnvironment env)
        : this(new SqliteMetadataDatabase(env), env, new Infrastructure.FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions())) { }

    public async Task BeginAsync(string runId, DateTimeOffset startedAt, WorkflowDefinition workflow, RunTraceContext context, CancellationToken ct, bool strongDurability = false)
    {
        var embeddedWorkflow = string.IsNullOrWhiteSpace(context.JobId) || context.JobVersion is null
            ? JsonSerializer.Serialize(workflow, _json)
            : null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct, strongDurability);
        await using var tx = await _dbFactory.BeginImmediateTransactionAsync(db, ct);
        if (await db.RunTraces.AnyAsync(x => x.RunId == runId, ct))
        {
            await tx.CommitAsync(ct);
            return;
        }
        db.RunTraces.Add(new RunTraceEntity
        {
            RunId = runId,
            StartedAt = startedAt,
            Source = context.Source,
            JobId = context.JobId,
            JobVersion = context.JobVersion,
            WorkflowId = workflow.Id,
            WorkflowName = workflow.Name,
            WorkflowHash = context.WorkflowHash,
            DependencyManifestHash = context.DependencyManifestHash,
            ExecutionStatus = "Running",
            Disposition = "PENDING",
            TotalDurationMs = 0,
            NodeCount = 0,
            OverlayCount = 0,
            HasPreview = false,
            PreviewRelativePath = null,
            PreviewBytes = 0,
            Error = null,
            Note = context.Note,
            NodeReportsJson = "[]",
            WorkflowJson = embeddedWorkflow,
            OverlaysJson = "[]",
            ErrorCode = null
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<RunTraceRecord> RecordAsync(
        WorkflowRunResult result,
        WorkflowDefinition workflow,
        RunTraceContext context,
        CancellationToken ct,
        bool strongDurability = false)
    {
        var startedAt = result.StartedAt ?? DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(result.TotalDurationMs);
        // 处置态统一大写（2026-12-01）：值域是 OK/NG/REVIEW/ERROR/PENDING（展示也全大写，不影响文案），
        // 但脚本可以通过 qualityDisposition 给出任意大小写。此前库内混存大小写，查询只能对列套
        // UPPER() 比较，导致 ix_run_traces_disposition_started 完全用不上。
        var resolvedDisposition = context.Source == "Debug" && string.IsNullOrWhiteSpace(result.QualityDisposition) && result.Success
            ? VisionStudio.Abstractions.QualityDisposition.Review
            : VisionStudio.Abstractions.QualityDispositions.Resolve(
                result.Success,
                result.QualityDisposition,
                result.ErrorCode,
                string.Equals(result.DebugState, "Cancelled", StringComparison.OrdinalIgnoreCase));
        var disposition = VisionStudio.Abstractions.QualityDispositions.ToWireString(resolvedDisposition);
        var executionStatus = result.Success
            ? "Complete"
            : result.ErrorCode == VisionRunErrorCodes.Cancelled ? "Cancelled" : "Failed";
        var wantsPreview = result.PreviewJpeg is { Length: > 0 } && ShouldPersistPreview(result.RunId, disposition);

        // 生产 OK 周期占绝大多数：落库时压缩空输入/输出与超长轮廓，NG/调试/回放保留完整报告。
        // 只影响持久化 JSON，不影响运行结果在接口上的实时返回。
        var nodeReports = CompactNodeReportsForTrace(result.NodeReports, disposition, context.Source);

        var record = new RunTraceRecord(
            result.RunId, startedAt, context.Source, context.JobId, context.JobVersion,
            workflow.Id, workflow.Name, context.WorkflowHash, context.DependencyManifestHash,
            executionStatus, disposition, result.TotalDurationMs, nodeReports.Count,
            result.Overlays.Count, false, false, null, result.Error, context.Note, nodeReports, result.ErrorCode,
            InitialDisposition: disposition);

        var nodesJson = JsonSerializer.Serialize(nodeReports, _json);
        var embeddedWorkflow = string.IsNullOrWhiteSpace(record.JobId) || record.JobVersion is null
            ? JsonSerializer.Serialize(workflow, _json)
            : null;
        var overlaysJson = JsonSerializer.Serialize(result.Overlays, _json);

        await using (var db = await _dbFactory.CreateDbContextAsync(ct, strongDurability))
        await using (var transaction = await _dbFactory.BeginImmediateTransactionAsync(db, ct))
        {
            // 周期的起始行已由 BeginAsync 写入：这里直接一条 UPDATE，省掉每周期一次 SELECT
            // 与 EF 变更跟踪（2026-12-01）。未经过 BeginAsync 的调用方（直接调用/迁移路径）
            // 仍回退为插入，语义与旧实现一致。
            var updated = await db.RunTraces
                .Where(x => x.RunId == record.RunId)
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.StartedAt, record.StartedAt)
                        .SetProperty(x => x.Source, record.Source)
                        .SetProperty(x => x.JobId, record.JobId)
                        .SetProperty(x => x.JobVersion, record.JobVersion)
                        .SetProperty(x => x.WorkflowId, record.WorkflowId)
                        .SetProperty(x => x.WorkflowName, record.WorkflowName)
                        .SetProperty(x => x.WorkflowHash, record.WorkflowHash)
                        .SetProperty(x => x.DependencyManifestHash, record.DependencyManifestHash)
                        .SetProperty(x => x.ExecutionStatus, record.ExecutionStatus)
                        .SetProperty(x => x.Disposition, record.Disposition)
                        .SetProperty(x => x.InitialDisposition, record.InitialDisposition ?? record.Disposition)
                        .SetProperty(x => x.TotalDurationMs, record.TotalDurationMs)
                        .SetProperty(x => x.NodeCount, record.NodeCount)
                        .SetProperty(x => x.OverlayCount, record.OverlayCount)
                        .SetProperty(x => x.Error, record.Error)
                        .SetProperty(x => x.Note, record.Note)
                        .SetProperty(x => x.NodeReportsJson, nodesJson)
                        .SetProperty(x => x.WorkflowJson, embeddedWorkflow)
                        .SetProperty(x => x.OverlaysJson, overlaysJson)
                        .SetProperty(x => x.ErrorCode, record.ErrorCode),
                    ct);
            if (updated == 0)
            {
                db.RunTraces.Add(new RunTraceEntity
                {
                    RunId = record.RunId,
                    StartedAt = record.StartedAt,
                    Source = record.Source,
                    JobId = record.JobId,
                    JobVersion = record.JobVersion,
                    WorkflowId = record.WorkflowId,
                    WorkflowName = record.WorkflowName,
                    WorkflowHash = record.WorkflowHash,
                    DependencyManifestHash = record.DependencyManifestHash,
                    ExecutionStatus = record.ExecutionStatus,
                    Disposition = record.Disposition,
                    InitialDisposition = record.InitialDisposition ?? record.Disposition,
                    TotalDurationMs = record.TotalDurationMs,
                    NodeCount = record.NodeCount,
                    OverlayCount = record.OverlayCount,
                    Error = record.Error,
                    Note = record.Note,
                    NodeReportsJson = nodesJson,
                    WorkflowJson = embeddedWorkflow,
                    OverlaysJson = overlaysJson,
                    ErrorCode = record.ErrorCode
                });
            }

            var observations = nodeReports
                .Where(x => x.ExecutionSequence > 0)
                .OrderBy(x => x.ExecutionSequence)
                .Select(report => new RunNodeObservationEntity
                {
                    RunId = result.RunId,
                    ExecutionSequence = report.ExecutionSequence,
                    NodeId = report.NodeId,
                    NodeType = report.NodeType,
                    Phase = report.Phase.ToString(),
                    Success = report.Success,
                    StartOffsetMs = Math.Max(0, report.StartOffsetMs),
                    EndOffsetMs = Math.Max(report.StartOffsetMs, report.EndOffsetMs),
                    DurationMs = Math.Max(0, report.DurationMs),
                    Error = report.Error
                })
                .ToList();
            if (observations.Count > 0) db.RunNodeObservations.AddRange(observations);

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        ObservabilitySignals.RecordWorkflow(record.RunId, record.Disposition, record.ExecutionStatus, record.Source);

        if (result.ReplayInput is { Png.Length: > 0 } replay && ShouldPersistReplayInput(result.RunId, disposition, record.Source))
            record = await PersistReplayInputAsync(record, replay, startedAt, ct);

        if (result.ReplayFrameSet is { Frames.Count: > 0 } replayFrameSet && ShouldPersistReplayInput(result.RunId, disposition, record.Source))
            record = await PersistReplayFrameSetAsync(record, replayFrameSet, startedAt, ct);

        if (!wantsPreview || result.PreviewJpeg is not { Length: > 0 } jpeg) return record;

        if (_capacity is not null && !_capacity.CanPersistArtifact(jpeg.LongLength))
        {
            const string capacityNote = "Preview artifact skipped because storage capacity guard is active.";
            await AppendTraceNoteAsync(result.RunId, capacityNote);
            return record with { Note = capacityNote };
        }

        var capacityReservation = _capacity is not null ? jpeg.LongLength : 0L;
        var previewRelativePath = PreviewRelativePath(startedAt, result.RunId);
        var absolute = ArtifactPath(previewRelativePath);
        string? temp = null;

        using var artifactWrite = _maintenance?.TryEnterArtifactWrite();
        if (_maintenance is not null && artifactWrite is null)
        {
            const string snapshotNote = "Preview artifact skipped because a storage backup snapshot is in progress.";
            Interlocked.Increment(ref _snapshotSkippedPreviews);
            await AppendTraceNoteAsync(result.RunId, snapshotNote);
            if (capacityReservation > 0) _capacity?.ReleaseArtifactReservation(capacityReservation);
            return record with { Note = snapshotNote };
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            temp = absolute + $".{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temp, jpeg, ct);
            File.Move(temp, absolute, true);
            temp = null;

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.RunTraces
                .Where(x => x.RunId == result.RunId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.HasPreview, true)
                    .SetProperty(x => x.PreviewRelativePath, previewRelativePath)
                    .SetProperty(x => x.PreviewBytes, jpeg.LongLength), ct);
            return record with { HasPreview = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or DbUpdateException)
        {
            try { if (File.Exists(absolute)) File.Delete(absolute); } catch { /* 预览残留文件清理失败：已记录持久化失败备注 */ }
            var note = $"Preview artifact persistence failed: {ex.Message}";
            await AppendTraceNoteAsync(result.RunId, note);
            return record with { Note = note };
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(temp))
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 临时预览文件清理失败：不影响主流程 */ }
            }
            if (capacityReservation > 0) _capacity?.ReleaseArtifactReservation(capacityReservation);
        }
    }

    /// <summary>生产 OK 周期落库时每个端口最多保留的轮廓条数；NG/调试/回放保留全量。</summary>
    private const int MaxPersistedSnapshotContours = 100;

    private static IReadOnlyList<NodeRunReport> CompactNodeReportsForTrace(
        IReadOnlyList<NodeRunReport> reports, string disposition, string source)
    {
        if (!disposition.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
            !source.StartsWith("ProductionRuntime", StringComparison.OrdinalIgnoreCase))
            return reports;

        NodeRunReport[]? compacted = null;
        for (var index = 0; index < reports.Count; index++)
        {
            var report = reports[index];
            var inputs = CompactSnapshots(report.Inputs);
            var outputs = CompactSnapshots(report.Outputs);
            if (ReferenceEquals(inputs, report.Inputs) && ReferenceEquals(outputs, report.Outputs)) continue;
            compacted ??= reports.ToArray();
            compacted[index] = report with { Inputs = inputs, Outputs = outputs };
        }
        return compacted ?? reports;
    }

    private static IReadOnlyDictionary<string, VisionValueSnapshot>? CompactSnapshots(
        IReadOnlyDictionary<string, VisionValueSnapshot>? snapshots)
    {
        // 空端口不写进追溯 JSON：生产中多数控制/值流节点都没有输入或输出。
        if (snapshots is null || snapshots.Count == 0) return null;

        Dictionary<string, VisionValueSnapshot>? compacted = null;
        foreach (var pair in snapshots)
        {
            var compact = CompactSnapshot(pair.Value);
            if (ReferenceEquals(compact, pair.Value)) continue;
            if (compacted is null)
            {
                compacted = new Dictionary<string, VisionValueSnapshot>(snapshots.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var existing in snapshots) compacted[existing.Key] = existing.Value;
            }
            compacted[pair.Key] = compact;
        }
        return compacted ?? snapshots;
    }

    private static VisionValueSnapshot CompactSnapshot(VisionValueSnapshot snapshot)
    {
        if (snapshot.Type != nameof(VisionDataType.Contour) ||
            snapshot.Value is not IReadOnlyList<VisionContour> contours ||
            contours.Count <= MaxPersistedSnapshotContours)
            return snapshot;

        return snapshot with
        {
            Display = $"{snapshot.Display} · trace keeps first {MaxPersistedSnapshotContours}",
            Value = contours.Take(MaxPersistedSnapshotContours).ToArray()
        };
    }

    private async Task AppendTraceNoteAsync(string runId, string note)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
            await db.RunTraces
                .Where(x => x.RunId == runId)
                .ExecuteUpdateAsync(s => s.SetProperty(
                    x => x.Note,
                    x => x.Note == null ? note : x.Note + " | " + note), CancellationToken.None);
        }
        catch { /* 追溯备注写入失败：主追溯行或返回值仍保留状态 */ }
    }

    public async Task<int> SweepStaleRunsAsync(TimeSpan maximumAge, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - maximumAge;
        const string fallbackError = "No final record was written; the run outcome is unknown.";
        const string suffix = "Marked unknown: no finalization was recorded.";
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.RunTraces
            .Where(x => x.ExecutionStatus == "Running" && x.StartedAt < cutoff)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ExecutionStatus, "Unknown")
                .SetProperty(x => x.Error, x => x.Error ?? fallbackError)
                .SetProperty(x => x.Note, x => string.IsNullOrEmpty(x.Note) ? suffix : x.Note + " | " + suffix), ct);
    }

    public async Task<IReadOnlyList<RunTraceRecord>> ListAsync(int take, string? jobId, string? disposition, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        // 跟踪行为由 VisionStudioDbFactory.SharedOptions 统一设为 NoTracking；
        // 写路径（RecordAsync 等）显式 AsTracking()。这里不需要逐查询重复声明。
        IQueryable<RunTraceEntity> query = db.RunTraces;
        if (!string.IsNullOrWhiteSpace(jobId)) query = query.Where(x => x.JobId == jobId);
        if (!string.IsNullOrWhiteSpace(disposition))
        {
            var upper = disposition.ToUpperInvariant();
            query = query.Where(x => x.Disposition == upper);
        }
        var entities = await query
            .OrderByDescending(x => x.StartedAt)
            .Take(Math.Clamp(take, 1, 500))
            .ToListAsync(ct);
        return entities.Select(e => ToRecord(e)).ToList();
    }

    public async Task<TracePage> PageAsync(TraceQuery query, CancellationToken ct)
    {
        var offset = Math.Max(0, query.Offset);
        var limit = Math.Clamp(query.Limit, 1, 500);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var filtered = ApplyTraceFilter(db.RunTraces, query);
        var total = await filtered.CountAsync(ct);
        var entities = await filtered
            .OrderByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.RunId)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct);
        var items = entities.Select(e => ToRecord(e, query.IncludeReports)).ToList();
        return new TracePage(offset, limit, total, items);
    }

    public async Task<RunTraceRecord?> GetAsync(string runId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.RunTraces.FirstOrDefaultAsync(x => x.RunId == runId, ct);
        return entity is null ? null : ToRecord(entity);
    }

    public async Task<RunTraceRecord> UpdateDispositionAsync(
        string runId, UpdateDispositionRequest request, CancellationToken ct, string? actor = null)
    {
        var parsed = VisionStudio.Abstractions.QualityDispositions.Parse(request.Disposition);
        var isExplicitUnknown = string.Equals(request.Disposition?.Trim(), "UNKNOWN", StringComparison.OrdinalIgnoreCase);
        if (parsed == VisionStudio.Abstractions.QualityDisposition.Unknown && !isExplicitUnknown)
            throw new ApiValidationException("Disposition must be OK, NG, REVIEW, ERROR, SKIPPED, CANCELLED or UNKNOWN.");
        var nextDisposition = VisionStudio.Abstractions.QualityDispositions.ToWireString(parsed);
        var now = DateTimeOffset.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await _dbFactory.BeginImmediateTransactionAsync(db, ct);
        var existing = await db.RunTraces
            .Where(x => x.RunId == runId)
            .Select(x => new { x.Disposition, x.InitialDisposition, x.ReviewHistoryJson })
            .FirstOrDefaultAsync(ct);
        if (existing is null) throw new ApiNotFoundException($"Trace '{runId}' was not found.");

        var previous = existing.Disposition;
        var initialDisposition = string.IsNullOrWhiteSpace(existing.InitialDisposition)
            ? previous
            : existing.InitialDisposition;
        var history = string.IsNullOrWhiteSpace(existing.ReviewHistoryJson)
            ? new List<TraceReviewEntry>()
            : (JsonSerializer.Deserialize<List<TraceReviewEntry>>(existing.ReviewHistoryJson, _json) ?? []);
        history.Add(new TraceReviewEntry(previous, nextDisposition, now, actor, request.Note));
        var nextHistoryJson = JsonSerializer.Serialize(history, _json);

        var affected = await db.RunTraces
            .Where(x => x.RunId == runId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Disposition, nextDisposition)
                .SetProperty(x => x.InitialDisposition, initialDisposition)
                .SetProperty(x => x.ReviewedDisposition, nextDisposition)
                .SetProperty(x => x.ReviewedAt, now)
                .SetProperty(x => x.ReviewedBy, actor)
                .SetProperty(x => x.ReviewNote, request.Note)
                .SetProperty(x => x.ReviewHistoryJson, nextHistoryJson)
                .SetProperty(x => x.Note, request.Note), ct);
        if (affected == 0) throw new ApiNotFoundException($"Trace '{runId}' was not found.");
        await transaction.CommitAsync(ct);
        ObservabilitySignals.RecordDispositionReview(previous, nextDisposition);
        return await GetAsync(runId, ct) ?? throw new InvalidDataException($"Trace '{runId}' could not be read.");
    }

    public async Task<TraceStats> StatsAsync(TraceQuery query, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var filtered = ApplyTraceFilter(db.RunTraces, query);
        return await ComputeStatsAsync(filtered, ct);
    }

    public async Task<TraceStats> StatsAsync(int days, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 3650));
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await ComputeStatsAsync(db.RunTraces.Where(x => x.StartedAt >= cutoff), ct);
    }

    public async Task<WorkflowDefinition?> GetWorkflowSnapshotAsync(string runId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        // Equivalent to COALESCE(t.workflow_json, j.workflow_json) across run_traces and job_versions.
        var json = await (
            from t in db.RunTraces
            where t.RunId == runId
            join j in db.JobVersions on new { JobId = t.JobId!, Version = t.JobVersion ?? 0 } equals new { j.JobId, j.Version } into jg
            from j in jg.DefaultIfEmpty()
            select t.WorkflowJson ?? (j != null ? j.WorkflowJson : null))
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<WorkflowDefinition>(json, _json);
    }

    public async Task<RuntimeDependencyManifest?> GetDependencyManifestAsync(string runId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var json = await (
            from t in db.RunTraces
            where t.RunId == runId
            join m in db.RuntimeDependencyManifests on t.DependencyManifestHash equals m.ManifestHash into mg
            from m in mg.DefaultIfEmpty()
            select m != null ? m.ManifestJson : null)
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<RuntimeDependencyManifest>(json, _json);
    }

    public async Task<IReadOnlyList<VisionOverlay>?> GetOverlaysAsync(string runId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var json = await db.RunTraces
            .Where(x => x.RunId == runId)
            .Select(x => x.OverlaysJson)
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<List<VisionOverlay>>(json, _json);
    }

    public string? FindPreviewPath(string runId)
    {
        using var db = _dbFactory.CreateDbContext();
        var relative = db.RunTraces
            .Where(x => x.RunId == runId && x.HasPreview)
            .Select(x => x.PreviewRelativePath)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var path = ArtifactPath(relative);
        return File.Exists(path) ? path : null;
    }

    public string? FindReplayInputPath(string runId)
    {
        using var db = _dbFactory.CreateDbContext();
        var relative = db.RunTraces
            .Where(x => x.RunId == runId && x.HasReplayInput)
            .Select(x => x.ReplayRelativePath)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var path = ArtifactPath(relative);
        return File.Exists(path) ? path : null;
    }

    public string? FindReplayFrameSetManifestPath(string runId)
    {
        using var db = _dbFactory.CreateDbContext();
        var relative = db.RunTraces
            .Where(x => x.RunId == runId && x.HasReplayFrameSet)
            .Select(x => x.ReplayFrameSetRelativePath)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var path = ArtifactPath(relative);
        return File.Exists(path) ? path : null;
    }

    public async Task<TraceStorageStatus> StorageStatusAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var stats = await db.RunTraces
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                PreviewCount = g.Sum(x => x.HasPreview ? 1 : 0),
                ReplayCount = g.Sum(x => x.HasReplayInput ? 1 : 0),
                ReplayFrameSetCount = g.Sum(x => x.HasReplayFrameSet ? 1 : 0),
                ArtifactBytes = g.Sum(x => x.PreviewBytes + x.ReplayBytes + x.ReplayFrameSetBytes)
            })
            .FirstOrDefaultAsync(ct);
        static long Size(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
        var databaseBytes = Size(_db.DatabasePath) + Size(_db.DatabasePath + "-wal") + Size(_db.DatabasePath + "-shm");
        var capacity = _capacity is null ? null : await _capacity.RefreshAsync(ct);
        var schema = await _db.GetSchemaStatusAsync(ct);
        return new TraceStorageStatus(Path.GetFileName(_db.DatabasePath), databaseBytes, stats?.Total ?? 0,
            stats?.PreviewCount ?? 0, stats?.ReplayCount ?? 0, stats?.ArtifactBytes ?? 0,
            _retention, capacity, schema, SnapshotSkippedPreviews, SnapshotSkippedReplays,
            ReplayFrameSetCount: stats?.ReplayFrameSetCount ?? 0);
    }
}
