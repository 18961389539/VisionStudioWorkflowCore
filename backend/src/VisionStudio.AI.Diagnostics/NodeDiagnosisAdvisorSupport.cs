using System.Globalization;
using System.Text.Json;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>
/// 通用节点诊断顾问基类：统一输入校验、参数/指标/事实读取、建议去重与严重度汇总。
/// 子类只需实现确定性规则（不访问图像/不调用模型），保证诊断可离线复现。
/// </summary>
public abstract class NodeDiagnosisAdvisorBase : INodeTuningAdvisor
{
    public abstract string NodeType { get; }
    public abstract string AdvisorId { get; }
    public virtual string Family => AdvisorId;
    public abstract string Title { get; }
    public virtual IReadOnlyList<string> SupportedNodeTypes => [NodeType];
    public virtual IReadOnlyList<string> MetricHints => [];
    public virtual IReadOnlyList<string> ParameterHints => [];
    public virtual IReadOnlyList<string> Capabilities => [];

    public async Task<NodeDiagnosisResult> DiagnoseAsync(NodeDiagnosisContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.NodeId))
            throw new ArgumentException("NodeId is required.", nameof(context));
        if (context.Metrics is not null)
        {
            foreach (var pair in context.Metrics)
            {
                if (!double.IsFinite(pair.Value))
                    throw new ArgumentException($"Metric '{pair.Key}' must be finite, got {pair.Value}.", nameof(context));
            }
        }
        var result = await DiagnoseCoreAsync(context, cancellationToken).ConfigureAwait(false);
        return result;
    }

    protected virtual Task<NodeDiagnosisResult> DiagnoseCoreAsync(NodeDiagnosisContext context, CancellationToken cancellationToken)
        => Task.FromResult(DiagnoseCore(context));

    /// <summary>同步规则实现的默认诊断入口。</summary>
    protected virtual NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context) => throw new NotSupportedException();

    protected NodeDiagnosisResult Finalize(NodeDiagnosisContext context, DiagnosisDraft draft, string? summary = null)
    {
        if (draft.Findings.Count == 0)
            draft.Finding("no-obvious-issue", "Info", "参数与观测指标未触发任何规则阈值，建议直接用数据集验证确认稳定性。");
        var severity = draft.Findings.Any(finding => finding.Severity == "Critical")
            ? "Critical"
            : draft.Findings.Any(finding => finding.Severity == "Warning") ? "Warning" : "Info";
        var resolvedSummary = summary ?? BuildDefaultSummary(draft.Findings, draft.Recommendations);
        return new NodeDiagnosisResult(
            context.NodeId,
            string.IsNullOrWhiteSpace(context.NodeType) ? NodeType : context.NodeType,
            AdvisorId,
            Family,
            severity,
            resolvedSummary,
            draft.Findings,
            draft.Recommendations
                .OrderByDescending(pair => pair.Value.Confidence)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Value)
                .ToArray(),
            draft.Evidence);
    }

    protected static string BuildDefaultSummary(
        IReadOnlyList<NodeDiagnosisFinding> findings,
        IReadOnlyDictionary<string, NodeDiagnosisRecommendation> recommendations)
    {
        var critical = findings.Count(finding => finding.Severity == "Critical");
        var warning = findings.Count(finding => finding.Severity == "Warning");
        if (critical == 0 && warning == 0)
            return "未发现明显问题：当前参数未触发诊断规则，建议用历史样本或验证数据集确认稳定性。";
        return critical > 0
            ? $"诊断发现 {critical} 个严重问题和 {warning} 个警告；请先处理严重项，再按建议调整 {recommendations.Count} 项参数并回归验证。"
            : $"诊断发现 {warning} 个警告；建议调整 {recommendations.Count} 项参数并用验证数据集回归确认。";
    }

    protected DiagnosisDraft NewDraft() => new();

    protected static double? Metric(NodeDiagnosisContext context, string name)
        => context.Metrics is not null && context.Metrics.TryGetValue(name, out var value) ? value : null;

    protected static double Metric(NodeDiagnosisContext context, string name, double fallback)
        => Metric(context, name) ?? fallback;

    /// <summary>读取数值参数（Parameters 优先），兼容数字、数字字符串与布尔。</summary>
    protected static double? ParameterNumber(NodeDiagnosisContext context, string name)
    {
        if (context.Parameters is null || !context.Parameters.TryGetValue(name, out var element)) return null;
        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetDouble(out var number) && double.IsFinite(number) => number,
            JsonValueKind.String when double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) => parsed,
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            _ => null
        };
    }

    protected static double? Number(NodeDiagnosisContext context, string name)
        => ParameterNumber(context, name) ?? Metric(context, name);

    protected static double Number(NodeDiagnosisContext context, string name, double fallback)
        => Number(context, name) ?? fallback;

    protected static string? Text(NodeDiagnosisContext context, string name, params string[] aliases)
    {
        foreach (var key in new[] { name }.Concat(aliases))
        {
            if (context.Facts is not null && context.Facts.TryGetValue(key, out var fact) && !string.IsNullOrWhiteSpace(fact))
                return fact.Trim();
            if (context.Parameters is not null && context.Parameters.TryGetValue(key, out var element))
            {
                var text = element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Number => element.GetRawText(),
                    _ => null
                };
                if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
            }
        }
        return null;
    }

    protected static bool Flag(NodeDiagnosisContext context, string name, bool fallback)
    {
        var text = Text(context, name);
        if (text is null) return fallback;
        return text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1" || text.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    protected static string Format(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    protected static string Integer(double value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
    protected static string Percent(double ratio) => $"{ratio * 100:0.##}%";
    protected static double Clamp(double value, double min, double max) => Math.Min(max, Math.Max(min, value));
}

/// <summary>一次诊断构建上下文（收集发现、建议与证据，最终由 Finalize 生成结果）。</summary>
public sealed class DiagnosisDraft
{
    private readonly Dictionary<string, NodeDiagnosisRecommendation> _recommendations = new(StringComparer.Ordinal);

    public List<NodeDiagnosisFinding> Findings { get; } = [];
    public List<string> Evidence { get; } = [];
    public IReadOnlyDictionary<string, NodeDiagnosisRecommendation> Recommendations => _recommendations;

    public void Finding(string reasonCode, string severity, string message)
        => Findings.Add(new NodeDiagnosisFinding(reasonCode, severity, message));

    public void Recommend(
        string parameter,
        string currentValue,
        string recommendedValue,
        string reason,
        double confidence,
        string risk)
    {
        var candidate = new NodeDiagnosisRecommendation(
            parameter, currentValue, recommendedValue, reason, Math.Round(Math.Clamp(confidence, 0, 1), 2), risk);
        if (!_recommendations.TryGetValue(parameter, out var existing) || existing.Confidence <= candidate.Confidence)
            _recommendations[parameter] = candidate;
    }

    public void Observe(string evidenceLine)
    {
        if (!string.IsNullOrWhiteSpace(evidenceLine)) Evidence.Add(evidenceLine);
    }
}
