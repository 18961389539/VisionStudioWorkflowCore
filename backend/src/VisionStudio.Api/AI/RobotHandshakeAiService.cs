using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api.AI;

public sealed record HandshakeAiDiagnoseRequest(
    string? StationId = null,
    bool UseAiNarrative = true);

public sealed record HandshakeAiFinding(
    string Severity,
    string Category,
    string Title,
    string Detail,
    string RecommendedAction,
    string? StationId = null);

public sealed record HandshakeAiDiagnoseResponse(
    string DiagnosisId,
    string? StationId,
    string OverallHealth,
    bool WriteOperationIssued,
    int TotalStations,
    int FaultedStations,
    int PendingAckStations,
    StationHandshakePersistenceMetrics PersistenceMetrics,
    IReadOnlyList<VisionStationHandshakeView> Stations,
    IReadOnlyList<HandshakeAiFinding> Findings,
    IReadOnlyList<string> Recommendations,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 机器人/工位握手只读 AI 诊断服务：
/// - 仅通过 StationHandshakeService.List() 与 GetPersistenceMetrics() 读取内存快照与持久化指标；
/// - 严格只读，绝不执行任何设备触发、运动控制、状态轮询落盘或 ACK 确认写入操作；
/// - 检测 Faulted 工位、未确认结果积压、持久化写入失败与 P95 写入延迟过高（&gt;50ms）；
/// - 支持在线 NarrativeClient 总结与离线规则回退，并将调用轨迹写入 AiInvocationAuditStore。
/// </summary>
public sealed class RobotHandshakeAiService(
    StationHandshakeService handshakes,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private const double P95WriteLatencyThresholdMs = 50.0;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉机器人与工位握手诊断只读顾问。请仅根据提供的工位握手状态快照、"
        + "SQLite 持久化指标与结构化问题发现，用简体中文给出清晰的根因总结与排障建议。"
        + "禁止编造未观测到的工位数据，禁止声称已执行任何设备控制、复位或 ACK 写入操作。";

    public async Task<HandshakeAiDiagnoseResponse> DiagnoseAsync(
        HandshakeAiDiagnoseRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        var req = request ?? new HandshakeAiDiagnoseRequest();
        var requestedStationId = string.IsNullOrWhiteSpace(req.StationId) ? null : req.StationId.Trim();

        var diagnosisId = $"handshake-diag-{Guid.NewGuid():N}"[..24];
        var traceId = $"ai-handshake-{Guid.NewGuid():N}"[..24];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var allStations = handshakes.List();
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "StationHandshakeService.List",
            $"stationId={requestedStationId ?? "*"}",
            "Success",
            sw.ElapsedMilliseconds,
            $"totalStations={allStations.Count}"));

        sw.Restart();
        var metrics = handshakes.GetPersistenceMetrics();
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "StationHandshakeService.GetPersistenceMetrics",
            "metrics",
            "Success",
            sw.ElapsedMilliseconds,
            $"totalWrites={metrics.TotalWrites}, failedWrites={metrics.FailedWrites}, p95Ms={metrics.P95WriteDurationMs:F2}"));

        IReadOnlyList<VisionStationHandshakeView> targetStations = requestedStationId is null
            ? allStations
            : allStations
                .Where(s => string.Equals(s.StationId, requestedStationId, StringComparison.OrdinalIgnoreCase))
                .ToArray();

        var findings = new List<HandshakeAiFinding>();

        if (requestedStationId is not null && targetStations.Count == 0)
        {
            findings.Add(new HandshakeAiFinding(
                Severity: "Warning",
                Category: "StationAvailability",
                Title: $"未找到指定工位 '{requestedStationId}' 的握手会话",
                Detail: $"当前内存状态表中共有 {allStations.Count} 个工位，但不存在 '{requestedStationId}'。",
                RecommendedAction: "确认 PLC/机器人工位 ID 配置是否一致，或确认该工位是否已发起过至少一次握手周期。",
                StationId: requestedStationId));
        }

        var faultedCount = 0;
        var pendingAckCount = 0;

        foreach (var station in targetStations)
        {
            if (station.State == VisionStationHandshakeState.Faulted)
            {
                faultedCount++;
                var cycleInfo = station.CurrentCycle is not null
                    ? $"CycleId={station.CurrentCycle.CycleId}"
                    : "无活动周期";
                findings.Add(new HandshakeAiFinding(
                    Severity: "Critical",
                    Category: "StationFault",
                    Title: $"工位 {station.StationId} 处于 Faulted 故障状态",
                    Detail: $"FaultCode={station.FaultCode ?? "UNKNOWN"}，LastStatusCode={station.LastStatusCode ?? "N/A"}，{cycleInfo}，Connected={station.Connected}。",
                    RecommendedAction: "排查相机/PLC 通信或持久化异常原因，确认现场机械手处于安全位置后，由人工或上位机显式执行 Reset 恢复。",
                    StationId: station.StationId));
            }

            var hasPendingAck = station.State is VisionStationHandshakeState.ResultReady
                or VisionStationHandshakeState.AwaitingResultAck;
            if (hasPendingAck)
            {
                pendingAckCount++;
                var waitingSince = station.ResultPublishedAt ?? station.UpdatedAt;
                var waitingSeconds = Math.Max(0, (now - waitingSince).TotalSeconds);
                var severity = (!station.Connected || waitingSeconds >= 10.0) ? "Critical" : "Warning";
                var stateLabel = station.State == VisionStationHandshakeState.AwaitingResultAck
                    ? "等待 PLC 确认结果 (AwaitingResultAck)"
                    : "结果已就绪待发布 (ResultReady)";

                findings.Add(new HandshakeAiFinding(
                    Severity: severity,
                    Category: "PendingResultAck",
                    Title: $"工位 {station.StationId} 存在未确认结果积压",
                    Detail: $"当前状态为 {stateLabel}，CycleId={station.CurrentCycle?.CycleId ?? "N/A"}，ResultId={station.Result?.ResultId ?? "N/A"}，已等待 {waitingSeconds:F1}s，Connected={station.Connected}。",
                    RecommendedAction: "检查 PLC/机器人是否已读取结果并回写 ResultAck 信号；若通信中断，先重连并读取当前未确认结果再决定重发或确认。",
                    StationId: station.StationId));
            }
            else if (!station.Connected && station.State != VisionStationHandshakeState.Ready)
            {
                findings.Add(new HandshakeAiFinding(
                    Severity: "Warning",
                    Category: "Connection",
                    Title: $"工位 {station.StationId} 通信断开且周期未完成",
                    Detail: $"当前状态为 {station.State}，Connected=false，CycleId={station.CurrentCycle?.CycleId ?? "N/A"}。",
                    RecommendedAction: "检查 PLC/机器人链路与心跳状态，恢复连接后执行 Resync/Reconnect 同步工位上下文。",
                    StationId: station.StationId));
            }
        }

        if (metrics.FailedWrites > 0)
        {
            findings.Add(new HandshakeAiFinding(
                Severity: "Critical",
                Category: "PersistenceFailure",
                Title: "握手状态持久化存在写入失败记录",
                Detail: $"累计写入 {metrics.TotalWrites} 次，失败 {metrics.FailedWrites} 次，最近一次写入耗时 {metrics.LastWriteDurationMs:F2}ms。",
                RecommendedAction: "立即检查 SQLite WAL 数据库所在磁盘可用空间、文件锁冲突及目录读写权限，防止工位状态无法落盘导致安全停机。"));
        }

        if (metrics.P95WriteDurationMs > P95WriteLatencyThresholdMs)
        {
            var severity = metrics.P95WriteDurationMs > 200.0 ? "Critical" : "Warning";
            findings.Add(new HandshakeAiFinding(
                Severity: severity,
                Category: "PersistenceLatency",
                Title: $"握手持久化 P95 写入延迟过高（{metrics.P95WriteDurationMs:F2}ms > {P95WriteLatencyThresholdMs:F0}ms）",
                Detail: $"P95={metrics.P95WriteDurationMs:F2}ms，平均={metrics.AverageWriteDurationMs:F2}ms，最大={metrics.MaxWriteDurationMs:F2}ms，总写入={metrics.TotalWrites} 次。",
                RecommendedAction: "检查磁盘 I/O 负载、杀毒软件对 SQLite WAL 目录的实时扫描，或确认握手数据库是否部署在本地高速 SSD 上。"));
        }

        var orderedFindings = findings
            .OrderBy(f => SeverityRank(f.Severity))
            .ThenBy(f => f.StationId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var overallHealth = orderedFindings.Any(f => f.Severity == "Critical")
            ? "Critical"
            : orderedFindings.Any(f => f.Severity == "Warning")
                ? "Warning"
                : "Healthy";

        var recommendations = orderedFindings
            .Select(f => f.RecommendedAction)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var summary = BuildSummary(
            requestedStationId,
            targetStations.Count,
            faultedCount,
            pendingAckCount,
            metrics,
            overallHealth,
            orderedFindings.Length);

        var finalNarrative = BuildLocalNarrative(
            requestedStationId,
            overallHealth,
            targetStations.Count,
            faultedCount,
            pendingAckCount,
            metrics,
            orderedFindings);

        var providerId = "local-rules";
        var modelVersion = "deterministic-v1";
        var aiUsed = false;

        if (req.UseAiNarrative)
        {
            try
            {
                var client = providers.NarrativeClient;
                if (client is not null)
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        stationId = requestedStationId,
                        overallHealth,
                        totalStations = targetStations.Count,
                        faultedStations = faultedCount,
                        pendingAckStations = pendingAckCount,
                        persistenceMetrics = metrics,
                        findings = orderedFindings
                    }, JsonOptions);

                    var completion = await client.CompleteAsync(new AiCompletionRequest(
                        Purpose: "robot-handshake-diagnose",
                        SystemPrompt: SystemPrompt,
                        UserPrompt: $"请根据以下机器人/工位握手只读诊断结果生成简洁排障总结：\n{payload}",
                        ContainsCustomerImage: false,
                        MaxOutputChars: 2000), ct).ConfigureAwait(false);

                    providerId = client.Descriptor.Id;
                    modelVersion = client.Descriptor.Model;
                    if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                    {
                        finalNarrative = completion.Text.Trim();
                        aiUsed = true;
                    }
                }
            }
            catch
            {
                // 在线模型不可用时静默回退至本地规则总结
            }
        }

        var userPromptSummary = $"stationId={requestedStationId ?? "*"}, stations={targetStations.Count}, faulted={faultedCount}, pendingAck={pendingAckCount}, p95WriteMs={metrics.P95WriteDurationMs:F2}";
        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "robot-handshake-diagnose",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: SystemPrompt,
            UserPrompt: userPromptSummary,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: summary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new HandshakeAiDiagnoseResponse(
            DiagnosisId: diagnosisId,
            StationId: requestedStationId,
            OverallHealth: overallHealth,
            WriteOperationIssued: false,
            TotalStations: targetStations.Count,
            FaultedStations: faultedCount,
            PendingAckStations: pendingAckCount,
            PersistenceMetrics: metrics,
            Stations: targetStations,
            Findings: orderedFindings,
            Recommendations: recommendations,
            Summary: summary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "Critical" => 0,
        "Warning" => 1,
        _ => 2
    };

    private static string BuildSummary(
        string? stationId,
        int stationCount,
        int faultedCount,
        int pendingAckCount,
        StationHandshakePersistenceMetrics metrics,
        string overallHealth,
        int findingCount)
    {
        var scope = stationId is null ? $"共 {stationCount} 个工位" : $"工位 {stationId}";
        return $"{scope}握手健康度={overallHealth}，Faulted={faultedCount}，未确认结果积压={pendingAckCount}，"
            + $"持久化失败={metrics.FailedWrites}，P95 写入延迟={metrics.P95WriteDurationMs:F2}ms，共识别 {findingCount} 项发现。";
    }

    private static string BuildLocalNarrative(
        string? stationId,
        string overallHealth,
        int stationCount,
        int faultedCount,
        int pendingAckCount,
        StationHandshakePersistenceMetrics metrics,
        IReadOnlyList<HandshakeAiFinding> findings)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[机器人/工位握手只读诊断] 范围={(stationId ?? "全部工位")}，健康度={overallHealth}");
        sb.AppendLine($"工位概览：检查 {stationCount} 个工位，Faulted={faultedCount}，未确认积压={pendingAckCount}。");
        sb.AppendLine($"持久化指标：总写入 {metrics.TotalWrites} 次，失败 {metrics.FailedWrites} 次，P95 延迟 {metrics.P95WriteDurationMs:F2}ms（阈值 {P95WriteLatencyThresholdMs:F0}ms）。");

        if (findings.Count == 0)
        {
            sb.AppendLine("未检测到工位故障、未确认结果积压或持久化性能异常。");
        }
        else
        {
            sb.AppendLine("诊断发现与建议：");
            foreach (var finding in findings)
            {
                sb.AppendLine($"- [{finding.Severity}] {finding.Title}：{finding.Detail}");
                sb.AppendLine($"  建议：{finding.RecommendedAction}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}
