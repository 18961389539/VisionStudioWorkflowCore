using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api;

public sealed record TraceFileIndexEntry(
    string Id,
    string RunId,
    string RelativePath,
    string? ContentHash,
    long Size,
    string MediaType,
    string RetentionTier,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ArchivedAt,
    DateTimeOffset? DeletedAt);

public sealed record TraceFileIndexRebuildResult(
    int IndexedRuns,
    int UpsertedFiles,
    DateTimeOffset CompletedAt);

/// <summary>
/// 追溯文件数据库索引服务：文件写入/归档/删除时同步维护 <c>trace_files</c>，
/// 查询优先走 SQLite 索引而不是递归扫描磁盘目录，并提供一次性重建索引入口以迁移历史数据。
/// </summary>
public sealed class TraceFileIndexService(IVisionStudioDbFactory dbFactory)
{
    public async Task UpsertAsync(
        string runId,
        string relativePath,
        string mediaType,
        long size,
        string? contentHash = null,
        string retentionTier = "Hot",
        DateTimeOffset? createdAt = null,
        CancellationToken ct = default)
    {
        var normalizedPath = relativePath.Replace('\\', '/');
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.TraceFiles
            .AsTracking()
            .FirstOrDefaultAsync(x => x.RunId == runId && x.RelativePath == normalizedPath, ct);

        if (existing is null)
        {
            db.TraceFiles.Add(new TraceFileIndexEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                RunId = runId,
                RelativePath = normalizedPath,
                ContentHash = contentHash,
                Size = size,
                MediaType = mediaType,
                RetentionTier = retentionTier,
                CreatedAt = createdAt ?? DateTimeOffset.UtcNow
            });
        }
        else
        {
            existing.ContentHash = contentHash ?? existing.ContentHash;
            existing.Size = size;
            existing.MediaType = mediaType;
            existing.RetentionTier = retentionTier;
            existing.DeletedAt = null;
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<TraceFileIndexEntry>> QueryByRunIdAsync(string runId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.TraceFiles
            .AsNoTracking()
            .Where(x => x.RunId == runId && x.DeletedAt == null)
            .OrderBy(x => x.RelativePath)
            .Select(x => new TraceFileIndexEntry(
                x.Id, x.RunId, x.RelativePath, x.ContentHash, x.Size,
                x.MediaType, x.RetentionTier, x.CreatedAt, x.ArchivedAt, x.DeletedAt))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<TraceFileIndexEntry>> QueryByTierAsync(string retentionTier, int take = 500, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.TraceFiles
            .AsNoTracking()
            .Where(x => x.RetentionTier == retentionTier && x.DeletedAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .Take(Math.Clamp(take, 1, 5000))
            .Select(x => new TraceFileIndexEntry(
                x.Id, x.RunId, x.RelativePath, x.ContentHash, x.Size,
                x.MediaType, x.RetentionTier, x.CreatedAt, x.ArchivedAt, x.DeletedAt))
            .ToListAsync(ct);
    }

    public async Task MarkArchivedAsync(string runId, DateTimeOffset archivedAt, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.TraceFiles.AsTracking().Where(x => x.RunId == runId && x.DeletedAt == null).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.RetentionTier = "Archive";
            row.ArchivedAt = archivedAt;
        }
        if (rows.Count > 0) await db.SaveChangesAsync(ct);
    }

    public async Task MarkDeletedAsync(string runId, DateTimeOffset deletedAt, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.TraceFiles.AsTracking().Where(x => x.RunId == runId && x.DeletedAt == null).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.DeletedAt = deletedAt;
        }
        if (rows.Count > 0) await db.SaveChangesAsync(ct);
    }

    /// <summary>一次性重建追溯文件索引：从已有 <c>run_traces</c> 记录回填 <c>trace_files</c>。</summary>
    public async Task<TraceFileIndexRebuildResult> RebuildIndexAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var runs = await db.RunTraces
            .AsNoTracking()
            .Select(x => new
            {
                x.RunId,
                x.StartedAt,
                x.StorageTier,
                x.ArchivedAt,
                x.HasPreview,
                x.PreviewRelativePath,
                x.PreviewBytes,
                x.PreviewSha256,
                x.HasReplayInput,
                x.ReplayRelativePath,
                x.ReplayBytes,
                x.ReplaySha256,
                x.HasReplayFrameSet,
                x.ReplayFrameSetRelativePath,
                x.ReplayFrameSetBytes,
                x.ReplayFrameSetManifestSha256
            })
            .ToListAsync(ct);

        var upserted = 0;
        foreach (var run in runs)
        {
            ct.ThrowIfCancellationRequested();
            var tier = string.IsNullOrWhiteSpace(run.StorageTier) ? "Hot" : run.StorageTier;
            if (run.HasPreview && !string.IsNullOrWhiteSpace(run.PreviewRelativePath))
            {
                await UpsertInternalAsync(db, run.RunId, run.PreviewRelativePath, "image/preview", run.PreviewBytes, run.PreviewSha256, tier, run.StartedAt, run.ArchivedAt, ct);
                upserted++;
            }
            if (run.HasReplayInput && !string.IsNullOrWhiteSpace(run.ReplayRelativePath))
            {
                await UpsertInternalAsync(db, run.RunId, run.ReplayRelativePath, "image/replay", run.ReplayBytes, run.ReplaySha256, tier, run.StartedAt, run.ArchivedAt, ct);
                upserted++;
            }
            if (run.HasReplayFrameSet && !string.IsNullOrWhiteSpace(run.ReplayFrameSetRelativePath))
            {
                await UpsertInternalAsync(db, run.RunId, run.ReplayFrameSetRelativePath, "application/frameset-manifest", run.ReplayFrameSetBytes, run.ReplayFrameSetManifestSha256, tier, run.StartedAt, run.ArchivedAt, ct);
                upserted++;
            }
        }

        await db.SaveChangesAsync(ct);
        return new TraceFileIndexRebuildResult(runs.Count, upserted, DateTimeOffset.UtcNow);
    }

    private static async Task UpsertInternalAsync(
        VisionStudioDbContext db,
        string runId,
        string relativePath,
        string mediaType,
        long size,
        string? contentHash,
        string retentionTier,
        DateTimeOffset createdAt,
        DateTimeOffset? archivedAt,
        CancellationToken ct)
    {
        var normalized = relativePath.Replace('\\', '/');
        var existing = await db.TraceFiles.FirstOrDefaultAsync(x => x.RunId == runId && x.RelativePath == normalized, ct);
        if (existing is null)
        {
            db.TraceFiles.Add(new TraceFileIndexEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                RunId = runId,
                RelativePath = normalized,
                ContentHash = contentHash,
                Size = size,
                MediaType = mediaType,
                RetentionTier = retentionTier,
                CreatedAt = createdAt,
                ArchivedAt = archivedAt
            });
        }
        else
        {
            existing.ContentHash = contentHash ?? existing.ContentHash;
            existing.Size = size;
            existing.MediaType = mediaType;
            existing.RetentionTier = retentionTier;
            existing.ArchivedAt = archivedAt ?? existing.ArchivedAt;
        }
    }
}
