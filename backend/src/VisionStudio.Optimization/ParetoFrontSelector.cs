namespace VisionStudio.Optimization;

/// <summary>Pareto 前沿的二维/多维目标点（全部为越小越好）。</summary>
public sealed record ParetoPoint(
    string CandidateId,
    double FalseNegativeRate,
    double FalsePositiveRate,
    double CycleTimeMs,
    double MeasurementStdDevPx)
{
    public static ParetoPoint FromTrial(string candidateId, OptimizationTrial trial)
    {
        ArgumentNullException.ThrowIfNull(trial);
        var positive = (long)trial.TruePositives + trial.FalseNegatives;
        var negative = (long)trial.TrueNegatives + trial.FalsePositives;
        var falseNegativeRate = positive > 0 ? (double)trial.FalseNegatives / positive : double.PositiveInfinity;
        var falsePositiveRate = negative > 0 ? (double)trial.FalsePositives / negative : double.PositiveInfinity;
        var cycle = trial.P99CycleTimeMs ?? trial.CycleTimeMs ?? double.PositiveInfinity;
        var std = trial.MeasurementStdDevPx ?? double.PositiveInfinity;
        return new ParetoPoint(candidateId, falseNegativeRate, falsePositiveRate, cycle, std);
    }
}

/// <summary>
/// 多目标 Pareto 前沿选择器：漏检率、误检率、执行时间、测量标准差全部越小越好。
/// 只返回互不支配的候选；供优化报告展示“没有单一最优”的候选集合，避免被加权评分掩盖取舍关系。
/// </summary>
public static class ParetoFrontSelector
{
    public static IReadOnlyList<string> Select(IEnumerable<ParetoPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        var materialized = points
            .GroupBy(point => point.CandidateId, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        if (materialized.Length == 0) return [];

        var front = new List<ParetoPoint>();
        foreach (var candidate in materialized)
        {
            var dominated = materialized.Any(other =>
                !ReferenceEquals(other, candidate)
                && !string.Equals(other.CandidateId, candidate.CandidateId, StringComparison.Ordinal)
                && Dominates(other, candidate));
            if (!dominated) front.Add(candidate);
        }

        return front
            .OrderBy(point => point.FalseNegativeRate)
            .ThenBy(point => point.FalsePositiveRate)
            .ThenBy(point => point.CycleTimeMs)
            .ThenBy(point => point.MeasurementStdDevPx)
            .ThenBy(point => point.CandidateId, StringComparer.Ordinal)
            .Select(point => point.CandidateId)
            .ToArray();
    }

    /// <summary>A 在所有目标上不劣于 B，且至少一个目标严格更优（含 NaN 视为不可比较，不支配）。</summary>
    public static bool Dominates(ParetoPoint left, ParetoPoint right)
    {
        if (HasNaN(left) || HasNaN(right)) return false;
        var notWorse = left.FalseNegativeRate <= right.FalseNegativeRate
            && left.FalsePositiveRate <= right.FalsePositiveRate
            && left.CycleTimeMs <= right.CycleTimeMs
            && left.MeasurementStdDevPx <= right.MeasurementStdDevPx;
        if (!notWorse) return false;
        return left.FalseNegativeRate < right.FalseNegativeRate
            || left.FalsePositiveRate < right.FalsePositiveRate
            || left.CycleTimeMs < right.CycleTimeMs
            || left.MeasurementStdDevPx < right.MeasurementStdDevPx;
    }

    private static bool HasNaN(ParetoPoint point)
        => double.IsNaN(point.FalseNegativeRate) || double.IsNaN(point.FalsePositiveRate)
            || double.IsNaN(point.CycleTimeMs) || double.IsNaN(point.MeasurementStdDevPx);
}
