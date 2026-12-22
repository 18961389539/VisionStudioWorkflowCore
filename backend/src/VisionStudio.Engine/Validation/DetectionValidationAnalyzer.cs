namespace VisionStudio.Engine.Validation;

/// <summary>
/// 一张已标注图片的检测结果：GroundTruthNg=true 表示真值 NG(不良)，Score 越高越像不良。
/// DefectType/ProductModel/Split 为可选维度，用于按缺陷类型/产品型号/数据集划分（训练/调参/验证）分组统计。
/// </summary>
public sealed record LabeledPrediction(
    string ImageId,
    bool GroundTruthNg,
    double Score,
    double? DurationMs = null,
    string? DefectType = null,
    string? ProductModel = null,
    string? Split = null);

/// <summary>
/// 混淆矩阵与派生指标。MissRate=漏检率(FN/实际NG)，FalseAlarmRate=误检率(FP/实际OK)。
/// <para>
/// 关键防误读：<see cref="MissRateDefined"/>/<see cref="FalseAlarmRateDefined"/> 为 false 时表示样本中没有 NG/OK，
/// 对应比率不可估计（不是 0！），前端应显示 N/A 而不是 0。<see cref="Invalid"/> 统计被排除的非有限(NaN/Inf)分数样本，
/// 它们不参与预测良品/不良的判定，避免 NaN 被当作良品。
/// </para>
/// </summary>
public sealed record ValidationMetrics(
    int Total, int TruePositive, int FalsePositive, int TrueNegative, int FalseNegative,
    double Accuracy, double MissRate, double FalseAlarmRate,
    double Precision, double Recall, double F1,
    double AvgDurationMs, double TotalDurationMs,
    int Invalid = 0,
    bool MissRateDefined = true,
    bool FalseAlarmRateDefined = true);

public sealed record ImageError(string ImageId, string ErrorType, bool GroundTruthNg, double Score);

public sealed record ThresholdSuggestion(double Threshold, ValidationMetrics Metrics, double YoudenJ);

public sealed record ParameterSensitivity(string ParameterSet, ValidationMetrics Metrics, double AccuracyDelta);

public sealed record RecipeComparison(ValidationMetrics Before, ValidationMetrics After, int Improved, int Regressed, int Unchanged);

public sealed record RocPoint(double Threshold, double FalsePositiveRate, double TruePositiveRate);

public sealed record PrPoint(double Threshold, double Recall, double Precision);

