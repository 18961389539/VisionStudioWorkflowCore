namespace VisionStudio.Engine.Validation;

/// <summary>一张已标注图片的检测结果：GroundTruthNg=true 表示真值 NG(不良)，Score 越高越像不良。</summary>
public sealed record LabeledPrediction(string ImageId, bool GroundTruthNg, double Score, double? DurationMs = null);

/// <summary>混淆矩阵与派生指标。MissRate=漏检率(FN/实际NG)，FalseAlarmRate=误检率(FP/实际OK)。</summary>
public sealed record ValidationMetrics(
    int Total, int TruePositive, int FalsePositive, int TrueNegative, int FalseNegative,
    double Accuracy, double MissRate, double FalseAlarmRate,
    double Precision, double Recall, double F1,
    double AvgDurationMs, double TotalDurationMs);

public sealed record ImageError(string ImageId, string ErrorType, bool GroundTruthNg, double Score);

public sealed record ThresholdSuggestion(double Threshold, ValidationMetrics Metrics, double YoudenJ);

public sealed record ParameterSensitivity(string ParameterSet, ValidationMetrics Metrics, double AccuracyDelta);

public sealed record RecipeComparison(ValidationMetrics Before, ValidationMetrics After, int Improved, int Regressed, int Unchanged);

public sealed record ValidationReport(
    string Title,
    ValidationMetrics Metrics,
    double DecisionThreshold,
    IReadOnlyList<ImageError> Errors,
    ThresholdSuggestion? BestThreshold,
    IReadOnlyList<ParameterSensitivity> Sensitivity,
    RecipeComparison? Comparison);

/// <summary>
/// 检测效果验证中心的核心评估器（纯统计、无 IO/无设备依赖）：
/// 输入“已标注 OK/NG 的图片检测结果”，自动产出准确率/漏检率/误检率/节拍/错误清单/
/// 最佳阈值建议/参数敏感性/新旧配方对比，并可生成验收报告。
/// </summary>
public static class DetectionValidationAnalyzer
{
    public static ValidationMetrics Evaluate(IReadOnlyList<LabeledPrediction> items, double threshold)
    {
        ArgumentNullException.ThrowIfNull(items);
        return BuildMetrics(items, threshold);
    }

    public static IReadOnlyList<ImageError> Errors(IReadOnlyList<LabeledPrediction> items, double threshold)
    {
        ArgumentNullException.ThrowIfNull(items);
        return BuildErrors(items, threshold);
    }

    /// <summary>基于“最大化 Youden J”的阈值扫描，给出最佳判定阈值建议。</summary>
    public static ThresholdSuggestion? SuggestThreshold(IReadOnlyList<LabeledPrediction> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0) return null;

        var scores = items.Select(item => item.Score).Where(double.IsFinite).Distinct().OrderBy(value => value).ToArray();
        if (scores.Length == 0) return null;
        var candidates = new SortedSet<double>();
        foreach (var score in scores) candidates.Add(score);
        for (var i = 0; i + 1 < scores.Length; i++) candidates.Add((scores[i] + scores[i + 1]) / 2);
        candidates.Add(scores[^1] + 1);

