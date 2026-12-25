using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;

namespace VisionStudio.Api;

public sealed record TraceExportRequest(
    TraceQuery? Filter = null,
    bool IncludeArtifacts = true,
    bool MarkAsArchived = false,
    bool PurgeLocalArtifactsAfterArchive = false,
    bool Redact = false,
    string? ExportMode = null,
    int MaxRecords = 5000);

public sealed record TraceSingleRunExportRequest(
    bool IncludeArtifacts = true,
    bool Redact = false);

public sealed record TraceArchiveDescriptor(
    string ArchiveId,
    DateTimeOffset CreatedAt,
    int TraceCount,
    long ArchiveBytes,
    bool IncludesArtifacts,
    bool MarkedArchived,
    string Sha256,
    string RelativePath,
    bool Redacted = false,
    string? ExportMode = null);

public sealed record TraceArchiveManifest(
    int FormatVersion,
    string ArchiveId,
    DateTimeOffset CreatedAt,
    int TraceCount,
    bool IncludesArtifacts,
    IReadOnlyDictionary<string, string> EntrySha256,
    bool Redacted = false,
    string? ExportMode = null);

public sealed record TraceArchiveVerificationReport(
    string ArchiveId,
    bool IsValid,
    string ArchiveSha256,
    int VerifiedEntries,
    int FailedEntries,
    IReadOnlyList<string> Errors);

/// <summary>
/// Exports and archives traceability records and their associated artifacts into self-contained .vsarchive bundles.
/// </summary>
public sealed class TraceArchiveService
{
    public const int ArchiveFormatVersion = 1;
    private readonly IVisionStudioDbFactory _dbFactory;
    private readonly TraceabilityStore _traces;
    private readonly ArtifactTieringService _tiering;
    private readonly IExternalTraceSink _externalSink;
    private readonly string _archiveRoot;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly JsonSerializerOptions _manifestJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public TraceArchiveService(
        IVisionStudioDbFactory dbFactory,
        TraceabilityStore traces,
        ArtifactTieringService tiering,
        IExternalTraceSink externalSink)
    {
        _dbFactory = dbFactory;
        _traces = traces;
        _tiering = tiering;
        _externalSink = externalSink;
        _archiveRoot = Path.Combine(dbFactory.Database.DataRoot, "archives");
        Directory.CreateDirectory(_archiveRoot);
    }

