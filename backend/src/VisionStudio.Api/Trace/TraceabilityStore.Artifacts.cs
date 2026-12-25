using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api;

public sealed partial class TraceabilityStore
{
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
                .Select(x => new { x.RunId, x.StartedAt, x.Disposition, RelativePath = x.PreviewRelativePath! })
                .ToListAsync(ct);

            foreach (var item in artifacts)
            {
                if (!ArtifactExpired(item.StartedAt, item.Disposition)) continue;
                var path = ArtifactPath(item.RelativePath);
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
                .Select(x => new { x.RunId, x.StartedAt, x.Disposition, RelativePath = x.ReplayRelativePath! })
                .ToListAsync(ct);

            foreach (var item in replayArtifacts)
            {
                if (!ArtifactExpired(item.StartedAt, item.Disposition)) continue;
                var path = ArtifactPath(item.RelativePath);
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
                .Select(x => new { x.RunId, x.StartedAt, x.Disposition, RelativePath = x.ReplayFrameSetRelativePath! })
                .ToListAsync(ct);

            foreach (var item in framesetArtifacts)
            {
                if (!ArtifactExpired(item.StartedAt, item.Disposition)) continue;
                var manifestPath = ArtifactPath(item.RelativePath);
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

            if (_retention.MetadataRetentionDays > 0)
            {
                var cutoff = DateTimeOffset.UtcNow.AddDays(-_retention.MetadataRetentionDays);
                var expiredRows = await db.RunTraces
                    .Where(x => x.StartedAt < cutoff && (x.PreviewRelativePath != null || x.ReplayRelativePath != null || x.ReplayFrameSetRelativePath != null))
                    .Select(x => new { x.PreviewRelativePath, x.ReplayRelativePath, x.ReplayFrameSetRelativePath })
                    .ToListAsync(ct);
                foreach (var row in expiredRows)
                {
                    foreach (var relative in new[] { row.PreviewRelativePath, row.ReplayRelativePath })
                    {
                        if (string.IsNullOrWhiteSpace(relative)) continue;
                        var path = ArtifactPath(relative);
                        try { if (File.Exists(path)) File.Delete(path); RemoveEmptyParents(Path.GetDirectoryName(path)); } catch { /* 过期附件删除失败：下一轮清理重试 */ }
                    }
                    if (!string.IsNullOrWhiteSpace(row.ReplayFrameSetRelativePath))
                    {
                        var manifestPath = ArtifactPath(row.ReplayFrameSetRelativePath);
                        var bundleDirectory = Path.GetDirectoryName(manifestPath)!;
                        try
                        {
                            if (Directory.Exists(bundleDirectory)) Directory.Delete(bundleDirectory, true);
                            RemoveEmptyParents(Path.GetDirectoryName(bundleDirectory));
                        }
                        catch { /* 过期附件删除失败：下一轮清理重试 */ }
                    }
                }
                changed += await db.RunTraces.Where(x => x.StartedAt < cutoff).ExecuteDeleteAsync(ct);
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

    private async Task<RunTraceRecord> PersistReplayFrameSetAsync(
        RunTraceRecord record,
        ReplayFrameSetArtifact replay,
        DateTimeOffset startedAt,
        CancellationToken ct)
    {
        if (replay.Frames.Count is < 1 or > ReplayFrameSetManifest.MaxFrames) return record;
        var cameraOrder = replay.CameraOrder is { Count: > 0 } && replay.CameraOrder.Count == replay.Frames.Count
            ? replay.CameraOrder.ToArray()
            : replay.Frames.Select(frame => frame.CameraId).ToArray();
        if (!cameraOrder.SequenceEqual(replay.Frames.Select(frame => frame.CameraId), StringComparer.OrdinalIgnoreCase))
        {
            var mismatchNote = "FrameSet replay input skipped: camera order does not match persisted frame order.";
            await AppendTraceNoteAsync(record.RunId, mismatchNote);
            return record with { Note = string.IsNullOrWhiteSpace(record.Note) ? mismatchNote : record.Note + " | " + mismatchNote };
        }

        var entries = new ReplayFrameSetFrameEntry[replay.Frames.Count];
        long frameBytes = 0;
        for (var i = 0; i < replay.Frames.Count; i++)
        {
            var frame = replay.Frames[i];
            if (frame.Png.Length == 0) return record;
            var safeCamera = Sanitize(frame.CameraId);
            if (string.IsNullOrWhiteSpace(safeCamera)) safeCamera = "camera";
            entries[i] = new ReplayFrameSetFrameEntry(
                frame.CameraId,
                frame.Sequence,
                frame.HostTimestamp,
                frame.DeviceTimestampNs,
                frame.TriggerId,
                frame.PixelFormat,
                frame.Width,
                frame.Height,
                $"frames/{i:D4}-{safeCamera}.png",
                Convert.ToHexString(SHA256.HashData(frame.Png)).ToLowerInvariant());
            frameBytes += frame.Png.LongLength;
        }

        ReplayFrameSetManifest manifest;
        string manifestJson;
        try
        {
            manifest = new ReplayFrameSetManifest(
                ReplayFrameSetManifest.CurrentVersion,
                replay.GroupId,
                replay.TimestampBasis,
                replay.TriggerSkewUs,
                replay.WithinTolerance,
                cameraOrder,
                entries);
            manifestJson = manifest.ToJson();
            _ = ReplayFrameSetManifest.Parse(manifestJson);
        }
        catch (Exception ex)
        {
            var invalidNote = $"FrameSet replay manifest rejected: {ex.Message}";
            await AppendTraceNoteAsync(record.RunId, invalidNote);
            return record with { Note = string.IsNullOrWhiteSpace(record.Note) ? invalidNote : record.Note + " | " + invalidNote };
        }

        var totalBytes = frameBytes + System.Text.Encoding.UTF8.GetByteCount(manifestJson);
        if (_capacity is not null && !_capacity.CanPersistArtifact(totalBytes)) return record;
        var capacityReservation = _capacity is not null ? totalBytes : 0L;

        using var artifactWrite = _maintenance?.TryEnterArtifactWrite();
        if (_maintenance is not null && artifactWrite is null)
        {
            const string snapshotNote = "FrameSet replay input skipped because a storage backup snapshot is in progress.";
            Interlocked.Increment(ref _snapshotSkippedReplays);
            await AppendTraceNoteAsync(record.RunId, snapshotNote);
            if (capacityReservation > 0) _capacity?.ReleaseArtifactReservation(capacityReservation);
            return record with { Note = string.IsNullOrWhiteSpace(record.Note) ? snapshotNote : record.Note + " | " + snapshotNote };
        }

        var relative = ReplayFrameSetRelativePath(startedAt, record.RunId);
        var manifestPath = ArtifactPath(relative);
        var finalDirectory = Path.GetDirectoryName(manifestPath)!;
        var stagingDirectory = finalDirectory + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.Combine(stagingDirectory, "frames"));
            for (var i = 0; i < replay.Frames.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var framePath = Path.Combine(stagingDirectory, entries[i].Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(framePath)!);
                await File.WriteAllBytesAsync(framePath, replay.Frames[i].Png, ct);
            }
            await File.WriteAllTextAsync(Path.Combine(stagingDirectory, "manifest.json"), manifestJson, ct);
            if (Directory.Exists(finalDirectory)) Directory.Delete(finalDirectory, true);
            Directory.Move(stagingDirectory, finalDirectory);

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.RunTraces
                .Where(x => x.RunId == record.RunId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.HasReplayFrameSet, true)
                    .SetProperty(x => x.ReplayFrameSetRelativePath, relative)
                    .SetProperty(x => x.ReplayFrameSetBytes, totalBytes)
                    .SetProperty(x => x.ReplayFrameSetSourceNodeId, replay.SourceNodeId), ct);
            return record with { HasReplayFrameSet = true, ReplayFrameSetSourceNodeId = replay.SourceNodeId };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or DbUpdateException)
        {
            try { if (Directory.Exists(finalDirectory)) Directory.Delete(finalDirectory, true); } catch { /* 回放残留目录清理失败：已记录持久化失败备注 */ }
            var note = $"FrameSet replay input persistence failed: {ex.Message}";
            await AppendTraceNoteAsync(record.RunId, note);
            return record with { Note = string.IsNullOrWhiteSpace(record.Note) ? note : record.Note + " | " + note };
        }
        finally
        {
            try { if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, true); } catch { /* 临时回放目录清理失败：不影响主流程 */ }
            if (capacityReservation > 0) _capacity?.ReleaseArtifactReservation(capacityReservation);
        }
    }

