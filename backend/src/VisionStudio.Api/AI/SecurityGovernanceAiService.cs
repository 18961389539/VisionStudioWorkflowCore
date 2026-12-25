using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.AI;

public sealed record SecurityAuditExplainRequest(
    int LookbackHours = 24,
    int MaxEvents = 500,
    bool UseAiNarrative = false);

public sealed record SecurityAuditAnomaly(
    string AnomalyType,
    string Severity,
    string Title,
    string Description,
    int OccurrenceCount,
    IReadOnlyList<string> RelatedActors,
    IReadOnlyList<string> RelatedActions);

public sealed record SecurityAuditExplainResponse(
    string EvaluationId,
    int LookbackHours,
    int InspectedEventCount,
    int FailedEventCount,
    bool ChainValid,
    long ChainCheckedCount,
    long? ChainFirstInvalidSeq,
    string? ChainFirstInvalidReason,
    string RiskLevel,
    IReadOnlyList<SecurityAuditAnomaly> Anomalies,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

public sealed record ApprovalContextExplainRequest(
    string ApprovalId,
    int LookbackHours = 24,
    int MaxContextEvents = 50,
    bool UseAiNarrative = false);

public sealed record ApprovalContextExplainResponse(
    string EvaluationId,
    string ApprovalId,
    string ActionId,
    string? ActionDescription,
    string RequiredCapability,
    string Target,
    string PayloadSha256,
    string Status,
    string RequestedBy,
    DateTimeOffset RequestedAt,
    bool IsExpired,
    string RiskLevel,
    bool AutoDecisionBlocked,
    IReadOnlyList<string> RiskPrompts,
    IReadOnlyList<string> VerificationChecklist,
    IReadOnlyList<string> RecentRequesterActions,
    int RecentRequesterFailureCount,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 安全审计与高危动作审批辅助只读 AI 服务：
/// - 只读分析近期审计事件与哈希链状态，识别高频失败、登录失败、非工作时段关键配置变更、审批拒绝聚集等异常；
/// - 只读解读高危动作审批单与申请人近期操作上下文，生成风险提示与人工核查要点（绝不自动批准或拒绝）；
/// - 全程离线规则可用，可选接入 NarrativeClient 润色自然语言报告，所有调用完整写入 AiInvocationAuditStore。
/// </summary>
public sealed class SecurityGovernanceAiService(
    AuditEventStore auditEventStore,
    CriticalActionApprovalStore approvalStore,
    AiProviderRegistry providers,
    AiInvocationAuditStore aiAuditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string AuditExplainSystemPrompt =
        "你是工业机器视觉平台安全审计只读分析助手。请基于提供的审计哈希链状态、近期事件统计与异常清单，"
        + "用简体中文生成简明安全审计摘要，禁止编造未提供的事件或结论。";

    private const string ApprovalContextSystemPrompt =
        "你是工业机器视觉平台高危动作审批辅助只读助手。请基于审批单详情与申请人近期操作上下文，"
        + "用简体中文输出风险提示与人工核查要点，严禁代替人工做出批准或拒绝决定。";

    public async Task<SecurityAuditExplainResponse> ExplainAuditAsync(
        SecurityAuditExplainRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var evaluationId = $"sec-aud-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-sec-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var lookbackHours = Math.Clamp(request.LookbackHours, 1, 24 * 30);
        var maxEvents = Math.Clamp(request.MaxEvents, 1, 2000);
        var cutoff = now.AddHours(-lookbackHours);
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var chain = await auditEventStore.VerifyChainAsync(ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "AuditEventStore.VerifyChain",
            "full-chain",
            "Success",
            sw.ElapsedMilliseconds,
            $"valid={chain.Valid}, checked={chain.Checked}, firstInvalidSeq={chain.FirstInvalidSeq?.ToString() ?? "none"}"));

        sw.Restart();
        var recentEvents = await LoadRecentAuditEventsAsync(cutoff, maxEvents, ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "AuditEventStore.ListRecent",
            $"lookbackHours={lookbackHours}, maxEvents={maxEvents}",
            "Success",
            sw.ElapsedMilliseconds,
            $"events={recentEvents.Count}"));

        var failedEvents = recentEvents
            .Where(e => !e.Success || e.StatusCode >= 400)
            .ToList();

        var anomalies = DetectAuditAnomalies(chain, recentEvents, failedEvents);
        var riskLevel = ComputeAuditRiskLevel(chain, anomalies);
        var summary = BuildAuditSummary(recentEvents.Count, failedEvents.Count, chain, anomalies, riskLevel);
        var localNarrative = BuildAuditNarrative(lookbackHours, recentEvents.Count, failedEvents.Count, chain, anomalies, riskLevel);

        var providerId = "local-rules";
        var modelVersion = "security-audit-v1";
        var aiUsed = false;
        var finalNarrative = localNarrative;

        if (request.UseAiNarrative)
        {
            var payload = JsonSerializer.Serialize(new
            {
                lookbackHours,
                inspectedEventCount = recentEvents.Count,
                failedEventCount = failedEvents.Count,
                chainValid = chain.Valid,
                chainCheckedCount = chain.Checked,
                chainFirstInvalidSeq = chain.FirstInvalidSeq,
                chainFirstInvalidReason = chain.FirstInvalidReason,
                riskLevel,
                anomalies
            }, JsonOptions);

            (finalNarrative, providerId, modelVersion, aiUsed) = await TryPolishNarrativeAsync(
                purpose: "security-audit-explain",
                systemPrompt: AuditExplainSystemPrompt,
                userPrompt: $"请根据以下安全审计统计与异常列表生成审计摘要（只读分析）：\n{payload}",
                fallbackNarrative: localNarrative,
                defaultProviderId: providerId,
                defaultModelVersion: modelVersion,
                ct: ct).ConfigureAwait(false);
        }

        await aiAuditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "security-audit-explain",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: AuditExplainSystemPrompt,
            UserPrompt: $"lookbackHours={lookbackHours}, maxEvents={maxEvents}, useAiNarrative={request.UseAiNarrative}",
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

        return new SecurityAuditExplainResponse(
            EvaluationId: evaluationId,
            LookbackHours: lookbackHours,
            InspectedEventCount: recentEvents.Count,
            FailedEventCount: failedEvents.Count,
            ChainValid: chain.Valid,
            ChainCheckedCount: chain.Checked,
            ChainFirstInvalidSeq: chain.FirstInvalidSeq,
            ChainFirstInvalidReason: chain.FirstInvalidReason,
            RiskLevel: riskLevel,
            Anomalies: anomalies,
            Summary: summary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    public async Task<ApprovalContextExplainResponse> ExplainApprovalContextAsync(
        ApprovalContextExplainRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ApprovalId))
            throw new ApiValidationException("approvalId is required.");

        var approvalId = request.ApprovalId.Trim();
        var lookbackHours = Math.Clamp(request.LookbackHours, 1, 24 * 30);
        var maxContextEvents = Math.Clamp(request.MaxContextEvents, 1, 200);
        var evaluationId = $"sec-apr-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-sec-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddHours(-lookbackHours);
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var approval = await approvalStore.GetAsync(approvalId, ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "CriticalActionApprovalStore.Get",
            $"approvalId={approvalId}",
            approval is null ? "NotFound" : "Success",
            sw.ElapsedMilliseconds,
            approval is null ? "not-found" : $"action={approval.ActionId}, status={approval.Status}, requester={approval.RequestedBy}"));

        if (approval is null)
            throw new ApiNotFoundException($"Critical action approval '{approvalId}' was not found.");

        var definition = CriticalActionCatalog.Find(approval.ActionId);
        var requiredCapability = definition?.Capability ?? SecurityCapabilities.Administration;

        sw.Restart();
        var requesterAuditRows = await auditEventStore.ListAsync(
            offset: 0,
            limit: maxContextEvents,
            username: approval.RequestedBy,
            action: null,
            ct: ct).ConfigureAwait(false);
        sw.Stop();

        var recentRequesterEvents = requesterAuditRows
            .Where(e => e.At >= cutoff)
            .ToList();
        toolCalls.Add(new AiToolCallRecord(
            "AuditEventStore.ListByRequester",
            $"username={approval.RequestedBy}, lookbackHours={lookbackHours}, limit={maxContextEvents}",
            "Success",
            sw.ElapsedMilliseconds,
            $"events={recentRequesterEvents.Count}"));

        sw.Restart();
        var requesterApprovals = await approvalStore.ListAsync(
            status: null,
            requesterFilter: approval.RequestedBy,
            seeAll: false,
            ct: ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "CriticalActionApprovalStore.ListByRequester",
            $"requester={approval.RequestedBy}",
            "Success",
            sw.ElapsedMilliseconds,
            $"approvals={requesterApprovals.Count}"));

        var isExpired = string.Equals(approval.Status, CriticalActionApprovalStatuses.Expired, StringComparison.OrdinalIgnoreCase)
            || (string.Equals(approval.Status, CriticalActionApprovalStatuses.Pending, StringComparison.OrdinalIgnoreCase)
                && now - approval.RequestedAt > CriticalActionApprovalStore.PendingLifetime);

        var recentFailureCount = recentRequesterEvents.Count(e => !e.Success || e.StatusCode >= 400);
        var recentRejectedApprovals = requesterApprovals
            .Where(a => a.Id != approval.Id
                && a.RequestedAt >= cutoff
                && string.Equals(a.Status, CriticalActionApprovalStatuses.Rejected, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var (riskLevel, riskPrompts, checklist) = EvaluateApprovalContext(
            approval, definition, requiredCapability, isExpired, recentRequesterEvents, recentFailureCount, recentRejectedApprovals);

        var recentActionSummaries = recentRequesterEvents
            .Take(10)
            .Select(e => $"{e.At:yyyy-MM-dd HH:mm:ss}Z {e.Action} ({e.Resource}, status={e.StatusCode}, ok={e.Success}, target={e.Target ?? "-"})")
            .ToArray();

        var summary = $"审批单 {approval.Id}（动作 {approval.ActionId}，目标 {approval.Target}，状态 {approval.Status}）"
            + $"风险等级 {riskLevel}；申请人 {approval.RequestedBy} 近 {lookbackHours}h 操作 {recentRequesterEvents.Count} 次（失败 {recentFailureCount} 次）。"
            + "仅提供只读核查建议，绝不自动批准或拒绝。";

        var localNarrative = BuildApprovalNarrative(
            approval, definition, requiredCapability, isExpired, riskLevel, riskPrompts, checklist, recentRequesterEvents.Count, recentFailureCount);

        var providerId = "local-rules";
        var modelVersion = "approval-context-v1";
        var aiUsed = false;
        var finalNarrative = localNarrative;

        if (request.UseAiNarrative)
        {
            var payload = JsonSerializer.Serialize(new
            {
                approvalId = approval.Id,
                actionId = approval.ActionId,
                actionDescription = definition?.Description,
                requiredCapability,
                target = approval.Target,
                status = approval.Status,
                requestedBy = approval.RequestedBy,
                requestedAt = approval.RequestedAt,
                isExpired,
                riskLevel,
                riskPrompts,
                verificationChecklist = checklist,
                recentRequesterEventCount = recentRequesterEvents.Count,
                recentRequesterFailureCount = recentFailureCount
            }, JsonOptions);

            (finalNarrative, providerId, modelVersion, aiUsed) = await TryPolishNarrativeAsync(
                purpose: "approval-context-explain",
                systemPrompt: ApprovalContextSystemPrompt,
                userPrompt: $"请根据以下高危动作审批上下文生成只读风险提示与核查要点（严禁自动批准或拒绝）：\n{payload}",
                fallbackNarrative: localNarrative,
                defaultProviderId: providerId,
                defaultModelVersion: modelVersion,
                ct: ct).ConfigureAwait(false);
        }

        await aiAuditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "approval-context-explain",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: ApprovalContextSystemPrompt,
            UserPrompt: $"approvalId={approvalId}, lookbackHours={lookbackHours}, maxContextEvents={maxContextEvents}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: summary,
            ApprovalId: approval.Id,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new ApprovalContextExplainResponse(
            EvaluationId: evaluationId,
            ApprovalId: approval.Id,
            ActionId: approval.ActionId,
            ActionDescription: definition?.Description,
            RequiredCapability: requiredCapability,
            Target: approval.Target,
            PayloadSha256: approval.PayloadSha256,
            Status: approval.Status,
            RequestedBy: approval.RequestedBy,
            RequestedAt: approval.RequestedAt,
            IsExpired: isExpired,
            RiskLevel: riskLevel,
            AutoDecisionBlocked: true,
            RiskPrompts: riskPrompts,
            VerificationChecklist: checklist,
            RecentRequesterActions: recentActionSummaries,
            RecentRequesterFailureCount: recentFailureCount,
            Summary: summary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private async Task<List<AuditEventDto>> LoadRecentAuditEventsAsync(
        DateTimeOffset cutoff,
        int maxEvents,
        CancellationToken ct)
    {
        var result = new List<AuditEventDto>();
        var offset = 0;

        while (result.Count < maxEvents)
        {
            var pageSize = Math.Min(500, maxEvents - result.Count);
            var batch = await auditEventStore.ListAsync(offset, pageSize, username: null, action: null, ct).ConfigureAwait(false);
            if (batch.Count == 0)
                break;

            foreach (var item in batch)
            {
                if (item.At < cutoff)
                    return result;

                result.Add(item);
                if (result.Count >= maxEvents)
                    return result;
            }

            if (batch.Count < pageSize)
                break;

            offset += batch.Count;
        }

        return result;
    }

    private static List<SecurityAuditAnomaly> DetectAuditAnomalies(
        AuditChainVerification chain,
        IReadOnlyList<AuditEventDto> recentEvents,
        IReadOnlyList<AuditEventDto> failedEvents)
    {
        var anomalies = new List<SecurityAuditAnomaly>();

        if (!chain.Valid)
        {
            anomalies.Add(new SecurityAuditAnomaly(
                AnomalyType: "ChainIntegrity",
                Severity: "Critical",
                Title: "审计哈希链校验失败",
                Description: $"审计链在第 {chain.FirstInvalidSeq?.ToString() ?? "?"} 条记录处校验失败（原因：{chain.FirstInvalidReason ?? "unknown"}），存在篡改或断链风险。",
                OccurrenceCount: 1,
                RelatedActors: [],
                RelatedActions: []));
        }

        var loginFailures = failedEvents
            .Where(IsLoginFailureEvent)
            .ToList();
        if (loginFailures.Count >= 3)
        {
            anomalies.Add(new SecurityAuditAnomaly(
                AnomalyType: "LoginFailureSpike",
                Severity: loginFailures.Count >= 5 ? "High" : "Medium",
                Title: "高频登录失败",
                Description: $"统计窗口内检测到 {loginFailures.Count} 次登录/认证失败事件，可能存在暴力试探或共享账号口令异常。",
                OccurrenceCount: loginFailures.Count,
                RelatedActors: DistinctActors(loginFailures),
                RelatedActions: DistinctActions(loginFailures)));
        }

        var failureRate = recentEvents.Count > 0 ? (double)failedEvents.Count / recentEvents.Count : 0.0;
        if (failedEvents.Count >= 5 || (recentEvents.Count >= 10 && failureRate >= 0.30))
        {
            anomalies.Add(new SecurityAuditAnomaly(
                AnomalyType: "HighFailureRate",
                Severity: failedEvents.Count >= 10 || failureRate >= 0.50 ? "High" : "Medium",
                Title: "高频失败操作",
                Description: $"统计窗口内共有 {failedEvents.Count}/{recentEvents.Count} 次操作失败（失败率 {failureRate:P1}），需排查越权访问或异常脚本调用。",
                OccurrenceCount: failedEvents.Count,
                RelatedActors: DistinctActors(failedEvents),
                RelatedActions: DistinctActions(failedEvents)));
        }

        var offHoursCriticalChanges = recentEvents
            .Where(e => IsOffHours(e.At) && IsCriticalConfigChangeEvent(e))
            .ToList();
        if (offHoursCriticalChanges.Count > 0)
        {
            var hasSecurityOrPermissionChange = offHoursCriticalChanges.Any(IsSecurityOrPermissionEvent);
            anomalies.Add(new SecurityAuditAnomaly(
                AnomalyType: "OffHoursCriticalChange",
                Severity: hasSecurityOrPermissionChange || offHoursCriticalChanges.Count >= 2 ? "High" : "Medium",
                Title: "非工作时段关键配置变更",
                Description: $"检测到 {offHoursCriticalChanges.Count} 次非工作时段（<07:00 或 >=20:00）关键配置变更（配方/安全/脚本/权限等），请核实变更授权。",
                OccurrenceCount: offHoursCriticalChanges.Count,
                RelatedActors: DistinctActors(offHoursCriticalChanges),
                RelatedActions: DistinctActions(offHoursCriticalChanges)));
        }

        var approvalRejections = recentEvents
            .Where(IsApprovalRejectionOrDenialEvent)
            .ToList();
        if (approvalRejections.Count >= 2)
        {
            anomalies.Add(new SecurityAuditAnomaly(
                AnomalyType: "ApprovalRejectionCluster",
                Severity: approvalRejections.Count >= 4 ? "High" : "Medium",
                Title: "高危审批拒绝或拦截聚集",
                Description: $"统计窗口内检测到 {approvalRejections.Count} 次审批拒绝、摘要不匹配或关键操作拦截记录，建议复核申请人操作意图。",
                OccurrenceCount: approvalRejections.Count,
                RelatedActors: DistinctActors(approvalRejections),
                RelatedActions: DistinctActions(approvalRejections)));
        }

        return anomalies;
    }

    private static (string RiskLevel, IReadOnlyList<string> RiskPrompts, IReadOnlyList<string> Checklist) EvaluateApprovalContext(
        CriticalActionApprovalDto approval,
        CriticalActionDefinition? definition,
        string requiredCapability,
        bool isExpired,
        IReadOnlyList<AuditEventDto> recentRequesterEvents,
        int recentFailureCount,
        IReadOnlyList<CriticalActionApprovalDto> recentRejectedApprovals)
    {
        var riskPrompts = new List<string>();
        var checklist = new List<string>
        {
            $"确认批准人不是申请人本人（二人规则：申请人={approval.RequestedBy}）。",
            $"确认批准人持有 {requiredCapability} 能力域权限。",
            $"核对目标资源（{approval.Target}）与请求载荷摘要（{approval.PayloadSha256[..Math.Min(12, approval.PayloadSha256.Length)]}...）是否与变更单一致。"
        };

        var highRisk = false;
        var criticalRisk = false;

        if (definition is null)
        {
            criticalRisk = true;
            riskPrompts.Add($"审批动作 '{approval.ActionId}' 未在 CriticalActionCatalog 中登记，禁止批准，请先核查系统配置。");
        }

        if (isExpired)
        {
            highRisk = true;
            riskPrompts.Add("该审批单已超过 24 小时有效期或已标记为 Expired，不可继续用于执行，需重新发起申请。");
        }

        if (!string.Equals(approval.Status, CriticalActionApprovalStatuses.Pending, StringComparison.OrdinalIgnoreCase))
        {
            riskPrompts.Add($"当前审批单状态为 {approval.Status}，非 Pending 状态不可重复裁决。");
        }

        if (IsHighSensitivityAction(approval.ActionId))
        {
            highRisk = true;
            riskPrompts.Add($"动作 '{approval.ActionId}' 属于高敏感关键操作（涉及安全配置、数据删除、备份恢复、插件或产线判定基线），需逐项复核影响范围。");
        }

        if (IsOffHours(approval.RequestedAt))
        {
            highRisk = true;
            riskPrompts.Add($"该审批单于非工作时段（{approval.RequestedAt:HH:mm}）发起，建议确认是否有夜间/加班变更工单。");
        }

        if (recentFailureCount >= 3)
        {
            highRisk = true;
            riskPrompts.Add($"申请人 {approval.RequestedBy} 近期存在 {recentFailureCount} 次失败操作记录，需核实是否存在权限试探或配置错误。");
            checklist.Add("核查申请人近期失败审计记录，确认本次操作并非连续试错后的盲目重试。");
        }
        else if (recentFailureCount > 0)
        {
            riskPrompts.Add($"申请人 {approval.RequestedBy} 近期有 {recentFailureCount} 次失败操作记录。");
        }

        if (recentRejectedApprovals.Count > 0)
        {
            highRisk = true;
            riskPrompts.Add($"申请人 {approval.RequestedBy} 近期另有 {recentRejectedApprovals.Count} 笔被驳回的审批单，建议核实前次驳回原因是否已解决。");
            checklist.Add("对比前次被驳回审批单的 Note 与本次 Summary，确认问题已整改。");
        }

        if (recentRequesterEvents.Any(e => IsCriticalConfigChangeEvent(e) && e.Action.Contains("security", StringComparison.OrdinalIgnoreCase)))
        {
            checklist.Add("申请人近期曾触发安全配置类审计事件，请复核账号/权限/令牌变更必要性。");
        }

        if (riskPrompts.Count == 0)
        {
            riskPrompts.Add("未发现明显异常上下文，仍需按二人规则完成人工核查后再决定批准或拒绝。");
        }

        var riskLevel = criticalRisk
            ? "Critical"
            : highRisk
                ? "High"
                : recentFailureCount > 0 || recentRejectedApprovals.Count > 0
                    ? "Medium"
                    : "Low";

        return (riskLevel, riskPrompts, checklist);
    }

    private async Task<(string Narrative, string ProviderId, string ModelVersion, bool AiUsed)> TryPolishNarrativeAsync(
        string purpose,
        string systemPrompt,
        string userPrompt,
        string fallbackNarrative,
        string defaultProviderId,
        string defaultModelVersion,
        CancellationToken ct)
    {
        var client = providers.NarrativeClient;
        if (client is null)
            return (fallbackNarrative, defaultProviderId, defaultModelVersion, false);

        using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
        var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
        if (!health.Online)
            return (fallbackNarrative, defaultProviderId, defaultModelVersion, false);

        var completion = await client.CompleteAsync(new AiCompletionRequest(
            Purpose: purpose,
            SystemPrompt: systemPrompt,
            UserPrompt: userPrompt,
            ContainsCustomerImage: false,
            MaxOutputChars: 2500), ct).ConfigureAwait(false);

        if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
            return (completion.Text.Trim(), client.Descriptor.Id, client.Descriptor.Model, true);

        return (fallbackNarrative, client.Descriptor.Id, client.Descriptor.Model, false);
    }

    private static bool IsLoginFailureEvent(AuditEventDto e) =>
        (!e.Success || e.StatusCode >= 400)
        && (e.Action.Contains("login", StringComparison.OrdinalIgnoreCase)
            || e.Resource.Equals("session", StringComparison.OrdinalIgnoreCase));

    private static bool IsCriticalConfigChangeEvent(AuditEventDto e)
    {
        var action = e.Action;
        var resource = e.Resource;
        return ContainsAny(action, "recipe", "security", "script", "permission", "role", "user", "token", "license", "plugin", "calibration", "threshold", "judgment", "backup", "critical.")
            || ContainsAny(resource, "recipe", "security", "script", "permission", "security-user", "plugin-package", "license");
    }

    private static bool IsSecurityOrPermissionEvent(AuditEventDto e) =>
        ContainsAny(e.Action, "security", "permission", "role", "user", "token", "license", "plugin")
        || ContainsAny(e.Resource, "security", "security-user", "permission");

    private static bool IsApprovalRejectionOrDenialEvent(AuditEventDto e) =>
        e.Action.Equals("critical.approval.reject", StringComparison.OrdinalIgnoreCase)
        || e.Action.Contains("approval-mismatch", StringComparison.OrdinalIgnoreCase)
        || e.Action.Contains("approval-replay", StringComparison.OrdinalIgnoreCase)
        || e.Action.Contains("confirm-denied", StringComparison.OrdinalIgnoreCase)
        || e.Action.Contains("service-token-denied", StringComparison.OrdinalIgnoreCase)
        || (e.Resource.Equals("critical-approval", StringComparison.OrdinalIgnoreCase) && (!e.Success || e.StatusCode >= 400));

    private static bool IsOffHours(DateTimeOffset at) => at.Hour is < 7 or >= 20;

    private static bool IsHighSensitivityAction(string actionId) =>
        actionId is CriticalActionCatalog.SecurityConfig
            or CriticalActionCatalog.ResultsDelete
            or CriticalActionCatalog.BackupRestore
            or CriticalActionCatalog.PluginInstall
            or CriticalActionCatalog.AiPlanExecuteDelete
            or CriticalActionCatalog.JudgmentThresholds
            or CriticalActionCatalog.RecipePublish
            or CriticalActionCatalog.AiPlanExecuteProduction
            or CriticalActionCatalog.AiPlanExecuteThresholds;

    private static bool ContainsAny(string source, params string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            if (source.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static IReadOnlyList<string> DistinctActors(IEnumerable<AuditEventDto> events) =>
        events.Select(e => e.Username ?? e.ClientIp ?? "anonymous")
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToArray();

    private static IReadOnlyList<string> DistinctActions(IEnumerable<AuditEventDto> events) =>
        events.Select(e => e.Action)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToArray();

    private static string ComputeAuditRiskLevel(AuditChainVerification chain, IReadOnlyList<SecurityAuditAnomaly> anomalies)
    {
        if (!chain.Valid || anomalies.Any(a => a.Severity == "Critical"))
            return "Critical";
        if (anomalies.Any(a => a.Severity == "High") || anomalies.Count >= 3)
            return "High";
        if (anomalies.Count >= 1)
            return "Medium";
        return "Low";
    }

    private static string BuildAuditSummary(
        int inspectedCount,
        int failedCount,
        AuditChainVerification chain,
        IReadOnlyList<SecurityAuditAnomaly> anomalies,
        string riskLevel)
    {
        var chainText = chain.Valid ? $"哈希链完整（已校验 {chain.Checked} 条）" : $"哈希链异常（seq={chain.FirstInvalidSeq}, {chain.FirstInvalidReason}）";
        return $"审计分析完成：检查 {inspectedCount} 条近期事件（失败 {failedCount} 条），{chainText}，识别异常 {anomalies.Count} 项，综合风险等级 {riskLevel}。";
    }

    private static string BuildAuditNarrative(
        int lookbackHours,
        int inspectedCount,
        int failedCount,
        AuditChainVerification chain,
        IReadOnlyList<SecurityAuditAnomaly> anomalies,
        string riskLevel)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"【安全审计只读分析（近 {lookbackHours} 小时）】");
        sb.AppendLine($"- 检查事件：{inspectedCount} 条（失败 {failedCount} 条）");
        sb.AppendLine($"- 审计链状态：{(chain.Valid ? "Valid" : "Invalid")}（已校验 {chain.Checked} 条）");
        sb.AppendLine($"- 综合风险等级：{riskLevel}");
        if (anomalies.Count == 0)
        {
            sb.AppendLine("- 未发现高频失败、非工作时段关键配置变更或审批拒绝聚集异常。");
        }
        else
        {
            sb.AppendLine("- 识别异常：");
            foreach (var anomaly in anomalies)
                sb.AppendLine($"  * [{anomaly.Severity}] {anomaly.Title}：{anomaly.Description}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildApprovalNarrative(
        CriticalActionApprovalDto approval,
        CriticalActionDefinition? definition,
        string requiredCapability,
        bool isExpired,
        string riskLevel,
        IReadOnlyList<string> riskPrompts,
        IReadOnlyList<string> checklist,
        int recentEventCount,
        int recentFailureCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"【高危审批辅助只读解读（{approval.Id}）】");
        sb.AppendLine($"- 动作：{approval.ActionId}（{definition?.Description ?? "未登记动作"}），所需能力：{requiredCapability}");
        sb.AppendLine($"- 目标：{approval.Target}，状态：{approval.Status}（过期：{isExpired}），申请人：{approval.RequestedBy}");
        sb.AppendLine($"- 申请人近期上下文：操作 {recentEventCount} 次，失败 {recentFailureCount} 次");
        sb.AppendLine($"- 风险等级：{riskLevel}（只读辅助，严禁自动批准或拒绝）");
        sb.AppendLine("- 风险提示：");
        foreach (var prompt in riskPrompts)
            sb.AppendLine($"  * {prompt}");
        sb.AppendLine("- 人工核查要点：");
        foreach (var item in checklist)
            sb.AppendLine($"  * {item}");
        return sb.ToString().TrimEnd();
    }
}
