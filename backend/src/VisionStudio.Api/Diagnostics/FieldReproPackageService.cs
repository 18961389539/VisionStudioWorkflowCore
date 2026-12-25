using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Hosting;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;

namespace VisionStudio.Api.Diagnostics;

public sealed record FieldReproPackageRequest(
    string? RunId = null,
    bool IncludeLogs = true,
    bool Redact = false,
    string? Note = null);

/// <summary>
/// 现场问题复现包：为单次故障/NG 运行导出自包含的可复现 ZIP（工作流快照、配方、原始输入图像/FrameSet、
/// 节点观测与判定结果、时间窗日志与 repro-manifest.json），便于研发在离线环境直接复现。
/// </summary>
public sealed class FieldReproPackageService(
    TraceabilityStore traces,
    JobStore jobs,
    IVisionStudioDbFactory dbFactory,
    IWebHostEnvironment environment,
    IConfiguration? configuration = null)
{
    private const int MaxLogBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<(byte[] Bytes, string RunId)> CreateAsync(
        FieldReproPackageRequest? request,
        CancellationToken cancellationToken = default)
    {
        var options = request ?? new FieldReproPackageRequest();
        var runId = await ResolveRunIdAsync(options.RunId, cancellationToken);
        var trace = await traces.GetAsync(runId, cancellationToken)
            ?? throw new ApiNotFoundException($"Trace '{runId}' was not found.");
        var workflow = await traces.GetWorkflowSnapshotAsync(runId, cancellationToken);

        var dataRoot = VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration);
        var includedFiles = new List<string>();

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (workflow is not null)
            {
                WriteJson(zip, "workflow.json", workflow);
                includedFiles.Add("workflow.json");
            }

            if (!string.IsNullOrWhiteSpace(trace.JobId))
            {
                try
                {
                    var job = await jobs.GetAsync(trace.JobId, cancellationToken);
                    if (job is not null)
                    {
                        WriteJson(zip, "recipe.json", job);
                        includedFiles.Add("recipe.json");
                    }
                }
                catch { /* best-effort recipe snapshot */ }
            }

            WriteJson(zip, "expected-vs-actual.json", new
            {
                trace.RunId,
                trace.StartedAt,
                trace.Source,
                trace.ExecutionStatus,
                trace.Disposition,
                trace.InitialDisposition,
                trace.TotalDurationMs,
                trace.NodeCount,
                trace.OverlayCount,
                trace.ErrorCode,
                trace.Error,
                trace.Note,
                trace.NodeReports
            });
            includedFiles.Add("expected-vs-actual.json");

            var replayInputPath = traces.FindReplayInputPath(runId);
            if (replayInputPath is not null && File.Exists(replayInputPath))
            {
                var entryName = $"inputs/replay-input{Path.GetExtension(replayInputPath)}";
                await AddFileAsync(zip, entryName, replayInputPath, cancellationToken);
                includedFiles.Add(entryName);
            }

            var frameSetManifestPath = traces.FindReplayFrameSetManifestPath(runId);
            if (frameSetManifestPath is not null && File.Exists(frameSetManifestPath))
            {
                var frameSetDir = Path.GetDirectoryName(frameSetManifestPath);
                if (frameSetDir is not null && Directory.Exists(frameSetDir))
                {
                    foreach (var file in Directory.EnumerateFiles(frameSetDir, "*", SearchOption.TopDirectoryOnly))
                    {
                        var entryName = $"inputs/frameset/{Path.GetFileName(file)}";
                        await AddFileAsync(zip, entryName, file, cancellationToken);
                        includedFiles.Add(entryName);
                    }
                }
            }

            var previewPath = traces.FindPreviewPath(runId);
            if (previewPath is not null && File.Exists(previewPath))
            {
                var entryName = $"outputs/preview{Path.GetExtension(previewPath)}";
                await AddFileAsync(zip, entryName, previewPath, cancellationToken);
                includedFiles.Add(entryName);
            }

            if (options.IncludeLogs)
            {
                var logDir = Path.Combine(dataRoot, "logs");
                var logPath = FindLogFileForRun(logDir, trace.StartedAt);
                if (logPath is not null)
                {
                    var entryName = $"logs/{Path.GetFileName(logPath)}";
                    await WriteLogTailAsync(zip, entryName, logPath, cancellationToken);
                    includedFiles.Add(entryName);
                }
            }

            WriteJson(zip, "repro-manifest.json", new
            {
                generatedAt = DateTimeOffset.UtcNow,
                application = AppVersion(),
                os = Environment.OSVersion.ToString(),
                runtime = Environment.Version.ToString(),
                machine = options.Redact ? "[REDACTED]" : Environment.MachineName,
                runId = trace.RunId,
                startedAt = trace.StartedAt,
                source = trace.Source,
                jobId = trace.JobId,
                jobVersion = trace.JobVersion,
                workflowId = trace.WorkflowId,
                workflowName = trace.WorkflowName,
                workflowHash = trace.WorkflowHash,
                dependencyManifestHash = trace.DependencyManifestHash,
                executionStatus = trace.ExecutionStatus,
                disposition = trace.Disposition,
                hasReplayInput = trace.HasReplayInput,
                hasReplayFrameSet = trace.HasReplayFrameSet,
                replaySourceNodeId = trace.ReplaySourceNodeId,
                redacted = options.Redact,
                note = options.Note,
                includedFiles
            });

            WriteText(zip, "README.txt", $"""
                VisionStudio 现场问题复现包
                ============================

                RunId: {trace.RunId}
                StartedAt: {trace.StartedAt:O}
                Workflow: {trace.WorkflowName} ({trace.WorkflowId})
                Status / Disposition: {trace.ExecutionStatus} / {trace.Disposition}

                目录结构：
                - repro-manifest.json      复现包元信息、版本与哈希校验
                - workflow.json            当时运行的工作流快照
                - recipe.json              关联配方快照（如有）
                - expected-vs-actual.json  节点执行明细、耗时、错误与叠加层
                - inputs/                  原始回放输入图或 FrameSet
                - outputs/                 结果预览图（如有）
                - logs/                    对应日期日志尾部（如启用）
                """);
        }

        return (buffer.ToArray(), runId);
    }

    private async Task<string> ResolveRunIdAsync(string? requestedRunId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(requestedRunId))
            return requestedRunId.Trim();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var failed = await db.RunTraces
            .Where(x => x.ExecutionStatus == "Failed" || x.Disposition == "ERROR" || x.Disposition == "NG")
            .OrderByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.RunId)
            .Select(x => x.RunId)
            .FirstOrDefaultAsync(ct);
        if (!string.IsNullOrWhiteSpace(failed)) return failed;

        var latest = await db.RunTraces
            .OrderByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.RunId)
            .Select(x => x.RunId)
            .FirstOrDefaultAsync(ct);
        return latest ?? throw new ApiNotFoundException("No traceable run was found to build a reproduction package.");
    }

    private static string? FindLogFileForRun(string directory, DateTimeOffset startedAt)
    {
        if (!Directory.Exists(directory)) return null;
        var exact = Path.Combine(directory, $"visionstudio-{startedAt.UtcDateTime:yyyyMMdd}.log");
        if (File.Exists(exact)) return exact;
        return Directory.EnumerateFiles(directory, "visionstudio-*.log")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static async Task AddFileAsync(ZipArchive zip, string entryName, string path, CancellationToken ct)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var target = entry.Open();
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(target, ct);
    }

    private static async Task WriteLogTailAsync(ZipArchive zip, string entryName, string path, CancellationToken ct)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var target = entry.Open();
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var skip = Math.Max(0, source.Length - MaxLogBytes);
        if (skip > 0) source.Seek(skip, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        var first = true;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            var span = buffer.AsMemory(0, read);
            if (first && skip > 0)
            {
                var newline = span.Span.IndexOf((byte)'\n');
                if (newline < 0) continue;
                span = span[(newline + 1)..];
            }
            first = false;
            await target.WriteAsync(span, ct);
        }
    }

    private static void WriteJson<T>(ZipArchive zip, string entryName, T payload)
        => WriteText(zip, entryName, JsonSerializer.Serialize(payload, Json));

    private static void WriteText(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string AppVersion()
    {
        var assembly = typeof(FieldReproPackageService).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
    }
}
