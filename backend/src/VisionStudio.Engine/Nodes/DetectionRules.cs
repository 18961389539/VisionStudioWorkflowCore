using System.Text.Json;

namespace VisionStudio.Engine;

/// <summary>单个类别的质量门限：置信度覆盖、面积范围与最终数量上下限（0 表示不限制）。</summary>
internal sealed record DetectionClassRule(
    int ClassId, string? Label, double? MinConfidence,
    double MinAreaPx, double MaxAreaPx, int MinCount, int MaxCount);

/// <summary>
/// 类别级质量门限（从 <c>classRules</c> JSON 解析）。JSON 形如
/// <c>{"rules":[{"classId":0,"label":"screw","minConfidence":0.6,"minAreaPx":100,"maxAreaPx":5000,"minCount":4,"maxCount":4}]}</c>，
/// 也接受顶层直接是数组。classId 与 label 至少给出一个；label 需与 labels 列表一致后解析为 classId。
/// </summary>
internal sealed class DetectionRules
{
    private readonly Dictionary<int, DetectionClassRule> _byClass;

    private DetectionRules(Dictionary<int, DetectionClassRule> byClass) => _byClass = byClass;

    public static DetectionRules Empty { get; } = new([]);

    public IEnumerable<DetectionClassRule> Rules => _byClass.Values;

