namespace VisionStudio.Optimization;

/// <summary>
/// 候选结果排名器：输入数据集验证/离线回放得到的事实，输出可解释的排序。
/// 缺失证据的候选排在最后，而不是按“0 错误”误判为最优。
/// </summary>
public static class ParameterRanker
{
    public static OptimizationRanking Rank(OptimizationPlan plan, IReadOnlyList<OptimizationTrial> trials)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(trials);
        var trialByCandidate = trials
            .GroupBy(trial => trial.CandidateId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var maxStd = Math.Max(1e-9, trials.Where(trial => trial.MeasurementStdDevPx is > 0)
            .Select(trial => trial.MeasurementStdDevPx!.Value).DefaultIfEmpty(0).Max());
        var maxCycle = Math.Max(1e-9, trials.Where(trial => trial.CycleTimeMs is > 0)
            .Select(trial => trial.CycleTimeMs!.Value).DefaultIfEmpty(0).Max());

        var entries = new List<OptimizationRankEntry>(plan.Candidates.Count);
        foreach (var candidate in plan.Candidates)
        {
            if (!trialByCandidate.TryGetValue(candidate.CandidateId, out var trial))
            {
                entries.Add(new OptimizationRankEntry(
                    Rank: 0,
                    candidate.CandidateId,
                    candidate.Values,
                    Score: 1_000_000,
                    Metrics: ["no-evidence"],
                    Rationale: "未提供该候选的验证结果，不能参与优劣判断。"));
                continue;
            }

            var falseNegativeRate = Rate(trial.FalseNegatives, trial.TruePositives);
            var falsePositiveRate = Rate(trial.FalsePositives, trial.TrueNegatives);
            var stability = trial.MeasurementStdDevPx is > 0 ? trial.MeasurementStdDevPx.Value / maxStd : 1;
            var cycle = trial.CycleTimeMs is > 0 ? trial.CycleTimeMs.Value / maxCycle : 1;
            var missing = (trial.MeasurementStdDevPx is null ? 0.15 : 0) + (trial.CycleTimeMs is null ? 0.05 : 0);
            var score = Score(plan.Objective, falseNegativeRate, falsePositiveRate, stability, cycle) + missing;
            var metrics = new List<string>
            {
                $"漏检={trial.FalseNegatives}",
                $"误检={trial.FalsePositives}",
                $"漏检率={Percent(falseNegativeRate)}",
                $"误检率={Percent(falsePositiveRate)}"
            };
            if (trial.MeasurementStdDevPx is { } std) metrics.Add($"测量标准差={std:0.###}px");
            if (trial.CycleTimeMs is { } time) metrics.Add($"节拍={time:0.#}ms");
            if (trial.MeasurementStdDevPx is null) metrics.Add("缺少稳定性证据");
            if (trial.CycleTimeMs is null) metrics.Add("缺少节拍证据");
            entries.Add(new OptimizationRankEntry(
                Rank: 0,
                candidate.CandidateId,
                candidate.Values,
                Math.Round(score, 6),
                metrics,
                Rationale(plan.Objective)));
        }

        var ordered = entries
            .OrderBy(entry => entry.Score)
            .ThenBy(entry => entry.CandidateId, StringComparer.Ordinal)
            .Select((entry, index) => entry with { Rank = index + 1 })
            .ToArray();
        return new OptimizationRanking(
            plan.PlanId,
            plan.Objective,
            ordered,
            "排序基于确定性评分，只用于决定下一轮数据集验证顺序；不会自动发布配方或修改生产参数。");
    }

    private static double Score(
        OptimizationObjective objective,
        double falseNegativeRate,
        double falsePositiveRate,
        double stability,
        double cycle) => objective switch
    {
        OptimizationObjective.MinimizeFalseNegatives =>
            falseNegativeRate * 1.0 + falsePositiveRate * 0.4 + stability * 0.15 + cycle * 0.05,
        OptimizationObjective.MinimizeFalsePositives =>
            falseNegativeRate * 0.4 + falsePositiveRate * 1.0 + stability * 0.15 + cycle * 0.05,
        OptimizationObjective.MaximizeStability =>
            falseNegativeRate * 0.3 + falsePositiveRate * 0.2 + stability * 1.0 + cycle * 0.1,
        OptimizationObjective.MinimizeCycleTime =>
            falseNegativeRate * 0.3 + falsePositiveRate * 0.2 + stability * 0.1 + cycle * 1.0,
        _ => falseNegativeRate + falsePositiveRate + stability + cycle
    };

    private static double Rate(int errors, int correct)
    {
        var total = errors + correct;
        return total <= 0 ? 0 : (double)errors / total;
    }

    private static string Percent(double ratio) => $"{ratio * 100:0.##}%";

    private static string Rationale(OptimizationObjective objective) => objective switch
    {
        OptimizationObjective.MinimizeFalseNegatives => "漏检优先评分：漏检率权重 1.0，误检率 0.4。",
        OptimizationObjective.MinimizeFalsePositives => "误检优先评分：误检率权重 1.0，漏检率 0.4。",
        OptimizationObjective.MaximizeStability => "稳定性优先评分：测量标准差权重 1.0。",
        OptimizationObjective.MinimizeCycleTime => "节拍优先评分：检测耗时权重 1.0。",
        _ => "确定性加权评分。"
    };
}