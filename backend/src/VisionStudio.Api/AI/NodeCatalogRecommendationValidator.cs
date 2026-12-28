using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.Engine;

namespace VisionStudio.Api.AI;

/// <summary>
/// 节点目录参数建议校验器：
/// 将 AI 诊断建议分为三类：
/// 1. DirectApply（可直接应用）：节点目录存在该参数，且通过类型、范围、枚举和依赖条件（VisibleWhen）校验；
/// 2. CanvasManual（需要工程师在画布上调整）：ROI/几何位置类参数；
/// 3. FieldReference（仅供现场排查参考）：目录中未声明的参数或未通过契约校验的建议，禁止一键应用。
/// </summary>
public static class NodeCatalogRecommendationValidator
{
    private static readonly HashSet<string> CanvasParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "roi", "searchRegion", "centerX", "centerY", "angleStartDeg", "angleEndDeg", "searchLine"
    };

    public static IReadOnlyList<NodeDiagnosisRecommendation> ClassifyAndValidate(
        string nodeType,
        IReadOnlyList<NodeDiagnosisRecommendation> recommendations,
        IReadOnlyDictionary<string, JsonElement>? currentParameters = null)
    {
        if (recommendations.Count == 0) return recommendations;
        var catalog = BuiltInNodeCatalog.Items.FirstOrDefault(item =>
            item.Type.Equals(nodeType, StringComparison.OrdinalIgnoreCase));

        var effectiveParams = BuildEffectiveParameterStrings(catalog, currentParameters, recommendations);
        return recommendations
            .Select(rec => ValidateSingle(nodeType, catalog, rec, effectiveParams))
            .ToArray();
    }

    public static IReadOnlyList<CircleParameterRecommendation> ClassifyAndValidateCircle(
        string nodeType,
        IReadOnlyList<CircleParameterRecommendation> recommendations,
        IReadOnlyDictionary<string, JsonElement>? currentParameters = null)
    {
        if (recommendations.Count == 0) return recommendations;
        var catalog = BuiltInNodeCatalog.Items.FirstOrDefault(item =>
            item.Type.Equals(nodeType, StringComparison.OrdinalIgnoreCase));

        var asNodeRecs = recommendations.Select(r => new NodeDiagnosisRecommendation(
            r.Parameter, r.CurrentValue, r.RecommendedValue, r.Reason, r.Confidence, r.Risk,
            r.ActionKind, r.CanOneClickApply, r.ValidationNote)).ToArray();
        var effectiveParams = BuildEffectiveParameterStrings(catalog, currentParameters, asNodeRecs);

        return recommendations.Select(r =>
        {
            var validated = ValidateSingle(nodeType, catalog, new NodeDiagnosisRecommendation(
                r.Parameter, r.CurrentValue, r.RecommendedValue, r.Reason, r.Confidence, r.Risk), effectiveParams);
            return r with
            {
                ActionKind = validated.ActionKind,
                CanOneClickApply = validated.CanOneClickApply,
                ValidationNote = validated.ValidationNote
            };
        }).ToArray();
    }

    private static NodeDiagnosisRecommendation ValidateSingle(
        string nodeType,
        NodeCatalogItem? catalog,
        NodeDiagnosisRecommendation rec,
        IReadOnlyDictionary<string, string> effectiveParams)
    {
        if (CanvasParameters.Contains(rec.Parameter) || rec.Parameter.EndsWith("roi", StringComparison.OrdinalIgnoreCase))
        {
            return rec with
            {
                ActionKind = AiRecommendationActionKinds.CanvasManual,
                CanOneClickApply = false,
                ValidationNote = $"参数 '{rec.Parameter}' 涉及画布 ROI/几何位置，需要工程师在画布上手动调整。"
            };
        }

        if (catalog is null)
        {
            return rec with
            {
                ActionKind = AiRecommendationActionKinds.FieldReference,
                CanOneClickApply = false,
                ValidationNote = $"节点目录中未找到节点类型 '{nodeType}'，该建议仅供现场排查参考，禁止一键应用。"
            };
        }

        var descriptor = catalog.Parameters.FirstOrDefault(p =>
            p.Name.Equals(rec.Parameter, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null)
        {
            return rec with
            {
                ActionKind = AiRecommendationActionKinds.FieldReference,
                CanOneClickApply = false,
                ValidationNote = $"节点 '{nodeType}' 目录中未声明参数 '{rec.Parameter}'，仅供现场排查参考，禁止一键应用。"
            };
        }

        // 1. 类型与范围校验
        var typeError = ValidateTypeAndRange(descriptor, rec.RecommendedValue);
        if (typeError is not null)
        {
            return rec with
            {
                ActionKind = AiRecommendationActionKinds.FieldReference,
                CanOneClickApply = false,
                ValidationNote = typeError
            };
        }

        // 2. 依赖条件校验 (VisibleWhen)
        if (descriptor.VisibleWhen is { } dep)
        {
            effectiveParams.TryGetValue(dep.Parameter, out var depValue);
            var satisfied = depValue is not null
                && dep.Values.Any(v => string.Equals(v, depValue, StringComparison.OrdinalIgnoreCase));
            if (!satisfied)
            {
                return rec with
                {
                    ActionKind = AiRecommendationActionKinds.FieldReference,
                    CanOneClickApply = false,
                    ValidationNote = $"参数 '{rec.Parameter}' 依赖条件 {dep.Parameter} ∈ [{string.Join(", ", dep.Values)}]，当前值 '{depValue ?? "未设置"}' 不满足，仅供现场排查参考。"
                };
            }
        }

        return rec with
        {
            ActionKind = AiRecommendationActionKinds.DirectApply,
            CanOneClickApply = true,
            ValidationNote = null
        };
    }

    private static string? ValidateTypeAndRange(ParameterDescriptor descriptor, string rawValue)
    {
        var kind = descriptor.Type.Trim().ToLowerInvariant();
        switch (kind)
        {
            case "number":
            {
                if (!double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
                    || !double.IsFinite(num))
                {
                    return $"参数 '{descriptor.Name}' 期望数值类型，建议值 '{rawValue}' 无效，禁止一键应用。";
                }
                if (descriptor.Integer && Math.Abs(num - Math.Round(num)) > 1e-9)
                {
                    return $"参数 '{descriptor.Name}' 期望整数，建议值 '{rawValue}' 非整数，禁止一键应用。";
                }
                if (descriptor.Min is { } min && double.IsFinite(min) && num < min - 1e-9)
                {
                    return $"参数 '{descriptor.Name}' 建议值 {rawValue} 低于允许最小值 {min}，禁止一键应用。";
                }
                if (descriptor.Max is { } max && double.IsFinite(max) && num > max + 1e-9)
                {
                    return $"参数 '{descriptor.Name}' 建议值 {rawValue} 超过允许最大值 {max}，禁止一键应用。";
                }
                return null;
            }
            case "boolean":
            {
                if (!string.Equals(rawValue, "true", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(rawValue, "false", StringComparison.OrdinalIgnoreCase))
                {
                    return $"参数 '{descriptor.Name}' 期望布尔值 (true/false)，建议值 '{rawValue}' 无效，禁止一键应用。";
                }
                return null;
            }
            case "select":
            {
                if (descriptor.Options is { Count: > 0 } options
                    && !options.Any(opt => string.Equals(opt.Value, rawValue, StringComparison.OrdinalIgnoreCase)))
                {
                    return $"参数 '{descriptor.Name}' 建议值 '{rawValue}' 不在允许枚举 [{string.Join(", ", options.Select(o => o.Value))}] 内，禁止一键应用。";
                }
                return null;
            }
            default:
                return null;
        }
    }

    private static Dictionary<string, string> BuildEffectiveParameterStrings(
        NodeCatalogItem? catalog,
        IReadOnlyDictionary<string, JsonElement>? currentParameters,
        IReadOnlyList<NodeDiagnosisRecommendation> recommendations)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (catalog is not null)
        {
            foreach (var p in catalog.Parameters)
            {
                if (p.DefaultValue is not null)
                    map[p.Name] = Convert.ToString(p.DefaultValue, CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }
        if (currentParameters is not null)
        {
            foreach (var pair in currentParameters)
            {
                map[pair.Key] = pair.Value.ValueKind switch
                {
                    JsonValueKind.String => pair.Value.GetString() ?? string.Empty,
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Number => pair.Value.GetRawText(),
                    _ => pair.Value.GetRawText()
                };
            }
        }
        foreach (var rec in recommendations)
        {
            if (!string.IsNullOrWhiteSpace(rec.RecommendedValue))
                map[rec.Parameter] = rec.RecommendedValue.Trim();
        }
        return map;
    }
}
