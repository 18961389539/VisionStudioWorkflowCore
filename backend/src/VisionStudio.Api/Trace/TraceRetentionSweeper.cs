using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;

namespace VisionStudio.Api;

internal sealed class TraceRetentionSweeper
{
    private readonly IVisionStudioDbFactory _dbFactory;
    private readonly TraceArtifactStore _artifacts;
    private readonly IOptionsMonitor<TraceRetentionOptions> _retentionMonitor;
    private readonly StorageMaintenanceCoordinator? _maintenance;
    private readonly ArtifactTieringService? _tiering;
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);

    public TraceRetentionSweeper(
        IVisionStudioDbFactory dbFactory,
        TraceArtifactStore artifacts,
        IOptionsMonitor<TraceRetentionOptions> retentionMonitor,
        StorageMaintenanceCoordinator? maintenance,
        ArtifactTieringService? tiering = null)
    {
        _dbFactory = dbFactory;
        _artifacts = artifacts;
        _retentionMonitor = retentionMonitor;
        _maintenance = maintenance;
        _tiering = tiering;
    }

    private TraceRetentionOptions Retention => _retentionMonitor.CurrentValue;

    public async Task<int> CleanupAsync(CancellationToken ct)
    {
        await _cleanupGate.WaitAsync(ct);
        try
        {
            using var artifactWrite = _maintenance?.TryEnterArtifactWrite();
            if (_maintenance is not null && artifactWrite is null) return 0;

            var changed = 0;
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var artifacts = await db.RunTraces
                .Where(x => x.HasPreview && x.PreviewRelativePath != null)
                .Select(x => new { x.RunId, x.StartedAt, x.Disposition, x.JobId, x.StationId, x.ProductCode, x.StorageTier, RelativePath = x.PreviewRelativePath! })
                .ToListAsync(ct);

            foreach (var item in artifacts)
            {
                if (!ArtifactExpired(item.StartedAt, item.Disposition, item.JobId, item.StationId, item.ProductCode, isRaw: false)) continue;
                var path = _tiering?.ResolveArtifactPath(item.RelativePath, item.StorageTier) ?? _artifacts.ArtifactPath(item.RelativePath);
                try { if (File.Exists(path)) File.Delete(path); } catch { continue; }
                changed += await db.RunTraces
                    .Where(x => x.RunId == item.RunId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.HasPreview, false)
                        .SetProperty(x => x.PreviewRelativePath, (string?)null)
                        .SetProperty(x => x.PreviewBytes, 0L), ct);
                RemoveEmptyParents(Path.GetDirectoryName(path));
            }

            var replayArtifacts = await db.RunTraces
                .Where(x => x.HasReplayInput && x.ReplayRelativePath != null)
                .Select(x => new { x.RunId, x.StartedAt, x.Disposition, x.JobId, x.StationId, x.ProductCode, x.StorageTier, RelativePath = x.ReplayRelativePath! })
                .ToListAsync(ct);

            foreach (var item in replayArtifacts)
            {
                if (!ArtifactExpired(item.StartedAt, item.Disposition, item.JobId, item.StationId, item.ProductCode, isRaw: true)) continue;
                var path = _tiering?.ResolveArtifactPath(item.RelativePath, item.StorageTier) ?? _artifacts.ArtifactPath(item.RelativePath);
                try { if (File.Exists(path)) File.Delete(path); } catch { continue; }
                changed += await db.RunTraces
                    .Where(x => x.RunId == item.RunId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.HasReplayInput, false)
                        .SetProperty(x => x.ReplayRelativePath, (string?)null)
                        .SetProperty(x => x.ReplayBytes, 0L)
                        .SetProperty(x => x.ReplaySourceNodeId, (string?)null), ct);
                RemoveEmptyParents(Path.GetDirectoryName(path));
            }

            var framesetArtifacts = await db.RunTraces
                .Where(x => x.HasReplayFrameSet && x.ReplayFrameSetRelativePath != null)
                .Select(x => new { x.RunId, x.StartedAt, x.Disposition, x.JobId, x.StationId, x.ProductCode, x.StorageTier, RelativePath = x.ReplayFrameSetRelativePath! })
                .ToListAsync(ct);

            foreach (var item in framesetArtifacts)
            {
                if (!ArtifactExpired(item.StartedAt, item.Disposition, item.JobId, item.StationId, item.ProductCode, isRaw: true)) continue;
                var manifestPath = _tiering?.ResolveArtifactPath(item.RelativePath, item.StorageTier) ?? _artifacts.ArtifactPath(item.RelativePath);
                var bundleDirectory = Path.GetDirectoryName(manifestPath)!;
                try
                {
                    if (Directory.Exists(bundleDirectory)) Directory.Delete(bundleDirectory, true);
                    else if (File.Exists(manifestPath)) File.Delete(manifestPath);
                }
                catch { continue; }
                changed += await db.RunTraces
                    .Where(x => x.RunId == item.RunId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.HasReplayFrameSet, false)
                        .SetProperty(x => x.ReplayFrameSetRelativePath, (string?)null)
                        .SetProperty(x => x.ReplayFrameSetBytes, 0L)
                        .SetProperty(x => x.ReplayFrameSetSourceNodeId, (string?)null), ct);
                RemoveEmptyParents(Path.GetDirectoryName(bundleDirectory));
            }

            if (Retention.MetadataRetentionDays > 0)
            {
                var cutoff = DateTimeOffset.UtcNow.AddDays(-Retention.MetadataRetentionDays);
                var now = DateTimeOffset.UtcNow;
                var expiredRows = await db.RunTraces
                    .Where(x => x.StartedAt < cutoff)
                    .Select(x => new
                    {
                        x.RunId,
                        x.StartedAt,
                        x.Disposition,
                        x.StorageTier,
                        x.RecordSha256,
                        x.PreviewRelativePath,
                        x.PreviewBytes,
                        x.ReplayRelativePath,
                        x.ReplayBytes,
                        x.ReplayFrameSetRelativePath,
                        x.ReplayFrameSetBytes
                    })
                    .ToListAsync(ct);

                if (expiredRows.Count > 0)
                {
                    foreach (var row in expiredRows)
                    {
                        foreach (var relative in new[] { row.PreviewRelativePath, row.ReplayRelativePath })
                        {
                            if (string.IsNullOrWhiteSpace(relative)) continue;
                            var path = _tiering?.ResolveArtifactPath(relative, row.StorageTier) ?? _artifacts.ArtifactPath(relative);
                            try { if (File.Exists(path)) File.Delete(path); RemoveEmptyParents(Path.GetDirectoryName(path)); } catch { /* 过期附件删除失败：下一轮清理重试 */ }
                        }
                        if (!string.IsNullOrWhiteSpace(row.ReplayFrameSetRelativePath))
                        {
                            var manifestPath = _tiering?.ResolveArtifactPath(row.ReplayFrameSetRelativePath, row.StorageTier) ?? _artifacts.ArtifactPath(row.ReplayFrameSetRelativePath);
                            var bundleDirectory = Path.GetDirectoryName(manifestPath)!;
                            try
                            {
                                if (Directory.Exists(bundleDirectory)) Directory.Delete(bundleDirectory, true);
                                RemoveEmptyParents(Path.GetDirectoryName(bundleDirectory));
                            }
                            catch { /* 过期附件删除失败：下一轮清理重试 */ }
                        }

                        db.TraceDeletionAudits.Add(new Storage.EfCore.Entities.TraceDeletionAuditEntity
                        {
                            Id = $"del-{Guid.NewGuid():N}"[..20],
                            RunId = row.RunId,
                            StartedAt = row.StartedAt,
                            Disposition = row.Disposition,
                            PreviousTier = string.IsNullOrWhiteSpace(row.StorageTier) ? "Hot" : row.StorageTier,
                            DeletedAt = now,
                            Reason = "RetentionExpired",
                            DeletedBy = "TraceRetentionSweeper",
                            RecordSha256 = row.RecordSha256,
                            ArtifactBytesFreed = row.PreviewBytes + row.ReplayBytes + row.ReplayFrameSetBytes
                        });
                    }
                    await db.SaveChangesAsync(ct);
                    changed += await db.RunTraces.Where(x => x.StartedAt < cutoff).ExecuteDeleteAsync(ct);
                }
            }

            if (changed > 0)
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(PASSIVE);", ct);
            }

            return changed;
        }
        finally
        {
            _cleanupGate.Release();
        }
    }

    private bool ArtifactExpired(
        DateTimeOffset startedAt,
        string disposition,
        string? jobId,
        string? stationId,
        string? productCode,
        bool isRaw)
    {
        var policy = Retention.Resolve(jobId, stationId, productCode);
        var days = disposition.ToUpperInvariant() switch
        {
            "NG" => policy.NgArtifactRetentionDays,
            "ERROR" => policy.ErrorArtifactRetentionDays,
            "REVIEW" => policy.ReviewArtifactRetentionDays,
            _ => policy.OkArtifactRetentionDays
        };
        if (isRaw && policy.RawArtifactRetentionDays >= 0)
            days = days >= 0 ? Math.Min(days, policy.RawArtifactRetentionDays) : policy.RawArtifactRetentionDays;
        return days >= 0 && startedAt < DateTimeOffset.UtcNow.AddDays(-days);
    }

    private void RemoveEmptyParents(string? directory)
    {
        var root = Path.GetFullPath(_artifacts.ArtifactRoot).TrimEnd(Path.DirectorySeparatorChar);
        while (!string.IsNullOrWhiteSpace(directory))
        {
            var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase) || !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) break;
            try
            {
                if (Directory.EnumerateFileSystemEntries(full).Any()) break;
                Directory.Delete(full);
            }
            catch { break; }
            directory = Path.GetDirectoryName(full);
        }
    }
}
