using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Providers;

namespace VisionStudio.AI.Diagnostics;

/// <summary>
/// 诊断叙述生成器：规则引擎负责“是什么/怎么调”，模型只负责把结构化结论解释成自然语言。
/// 模型离线、超时或返回空文本时自动回退到本地确定性叙述，保证诊断功能不依赖网络。
/// </summary>
public sealed class DiagnosticNarrator(AiProviderRegistry providers, IAiInvocationAuditor? auditor = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AiProviderRegistry _providers = providers ?? throw new ArgumentNullException(nameof(providers));

    private const string SystemPrompt =
        "你是工业机器视觉调试助手。输入是确定性规则引擎已经算好的诊断结果。"
        + "你只能用简体中文解释原因、排查顺序和验证方法，禁止修改任何建议参数的数值，"
        + "禁止编造未提供的测量值，禁止建议自动发布配方或直接写 PLC。";

    public async Task<CircleDiagnosticNarrative> ComposeAsync(
        CircleDiagnosticAnalysis analysis,
        CircleDiagnosticInput input,
        bool useAiNarrative,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(input);
        var local = BuildLocalNarrative(analysis, input);
        var client = useAiNarrative ? _providers.NarrativeClient : null;
        if (client is null)
            return new CircleDiagnosticNarrative(local, "local-rules", AiUsed: false);

        // 模型不在线时不要用完整请求超时拖住诊断：先做一次短健康检查，失败立即回退本地叙述。
        using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
        var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
        if (!health.Online)
            return new CircleDiagnosticNarrative(local, "local-rules", AiUsed: false, health.Detail);

        var payload = JsonSerializer.Serialize(new
        {
            analysis.Summary,
            analysis.Severity,
            analysis.Findings,
            analysis.Recommendations,
            Metrics = new
            {
                input.NodeId,
                input.NodeType,
                input.NominalRadius,
                input.FittedRadius,
                input.FitError,
                input.ValidCaliperCount,
                input.CaliperCount,
                input.MeanEdgeContrast,
                input.MinContrast,
                input.CoverageDeg,
                input.OverexposedRatio
            }
        }, JsonOptions);
        var request = new AiCompletionRequest(
            Purpose: "circle-diagnostic-narrative",
            SystemPrompt: SystemPrompt,
            UserPrompt: "请根据以下诊断 JSON 生成一段诊断报告，包含：检测失败原因分析、建议调整、"
                + "历史样本验证建议三部分。不要修改任何数值。\n" + payload,
            ContainsCustomerImage: false,
            MaxOutputChars: 4000);
        var completion = await client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        if (auditor is not null)
        {
            await auditor.RecordAsync(new AiInvocationTrace(
                TraceId: $"ai-trace-{Guid.NewGuid():N}"[..22],
                Purpose: request.Purpose,
                PlanId: null,
                SuggestionId: null,
                Actor: null,
                Role: null,
                SystemPrompt: request.SystemPrompt,
                UserPrompt: request.UserPrompt,
                ProviderId: client.Descriptor.Id,
                ModelVersion: client.Descriptor.Model,
                IsLocalProvider: client.Descriptor.IsLocal,
                ToolCalls: [new AiToolCallRecord("CircleTuningAdvisor.Advise", $"node={input.NodeId}", "Success", 0)],
                FinalStatus: completion.Success ? "Completed" : "FallbackLocal",
                FinalResultSummary: completion.Success ? "AI narrative generated" : completion.Error,
                ApprovalId: null,
                PreExecutionVersionId: null,
                RegressionStatus: null,
                CreatedAt: DateTimeOffset.UtcNow,
                CompletedAt: DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        }
        if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
            return new CircleDiagnosticNarrative(completion.Text.Trim(), client.Descriptor.Id, AiUsed: true);
        return new CircleDiagnosticNarrative(local, "local-rules", AiUsed: false, completion.Error);
    }

    private static string BuildLocalNarrative(CircleDiagnosticAnalysis analysis, CircleDiagnosticInput input)
    {
        var builder = new StringBuilder();
        builder.AppendLine("## 诊断结论");
        builder.AppendLine(analysis.Summary);
        builder.AppendLine();
        builder.AppendLine("## 主要原因");
        foreach (var finding in analysis.Findings)
            builder.AppendLine($"- [{finding.Severity}] {finding.Message}");
        builder.AppendLine();

        if (analysis.Recommendations.Count > 0)
        {
            builder.AppendLine("## 建议调整");
            builder.AppendLine("| 参数 | 当前值 | 建议值 | 风险 | 说明 |");
            builder.AppendLine("|---|---|---|---|---|");
            foreach (var recommendation in analysis.Recommendations)
            {
                builder.AppendFormat(
                    "| {0} | {1} | {2} | {3} | {4} |\n",
                    recommendation.Parameter,
                    recommendation.CurrentValue,
                    recommendation.RecommendedValue,
                    recommendation.Risk,
                    recommendation.Reason);
            }
            builder.AppendLine();
        }

        builder.AppendLine("## 建议先使用历史样本验证");
        if (input.SuccessfulSamples is { Count: > 0 })
        {
            builder.AppendLine(
                $"- 已提供 {input.SuccessfulSamples.Count} 条历史成功样本记录；应用建议后请先在相同光照与节拍下回归。");
        }
        else
        {
            builder.AppendLine("- 未提供历史样本摘要；建议从验证数据集中至少选取 10 个 OK 样本与 5 个 NG 样本回归。");
        }
        if (input.RecentFailures is { Count: > 0 })
            builder.AppendLine($"- 最近失败样本 {input.RecentFailures.Count} 条，优先确认是否存在反光、遮挡或产品换型。");
        builder.AppendLine();
        builder.AppendLine("> 本报告由本地规则引擎生成；AI 只负责解释，建议数值不随模型变化。");
        return builder.ToString().TrimEnd();
    }

    /// <summary>通用节点诊断叙述：与圆拟合诊断共用同一模型边界（只解释结构化结果，不修改数值）。</summary>
    public async Task<NodeDiagnosisNarrative> ComposeNodeAsync(
        NodeDiagnosisResult result,
        NodeDiagnosisContext context,
        bool useAiNarrative,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(context);
        var local = BuildLocalNodeNarrative(result);
        var client = useAiNarrative ? _providers.NarrativeClient : null;
        if (client is null)
            return new NodeDiagnosisNarrative(local, "local-rules", AiUsed: false);

        using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
        var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
        if (!health.Online)
            return new NodeDiagnosisNarrative(local, "local-rules", AiUsed: false, health.Detail);

        var payload = JsonSerializer.Serialize(new
        {
            result.NodeId,
            result.NodeType,
            result.AdvisorId,
            result.Family,
            result.Severity,
            result.Summary,
            result.Findings,
            result.Recommendations,
            result.Evidence,
            Metrics = context.Metrics,
            Facts = context.Facts
        }, JsonOptions);
        var request = new AiCompletionRequest(
            Purpose: "node-diagnostic-narrative",
            SystemPrompt: SystemPrompt,
            UserPrompt: "请根据以下节点诊断 JSON 生成简体中文诊断报告：问题原因、建议调整、回归验证三部分。"
                + "禁止修改任何建议数值，禁止编造未提供的测量值。\n" + payload,
            ContainsCustomerImage: false,
            MaxOutputChars: 4000);
        var completion = await client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        if (auditor is not null)
        {
            await auditor.RecordAsync(new AiInvocationTrace(
                TraceId: $"ai-trace-{Guid.NewGuid():N}"[..22],
                Purpose: request.Purpose,
                PlanId: null,
                SuggestionId: null,
                Actor: null,
                Role: null,
                SystemPrompt: request.SystemPrompt,
                UserPrompt: request.UserPrompt,
                ProviderId: client.Descriptor.Id,
                ModelVersion: client.Descriptor.Model,
                IsLocalProvider: client.Descriptor.IsLocal,
                ToolCalls: [new AiToolCallRecord($"NodeTuningAdvisor.{result.AdvisorId}", $"node={result.NodeId}", "Success", 0)],
                FinalStatus: completion.Success ? "Completed" : "FallbackLocal",
                FinalResultSummary: completion.Success ? "AI node narrative generated" : completion.Error,
                ApprovalId: null,
                PreExecutionVersionId: null,
                RegressionStatus: null,
                CreatedAt: DateTimeOffset.UtcNow,
                CompletedAt: DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        }
        if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
            return new NodeDiagnosisNarrative(completion.Text.Trim(), client.Descriptor.Id, AiUsed: true);
        return new NodeDiagnosisNarrative(local, "local-rules", AiUsed: false, completion.Error);
    }

    private static string BuildLocalNodeNarrative(NodeDiagnosisResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine("## 诊断结论");
        builder.AppendLine($"{result.Summary}（advisor={result.AdvisorId}, severity={result.Severity}）");
        builder.AppendLine();
        builder.AppendLine("## 主要原因");
        foreach (var finding in result.Findings)
            builder.AppendLine($"- [{finding.Severity}] {finding.Message}");
        builder.AppendLine();
        if (result.Recommendations.Count > 0)
        {
            builder.AppendLine("## 建议调整");
            builder.AppendLine("| 参数 | 当前值 | 建议值 | 风险 | 说明 |");
            builder.AppendLine("|---|---|---|---|---|");
            foreach (var recommendation in result.Recommendations)
                builder.AppendFormat("| {0} | {1} | {2} | {3} | {4} |\n",
                    recommendation.Parameter, recommendation.CurrentValue, recommendation.RecommendedValue,
                    recommendation.Risk, recommendation.Reason);
            builder.AppendLine();
        }
        if (result.Evidence.Count > 0)
        {
            builder.AppendLine("## 观测证据");
            foreach (var evidence in result.Evidence)
                builder.AppendLine($"- {evidence}");
            builder.AppendLine();
        }
        builder.AppendLine("> 本报告由本地规则引擎生成；AI 只负责解释，建议数值不随模型变化。");
        return builder.ToString().TrimEnd();
    }
}