    public async Task<TraceArchiveDescriptor> ExportOrArchiveAsync(TraceExportRequest request, CancellationToken ct = default)
    {
        var baseFilter = request.Filter ?? new TraceQuery(Offset: 0, Limit: 1000, IncludeReports: true);
        var mode = string.IsNullOrWhiteSpace(request.ExportMode) ? null : request.ExportMode.Trim();
        if (string.Equals(mode, "NgOnly", StringComparison.OrdinalIgnoreCase))
            baseFilter = baseFilter with { Disposition = "NG" };

        var maxRecords = Math.Clamp(request.MaxRecords, 1, 50000);
        var collected = new List<RunTraceRecord>();
        var currentOffset = Math.Max(0, baseFilter.Offset);
        const int batchSize = 1000;

        while (collected.Count < maxRecords)
        {
            var take = Math.Min(batchSize, maxRecords - collected.Count);
            var batchFilter = baseFilter with { Offset = currentOffset, Limit = take, IncludeReports = true };
            var batch = await _traces.PageAsync(batchFilter, ct);
            if (batch.Items.Count == 0) break;

            if (string.Equals(mode, "NgAndReview", StringComparison.OrdinalIgnoreCase))
            {
                collected.AddRange(batch.Items.Where(x =>
                    string.Equals(x.Disposition, "NG", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(x.Disposition, "REVIEW", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(x.Disposition, "ERROR", StringComparison.OrdinalIgnoreCase)));
            }
            else
            {
                collected.AddRange(batch.Items);
            }

            currentOffset += batch.Items.Count;
            if (batch.Items.Count < take || currentOffset >= batch.Total) break;
        }

        var itemsToWrite = request.Redact
            ? collected.Select(item => TraceRedactor.Redact(item, _json)).ToList()
            : collected;

        var now = DateTimeOffset.UtcNow;
        var archiveId = $"trace-archive-{now:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}"[..36];
        var fileName = $"{archiveId}.vsarchive";
        var relativePath = Path.Combine("archives", fileName);
        var finalPath = Path.Combine(_archiveRoot, fileName);
        var tempPath = finalPath + $".{Guid.NewGuid():N}.tmp";

        var entryHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var runIds = collected.Select(x => x.RunId).ToList();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var artifactRows = runIds.Count == 0
            ? []
            : await db.RunTraces
                .Where(x => runIds.Contains(x.RunId))
                .Select(x => new
                {
                    x.RunId,
                    x.StorageTier,
                    x.PreviewRelativePath,
                    x.ReplayRelativePath,
                    x.ReplayFrameSetRelativePath
                })
                .ToListAsync(ct);
        var rowByRunId = artifactRows.ToDictionary(x => x.RunId, StringComparer.Ordinal);

        try
        {
            await using (var fs = File.Create(tempPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                // 1. traces.jsonl
                var jsonlBytes = BuildJsonlBytes(itemsToWrite);
                await WriteEntryAsync(zip, "traces.jsonl", jsonlBytes, entryHashes, ct);

                // 2. traces.csv
                var csvBytes = BuildCsvBytes(itemsToWrite);
                await WriteEntryAsync(zip, "traces.csv", csvBytes, entryHashes, ct);

                // 2b. ng-summary.json for NG exports
                if (string.Equals(mode, "NgOnly", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mode, "NgAndReview", StringComparison.OrdinalIgnoreCase))
                {
                    var ngSummary = new
                    {
                        generatedAt = now,
                        exportMode = mode,
                        totalRecords = itemsToWrite.Count,
                        byDisposition = itemsToWrite.GroupBy(x => x.Disposition).ToDictionary(g => g.Key, g => g.Count()),
                        byErrorCode = itemsToWrite.Where(x => !string.IsNullOrWhiteSpace(x.ErrorCode))
                            .GroupBy(x => x.ErrorCode!)
                            .ToDictionary(g => g.Key, g => g.Count()),
                        byWorkflow = itemsToWrite.GroupBy(x => x.WorkflowId).ToDictionary(g => g.Key, g => g.Count())
                    };
                    await WriteEntryAsync(zip, "ng-summary.json", JsonSerializer.SerializeToUtf8Bytes(ngSummary, _manifestJson), entryHashes, ct);
                }

                // 3. Artifacts (if requested)
                if (request.IncludeArtifacts)
                {
                    foreach (var trace in collected)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!rowByRunId.TryGetValue(trace.RunId, out var row)) continue;

                        if (!string.IsNullOrWhiteSpace(row.PreviewRelativePath))
                        {
                            var full = _tiering.ResolveArtifactPath(row.PreviewRelativePath, row.StorageTier);
                            if (full is not null && File.Exists(full))
                            {
                                var key = "artifacts/" + row.PreviewRelativePath.Replace('\\', '/');
                                await WriteFileEntryAsync(zip, key, full, entryHashes, ct);
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(row.ReplayRelativePath))
                        {
                            var full = _tiering.ResolveArtifactPath(row.ReplayRelativePath, row.StorageTier);
                            if (full is not null && File.Exists(full))
                            {
                                var key = "artifacts/" + row.ReplayRelativePath.Replace('\\', '/');
                                await WriteFileEntryAsync(zip, key, full, entryHashes, ct);
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(row.ReplayFrameSetRelativePath))
                        {
                            var fullManifest = _tiering.ResolveArtifactPath(row.ReplayFrameSetRelativePath, row.StorageTier);
                            if (fullManifest is not null && File.Exists(fullManifest))
                            {
                                var bundleDir = Path.GetDirectoryName(fullManifest)!;
                                var relDir = Path.GetDirectoryName(row.ReplayFrameSetRelativePath)!.Replace('\\', '/');
                                foreach (var file in EnumerateFilesExplicit(bundleDir))
                                {
                                    var sub = Path.GetRelativePath(bundleDir, file).Replace('\\', '/');
                                    await WriteFileEntryAsync(zip, $"artifacts/{relDir}/{sub}", file, entryHashes, ct);
                                }
                            }
                        }
                    }
                }

                // 4. manifest.json
                var manifest = new TraceArchiveManifest(ArchiveFormatVersion, archiveId, now, itemsToWrite.Count, request.IncludeArtifacts, entryHashes, request.Redact, mode);
                var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, _manifestJson);
                var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using var ms = manifestEntry.Open();
                await ms.WriteAsync(manifestBytes, ct);
            }

            File.Move(tempPath, finalPath, overwrite: true);
            var info = new FileInfo(finalPath);
            string archiveSha;
            await using (var s = File.OpenRead(finalPath))
                archiveSha = Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();

            if (request.MarkAsArchived && runIds.Count > 0)
            {
                await db.RunTraces
                    .Where(x => runIds.Contains(x.RunId))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.StorageTier, "Cold")
                        .SetProperty(x => x.ArchivedAt, now)
                        .SetProperty(x => x.ArchiveLocation, relativePath), ct);

                if (request.PurgeLocalArtifactsAfterArchive)
                {
                    foreach (var row in artifactRows)
                    {
                        DeleteIfExists(_tiering.ResolveArtifactPath(row.PreviewRelativePath ?? string.Empty, row.StorageTier));
                        DeleteIfExists(_tiering.ResolveArtifactPath(row.ReplayRelativePath ?? string.Empty, row.StorageTier));
                        if (!string.IsNullOrWhiteSpace(row.ReplayFrameSetRelativePath))
                        {
                            var manifest = _tiering.ResolveArtifactPath(row.ReplayFrameSetRelativePath, row.StorageTier);
                            if (manifest is not null)
                            {
                                var dir = Path.GetDirectoryName(manifest);
                                if (dir is not null && Directory.Exists(dir))
                                {
                                    try { Directory.Delete(dir, true); } catch { /* ignore */ }
                                }
                            }
                        }
                    }
                    await db.RunTraces
                        .Where(x => runIds.Contains(x.RunId))
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.HasPreview, false)
                            .SetProperty(x => x.PreviewRelativePath, (string?)null)
                            .SetProperty(x => x.PreviewBytes, 0L)
                            .SetProperty(x => x.HasReplayInput, false)
                            .SetProperty(x => x.ReplayRelativePath, (string?)null)
                            .SetProperty(x => x.ReplayBytes, 0L)
                            .SetProperty(x => x.HasReplayFrameSet, false)
                            .SetProperty(x => x.ReplayFrameSetRelativePath, (string?)null)
                            .SetProperty(x => x.ReplayFrameSetBytes, 0L), ct);
                }
            }

