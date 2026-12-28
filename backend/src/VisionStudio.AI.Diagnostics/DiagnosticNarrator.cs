using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Providers;

namespace VisionStudio.AI.Diagnostics;

/// <summary>
/// 诊断叙述生成器：规则引擎负责“是什么/怎么调”，模型只负责把结构化结论解释成自然语言。
/// 模型离线、超时或返回空文本时自动回退到本地确定性叙述，保证诊断功能不依赖网络。
/// </summary>
public sealed partial class DiagnosticNarrator(AiProviderRegistry providers, IAiInvocationAuditor? auditor = null)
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
            analysis.Metrics,
            MetricsSummary = new
            {
                input.NodeId,
                input.NodeType,
                input.Found,
                input.NominalRadius,
                input.FittedRadius,
                input.FitError,
                input.ValidCaliperCount,
                input.CaliperCount,
                input.MeanEdgeContrast,
                input.MinContrast,
                input.CoverageDeg,
                input.MinCoverageDegLimit,
                input.MaxAngularGapDeg,
                input.MaxAngularGapLimitDeg,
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
        {
            var (valid, validationNote) = ValidateCircleNarrativeEvidence(completion.Text, analysis, input);
            if (valid)
                return new CircleDiagnosticNarrative(completion.Text.Trim(), client.Descriptor.Id, AiUsed: true, EvidenceValidated: true);
            return new CircleDiagnosticNarrative(local, "local-rules", AiUsed: false, ModelError: validationNote, EvidenceValidated: false, EvidenceValidationNote: validationNote);
        }
        return new CircleDiagnosticNarrative(local, "local-rules", AiUsed: false, completion.Error);
    }

    private static string BuildLocalNarrative(CircleDiagnosticAnalysis analysis, CircleDiagnosticInput input)
    {
        var builder = new StringBuilder();
        builder.AppendLine("## 诊断结论");
        builder.AppendLine(analysis.Summary);
        builder.AppendLine();
        if (analysis.Metrics is { Count: > 0 })
        {
            builder.AppendLine("## 诊断指标");
            builder.AppendLine("| 参数名称 | 实际值 | 允许值 | 偏差 | 数据来源 | 数据有效性 | 是否超限 |");
            builder.AppendLine("|---|---|---|---|---|---|---|");
            foreach (var metric in analysis.Metrics)
            {
                builder.AppendFormat(
                    "| {0} | {1} | {2} | {3} | {4} | {5} | {6} |\n",
                    metric.Name,
                    metric.ActualValue ?? "-",
                    metric.AllowedValue ?? "-",
                    metric.Deviation ?? "-",
                    metric.DataSource,
                    metric.Validity,
                    metric.IsOutOfLimit);
            }
            builder.AppendLine();
        }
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
        {
            var (valid, validationNote) = ValidateNodeNarrativeEvidence(completion.Text, result, context);
            if (valid)
                return new NodeDiagnosisNarrative(completion.Text.Trim(), client.Descriptor.Id, AiUsed: true, EvidenceValidated: true);
            return new NodeDiagnosisNarrative(local, "local-rules", AiUsed: false, ModelError: validationNote, EvidenceValidated: false, EvidenceValidationNote: validationNote);
        }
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

    public static (bool Valid, string? ValidationNote) ValidateCircleNarrativeEvidence(
        string narrativeText,
        CircleDiagnosticAnalysis analysis,
        CircleDiagnosticInput input)
    {
        var allowedNumbers = new HashSet<double>();
        CollectNumbersFromText(analysis.Summary, allowedNumbers);
        foreach (var f in analysis.Findings) CollectNumbersFromText(f.Message, allowedNumbers);
        foreach (var e in analysis.Evidence) CollectNumbersFromText(e, allowedNumbers);
        foreach (var r in analysis.Recommendations)
        {
            CollectNumbersFromText(r.CurrentValue, allowedNumbers);
            CollectNumbersFromText(r.RecommendedValue, allowedNumbers);
            CollectNumbersFromText(r.Reason, allowedNumbers);
        }
        if (analysis.Metrics is not null)
        {
            foreach (var m in analysis.Metrics)
            {
                CollectNumbersFromText(m.ActualValue, allowedNumbers);
                CollectNumbersFromText(m.AllowedValue, allowedNumbers);
                CollectNumbersFromText(m.Deviation, allowedNumbers);
            }
        }
        allowedNumbers.Add(input.NominalRadius);
        allowedNumbers.Add(input.CaliperCount);
        allowedNumbers.Add(input.MinContrast);
        allowedNumbers.Add(input.RadialBand);
        allowedNumbers.Add(input.Sigma);
        if (input.FittedRadius is { } fr) allowedNumbers.Add(fr);
        if (input.FitError is { } fe) allowedNumbers.Add(fe);
        if (input.ValidCaliperCount is { } vc) allowedNumbers.Add(vc);
        if (input.MeanEdgeContrast is { } mec) allowedNumbers.Add(mec);
        if (input.CoverageDeg is { } cov) allowedNumbers.Add(cov);
        if (input.MaxAngularGapDeg is { } gap) allowedNumbers.Add(gap);
        if (input.MaxAngularGapLimitDeg is { } gapLim) allowedNumbers.Add(gapLim);
        if (input.OverexposedRatio is { } ov)
        {
            allowedNumbers.Add(ov);
            allowedNumbers.Add(Math.Round(ov * 100, 2));
        }

        var requiredRecommendations = analysis.Recommendations
            .Select(r => (r.Parameter, r.RecommendedValue))
            .ToArray();

        return ValidateNarrativeEvidenceCore(narrativeText, allowedNumbers, requiredRecommendations);
    }

    public static (bool Valid, string? ValidationNote) ValidateNodeNarrativeEvidence(
        string narrativeText,
        NodeDiagnosisResult result,
        NodeDiagnosisContext context)
    {
        var allowedNumbers = new HashSet<double>();
        CollectNumbersFromText(result.Summary, allowedNumbers);
        foreach (var f in result.Findings) CollectNumbersFromText(f.Message, allowedNumbers);
        foreach (var e in result.Evidence) CollectNumbersFromText(e, allowedNumbers);
        foreach (var r in result.Recommendations)
        {
            CollectNumbersFromText(r.CurrentValue, allowedNumbers);
            CollectNumbersFromText(r.RecommendedValue, allowedNumbers);
            CollectNumbersFromText(r.Reason, allowedNumbers);
        }
        if (context.Metrics is not null)
        {
            foreach (var m in context.Metrics.Values)
            {
                allowedNumbers.Add(m);
                allowedNumbers.Add(Math.Round(m * 100, 2));
            }
        }
        if (context.Parameters is not null)
        {
            foreach (var p in context.Parameters.Values)
            {
                if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var n) && double.IsFinite(n))
                    allowedNumbers.Add(n);
            }
        }

        var requiredRecommendations = result.Recommendations
            .Select(r => (r.Parameter, r.RecommendedValue))
            .ToArray();

        return ValidateNarrativeEvidenceCore(narrativeText, allowedNumbers, requiredRecommendations);
    }

    private static (bool Valid, string? ValidationNote) ValidateNarrativeEvidenceCore(
        string narrativeText,
        HashSet<double> allowedNumbers,
        IReadOnlyList<(string Parameter, string RecommendedValue)> requiredRecommendations)
    {
        if (string.IsNullOrWhiteSpace(narrativeText))
            return (false, "模型叙述为空，已回退本地规则叙述。");

        // 1. 允许常见章节序号 (1, 2, 3, 4, 5) 与标准样本验证数 (10, 5)
        foreach (var common in new[] { 1d, 2d, 3d, 4d, 5d, 10d })
            allowedNumbers.Add(common);

        // 2. 检查推荐数值是否被篡改：若叙述提到某参数名且给出建议，必须包含规则引擎建议的数值
        foreach (var (param, recVal) in requiredRecommendations)
        {
            if (narrativeText.Contains(param, StringComparison.OrdinalIgnoreCase)
                && double.TryParse(recVal, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                if (!narrativeText.Contains(recVal, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, $"大模型证据校验未通过：提及参数 '{param}' 时未准确引用规则建议值 '{recVal}'，已回退本地规则叙述。");
                }
            }
        }

        // 3. 检查是否出现未在真实运行数据/诊断证据中的测量数值
        foreach (Match match in NumberTokenRegex().Matches(narrativeText))
        {
            if (!double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                continue;
            var absVal = Math.Abs(parsed);
            var matched = allowedNumbers.Any(a => Math.Abs(Math.Abs(a) - absVal) <= Math.Max(0.05, Math.Abs(a) * 0.01));
            if (!matched)
            {
                return (false, $"大模型证据校验未通过：检测到未关联真实运行数据或诊断证据的数值 '{match.Value}'，已回退本地规则叙述。");
            }
        }

        return (true, null);
    }

    private static void CollectNumbersFromText(string? text, HashSet<double> target)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (Match match in NumberTokenRegex().Matches(text))
        {
            if (double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.IsFinite(num))
                target.Add(num);
        }
    }

    [GeneratedRegex(@"(?<![A-Za-z_])-?\d+(?:\.\d+)?")]
    private static partial Regex NumberTokenRegex();
}