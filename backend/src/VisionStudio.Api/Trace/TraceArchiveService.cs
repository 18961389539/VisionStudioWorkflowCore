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
    bool PurgeLocalArtifactsAfterArchive = false);

public sealed record TraceArchiveDescriptor(
    string ArchiveId,
    DateTimeOffset CreatedAt,
    int TraceCount,
    long ArchiveBytes,
    bool IncludesArtifacts,
    bool MarkedArchived,
    string Sha256,
    string RelativePath);

public sealed record TraceArchiveManifest(
    int FormatVersion,
    string ArchiveId,
    DateTimeOffset CreatedAt,
    int TraceCount,
    bool IncludesArtifacts,
    IReadOnlyDictionary<string, string> EntrySha256);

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
        var filter = request.Filter ?? new TraceQuery(Offset: 0, Limit: 1000, IncludeReports: true);
        var effectiveFilter = filter with { Offset = Math.Max(0, filter.Offset), Limit = Math.Clamp(filter.Limit, 1, 5000), IncludeReports = true };
        var page = await _traces.PageAsync(effectiveFilter, ct);

        var now = DateTimeOffset.UtcNow;
        var archiveId = $"trace-archive-{now:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}"[..36];
        var fileName = $"{archiveId}.vsarchive";
        var relativePath = Path.Combine("archives", fileName);
        var finalPath = Path.Combine(_archiveRoot, fileName);
        var tempPath = finalPath + $".{Guid.NewGuid():N}.tmp";

        var entryHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var runIds = page.Items.Select(x => x.RunId).ToList();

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
                var jsonlBytes = BuildJsonlBytes(page.Items);
                await WriteEntryAsync(zip, "traces.jsonl", jsonlBytes, entryHashes, ct);

                // 2. traces.csv
                var csvBytes = BuildCsvBytes(page.Items);
                await WriteEntryAsync(zip, "traces.csv", csvBytes, entryHashes, ct);

                // 3. Artifacts (if requested)
                if (request.IncludeArtifacts)
                {
                    foreach (var trace in page.Items)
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
                                foreach (var file in Directory.EnumerateFiles(bundleDir, "*", SearchOption.AllDirectories))
                                {
                                    var sub = Path.GetRelativePath(bundleDir, file).Replace('\\', '/');
                                    await WriteFileEntryAsync(zip, $"artifacts/{relDir}/{sub}", file, entryHashes, ct);
                                }
                            }
                        }
                    }
                }

                // 4. manifest.json
                var manifest = new TraceArchiveManifest(ArchiveFormatVersion, archiveId, now, page.Items.Count, request.IncludeArtifacts, entryHashes);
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
                try { await _externalSink.PublishArchiveAsync(archiveId, finalPath, page.Items.Count, ct); }
                catch { /* best-effort external sink */ }
            }

            return new TraceArchiveDescriptor(archiveId, now, page.Items.Count, info.Length, request.IncludeArtifacts, request.MarkAsArchived, archiveSha, relativePath);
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
}
