using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api;

internal sealed class TraceArtifactStore
{
    private readonly IVisionStudioDbFactory _dbFactory;
    private readonly string _artifactRoot;
    private readonly IOptionsMonitor<TraceRetentionOptions> _retentionMonitor;
    private readonly StorageCapacityService? _capacity;
    private readonly StorageMaintenanceCoordinator? _maintenance;

    private long _snapshotSkippedPreviews;
    private long _snapshotSkippedReplays;

    public TraceArtifactStore(
        IVisionStudioDbFactory dbFactory,
        string artifactRoot,
        IOptionsMonitor<TraceRetentionOptions> retentionMonitor,
        StorageCapacityService? capacity,
        StorageMaintenanceCoordinator? maintenance)
    {
        _dbFactory = dbFactory;
        _artifactRoot = artifactRoot;
        _retentionMonitor = retentionMonitor;
        _capacity = capacity;
        _maintenance = maintenance;
    }

    private TraceRetentionOptions Retention => _retentionMonitor.CurrentValue;

    public string ArtifactRoot => _artifactRoot;
    public long SnapshotSkippedPreviews => Interlocked.Read(ref _snapshotSkippedPreviews);
    public long SnapshotSkippedReplays => Interlocked.Read(ref _snapshotSkippedReplays);

    public bool ShouldPersistPreview(string runId, string disposition)
        => RunArtifactSampling.Include(runId, disposition, Retention.OkPreviewSampleEvery);

    private static bool IsCriticalDisposition(string? disposition)
        => string.Equals(disposition, "NG", StringComparison.OrdinalIgnoreCase)
        || string.Equals(disposition, "ERROR", StringComparison.OrdinalIgnoreCase);

    public bool ShouldPersistReplayInput(string runId, string disposition, string source)
        => source.Equals("ProductionRuntime", StringComparison.OrdinalIgnoreCase)
            ? RunArtifactSampling.Include(runId, disposition, Retention.OkReplaySampleEvery, replay: true)
            : true;

    public RunArtifactOptions GetArtifactOptions(long maxRawBytes, long? maxFrameSetRawBytes = null)
        => new(DeferEncoding: true, PreviewSampleEvery: Retention.OkPreviewSampleEvery,
            ReplaySampleEvery: Retention.OkReplaySampleEvery, MaxRawBytes: maxRawBytes,
            MaxFrameSetRawBytes: maxFrameSetRawBytes ?? 256L * 1024 * 1024);