    private bool ShouldPersistPreview(string runId, string disposition)
        => RunArtifactSampling.Include(runId, disposition, _retention.OkPreviewSampleEvery);

    private bool ShouldPersistReplayInput(string runId, string disposition, string source)
        => source.Equals("ProductionRuntime", StringComparison.OrdinalIgnoreCase)
            ? RunArtifactSampling.Include(runId, disposition, _retention.OkReplaySampleEvery, replay: true)
            : true;

    public RunArtifactOptions GetArtifactOptions(long maxRawBytes, long? maxFrameSetRawBytes = null)
        => new(DeferEncoding: true, PreviewSampleEvery: _retention.OkPreviewSampleEvery,
            ReplaySampleEvery: _retention.OkReplaySampleEvery, MaxRawBytes: maxRawBytes,
            MaxFrameSetRawBytes: maxFrameSetRawBytes ?? 256L * 1024 * 1024);

    private async Task<RunTraceRecord> PersistReplayInputAsync(RunTraceRecord record, ReplayInputArtifact replay, DateTimeOffset startedAt, CancellationToken ct)
    {
        if (_capacity is not null && !_capacity.CanPersistArtifact(replay.Png.LongLength)) return record;
        var capacityReservation = _capacity is not null ? replay.Png.LongLength : 0L;

        using var artifactWrite = _maintenance?.TryEnterArtifactWrite();
        if (_maintenance is not null && artifactWrite is null)
        {
            const string snapshotNote = "Replay input skipped because a storage backup snapshot is in progress.";
            Interlocked.Increment(ref _snapshotSkippedReplays);
            await AppendTraceNoteAsync(record.RunId, snapshotNote);
            if (capacityReservation > 0) _capacity?.ReleaseArtifactReservation(capacityReservation);
            return record with { Note = string.IsNullOrWhiteSpace(record.Note) ? snapshotNote : record.Note + " | " + snapshotNote };
        }

        var relative = ReplayRelativePath(startedAt, record.RunId);
        var absolute = ArtifactPath(relative);
        string? temp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            temp = absolute + $".{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temp, replay.Png, ct);
            File.Move(temp, absolute, true);
            temp = null;

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.RunTraces
                .Where(x => x.RunId == record.RunId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.HasReplayInput, true)
                    .SetProperty(x => x.ReplayRelativePath, relative)
                    .SetProperty(x => x.ReplayBytes, replay.Png.LongLength)
                    .SetProperty(x => x.ReplaySourceNodeId, replay.SourceNodeId), ct);
            return record with { HasReplayInput = true, ReplaySourceNodeId = replay.SourceNodeId };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or DbUpdateException)
        {
            try { if (File.Exists(absolute)) File.Delete(absolute); } catch { /* 回放残留文件清理失败：已记录持久化失败备注 */ }
            var note = $"Replay input persistence failed: {ex.Message}";
            await AppendTraceNoteAsync(record.RunId, note);
            return record with { Note = string.IsNullOrWhiteSpace(record.Note) ? note : record.Note + " | " + note };
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(temp))
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 临时回放文件清理失败：不影响主流程 */ }
            }
            if (capacityReservation > 0) _capacity?.ReleaseArtifactReservation(capacityReservation);
        }
    }

    private bool ArtifactExpired(DateTimeOffset startedAt, string disposition)
    {
        var days = disposition.ToUpperInvariant() switch
        {
            "NG" => _retention.NgArtifactRetentionDays,
            "ERROR" => _retention.ErrorArtifactRetentionDays,
            "REVIEW" => _retention.ReviewArtifactRetentionDays,
            _ => _retention.OkArtifactRetentionDays
        };
        return days >= 0 && startedAt < DateTimeOffset.UtcNow.AddDays(-days);
    }

    private string PreviewRelativePath(DateTimeOffset at, string runId)
        => Path.Combine("traces", at.UtcDateTime.ToString("yyyy-MM-dd"), Sanitize(runId), "preview.jpg");

    private string ReplayRelativePath(DateTimeOffset at, string runId)
        => Path.Combine("traces", at.UtcDateTime.ToString("yyyy-MM-dd"), Sanitize(runId), "replay-input.png");

    private string ReplayFrameSetRelativePath(DateTimeOffset at, string runId)
        => Path.Combine("traces", at.UtcDateTime.ToString("yyyy-MM-dd"), Sanitize(runId), "replay-frameset", "manifest.json");

    private string ArtifactPath(string relative)
    {
        var path = Path.GetFullPath(Path.Combine(_artifactRoot, relative));
        var root = Path.GetFullPath(_artifactRoot) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Artifact path escaped storage root.");
        return path;
    }

    private void RemoveEmptyParents(string? directory)
    {
        var root = Path.GetFullPath(_artifactRoot).TrimEnd(Path.DirectorySeparatorChar);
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
