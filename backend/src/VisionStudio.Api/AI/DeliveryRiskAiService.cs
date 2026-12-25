using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.AI;

public sealed record DeliveryRiskEvaluateRequest(
    string? JobId = null,
    string? StationId = null,
    bool UseAiNarrative = false);

public sealed record DeliveryRiskFactor(
    string Category,
    string Severity,
    string Title,
    string Detail,
    string? JobId = null,
    string? StationId = null,
    string? NodeType = null);

public sealed record DeliveryRiskEvaluateResponse(
    string EvaluationId,
    string? JobId,
    string? StationId,
    string RiskLevel,
    int TotalDeliveriesEvaluated,
    int StationCount,
    bool HasVersionDrift,
    int PendingConfirmationCount,
    int UnvalidatedDeliveryCount,
    int HighLatencyNodeCount,
    int TimeoutRiskNodeCount,
    IReadOnlyList<DeliveryRiskFactor> Factors,
    IReadOnlyList<string> PrePublishChecklist,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 配方发布风险评估只读 AI 服务：
/// - 读取最近配方下发回执（ListRecipeDeliveriesAsync）与运行期节点耗时统计（NodeDurationStatistics）；
/// - 评估多工位版本漂移、高耗时节点瓶颈（P95 超长/超时偏紧）及待确认/未验证交付风险；
/// - 只读评估，绝不自动发布或切换配方，所有调用完整写入 AiInvocationAuditStore。
/// </summary>
public sealed class DeliveryRiskAiService(
    JobStore jobs,
    NodeDurationStatistics nodeStats,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private const double MediumP95ThresholdMs = 200.0;
    private const double HighP95ThresholdMs = 500.0;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string RiskSystemPrompt =
        "你是工业机器视觉配方发布风险评估只读助手。请基于提供的配方下发回执与节点 P95 耗时统计，"
        + "用简体中文总结发布前风险与核查重点，严禁建议绕过人工确认自动发布或切换配方。";

    public async Task<DeliveryRiskEvaluateResponse> EvaluateAsync(
        DeliveryRiskEvaluateRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var evaluationId = $"deliv-risk-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-deliv-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var jobFilter = string.IsNullOrWhiteSpace(request.JobId) ? null : request.JobId.Trim();
        var stationFilter = string.IsNullOrWhiteSpace(request.StationId) ? null : request.StationId.Trim();
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var allDeliveries = await jobs.ListRecipeDeliveriesAsync(ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "JobStore.ListRecipeDeliveriesAsync",
            $"jobId={jobFilter ?? "*"}, stationId={stationFilter ?? "*"}",
            "Success",
            sw.ElapsedMilliseconds,
            $"totalReceipts={allDeliveries.Count}"));

        sw.Restart();
        var nodeSnapshots = nodeStats.Snapshot();
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "NodeDurationStatistics.Snapshot",
            "allNodes",
            "Success",
            sw.ElapsedMilliseconds,
            $"nodeTypes={nodeSnapshots.Count}"));

        var jobScopedDeliveries = jobFilter is null
            ? allDeliveries
            : allDeliveries.Where(d => string.Equals(d.JobId, jobFilter, StringComparison.OrdinalIgnoreCase)).ToArray();

        var filteredDeliveries = stationFilter is null
            ? jobScopedDeliveries
            : jobScopedDeliveries.Where(d => string.Equals(d.StationId, stationFilter, StringComparison.OrdinalIgnoreCase)).ToArray();

        var factors = new List<DeliveryRiskFactor>();
        var hasVersionDrift = false;
        var pendingConfirmationCount = 0;
        var unvalidatedDeliveryCount = 0;

        // 1. 多工位版本漂移检查（针对筛选命中的 JobId 检查其全部工位最新回执）
        var relevantJobIds = filteredDeliveries
            .Select(d => d.JobId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var jobGroup in jobScopedDeliveries
                     .Where(d => relevantJobIds.Contains(d.JobId))
                     .GroupBy(d => d.JobId, StringComparer.OrdinalIgnoreCase))
        {
            var latestByStation = jobGroup
                .GroupBy(d => d.StationId, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.LocalVersion).First())
                .OrderBy(x => x.StationId, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (latestByStation.Length < 2)
                continue;

            var distinctSources = latestByStation
                .Select(x => (x.SourceVersion, Hash: x.WorkflowHash.ToUpperInvariant()))
                .Distinct()
                .Count();

            var distinctPublished = latestByStation
                .Select(x => x.PublishedVersion)
                .Distinct()
                .Count();

            if (distinctSources > 1)
            {
                hasVersionDrift = true;
                var detail = string.Join("；", latestByStation.Select(x =>
                    $"{x.StationId}: source-v{x.SourceVersion}/local-v{x.LocalVersion}/hash={ShortHash(x.WorkflowHash)}"));
                factors.Add(new DeliveryRiskFactor(
                    Category: "VersionDrift",
                    Severity: "High",
                    Title: $"工单 {jobGroup.Key} 存在多工位版本漂移",
                    Detail: $"检测到 {latestByStation.Length} 个工位接收的配方源版本或工作流哈希不一致：{detail}",
                    JobId: jobGroup.Key));
            }
            else if (distinctPublished > 1)
            {
                hasVersionDrift = true;
                var detail = string.Join("；", latestByStation.Select(x =>
                    $"{x.StationId}: published={(x.PublishedVersion?.ToString() ?? "未发布")}/local-v{x.LocalVersion}"));
                factors.Add(new DeliveryRiskFactor(
                    Category: "VersionDrift",
                    Severity: "Medium",
                    Title: $"工单 {jobGroup.Key} 多工位发布状态不一致",
                    Detail: $"各工位已接收相同源版本，但线上发布版本未对齐：{detail}",
                    JobId: jobGroup.Key));
            }
        }

        // 2. 待确认与未验证交付风险检查（按工单+工位最新回执）
        var latestFiltered = filteredDeliveries
            .GroupBy(d => (JobId: d.JobId.ToUpperInvariant(), StationId: d.StationId.ToUpperInvariant()))
            .Select(g => g.OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.LocalVersion).First())
            .OrderByDescending(x => x.ReceivedAt)
            .ToArray();

        foreach (var receipt in latestFiltered)
        {
            var isUnpublishedOrBehind = receipt.PublishedVersion is null || receipt.PublishedVersion < receipt.LocalVersion;
            if (isUnpublishedOrBehind)
            {
                pendingConfirmationCount++;
                factors.Add(new DeliveryRiskFactor(
                    Category: "PendingConfirmation",
                    Severity: receipt.RequiresValidation ? "High" : "Medium",
                    Title: $"工位 {receipt.StationId} 存在待确认发布配方",
                    Detail: $"工单 {receipt.JobId} 已接收 local-v{receipt.LocalVersion}（来源 v{receipt.SourceVersion}），当前线上发布版本为 {(receipt.PublishedVersion?.ToString() ?? "无")}，需人工确认后发布。",
                    JobId: receipt.JobId,
                    StationId: receipt.StationId));
            }

            if (receipt.RequiresValidation && (receipt.PublishedVersion is null || receipt.PublishedVersion != receipt.LocalVersion))
            {
                unvalidatedDeliveryCount++;
                factors.Add(new DeliveryRiskFactor(
                    Category: "UnvalidatedDelivery",
                    Severity: "High",
                    Title: $"工位 {receipt.StationId} 强制校验配方尚未完成验证发布",
                    Detail: $"工单 {receipt.JobId}（local-v{receipt.LocalVersion}）标记为 RequiresValidation=true，且尚未与当前发布版本对齐，发布前必须确认数据集验证通过。",
                    JobId: receipt.JobId,
                    StationId: receipt.StationId));
            }
        }

        // 3. 高耗时节点瓶颈与超时风险检查
        var highLatencyNodeCount = 0;
        var timeoutRiskNodeCount = 0;

        foreach (var stat in nodeSnapshots)
        {
            if (stat.HasTimedOut)
            {
                timeoutRiskNodeCount++;
                factors.Add(new DeliveryRiskFactor(
                    Category: "NodeTimeout",
                    Severity: "High",
                    Title: $"节点 {stat.NodeType} 运行期已触发超时",
                    Detail: $"样本数={stat.Samples}，P95={stat.P95Ms:F1}ms，Max={stat.MaxMs:F1}ms，实际超时次数={stat.TimeoutCount}，建议超时={stat.SuggestedTimeoutMs?.ToString() ?? "N/A"}ms。",
                    NodeType: stat.NodeType));
            }
            else if (stat.TimeoutTooTight)
            {
                timeoutRiskNodeCount++;
                factors.Add(new DeliveryRiskFactor(
                    Category: "NodeTimeoutTight",
                    Severity: "Medium",
                    Title: $"节点 {stat.NodeType} 超时阈值偏紧",
                    Detail: $"P95={stat.P95Ms:F1}ms 已超过当前配置 __timeoutMs={stat.ConfiguredTimeoutMs}ms 的 80%，建议调整为 {stat.SuggestedTimeoutMs?.ToString() ?? "N/A"}ms。",
                    NodeType: stat.NodeType));
            }

            if (stat.P95Ms >= HighP95ThresholdMs)
            {
                highLatencyNodeCount++;
                factors.Add(new DeliveryRiskFactor(
                    Category: "NodeLatencyBottleneck",
                    Severity: "High",
                    Title: $"节点 {stat.NodeType} P95 耗时严重偏高",
                    Detail: $"P95={stat.P95Ms:F1}ms（阈值 {HighP95ThresholdMs:F0}ms），P50={stat.P50Ms:F1}ms，Max={stat.MaxMs:F1}ms，样本数={stat.Samples}。",
                    NodeType: stat.NodeType));
            }
            else if (stat.P95Ms >= MediumP95ThresholdMs)
            {
                highLatencyNodeCount++;
                factors.Add(new DeliveryRiskFactor(
                    Category: "NodeLatencyBottleneck",
                    Severity: "Medium",
                    Title: $"节点 {stat.NodeType} P95 耗时偏高",
                    Detail: $"P95={stat.P95Ms:F1}ms（关注阈值 {MediumP95ThresholdMs:F0}ms），P50={stat.P50Ms:F1}ms，Max={stat.MaxMs:F1}ms，样本数={stat.Samples}。",
                    NodeType: stat.NodeType));
            }
        }

        var riskLevel = DetermineRiskLevel(factors);
        var stationCount = filteredDeliveries
            .Select(d => d.StationId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var checklist = BuildChecklist(
            filteredDeliveries.Count,
            hasVersionDrift,
            pendingConfirmationCount,
            unvalidatedDeliveryCount,
            highLatencyNodeCount,
            timeoutRiskNodeCount);

        var localSummary = BuildSummary(
            riskLevel,
            filteredDeliveries.Count,
            stationCount,
            hasVersionDrift,
            pendingConfirmationCount,
            unvalidatedDeliveryCount,
            highLatencyNodeCount,
            timeoutRiskNodeCount);

        var localNarrative = BuildLocalNarrative(localSummary, factors, checklist);

        var providerId = "local-rules";
        var modelVersion = "delivery-risk-v1";
        var aiUsed = false;
        var finalNarrative = localNarrative;

        var client = request.UseAiNarrative ? providers.NarrativeClient : null;
        if (client is not null)
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            if (health.Online)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    jobId = jobFilter,
                    stationId = stationFilter,
                    riskLevel,
                    totalDeliveries = filteredDeliveries.Count,
                    stationCount,
                    hasVersionDrift,
                    pendingConfirmationCount,
                    unvalidatedDeliveryCount,
                    highLatencyNodeCount,
                    timeoutRiskNodeCount,
                    factors = factors.Take(12),
                    checklist
                }, JsonOptions);

                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "recipe-delivery-risk-evaluate",
                    SystemPrompt: RiskSystemPrompt,
                    UserPrompt: $"请根据以下配方发布风险评估数据生成简洁的发布前核查总结：\n{payload}",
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

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "recipe-delivery-risk-evaluate",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: RiskSystemPrompt,
            UserPrompt: $"jobId={jobFilter ?? "*"}, stationId={stationFilter ?? "*"}, deliveries={filteredDeliveries.Count}, nodes={nodeSnapshots.Count}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: localSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new DeliveryRiskEvaluateResponse(
            EvaluationId: evaluationId,
            JobId: jobFilter,
            StationId: stationFilter,
            RiskLevel: riskLevel,
            TotalDeliveriesEvaluated: filteredDeliveries.Count,
            StationCount: stationCount,
            HasVersionDrift: hasVersionDrift,
            PendingConfirmationCount: pendingConfirmationCount,
            UnvalidatedDeliveryCount: unvalidatedDeliveryCount,
            HighLatencyNodeCount: highLatencyNodeCount,
            TimeoutRiskNodeCount: timeoutRiskNodeCount,
            Factors: factors,
            PrePublishChecklist: checklist,
            Summary: localSummary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private static string DetermineRiskLevel(IReadOnlyList<DeliveryRiskFactor> factors)
    {
        if (factors.Any(f => string.Equals(f.Severity, "High", StringComparison.OrdinalIgnoreCase)))
            return "High";
        if (factors.Any(f => string.Equals(f.Severity, "Medium", StringComparison.OrdinalIgnoreCase)))
            return "Medium";
        return "Low";
    }

    private static string ShortHash(string hash)
        => string.IsNullOrEmpty(hash) ? "-" : (hash.Length <= 8 ? hash : hash[..8]);

    private static IReadOnlyList<string> BuildChecklist(
        int deliveryCount,
        bool hasVersionDrift,
        int pendingConfirmationCount,
        int unvalidatedDeliveryCount,
        int highLatencyNodeCount,
        int timeoutRiskNodeCount)
    {
        var list = new List<string>();
        if (deliveryCount == 0)
            list.Add("当前范围内无配方下发回执，发布前请先确认目标工位已成功接收配方包。");
        if (hasVersionDrift)
            list.Add("核对各工位最近下发回执的 SourceVersion 与 WorkflowHash，统一版本后再执行发布。");
        if (unvalidatedDeliveryCount > 0)
            list.Add("对标记 RequiresValidation 的配方执行完整数据集验证，确认通过后再人工发布。");
        if (pendingConfirmationCount > 0)
            list.Add("人工复核待确认回执的 LocalVersion 与 ExpectedUpdatedAt，确认无误后通过发布接口手动确认。");
        if (timeoutRiskNodeCount > 0 || highLatencyNodeCount > 0)
            list.Add("检查高 P95 耗时及超时风险节点，必要时调整 __timeoutMs 或优化算子参数后再发布。");

        list.Add("本评估为只读检查，不会自动发布或切换配方；正式发布前请确认产线节拍与工位状态。");
        return list;
    }

    private static string BuildSummary(
        string riskLevel,
        int deliveryCount,
        int stationCount,
        bool hasVersionDrift,
        int pendingConfirmationCount,
        int unvalidatedDeliveryCount,
        int highLatencyNodeCount,
        int timeoutRiskNodeCount)
    {
        return $"配方发布风险等级：{riskLevel}。共评估 {deliveryCount} 条下发回执（覆盖 {stationCount} 个工位），"
             + $"多工位版本漂移={(hasVersionDrift ? "是" : "否")}，待确认交付={pendingConfirmationCount}，未验证交付={unvalidatedDeliveryCount}，"
             + $"高耗时节点={highLatencyNodeCount}，超时风险节点={timeoutRiskNodeCount}。";
    }

    private static string BuildLocalNarrative(
        string summary,
        IReadOnlyList<DeliveryRiskFactor> factors,
        IReadOnlyList<string> checklist)
    {
        var sb = new StringBuilder();
        sb.AppendLine(summary);
        if (factors.Count > 0)
        {
            sb.AppendLine("主要风险项：");
            foreach (var factor in factors.Take(5))
                sb.AppendLine($"- [{factor.Severity}] {factor.Title}：{factor.Detail}");
        }
        else
        {
            sb.AppendLine("未检测到多工位版本漂移、未验证交付或节点超时瓶颈风险。");
        }

        sb.AppendLine("发布前核查清单：");
        foreach (var item in checklist)
            sb.AppendLine($"- {item}");
        return sb.ToString().Trim();
    }
}
