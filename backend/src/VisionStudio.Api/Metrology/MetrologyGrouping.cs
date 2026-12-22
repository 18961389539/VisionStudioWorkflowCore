using System.Globalization;

namespace VisionStudio.Api.Metrology;

/// <summary>
/// 周期/子组分组与排序规则（稳定性分析 8.1）。
/// <para>排序优先级：</para>
/// <list type="number">
/// <item>实际采集时间 <see cref="MetrologySample.MeasuredAt"/>：所有分组都至少有一条带时间戳的样本时，按各组最早采集时间升序；</item>
/// <item>数值型周期编号：所有分组键都能解析为有限数值时，按数值升序（因此 1,2,…,10,11,12 不会变成 1,10,11,12,2）；</item>
/// <item>显式指定的分组顺序 <see cref="MetrologyStudyRequest.PeriodOrder"/>（仅当分组键非数值时生效）；</item>
/// <item>输入顺序（按样本 Index 首次出现的先后）。</item>
/// </list>
/// </summary>
public static class MetrologyGrouping
{
    public const string BasisMeasuredAt = "measuredAt";
    public const string BasisNumeric = "numeric";
    public const string BasisExplicit = "explicit";
    public const string BasisInput = "input";

    /// <summary>一条周期子组：键、按 Index 顺序的样本、最早采集时间与首次出现序号。</summary>
    public sealed record PeriodGroup(
        string Key,
        IReadOnlyList<MetrologySample> Samples,
        DateTimeOffset? EarliestMeasuredAt,
        int FirstIndex);

    /// <summary>样本所属周期键：优先 Load，其次 Trial（数值字符串），最后按 Index 每 10 条一个桶。</summary>
    public static string PeriodKey(MetrologySample sample)
        => !string.IsNullOrWhiteSpace(sample.Load)
            ? sample.Load.Trim()
            : sample.Trial is { } trial
                ? trial.ToString(CultureInfo.InvariantCulture)
                : $"bucket-{sample.Index / 10}";

    public static IReadOnlyList<PeriodGroup> OrderStabilityGroups(
        IReadOnlyList<MetrologySample> samples, IReadOnlyList<string>? explicitOrder, out string basis)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var groups = samples
            .GroupBy(PeriodKey, StringComparer.Ordinal)
            .Select(group =>
            {
                var timed = group
                    .Where(sample => sample.MeasuredAt is not null)
                    .Select(sample => sample.MeasuredAt!.Value)
                    .ToArray();
                return new PeriodGroup(
                    group.Key,
                    group.OrderBy(sample => sample.Index).ToArray(),
                    timed.Length == 0 ? null : timed.Min(),
                    group.Min(sample => sample.Index));
            })
            .ToList();

        if (groups.Count == 0)
        {
            basis = BasisInput;
            return [];
        }

        // 1) 实际采集时间：要求每个分组至少有一条带时间戳的样本，且时间戳确实能把分组排出先后。
        if (groups.All(group => group.EarliestMeasuredAt is not null))
        {
            basis = BasisMeasuredAt;
            return groups
                .OrderBy(group => group.EarliestMeasuredAt!.Value)
                .ThenBy(group => group.FirstIndex)
                .ToArray();
        }

        // 2) 数值型周期编号：全部键均为有限数值时按数值升序（"1" < "2" < ... < "10"）。
        var numericKeys = groups.ToDictionary(
            group => group.Key,
            group => double.TryParse(group.Key, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
                ? value
                : (double?)null,
            StringComparer.Ordinal);
        if (numericKeys.Values.All(value => value is not null))
        {
            basis = BasisNumeric;
            return groups
                .OrderBy(group => numericKeys[group.Key]!.Value)
                .ThenBy(group => group.Key, StringComparer.Ordinal)
                .ThenBy(group => group.FirstIndex)
                .ToArray();
        }

        // 3) 显式指定的分组顺序（未列出的键排在已列出的键之后，保留输入顺序）。
        if (explicitOrder is { Count: > 0 })
        {
            var orderIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < explicitOrder.Count; i++)
            {
                var key = explicitOrder[i]?.Trim();
                if (!string.IsNullOrEmpty(key) && !orderIndex.ContainsKey(key)) orderIndex[key] = i;
            }
            if (orderIndex.Count > 0)
            {
                basis = BasisExplicit;
                return groups
                    .OrderBy(group => orderIndex.TryGetValue(group.Key, out var index) ? index : int.MaxValue)
                    .ThenBy(group => group.FirstIndex)
                    .ToArray();
            }
        }

        // 4) 输入顺序（样本 Index 首次出现的顺序）。
        basis = BasisInput;
        return groups.OrderBy(group => group.FirstIndex).ToArray();
    }

    /// <summary>装夹分组：按 Load 分组（缺失时依次回退 Trial、Index），保持输入首次出现顺序。</summary>
    public static IReadOnlyList<(string Key, IReadOnlyList<MetrologySample> Samples)> LoadGroups(IReadOnlyList<MetrologySample> samples)
        => samples
            .GroupBy(sample => sample.Load is not null && !string.IsNullOrWhiteSpace(sample.Load)
                ? sample.Load.Trim()
                : $"load-{sample.Trial?.ToString(CultureInfo.InvariantCulture) ?? sample.Index.ToString(CultureInfo.InvariantCulture)}")
            .OrderBy(group => group.Min(sample => sample.Index))
            .Select(group => (group.Key, (IReadOnlyList<MetrologySample>)group.OrderBy(sample => sample.Index).ToArray()))
            .ToArray();

    /// <summary>排序依据的中文说明，写入统计详情与报告。</summary>
    public static string DescribeBasis(string basis) => basis switch
    {
        BasisMeasuredAt => "实际采集时间（各组最早 MeasuredAt）",
        BasisNumeric => "数值型周期编号",
        BasisExplicit => "显式指定的分组顺序（PeriodOrder）",
        _ => "输入顺序（样本首次出现顺序）"
    };
}
