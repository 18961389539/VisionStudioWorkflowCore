using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Shadow;

namespace VisionStudio.Api.AI;

public sealed record ShadowDisagreementExplainRequest(
    string? StationId = null,
    int Take = 200,
    bool UseAiNarrative = false);

public sealed record ShadowDisagreementCluster(
    string ClusterKey,
    string Direction,
    string Tendency,
    string DifferenceHint,
    int Count,
    int PendingReviewCount,
    int ConfirmedCount,
    double AveragePrimaryDurationMs,
    double AverageShadowDurationMs,
    IReadOnlyList<string> SampleDisagreementIds,
    string ReviewAdvice);

public sealed record ShadowDisagreementExplainResponse(
    string AnalysisId,
    string StationId,
    string? ShadowSessionId,
    bool SessionActive,
    long TotalCompared,
    int TotalDisagreements,
    int OverkillRiskCount,
    int MissRiskCount,
    int ErrorDisagreementCount,
    int OtherDisagreementCount,
    string DominantTendency,
    IReadOnlyList<ShadowDisagreementCluster> Clusters,
    IReadOnlyList<string> ReviewRecommendations,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 离线回放与影子运行分歧只读 AI 分析服务：
/// - 只读读取 <see cref="ShadowRunService.GetReport"/> 与 <see cref="ShadowRunService.ListDisagreements"/>；
/// - 按主/影判定方向（如 PrimaryOK_ShadowNG / PrimaryNG_ShadowOK）与差异特征聚类；
/// - 评估影子工作流过杀/漏检/异常倾向并给出人工复核建议；
/// - 全程支持离线规则分析，可选接入 NarrativeClient 润色说明，所有调用完整写入 AiInvocationAuditStore。
/// </summary>
public sealed class ReplayShadowAiService(
    ShadowRunService shadowRunService,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉离线回放与影子运行分歧只读分析助手。请基于提供的影子运行统计、"
        + "主/影判定分歧聚类与过杀/漏检倾向，用简体中文给出客观复核建议，禁止编造未提供的样本数据或自动切换配方。";

    public async Task<ShadowDisagreementExplainResponse> ExplainShadowDisagreementsAsync(
        ShadowDisagreementExplainRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var analysisId = $"ai-rsh-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-rsh-tr-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var take = Math.Clamp(request.Take, 1, 2000);
        var normalizedStation = ProductionRuntimeStationIds.Normalize(request.StationId);
        var toolCalls = new List<AiToolCallRecord>();

        ShadowValidationReport? report = null;
        var sw = Stopwatch.StartNew();
        try
        {
            report = shadowRunService.GetReport(request.StationId);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "ShadowRunService.GetReport",
                $"stationId={normalizedStation}",
                "Success",
                sw.ElapsedMilliseconds,
                $"sessionId={report.ShadowSessionId}, active={report.Active}, totalCompared={report.Metrics.TotalCompared}, disagreements={report.Metrics.DisagreementCount}"));
        }
        catch (ApiNotFoundException ex)
        {
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "ShadowRunService.GetReport",
                $"stationId={normalizedStation}",
                "NotFound",
                sw.ElapsedMilliseconds,
                ex.Message));
        }

        sw.Restart();
        var disagreements = shadowRunService.ListDisagreements(request.StationId, take);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "ShadowRunService.ListDisagreements",
            $"stationId={normalizedStation}, take={take}",
            "Success",
            sw.ElapsedMilliseconds,
            $"count={disagreements.Count}"));

        var stationId = report?.StationId ?? normalizedStation;
        var totalCompared = report?.Metrics.TotalCompared ?? 0;

        var classified = disagreements
            .Select(d =>
            {
                var primary = NormalizeDisposition(d.PrimaryDisposition);
                var shadow = NormalizeDisposition(d.ShadowDisposition);
                var direction = $"Primary{primary}_Shadow{shadow}";
                var tendency = ClassifyTendency(primary, shadow, d.ShadowError);
                var hint = BuildDifferenceHint(d);
                return new ClassifiedDisagreement(d, direction, tendency, hint);
            })
            .ToList();

        var overkillCount = classified.Count(x => x.Tendency == "OverkillRisk");
        var missCount = classified.Count(x => x.Tendency == "MissRisk");
        var errorCount = classified.Count(x => x.Tendency == "ExecutionError");
        var otherCount = classified.Count - overkillCount - missCount - errorCount;

        var dominantTendency = DetermineDominantTendency(
            classified.Count, overkillCount, missCount, errorCount);

        var clusters = classified
            .GroupBy(x => (x.Direction, x.Tendency, x.DifferenceHint))
            .Select(g =>
            {
                var items = g.Select(x => x.Record).ToList();
                return new ShadowDisagreementCluster(
                    ClusterKey: $"{g.Key.Direction}|{g.Key.DifferenceHint}",
                    Direction: g.Key.Direction,
                    Tendency: g.Key.Tendency,
                    DifferenceHint: g.Key.DifferenceHint,
                    Count: items.Count,
                    PendingReviewCount: items.Count(x => x.ReviewStatus == ShadowReviewStatus.Pending),
                    ConfirmedCount: items.Count(x => x.ReviewStatus == ShadowReviewStatus.Confirmed),
                    AveragePrimaryDurationMs: Math.Round(items.Average(x => x.PrimaryDurationMs), 2),
                    AverageShadowDurationMs: Math.Round(items.Average(x => x.ShadowDurationMs), 2),
                    SampleDisagreementIds: items.Take(5).Select(x => x.DisagreementId).ToArray(),
                    ReviewAdvice: BuildClusterAdvice(g.Key.Direction, g.Key.Tendency, g.Key.DifferenceHint, items.Count));
            })
            .OrderByDescending(c => c.Count)
            .ThenByDescending(c => c.PendingReviewCount)
            .ToArray();

        var recommendations = BuildRecommendations(
            report, classified.Count, overkillCount, missCount, errorCount, clusters);

        var localNarrative = BuildLocalNarrative(
            stationId, report, classified.Count, overkillCount, missCount, errorCount, dominantTendency, clusters, recommendations);

        var providerId = "local-rules";
        var modelVersion = "replay-shadow-v1";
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
                    stationId,
                    shadowSessionId = report?.ShadowSessionId,
                    totalCompared,
                    totalDisagreements = classified.Count,
                    overkillCount,
                    missCount,
                    errorCount,
                    dominantTendency,
                    clusters = clusters.Take(8),
                    recommendations
                }, JsonOptions);

                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "shadow-disagreement-explain",
                    SystemPrompt: SystemPrompt,
                    UserPrompt: $"请根据以下影子运行分歧聚类与统计给出简洁复核结论：\n{payload}",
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

        var userPromptSummary = $"stationId={stationId}, take={take}, totalCompared={totalCompared}, disagreements={classified.Count}";
        var resultSummary = $"工位 {stationId} 影子分歧分析完成：共 {classified.Count} 条分歧（过杀倾向 {overkillCount} / 漏检倾向 {missCount} / 异常 {errorCount}），主导倾向 {dominantTendency}，聚类 {clusters.Length} 组。";

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "shadow-disagreement-explain",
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
            FinalResultSummary: resultSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new ShadowDisagreementExplainResponse(
            AnalysisId: analysisId,
            StationId: stationId,
            ShadowSessionId: report?.ShadowSessionId,
            SessionActive: report?.Active ?? false,
            TotalCompared: totalCompared,
            TotalDisagreements: classified.Count,
            OverkillRiskCount: overkillCount,
            MissRiskCount: missCount,
            ErrorDisagreementCount: errorCount,
            OtherDisagreementCount: otherCount,
            DominantTendency: dominantTendency,
            Clusters: clusters,
            ReviewRecommendations: recommendations,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private sealed record ClassifiedDisagreement(
        ShadowDisagreementRecord Record,
        string Direction,
        string Tendency,
        string DifferenceHint);

    private static string NormalizeDisposition(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "UNKNOWN";
        return raw.Trim().ToUpperInvariant();
    }

    private static string ClassifyTendency(string primary, string shadow, string? shadowError)
    {
        if (shadow == "ERROR" || !string.IsNullOrWhiteSpace(shadowError))
            return "ExecutionError";
        if (primary == "OK" && shadow is "NG" or "REVIEW")
            return "OverkillRisk";
        if (primary == "NG" && shadow is "OK" or "REVIEW")
            return "MissRisk";
        if (primary == "REVIEW" && shadow == "OK")
            return "MissRisk";
        if (primary == "REVIEW" && shadow == "NG")
            return "OverkillRisk";
        return "OtherDisagreement";
    }

    private static string BuildDifferenceHint(ShadowDisagreementRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.ShadowError))
        {
            var trimmed = record.ShadowError.Trim();
            return trimmed.Length > 48 ? $"异常:{trimmed[..48]}" : $"异常:{trimmed}";
        }
        if (!string.IsNullOrWhiteSpace(record.DefectCategory))
            return $"类别:{record.DefectCategory.Trim()}";

        var deltaMs = record.ShadowDurationMs - record.PrimaryDurationMs;
        if (deltaMs > 20.0)
            return "影子耗时显著增加(>20ms)";
        if (deltaMs < -20.0)
            return "影子耗时显著降低(<-20ms)";
        return "判定边界差异(耗时接近)";
    }

    private static string DetermineDominantTendency(int total, int overkill, int miss, int error)
    {
        if (total == 0)
            return "None";
        if (error > 0 && error >= overkill && error >= miss)
            return "ExecutionError";
        if (overkill > miss && overkill > 0)
            return "OverkillRisk";
        if (miss > overkill && miss > 0)
            return "MissRisk";
        if (overkill > 0 && miss > 0 && overkill == miss)
            return "Balanced";
        return "OtherDisagreement";
    }

    private static string BuildClusterAdvice(string direction, string tendency, string hint, int count) =>
        tendency switch
        {
            "OverkillRisk" => $"方向 {direction}（{hint}，共 {count} 条）提示候选配方存在过杀倾向，建议抽检人工复核是否为轻微噪点或阈值过严。",
            "MissRisk" => $"方向 {direction}（{hint}，共 {count} 条）提示候选配方存在漏检风险，建议优先复核确认是否遗漏真实缺陷。",
            "ExecutionError" => $"方向 {direction}（{hint}，共 {count} 条）存在影子执行异常，建议排查节点异常或调整 ShadowBudgetMs。",
            _ => $"方向 {direction}（{hint}，共 {count} 条）存在判定差异，建议结合图像与追溯上下文人工确认。"
        };

    private static IReadOnlyList<string> BuildRecommendations(
        ShadowValidationReport? report,
        int totalDisagreements,
        int overkillCount,
        int missCount,
        int errorCount,
        IReadOnlyList<ShadowDisagreementCluster> clusters)
    {
        var list = new List<string>();
        if (totalDisagreements == 0)
        {
            if (report is null)
                list.Add("当前工位尚无活跃影子会话且无历史分歧记录，可先启动影子运行采集对比样本。");
            else
                list.Add($"当前已对比 {report.Metrics.TotalCompared} 帧，主/影判定完全一致，无分歧样本需要复核。");
            return list;
        }

        if (missCount > 0)
            list.Add($"检测到 {missCount} 条漏检倾向分歧（如 PrimaryNG_ShadowOK），建议优先人工复核并核查候选配方检出阈值是否过松。");
        if (overkillCount > 0)
            list.Add($"检测到 {overkillCount} 条过杀倾向分歧（如 PrimaryOK_ShadowNG），建议核查候选配方灵敏度与滤波参数是否过严。");
        if (errorCount > 0)
            list.Add($"检测到 {errorCount} 条影子执行异常分歧，建议排查异常节点及耗时预算，避免上线后触发误报警。");

        var pendingTotal = clusters.Sum(c => c.PendingReviewCount);
        if (pendingTotal > 0)
            list.Add($"尚有 {pendingTotal} 条分歧处于待复核状态，建议完成人工真值标注后导出确认数据集用于离线回放回归验证。");

        return list;
    }

    private static string BuildLocalNarrative(
        string stationId,
        ShadowValidationReport? report,
        int totalDisagreements,
        int overkillCount,
        int missCount,
        int errorCount,
        string dominantTendency,
        IReadOnlyList<ShadowDisagreementCluster> clusters,
        IReadOnlyList<string> recommendations)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"工位 {stationId} 离线回放与影子运行分歧分析（离线规则）：");
        if (report is not null)
            sb.AppendLine($"- 影子会话：{report.ShadowSessionId}（{(report.Active ? "运行中" : "已停止")}），累计对比 {report.Metrics.TotalCompared} 帧。");
        else
            sb.AppendLine("- 影子会话：当前无活跃会话报告，基于已留存分歧记录进行分析。");

        sb.AppendLine($"- 分歧统计：共 {totalDisagreements} 条（过杀倾向 {overkillCount}、漏检倾向 {missCount}、执行异常 {errorCount}），主导倾向：{dominantTendency}。");
        if (clusters.Count > 0)
        {
            sb.AppendLine("- 主要分歧聚类：");
            foreach (var c in clusters.Take(5))
                sb.AppendLine($"  * [{c.Direction}] {c.DifferenceHint}：{c.Count} 条（待复核 {c.PendingReviewCount} 条）");
        }
        sb.AppendLine("- 复核建议：");
        foreach (var rec in recommendations)
            sb.AppendLine($"  * {rec}");
        return sb.ToString().TrimEnd();
    }
}
