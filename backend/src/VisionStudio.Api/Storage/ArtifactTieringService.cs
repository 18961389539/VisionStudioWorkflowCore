using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Storage.EfCore;

namespace VisionStudio.Api;

public sealed record TieringMigrationSummary(
    int MovedToWarm,
    int MovedToCold,
    long BytesMigrated,
    int Failed);

/// <summary>
/// Manages Hot -> Warm -> Cold artifact tiering and transparent cross-tier path resolution.
/// </summary>
public sealed class ArtifactTieringService(
    IVisionStudioDbFactory dbFactory,
    IArtifactObjectStore objectStore,
    IOptionsMonitor<StorageTieringOptions> tieringOptions,
    StorageMaintenanceCoordinator? maintenance = null)
{
    private StorageTieringOptions Options => tieringOptions.CurrentValue;

    public string? ResolveArtifactPath(string relativePath, string? preferredTier = null)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        if (Enum.TryParse<StorageTier>(preferredTier, ignoreCase: true, out var preferred))
        {
            var p = objectStore.TryResolveLocalPath(relativePath, preferred);
            if (p is not null) return p;
        }
        foreach (var tier in new[] { StorageTier.Hot, StorageTier.Warm, StorageTier.Cold })
        {
            var p = objectStore.TryResolveLocalPath(relativePath, tier);
            if (p is not null) return p;
        }
        return null;
    }

    public async Task<TieringMigrationSummary> MigrateAsync(CancellationToken ct = default)
    {
        if (!Options.Enabled)
            return new TieringMigrationSummary(0, 0, 0, 0);

        using var artifactWrite = maintenance?.TryEnterArtifactWrite();
        if (maintenance is not null && artifactWrite is null)
            return new TieringMigrationSummary(0, 0, 0, 0);

        var now = DateTimeOffset.UtcNow;
        var okWarmCutoff = now.AddHours(-Math.Max(1, Options.HotToWarmOkHours));
        var ngWarmCutoff = now.AddDays(-Math.Max(1, Options.PreserveNgAndErrorInHotDays));
        var coldCutoff = now.AddDays(-Math.Max(1, Options.WarmToColdDays));

        var movedToWarm = 0;
        var movedToCold = 0;
        long bytesMigrated = 0;
        var failed = 0;

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Hot -> Warm
        var hotCandidates = await db.RunTraces
            .Where(x => x.StorageTier == "Hot" && (x.HasPreview || x.HasReplayInput || x.HasReplayFrameSet))
            .Select(x => new
            {
                x.RunId,
                x.StartedAt,
                x.Disposition,
                x.PreviewRelativePath,
                x.PreviewBytes,
                x.PreviewSha256,
                x.ReplayRelativePath,
                x.ReplayBytes,
                x.ReplaySha256,
                x.ReplayFrameSetRelativePath,
                x.ReplayFrameSetBytes,
                x.ReplayFrameSetManifestSha256
            })
            .ToListAsync(ct);

        foreach (var item in hotCandidates)
        {
            ct.ThrowIfCancellationRequested();
            var isCritical = string.Equals(item.Disposition, "NG", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(item.Disposition, "ERROR", StringComparison.OrdinalIgnoreCase);
            var eligible = isCritical ? item.StartedAt < ngWarmCutoff : item.StartedAt < okWarmCutoff;
            if (!eligible) continue;

            try
            {
                var movedAny = false;
                if (!string.IsNullOrWhiteSpace(item.PreviewRelativePath)
                    && await objectStore.MoveTierAsync(item.PreviewRelativePath, StorageTier.Hot, StorageTier.Warm, ct))
                {
                    await VerifyMovedFileHashAsync(item.PreviewRelativePath, StorageTier.Warm, item.PreviewSha256, ct);
                    movedAny = true;
                }
                if (!string.IsNullOrWhiteSpace(item.ReplayRelativePath)
                    && await objectStore.MoveTierAsync(item.ReplayRelativePath, StorageTier.Hot, StorageTier.Warm, ct))
                {
                    await VerifyMovedFileHashAsync(item.ReplayRelativePath, StorageTier.Warm, item.ReplaySha256, ct);
                    movedAny = true;
                }
                if (!string.IsNullOrWhiteSpace(item.ReplayFrameSetRelativePath))
                {
                    var bundleDir = Path.GetDirectoryName(item.ReplayFrameSetRelativePath)!;
                    if (await objectStore.MoveTierAsync(bundleDir, StorageTier.Hot, StorageTier.Warm, ct))
                    {
                        await VerifyMovedFileHashAsync(item.ReplayFrameSetRelativePath, StorageTier.Warm, item.ReplayFrameSetManifestSha256, ct);
                        movedAny = true;
                    }
                }

                if (movedAny)
                {
                    await db.RunTraces
                        .Where(x => x.RunId == item.RunId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.StorageTier, "Warm"), ct);
                    movedToWarm++;
                    bytesMigrated += item.PreviewBytes + item.ReplayBytes + item.ReplayFrameSetBytes;
                }
            }
            catch
            {
                failed++;
            }
        }

        // Warm -> Cold
        var warmCandidates = await db.RunTraces
            .Where(x => x.StorageTier == "Warm" && x.StartedAt < coldCutoff &&
                        (x.HasPreview || x.HasReplayInput || x.HasReplayFrameSet))
            .Select(x => new
            {
                x.RunId,
                x.PreviewRelativePath,
                x.PreviewBytes,
                x.PreviewSha256,
                x.ReplayRelativePath,
                x.ReplayBytes,
                x.ReplaySha256,
                x.ReplayFrameSetRelativePath,
                x.ReplayFrameSetBytes,
                x.ReplayFrameSetManifestSha256
            })
            .ToListAsync(ct);

        foreach (var item in warmCandidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var movedAny = false;
                if (!string.IsNullOrWhiteSpace(item.PreviewRelativePath)
                    && await objectStore.MoveTierAsync(item.PreviewRelativePath, StorageTier.Warm, StorageTier.Cold, ct))
                {
                    await VerifyMovedFileHashAsync(item.PreviewRelativePath, StorageTier.Cold, item.PreviewSha256, ct);
                    movedAny = true;
                }
                if (!string.IsNullOrWhiteSpace(item.ReplayRelativePath)
                    && await objectStore.MoveTierAsync(item.ReplayRelativePath, StorageTier.Warm, StorageTier.Cold, ct))
                {
                    await VerifyMovedFileHashAsync(item.ReplayRelativePath, StorageTier.Cold, item.ReplaySha256, ct);
                    movedAny = true;
                }
                if (!string.IsNullOrWhiteSpace(item.ReplayFrameSetRelativePath))
                {
                    var bundleDir = Path.GetDirectoryName(item.ReplayFrameSetRelativePath)!;
                    if (await objectStore.MoveTierAsync(bundleDir, StorageTier.Warm, StorageTier.Cold, ct))
                    {
                        await VerifyMovedFileHashAsync(item.ReplayFrameSetRelativePath, StorageTier.Cold, item.ReplayFrameSetManifestSha256, ct);
                        movedAny = true;
                    }
                }

                if (movedAny)
                {
                    await db.RunTraces
                        .Where(x => x.RunId == item.RunId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.StorageTier, "Cold"), ct);
                    movedToCold++;
                    bytesMigrated += item.PreviewBytes + item.ReplayBytes + item.ReplayFrameSetBytes;
                }
            }
            catch
            {
                failed++;
            }
        }

        return new TieringMigrationSummary(movedToWarm, movedToCold, bytesMigrated, failed);
    }

    private async Task VerifyMovedFileHashAsync(string relativePath, StorageTier targetTier, string? expectedSha256, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256)) return;
        var path = objectStore.TryResolveLocalPath(relativePath, targetTier);
        if (path is null || !File.Exists(path))
            throw new IOException($"Tiered artifact missing after move to {targetTier}: {relativePath}");
        var actual = await TraceRecordHashHelper.ComputeFileSha256Async(path, ct);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Tiered artifact SHA-256 mismatch after move to {targetTier}: {relativePath}");
    }
}
