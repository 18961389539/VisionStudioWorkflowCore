using System.Text.Json;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.Api.AI;

/// <summary>
/// AI 建议参数事务的 JSON 比较/差异工具。
/// 语义比较原则：对象键顺序无关、数字按数值比较（10 与 10.0 等价），其余按 JSON 值严格比较。
/// 不依赖调用方传入的字符串序列化结果，避免属性顺序或格式差异被误判为“人工修改”。
/// </summary>
internal static class AiSuggestionParameterDiff
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static JsonElement ToObjectElement(Dictionary<string, JsonElement>? parameters)
    {
        var copy = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (parameters is not null)
        {
            foreach (var pair in parameters) copy[pair.Key] = pair.Value.Clone();
        }
        return JsonSerializer.SerializeToElement(copy, JsonOptions);
    }

    public static Dictionary<string, JsonElement> ToParameterDictionary(JsonElement? parameters)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (parameters is { ValueKind: JsonValueKind.Object } obj)
        {
            foreach (var property in obj.EnumerateObject()) result[property.Name] = property.Value.Clone();
        }
        return result;
    }

    /// <summary>当前参数是否已经偏离“应用后参数”（即应用之后又被人工修改/增删了参数）。</summary>
    public static bool HasManualEdits(JsonElement? currentParameters, JsonElement? appliedParameters)
    {
        var current = ToParameterDictionary(currentParameters);
        var applied = ToParameterDictionary(appliedParameters);
        foreach (var key in current.Keys.Union(applied.Keys, StringComparer.Ordinal))
        {
            var hasCurrent = current.TryGetValue(key, out var currentValue);
            var hasApplied = applied.TryGetValue(key, out var appliedValue);
            if (hasCurrent != hasApplied) return true;
            if (hasCurrent && !AreEquivalent(currentValue, appliedValue)) return true;
        }
        return false;
    }

    /// <summary>
    /// 生成“当前参数 → 原始参数（BeforeParameters）”的恢复差异。
    /// 只列出实际会变化的参数；ManuallyModified 标记该参数是否在应用后被人工改过。
    /// </summary>
    public static IReadOnlyList<AiSuggestionParameterDifference> BuildDifferences(
        JsonElement? currentParameters,
        JsonElement? appliedParameters,
        JsonElement? restoreParameters)
    {
        var current = ToParameterDictionary(currentParameters);
        var applied = ToParameterDictionary(appliedParameters);
        var restore = ToParameterDictionary(restoreParameters);
        var differences = new List<AiSuggestionParameterDifference>();
        foreach (var key in current.Keys.Union(restore.Keys, StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal))
        {
            var hasCurrent = current.TryGetValue(key, out var currentValue);
            var hasRestore = restore.TryGetValue(key, out var restoreValue);
            if (hasCurrent == hasRestore && (!hasCurrent || AreEquivalent(currentValue, restoreValue))) continue;

            var hasApplied = applied.TryGetValue(key, out var appliedValue);
            var manuallyModified = !(hasApplied == hasCurrent
                && (!hasCurrent || AreEquivalent(appliedValue, currentValue)));
            var change = !hasRestore
                ? SuggestionParameterChanges.Remove
                : !hasCurrent ? SuggestionParameterChanges.Add : SuggestionParameterChanges.Restore;
            differences.Add(new AiSuggestionParameterDifference(
                key,
                hasCurrent ? currentValue.Clone() : null,
                hasRestore ? restoreValue.Clone() : null,
                manuallyModified,
                change));
        }
        return differences;
    }

    public static bool AreEquivalent(JsonElement? left, JsonElement? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return AreEquivalent(left.Value, right.Value);
    }

    private static bool AreEquivalent(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind) return false;
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var leftProperties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in left.EnumerateObject()) leftProperties[property.Name] = property.Value;
                var rightProperties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in right.EnumerateObject()) rightProperties[property.Name] = property.Value;
                if (leftProperties.Count != rightProperties.Count) return false;
                foreach (var pair in leftProperties)
                {
                    if (!rightProperties.TryGetValue(pair.Key, out var rightValue)) return false;
                    if (!AreEquivalent(pair.Value, rightValue)) return false;
                }
                return true;
            }
            case JsonValueKind.Array:
            {
                if (left.GetArrayLength() != right.GetArrayLength()) return false;
                using var leftEnumerator = left.EnumerateArray();
                using var rightEnumerator = right.EnumerateArray();
                while (leftEnumerator.MoveNext() && rightEnumerator.MoveNext())
                {
                    if (!AreEquivalent(leftEnumerator.Current, rightEnumerator.Current)) return false;
                }
                return true;
            }
            case JsonValueKind.Number:
                return AreNumericEqual(left, right);
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            default:
                // Null / True / False / Undefined：同 ValueKind 即等价。
                return true;
        }
    }

    private static bool AreNumericEqual(JsonElement left, JsonElement right)
    {
        if (left.TryGetDecimal(out var leftDecimal) && right.TryGetDecimal(out var rightDecimal))
            return leftDecimal == rightDecimal;
        return left.TryGetDouble(out var leftDouble)
            && right.TryGetDouble(out var rightDouble)
            && leftDouble.Equals(rightDouble);
    }
}
