using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.IO;
using VisionStudio.Api.Hosting;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Provenance;
using VisionStudio.Api.Security;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Diagnostics;

/// <summary>
/// 一键现场诊断包：把"为什么这台机器现在不正常"所需的最小证据集打成一个可转发的 zip。
/// 与 2026-11-12 的精简 bundle 并存——那个回答"环境是否健康"，这个按用户指定结构回答
/// "判定、图片、测量、报警是否属于同一次运行"。
///
/// 健壮性约定：任一数据源读取失败只记录到 manifest.sources，不阻断整包导出。现场网络/磁盘
/// 经常处于异常状态，如果因为一个可选源失败就整包 500，工程师拿不到任何证据。
/// </summary>
public sealed class FieldDiagnosticPackageService(
    DiagnosticsCenterService diagnostics,
    RunCounterPersistence runCounters,
    NodeDurationStatistics nodeDurations,
    NodeSpanBuffer nodeSpans,
    RollingFileLoggerProvider logs,
    AuditEventStore audits,
    WorkflowStore workflows,
    JobStore jobs,
    TraceabilityStore traces,
    AlarmStore alarms,
    HardwareProvenanceService hardware,
    CameraManager cameras,
    MediaLibraryService media,
    IWebHostEnvironment environment,
    IConfiguration? configuration = null)
{
    private const int TraceLimit = 300;
    private const int AlarmLimit = 300;
    private const int MaxFailedImages = 12;
    private const int MaxLogBytes = 512 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<(byte[] Bytes, FieldDiagnosticAnalysis Analysis)> CreateAsync(
        FieldDiagnosticPackageRequest? request, CancellationToken cancellationToken = default)
    {
        var options = request ?? new FieldDiagnosticPackageRequest();
        options = options with { WindowMinutes = Math.Clamp(options.WindowMinutes, 0, 24 * 60 * 30) };
        var now = DateTimeOffset.Now;
        var since = options.WindowMinutes > 0 ? now.AddMinutes(-options.WindowMinutes) : (DateTimeOffset?)null;
        var dataRoot = VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration);
        var sources = new List<FieldDiagnosticSourceStatus>();

        var root = new JsonObject();
        await CollectAsync(root, sources, "SystemInfo", () => CollectSystemInfoAsync(dataRoot, now, cancellationToken), cancellationToken);
        await CollectAsync(root, sources, "HardwareInfo", () => SerializeAsync(() => hardware.ListAsync(cancellationToken)), cancellationToken);
        await CollectAsync(root, sources, "CameraStatus", () => CollectCameraStatusAsync(cancellationToken), cancellationToken);
        await CollectAsync(root, sources, "AlgorithmVersions", () => CollectAlgorithmVersionsAsync(), cancellationToken);
        await CollectAsync(root, sources, "Workflow", () => CollectWorkflowAsync(options.WorkflowId, cancellationToken), cancellationToken);
        await CollectAsync(root, sources, "RecipeManifest", () => SerializeAsync(() => jobs.ListAsync(cancellationToken)), cancellationToken);
        await CollectAsync(root, sources, "ExecutionTrace", () => CollectTraceAsync(since, cancellationToken), cancellationToken);
        await CollectAsync(root, sources, "Performance", () => CollectPerformanceAsync(), cancellationToken);
        await CollectAsync(root, sources, "AlarmHistory", () => CollectAlarmsAsync(since, cancellationToken), cancellationToken);

        var analysis = FieldDiagnosticAnalysisEngine.Analyze(root, options);
        if (options.Redact) Redact(root);

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteJson(zip, "manifest.json", new
            {
                generatedAt = now,
                fileName = "VisionStudio-Diagnostic.zip",
                windowMinutes = options.WindowMinutes,
                windowFrom = since,
                redacted = options.Redact,
                includeImages = options.IncludeImages,
                note = options.Note,
                application = AppVersion(),
                analysis = analysis,
                sources = sources
            });

            foreach (var pair in root)
            {
                if (pair.Value is null) continue;
                WriteText(zip, $"{pair.Key}.json", pair.Value.ToJsonString(Json));
            }

            await WriteLogsAsync(zip, audits, logs, dataRoot, cancellationToken);
            if (options.IncludeImages)
                await WriteFailedImagesAsync(zip, since, dataRoot, cancellationToken);

            WriteReport(zip, root, analysis, sources, options, now, since);
            WriteText(zip, "README.txt", BuildReadme(options, analysis));
        }

        return (buffer.ToArray(), analysis);
    }

    private static async Task CollectAsync(
        JsonObject root, List<FieldDiagnosticSourceStatus> sources, string name,
        Func<Task<JsonNode?>> collect, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var node = await collect();
            root[name] = node ?? new JsonObject { ["error"] = "数据源返回空结果" };
            sources.Add(new FieldDiagnosticSourceStatus(name, true, null));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            root[name] = new JsonObject
            {
                ["error"] = ex.Message,
                ["note"] = "采集失败；本文件不代表该数据源为空，请对照 manifest.sources。"
            };
            sources.Add(new FieldDiagnosticSourceStatus(name, false, ex.Message));
        }
    }

    private async Task<JsonNode?> CollectSystemInfoAsync(string dataRoot, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var process = Process.GetCurrentProcess();
        var memory = GC.GetGCMemoryInfo();
        var summary = diagnostics.Summary();
        var status = summary.Faulted > 0 || logs.WriteFailures > 0 || audits.PersistFailures > 0
            ? "degraded" : "healthy";
        var drive = new DriveInfo(Path.GetPathRoot(dataRoot) ?? Path.GetPathRoot(environment.ContentRootPath) ?? "C:\\");
        var obj = new JsonObject
        {
            ["generatedAt"] = now,
            ["machine"] = Environment.MachineName,
            ["processId"] = Environment.ProcessId,
            ["os"] = Environment.OSVersion.ToString(),
            ["runtime"] = Environment.Version.ToString(),
            ["application"] = AppVersion(),
            ["contentRoot"] = environment.ContentRootPath,
            ["dataRoot"] = dataRoot,
            ["process"] = new JsonObject
            {
                ["workingSet64"] = process.WorkingSet64,
                ["privateMemory64"] = process.PrivateMemorySize64,
                ["cpuSeconds"] = Math.Round(process.TotalProcessorTime.TotalSeconds, 2),
                ["threadCount"] = process.Threads.Count,
                ["startedAt"] = process.StartTime.ToUniversalTime(),
                ["uptimeSeconds"] = Math.Round((now - process.StartTime.ToUniversalTime()).TotalSeconds, 0)
            },
            ["memory"] = new JsonObject
            {
                ["heapSizeBytes"] = memory.HeapSizeBytes,
                ["totalCommittedBytes"] = memory.TotalCommittedBytes,
                ["memoryLoadBytes"] = memory.MemoryLoadBytes
            },
            ["disk"] = new JsonObject
            {
                ["name"] = drive.Name,
                ["availableBytes"] = drive.AvailableFreeSpace,
                ["totalBytes"] = drive.TotalSize
            },
            ["health"] = new JsonObject
            {
                ["status"] = status,
                ["degradedReasons"] = new JsonArray(
                    JsonValue.Create($"faultedAssets={summary.Faulted}"),
                    JsonValue.Create($"degradedAssets={summary.Degraded}"),
                    JsonValue.Create($"staleProviders={string.Join(",", summary.StaleProviders)}")),
                ["logging"] = new JsonObject
                {
                    ["droppedEntries"] = logs.DroppedEntries,
                    ["writeFailures"] = logs.WriteFailures,
                    ["flushFailures"] = logs.FlushFailures,
                    ["drainTimeouts"] = logs.DrainTimeouts
                },
                ["audit"] = new JsonObject
                {
                    ["persistFailures"] = audits.PersistFailures,
                    ["lastFailureAt"] = audits.LastPersistFailureAt,
                    ["pendingEvents"] = audits.PendingCount
                }
            },
            ["assets"] = Serialize(diagnostics.Assets()),
            ["assetSummary"] = Serialize(summary)
        };
        return await Task.FromResult(obj);
    }

    private Task<JsonNode?> CollectCameraStatusAsync(CancellationToken cancellationToken)
    {
        var devices = cameras.List();
        var sdk = CameraSdkDiagnostics.Snapshot();
        JsonNode? telemetry = null;
        try
        {
            telemetry = Serialize(devices.Select(item => new
            {
                item.Id,
                item.Driver,
                State = item.State.ToString()
            }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            telemetry = new JsonObject { ["error"] = ex.Message };
        }
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["cameras"] = Serialize(devices),
            ["sdkFailures"] = Serialize(sdk),
            ["transport"] = telemetry,
            ["capturedAt"] = DateTimeOffset.Now
        });
    }

    private static Task<JsonNode?> CollectAlgorithmVersionsAsync()
    {
        var packages = VisionStudio.Algorithms.Contracts.AlgorithmPackageRegistry.Default.ListStatuses()
            .Select(item => new
            {
                item.Id,
                tier = item.Tier.ToString(),
                state = item.State.ToString(),
                item.Licensed,
                item.RequiresCommercialLicense,
                item.NativeVersion
            });
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["application"] = AppVersion(),
            ["workflowEngine"] = "Workflow Core 3.21.0",
            ["pluginLoader"] = "McMaster.NETCore.Plugins 2.0.0",
            ["packages"] = Serialize(packages),
            ["runtimeFeatures"] = new JsonObject
            {
                ["netVersion"] = Environment.Version.ToString(),
                ["osVersion"] = Environment.OSVersion.ToString()
            }
        });
    }

    private async Task<JsonNode?> CollectWorkflowAsync(string? workflowId, CancellationToken cancellationToken)
    {
        var list = await workflows.ListAsync(cancellationToken);
        var selectedId = string.IsNullOrWhiteSpace(workflowId)
            ? list.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault()?.Id
            : workflowId;
        if (string.IsNullOrWhiteSpace(selectedId))
            return new JsonObject { ["error"] = "没有已保存的工作流；请先在编辑器保存一次。", ["available"] = Serialize(list) };

        var loaded = await workflows.LoadWithRevisionAsync(selectedId, cancellationToken);
        if (loaded is null)
            return new JsonObject { ["error"] = $"工作流 '{selectedId}' 不存在或无法加载。", ["available"] = Serialize(list) };

        return new JsonObject
        {
            ["selectedId"] = selectedId,
            ["revision"] = loaded.Value.Revision,
            ["document"] = Serialize(loaded.Value.Workflow),
            ["available"] = Serialize(list)
        };
    }

    private async Task<JsonNode?> CollectTraceAsync(DateTimeOffset? since, CancellationToken cancellationToken)
    {
        var records = await traces.ListAsync(TraceLimit, null, null, cancellationToken);
        var visible = records.Where(item => since is null || item.StartedAt >= since.Value).ToArray();
        return new JsonObject
        {
            ["windowFrom"] = since,
            ["returned"] = records.Count,
            ["inWindow"] = visible.Length,
            ["truncated"] = records.Count >= TraceLimit,
            ["records"] = Serialize(visible),
            ["storage"] = Serialize(await traces.StorageStatusAsync(cancellationToken))
        };
    }

    private Task<JsonNode?> CollectPerformanceAsync()
    {
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["nodeDurations"] = Serialize(nodeDurations.Snapshot()),
            ["nodeSpans"] = Serialize(nodeSpans.Snapshot()),
            ["runCounters"] = Serialize(runCounters.Status()),
            ["framePool"] = Serialize(FrameMatPool.Snapshot()),
            ["cameraSdk"] = Serialize(CameraSdkDiagnostics.Snapshot())
        });
    }

    private async Task<JsonNode?> CollectAlarmsAsync(DateTimeOffset? since, CancellationToken cancellationToken)
    {
        var page = await alarms.ListAsync(false, 0, AlarmLimit, cancellationToken);
        var visible = page.Items.Where(item => since is null || item.RaisedAt >= since.Value).ToArray();
        return new JsonObject
        {
            ["windowFrom"] = since,
            ["returned"] = page.Items.Count,
            ["inWindow"] = visible.Length,
            ["truncated"] = page.Total > page.Items.Count,
            ["summary"] = Serialize(await alarms.GetSummaryAsync(cancellationToken)),
            ["records"] = Serialize(visible)
        };
    }

    private async Task<JsonNode?> SerializeAsync<T>(Func<Task<T>> factory)
        => Serialize(await factory());

    private static JsonNode? Serialize<T>(T value)
    {
        var node = JsonSerializer.SerializeToNode(value, Json);
        return node?.DeepClone();
    }

    private static void Redact(JsonObject root)
    {
        foreach (var pair in root.ToArray())
            root[pair.Key] = DiagnosticRedactor.Redact(pair.Value?.DeepClone());
    }

    private static async Task WriteLogsAsync(ZipArchive zip, AuditEventStore audits, RollingFileLoggerProvider logs,
        string dataRoot, CancellationToken cancellationToken)
    {
        var tail = await audits.ListAsync(0, DiagnosticBundleService.AuditTailCount, null, null, cancellationToken);
        var auditJson = JsonSerializer.Serialize(tail, Json);
        WriteText(zip, "Logs/audit-tail.json", DiagnosticRedactor.Redact(JsonNode.Parse(auditJson))?.ToJsonString(Json) ?? auditJson);

        var directory = Path.Combine(dataRoot, "logs");
        var logPath = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "visionstudio-*.log").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
        if (logPath is null) return;

        var entry = zip.CreateEntry($"Logs/{Path.GetFileName(logPath)}", CompressionLevel.Optimal);
        await using var target = entry.Open();
        await using var source = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var skip = Math.Max(0, source.Length - MaxLogBytes);
        if (skip > 0) source.Seek(skip, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        var first = true;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            var span = buffer.AsMemory(0, read);
            if (first && skip > 0)
            {
                var newline = span.Span.IndexOf((byte)'\n');
                if (newline < 0) continue;
                span = span[(newline + 1)..];
            }
            first = false;
            var text = DiagnosticRedactor.RedactText(Encoding.UTF8.GetString(span.Span));
            var bytes = Encoding.UTF8.GetBytes(text);
            await target.WriteAsync(bytes, cancellationToken);
        }
    }

    private async Task WriteFailedImagesAsync(ZipArchive zip, DateTimeOffset? since, string dataRoot, CancellationToken cancellationToken)
    {
        var page = media.ListItems(null, "NG", 0, MaxFailedImages, null, null, null, since, null);
        var mediaRoot = VisionStudioDataRoot.ResolveMediaRoot(environment.ContentRootPath, null, configuration);
        var manifest = new JsonArray();
        foreach (var item in page.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = Path.GetFullPath(Path.Combine(mediaRoot, item.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(Path.GetFullPath(mediaRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(full)) continue;
            var name = $"FailedImages/{item.ModifiedAt:yyyyMMdd-HHmmss}-{Path.GetFileName(item.RelativePath)}";
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            await using var target = entry.Open();
            await using var source = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.Asynchronous);
            await source.CopyToAsync(target, cancellationToken);
            manifest.Add(new JsonObject
            {
                ["file"] = name,
                ["sha256"] = item.Sha256,
                ["modifiedAt"] = item.ModifiedAt,
                ["originPath"] = DiagnosticRedactor.RedactText(item.RelativePath)
            });
        }
        WriteText(zip, "FailedImages/index.json", new JsonObject
        {
            ["count"] = manifest.Count,
            ["included"] = manifest,
            ["note"] = "仅包含回溯窗口内最多 12 张 NG 留证图；未包含 OK 图。"
        }.ToJsonString(Json));
    }

    private static void WriteReport(ZipArchive zip, JsonObject root, FieldDiagnosticAnalysis analysis,
        IReadOnlyList<FieldDiagnosticSourceStatus> sources, FieldDiagnosticPackageRequest options,
        DateTimeOffset now, DateTimeOffset? since)
    {
        var builder = new StringBuilder();
        builder.AppendLine("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        builder.AppendLine("<title>VisionStudio 现场诊断报告</title><style>");
        builder.AppendLine("body{font-family:system-ui,-apple-system,'Microsoft YaHei',sans-serif;max-width:960px;margin:32px auto;padding:0 20px;color:#222;line-height:1.6}");
        builder.AppendLine("h1{border-bottom:2px solid #2b6cb0;padding-bottom:8px}h2{margin-top:28px;border-left:4px solid #2b6cb0;padding-left:8px}");
        builder.AppendLine("table{border-collapse:collapse;width:100%;font-size:14px}th,td{border:1px solid #ddd;padding:6px 8px;text-align:left;vertical-align:top}");
        builder.AppendLine("th{background:#f3f6fa}code{background:#f5f5f5;padding:1px 4px}.Critical{color:#b91c1c}.Warning{color:#b45309}.Info{color:#2563eb}");
        builder.AppendLine("</style></head><body>");
        builder.AppendLine("<h1>VisionStudio 现场诊断报告</h1>");
        builder.AppendLine($"<p>生成时间：{now:yyyy-MM-dd HH:mm:ss zzz}　回溯窗口：{(since is null ? "全部" : since.Value.ToString("yyyy-MM-dd HH:mm:ss"))} 至今　脱敏：{(options.Redact ? "开启" : "关闭")}</p>");
        if (!string.IsNullOrWhiteSpace(options.Note))
            builder.AppendLine($"<h2>现场现象</h2><p>{WebUtility.HtmlEncode(options.Note)}</p>");

        builder.AppendLine("<h2>自动分析（规则生成，非模型实测结论）</h2>");
        builder.AppendLine($"<p>{WebUtility.HtmlEncode(analysis.Summary)}</p>");
        builder.AppendLine("<table><tr><th>级别</th><th>类别</th><th>结论</th><th>证据</th><th>建议</th></tr>");
        foreach (var finding in analysis.Findings)
        {
            builder.Append("<tr>");
            foreach (var value in new[] { finding.Severity, finding.Category, finding.Title, finding.Evidence, finding.SuggestedAction })
            {
                var cls = value == finding.Severity ? $" class=\"{finding.Severity}\"" : "";
                builder.Append($"<td{cls}>{WebUtility.HtmlEncode(value)}</td>");
            }
            builder.AppendLine("</tr>");
        }
        builder.AppendLine("</table>");

        builder.AppendLine("<h2>证据文件</h2><table><tr><th>文件</th><th>内容</th><th>采集</th></tr>");
        var descriptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SystemInfo"] = "操作系统 / CPU / 内存 / 磁盘 / 健康计数",
            ["HardwareInfo"] = "相机、设备、机器人的型号、固件与序列号（脱敏后）",
            ["CameraStatus"] = "相机连接状态与 SDK 静默失败台账",
            ["AlgorithmVersions"] = "算法包版本、许可状态与运行时版本",
            ["Workflow"] = "当前工作流正文、节点参数快照与修订号",
            ["RecipeManifest"] = "配方清单、版本与发布记录",
            ["ExecutionTrace"] = "窗口内 RunId / 判定 / 测量 / 图片引用",
            ["Performance"] = "节点耗时分位数、单次执行、计数器与帧池",
            ["AlarmHistory"] = "窗口内报警与未恢复项"
        };
        foreach (var source in sources)
        {
            var status = source.Succeeded ? "成功" : $"失败：{WebUtility.HtmlEncode(source.Error ?? "")}";
            builder.Append($"<tr><td><code>{source.Name}.json</code></td><td>{WebUtility.HtmlEncode(descriptions.GetValueOrDefault(source.Name, ""))}</td><td>{status}</td></tr>");
        }
        builder.AppendLine("<tr><td><code>Logs/</code></td><td>审计尾部与最近日志尾部</td><td>始终采集</td></tr>");
        builder.AppendLine($"<tr><td><code>FailedImages/</code></td><td>NG 留证图（最多 12 张）</td><td>{(options.IncludeImages ? "已包含" : "未包含")}</td></tr>");
        builder.AppendLine("</table>");

        builder.AppendLine("<h2>开发电脑离线复现</h2><ol>");
        builder.AppendLine("<li>把本包解压到开发机任意目录，先读 <code>Report.html</code> 与 <code>manifest.json</code> 的 sources。</li>");
        builder.AppendLine("<li>用 <code>Workflow.json</code> 的 document 在编辑器导入工作流；revision 只用于核对版本，不要手改。</li>");
        builder.AppendLine("<li>按 <code>ExecutionTrace.json</code> 的 RunId 找到对应记录；图片按 ImageReference 在 FailedImages/index.json 里查。</li>");
        builder.AppendLine("<li>在离线回放里逐节点执行，与 <code>Performance.json</code> 的 nodeSpans 对照；不要用 OK 样本覆盖原有判定。</li>");
        builder.AppendLine("<li>若脱敏开启，条码/序列号/路径已被替换为占位符，需要在现场按 RunId 反查原始数据。</li>");
        builder.AppendLine("</ol>");
        builder.AppendLine("<p style=\"color:#666;font-size:12px\">注意：本报告的结论来自确定性规则，缺少证据时不会下结论；它不能替代对原始图像与设备状态的复核。</p>");
        builder.AppendLine("</body></html>");
        WriteText(zip, "Report.html", builder.ToString());
    }

    private static string BuildReadme(FieldDiagnosticPackageRequest options, FieldDiagnosticAnalysis analysis)
        => $"""
            VisionStudio 一键现场诊断包
            ==============================

            回溯窗口：{(options.WindowMinutes > 0 ? $"{options.WindowMinutes} 分钟" : "全部")}
            原始图片：{(options.IncludeImages ? "包含（最多 12 张 NG）" : "不包含")}
            脱敏：{(options.Redact ? "开启" : "关闭——包含设备标识、人员与路径，请仅内部转发")}
            分析：{analysis.Summary}

            文件说明见 Report.html；采集失败的数据源在 manifest.json 的 sources 中单列，
            不要把"采集失败"理解为"该数据为空"。
            """;

    private static string AppVersion()
        => typeof(FieldDiagnosticPackageService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
           ?? typeof(FieldDiagnosticPackageService).Assembly.GetName().Version?.ToString() ?? "unknown";

    private static void WriteJson(ZipArchive zip, string name, object value)
        => WriteText(zip, name, JsonSerializer.Serialize(value, Json));

    private static void WriteText(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
