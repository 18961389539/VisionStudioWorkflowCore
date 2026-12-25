using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Api.AI;

public sealed record CameraSyncAiDiagnoseRequest(
    int HistoryLimit = 100,
    int MinimumSamples = 20,
    bool UseAiNarrative = true);

public sealed record CameraSyncAiFinding(
    string Severity,
    string Category,
    string Title,
    string Detail,
    string RecommendedFix,
    IReadOnlyList<string>? AffectedCameraIds = null);

public sealed record CameraSyncAiDiagnoseResponse(
    string DiagnosisId,
    string GroupId,
    string GroupName,
    string Driver,
    IReadOnlyList<string> CameraIds,
    string OverallHealth,
    bool HardwareCommandIssued,
    IReadOnlyList<CameraSyncAiFinding> Findings,
    CameraSynchronizationStatistics Statistics,
    CameraSynchronizationPtpDiagnostics PtpDiagnostics,
    GigENetworkAssessment? GigEAssessment,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 相机与硬件同步调试只读 AI 诊断服务：
/// - 读取同步组配置、近期运行统计、PTP 诊断与 GigE 网络诊断数据；
/// - 识别 PTP 偏移超限/未锁定、GigE 丢包/巨帧/接收缓冲、硬触发抖动/超时与多相机曝光窗口错配；
/// - 严格只读，绝不下发任何网卡或相机控制命令；
/// - 支持在线 NarrativeClient 总结与离线规则回退，并将结构化调用轨迹写入 AiInvocationAuditStore。
/// </summary>
public sealed class CameraSyncAiService(
    CameraSynchronizationService synchronization,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore,
    GigENetworkDiagnosticsService? gigeDiagnostics = null,
    CameraManager? cameras = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉相机与硬件同步调试只读诊断顾问。请仅根据提供的同步组配置、运行统计、PTP 诊断、"
        + "GigE 网络诊断与结构化问题发现，用简体中文给出清晰的根因总结与排障优先级建议。"
        + "禁止编造未观测到的硬件数据，禁止声称已修改网卡或相机参数。";

    public async Task<CameraSyncAiDiagnoseResponse> DiagnoseGroupAsync(
        string groupId,
        CameraSyncAiDiagnoseRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(groupId))
            throw new ArgumentException("Synchronization groupId is required.", nameof(groupId));

        var req = request ?? new CameraSyncAiDiagnoseRequest();
        var historyLimit = Math.Clamp(req.HistoryLimit, 20, 500);
        var minimumSamples = Math.Clamp(req.MinimumSamples, 5, 500);

        var diagnosisId = $"camsync-diag-{Guid.NewGuid():N}"[..24];
        var traceId = $"ai-camsync-{Guid.NewGuid():N}"[..24];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var group = await synchronization.GetAsync(groupId.Trim(), ct).ConfigureAwait(false);
        var history = await synchronization.ListRunsAsync(group.Id, historyLimit, ct).ConfigureAwait(false);
        var statistics = await synchronization.GetStatisticsAsync(group.Id, historyLimit, minimumSamples, ct).ConfigureAwait(false);
        var ptpDiagnostics = await synchronization.GetPtpDiagnosticsAsync(group.Id, historyLimit, ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "CameraSynchronizationService.ReadDiagnostics",
            $"groupId={group.Id}, limit={historyLimit}, minSamples={minimumSamples}",
            "Success",
            sw.ElapsedMilliseconds,
            $"runs={history.Count}, completionRate={statistics.CompletionRate:P1}, ptpReadyRuns={ptpDiagnostics.PtpReadyRuns}"));

        CameraSynchronizationGroupStatus? liveStatus = null;
        sw.Restart();
        try
        {
            liveStatus = await synchronization.GetStatusAsync(group.Id, ct).ConfigureAwait(false);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "CameraSynchronizationService.GetStatusAsync",
                $"groupId={group.Id}",
                "Success",
                sw.ElapsedMilliseconds,
                $"ready={liveStatus.Ready}, ptpReady={liveStatus.PtpReady}"));
        }
        catch (Exception ex)
        {
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "CameraSynchronizationService.GetStatusAsync",
                $"groupId={group.Id}",
                "Skipped",
                sw.ElapsedMilliseconds,
                ex.Message));
        }

        GigENetworkDiagnostics? gige = null;
        IReadOnlyList<GigENetworkTrendPoint> trend = [];
        sw.Restart();
        if (gigeDiagnostics is not null)
        {
            try
            {
                gige = await gigeDiagnostics.GetGroupAsync(group.Id, historyLimit, ct).ConfigureAwait(false);
                trend = gige.Trend;
                sw.Stop();
                toolCalls.Add(new AiToolCallRecord(
                    "GigENetworkDiagnosticsService.GetGroupAsync",
                    $"groupId={group.Id}, limit={historyLimit}",
                    "Success",
                    sw.ElapsedMilliseconds,
                    $"status={gige.Assessment.Status}, cameras={gige.Cameras.Count}"));
            }
            catch (Exception ex)
            {
                trend = GigENetworkDiagnosticsService.BuildTransportTrend(history);
                sw.Stop();
                toolCalls.Add(new AiToolCallRecord(
                    "GigENetworkDiagnosticsService.GetGroupAsync",
                    $"groupId={group.Id}, limit={historyLimit}",
                    "Fallback",
                    sw.ElapsedMilliseconds,
                    $"Fallback to BuildTransportTrend: {ex.Message}"));
            }
        }
        else
        {
            trend = GigENetworkDiagnosticsService.BuildTransportTrend(history);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "GigENetworkDiagnosticsService.BuildTransportTrend",
                $"groupId={group.Id}, runs={history.Count}",
                "Success",
                sw.ElapsedMilliseconds,
                $"trendPoints={trend.Count}"));
        }

        var cameraSnapshots = await InspectCamerasReadOnlyAsync(group, ct).ConfigureAwait(false);

        var findings = new List<CameraSyncAiFinding>();
        AnalyzePtp(group, statistics, ptpDiagnostics, liveStatus, findings);
        AnalyzeGigENetwork(group, gige, trend, history, cameraSnapshots, findings);
        AnalyzeTriggerTiming(group, statistics, history, liveStatus, cameraSnapshots, findings);
        AnalyzeExposureWindows(group, cameraSnapshots, findings);

        var orderedFindings = findings
            .OrderBy(f => SeverityRank(f.Severity))
            .ThenBy(f => f.Category, StringComparer.Ordinal)
            .ToArray();

        var overallHealth = orderedFindings.Any(f => string.Equals(f.Severity, "Critical", StringComparison.OrdinalIgnoreCase))
            ? "Critical"
            : orderedFindings.Any(f => string.Equals(f.Severity, "Warning", StringComparison.OrdinalIgnoreCase))
                ? "Warning"
                : "Healthy";

        var summary = BuildSummary(group, overallHealth, orderedFindings, statistics);
        var localNarrative = BuildLocalNarrative(group, overallHealth, orderedFindings, statistics, ptpDiagnostics, gige?.Assessment);

        var providerId = "local-rules";
        var modelVersion = "camera-sync-diag-v1";
        var aiUsed = false;
        var finalNarrative = localNarrative;

        var client = req.UseAiNarrative ? providers.NarrativeClient : null;
        if (client is not null)
        {
            try
            {
                using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
                if (health.Online)
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        group = new
                        {
                            group.Id,
                            group.Name,
                            group.Driver,
                            group.CameraIds,
                            group.RequirePtpLocked,
                            group.MaxPtpOffsetNs,
                            group.MaxTriggerSkewUs
                        },
                        overallHealth,
                        statistics = new
                        {
                            statistics.TotalRuns,
                            statistics.CompletedRuns,
                            statistics.FailedRuns,
                            statistics.CompletionRate,
                            statistics.TolerancePassRate,
                            statistics.AverageSkewUs,
                            statistics.P95SkewUs,
                            statistics.P99SkewUs,
                            statistics.MaxSkewUs
                        },
                        ptp = new
                        {
                            ptpDiagnostics.RunsWithPtpEvidence,
                            ptpDiagnostics.PtpReadyRuns,
                            ptpDiagnostics.PtpNotReadyRuns,
                            ptpDiagnostics.InconsistentMasterClockRuns,
                            ptpDiagnostics.MaxAbsOffsetNs,
                            ptpDiagnostics.P95MaxAbsOffsetNs,
                            ptpDiagnostics.OffsetSkewPearsonCorrelation
                        },
                        gigeAssessment = gige?.Assessment,
                        findings = orderedFindings
                    }, JsonOptions);

                    var completion = await client.CompleteAsync(new AiCompletionRequest(
                        Purpose: "camera-sync-diagnose",
                        SystemPrompt: SystemPrompt,
                        UserPrompt: $"请根据以下相机同步组结构化诊断结果生成简洁工程排查总结：\n{payload}",
                        ContainsCustomerImage: false,
                        MaxOutputChars: 2500), ct).ConfigureAwait(false);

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

        var userPromptSummary = $"groupId={group.Id}, historyLimit={historyLimit}, minimumSamples={minimumSamples}, cameras={group.CameraIds.Count}";
        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "camera-sync-diagnose",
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

        return new CameraSyncAiDiagnoseResponse(
            DiagnosisId: diagnosisId,
            GroupId: group.Id,
            GroupName: group.Name,
            Driver: group.Driver,
            CameraIds: group.CameraIds,
            OverallHealth: overallHealth,
            HardwareCommandIssued: false,
            Findings: orderedFindings,
            Statistics: statistics,
            PtpDiagnostics: ptpDiagnostics,
            GigEAssessment: gige?.Assessment,
            Summary: summary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private sealed record ReadOnlyCameraSnapshot(
        string CameraId,
        CameraDescriptor? Descriptor,
        CameraCommissioningProfile? Profile,
        CameraTransportTelemetry? Transport);

    private async Task<IReadOnlyList<ReadOnlyCameraSnapshot>> InspectCamerasReadOnlyAsync(
        CameraSynchronizationGroup group,
        CancellationToken ct)
    {
        if (cameras is null)
            return [];

        var list = new List<ReadOnlyCameraSnapshot>(group.CameraIds.Count);
        foreach (var cameraId in group.CameraIds)
        {
            CameraDescriptor? descriptor = null;
            CameraCommissioningProfile? profile = null;
            CameraTransportTelemetry? transport = null;

            try { descriptor = cameras.Get(cameraId); } catch { /* 相机未挂载时跳过在线快照 */ }
            try { profile = await cameras.ReadCommissioningProfileAsync(cameraId, ct).ConfigureAwait(false); } catch { /* 忽略未实现的特征读取 */ }
            try { transport = cameras.GetTransportTelemetry(cameraId); } catch { /* 忽略不可用的传输遥测 */ }

            list.Add(new ReadOnlyCameraSnapshot(cameraId, descriptor, profile, transport));
        }

        return list;
    }

    private static void AnalyzePtp(
        CameraSynchronizationGroup group,
        CameraSynchronizationStatistics statistics,
        CameraSynchronizationPtpDiagnostics ptp,
        CameraSynchronizationGroupStatus? liveStatus,
        List<CameraSyncAiFinding> findings)
    {
        var unreadyCameras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offsetExceededCameras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var masterSwitchCameras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cam in ptp.Cameras)
        {
            if (cam.ReadyRate < 1.0)
                unreadyCameras.Add(cam.CameraId);
            if (cam.MaxAbsOffsetNs is { } maxOff && maxOff > group.MaxPtpOffsetNs)
                offsetExceededCameras.Add(cam.CameraId);
            if (cam.MasterClockChanges > 0)
                masterSwitchCameras.Add(cam.CameraId);
        }

        if (liveStatus is not null)
        {
            foreach (var member in liveStatus.Members)
            {
                var ts = member.TimeSync;
                if (!ts.PtpEnabled || ts.State is not (CameraPtpClockState.Locked or CameraPtpClockState.Master))
                    unreadyCameras.Add(member.CameraId);
                if (ts.OffsetFromMasterNs is { } off && Math.Abs(off) > group.MaxPtpOffsetNs)
                    offsetExceededCameras.Add(member.CameraId);
            }
        }

        var hasOffsetBreach = (ptp.MaxAbsOffsetNs is { } overallMax && overallMax > group.MaxPtpOffsetNs) || offsetExceededCameras.Count > 0;
        var hasNotLocked = (liveStatus is not null && !liveStatus.PtpReady) || ptp.PtpNotReadyRuns > 0 || unreadyCameras.Count > 0;

        if (hasOffsetBreach || hasNotLocked)
        {
            var affected = offsetExceededCameras.Union(unreadyCameras, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
            var severity = group.RequirePtpLocked ? "Critical" : "Warning";
            var detailParts = new List<string>();
            if (ptp.PtpNotReadyRuns > 0)
                detailParts.Add($"历史 {ptp.RunsWithPtpEvidence} 次带 PTP 取证的运行中有 {ptp.PtpNotReadyRuns} 次未锁定/未就绪");
            if (ptp.MaxAbsOffsetNs is { } maxNs)
                detailParts.Add($"最大 PTP 偏移 {maxNs} ns（阈值 {group.MaxPtpOffsetNs} ns）");
            if (liveStatus is not null && !liveStatus.PtpReady)
                detailParts.Add("当前实时状态显示组内存在未锁定 PTP 的相机");
            if (ptp.OffsetSkewPearsonCorrelation is >= 0.65)
                detailParts.Add($"PTP 偏移与触发偏斜高度相关(r={ptp.OffsetSkewPearsonCorrelation:F2})");

            findings.Add(new CameraSyncAiFinding(
                Severity: severity,
                Category: "PTP",
                Title: hasOffsetBreach ? "PTP 时钟偏移超限或未锁定" : "PTP 时钟未锁定",
                Detail: string.Join("；", detailParts) + "。",
                RecommendedFix: "检查交换机 PTP/IEEE-1588 边界时钟配置与主时钟稳定性，确认相机均启用 PTP 并等待进入 Locked/Slave 稳态后再执行同步触发。",
                AffectedCameraIds: affected));
        }

        if (ptp.InconsistentMasterClockRuns > 0 || masterSwitchCameras.Count > 0)
        {
            findings.Add(new CameraSyncAiFinding(
                Severity: group.RequirePtpLocked ? "Critical" : "Warning",
                Category: "PTP",
                Title: "PTP 主时钟（Grandmaster）不一致或发生切换",
                Detail: $"检测到 {ptp.InconsistentMasterClockRuns} 次运行存在主时钟不一致，可能因 BMCA 抢占导致各相机锁定到不同时钟源。",
                RecommendedFix: "固定网络中唯一高优先级 Grandmaster 时钟（降低 Priority1），禁用非预期相机参与 Master 竞选。",
                AffectedCameraIds: masterSwitchCameras.OrderBy(x => x).ToArray()));
        }

        if (group.RequirePtpLocked && statistics.TotalRuns > 0 && statistics.HostArrivalRuns > 0 && statistics.DevicePtpRuns == 0)
        {
            findings.Add(new CameraSyncAiFinding(
                Severity: "Warning",
                Category: "PTP",
                Title: "同步时间戳退化为主机到达时间（host-arrival）",
                Detail: $"组配置要求 PTP 锁定，但近期 {statistics.HostArrivalRuns} 次运行均回退为 host-arrival 基准，无法精确反映设备侧曝光同步偏差。",
                RecommendedFix: "确认驱动已开启设备端 PTP 时间戳映射并在相机参数中启用 PTP。",
                AffectedCameraIds: group.CameraIds));
        }
    }

    private static void AnalyzeGigENetwork(
        CameraSynchronizationGroup group,
        GigENetworkDiagnostics? gige,
        IReadOnlyList<GigENetworkTrendPoint> trend,
        IReadOnlyList<CameraSynchronizationRunRecord> history,
        IReadOnlyList<ReadOnlyCameraSnapshot> cameraSnapshots,
        List<CameraSyncAiFinding> findings)
    {
        // 1. 丢包 / 错包 / 重传 / 丢帧分析
        double? packetIssueRate = gige?.Assessment.AggregatePacketIssueRate;
        double? frameIssueRate = gige?.Assessment.AggregateFrameIssueRate;
        double? resendRate = gige?.Assessment.AggregateResendRequestRate;

        long totalLostPackets = trend.Sum(x => x.LostPacketsDelta + x.FailedPacketsDelta);
        long totalReceivedPackets = trend.Sum(x => x.ReceivedPacketsDelta);
        long totalLostFrames = trend.Sum(x => x.LostFramesDelta + x.FailedFramesDelta);
        long totalReceivedFrames = trend.Sum(x => x.ReceivedFramesDelta);
        long totalResends = trend.Sum(x => x.ResendRequestsDelta);
        long totalUnderruns = trend.Sum(x => x.BufferUnderrunsDelta);
        long totalResyncs = trend.Sum(x => x.ResynchronizationsDelta);

        if (packetIssueRate is null && totalReceivedPackets + totalLostPackets > 0)
            packetIssueRate = totalLostPackets / (double)(totalReceivedPackets + totalLostPackets);
        if (frameIssueRate is null && totalReceivedFrames + totalLostFrames > 0)
            frameIssueRate = totalLostFrames / (double)(totalReceivedFrames + totalLostFrames);
        if (resendRate is null && totalReceivedPackets + totalLostPackets > 0)
            resendRate = totalResends / (double)(totalReceivedPackets + totalLostPackets);

        // 单次运行或实时遥测中的累计丢包兜底检测
        var latestTransportSnapshots = history.OrderByDescending(x => x.CompletedAt)
            .SelectMany(x => x.TransportSnapshots ?? [])
            .GroupBy(x => x.CameraId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToArray();

        var liveTransports = cameraSnapshots
            .Where(x => x.Transport is not null)
            .Select(x => x.Transport!)
            .ToArray();

        var allTransports = liveTransports.Length > 0 ? liveTransports : latestTransportSnapshots;
        var lossCameras = allTransports
            .Where(t => (t.LostPackets ?? 0) > 0 || (t.FailedPackets ?? 0) > 0 || (t.LostFrames ?? 0) > 0 || (t.FailedFrames ?? 0) > 0)
            .Select(t => t.CameraId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x)
            .ToArray();

        if (packetIssueRate is > 0.001 || frameIssueRate is > 0.005 || resendRate is > 0.01 || lossCameras.Length > 0)
        {
            var isCritical = packetIssueRate is > 0.001 || frameIssueRate is > 0.005 || resendRate is > 0.01;
            var details = new List<string>();
            if (packetIssueRate is > 0)
                details.Add($"包丢失/错误率 {packetIssueRate.Value:P3}");
            if (frameIssueRate is > 0)
                details.Add($"帧丢失/错误率 {frameIssueRate.Value:P3}");
            if (resendRate is > 0)
                details.Add($"重传请求率 {resendRate.Value:P3}");
            if (lossCameras.Length > 0 && details.Count == 0)
                details.Add($"相机遥测累计存在丢包或丢帧（{string.Join(", ", lossCameras)}）");

            findings.Add(new CameraSyncAiFinding(
                Severity: isCritical ? "Critical" : "Warning",
                Category: "GigENetwork",
                Title: "GigE 网络丢包或重传率偏高",
                Detail: string.Join("，", details) + "，可能导致图像撕裂、帧超时或同步偏斜增大。",
                RecommendedFix: "检查千兆/万兆网线、交换机端口流控与链路协商速率；在多相机共享网卡/上行链路时适当增大 Inter-Packet Delay（包间延迟）以削峰。",
                AffectedCameraIds: lossCameras.Length > 0 ? lossCameras : group.CameraIds));
        }

        // 2. 未启用巨帧（Jumbo Frame）或 MTU 错配
        var nonJumboCameras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mtuMismatchCameras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var jumboDetails = new List<string>();

        if (gige is not null)
        {
            foreach (var cam in gige.Cameras)
            {
                if (cam.NicMtuBytes is { } mtu && cam.PacketSizeBytes is { } pkt && pkt > mtu)
                {
                    mtuMismatchCameras.Add(cam.CameraId);
                    jumboDetails.Add($"{cam.CameraId} 相机包大小({pkt}B)大于网卡 MTU({mtu}B)");
                }
                else if (cam.NicMtuBytes is <= 1500)
                {
                    nonJumboCameras.Add(cam.CameraId);
                    jumboDetails.Add($"{cam.CameraId} 所在网卡 MTU={cam.NicMtuBytes}B 未启用巨帧");
                }
                else if (cam.PacketSizeBytes is <= 1500)
                {
                    nonJumboCameras.Add(cam.CameraId);
                    jumboDetails.Add($"{cam.CameraId} 相机 PacketSize={cam.PacketSizeBytes}B 未启用巨帧");
                }
                else if (cam.NicMtuBytes is >= 8000 && cam.PacketSizeBytes is < 4000)
                {
                    nonJumboCameras.Add(cam.CameraId);
                    jumboDetails.Add($"{cam.CameraId} 网卡支持巨帧({cam.NicMtuBytes}B)但相机包大小仅 {cam.PacketSizeBytes}B");
                }
            }
        }
        else
        {
            foreach (var snap in cameraSnapshots)
            {
                if (snap.Profile?.PacketSizeBytes is <= 1500)
                {
                    nonJumboCameras.Add(snap.CameraId);
                    jumboDetails.Add($"{snap.CameraId} 相机 PacketSize={snap.Profile.PacketSizeBytes}B（未启用巨帧）");
                }
            }
        }

        if (mtuMismatchCameras.Count > 0)
        {
            findings.Add(new CameraSyncAiFinding(
                Severity: "Critical",
                Category: "GigENetwork",
                Title: "相机 PacketSize 超过网卡 MTU",
                Detail: string.Join("；", jumboDetails) + "，会导致 IP 分片或直接丢包。",
                RecommendedFix: "在网卡属性与交换机端口开启 Jumbo Frame（建议 9014B MTU），或将相机 PacketSize 下调至不超过网卡 MTU。",
                AffectedCameraIds: mtuMismatchCameras.OrderBy(x => x).ToArray()));
        }
        else if (nonJumboCameras.Count > 0)
        {
            findings.Add(new CameraSyncAiFinding(
                Severity: "Warning",
                Category: "GigENetwork",
                Title: "未启用巨帧（Jumbo Frame）",
                Detail: string.Join("；", jumboDetails) + "，高带宽多相机同步时 UDP 包频过高易引发 CPU 中断瓶颈与丢包。",
                RecommendedFix: "建议在相机、交换机与主机网卡端到端开启 9KB 巨帧（例如网卡 MTU >= 9000B、相机 GevSCPSPacketSize 设为 8192B）。",
                AffectedCameraIds: nonJumboCameras.OrderBy(x => x).ToArray()));
        }

        // 3. 接收缓冲过小 / 缓冲区欠载
        var underrunCameras = allTransports
            .Where(t => (t.BufferUnderruns ?? 0) > 0 || (t.Resynchronizations ?? 0) > 0)
            .Select(t => t.CameraId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var driverDropCameras = cameraSnapshots
            .Where(s => s.Descriptor is not null && s.Descriptor.Acquisition.DriverDroppedFrames > 0)
            .Select(s => s.CameraId)
            .ToArray();
        foreach (var id in driverDropCameras)
            underrunCameras.Add(id);

        var nicDiscards = gige?.HostInterfaces.Sum(n => (n.IncomingPacketDiscards ?? 0) + (n.IncomingPacketErrors ?? 0)) ?? 0;

        if (totalUnderruns > 0 || totalResyncs > 0 || underrunCameras.Count > 0 || nicDiscards > 0)
        {
            var isCritical = totalUnderruns > 0 || totalResyncs > 0 || driverDropCameras.Length > 0;
            var reasons = new List<string>();
            if (totalUnderruns > 0 || underrunCameras.Count > 0)
                reasons.Add($"检测到接收缓冲区欠载/溢出（趋势增量 {totalUnderruns} 次）");
            if (totalResyncs > 0)
                reasons.Add($"流重同步 {totalResyncs} 次");
            if (nicDiscards > 0)
                reasons.Add($"主机网卡累计接收丢弃/错误包 {nicDiscards} 个");

            findings.Add(new CameraSyncAiFinding(
                Severity: isCritical ? "Critical" : "Warning",
                Category: "GigENetwork",
                Title: "接收缓冲过小或主机侧缓冲区欠载",
                Detail: string.Join("，", reasons) + "。",
                RecommendedFix: "增大主机网卡驱动 Receive Buffers（建议调至最大可用值如 2048/4096）与相机驱动流接收缓冲队列深度，并关闭网卡节能模式。",
                AffectedCameraIds: underrunCameras.Count > 0 ? underrunCameras.OrderBy(x => x).ToArray() : group.CameraIds));
        }

        // 4. NIC 带宽利用率过高
        if (gige?.Assessment.PeakNicUtilization is { } peakUtil && peakUtil > 0.75)
        {
            findings.Add(new CameraSyncAiFinding(
                Severity: peakUtil > 0.90 ? "Critical" : "Warning",
                Category: "GigENetwork",
                Title: "主机网卡带宽利用率过高",
                Detail: $"观测到单网卡峰值带宽利用率达到 {peakUtil:P1}（推荐低于 75% 以保留重传与控制报文余量）。",
                RecommendedFix: "将多台相机分散到不同物理网卡或升级至 2.5G/10G 链路，或适当降低帧率/调整像素格式与包间延迟。",
                AffectedCameraIds: group.CameraIds));
        }
    }

    private static void AnalyzeTriggerTiming(
        CameraSynchronizationGroup group,
        CameraSynchronizationStatistics statistics,
        IReadOnlyList<CameraSynchronizationRunRecord> history,
        CameraSynchronizationGroupStatus? liveStatus,
        IReadOnlyList<ReadOnlyCameraSnapshot> cameraSnapshots,
        List<CameraSyncAiFinding> findings)
    {
        var timeoutRuns = history.Count(r =>
            !string.Equals(r.Outcome, "Completed", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(r.Error) &&
            (r.Error.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
             r.Error.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
             r.Error.Contains("超时", StringComparison.OrdinalIgnoreCase)));

        var driverTimeouts = cameraSnapshots
            .Where(s => s.Descriptor is not null &&
                        s.Descriptor.Settings.TriggerMode == CameraTriggerMode.Continuous &&
                        s.Descriptor.Acquisition.FrameTimeouts > 0)
            .Select(s => s.CameraId)
            .ToArray();

        if (statistics.FailedRuns > 0 || timeoutRuns > 0 || driverTimeouts.Length > 0)
        {
            var isCritical = (statistics.TotalRuns > 0 && statistics.CompletionRate < 0.95) || timeoutRuns > 0 || driverTimeouts.Length > 0;
            findings.Add(new CameraSyncAiFinding(
                Severity: isCritical ? "Critical" : "Warning",
                Category: "Trigger",
                Title: "硬触发响应超时或同步采集失败",
                Detail: $"近期 {statistics.TotalRuns} 次运行中失败 {statistics.FailedRuns} 次（完成率 {statistics.CompletionRate:P1}），其中疑似触发超时 {timeoutRuns} 次。",
                RecommendedFix: "核对硬件触发线序/电平与相机 External Trigger（Action1/Line）配置，适当放宽 FrameTimeoutMs 并排查是否存在丢帧导致的假超时。",
                AffectedCameraIds: driverTimeouts.Length > 0 ? driverTimeouts : group.CameraIds));
        }

        var skewExceeded = (statistics.P99SkewUs is { } p99 && p99 > group.MaxTriggerSkewUs)
            || (statistics.MaxSkewUs is { } maxSkew && maxSkew > group.MaxTriggerSkewUs)
            || (statistics.MeasuredRuns > 0 && statistics.TolerancePassRate < 0.99)
            || (liveStatus?.LatestSkewUs is { } liveSkew && liveSkew > group.MaxTriggerSkewUs);

        if (skewExceeded)
        {
            var isCritical = (statistics.P99SkewUs is { } p99c && p99c > group.MaxTriggerSkewUs)
                || (statistics.MeasuredRuns > 0 && statistics.TolerancePassRate < 0.95);
            var detail = $"同步偏斜（Trigger Skew）超出阈值 {group.MaxTriggerSkewUs:F1} us："
                + $"P95={statistics.P95SkewUs?.ToString("F1") ?? "N/A"} us，P99={statistics.P99SkewUs?.ToString("F1") ?? "N/A"} us，"
                + $"Max={statistics.MaxSkewUs?.ToString("F1") ?? "N/A"} us，容差通过率 {statistics.TolerancePassRate:P1}。";

            findings.Add(new CameraSyncAiFinding(
                Severity: isCritical ? "Critical" : "Warning",
                Category: "Trigger",
                Title: "硬触发延迟抖动过大（触发偏斜超限）",
                Detail: detail,
                RecommendedFix: "建议启用 Scheduled Action Command（计划动作命令）消除网络广播到达抖动，并检查各相机 TriggerDelayUs 与 LineDebouncerUs 是否一致。",
                AffectedCameraIds: group.CameraIds));
        }

        if (liveStatus is not null && !string.IsNullOrWhiteSpace(liveStatus.Error))
        {
            findings.Add(new CameraSyncAiFinding(
                Severity: "Critical",
                Category: "Trigger",
                Title: "同步组成员实时配置或连接状态异常",
                Detail: liveStatus.Error,
                RecommendedFix: "确认所有成员相机处于 Open/Streaming 状态，ExternalTriggerSource 为 Action1 且 ActionDeviceKey/GroupKey/GroupMask 与同步组一致。",
                AffectedCameraIds: group.CameraIds));
        }
    }

    private static void AnalyzeExposureWindows(
        CameraSynchronizationGroup group,
        IReadOnlyList<ReadOnlyCameraSnapshot> cameraSnapshots,
        List<CameraSyncAiFinding> findings)
    {
        var exposures = new List<(string CameraId, double ExposureUs)>();
        var triggerDelays = new List<(string CameraId, double DelayUs)>();
        var strobeEnabledList = new List<(string CameraId, bool Enabled)>();

        foreach (var snap in cameraSnapshots)
        {
            var exp = snap.Profile?.Acquisition?.ExposureUs ?? snap.Descriptor?.Settings.ExposureUs;
            if (exp is > 0)
                exposures.Add((snap.CameraId, exp.Value));
            if (snap.Profile?.TriggerDelayUs is { } delay)
                triggerDelays.Add((snap.CameraId, delay));
            if (snap.Profile?.StrobeEnabled is { } strobe)
                strobeEnabledList.Add((snap.CameraId, strobe));
        }

        if (exposures.Count >= 2)
        {
            var minExp = exposures.MinBy(x => x.ExposureUs);
            var maxExp = exposures.MaxBy(x => x.ExposureUs);
            var ratio = maxExp.ExposureUs / Math.Max(1.0, minExp.ExposureUs);
            var diffUs = maxExp.ExposureUs - minExp.ExposureUs;

            if (ratio >= 1.25 || diffUs >= 500.0)
            {
                var isCritical = ratio >= 2.0 || diffUs >= 5000.0;
                var breakdown = string.Join(", ", exposures.Select(x => $"{x.CameraId}={x.ExposureUs:F0}us"));
                findings.Add(new CameraSyncAiFinding(
                    Severity: isCritical ? "Critical" : "Warning",
                    Category: "ExposureWindow",
                    Title: "多相机曝光窗口错配",
                    Detail: $"组内相机曝光时间存在显著差异（{breakdown}，极差 {diffUs:F0} us，比值 {ratio:F2}x），在飞拍或频闪照明下会导致各视角运动模糊或亮度不一致。",
                    RecommendedFix: "在无独立光学补偿需求时统一组内相机 ExposureUs；若必须使用不同曝光，请通过光圈/增益或独立频闪通道对齐有效曝光窗口。",
                    AffectedCameraIds: exposures.Select(x => x.CameraId).ToArray()));
            }
        }

        if (triggerDelays.Count >= 2)
        {
            var minDelay = triggerDelays.Min(x => x.DelayUs);
            var maxDelay = triggerDelays.Max(x => x.DelayUs);
            if (maxDelay - minDelay > group.MaxTriggerSkewUs)
            {
                var breakdown = string.Join(", ", triggerDelays.Select(x => $"{x.CameraId}={x.DelayUs:F1}us"));
                findings.Add(new CameraSyncAiFinding(
                    Severity: "Warning",
                    Category: "ExposureWindow",
                    Title: "多相机硬触发延迟参数不一致",
                    Detail: $"组内相机 TriggerDelayUs 配置不一致（{breakdown}），差值 {maxDelay - minDelay:F1} us 已超过组偏斜阈值 {group.MaxTriggerSkewUs:F1} us。",
                    RecommendedFix: "统一各相机 TriggerDelayUs（通常设为 0 或相同补偿值），避免人为引入曝光起始时刻偏移。",
                    AffectedCameraIds: triggerDelays.Select(x => x.CameraId).ToArray()));
            }
        }

        if (strobeEnabledList.Count >= 2 && strobeEnabledList.Select(x => x.Enabled).Distinct().Count() > 1)
        {
            findings.Add(new CameraSyncAiFinding(
                Severity: "Warning",
                Category: "ExposureWindow",
                Title: "多相机频闪（Strobe）同步策略不一致",
                Detail: "同步组内部分相机启用了 Strobe 输出而其余相机未启用，可能导致多视角照明窗口不同步。",
                RecommendedFix: "确认由主相机或外部控制器统一触发频闪光源，并校验各相机 StrobeDelayUs/StrobeDurationUs 覆盖共同曝光窗口。",
                AffectedCameraIds: strobeEnabledList.Select(x => x.CameraId).ToArray()));
        }
    }

    private static string BuildSummary(
        CameraSynchronizationGroup group,
        string overallHealth,
        IReadOnlyList<CameraSyncAiFinding> findings,
        CameraSynchronizationStatistics statistics)
    {
        var criticalCount = findings.Count(f => string.Equals(f.Severity, "Critical", StringComparison.OrdinalIgnoreCase));
        var warningCount = findings.Count(f => string.Equals(f.Severity, "Warning", StringComparison.OrdinalIgnoreCase));

        return overallHealth switch
        {
            "Healthy" => $"同步组 '{group.Name}' ({group.Id}) 健康状态良好：共检查 {statistics.TotalRuns} 次运行，完成率 {statistics.CompletionRate:P1}，容差通过率 {statistics.TolerancePassRate:P1}，未发现异常。",
            _ => $"同步组 '{group.Name}' ({group.Id}) 诊断状态为 {overallHealth}：发现 {criticalCount} 项严重问题、{warningCount} 项告警（统计样本 {statistics.TotalRuns} 次，完成率 {statistics.CompletionRate:P1}）。"
        };
    }

    private static string BuildLocalNarrative(
        CameraSynchronizationGroup group,
        string overallHealth,
        IReadOnlyList<CameraSyncAiFinding> findings,
        CameraSynchronizationStatistics statistics,
        CameraSynchronizationPtpDiagnostics ptp,
        GigENetworkAssessment? gigeAssessment)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"【同步组只读诊断结论】组 '{group.Name}' ({group.Id}, 驱动 {group.Driver}, 相机 {group.CameraIds.Count} 台) 综合状态：{overallHealth}。");
        sb.AppendLine($"- 运行统计：总样本 {statistics.TotalRuns} 次，完成率 {statistics.CompletionRate:P1}，容差通过率 {statistics.TolerancePassRate:P1}，P95/P99 偏斜={statistics.P95SkewUs?.ToString("F1") ?? "N/A"}/{statistics.P99SkewUs?.ToString("F1") ?? "N/A"} us（上限 {group.MaxTriggerSkewUs:F1} us）。");
        sb.AppendLine($"- PTP 诊断：有效取证 {ptp.RunsWithPtpEvidence} 次，就绪 {ptp.PtpReadyRuns} 次，未就绪 {ptp.PtpNotReadyRuns} 次，最大偏移 {ptp.MaxAbsOffsetNs?.ToString() ?? "N/A"} ns（上限 {group.MaxPtpOffsetNs} ns）。");
        if (gigeAssessment is not null)
            sb.AppendLine($"- GigE 网络评估：{gigeAssessment.Status}（峰值 NIC 利用率 {gigeAssessment.PeakNicUtilization?.ToString("P1") ?? "N/A"}，包问题率 {gigeAssessment.AggregatePacketIssueRate?.ToString("P3") ?? "N/A"}）。");

        if (findings.Count == 0)
        {
            sb.AppendLine("- 未发现 PTP 失锁、GigE 丢包/巨帧/缓冲异常、触发抖动超时或曝光窗口错配问题。");
        }
        else
        {
            sb.AppendLine("- 重点发现与建议：");
            foreach (var f in findings)
                sb.AppendLine($"  [{f.Severity}/{f.Category}] {f.Title}：{f.Detail} 建议：{f.RecommendedFix}");
        }

        sb.Append("注：本次诊断严格只读，未下发任何网卡或相机控制命令。");
        return sb.ToString();
    }

    private static int SeverityRank(string severity) => severity.ToUpperInvariant() switch
    {
        "CRITICAL" => 0,
        "WARNING" => 1,
        _ => 2
    };
}