        ThresholdSuggestion? best = null;
        foreach (var candidate in candidates)
        {
            var metrics = BuildMetrics(items, candidate);
            var youden = Specificity(metrics) + metrics.Recall - 1;
            if (best is null
                || youden > best.YoudenJ + 1e-12
                || (Math.Abs(youden - best.YoudenJ) <= 1e-12 && metrics.Accuracy > best.Metrics.Accuracy))
            {
                best = new ThresholdSuggestion(Round(candidate), metrics, Round(youden));
            }
        }
        return best;
    }

    /// <summary>参数敏感性：同一批图片在多组参数下的准确率，及相对基线的变化。</summary>
    public static IReadOnlyList<ParameterSensitivity> Sensitivity(
        IReadOnlyList<(string ParameterSet, IReadOnlyList<LabeledPrediction> Items)> runs,
        double threshold,
        string baselineParameterSet)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var baseline = runs.FirstOrDefault(run => run.ParameterSet == baselineParameterSet).Items;
        var baselineAccuracy = baseline is null ? 0 : BuildMetrics(baseline, threshold).Accuracy;
        return runs.Select(run =>
        {
            var metrics = BuildMetrics(run.Items, threshold);
            return new ParameterSensitivity(run.ParameterSet, metrics, Round(metrics.Accuracy - baselineAccuracy));
        }).ToArray();
    }

    /// <summary>新旧配方效果对比：指标差 + 逐图改善/回退计数。</summary>
    public static RecipeComparison CompareRecipes(
        IReadOnlyList<LabeledPrediction> before, IReadOnlyList<LabeledPrediction> after, double threshold)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var afterById = after.ToDictionary(item => item.ImageId, item => item, StringComparer.Ordinal);
        int improved = 0, regressed = 0, unchanged = 0;
        foreach (var beforeItem in before)
        {
            if (!afterById.TryGetValue(beforeItem.ImageId, out var afterItem)) continue;
            var beforeCorrect = (beforeItem.Score >= threshold) == beforeItem.GroundTruthNg;
            var afterCorrect = (afterItem.Score >= threshold) == afterItem.GroundTruthNg;
            if (beforeCorrect == afterCorrect) unchanged++;
            else if (afterCorrect) improved++;
            else regressed++;
        }
        return new RecipeComparison(BuildMetrics(before, threshold), BuildMetrics(after, threshold), improved, regressed, unchanged);
    }

    public static string RenderReport(ValidationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new System.Text.StringBuilder();
        var m = report.Metrics;
        sb.Append("# ").AppendLine(report.Title);
        sb.AppendFormat("- 图片总数: {0}  (OK={1}, NG={2})\n", m.Total, m.TrueNegative + m.FalsePositive, m.TruePositive + m.FalseNegative);
        sb.AppendFormat("- 准确率: {0:P2}\n", m.Accuracy);
        sb.AppendFormat("- 漏检率: {0:P2}  (漏检 {1} / 实际 NG {2})\n", m.MissRate, m.FalseNegative, m.TruePositive + m.FalseNegative);
        sb.AppendFormat("- 误检率: {0:P2}  (误检 {1} / 实际 OK {2})\n", m.FalseAlarmRate, m.FalsePositive, m.TrueNegative + m.FalsePositive);
        sb.AppendFormat("- 精确率: {0:P2}  召回率: {1:P2}  F1: {2:P2}\n", m.Precision, m.Recall, m.F1);
        sb.AppendFormat("- 平均节拍: {0:F2} ms  总耗时: {1:F2} ms\n", m.AvgDurationMs, m.TotalDurationMs);
        if (report.BestThreshold is { } best)
            sb.AppendFormat("- 建议阈值: {0:0.####} (Youden J={1:0.####}, 准确率 {2:P2})\n", best.Threshold, best.YoudenJ, best.Metrics.Accuracy);
        sb.AppendFormat("- 错误图片数: {0}\n", report.Errors.Count);
        foreach (var error in report.Errors.Take(50))
            sb.AppendFormat("  - {0}: {1} (score={2:0.####})\n", error.ImageId, error.ErrorType, error.Score);
        if (report.Comparison is { } comparison)
            sb.AppendFormat("- 配方对比: 准确率 {0:P2} → {1:P2}，改善 {2} 张，回退 {3} 张\n",
                comparison.Before.Accuracy, comparison.After.Accuracy, comparison.Improved, comparison.Regressed);
        return sb.ToString();
    }

    private static ValidationMetrics BuildMetrics(IReadOnlyList<LabeledPrediction> items, double threshold)
    {
        int tp = 0, fp = 0, tn = 0, fn = 0;
        double totalMs = 0;
        var timed = 0;
        foreach (var item in items)
        {
            var predictedNg = item.Score >= threshold;
            if (item.GroundTruthNg) { if (predictedNg) tp++; else fn++; }
            else { if (predictedNg) fp++; else tn++; }
            if (item.DurationMs is { } duration && double.IsFinite(duration)) { totalMs += duration; timed++; }
        }
        var total = tp + fp + tn + fn;
        var accuracy = total == 0 ? 0 : (double)(tp + tn) / total;
        var missRate = tp + fn == 0 ? 0 : (double)fn / (tp + fn);
        var falseAlarm = fp + tn == 0 ? 0 : (double)fp / (fp + tn);
        var precision = tp + fp == 0 ? 0 : (double)tp / (tp + fp);
        var recall = tp + fn == 0 ? 0 : (double)tp / (tp + fn);
        var f1 = precision + recall <= 0 ? 0 : 2 * precision * recall / (precision + recall);
        return new ValidationMetrics(total, tp, fp, tn, fn, Round(accuracy), Round(missRate), Round(falseAlarm),
            Round(precision), Round(recall), Round(f1), Round(timed == 0 ? 0 : totalMs / timed), Round(totalMs));
    }

    private static IReadOnlyList<ImageError> BuildErrors(IReadOnlyList<LabeledPrediction> items, double threshold)
    {
        var errors = new List<ImageError>();
        foreach (var item in items)
        {
            var predictedNg = item.Score >= threshold;
            if (item.GroundTruthNg && !predictedNg)
                errors.Add(new ImageError(item.ImageId, "false-negative", true, Round(item.Score)));
            else if (!item.GroundTruthNg && predictedNg)
                errors.Add(new ImageError(item.ImageId, "false-positive", false, Round(item.Score)));
        }
        return errors;
    }

    private static double Specificity(ValidationMetrics metrics)
        => metrics.FalsePositive + metrics.TrueNegative == 0 ? 0 : (double)metrics.TrueNegative / (metrics.FalsePositive + metrics.TrueNegative);

    private static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 6) : value;
}