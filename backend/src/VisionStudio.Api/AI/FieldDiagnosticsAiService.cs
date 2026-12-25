using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Abstractions;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Api.AI;

public sealed record PreflightAiExplainRequest(
    bool ProbeBrowserVersion = false,
    string? NtpServer = null,
    bool UseAiNarrative = true);

public sealed record CenterDiagnosticsAiExplainRequest(
    int EventTake = 200,
    bool UseAiNarrative = true);

public sealed record DiagnosticsAiIssue(
    string Id,
    string Source,
    string Category,
    string Severity,
    string Title,
    string Summary,
    int PriorityRank,
    string? Detail = null,
    string? Remediation = null,
    IReadOnlyList<string>? CliOrConfigGuidance = null);

public sealed record DiagnosticsAiExplainResponse(
    string ExplanationId,
    string Mode,
    string OverallStatus,
    bool? Ready,
    int TotalCheckedOrAssets,
    int CriticalOrFailCount,
    int WarningOrDegradedCount,
    IReadOnlyList<DiagnosticsAiIssue> Issues,
    IReadOnlyList<string> RemediationChecklist,
    IReadOnlyList<string> TroubleshootingPriorityOrder,
    string ExecutiveSummary,
    string RuleSummary,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset GeneratedAt);

/// <summary>
/// 部署预检与现场诊断只读 AI 助手服务：
/// - ExplainPreflightAsync：执行 DeploymentPreflightService.Run(probeBrowserVersion)，识别 Runtime、OpenCV/JLVision 原生库、权限、磁盘空间、PDF 浏览器、License、时钟同步等失败/警告项并输出修复清单与 CLI/配置指引；
/// - ExplainCenterSummaryAsync：读取 DiagnosticsCenterService 实时摘要/资产/事件，识别异常事件、资产健康与节点/资产耗时瓶颈，输出排障优先序建议；
/// - 均支持在线 NarrativeClient 润色与离线规则回退，并写入 AiInvocationAuditStore。
/// </summary>
public sealed class FieldDiagnosticsAiService(
    DeploymentPreflightService preflightService,
    DiagnosticsCenterService diagnosticsCenter,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉部署预检与现场排障 AI 助手。你只能基于提供的系统预检结果、资产健康快照与诊断事件流，"
        + "用客观、精炼的简体中文输出故障定位、优先排障顺序与命令行/配置修复指引，严禁编造未观测的指标或日志。";

    private static readonly string[] LatencyMetricKeys =
    [
        "latencyMs", "avgLatencyMs", "p95LatencyMs", "p95Ms", "maxLatencyMs",
        "cycleTimeMs", "nodeLatencyMs", "executionMs", "durationMs"
    ];

    public async Task<DiagnosticsAiExplainResponse> ExplainPreflightAsync(
        PreflightAiExplainRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        var probeBrowser = request?.ProbeBrowserVersion ?? false;
        var ntpServer = string.IsNullOrWhiteSpace(request?.NtpServer) ? null : request.NtpServer.Trim();
        var useAiNarrative = request?.UseAiNarrative ?? true;

        var explanationId = $"preflight-ai-{Guid.NewGuid():N}"[..24];
        var traceId = $"diag-trace-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var report = preflightService.Run(probeBrowser, ntpServer);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "DeploymentPreflightService.Run",
            $"probeBrowserVersion={probeBrowser}, ntpServer={ntpServer ?? "<default>"}",
            "Success",
            sw.ElapsedMilliseconds,
            $"overall={report.OverallStatus}, ready={report.Ready}, total={report.Summary.Total}, failed={report.Summary.Failed}, warned={report.Summary.Warned}"));

        sw.Restart();
        var issues = EvaluatePreflightIssues(report);
        var checklist = BuildPreflightChecklist(issues);
        var priorityOrder = BuildPreflightPriorityOrder(issues, report.Ready);
        var ruleSummary = BuildPreflightRuleSummary(report, issues);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "FieldDiagnosticsAiAnalyzer.EvaluatePreflight",
            $"checks={report.Checks.Count}",
            "Success",
            sw.ElapsedMilliseconds,
            $"issues={issues.Count}, ready={report.Ready}"));

        var (executiveSummary, providerId, modelVersion, aiUsed) = await TryNarrativeAsync(
            purpose: "deployment-preflight-explain",
            userPromptPrefix: "请基于以下部署预检报告与修复建议，生成简洁的现场部署就绪评估与优先修复指引（禁止编造未提供的检查项）：",
            payloadObject: new
            {
                mode = "DeploymentPreflight",
                overallStatus = report.OverallStatus.ToString(),
                ready = report.Ready,
                summary = report.Summary,
                issues,
                remediationChecklist = checklist,
                troubleshootingPriorityOrder = priorityOrder
            },
            ruleSummary: ruleSummary,
            useAiNarrative: useAiNarrative,
            toolCalls: toolCalls,
            ct: ct).ConfigureAwait(false);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "deployment-preflight-explain",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirst(ClaimTypes.Role)?.Value,
            SystemPrompt: SystemPrompt,
            UserPrompt: $"probeBrowserVersion={probeBrowser}; ntpServer={ntpServer ?? "<default>"}; useAiNarrative={useAiNarrative}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: executiveSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new DiagnosticsAiExplainResponse(
            ExplanationId: explanationId,
            Mode: "DeploymentPreflight",
            OverallStatus: report.OverallStatus.ToString(),
            Ready: report.Ready,
            TotalCheckedOrAssets: report.Summary.Total,
            CriticalOrFailCount: report.Summary.Failed,
            WarningOrDegradedCount: report.Summary.Warned,
            Issues: issues,
            RemediationChecklist: checklist,
            TroubleshootingPriorityOrder: priorityOrder,
            ExecutiveSummary: executiveSummary,
            RuleSummary: ruleSummary,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            GeneratedAt: now);
    }

    public async Task<DiagnosticsAiExplainResponse> ExplainCenterSummaryAsync(
        CenterDiagnosticsAiExplainRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        var eventTake = Math.Clamp(request?.EventTake ?? 200, 1, 1000);
        var useAiNarrative = request?.UseAiNarrative ?? true;

        var explanationId = $"center-ai-{Guid.NewGuid():N}"[..22];
        var traceId = $"diag-trace-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var summary = diagnosticsCenter.Summary();
        var assets = diagnosticsCenter.Assets();
        var events = diagnosticsCenter.Events(take: eventTake);
        sw.Stop();

        toolCalls.Add(new AiToolCallRecord(
            "DiagnosticsCenterService.Summary",
            "read-only",
            "Success",
            sw.ElapsedMilliseconds,
            $"total={summary.Total}, healthy={summary.Healthy}, degraded={summary.Degraded}, faulted={summary.Faulted}, offline={summary.Offline}, staleProviders={summary.StaleProviders.Count}"));
        toolCalls.Add(new AiToolCallRecord(
            "DiagnosticsCenterService.Events",
            $"take={eventTake}",
            "Success",
            0,
            $"events={events.Count}"));

        sw.Restart();
        var issues = EvaluateCenterIssues(summary, assets, events);
        var checklist = BuildCenterChecklist(issues);
        var priorityOrder = BuildCenterPriorityOrder(issues);
        var overallStatus = ResolveCenterOverallStatus(summary, issues);
        var ruleSummary = BuildCenterRuleSummary(summary, assets.Count, events.Count, overallStatus, issues);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "FieldDiagnosticsAiAnalyzer.EvaluateCenter",
            $"assets={assets.Count}, events={events.Count}",
            "Success",
            sw.ElapsedMilliseconds,
            $"overall={overallStatus}, issues={issues.Count}"));

        var (executiveSummary, providerId, modelVersion, aiUsed) = await TryNarrativeAsync(
            purpose: "diagnostics-center-explain",
            userPromptPrefix: "请基于以下现场诊断中心实时健康摘要与异常事件分析，生成简洁的现场排障优先序建议（禁止编造未提供的资产或指标）：",
            payloadObject: new
            {
                mode = "DiagnosticsCenter",
                overallStatus,
                summary,
                assetCount = assets.Count,
                eventCount = events.Count,
                issues,
                remediationChecklist = checklist,
                troubleshootingPriorityOrder = priorityOrder
            },
            ruleSummary: ruleSummary,
            useAiNarrative: useAiNarrative,
            toolCalls: toolCalls,
            ct: ct).ConfigureAwait(false);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "diagnostics-center-explain",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirst(ClaimTypes.Role)?.Value,
            SystemPrompt: SystemPrompt,
            UserPrompt: $"eventTake={eventTake}; useAiNarrative={useAiNarrative}; assets={assets.Count}; events={events.Count}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: executiveSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new DiagnosticsAiExplainResponse(
            ExplanationId: explanationId,
            Mode: "DiagnosticsCenter",
            OverallStatus: overallStatus,
            Ready: null,
            TotalCheckedOrAssets: summary.Total,
            CriticalOrFailCount: summary.Faulted + summary.StaleProviders.Count,
            WarningOrDegradedCount: summary.Degraded + summary.Offline,
            Issues: issues,
            RemediationChecklist: checklist,
            TroubleshootingPriorityOrder: priorityOrder,
            ExecutiveSummary: executiveSummary,
            RuleSummary: ruleSummary,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            GeneratedAt: now);
    }

    private async Task<(string Summary, string ProviderId, string ModelVersion, bool AiUsed)> TryNarrativeAsync(
        string purpose,
        string userPromptPrefix,
        object payloadObject,
        string ruleSummary,
        bool useAiNarrative,
        List<AiToolCallRecord> toolCalls,
        CancellationToken ct)
    {
        var providerId = "local-rules";
        var modelVersion = "field-diagnostics-ai-rules-v1";
        var aiUsed = false;
        var executiveSummary = ruleSummary;

        var client = useAiNarrative ? providers.NarrativeClient : null;
        if (client is null)
            return (executiveSummary, providerId, modelVersion, aiUsed);

        try
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            if (!health.Online)
                return (executiveSummary, providerId, modelVersion, aiUsed);

            var payload = JsonSerializer.Serialize(payloadObject, JsonOptions);
            var aiSw = Stopwatch.StartNew();
            var completion = await client.CompleteAsync(new AiCompletionRequest(
                Purpose: purpose,
                SystemPrompt: SystemPrompt,
                UserPrompt: $"{userPromptPrefix}\n{payload}",
                ContainsCustomerImage: false,
                MaxOutputChars: 2000), ct).ConfigureAwait(false);
            aiSw.Stop();

            providerId = client.Descriptor.Id;
            modelVersion = client.Descriptor.Model;
            if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
            {
                executiveSummary = completion.Text.Trim();
                aiUsed = true;
                toolCalls.Add(new AiToolCallRecord(
                    "AiNarrativeClient.CompleteAsync",
                    $"provider={providerId}",
                    "Success",
                    aiSw.ElapsedMilliseconds,
                    $"chars={executiveSummary.Length}"));
            }
            else
            {
                toolCalls.Add(new AiToolCallRecord(
                    "AiNarrativeClient.CompleteAsync",
                    $"provider={providerId}",
                    "FallbackToRules",
                    aiSw.ElapsedMilliseconds,
                    completion.Error ?? "empty completion"));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // 叙述模型离线或超时时回退到规则摘要
        }

        return (executiveSummary, providerId, modelVersion, aiUsed);
    }

    private static IReadOnlyList<DiagnosticsAiIssue> EvaluatePreflightIssues(DeploymentPreflightReport report)
    {
        var issues = new List<DiagnosticsAiIssue>();
        foreach (var check in report.Checks)
        {
            if (check.Status is DeploymentCheckStatus.Pass or DeploymentCheckStatus.Skip)
                continue;

            var severity = check.Status == DeploymentCheckStatus.Fail
                ? (check.Blocking ? "Critical" : "High")
                : "Medium";
            var rank = check.Status == DeploymentCheckStatus.Fail
                ? (check.Blocking ? 1 : 2)
                : 3;

            issues.Add(new DiagnosticsAiIssue(
                Id: check.Id,
                Source: "DeploymentPreflight",
                Category: MapPreflightCategory(check.Id, check.Category),
                Severity: severity,
                Title: $"{check.Name}（{check.Status}{(check.Blocking ? ", 阻断" : string.Empty)}）",
                Summary: check.Summary,
                PriorityRank: rank,
                Detail: check.Detail,
                Remediation: check.Remediation,
                CliOrConfigGuidance: BuildCliOrConfigGuidance(check)));
        }

        return issues
            .OrderBy(i => i.PriorityRank)
            .ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string MapPreflightCategory(string checkId, string fallbackCategory) => checkId.ToLowerInvariant() switch
    {
        "dotnet-runtime" or "worker-isolation" or "gpu-cuda" or "port-availability" => "Runtime",
        "opencv-native" or "jlvision" or "camera-drivers" => "NativeLibrary",
        "folder-permissions" => "Permissions",
        "disk-space" => "DiskSpace",
        "pdf-browser" => "PdfBrowser",
        "license-status" => "LicenseAndSecurity",
        "clock-sync" => "ClockSync",
        _ => fallbackCategory
    };

    private static IReadOnlyList<string> BuildCliOrConfigGuidance(DeploymentCheckItem check)
    {
        return check.Id.ToLowerInvariant() switch
        {
            "dotnet-runtime" =>
            [
                "dotnet --info",
                "确认目标主机已安装对应版本的 .NET Runtime / ASP.NET Core Runtime"
            ],
            "worker-isolation" =>
            [
                "确认 VisionStudio.Plugin.Worker.dll 与 VisionStudio.Script.Worker.dll 位于应用基目录",
                "appsettings.json: 检查 PluginWorker:RuntimeRootPath 与 PluginWorker:SharedMemoryRootPath 目录可写权限"
            ],
            "opencv-native" =>
            [
                "检查应用目录下 OpenCvSharpExtern.dll（或 libOpenCvSharpExtern.so）与 VC++ Redistributable",
                "Windows: 确认已安装 Microsoft Visual C++ 2015-2022 Redistributable (x64)"
            ],
            "jlvision" =>
            [
                "appsettings.json: 配置 AlgorithmPackages:LicenseFilePath 指向有效商业授权文件",
                "确认 JLVision 原生 DLL 位于应用目录或系统 PATH 中（仅 win-x64 支持）"
            ],
            "camera-drivers" =>
            [
                "确认已安装 Basler Pylon 或 Hikrobot MVS SDK，并检查 GigE 网卡巨帧（Jumbo Frame）与防火墙放行"
            ],
            "folder-permissions" =>
            [
                "appsettings.json: 检查 VisionStudio:DataRoot 与 MediaLibrary:RootPath 路径配置",
                "Windows CLI: icacls \"<DataRoot>\" /grant \"<ServiceAccount>:(OI)(CI)M\""
            ],
            "disk-space" =>
            [
                "清理历史归档/临时图像或将 VisionStudio:DataRoot / MediaLibrary:RootPath 迁移至大容量磁盘"
            ],
            "pdf-browser" =>
            [
                "确认本机已安装 Microsoft Edge / Google Chrome 或设置 PLAYWRIGHT_BROWSERS_PATH",
                "若无需本地浏览器探测，可传入 probeBrowserVersion=false"
            ],
            "license-status" =>
            [
                "appsettings.json: 生产环境建议设置 Security:Enabled = true",
                "appsettings.json: 若使用商业算法包，配置 AlgorithmPackages:LicenseFilePath"
            ],
            "clock-sync" =>
            [
                "Windows CLI: w32tm /query /status && w32tm /resync",
                "Linux CLI: timedatectl status"
            ],
            "port-availability" =>
            [
                "appsettings.json / 环境变量: 调整 ASPNETCORE_URLS 或 Kestrel:Endpoints 监听端口"
            ],
            _ => check.Remediation is not null ? [check.Remediation] : []
        };
    }

    private static IReadOnlyList<string> BuildPreflightChecklist(IReadOnlyList<DiagnosticsAiIssue> issues)
    {
        if (issues.Count == 0)
            return ["所有部署预检项均已通过，可按标准流程启动现场运行。"];

        return issues
            .Select((issue, index) =>
            {
                var action = issue.Remediation ?? issue.CliOrConfigGuidance?.FirstOrDefault() ?? issue.Summary;
                return $"{index + 1}. [{issue.Severity}] {issue.Title} -> {action}";
            })
            .ToArray();
    }

    private static IReadOnlyList<string> BuildPreflightPriorityOrder(IReadOnlyList<DiagnosticsAiIssue> issues, bool ready)
    {
        if (issues.Count == 0)
            return ["无需排障：系统已满足部署就绪条件。"];

        var steps = new List<string>();
        var critical = issues.Where(i => i.PriorityRank == 1).ToArray();
        var high = issues.Where(i => i.PriorityRank == 2).ToArray();
        var medium = issues.Where(i => i.PriorityRank >= 3).ToArray();

        if (critical.Length > 0)
            steps.Add($"P1 阻断修复（{critical.Length} 项）：优先处理 {string.Join("、", critical.Select(c => c.Id))}，未修复前系统不可就绪（Ready={ready}）。");
        if (high.Length > 0)
            steps.Add($"P2 非阻断失败（{high.Length} 项）：处理 {string.Join("、", high.Select(h => h.Id))}，避免部分算法或导出功能不可用。");
        if (medium.Length > 0)
            steps.Add($"P3 告警加固（{medium.Length} 项）：核查 {string.Join("、", medium.Select(m => m.Id))}（如安全认证、时钟同步或可选依赖）。");

        return steps;
    }

    private static string BuildPreflightRuleSummary(DeploymentPreflightReport report, IReadOnlyList<DiagnosticsAiIssue> issues)
    {
        var sb = new StringBuilder();
        sb.Append($"部署预检 AI 诊断（{report.MachineName}，状态：{report.OverallStatus}，Ready={report.Ready}）：");
        sb.Append($"共检查 {report.Summary.Total} 项（通过 {report.Summary.Passed}、警告 {report.Summary.Warned}、失败 {report.Summary.Failed}、跳过 {report.Summary.Skipped}）。");
        if (issues.Count > 0)
            sb.Append($"共识别 {issues.Count} 项待处理问题，首要关注：{issues[0].Title}（{issues[0].Summary}）。");
        else
            sb.Append("未发现失败或警告项，现场环境满足部署要求。");
        return sb.ToString();
    }

    private static IReadOnlyList<DiagnosticsAiIssue> EvaluateCenterIssues(
        DiagnosticsSummary summary,
        IReadOnlyList<AssetHealthSnapshot> assets,
        IReadOnlyList<AssetEventEnvelope> events)
    {
        var issues = new List<DiagnosticsAiIssue>();

        // 1. 过期采样提供者（StaleProviders）
        foreach (var providerId in summary.StaleProviders)
        {
            issues.Add(new DiagnosticsAiIssue(
                Id: $"stale-provider:{providerId}",
                Source: "DiagnosticsCenter",
                Category: "StaleProvider",
                Severity: "Critical",
                Title: $"诊断采样提供者 '{providerId}' 数据已过期",
                Summary: $"提供者 '{providerId}' 最近一次健康采样失败，当前资产状态可能滞后。",
                PriorityRank: 1,
                Remediation: $"检查 '{providerId}' 对应的硬件驱动/子系统进程状态及后台日志。"));
        }

        // 2. 资产健康与节点/资产耗时瓶颈
        foreach (var asset in assets)
        {
            if (asset.Level == AssetHealthLevel.Faulted)
            {
                issues.Add(new DiagnosticsAiIssue(
                    Id: $"asset-faulted:{asset.Key}",
                    Source: "DiagnosticsCenter",
                    Category: "AssetHealth",
                    Severity: "Critical",
                    Title: $"{asset.Kind} 资产 '{asset.Name}' 处于 Faulted 状态",
                    Summary: asset.Error ?? $"资产状态={asset.State}，连接={(asset.Connected ? "已连接" : "断开")}。",
                    PriorityRank: 1,
                    Detail: $"Id={asset.Id}, Driver={asset.Driver}, Activity={asset.Activity}",
                    Remediation: "检查设备供电/通信链路与错误码，必要时重置设备连接或重启驱动。"));
            }
            else if (asset.Level == AssetHealthLevel.Offline || !asset.Connected)
            {
                issues.Add(new DiagnosticsAiIssue(
                    Id: $"asset-offline:{asset.Key}",
                    Source: "DiagnosticsCenter",
                    Category: "AssetConnectivity",
                    Severity: "High",
                    Title: $"{asset.Kind} 资产 '{asset.Name}' 离线或未连接",
                    Summary: asset.Error ?? $"Level={asset.Level}, State={asset.State}, Connected={asset.Connected}。",
                    PriorityRank: 2,
                    Detail: $"Id={asset.Id}, Driver={asset.Driver}",
                    Remediation: "确认设备 IP/串口/USB 物理连接与占用状态，检查端口或网口连通性。"));
            }
            else if (asset.Level == AssetHealthLevel.Degraded)
            {
                issues.Add(new DiagnosticsAiIssue(
                    Id: $"asset-degraded:{asset.Key}",
                    Source: "DiagnosticsCenter",
                    Category: "AssetHealth",
                    Severity: "Medium",
                    Title: $"{asset.Kind} 资产 '{asset.Name}' 性能降级（Degraded）",
                    Summary: asset.Error ?? $"资产状态={asset.State}，活动={asset.Activity}。",
                    PriorityRank: 3,
                    Detail: $"Id={asset.Id}, Driver={asset.Driver}",
                    Remediation: "检查丢帧、重试次数、温度或总线带宽占用情况。"));
            }

            // 指标耗时/队列/丢帧瓶颈检测
            foreach (var key in LatencyMetricKeys)
            {
                if (!TryGetMetric(asset.Metrics, key, out var value) || value < 200.0)
                    continue;

                var isHigh = value >= 500.0;
                issues.Add(new DiagnosticsAiIssue(
                    Id: $"latency-bottleneck:{asset.Key}:{key}",
                    Source: "DiagnosticsCenter",
                    Category: "LatencyBottleneck",
                    Severity: isHigh ? "High" : "Medium",
                    Title: $"资产 '{asset.Name}' 存在耗时瓶颈（{key}={value.ToString("0.##", CultureInfo.InvariantCulture)} ms）",
                    Summary: $"检测到 {key}={value.ToString("0.##", CultureInfo.InvariantCulture)} ms（建议 < 200 ms），可能拖慢整体节拍。",
                    PriorityRank: isHigh ? 2 : 3,
                    Detail: $"Kind={asset.Kind}, Driver={asset.Driver}, Activity={asset.Activity}",
                    Remediation: "排查采集超时、曝光/触发间隔、ROI 尺寸及下游算子/网络 IO 阻塞。"));
                break;
            }

            if (TryGetMetric(asset.Metrics, "queueDepth", out var queueDepth) && queueDepth >= 10)
            {
                issues.Add(new DiagnosticsAiIssue(
                    Id: $"queue-bottleneck:{asset.Key}",
                    Source: "DiagnosticsCenter",
                    Category: "LatencyBottleneck",
                    Severity: "Medium",
                    Title: $"资产 '{asset.Name}' 队列积压（queueDepth={queueDepth:0}）",
                    Summary: "待处理队列深度偏高，存在处理吞吐不足或下游阻塞风险。",
                    PriorityRank: 3,
                    Remediation: "提升工作进程并发度或降低触发频率，核查慢节点耗时。"));
            }
        }

        // 3. 异常诊断事件
        var abnormalEvents = events
            .Where(e => e.Severity is AssetEventSeverity.Critical or AssetEventSeverity.Error or AssetEventSeverity.Warning
                || string.Equals(e.Type, "AssetRemoved", StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Type, "ErrorChanged", StringComparison.OrdinalIgnoreCase))
            .Take(20)
            .ToArray();

        foreach (var evt in abnormalEvents)
        {
            var isSevere = evt.Severity is AssetEventSeverity.Critical or AssetEventSeverity.Error;
            issues.Add(new DiagnosticsAiIssue(
                Id: $"event:{evt.EventId}",
                Source: "DiagnosticsEvents",
                Category: "AbnormalEvent",
                Severity: evt.Severity switch
                {
                    AssetEventSeverity.Critical => "Critical",
                    AssetEventSeverity.Error => "High",
                    _ => "Medium"
                },
                Title: $"[{evt.Type}] {evt.AssetName}（{evt.Severity}）",
                Summary: evt.Message,
                PriorityRank: isSevere ? 1 : 3,
                Detail: $"Time={evt.Timestamp:O}, Kind={evt.Kind}, Level={evt.Level}, State={evt.State}",
                Remediation: "结合现场运行日志与对应资产状态变化上下文定位瞬断或异常原因。"));
        }

        return issues
            .OrderBy(i => i.PriorityRank)
            .ThenBy(i => i.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool TryGetMetric(IReadOnlyDictionary<string, double> metrics, string key, out double value)
    {
        if (metrics.TryGetValue(key, out value) && double.IsFinite(value))
            return true;

        foreach (var pair in metrics)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase) && double.IsFinite(pair.Value))
            {
                value = pair.Value;
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static IReadOnlyList<string> BuildCenterChecklist(IReadOnlyList<DiagnosticsAiIssue> issues)
    {
        if (issues.Count == 0)
            return ["当前所有受管资产健康、无异常事件与耗时瓶颈，保持常规巡检即可。"];

        return issues
            .Take(12)
            .Select((issue, index) => $"{index + 1}. [{issue.Severity}] {issue.Title} -> {issue.Remediation ?? issue.Summary}")
            .ToArray();
    }

    private static IReadOnlyList<string> BuildCenterPriorityOrder(IReadOnlyList<DiagnosticsAiIssue> issues)
    {
        if (issues.Count == 0)
            return ["无需排障：现场资产与事件流均处于健康状态。"];

        var order = new List<string>();
        var p1 = issues.Where(i => i.PriorityRank == 1).ToArray();
        var p2 = issues.Where(i => i.PriorityRank == 2).ToArray();
        var p3 = issues.Where(i => i.PriorityRank >= 3).ToArray();

        if (p1.Length > 0)
            order.Add($"P1 立即处置（{p1.Length} 项）：先恢复故障资产/过期采样/严重告警（{string.Join("、", p1.Take(3).Select(x => x.Title))}）。");
        if (p2.Length > 0)
            order.Add($"P2 链路与高耗时排查（{p2.Length} 项）：处理离线资产与高耗时瓶颈（{string.Join("、", p2.Take(3).Select(x => x.Title))}）。");
        if (p3.Length > 0)
            order.Add($"P3 性能与告警优化（{p3.Length} 项）：跟进降级资产、队列积压与警告事件。");

        return order;
    }

    private static string ResolveCenterOverallStatus(DiagnosticsSummary summary, IReadOnlyList<DiagnosticsAiIssue> issues)
    {
        if (summary.Faulted > 0 || summary.StaleProviders.Count > 0 || issues.Any(i => i.Severity == "Critical"))
            return "Critical";
        if (summary.Offline > 0 || summary.Degraded > 0 || issues.Any(i => i.Severity is "High" or "Medium"))
            return "Degraded";
        return "Healthy";
    }

    private static string BuildCenterRuleSummary(
        DiagnosticsSummary summary,
        int assetCount,
        int eventCount,
        string overallStatus,
        IReadOnlyList<DiagnosticsAiIssue> issues)
    {
        var sb = new StringBuilder();
        sb.Append($"现场诊断中心 AI 摘要（整体状态：{overallStatus}）：");
        sb.Append($"受管资产 {assetCount} 个（健康 {summary.Healthy}、降级 {summary.Degraded}、故障 {summary.Faulted}、离线 {summary.Offline}），");
        sb.Append($"过期采样提供者 {summary.StaleProviders.Count} 个，近期诊断事件 {eventCount} 条。");
        if (issues.Count > 0)
            sb.Append($"共识别 {issues.Count} 项排障线索，优先处理：{issues[0].Title}。");
        else
            sb.Append("未检测到故障资产、异常事件或显著耗时瓶颈。");
        return sb.ToString();
    }
}
