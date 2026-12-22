using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Workflow;

/// <summary>
/// 参数差异工具：在应用 AI 建议前生成“当前值 → 建议值”的显式清单。
/// 这是 UI 展示与审计记录的共同事实源，避免界面显示与落库内容不一致。
/// </summary>
public static class ParameterDiffBuilder
{
    public static IReadOnlyList<AiParameterChange> FromRecommendations(
        NodeDefinition node,
        IReadOnlyList<CircleParameterRecommendation> recommendations)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(recommendations);
        var values = node.Parameters ?? [];
        return recommendations.Select(recommendation => new AiParameterChange(
            recommendation.Parameter,
            CurrentValue(values, recommendation.Parameter, recommendation.CurrentValue),
            recommendation.RecommendedValue,
            recommendation.Reason,
            recommendation.Risk)).ToArray();
    }

    /// <summary>把建议值写回节点参数，返回新的节点定义（不修改原对象）。</summary>
    public static NodeDefinition Apply(
        NodeDefinition node,
        IReadOnlyList<CircleParameterRecommendation> recommendations)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(recommendations);
        var parameters = node.Parameters is null
            ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(node.Parameters, StringComparer.Ordinal);
        foreach (var recommendation in recommendations)
        {
            if (!TryParse(recommendation.RecommendedValue, out var element)) continue;
            parameters[recommendation.Parameter] = element;
        }
        return node with { Parameters = parameters };
    }

    private static string CurrentValue(
        IReadOnlyDictionary<string, JsonElement> parameters,
        string key,
        string fallback)
    {
        if (!parameters.TryGetValue(key, out var element)) return fallback;
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? fallback,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => element.GetRawText()
        };
    }

    private static bool TryParse(string text, out JsonElement element)
    {
        if (bool.TryParse(text, out var boolean))
        {
            element = JsonSerializer.SerializeToElement(boolean);
            return true;
        }
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number))
        {
            element = JsonSerializer.SerializeToElement(number);
            return true;
        }
        element = JsonSerializer.SerializeToElement(text);
        return true;
    }
}

/// <summary>AI 参数变更的 UI/审计共用结构。</summary>
public sealed record AiParameterChange(
    string Parameter,
    string CurrentValue,
    string SuggestedValue,
    string Reason,
    string Risk);