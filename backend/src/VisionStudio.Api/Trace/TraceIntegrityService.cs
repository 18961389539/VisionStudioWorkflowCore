using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api;

public sealed record TraceIntegrityVerifyRequest(
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Limit = 500,
    bool ScanOrphanArtifacts = true);

public sealed record RunIntegrityIssue(
    string Code,
    string Severity,
    string Message);

public sealed record RunIntegrityReport(
    string RunId,
    bool IsValid,
    bool RecordHashPresent,
    bool RecordHashValid,
    bool PreviewValid,
    bool ReplayValid,
    bool ReplayFrameSetValid,
    string StorageTier,
    IReadOnlyList<RunIntegrityIssue> Issues);

public sealed record TraceIntegrityBatchReport(
    DateTimeOffset CheckedAt,
    int CheckedCount,
    int ValidCount,
    int InvalidCount,
    int MissingRecordHashCount,
    int BrokenArtifactLinksCount,
    int HashMismatchCount,
    int OrphanArtifactCount,
    IReadOnlyList<RunIntegrityReport> FailedRuns,
    IReadOnlyList<string> OrphanArtifactPaths);

public static class TraceRecordHashHelper
{
    public static string ComputeFileSha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    public static string ComputeRecordSha256(RunTraceEntity e)
    {
        var sb = new StringBuilder(512);
        sb.Append("v1|")
          .Append(e.RunId).Append('|')
          .Append(e.StartedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)).Append('|')
          .Append(e.Source).Append('|')
          .Append(e.JobId ?? string.Empty).Append('|')
          .Append(e.JobVersion?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append('|')
          .Append(e.WorkflowId).Append('|')
          .Append(e.WorkflowName).Append('|')
          .Append(e.WorkflowHash ?? string.Empty).Append('|')
          .Append(e.DependencyManifestHash ?? string.Empty).Append('|')
          .Append(e.ExecutionStatus).Append('|')
          .Append(e.InitialDisposition ?? string.Empty).Append('|')
          .Append(e.Disposition).Append('|')
          .Append(e.TotalDurationMs.ToString("R", CultureInfo.InvariantCulture)).Append('|')
          .Append(e.NodeCount.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(e.OverlayCount.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(e.ErrorCode ?? string.Empty).Append('|')
          .Append(e.Error ?? string.Empty).Append('|')
          .Append(e.StationId ?? string.Empty).Append('|')
          .Append(e.ProductCode ?? string.Empty).Append('|')
          .Append(e.NodeReportsJson).Append('|')
          .Append(e.OverlaysJson).Append('|')
          .Append(e.ReviewHistoryJson).Append('|')
          .Append(e.PreviewSha256 ?? string.Empty).Append('|')
          .Append(e.ReplaySha256 ?? string.Empty).Append('|')
          .Append(e.ReplayFrameSetManifestSha256 ?? string.Empty);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }
}

/// <summary>
/// Verifies database record integrity hashes, run-to-image artifact associations (across Hot/Warm/Cold tiers),
/// and orphan artifact files on disk.
/// </summary>
public sealed class TraceIntegrityService(
    IVisionStudioDbFactory dbFactory,
    ArtifactTieringService tiering,
    IArtifactObjectStore objectStore)
{
    public async Task<RunIntegrityReport> VerifyRunAsync(string runId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.RunTraces.AsNoTracking().FirstOrDefaultAsync(x => x.RunId == runId, ct);
        if (entity is null)
            throw new ApiNotFoundException($"Trace '{runId}' was not found.");
        return await VerifyEntityAsync(entity, ct);
    }

    public async Task<TraceIntegrityBatchReport> VerifyBatchAsync(TraceIntegrityVerifyRequest? request = null, CancellationToken ct = default)
    {
        var req = request ?? new TraceIntegrityVerifyRequest();
        var limit = Math.Clamp(req.Limit, 1, 5000);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.RunTraces.AsNoTracking();
        if (req.From is { } from) query = query.Where(x => x.StartedAt >= from);
        if (req.To is { } to) query = query.Where(x => x.StartedAt <= to);

        var rows = await query
            .OrderByDescending(x => x.StartedAt)
            .Take(limit)
            .ToListAsync(ct);

        var failed = new List<RunIntegrityReport>();
        var validCount = 0;
        var missingHashCount = 0;
        var brokenLinksCount = 0;
        var hashMismatchCount = 0;

        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var report = await VerifyEntityAsync(row, ct);
            if (!report.RecordHashPresent) missingHashCount++;
            if (report.IsValid)
            {
                validCount++;
            }
            else
            {
                failed.Add(report);
                if (report.Issues.Any(i => i.Code is "PREVIEW_MISSING" or "REPLAY_MISSING" or "FRAMESET_MISSING" or "FRAMESET_FRAME_MISSING"))
                    brokenLinksCount++;
                if (report.Issues.Any(i => i.Code.EndsWith("HASH_MISMATCH", StringComparison.Ordinal) || i.Code == "RECORD_HASH_MISMATCH"))
                    hashMismatchCount++;
            }
        }

        var orphans = req.ScanOrphanArtifacts
            ? await ScanOrphanArtifactsAsync(db, ct)
            : [];

        return new TraceIntegrityBatchReport(
            DateTimeOffset.UtcNow,
            rows.Count,
            validCount,
            failed.Count,
            missingHashCount,
            brokenLinksCount,
            hashMismatchCount,
            orphans.Count,
            failed,
            orphans);
    }

    internal static async Task RecomputeAndPersistRecordHashAsync(VisionStudioDbContext db, string runId, CancellationToken ct)
    {
        var entity = await db.RunTraces.AsTracking().FirstOrDefaultAsync(x => x.RunId == runId, ct);
        if (entity is null) return;
        entity.RecordSha256 = TraceRecordHashHelper.ComputeRecordSha256(entity);
        await db.SaveChangesAsync(ct);
    }

    private async Task<RunIntegrityReport> VerifyEntityAsync(RunTraceEntity e, CancellationToken ct)
    {
        var issues = new List<RunIntegrityIssue>();

        var hashPresent = !string.IsNullOrWhiteSpace(e.RecordSha256);
        var recordHashValid = true;
        if (!hashPresent)
        {
            issues.Add(new RunIntegrityIssue("RECORD_HASH_MISSING", "Warning", "RecordSha256 is not populated (legacy row)."));
        }
        else
        {
            var expected = TraceRecordHashHelper.ComputeRecordSha256(e);
            if (!string.Equals(expected, e.RecordSha256, StringComparison.OrdinalIgnoreCase))
            {
                recordHashValid = false;
                issues.Add(new RunIntegrityIssue("RECORD_HASH_MISMATCH", "Error", "Database record hash does not match canonical payload."));
            }
        }

        // If archived & purged from local tiers, artifacts are expected to live in ArchiveLocation rather than local disk
        var purgedToArchive = string.Equals(e.StorageTier, "Cold", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(e.ArchiveLocation)
            && !e.HasPreview && !e.HasReplayInput && !e.HasReplayFrameSet;

        var previewValid = true;
        if (e.HasPreview && !purgedToArchive)
        {
            if (string.IsNullOrWhiteSpace(e.PreviewRelativePath))
            {
                previewValid = false;
                issues.Add(new RunIntegrityIssue("PREVIEW_PATH_EMPTY", "Error", "HasPreview=true but PreviewRelativePath is empty."));
            }
            else
            {
                var path = tiering.ResolveArtifactPath(e.PreviewRelativePath, e.StorageTier);
                if (path is null || !File.Exists(path))
                {
                    previewValid = false;
                    issues.Add(new RunIntegrityIssue("PREVIEW_MISSING", "Error", $"Preview file missing: {e.PreviewRelativePath}"));
                }
                else
                {
                    var len = new FileInfo(path).Length;
                    if (e.PreviewBytes > 0 && len != e.PreviewBytes)
                    {
                        previewValid = false;
                        issues.Add(new RunIntegrityIssue("PREVIEW_SIZE_MISMATCH", "Error", $"Preview size mismatch: expected {e.PreviewBytes}, actual {len}."));
                    }
                    if (!string.IsNullOrWhiteSpace(e.PreviewSha256))
                    {
                        var sha = await TraceRecordHashHelper.ComputeFileSha256Async(path, ct);
                        if (!string.Equals(sha, e.PreviewSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            previewValid = false;
                            issues.Add(new RunIntegrityIssue("PREVIEW_HASH_MISMATCH", "Error", "Preview file SHA-256 mismatch."));
                        }
                    }
                }
            }
        }

        var replayValid = true;
        if (e.HasReplayInput && !purgedToArchive)
        {
            if (string.IsNullOrWhiteSpace(e.ReplayRelativePath))
            {
                replayValid = false;
                issues.Add(new RunIntegrityIssue("REPLAY_PATH_EMPTY", "Error", "HasReplayInput=true but ReplayRelativePath is empty."));
            }
            else
            {
                var path = tiering.ResolveArtifactPath(e.ReplayRelativePath, e.StorageTier);
                if (path is null || !File.Exists(path))
                {
                    replayValid = false;
                    issues.Add(new RunIntegrityIssue("REPLAY_MISSING", "Error", $"Replay file missing: {e.ReplayRelativePath}"));
                }
                else
                {
                    var len = new FileInfo(path).Length;
                    if (e.ReplayBytes > 0 && len != e.ReplayBytes)
                    {
                        replayValid = false;
                        issues.Add(new RunIntegrityIssue("REPLAY_SIZE_MISMATCH", "Error", $"Replay size mismatch: expected {e.ReplayBytes}, actual {len}."));
                    }
                    if (!string.IsNullOrWhiteSpace(e.ReplaySha256))
                    {
                        var sha = await TraceRecordHashHelper.ComputeFileSha256Async(path, ct);
                        if (!string.Equals(sha, e.ReplaySha256, StringComparison.OrdinalIgnoreCase))
                        {
                            replayValid = false;
                            issues.Add(new RunIntegrityIssue("REPLAY_HASH_MISMATCH", "Error", "Replay file SHA-256 mismatch."));
                        }
                    }
                }
            }
        }

        var frameSetValid = true;
        if (e.HasReplayFrameSet && !purgedToArchive)
        {
            if (string.IsNullOrWhiteSpace(e.ReplayFrameSetRelativePath))
            {
                frameSetValid = false;
                issues.Add(new RunIntegrityIssue("FRAMESET_PATH_EMPTY", "Error", "HasReplayFrameSet=true but ReplayFrameSetRelativePath is empty."));
            }
            else
            {
                var manifestPath = tiering.ResolveArtifactPath(e.ReplayFrameSetRelativePath, e.StorageTier);
                if (manifestPath is null || !File.Exists(manifestPath))
                {
                    frameSetValid = false;
                    issues.Add(new RunIntegrityIssue("FRAMESET_MISSING", "Error", $"FrameSet manifest missing: {e.ReplayFrameSetRelativePath}"));
                }
                else
                {
                    var manifestText = await File.ReadAllTextAsync(manifestPath, ct);
                    if (!string.IsNullOrWhiteSpace(e.ReplayFrameSetManifestSha256))
                    {
                        var sha = TraceRecordHashHelper.ComputeFileSha256(Encoding.UTF8.GetBytes(manifestText));
                        if (!string.Equals(sha, e.ReplayFrameSetManifestSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            frameSetValid = false;
                            issues.Add(new RunIntegrityIssue("FRAMESET_HASH_MISMATCH", "Error", "FrameSet manifest SHA-256 mismatch."));
                        }
                    }

                    try
                    {
                        var manifest = ReplayFrameSetManifest.Parse(manifestText);
                        var bundleDir = Path.GetDirectoryName(manifestPath)!;
                        foreach (var frame in manifest.Frames)
                        {
                            var framePath = Path.Combine(bundleDir, frame.Path.Replace('/', Path.DirectorySeparatorChar));
                            if (!File.Exists(framePath))
                            {
                                frameSetValid = false;
                                issues.Add(new RunIntegrityIssue("FRAMESET_FRAME_MISSING", "Error", $"FrameSet frame missing: {frame.Path}"));
                            }
                            else if (!string.IsNullOrWhiteSpace(frame.Sha256))
                            {
                                var frameSha = await TraceRecordHashHelper.ComputeFileSha256Async(framePath, ct);
                                if (!string.Equals(frameSha, frame.Sha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    frameSetValid = false;
                                    issues.Add(new RunIntegrityIssue("FRAMESET_FRAME_HASH_MISMATCH", "Error", $"FrameSet frame SHA-256 mismatch: {frame.Path}"));
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        frameSetValid = false;
                        issues.Add(new RunIntegrityIssue("FRAMESET_MANIFEST_INVALID", "Error", $"FrameSet manifest parse failed: {ex.Message}"));
                    }
                }
            }
        }

        var isValid = recordHashValid && previewValid && replayValid && frameSetValid;
        return new RunIntegrityReport(
            e.RunId,
            isValid,
            hashPresent,
            recordHashValid,
            previewValid,
            replayValid,
            frameSetValid,
            string.IsNullOrWhiteSpace(e.StorageTier) ? "Hot" : e.StorageTier,
            issues);
    }

    private async Task<List<string>> ScanOrphanArtifactsAsync(VisionStudioDbContext db, CancellationToken ct)
    {
        if (objectStore is not LocalFilesystemArtifactObjectStore localStore)
            return [];

        var knownPreviews = await db.RunTraces.Where(x => x.PreviewRelativePath != null).Select(x => x.PreviewRelativePath!).ToListAsync(ct);
        var knownReplays = await db.RunTraces.Where(x => x.ReplayRelativePath != null).Select(x => x.ReplayRelativePath!).ToListAsync(ct);
        var knownFrameSets = await db.RunTraces.Where(x => x.ReplayFrameSetRelativePath != null).Select(x => x.ReplayFrameSetRelativePath!).ToListAsync(ct);

        var knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in knownPreviews) knownPaths.Add(p.Replace('\\', '/'));
        foreach (var p in knownReplays) knownPaths.Add(p.Replace('\\', '/'));
        var knownFrameSetDirs = new HashSet<string>(
            knownFrameSets.Select(p => (Path.GetDirectoryName(p) ?? string.Empty).Replace('\\', '/')),
            StringComparer.OrdinalIgnoreCase);

        var orphans = new List<string>();
        foreach (var tier in new[] { StorageTier.Hot, StorageTier.Warm, StorageTier.Cold })
        {
            var root = localStore.GetTierRoot(tier);
            if (!Directory.Exists(root)) continue;
            foreach (var file in EnumerateFilesExplicit(root))
            {
                ct.ThrowIfCancellationRequested();
                if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (knownPaths.Contains(rel)) continue;
                var inKnownFrameSet = knownFrameSetDirs.Any(dir => !string.IsNullOrEmpty(dir) && rel.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase));
                if (!inKnownFrameSet)
                {
                    orphans.Add($"{tier}:{rel}");
                    if (orphans.Count >= 200) return orphans;
                }
            }
        }
        return orphans;
    }

    private static IEnumerable<string> EnumerateFilesExplicit(string root)
    {
        if (!Directory.Exists(root)) yield break;
        var dirs = new Stack<string>();
        dirs.Push(root);
        while (dirs.Count > 0)
        {
            var dir = dirs.Pop();
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                yield return file;
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly))
                dirs.Push(sub);
        }
    }
}
