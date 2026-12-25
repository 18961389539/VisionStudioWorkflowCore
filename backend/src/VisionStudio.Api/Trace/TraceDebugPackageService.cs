using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;

namespace VisionStudio.Api;

public sealed record TraceDebugPackageRequest(bool Redact = false, bool IncludeOverlays = true);

/// <summary>
/// 算法调试包导出服务：为单次运行（尤其是 NG/复判/异常）生成可离线重放与根因分析的完整调试包（.zip）。
/// 包含：trace.json、node-reports.json、workflow.json、dependencies.json、overlays.json、
/// failure-signature.json（尽力获取）、原始输入图/帧集/预览图，以及含 SHA-256 的 replay-manifest.json。
/// </summary>
public sealed class TraceDebugPackageService(
    IVisionStudioDbFactory dbFactory,
    TraceabilityStore traces,
    TraceAnalysisService analysis,
    ArtifactTieringService tiering)
{
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<(byte[] Bytes, string FileName)> CreateAsync(
        string runId, TraceDebugPackageRequest? request = null, CancellationToken ct = default)
    {
        var req = request ?? new TraceDebugPackageRequest();
        var record = await traces.GetAsync(runId, ct)
            ?? throw new ApiNotFoundException($"Trace '{runId}' was not found.");

        var effectiveRecord = req.Redact ? TraceRedactor.Redact(record, _json) : record;
        var workflow = await traces.GetWorkflowSnapshotAsync(runId, ct);
        var dependencies = await traces.GetDependencyManifestAsync(runId, ct);
        var overlays = req.IncludeOverlays ? await traces.GetOverlaysAsync(runId, ct) : null;

        FailureSignatureAnalysis? failureSignature = null;
        try { failureSignature = await analysis.AnalyzeFailureAsync(runId, 30, 12, ct); }
        catch { /* best-effort failure signature */ }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.RunTraces
            .Where(x => x.RunId == runId)
            .Select(x => new
            {
                x.StorageTier,
                x.PreviewRelativePath,
                x.ReplayRelativePath,
                x.ReplayFrameSetRelativePath
            })
            .FirstOrDefaultAsync(ct);

        var entryHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            await WriteJsonEntryAsync(zip, "trace.json", effectiveRecord, req.Redact, entryHashes, ct);
            await WriteJsonEntryAsync(zip, "node-reports.json", effectiveRecord.NodeReports, req.Redact, entryHashes, ct);
            if (workflow is not null)
                await WriteJsonEntryAsync(zip, "workflow.json", workflow, req.Redact, entryHashes, ct);
            if (dependencies is not null)
                await WriteJsonEntryAsync(zip, "dependencies.json", dependencies, req.Redact, entryHashes, ct);
            if (overlays is not null)
                await WriteJsonEntryAsync(zip, "overlays.json", overlays, req.Redact, entryHashes, ct);
            if (failureSignature is not null)
                await WriteJsonEntryAsync(zip, "failure-signature.json", failureSignature, req.Redact, entryHashes, ct);

            if (row is not null)
            {
                if (!string.IsNullOrWhiteSpace(row.PreviewRelativePath))
                {
                    var p = tiering.ResolveArtifactPath(row.PreviewRelativePath, row.StorageTier);
                    if (p is not null && File.Exists(p))
                        await WriteFileEntryAsync(zip, "artifacts/preview" + Path.GetExtension(p), p, entryHashes, ct);
                }
                if (!string.IsNullOrWhiteSpace(row.ReplayRelativePath))
                {
                    var p = tiering.ResolveArtifactPath(row.ReplayRelativePath, row.StorageTier);
                    if (p is not null && File.Exists(p))
                        await WriteFileEntryAsync(zip, "artifacts/replay-input" + Path.GetExtension(p), p, entryHashes, ct);
                }
                if (!string.IsNullOrWhiteSpace(row.ReplayFrameSetRelativePath))
                {
                    var manifestPath = tiering.ResolveArtifactPath(row.ReplayFrameSetRelativePath, row.StorageTier);
                    if (manifestPath is not null && File.Exists(manifestPath))
                    {
                        var bundleDir = Path.GetDirectoryName(manifestPath)!;
                        foreach (var file in EnumerateFilesExplicit(bundleDir))
                        {
                            var rel = Path.GetRelativePath(bundleDir, file).Replace('\\', '/');
                            await WriteFileEntryAsync(zip, $"artifacts/frameset/{rel}", file, entryHashes, ct);
                        }
                    }
                }
            }

            var replayManifest = new
            {
                formatVersion = 1,
                packageType = "AlgorithmDebugPackage",
                generatedAt = DateTimeOffset.UtcNow,
                runId = effectiveRecord.RunId,
                workflowId = effectiveRecord.WorkflowId,
                workflowHash = effectiveRecord.WorkflowHash,
                dependencyManifestHash = effectiveRecord.DependencyManifestHash,
                disposition = effectiveRecord.Disposition,
                redacted = req.Redact,
                entrySha256 = entryHashes
            };
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(replayManifest, _json);
            var manifestEntry = zip.CreateEntry("replay-manifest.json", CompressionLevel.Optimal);
            await using var ms = manifestEntry.Open();
            await ms.WriteAsync(manifestBytes, ct);
        }

        var suffix = req.Redact ? "-redacted" : string.Empty;
        return (buffer.ToArray(), $"VisionStudio-AlgoDebug-{runId}{suffix}.zip");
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

    private async Task WriteJsonEntryAsync<T>(
        ZipArchive zip, string entryName, T value, bool redact, IDictionary<string, string> hashes, CancellationToken ct)
    {
        byte[] bytes;
        if (redact)
        {
            var node = JsonSerializer.SerializeToNode(value, _json);
            var redacted = TraceRedactor.RedactJson(node);
            bytes = JsonSerializer.SerializeToUtf8Bytes(redacted, _json);
        }
        else
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(value, _json);
        }

        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var s = entry.Open();
        await s.WriteAsync(bytes, ct);
        hashes[entryName] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static async Task WriteFileEntryAsync(
        ZipArchive zip, string entryName, string sourcePath, IDictionary<string, string> hashes, CancellationToken ct)
    {
        if (hashes.ContainsKey(entryName)) return;
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using (var dest = entry.Open())
        await using (var src = File.OpenRead(sourcePath))
            await src.CopyToAsync(dest, ct);
        await using var hashStream = File.OpenRead(sourcePath);
        hashes[entryName] = Convert.ToHexString(await SHA256.HashDataAsync(hashStream, ct)).ToLowerInvariant();
    }
}
