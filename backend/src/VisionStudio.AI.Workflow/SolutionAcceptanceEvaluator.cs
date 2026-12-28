using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.Optimization;
using System.Globalization;

namespace VisionStudio.AI.Workflow;

/// <summary>
/// AI 方案迭代/盲测共用的验收证据计算：使用统一混淆矩阵口径，
/// 缺 OK/NG 类别、存在未完成判定样本或零分母比率时明确返回证据不足。
/// </summary>
public static class SolutionAcceptanceEvaluator
{
    public static QualityConfusionMatrix BuildConfusionMatrix(IReadOnlyList<OptimizationSampleOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        int expectedOk = 0, expectedNg = 0, unlabeled = 0;
        int trueOk = 0, trueNg = 0, falseOk = 0, falseNg = 0;
        int review = 0, error = 0, unknown = 0, skipped = 0, cancelled = 0;
        int okReview = 0, ngReview = 0, okError = 0, ngError = 0;
        int okUnknown = 0, ngUnknown = 0, okSkipped = 0, ngSkipped = 0;
        int okCancelled = 0, ngCancelled = 0;

        foreach (var outcome in outcomes)
        {
            var expected = (outcome.ExpectedDisposition ?? string.Empty).Trim().ToUpperInvariant();
            var isOk = expected == "OK";
            var isNg = expected == "NG";
            if (isOk) expectedOk++;
            else if (isNg) expectedNg++;
            else
            {
                unlabeled++;
                continue;
            }

            var actual = QualityDispositions.Resolve(outcome.Success, outcome.ActualDisposition);
            switch (actual)
            {
                case QualityDisposition.Ok:
                    if (isOk) trueOk++;
                    else falseOk++;
                    break;
                case QualityDisposition.Ng:
                    if (isNg) trueNg++;
                    else falseNg++;
                    break;
                case QualityDisposition.Review:
                    review++;
                    if (isOk) okReview++; else ngReview++;
                    break;
                case QualityDisposition.Error:
                    error++;
                    if (isOk) okError++; else ngError++;
                    break;
                case QualityDisposition.Skipped:
                    skipped++;
                    if (isOk) okSkipped++; else ngSkipped++;
                    break;
                case QualityDisposition.Cancelled:
                    cancelled++;
                    if (isOk) okCancelled++; else ngCancelled++;
                    break;
                default:
                    unknown++;
                    if (isOk) okUnknown++; else ngUnknown++;
                    break;
            }
        }

        return new QualityConfusionMatrix(
            ExpectedOkTotal: expectedOk,
            ExpectedNgTotal: expectedNg,
            UnlabeledTotal: unlabeled,
            TrueOk: trueOk,
            TrueNg: trueNg,
            FalseOk: falseOk,
            FalseNg: falseNg,
            Review: review,
            Error: error,
            Unknown: unknown,
            Skipped: skipped,
            Cancelled: cancelled,
            ExpectedOkReview: okReview,
            ExpectedNgReview: ngReview,
            ExpectedOkError: okError,
            ExpectedNgError: ngError,
            ExpectedOkUnknown: okUnknown,
            ExpectedNgUnknown: ngUnknown,
            ExpectedOkSkipped: okSkipped,
            ExpectedNgSkipped: ngSkipped,
            ExpectedOkCancelled: okCancelled,
            ExpectedNgCancelled: ngCancelled);
    }

    public static SolutionSetMetrics Evaluate(
        IReadOnlyList<OptimizationSampleOutcome> outcomes,
        OptimizationTrial trial,
        string stage)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        ArgumentNullException.ThrowIfNull(trial);
        var matrix = BuildConfusionMatrix(outcomes);
        var issues = new List<string>();
        var stageLabel = string.IsNullOrWhiteSpace(stage) ? "dataset" : stage.Trim();

