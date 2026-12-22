using System.Globalization;

namespace VisionStudio.Optimization;

/// <summary>
/// 确定性参数搜索计划生成器。
///
/// 为什么不交给大模型：候选空间、步进和排序必须可复现、可审计；
/// 大模型只适合理解“优先降低漏检”这类目标并解释结果，不能生成不可复现的数值。
/// </summary>
public static class ParameterSearchPlanner
{
    public const int DefaultMaxCandidates = 48;
    private const int MaxParameters = 8;
    private const int MaxDimensionValues = 64;

    public static OptimizationPlan CreatePlan(
        string nodeId,
        OptimizationObjective objective,
        IReadOnlyList<ParameterRange> parameters,
        int maxCandidates = DefaultMaxCandidates)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            throw new ArgumentException("NodeId is required.", nameof(nodeId));
        ArgumentNullException.ThrowIfNull(parameters);
        if (parameters.Count is < 1 or > MaxParameters)
            throw new ArgumentException($"参数数量必须在 1..{MaxParameters} 之间。", nameof(parameters));
        if (maxCandidates is < 2 or > 256)
            throw new ArgumentException("maxCandidates 必须在 2..256 之间。", nameof(maxCandidates));

        var dimensions = new List<double[]>(parameters.Count);
        foreach (var parameter in parameters)
        {
            if (string.IsNullOrWhiteSpace(parameter.Parameter))
                throw new ArgumentException("参数名不能为空。", nameof(parameters));
            if (!double.IsFinite(parameter.Min) || !double.IsFinite(parameter.Max)
                || !double.IsFinite(parameter.Step) || !double.IsFinite(parameter.Current))
            {
                throw new ArgumentException($"参数 '{parameter.Parameter}' 的范围/步进必须是有限数值。", nameof(parameters));
            }
            if (parameter.Step <= 0 || parameter.Min > parameter.Max)
                throw new ArgumentException($"参数 '{parameter.Parameter}' 的 Step 必须 > 0 且 Min <= Max。", nameof(parameters));
            var values = Enumerate(parameter.Min, parameter.Max, parameter.Step);
            if (values.Count == 0) values.Add(parameter.Min);
            dimensions.Add([.. values.Take(MaxDimensionValues)]);
        }

        var candidates = BuildCandidates(dimensions, parameters, maxCandidates);
        return new OptimizationPlan(
            PlanId: $"opt-{Guid.NewGuid():N}"[..16],
            NodeId: nodeId,
            Objective: objective,
            Parameters: parameters,
            Candidates: candidates,
            MaxCandidates: maxCandidates,
            Strategy: "DeterministicStratifiedGrid",
            Rationale: ObjectiveRationale(objective));
    }

    private static List<OptimizationCandidate> BuildCandidates(
        IReadOnlyList<double[]> dimensions,
        IReadOnlyList<ParameterRange> parameters,
        int maxCandidates)
    {
        long total = 1;
        foreach (var dimension in dimensions)
        {
            total *= dimension.Length;
            if (total > 10_000_000) break;
        }

        var selected = new List<double[]>(maxCandidates);
        if (total <= maxCandidates)
        {
            var current = new double[dimensions.Count];
            void Walk(int depth)
            {
                if (depth == dimensions.Count)
                {
                    selected.Add([.. current]);
                    return;
                }
                foreach (var value in dimensions[depth])
                {
                    current[depth] = value;
                    Walk(depth + 1);
                }
            }
            Walk(0);
        }
        else
        {
            // 按“扁平索引均分”抽样，保证整个网格被覆盖，而不是只动某一个维度。
            for (var sample = 0; sample < maxCandidates; sample++)
            {
                var flat = (long)Math.Round((double)sample * (total - 1) / (maxCandidates - 1));
                var combination = new double[dimensions.Count];
                for (var dimension = dimensions.Count - 1; dimension >= 0; dimension--)
                {
                    var length = dimensions[dimension].Length;
                    combination[dimension] = dimensions[dimension][(int)(flat % length)];
                    flat /= length;
                }
                selected.Add(combination);
            }
        }

        // 显式把当前参数纳入候选，确保现场基线一定被验证；若基线已在网格中则不替换，
        // 避免“替换最后一个”恰好产生重复候选（当前值在网格上时很常见）。
        var baseline = parameters.Select(parameter => Nearest(parameter, parameter.Current)).ToArray();
        if (!selected.Any(values => ValuesEqual(values, baseline)))
            selected[^1] = baseline;

        return selected.Select((values, index) => new OptimizationCandidate(
            $"c{index + 1:000}",
            parameters.Select((parameter, position) => new KeyValuePair<string, double>(parameter.Parameter, values[position]))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal))).ToList();
    }

    private static List<double> Enumerate(double min, double max, double step)
    {
        var values = new List<double>();
        var count = (int)Math.Floor((max - min) / step + 1e-9);
        for (var index = 0; index <= count && values.Count < MaxDimensionValues; index++)
            values.Add(Math.Round(min + index * step, 6));
        if (values.Count == 0 || values[^1] < max - 1e-9)
        {
            if (values.Count < MaxDimensionValues) values.Add(max);
        }
        return values;
    }

    private static bool ValuesEqual(double[] left, double[] right)
    {
        if (left.Length != right.Length) return false;
        for (var index = 0; index < left.Length; index++)
            if (Math.Abs(left[index] - right[index]) > 1e-9) return false;
        return true;
    }

    private static double Nearest(ParameterRange range, double value)
    {
        var clamped = Math.Clamp(value, range.Min, range.Max);
        var steps = Math.Round((clamped - range.Min) / range.Step);
        return Math.Round(range.Min + steps * range.Step, 6);
    }

    private static string ObjectiveRationale(OptimizationObjective objective) => objective switch
    {
        OptimizationObjective.MinimizeFalseNegatives =>
            "优先降低漏检：漏检率权重最高，误检率次之；适合安全件/功能尺寸。",
        OptimizationObjective.MinimizeFalsePositives =>
            "优先降低误检：误检率权重最高；适合高节拍产线减少停机复核。",
        OptimizationObjective.MaximizeStability =>
            "优先提高稳定性：测量标准差权重最高，并要求足够的有效样本。",
        OptimizationObjective.MinimizeCycleTime =>
            "优先缩短检测时间：节拍权重最高，同时保持漏检/误检不退化。",
        _ => "按确定性权重排序，不依赖模型打分。"
    };

    internal static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}