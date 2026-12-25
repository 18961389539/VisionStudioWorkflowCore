using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;
using VisionStudio.Engine;

namespace VisionStudio.Api;

internal sealed class TraceQueryService
{
    private readonly IVisionStudioDbFactory _dbFactory;
    private readonly SqliteMetadataDatabase _db;
    private readonly TraceArtifactStore _artifacts;
    private readonly IOptionsMonitor<TraceRetentionOptions> _retentionMonitor;
    private readonly StorageCapacityService? _capacity;
    private readonly JsonSerializerOptions _json;
    private readonly ArtifactTieringService? _tiering;

    public TraceQueryService(
        IVisionStudioDbFactory dbFactory,
        SqliteMetadataDatabase db,
        TraceArtifactStore artifacts,
        IOptionsMonitor<TraceRetentionOptions> retentionMonitor,
        StorageCapacityService? capacity,
        JsonSerializerOptions json,
        ArtifactTieringService? tiering = null)
    {
        _dbFactory = dbFactory;
        _db = db;
        _artifacts = artifacts;
        _retentionMonitor = retentionMonitor;
        _capacity = capacity;
        _json = json;
        _tiering = tiering;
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
        var row = db.RunTraces
            .Where(x => x.RunId == runId && x.HasPreview)
            .Select(x => new { x.PreviewRelativePath, x.StorageTier })
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(row?.PreviewRelativePath)) return null;
        if (_tiering is not null)
            return _tiering.ResolveArtifactPath(row.PreviewRelativePath, row.StorageTier);
        var path = _artifacts.ArtifactPath(row.PreviewRelativePath);
        return File.Exists(path) ? path : null;
    }

    public string? FindReplayInputPath(string runId)
    {
        using var db = _dbFactory.CreateDbContext();
        var row = db.RunTraces
            .Where(x => x.RunId == runId && x.HasReplayInput)
            .Select(x => new { x.ReplayRelativePath, x.StorageTier })
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(row?.ReplayRelativePath)) return null;
        if (_tiering is not null)
            return _tiering.ResolveArtifactPath(row.ReplayRelativePath, row.StorageTier);
        var path = _artifacts.ArtifactPath(row.ReplayRelativePath);
        return File.Exists(path) ? path : null;
    }

    public string? FindReplayFrameSetManifestPath(string runId)
    {
        using var db = _dbFactory.CreateDbContext();
        var row = db.RunTraces
            .Where(x => x.RunId == runId && x.HasReplayFrameSet)
            .Select(x => new { x.ReplayFrameSetRelativePath, x.StorageTier })
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(row?.ReplayFrameSetRelativePath)) return null;
        if (_tiering is not null)
            return _tiering.ResolveArtifactPath(row.ReplayFrameSetRelativePath, row.StorageTier);
        var path = _artifacts.ArtifactPath(row.ReplayFrameSetRelativePath);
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
                ArtifactBytes = g.Sum(x => x.PreviewBytes + x.ReplayBytes + x.ReplayFrameSetBytes),
                HotCount = g.Sum(x => x.StorageTier == "Hot" || x.StorageTier == "" ? 1 : 0),
                HotBytes = g.Sum(x => x.StorageTier == "Hot" || x.StorageTier == "" ? x.PreviewBytes + x.ReplayBytes + x.ReplayFrameSetBytes : 0L),
                WarmCount = g.Sum(x => x.StorageTier == "Warm" ? 1 : 0),
                WarmBytes = g.Sum(x => x.StorageTier == "Warm" ? x.PreviewBytes + x.ReplayBytes + x.ReplayFrameSetBytes : 0L),
                ColdCount = g.Sum(x => x.StorageTier == "Cold" ? 1 : 0),
                ColdBytes = g.Sum(x => x.StorageTier == "Cold" ? x.PreviewBytes + x.ReplayBytes + x.ReplayFrameSetBytes : 0L)
            })
            .FirstOrDefaultAsync(ct);
        var deletedStats = await db.TraceDeletionAudits
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                BytesFreed = g.Sum(x => x.ArtifactBytesFreed)
            })
            .FirstOrDefaultAsync(ct);
        var tierBreakdown = new StorageTierBreakdown(
            stats?.HotCount ?? 0, stats?.HotBytes ?? 0L,
            stats?.WarmCount ?? 0, stats?.WarmBytes ?? 0L,
            stats?.ColdCount ?? 0, stats?.ColdBytes ?? 0L,
            deletedStats?.Count ?? 0, deletedStats?.BytesFreed ?? 0L);
        static long Size(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
        var databaseBytes = Size(_db.DatabasePath) + Size(_db.DatabasePath + "-wal") + Size(_db.DatabasePath + "-shm");
        var capacity = _capacity is null ? null : await _capacity.RefreshAsync(ct);
        var schema = await _db.GetSchemaStatusAsync(ct);
        return new TraceStorageStatus(Path.GetFileName(_db.DatabasePath), databaseBytes, stats?.Total ?? 0,
            stats?.PreviewCount ?? 0, stats?.ReplayCount ?? 0, stats?.ArtifactBytes ?? 0,
            _retentionMonitor.CurrentValue, capacity, schema,
            _artifacts.SnapshotSkippedPreviews, _artifacts.SnapshotSkippedReplays,
            ReplayFrameSetCount: stats?.ReplayFrameSetCount ?? 0,
            TierBreakdown: tierBreakdown);
    }

    private RunTraceRecord ToRecord(RunTraceEntity e, bool includeReports = true)
    {
        var nodeReports = includeReports
            ? JsonSerializer.Deserialize<List<NodeRunReport>>(e.NodeReportsJson, _json) ?? []
            : (IReadOnlyList<NodeRunReport>)Array.Empty<NodeRunReport>();
        var reviewHistory = string.IsNullOrWhiteSpace(e.ReviewHistoryJson)
            ? []
            : (JsonSerializer.Deserialize<List<TraceReviewEntry>>(e.ReviewHistoryJson, _json) ?? []);
        return new RunTraceRecord(
            e.RunId, e.StartedAt, e.Source, e.JobId, e.JobVersion, e.WorkflowId, e.WorkflowName,
            e.WorkflowHash, e.DependencyManifestHash, e.ExecutionStatus, e.Disposition,
            e.TotalDurationMs, e.NodeCount, e.OverlayCount, e.HasPreview, e.HasReplayInput,
            e.ReplaySourceNodeId, e.Error, e.Note, nodeReports, e.ErrorCode,
            e.InitialDisposition ?? (e.Disposition == "PENDING" ? null : e.Disposition),
            e.ReviewedDisposition, e.ReviewedAt, e.ReviewedBy, e.ReviewNote, reviewHistory,
            e.HasReplayFrameSet, e.ReplayFrameSetSourceNodeId,
            e.StationId, e.ProductCode, string.IsNullOrWhiteSpace(e.StorageTier) ? "Hot" : e.StorageTier,
            e.ArchivedAt, e.ArchiveLocation,
            e.PreviewSha256, e.ReplaySha256, e.ReplayFrameSetManifestSha256, e.RecordSha256);
    }

    private static IQueryable<RunTraceEntity> ApplyTraceFilter(IQueryable<RunTraceEntity> source, TraceQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.JobId))
        {
            var jid = query.JobId.Trim();
            source = source.Where(x => x.JobId == jid);
        }
        if (query.JobVersion is { } version)
            source = source.Where(x => x.JobVersion == version);
        if (!string.IsNullOrWhiteSpace(query.Disposition))
        {
            // 直接等值比较：写入端与迁移 v42 已保证库内 Disposition 为大写，
            // 套 UPPER() 会让 ix_run_traces_disposition_started 失效。
            var d = query.Disposition.Trim().ToUpperInvariant();
            source = source.Where(x => x.Disposition == d);
        }
        if (!string.IsNullOrWhiteSpace(query.ExecutionStatus))
        {
            // ExecutionStatus 的值是 Complete / Cancelled / Failed（首字母大写，展示在用），
            // 不能像 disposition 那样归一，故这里保留大小写不敏感比较。
            var es = query.ExecutionStatus.Trim().ToUpperInvariant();
            source = source.Where(x => x.ExecutionStatus.ToUpper() == es);
        }
        if (!string.IsNullOrWhiteSpace(query.Source))
        {
            var src = query.Source.Trim();
            source = source.Where(x => x.Source == src);
        }
        if (!string.IsNullOrWhiteSpace(query.RunIdPrefix))
        {
            var prefix = query.RunIdPrefix.Trim() + "%";
            source = source.Where(x => EF.Functions.Like(x.RunId, prefix));
        }
        if (!string.IsNullOrWhiteSpace(query.WorkflowKeyword))
        {
            var kw = "%" + query.WorkflowKeyword.Trim() + "%";
            source = source.Where(x => EF.Functions.Like(x.WorkflowName, kw) || EF.Functions.Like(x.WorkflowId, kw));
        }
        if (!string.IsNullOrWhiteSpace(query.ErrorCode))
        {
            var ec = query.ErrorCode.Trim().ToUpperInvariant();
            source = source.Where(x => x.ErrorCode != null && x.ErrorCode.ToUpper() == ec);
        }
        if (query.From is { } from) source = source.Where(x => x.StartedAt >= from);
        if (query.To is { } to) source = source.Where(x => x.StartedAt <= to);
        if (!string.IsNullOrWhiteSpace(query.WorkflowHash))
        {
            var hash = query.WorkflowHash.Trim();
            source = source.Where(x => x.WorkflowHash != null && x.WorkflowHash == hash);
        }
        if (!string.IsNullOrWhiteSpace(query.StationId))
        {
            var sid = query.StationId.Trim();
            source = source.Where(x => x.StationId == sid);
        }
        if (!string.IsNullOrWhiteSpace(query.ProductCode))
        {
            var pid = query.ProductCode.Trim();
            source = source.Where(x => x.ProductCode == pid);
        }
        if (!string.IsNullOrWhiteSpace(query.StorageTier))
        {
            var tier = query.StorageTier.Trim();
            source = source.Where(x => x.StorageTier == tier);
        }
        return source;
    }

    private static async Task<TraceStats> ComputeStatsAsync(IQueryable<RunTraceEntity> query, CancellationToken ct)
    {
        var agg = await query
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                // 同上：库内已归一为大写，这里去掉 UPPER() 才能走索引/减少每行函数调用。
                Ok = g.Sum(x => x.Disposition == "OK" ? 1 : 0),
                Ng = g.Sum(x => x.Disposition == "NG" ? 1 : 0),
                Review = g.Sum(x => x.Disposition == "REVIEW" ? 1 : 0),
                Error = g.Sum(x => x.Disposition == "ERROR" ? 1 : 0),
                Unknown = g.Sum(x => x.Disposition == "UNKNOWN" ? 1 : 0),
                Skipped = g.Sum(x => x.Disposition == "SKIPPED" ? 1 : 0),
                Cancelled = g.Sum(x => x.Disposition == "CANCELLED" ? 1 : 0),
                InitialOk = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "OK" ? 1 : 0),
                InitialNg = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "NG" ? 1 : 0),
                InitialReview = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "REVIEW" ? 1 : 0),
                InitialError = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "ERROR" ? 1 : 0),
                InitialUnknown = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "UNKNOWN" ? 1 : 0),
                InitialSkipped = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "SKIPPED" ? 1 : 0),
                InitialCancelled = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "CANCELLED" ? 1 : 0),
                ManualReviewTotal = g.Sum(x => x.ReviewedDisposition != null ? 1 : 0),
                ManualReviewPassed = g.Sum(x => x.ReviewedDisposition == "OK" ? 1 : 0),
                ManualReviewRejected = g.Sum(x => x.ReviewedDisposition == "NG" ? 1 : 0),
                Avg = g.Average(x => x.TotalDurationMs)
            })
            .FirstOrDefaultAsync(ct);
        if (agg is null)
        {
            var emptyMetrics = VisionStudio.Abstractions.QualityDispositions.ComputeMetrics(new VisionStudio.Abstractions.QualityDispositionCounts());
            return new TraceStats(0, 0, 0, 0, 0, 0, QualityMetrics: emptyMetrics);
        }

        var currentCounts = new VisionStudio.Abstractions.QualityDispositionCounts(
            agg.Ok, agg.Ng, agg.Review, agg.Error, agg.Unknown, agg.Skipped, agg.Cancelled);
        var initialCounts = new VisionStudio.Abstractions.QualityDispositionCounts(
            agg.InitialOk, agg.InitialNg, agg.InitialReview, agg.InitialError, agg.InitialUnknown, agg.InitialSkipped, agg.InitialCancelled);
        var manualCounts = new VisionStudio.Abstractions.ManualReviewCounts(
            agg.ManualReviewTotal, agg.ManualReviewPassed, agg.ManualReviewRejected);
        var metrics = VisionStudio.Abstractions.QualityDispositions.ComputeMetrics(currentCounts, initialCounts, manualCounts);
        return new TraceStats(
            agg.Total, agg.Ok, agg.Ng, agg.Review, agg.Error, agg.Avg,
            agg.Unknown, agg.Skipped, agg.Cancelled,
            agg.InitialOk, agg.InitialNg, agg.InitialReview,
            agg.ManualReviewTotal, agg.ManualReviewPassed, metrics);
    }
}