            if (_externalSink.IsEnabled)
            {
                try { await _externalSink.PublishArchiveAsync(archiveId, finalPath, itemsToWrite.Count, ct); }
                catch { /* best-effort external sink */ }
            }

            return new TraceArchiveDescriptor(archiveId, now, itemsToWrite.Count, info.Length, request.IncludeArtifacts, request.MarkAsArchived, archiveSha, relativePath, request.Redact, mode);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
        }
    }

    public async Task<TraceArchiveDescriptor> ExportSingleRunAsync(
        string runId, TraceSingleRunExportRequest? request = null, CancellationToken ct = default)
    {
        var req = request ?? new TraceSingleRunExportRequest();
        var record = await _traces.GetAsync(runId, ct)
            ?? throw new ApiNotFoundException($"Trace '{runId}' was not found.");

        var effective = req.Redact ? TraceRedactor.Redact(record, _json) : record;
        var workflow = await _traces.GetWorkflowSnapshotAsync(runId, ct);
        var dependencies = await _traces.GetDependencyManifestAsync(runId, ct);
        var overlays = await _traces.GetOverlaysAsync(runId, ct);

        var now = DateTimeOffset.UtcNow;
        var archiveId = $"trace-run-{now:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}"[..36];
        var fileName = $"{archiveId}.vsarchive";
        var relativePath = Path.Combine("archives", fileName);
        var finalPath = Path.Combine(_archiveRoot, fileName);
        var tempPath = finalPath + $".{Guid.NewGuid():N}.tmp";

        var entryHashes = new Dictionary<string, string>(StringComparer.Ordinal);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.RunTraces
            .Where(x => x.RunId == runId)
            .Select(x => new { x.StorageTier, x.PreviewRelativePath, x.ReplayRelativePath, x.ReplayFrameSetRelativePath })
            .FirstOrDefaultAsync(ct);

        try
        {
            await using (var fs = File.Create(tempPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                await WriteEntryAsync(zip, "traces.jsonl", BuildJsonlBytes([effective]), entryHashes, ct);
                await WriteEntryAsync(zip, "traces.csv", BuildCsvBytes([effective]), entryHashes, ct);
                await WriteEntryAsync(zip, "trace.json", JsonSerializer.SerializeToUtf8Bytes(effective, _manifestJson), entryHashes, ct);
                if (workflow is not null)
                    await WriteEntryAsync(zip, "workflow.json", JsonSerializer.SerializeToUtf8Bytes(workflow, _manifestJson), entryHashes, ct);
                if (dependencies is not null)
                    await WriteEntryAsync(zip, "dependencies.json", JsonSerializer.SerializeToUtf8Bytes(dependencies, _manifestJson), entryHashes, ct);
                if (overlays is not null)
                    await WriteEntryAsync(zip, "overlays.json", JsonSerializer.SerializeToUtf8Bytes(overlays, _manifestJson), entryHashes, ct);

                if (req.IncludeArtifacts && row is not null)
                {
                    if (!string.IsNullOrWhiteSpace(row.PreviewRelativePath))
                    {
                        var full = _tiering.ResolveArtifactPath(row.PreviewRelativePath, row.StorageTier);
                        if (full is not null && File.Exists(full))
                            await WriteFileEntryAsync(zip, "artifacts/" + row.PreviewRelativePath.Replace('\\', '/'), full, entryHashes, ct);
                    }
                    if (!string.IsNullOrWhiteSpace(row.ReplayRelativePath))
                    {
                        var full = _tiering.ResolveArtifactPath(row.ReplayRelativePath, row.StorageTier);
                        if (full is not null && File.Exists(full))
                            await WriteFileEntryAsync(zip, "artifacts/" + row.ReplayRelativePath.Replace('\\', '/'), full, entryHashes, ct);
                    }
                    if (!string.IsNullOrWhiteSpace(row.ReplayFrameSetRelativePath))
                    {
                        var fullManifest = _tiering.ResolveArtifactPath(row.ReplayFrameSetRelativePath, row.StorageTier);
                        if (fullManifest is not null && File.Exists(fullManifest))
                        {
                            var bundleDir = Path.GetDirectoryName(fullManifest)!;
                            var relDir = Path.GetDirectoryName(row.ReplayFrameSetRelativePath)!.Replace('\\', '/');
                            foreach (var file in EnumerateFilesExplicit(bundleDir))
                            {
                                var sub = Path.GetRelativePath(bundleDir, file).Replace('\\', '/');
                                await WriteFileEntryAsync(zip, $"artifacts/{relDir}/{sub}", file, entryHashes, ct);
                            }
                        }
                    }
                }

                var manifest = new TraceArchiveManifest(ArchiveFormatVersion, archiveId, now, 1, req.IncludeArtifacts, entryHashes, req.Redact, "SingleRun");
                var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, _manifestJson);
                var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using var ms = manifestEntry.Open();
                await ms.WriteAsync(manifestBytes, ct);
            }

            File.Move(tempPath, finalPath, overwrite: true);
            var info = new FileInfo(finalPath);
            string archiveSha;
            await using (var s = File.OpenRead(finalPath))
                archiveSha = Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();

            return new TraceArchiveDescriptor(archiveId, now, 1, info.Length, req.IncludeArtifacts, false, archiveSha, relativePath, req.Redact, "SingleRun");
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
        }
    }

    public async Task<IReadOnlyList<TraceArchiveDescriptor>> ListArchivesAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_archiveRoot)) return [];
        var list = new List<TraceArchiveDescriptor>();
        foreach (var path in Directory.EnumerateFiles(_archiveRoot, "*.vsarchive", SearchOption.TopDirectoryOnly).OrderByDescending(x => x, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                await using var stream = File.OpenRead(path);
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                var entry = zip.GetEntry("manifest.json");
                if (entry is null) continue;
                await using var ms = entry.Open();
                var manifest = await JsonSerializer.DeserializeAsync<TraceArchiveManifest>(ms, _manifestJson, ct);
                if (manifest is null) continue;
                stream.Position = 0;
                var sha = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
                list.Add(new TraceArchiveDescriptor(
                    manifest.ArchiveId, manifest.CreatedAt, manifest.TraceCount, info.Length,
                    manifest.IncludesArtifacts, false, sha, Path.Combine("archives", Path.GetFileName(path))));
            }
            catch
            {
                // Skip unreadable/corrupt archive file in listing
            }
        }
        return list;
    }

    public string? FindArchivePath(string archiveId)
    {
        if (string.IsNullOrWhiteSpace(archiveId) || archiveId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || archiveId.Contains("..", StringComparison.Ordinal))
            return null;
        var candidate = Path.GetFullPath(Path.Combine(_archiveRoot, $"{archiveId}.vsarchive"));
        var root = Path.GetFullPath(_archiveRoot) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return null;
        return File.Exists(candidate) ? candidate : null;
    }

    public async Task<TraceArchiveVerificationReport> VerifyArchiveAsync(string archiveId, CancellationToken ct = default)
    {
        var path = FindArchivePath(archiveId)
            ?? throw new ApiNotFoundException($"Trace archive '{archiveId}' was not found.");

        var errors = new List<string>();
        string archiveSha;
        await using (var s = File.OpenRead(path))
            archiveSha = Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();

        var verified = 0;
        var failed = 0;

        await using var stream = File.OpenRead(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        var manifestEntry = zip.GetEntry("manifest.json");
        if (manifestEntry is null)
        {
            errors.Add("manifest.json is missing from archive.");
            return new TraceArchiveVerificationReport(archiveId, false, archiveSha, 0, 1, errors);
        }

        TraceArchiveManifest? manifest;
        await using (var ms = manifestEntry.Open())
            manifest = await JsonSerializer.DeserializeAsync<TraceArchiveManifest>(ms, _manifestJson, ct);

        if (manifest is null)
        {
            errors.Add("manifest.json could not be parsed.");
            return new TraceArchiveVerificationReport(archiveId, false, archiveSha, 0, 1, errors);
        }

        foreach (var (entryName, expectedHash) in manifest.EntrySha256)
        {
            ct.ThrowIfCancellationRequested();
            var entry = zip.GetEntry(entryName);
            if (entry is null)
            {
                failed++;
                errors.Add($"Missing archive entry: {entryName}");
                continue;
            }
            await using var entryStream = entry.Open();
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(entryStream, ct)).ToLowerInvariant();
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                errors.Add($"Entry SHA-256 mismatch for {entryName}");
            }
            else
            {
                verified++;
            }
        }

        return new TraceArchiveVerificationReport(archiveId, errors.Count == 0, archiveSha, verified, failed, errors);
    }

    private byte[] BuildJsonlBytes(IReadOnlyList<RunTraceRecord> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
            sb.AppendLine(JsonSerializer.Serialize(item, _json));
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] BuildCsvBytes(IReadOnlyList<RunTraceRecord> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("RunId,StartedAt,Source,StationId,JobId,JobVersion,ProductCode,WorkflowId,Disposition,ExecutionStatus,TotalDurationMs,ErrorCode");
        foreach (var item in items)
        {
            sb.Append(Csv(item.RunId)).Append(',')
              .Append(Csv(item.StartedAt.ToString("O", CultureInfo.InvariantCulture))).Append(',')
              .Append(Csv(item.Source)).Append(',')
              .Append(Csv(item.StationId)).Append(',')
              .Append(Csv(item.JobId)).Append(',')
              .Append(item.JobVersion?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .Append(Csv(item.ProductCode)).Append(',')
              .Append(Csv(item.WorkflowId)).Append(',')
              .Append(Csv(item.Disposition)).Append(',')
              .Append(Csv(item.ExecutionStatus)).Append(',')
              .Append(item.TotalDurationMs.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .AppendLine(Csv(item.ErrorCode));
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }

    private static async Task WriteEntryAsync(ZipArchive zip, string entryName, byte[] data, IDictionary<string, string> hashes, CancellationToken ct)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await stream.WriteAsync(data, ct);
        hashes[entryName] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    private static async Task WriteFileEntryAsync(ZipArchive zip, string entryName, string sourcePath, IDictionary<string, string> hashes, CancellationToken ct)
    {
        if (hashes.ContainsKey(entryName)) return;
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using (var dest = entry.Open())
        await using (var src = File.OpenRead(sourcePath))
            await src.CopyToAsync(dest, ct);
        await using var hashStream = File.OpenRead(sourcePath);
        hashes[entryName] = Convert.ToHexString(await SHA256.HashDataAsync(hashStream, ct)).ToLowerInvariant();
    }

    private static void DeleteIfExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }

    private static IEnumerable<string> EnumerateFilesExplicit(string rootDir)
    {
        if (!Directory.Exists(rootDir)) yield break;
        var pending = new Stack<string>();
        pending.Push(rootDir);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly))
                yield return file;
            foreach (var subDir in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                pending.Push(subDir);
        }
    }
}