    public async Task<RunTraceRecord> PersistPreviewAsync(
        RunTraceRecord record,
        byte[] jpeg,
        DateTimeOffset startedAt,
        CancellationToken ct)
    {
        if (_capacity is not null && !_capacity.CanPersistArtifact(jpeg.LongLength, IsCriticalDisposition(record.Disposition)))
        {
            const string capacityNote = "Preview artifact skipped because storage capacity guard is active.";
            await AppendTraceNoteAsync(record.RunId, capacityNote);
            return record with { Note = capacityNote };
        }

        var capacityReservation = _capacity is not null ? jpeg.LongLength : 0L;
        var previewRelativePath = PreviewRelativePath(startedAt, record.RunId);
        var absolute = ArtifactPath(previewRelativePath);
        string? temp = null;

        using var artifactWrite = _maintenance?.TryEnterArtifactWrite();
        if (_maintenance is not null && artifactWrite is null)
        {
            const string snapshotNote = "Preview artifact skipped because a storage backup snapshot is in progress.";
            Interlocked.Increment(ref _snapshotSkippedPreviews);
            await AppendTraceNoteAsync(record.RunId, snapshotNote);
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

            var previewSha256 = TraceRecordHashHelper.ComputeFileSha256(jpeg);
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.RunTraces
                .Where(x => x.RunId == record.RunId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.HasPreview, true)
                    .SetProperty(x => x.PreviewRelativePath, previewRelativePath)
                    .SetProperty(x => x.PreviewBytes, jpeg.LongLength)
                    .SetProperty(x => x.PreviewSha256, previewSha256), ct);
            await TraceIntegrityService.RecomputeAndPersistRecordHashAsync(db, record.RunId, ct);
            return record with { HasPreview = true, PreviewSha256 = previewSha256 };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or DbUpdateException)
        {
            try { if (File.Exists(absolute)) File.Delete(absolute); } catch { /* 预览残留文件清理失败：已记录持久化失败备注 */ }
            var note = $"Preview artifact persistence failed: {ex.Message}";
            await AppendTraceNoteAsync(record.RunId, note);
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

    public async Task<RunTraceRecord> PersistReplayInputAsync(
        RunTraceRecord record,
        ReplayInputArtifact replay,
        DateTimeOffset startedAt,
        CancellationToken ct)
    {
        if (_capacity is not null && !_capacity.CanPersistArtifact(replay.Png.LongLength, IsCriticalDisposition(record.Disposition))) return record;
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

            var replaySha256 = TraceRecordHashHelper.ComputeFileSha256(replay.Png);
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.RunTraces
                .Where(x => x.RunId == record.RunId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.HasReplayInput, true)
                    .SetProperty(x => x.ReplayRelativePath, relative)
                    .SetProperty(x => x.ReplayBytes, replay.Png.LongLength)
                    .SetProperty(x => x.ReplaySourceNodeId, replay.SourceNodeId)
                    .SetProperty(x => x.ReplaySha256, replaySha256), ct);
            await TraceIntegrityService.RecomputeAndPersistRecordHashAsync(db, record.RunId, ct);
            return record with { HasReplayInput = true, ReplaySourceNodeId = replay.SourceNodeId, ReplaySha256 = replaySha256 };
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

    public async Task<RunTraceRecord> PersistReplayFrameSetAsync(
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
            var nodeParameters = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(replay.SourceNodeId))
                nodeParameters["sourceNodeId"] = replay.SourceNodeId;
            nodeParameters["timestampBasis"] = replay.TimestampBasis;
            nodeParameters["triggerSkewUs"] = replay.TriggerSkewUs.ToString(System.Globalization.CultureInfo.InvariantCulture);

            var metadata = new ReplayFrameSetMetadata(
                VisionStudioVersion: StorageBackupService.VisionStudioVersion(),
                JobId: record.JobId,
                JobVersion: record.JobVersion,
                StationId: record.StationId,
                ProductCode: record.ProductCode,
                WorkflowId: record.WorkflowId,
                WorkflowHash: record.WorkflowHash,
                DependencyManifestHash: record.DependencyManifestHash,
                NodeParameters: nodeParameters,
                Environment: new ReplayFrameSetEnvironmentInfo(
                    OsDescription: System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                    RuntimeVersion: System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                    MachineName: Environment.MachineName,
                    HostVersion: StorageBackupService.VisionStudioVersion()),
                CapturedAt: startedAt);

            manifest = new ReplayFrameSetManifest(
                ReplayFrameSetManifest.CurrentVersion,
                replay.GroupId,
                replay.TimestampBasis,
                replay.TriggerSkewUs,
                replay.WithinTolerance,
                cameraOrder,
                entries,
                metadata);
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
        if (_capacity is not null && !_capacity.CanPersistArtifact(totalBytes, IsCriticalDisposition(record.Disposition))) return record;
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

            var manifestSha256 = TraceRecordHashHelper.ComputeFileSha256(System.Text.Encoding.UTF8.GetBytes(manifestJson));
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.RunTraces
                .Where(x => x.RunId == record.RunId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.HasReplayFrameSet, true)
                    .SetProperty(x => x.ReplayFrameSetRelativePath, relative)
                    .SetProperty(x => x.ReplayFrameSetBytes, totalBytes)
                    .SetProperty(x => x.ReplayFrameSetSourceNodeId, replay.SourceNodeId)
                    .SetProperty(x => x.ReplayFrameSetManifestSha256, manifestSha256), ct);
            await TraceIntegrityService.RecomputeAndPersistRecordHashAsync(db, record.RunId, ct);
            return record with { HasReplayFrameSet = true, ReplayFrameSetSourceNodeId = replay.SourceNodeId, ReplayFrameSetManifestSha256 = manifestSha256 };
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

    public string ArtifactPath(string relative)
    {
        var path = Path.GetFullPath(Path.Combine(_artifactRoot, relative));
        var root = Path.GetFullPath(_artifactRoot) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Artifact path escaped storage root.");
        return path;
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

    private string PreviewRelativePath(DateTimeOffset at, string runId)
        => Path.Combine("traces", at.UtcDateTime.ToString("yyyy-MM-dd"), Sanitize(runId), "preview.jpg");

    private string ReplayRelativePath(DateTimeOffset at, string runId)
        => Path.Combine("traces", at.UtcDateTime.ToString("yyyy-MM-dd"), Sanitize(runId), "replay-input.png");

    private string ReplayFrameSetRelativePath(DateTimeOffset at, string runId)
        => Path.Combine("traces", at.UtcDateTime.ToString("yyyy-MM-dd"), Sanitize(runId), "replay-frameset", "manifest.json");

    private static string Sanitize(string id) => string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
}