    /// <summary>解析规则；<paramref name="labels"/> 为空时只允许按 classId 指定。</summary>
    public static DetectionRules Parse(string? json, string[] labels)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules is not valid JSON: {ex.Message}");
        }
        using (document)
        {
            var root = document.RootElement;
            JsonElement rulesElement;
            if (root.ValueKind == JsonValueKind.Array) rulesElement = root;
            else if (root.ValueKind == JsonValueKind.Object && TryGet(root, "rules", out var rulesProperty) && rulesProperty.ValueKind == JsonValueKind.Array)
                rulesElement = rulesProperty;
            else
                throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, "Detection classRules must be a JSON array or an object with a 'rules' array.");

            var byClass = new Dictionary<int, DetectionClassRule>();
            var index = 0;
            foreach (var item in rulesElement.EnumerateArray())
            {
                var rule = ParseRule(item, labels, index++);
                if (!byClass.TryAdd(rule.ClassId, rule))
                    throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules defines classId {rule.ClassId} more than once.");
            }
            return new DetectionRules(byClass);
        }
    }

    private static DetectionClassRule ParseRule(JsonElement item, string[] labels, int index)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}] must be an object.");

        int? classId = null;
        string? label = null;
        if (TryGet(item, "classId", out var classIdElement))
        {
            if (classIdElement.ValueKind != JsonValueKind.Number || !classIdElement.TryGetInt32(out var id) || id < 0)
                throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}].classId must be a non-negative integer.");
            classId = id;
        }
        if (TryGet(item, "label", out var labelElement))
        {
            if (labelElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(labelElement.GetString()))
                throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}].label must be a non-empty string.");
            label = labelElement.GetString()!.Trim();
        }
        if (classId is null && label is null)
            throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}] requires classId or label.");
        if (label is not null)
        {
            if (labels.Length == 0)
                throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}] uses label '{label}' but no labels are configured on the node.");
            var resolved = Array.FindIndex(labels, candidate => candidate.Equals(label, StringComparison.Ordinal));
            if (resolved < 0)
                throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}].label '{label}' is not present in the configured labels.");
            if (classId is not null && classId != resolved)
                throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}] classId {classId} does not match label '{label}' (classId {resolved}).");
            classId = resolved;
        }
        if (labels.Length > 0 && classId >= labels.Length)
            throw DetectionReasons.Error(DetectionReasons.LabelCountMismatch, $"Detection classRules[{index}].classId {classId} is outside the configured labels list ({labels.Length} labels).");

        double? minConfidence = null;
        if (TryGet(item, "minConfidence", out var confidenceElement))
        {
            if (confidenceElement.ValueKind != JsonValueKind.Number) throw InvalidField(index, "minConfidence");
            var value = confidenceElement.GetDouble();
            if (!double.IsFinite(value) || value < 0 || value > 1)
                throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}].minConfidence must be within [0,1].");
            minConfidence = value;
        }
        var minArea = ReadNonNegativeNumber(item, "minAreaPx", index);
        var maxArea = ReadNonNegativeNumber(item, "maxAreaPx", index);
        if (maxArea > 0 && minArea > maxArea)
            throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}] has minAreaPx ({minArea}) greater than maxAreaPx ({maxArea}).");
        var minCount = ReadNonNegativeInt(item, "minCount", index);
        var maxCount = ReadNonNegativeInt(item, "maxCount", index);
        if (maxCount > 0 && minCount > maxCount)
            throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}] has minCount ({minCount}) greater than maxCount ({maxCount}).");

        return new DetectionClassRule(classId!.Value, label, minConfidence, minArea, maxArea, minCount, maxCount);
    }

    private static double ReadNonNegativeNumber(JsonElement item, string name, int index)
    {
        if (!TryGet(item, name, out var element) || element.ValueKind == JsonValueKind.Null) return 0;
        if (element.ValueKind != JsonValueKind.Number) throw InvalidField(index, name);
        var value = element.GetDouble();
        if (!double.IsFinite(value) || value < 0)
            throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}].{name} must be a finite non-negative number.");
        return value;
    }

    private static int ReadNonNegativeInt(JsonElement item, string name, int index)
    {
        if (!TryGet(item, name, out var element) || element.ValueKind == JsonValueKind.Null) return 0;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value) || value < 0)
            throw DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}].{name} must be a non-negative integer.");
        return value;
    }

    private static InvalidOperationException InvalidField(int index, string name) =>
        DetectionReasons.Error(DetectionReasons.InvalidClassRules, $"Detection classRules[{index}].{name} has an invalid value type.");

    private static bool TryGet(JsonElement item, string name, out JsonElement value)
    {
        foreach (var property in item.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    /// <summary>某类别生效的置信度门限：类别规则覆盖优先，否则用全局阈值。</summary>
    public double ConfidenceThreshold(int classId, double globalThreshold) =>
        _byClass.TryGetValue(classId, out var rule) && rule.MinConfidence is { } value ? value : globalThreshold;

    /// <summary>候选在进入 NMS 前是否通过全局与类别面积过滤（0 表示不限制）。</summary>
    public bool AcceptsArea(int classId, double area, double globalMinArea, double globalMaxArea)
    {
        if (globalMinArea > 0 && area < globalMinArea) return false;
        if (globalMaxArea > 0 && area > globalMaxArea) return false;
        if (!_byClass.TryGetValue(classId, out var rule)) return true;
        if (rule.MinAreaPx > 0 && area < rule.MinAreaPx) return false;
        if (rule.MaxAreaPx > 0 && area > rule.MaxAreaPx) return false;
        return true;
    }

    /// <summary>
    /// 对最终保留结果执行数量与间距门限。返回 found 及首个失败原因码（全部通过为 ok）。
    /// 明细写入 <paramref name="failures"/> 供 diagnostics 输出。
    /// </summary>
    public (bool Found, string Reason, List<object> Failures) Evaluate(
        IReadOnlyList<DetectionBox> kept, int minDetectionCount, double minSpacingPx)
    {
        var failures = new List<object>();
        var counts = CountByClass(kept);
        var reason = DetectionReasons.Ok;

        if (minDetectionCount > 0 && kept.Count < minDetectionCount)
        {
            reason = DetectionReasons.BelowMinCount;
            failures.Add(new { gate = DetectionReasons.BelowMinCount, expected = (double)minDetectionCount, actual = (double)kept.Count });
        }
        foreach (var rule in _byClass.Values.OrderBy(x => x.ClassId))
        {
            counts.TryGetValue(rule.ClassId, out var count);
            if (rule.MinCount > 0 && count < rule.MinCount)
            {
                if (reason == DetectionReasons.Ok) reason = DetectionReasons.ClassCountBelowMin;
                failures.Add(new { gate = DetectionReasons.ClassCountBelowMin, classId = rule.ClassId, expected = (double)rule.MinCount, actual = (double)count });
            }
            if (rule.MaxCount > 0 && count > rule.MaxCount)
            {
                if (reason == DetectionReasons.Ok) reason = DetectionReasons.ClassCountAboveMax;
                failures.Add(new { gate = DetectionReasons.ClassCountAboveMax, classId = rule.ClassId, expected = (double)rule.MaxCount, actual = (double)count });
            }
        }
        if (minSpacingPx > 0)
        {
            var minimum = minSpacingPx * minSpacingPx;
            for (var i = 0; i < kept.Count; i++)
            for (var j = i + 1; j < kept.Count; j++)
            {
                var dx = kept[i].CenterX - kept[j].CenterX;
                var dy = kept[i].CenterY - kept[j].CenterY;
                if (dx * dx + dy * dy >= minimum) continue;
                if (reason == DetectionReasons.Ok) reason = DetectionReasons.SpacingViolation;
                failures.Add(new { gate = DetectionReasons.SpacingViolation, first = i, second = j, minSpacingPx, distancePx = Math.Sqrt(dx * dx + dy * dy) });
                goto SpacingDone;
            }
            SpacingDone:;
        }

        var found = kept.Count > 0 && reason == DetectionReasons.Ok;
        if (kept.Count == 0) reason = DetectionReasons.NoDetections;
        return (found, reason, failures);
    }

    public static SortedDictionary<int, int> CountByClass(IReadOnlyList<DetectionBox> boxes)
    {
        var counts = new SortedDictionary<int, int>();
        foreach (var box in boxes) counts[box.ClassId] = counts.TryGetValue(box.ClassId, out var count) ? count + 1 : 1;
        return counts;
    }
}