        if (matrix.LabeledTotal == 0)
            issues.Add($"{stageLabel}: empty-set: 没有带 OK/NG 标签的样本。");
        if (matrix.ExpectedNgTotal == 0)
            issues.Add($"{stageLabel}: missing-ng-samples: 缺少 NG 样本，漏放率与关键缺陷结论不可判定。");
        if (matrix.ExpectedOkTotal == 0)
            issues.Add($"{stageLabel}: missing-ok-samples: 缺少 OK 样本，误检率结论不可判定。");
        if (matrix.JudgedTotal == 0)
            issues.Add($"{stageLabel}: no-judged-samples: 没有任何样本完成 OK/NG 判定，不能宣称验收通过。");
        else if (matrix.AutomaticCoverage is { } coverage && coverage < 1.0 - 1e-9)
            issues.Add(
                $"{stageLabel}: unjudged-samples: 仅 {matrix.JudgedTotal}/{matrix.LabeledTotal} 条样本完成判定（覆盖率 {coverage:P1}），"
                + $"复核 {matrix.Review} / 异常 {matrix.Error} / 未知 {matrix.Unknown} / 跳过 {matrix.Skipped} / 取消 {matrix.Cancelled} 条不得计入已判定结论。");

        var p99 = trial.P99CycleTimeMs ?? trial.CycleTimeMs;
        return new SolutionSetMetrics(
            SampleCount: matrix.LabeledTotal + matrix.UnlabeledTotal,
            JudgedCount: matrix.JudgedTotal,
            JudgedAccuracy: matrix.JudgedAccuracy,
            Coverage: matrix.AutomaticCoverage,
            FalseNegatives: matrix.FalseOk,
            FalsePositives: matrix.FalseNg,
            FalseNegativeRate: matrix.FalseNegativeRate,
            FalsePositiveRate: matrix.FalsePositiveRate,
            ReviewCount: matrix.Review,
            ErrorCount: matrix.Error,
            P99CycleTimeMs: p99,
            EvidenceIssues: issues);
    }

    public static bool MeetsAcceptance(SolutionSetMetrics metrics, SolutionAcceptanceCriteria criteria)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(criteria);
        if (metrics.EvidenceIssues.Count > 0) return false;
        if (metrics.JudgedAccuracy is not { } accuracy || accuracy + 1e-9 < criteria.MinAccuracy) return false;
        if (metrics.FalseNegativeRate is not { } fnRate || fnRate > criteria.MaxFalseNegativeRate + 1e-9) return false;
        if (metrics.FalsePositiveRate is not { } fpRate || fpRate > criteria.MaxFalsePositiveRate + 1e-9) return false;
        if (criteria.MaxP99CycleTimeMs is { } maxCycle
            && (metrics.P99CycleTimeMs is not { } p99 || p99 > maxCycle + 1e-9))
            return false;
        return true;
    }

    public static string Describe(SolutionSetMetrics metrics)
    {
        static string Percent(double value) => value.ToString("P1", CultureInfo.InvariantCulture);
        var accuracy = metrics.JudgedAccuracy is { } a ? Percent(a) : "无样本";
        var fnRate = metrics.FalseNegativeRate is { } fn ? Percent(fn) : "无样本";
        var fpRate = metrics.FalsePositiveRate is { } fp ? Percent(fp) : "无样本";
        var coverage = metrics.Coverage is { } c ? Percent(c) : "-";
        return $"样本 {metrics.SampleCount}，已判定 {metrics.JudgedCount}，覆盖率 {coverage}，"
            + $"准确率 {accuracy}，漏放率 {fnRate}，误检率 {fpRate}";
    }

    public static AiRegressionSampleDiff CompareSampleOutcomes(
        IReadOnlyList<OptimizationSampleOutcome> baseline,
        IReadOnlyList<OptimizationSampleOutcome> candidate)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        var baselineById = baseline
            .GroupBy(o => o.ItemId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var newFn = new List<string>();
        var newFp = new List<string>();
        var resolvedFn = new List<string>();
        var newErrors = new List<string>();

        foreach (var item in candidate)
        {
            if (!baselineById.TryGetValue(item.ItemId, out var baseItem))
                continue;

            var expected = (item.ExpectedDisposition ?? string.Empty).Trim().ToUpperInvariant();
            var baseActual = QualityDispositions.Resolve(baseItem.Success, baseItem.ActualDisposition);
            var candActual = QualityDispositions.Resolve(item.Success, item.ActualDisposition);

            if (expected == "NG")
            {
                var baseMissed = baseActual == QualityDisposition.Ok;
                var candMissed = candActual == QualityDisposition.Ok;
                if (!baseMissed && candMissed)
                    newFn.Add(item.ItemId);
                else if (baseMissed && candActual == QualityDisposition.Ng)
                    resolvedFn.Add(item.ItemId);
            }
            else if (expected == "OK")
            {
                if (baseActual != QualityDisposition.Ng && candActual == QualityDisposition.Ng)
                    newFp.Add(item.ItemId);
            }

            if (baseActual != QualityDisposition.Error && candActual == QualityDisposition.Error)
                newErrors.Add(item.ItemId);
        }

        return new AiRegressionSampleDiff(newFn, newFp, resolvedFn, newErrors);
    }

    public static (string Status, SolutionSetMetrics Metrics, AiRegressionSampleDiff? SampleDiff, string Message) EvaluateRegression(
        string runStatus,
        IReadOnlyList<OptimizationSampleOutcome> outcomes,
        OptimizationTrial trial,
        SolutionAcceptanceCriteria? criteria = null,
        IReadOnlyList<OptimizationSampleOutcome>? baselineOutcomes = null,
        string? runError = null)
    {
        var effectiveCriteria = criteria ?? new SolutionAcceptanceCriteria(
            MinAccuracy: 0.95,
            MaxFalseNegativeRate: 0.0,
            MaxFalsePositiveRate: 0.05);
        var metrics = Evaluate(outcomes, trial, "regression");
        var diff = baselineOutcomes is not null ? CompareSampleOutcomes(baselineOutcomes, outcomes) : null;

        if (string.Equals(runStatus, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return (AiRegressionStatuses.Cancelled, metrics, diff, "回归测试已取消。");
        }

        if (string.Equals(runStatus, "Running", StringComparison.OrdinalIgnoreCase)
            || string.Equals(runStatus, "Pending", StringComparison.OrdinalIgnoreCase))
        {
            return (AiRegressionStatuses.Timeout, metrics, diff, $"回归测试等待超时（当前状态：{runStatus}）。");
        }

        if (!string.Equals(runStatus, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            return (AiRegressionStatuses.Failed, metrics, diff,
                $"回归测试执行失败（状态：{runStatus}，错误：{runError ?? "无"}）。");
        }

        var missingCoreEvidence = metrics.JudgedCount == 0
            || metrics.EvidenceIssues.Any(issue =>
                issue.Contains("empty-set", StringComparison.Ordinal)
                || issue.Contains("missing-ng-samples", StringComparison.Ordinal)
                || issue.Contains("missing-ok-samples", StringComparison.Ordinal)
                || issue.Contains("no-judged-samples", StringComparison.Ordinal));
        if (missingCoreEvidence)
        {
            if (metrics.ReviewCount > 0 && metrics.JudgedCount == 0)
            {
                return (AiRegressionStatuses.InsufficientEvidence, metrics, diff,
                    $"证据不足：全部 {metrics.ReviewCount} 条样本处于待复核(REVIEW)状态，已判定样本为 0，不能通过回归验收。");
            }
            return (AiRegressionStatuses.InsufficientEvidence, metrics, diff,
                $"证据不足：{string.Join("；", metrics.EvidenceIssues)}");
        }

        if (metrics.ReviewCount > 0 && metrics.FalseNegatives == 0 && metrics.FalsePositives == 0 && metrics.ErrorCount == 0)
        {
            return (AiRegressionStatuses.PendingReview, metrics, diff,
                $"等待人工复核：存在 {metrics.ReviewCount} 条待复核(REVIEW)样本，自动判定覆盖率 {metrics.Coverage:P1}。");
        }

        if (diff is { NewFalseNegatives.Count: > 0 })
        {
            return (AiRegressionStatuses.Failed, metrics, diff,
                $"逐样本对比不通过：相对基线新增漏检样本 {string.Join(", ", diff.NewFalseNegatives)}（{Describe(metrics)}）。");
        }

        if (diff is { NewErrors.Count: > 0 })
        {
            return (AiRegressionStatuses.Failed, metrics, diff,
                $"逐样本对比不通过：相对基线新增执行异常样本 {string.Join(", ", diff.NewErrors)}（{Describe(metrics)}）。");
        }

        if (!MeetsAcceptance(metrics, effectiveCriteria))
        {
            var reason = metrics.EvidenceIssues.Count > 0
                ? string.Join("；", metrics.EvidenceIssues)
                : Describe(metrics);
            return (AiRegressionStatuses.Failed, metrics, diff, $"指标未达标：{reason}");
        }

        return (AiRegressionStatuses.Passed, metrics, diff, $"回归验收通过：{Describe(metrics)}。");
    }
}