/// <summary>阈值推荐目标。</summary>
public enum ThresholdObjective
{
    /// <summary>最大化 Youden J（灵敏度+特异度-1），平衡漏检与误检（默认）。</summary>
    MaxYouden,
    /// <summary>优先降低漏检率。</summary>
    MinMissRate,
    /// <summary>优先降低误检率。</summary>
    MinFalseAlarm,
    /// <summary>在漏检率约束下（maxMissRate）最小化误检率；无可行阈值时退化为优先降低漏检。</summary>
    ConstrainedMissRate
}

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
/// 最佳阈值建议/参数敏感性/新旧配方对比/混淆矩阵/ROC/PR，并可生成客户验收报告。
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

    /// <summary>默认阈值建议：最大化 Youden J。</summary>
    public static ThresholdSuggestion? SuggestThreshold(IReadOnlyList<LabeledPrediction> items)
        => SuggestThreshold(items, ThresholdObjective.MaxYouden, null);

    /// <summary>
    /// 阈值自动搜索：O(n log n)（按分数排序 + 二分计数，避免对每个候选重新遍历全部样本）。
    /// 指标与返回的阈值使用**同一（舍入后）阈值**计算，保证二者完全一致。
    /// </summary>
    public static ThresholdSuggestion? SuggestThreshold(
        IReadOnlyList<LabeledPrediction> items, ThresholdObjective objective, double? maxMissRate = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var valid = items.Where(item => double.IsFinite(item.Score)).ToArray();
        if (valid.Length == 0) return null;

        var ngScores = valid.Where(item => item.GroundTruthNg).Select(item => item.Score).OrderBy(value => value).ToArray();
        var okScores = valid.Where(item => !item.GroundTruthNg).Select(item => item.Score).OrderBy(value => value).ToArray();
        var scores = valid.Select(item => item.Score).Distinct().OrderBy(value => value).ToArray();
        var candidates = new SortedSet<double>();
        foreach (var score in scores) candidates.Add(score);
        for (var i = 0; i + 1 < scores.Length; i++) candidates.Add((scores[i] + scores[i + 1]) / 2);
        candidates.Add(scores[^1] + 1);

        var (totalMs, timed) = DurationAggregate(valid);
        var invalid = items.Count - valid.Length;

        ThresholdSuggestion? best = null;
        var bestScore = double.NegativeInfinity;
        foreach (var raw in candidates)
        {
            var threshold = Round(raw); // 先舍入，再用同一阈值计算指标，避免“推荐阈值与指标不一致”。
            var ngBelow = LowerBound(ngScores, threshold);
            var okBelow = LowerBound(okScores, threshold);
            var tp = ngScores.Length - ngBelow;
            var fn = ngBelow;
            var fp = okScores.Length - okBelow;
            var tn = okBelow;
            var metrics = MetricsFromCounts(tp, fp, tn, fn, invalid, totalMs, timed);
            var youden = Round(Specificity(metrics) + metrics.Recall - 1);

            var score = ObjectiveScore(objective, metrics, youden, maxMissRate);
            if (score == double.NegativeInfinity) continue;
            var better = best is null
                || score > bestScore + 1e-12
                || (Math.Abs(score - bestScore) <= 1e-12 && metrics.Accuracy > best.Metrics.Accuracy);
            if (better)
            {
                best = new ThresholdSuggestion(threshold, metrics, youden);
                bestScore = score;
            }
        }

        // 漏检约束无可行阈值 → 退化为“优先降低漏检”，避免返回 null 让调用方误以为没有建议。
        if (best is null && objective == ThresholdObjective.ConstrainedMissRate)
            return SuggestThreshold(items, ThresholdObjective.MinMissRate, null);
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
            var beforeCorrect = IsCorrect(beforeItem, threshold);
            var afterCorrect = IsCorrect(afterItem, threshold);
            if (beforeCorrect == afterCorrect) unchanged++;
            else if (afterCorrect) improved++;
            else regressed++;
        }
        return new RecipeComparison(BuildMetrics(before, threshold), BuildMetrics(after, threshold), improved, regressed, unchanged);
    }

    /// <summary>按缺陷类型/产品型号/数据集划分等维度分组统计（key 返回 null 的样本被忽略）。</summary>
    public static IReadOnlyDictionary<string, ValidationMetrics> GroupBy(
        IReadOnlyList<LabeledPrediction> items, Func<LabeledPrediction, string?> key, double threshold)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(key);
        return items
            .GroupBy(item => key(item), StringComparer.Ordinal)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key))
            .ToDictionary(group => group.Key!, group => BuildMetrics(group.ToArray(), threshold), StringComparer.Ordinal);
    }

    /// <summary>ROC 曲线（按 FPR 升序）：每个候选阈值一个点，含 (0,0) 与 (1,1)。</summary>
    public static IReadOnlyList<RocPoint> RocCurve(IReadOnlyList<LabeledPrediction> items)
    {
        var (ngScores, okScores) = SplitScores(items);
        if (ngScores.Length == 0 || okScores.Length == 0) return Array.Empty<RocPoint>();
        var points = CandidateThresholds(ngScores, okScores)
            .Select(threshold =>
            {
                var (tp, fn, fp, tn) = ConfusionAt(ngScores, okScores, threshold);
                return new RocPoint(threshold, Rate(fp, fp + tn), Rate(tp, tp + fn));
            })
            .OrderBy(point => point.FalsePositiveRate)
            .ThenBy(point => point.TruePositiveRate)
            .ToArray();
        return points;
    }

    /// <summary>PR 曲线（按召回率升序）。</summary>
    public static IReadOnlyList<PrPoint> PrCurve(IReadOnlyList<LabeledPrediction> items)
    {
        var (ngScores, okScores) = SplitScores(items);
        if (ngScores.Length == 0 || okScores.Length == 0) return Array.Empty<PrPoint>();
        return CandidateThresholds(ngScores, okScores)
            .Select(threshold =>
            {
                var (tp, fn, fp, _) = ConfusionAt(ngScores, okScores, threshold);
                return new PrPoint(threshold, Rate(tp, tp + fn), Rate(tp, tp + fp));
            })
            .OrderBy(point => point.Recall)
            .ThenByDescending(point => point.Precision)
            .ToArray();
    }

    /// <summary>ROC 曲线下面积（梯形法）；无 NG 或 OK 样本时返回 null（不可估计）。</summary>
    public static double? Auc(IReadOnlyList<LabeledPrediction> items)
    {
        var curve = RocCurve(items);
        if (curve.Count < 2) return null;
        double area = 0;
        for (var i = 0; i + 1 < curve.Count; i++)
        {
            var left = curve[i];
            var right = curve[i + 1];
            area += (right.FalsePositiveRate - left.FalsePositiveRate) * (left.TruePositiveRate + right.TruePositiveRate) / 2;
        }
        return Round(area);
    }

    public static string RenderReport(ValidationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var m = report.Metrics;
        var sb = new System.Text.StringBuilder();
        sb.Append("# ").AppendLine(report.Title);
        AppendMetrics(sb, m);
        if (report.BestThreshold is { } best)
            sb.AppendFormat("- 建议阈值: {0:0.######} (Youden J={1:0.####}, 准确率 {2:P2})\n", best.Threshold, best.YoudenJ, best.Metrics.Accuracy);
        sb.AppendFormat("- 错误图片数: {0}\n", report.Errors.Count);
        foreach (var error in report.Errors.Take(50))
            sb.AppendFormat("  - {0}: {1} (score={2:0.####})\n", error.ImageId, error.ErrorType, error.Score);
        if (report.Comparison is { } comparison)
            sb.AppendFormat("- 配方对比: 准确率 {0:P2} → {1:P2}，改善 {2} 张，回退 {3} 张\n",
                comparison.Before.Accuracy, comparison.After.Accuracy, comparison.Improved, comparison.Regressed);
        return sb.ToString();
    }

    /// <summary>一键导出客户验收报告：总览 + 混淆矩阵 + ROC AUC + 目标阈值建议 + 分组统计 + 错误摘要。</summary>
    public static string ExportAcceptanceReport(
        string title,
        IReadOnlyList<LabeledPrediction> items,
        double threshold,
        ThresholdObjective objective = ThresholdObjective.MaxYouden,
        double? maxMissRate = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var metrics = BuildMetrics(items, threshold);
        var best = SuggestThreshold(items, objective, maxMissRate);
        var auc = Auc(items);

        var sb = new System.Text.StringBuilder();
        sb.Append("# ").AppendLine(title);
        sb.AppendLine();
        sb.AppendLine("## 总览");
        AppendMetrics(sb, metrics);
        if (best is { } suggestion)
            sb.AppendFormat("- 目标={0} 推荐阈值={1:0.######}（漏检 {2}，误检 {3}）\n", objective, suggestion.Threshold,
                FormatRate(suggestion.Metrics.MissRate, suggestion.Metrics.MissRateDefined),
                FormatRate(suggestion.Metrics.FalseAlarmRate, suggestion.Metrics.FalseAlarmRateDefined));
        sb.AppendLine();

        sb.AppendLine("## 混淆矩阵");
        sb.AppendLine("| 实际\\预测 | 预测 NG | 预测 OK |");
        sb.AppendLine("|---|---|---|");
        sb.AppendFormat("| 实际 NG | {0} | {1} |\n", metrics.TruePositive, metrics.FalseNegative);
        sb.AppendFormat("| 实际 OK | {0} | {1} |\n", metrics.FalsePositive, metrics.TrueNegative);
        sb.AppendLine();

        sb.AppendLine("## 区分能力");
        sb.AppendFormat("- ROC AUC: {0}\n", auc is { } value ? value.ToString("F4") : "N/A（需同时含 NG 与 OK 样本）");
        sb.AppendLine();

        AppendGroup(sb, "按缺陷类型", GroupBy(items, item => item.DefectType, threshold));
        AppendGroup(sb, "按产品型号", GroupBy(items, item => item.ProductModel, threshold));
        AppendGroup(sb, "按数据集划分", GroupBy(items, item => item.Split, threshold));

        sb.AppendLine("## 错误图片（前 50）");
        var errors = BuildErrors(items, threshold);
        sb.AppendFormat("- false-negative（漏检）: {0}，false-positive（误检）: {1}\n",
            errors.Count(error => error.ErrorType == "false-negative"),
            errors.Count(error => error.ErrorType == "false-positive"));
        foreach (var error in errors.Take(50))
            sb.AppendFormat("  - {0}: {1} (score={2:0.####})\n", error.ImageId, error.ErrorType, error.Score);
        return sb.ToString();
    }

    private static void AppendMetrics(System.Text.StringBuilder sb, ValidationMetrics m)
    {
        sb.AppendFormat("- 图片总数: {0}  (有效={1}, 数据无效={2})\n", m.Total + m.Invalid, m.Total, m.Invalid);
        sb.AppendFormat("- 真实 NG: {0}  真实 OK: {1}\n", m.TruePositive + m.FalseNegative, m.TrueNegative + m.FalsePositive);
        sb.AppendFormat("- 准确率: {0:P2}\n", m.Accuracy);
        sb.AppendFormat("- 漏检率: {0}  (漏检 {1} / 实际 NG {2})\n", FormatRate(m.MissRate, m.MissRateDefined), m.FalseNegative, m.TruePositive + m.FalseNegative);
        sb.AppendFormat("- 误检率: {0}  (误检 {1} / 实际 OK {2})\n", FormatRate(m.FalseAlarmRate, m.FalseAlarmRateDefined), m.FalsePositive, m.TrueNegative + m.FalsePositive);
        sb.AppendFormat("- 精确率: {0:P2}  召回率: {1:P2}  F1: {2:P2}\n", m.Precision, m.Recall, m.F1);
        sb.AppendFormat("- 平均节拍: {0:F2} ms  总耗时: {1:F2} ms\n", m.AvgDurationMs, m.TotalDurationMs);
    }

    private static void AppendGroup(System.Text.StringBuilder sb, string title, IReadOnlyDictionary<string, ValidationMetrics> groups)
    {
        if (groups.Count == 0) return;
        sb.AppendLine($"## {title}");
        sb.AppendLine("| 分组 | 总数 | 漏检率 | 误检率 | 准确率 |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var (name, metrics) in groups.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            sb.AppendFormat("| {0} | {1} | {2} | {3} | {4:P2} |\n", name, metrics.Total,
                FormatRate(metrics.MissRate, metrics.MissRateDefined),
                FormatRate(metrics.FalseAlarmRate, metrics.FalseAlarmRateDefined), metrics.Accuracy);
        sb.AppendLine();
    }

    private static ValidationMetrics BuildMetrics(IReadOnlyList<LabeledPrediction> items, double threshold)
    {
        int tp = 0, fp = 0, tn = 0, fn = 0, invalid = 0;
        foreach (var item in items)
        {
            if (!double.IsFinite(item.Score)) { invalid++; continue; } // 非有限分数：数据无效，绝不当“预测良品”。
            var predictedNg = item.Score >= threshold;
            if (item.GroundTruthNg) { if (predictedNg) tp++; else fn++; }
            else { if (predictedNg) fp++; else tn++; }
        }
        var (totalMs, timed) = DurationAggregate(items);
        return MetricsFromCounts(tp, fp, tn, fn, invalid, totalMs, timed);
    }

    private static ValidationMetrics MetricsFromCounts(int tp, int fp, int tn, int fn, int invalid, double totalMs, int timed)
    {
        var total = tp + fp + tn + fn;
        var accuracy = total == 0 ? 0 : (double)(tp + tn) / total;
        var missDefined = tp + fn > 0;
        var falseAlarmDefined = fp + tn > 0;
        var missRate = missDefined ? (double)fn / (tp + fn) : 0;
        var falseAlarm = falseAlarmDefined ? (double)fp / (fp + tn) : 0;
        var precision = tp + fp == 0 ? 0 : (double)tp / (tp + fp);
        var recall = tp + fn == 0 ? 0 : (double)tp / (tp + fn);
        var f1 = precision + recall <= 0 ? 0 : 2 * precision * recall / (precision + recall);
        return new ValidationMetrics(total, tp, fp, tn, fn, Round(accuracy), Round(missRate), Round(falseAlarm),
            Round(precision), Round(recall), Round(f1), Round(timed == 0 ? 0 : totalMs / timed), Round(totalMs),
            invalid, missDefined, falseAlarmDefined);
    }

    private static IReadOnlyList<ImageError> BuildErrors(IReadOnlyList<LabeledPrediction> items, double threshold)
    {
        var errors = new List<ImageError>();
        foreach (var item in items)
        {
            if (!double.IsFinite(item.Score)) continue; // 无效分数单独计入 metrics.Invalid，不作为良品/不良错误。
            var predictedNg = item.Score >= threshold;
            if (item.GroundTruthNg && !predictedNg)
                errors.Add(new ImageError(item.ImageId, "false-negative", true, Round(item.Score)));
            else if (!item.GroundTruthNg && predictedNg)
                errors.Add(new ImageError(item.ImageId, "false-positive", false, Round(item.Score)));
        }
        return errors;
    }

    private static bool IsCorrect(LabeledPrediction item, double threshold)
        => double.IsFinite(item.Score) && ((item.Score >= threshold) == item.GroundTruthNg);

    private static double ObjectiveScore(ThresholdObjective objective, ValidationMetrics metrics, double youden, double? maxMissRate)
        => objective switch
        {
            ThresholdObjective.MinMissRate => metrics.MissRateDefined ? -metrics.MissRate : double.NegativeInfinity,
            ThresholdObjective.MinFalseAlarm => metrics.FalseAlarmRateDefined ? -metrics.FalseAlarmRate : double.NegativeInfinity,
            ThresholdObjective.ConstrainedMissRate => maxMissRate is { } limit
                ? (metrics.MissRateDefined && metrics.MissRate <= limit + 1e-12
                    ? (metrics.FalseAlarmRateDefined ? -metrics.FalseAlarmRate : 0)
                    : double.NegativeInfinity)
                : (metrics.FalseAlarmRateDefined ? -metrics.FalseAlarmRate : 0),
            _ => youden
        };

    private static (double[] NgScores, double[] OkScores) SplitScores(IReadOnlyList<LabeledPrediction> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var valid = items.Where(item => double.IsFinite(item.Score)).ToArray();
        return (valid.Where(item => item.GroundTruthNg).Select(item => item.Score).OrderBy(value => value).ToArray(),
                valid.Where(item => !item.GroundTruthNg).Select(item => item.Score).OrderBy(value => value).ToArray());
    }

    private static IReadOnlyList<double> CandidateThresholds(double[] ngScores, double[] okScores)
    {
        var scores = ngScores.Concat(okScores).Distinct().OrderBy(value => value).ToArray();
        var candidates = new SortedSet<double>();
        foreach (var score in scores) candidates.Add(score);
        for (var i = 0; i + 1 < scores.Length; i++) candidates.Add((scores[i] + scores[i + 1]) / 2);
        candidates.Add(scores[^1] + 1);
        candidates.Add(scores[0] - 1); // 全部判为 NG（FPR=TPR=1/FPR=1）端点。
        return candidates.ToArray();
    }

    private static (int Tp, int Fn, int Fp, int Tn) ConfusionAt(double[] ngScores, double[] okScores, double threshold)
    {
        var ngBelow = LowerBound(ngScores, threshold);
        var okBelow = LowerBound(okScores, threshold);
        return (ngScores.Length - ngBelow, ngBelow, okScores.Length - okBelow, okBelow);
    }

    private static double Specificity(ValidationMetrics metrics)
        => metrics.FalsePositive + metrics.TrueNegative == 0 ? 0 : (double)metrics.TrueNegative / (metrics.FalsePositive + metrics.TrueNegative);

    private static double Rate(int numerator, int denominator) => denominator == 0 ? 0 : (double)numerator / denominator;

    private static (double TotalMs, int Timed) DurationAggregate(IEnumerable<LabeledPrediction> items)
    {
        double total = 0;
        var timed = 0;
        foreach (var item in items)
            if (item.DurationMs is { } duration && double.IsFinite(duration)) { total += duration; timed++; }
        return (total, timed);
    }

    /// <summary>升序数组中 &lt; value 的元素个数（lower_bound）。</summary>
    private static int LowerBound(double[] sorted, double value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (sorted[mid] < value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static string FormatRate(double rate, bool defined) => defined ? rate.ToString("P2") : "N/A（样本不足）";

    private static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 6) : value;
}