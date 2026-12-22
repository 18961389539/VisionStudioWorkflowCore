namespace VisionStudio.Optimization;

/// <summary>
/// 候选结果排名器：输入数据集验证/离线回放得到的事实，输出可解释的排序。
///
/// 可信度约束（2026-12-22 P0）：
/// - 证据状态显式分类 Missing / Insufficient / Invalid / Valid，只有 Valid 才能成为推荐方案；
/// - 无正样本时不计算漏检率（显示“不可判定”），无负样本时不计算误检率，绝不把缺样本当作 0；
/// - 合法零标准差获得最低（最好）稳定性成本，不再与缺失数据走同一分支；
/// - 同一 CandidateId 的重复评估会聚合（混淆矩阵求和、重复性取最坏、耗时取最大），并标注重复评估次数；
/// - 所有候选均无效时明确返回无可用方案（RecommendedCandidateId = null + Note 提示）。
/// </summary>
public static class ParameterRanker
{
    private const double MissingScore = 1_000_000;
    private const double InsufficientPenalty = 100_000;
    private const double InvalidPenalty = 200_000;

    private sealed record AggregatedTrial(
        OptimizationTrial Trial,
        int TrialCount,
        IReadOnlyList<string> InvalidIssues);

    private sealed record Evaluation(
        EvaluationEvidenceStatus Status,
        double Score,
        IReadOnlyList<string> Metrics,
        IReadOnlyList<string> Issues);

    public static OptimizationRanking Rank(OptimizationPlan plan, IReadOnlyList<OptimizationTrial> trials)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(trials);

        // 重复候选结果聚合（确定性规则见 Aggregate）；缺失候选保留为 Missing。
        var grouped = trials
            .GroupBy(trial => trial.CandidateId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);

        var aggregated = new Dictionary<string, AggregatedTrial>(StringComparer.Ordinal);
        foreach (var candidate in plan.Candidates)
            aggregated[candidate.CandidateId] = Aggregate(grouped.TryGetValue(candidate.CandidateId, out var list) ? list : []);

        // 归一化分母只取合法（非负有限）数值；零标准差合法参与计算，且不会把缺失值当成 0。
        var usableTrials = aggregated.Values
            .Where(item => item.TrialCount > 0 && item.InvalidIssues.Count == 0)
            .Select(item => item.Trial)
            .ToArray();
        var maxStd = MaxNonNegative(usableTrials.Select(trial => trial.MeasurementStdDevPx));
        var maxCycle = MaxNonNegative(usableTrials.Select(trial => trial.CycleTimeMs));
        var maxP95 = MaxNonNegative(usableTrials.Select(trial => trial.P95CycleTimeMs));
        var maxP99 = MaxNonNegative(usableTrials.Select(trial => trial.P99CycleTimeMs));
        var maxBias = MaxAbs(usableTrials.Select(trial => trial.MeasurementBiasPx));
        var maxSensitivity = MaxNonNegative(usableTrials.Select(trial => trial.ParameterSensitivity));

        var entries = new List<OptimizationRankEntry>(plan.Candidates.Count);
        foreach (var candidate in plan.Candidates)
        {
            var item = aggregated[candidate.CandidateId];
            var evaluation = Evaluate(plan.Objective, item, maxStd, maxCycle, maxP95, maxP99, maxBias, maxSensitivity);
            entries.Add(new OptimizationRankEntry(
                Rank: 0,
                candidate.CandidateId,
                candidate.Values,
                Math.Round(evaluation.Score, 6),
                evaluation.Metrics,
                Rationale(plan.Objective, evaluation.Status),
                evaluation.Status,
                evaluation.Issues));
        }

        var ordered = entries
            .OrderBy(entry => entry.Score)
            .ThenBy(entry => entry.CandidateId, StringComparer.Ordinal)
            .Select((entry, index) => entry with { Rank = index + 1 })
            .ToArray();

        // 只有 Valid 证据可以成为推荐方案；第一项非 Valid 时明确无可用方案。
        var recommended = ordered.FirstOrDefault() is { EvidenceStatus: EvaluationEvidenceStatus.Valid } top
            ? top.CandidateId
            : null;
        var note = recommended is null
            ? "无可用方案：所有候选均缺少可用的验证证据或验证数据无效，不能推荐任何参数；请补充正样本、负样本与缺陷类型覆盖的验证结果后再排序。"
            : "排序基于确定性评分，只用于决定下一轮数据集验证顺序；不会自动发布配方或修改生产参数。";
        return new OptimizationRanking(plan.PlanId, plan.Objective, ordered, note, recommended);
    }

    private static AggregatedTrial Aggregate(OptimizationTrial[] trials)
    {
        if (trials.Length == 0)
            return new AggregatedTrial(new OptimizationTrial(string.Empty), 0, []);

        var invalidIssues = new List<string>();
        for (var index = 0; index < trials.Length; index++)
            ValidateTrial(trials[index], index, trials.Length, invalidIssues);
        if (invalidIssues.Count > 0)
            return new AggregatedTrial(trials[0], trials.Length, invalidIssues.Distinct(StringComparer.Ordinal).ToArray());
        if (trials.Length == 1)
            return new AggregatedTrial(trials[0], 1, []);

        long falseNegatives = 0, falsePositives = 0, truePositives = 0, trueNegatives = 0;
        foreach (var trial in trials)
        {
            falseNegatives += trial.FalseNegatives;
            falsePositives += trial.FalsePositives;
            truePositives += trial.TruePositives;
            trueNegatives += trial.TrueNegatives;
        }
        if (falseNegatives > int.MaxValue || falsePositives > int.MaxValue
            || truePositives > int.MaxValue || trueNegatives > int.MaxValue)
            return new AggregatedTrial(trials[0], trials.Length, ["sample-count-overflow: 重复评估聚合后的样本计数超过 32 位整数上限"]);

        var expectedTypes = trials.Max(trial => trial.ExpectedDefectTypes);
        var coveredTypes = trials.Max(trial => trial.CoveredDefectTypes);

        // 重复评估的辅助指标聚合：一致性取最坏（最大标准差/最大耗时/最大敏感度），偏差按样本数加权平均。
        var std = MaxNullable(trials.Select(trial => trial.MeasurementStdDevPx));
        var cycle = MaxNullable(trials.Select(trial => trial.CycleTimeMs));
        var p95 = MaxNullable(trials.Select(trial => trial.P95CycleTimeMs));
        var p99 = MaxNullable(trials.Select(trial => trial.P99CycleTimeMs));
        var sensitivity = MaxNullable(trials.Select(trial => trial.ParameterSensitivity));
        var bias = WeightedMeanNullable(trials);
        int? validationSamples = trials.All(trial => trial.ValidationSampleCount.HasValue)
            ? (int)Math.Min(int.MaxValue, trials.Sum(trial => (long)trial.ValidationSampleCount!.Value))
            : null;
        var executionErrors = (int)Math.Min(int.MaxValue, trials.Sum(trial => (long)trial.ExecutionErrors));

        var totalPositive = truePositives + falseNegatives;
        var totalNegative = trueNegatives + falsePositives;
        var trialAggregate = new OptimizationTrial(
            trials[0].CandidateId,
            (int)falseNegatives,
            (int)falsePositives,
            (int)truePositives,
            (int)trueNegatives,
            std,
            cycle,
            expectedTypes,
            coveredTypes,
            bias,
            p95,
            p99,
            sensitivity,
            PositiveSamples: (int)totalPositive,
            NegativeSamples: (int)totalNegative,
            ValidationSampleCount: validationSamples,
            ExecutionErrors: executionErrors,
            ReviewCount: (int)Math.Min(int.MaxValue, trials.Sum(t => (long)t.ReviewCount)),
            UnknownCount: (int)Math.Min(int.MaxValue, trials.Sum(t => (long)t.UnknownCount)),
            SkippedCount: (int)Math.Min(int.MaxValue, trials.Sum(t => (long)t.SkippedCount)),
            CancelledCount: (int)Math.Min(int.MaxValue, trials.Sum(t => (long)t.CancelledCount)),
            ReviewPolicy: trials[0].ReviewPolicy,
            DefectRecalls: trials[0].DefectRecalls,
            Measurement: trials[0].Measurement);
        return new AggregatedTrial(trialAggregate, trials.Length, []);
    }

    private static void ValidateTrial(OptimizationTrial trial, int index, int total, List<string> issues)
    {
        var label = total > 1 ? $"重复评估[{index + 1}]" : "验证结果";
        if (trial.FalseNegatives < 0 || trial.FalsePositives < 0 || trial.TruePositives < 0 || trial.TrueNegatives < 0)
            issues.Add($"{label}: invalid-confusion-matrix: 混淆矩阵计数不能为负数");
        if (trial.ExecutionErrors < 0)
            issues.Add($"{label}: invalid-execution-errors: 执行异常次数不能为负数");

        var positive = (long)trial.TruePositives + trial.FalseNegatives;
        var negative = (long)trial.TrueNegatives + trial.FalsePositives;
        if (positive > int.MaxValue || negative > int.MaxValue)
            issues.Add($"{label}: sample-count-overflow: 样本计数超过 32 位整数上限");

        if (trial.ExpectedDefectTypes < 0 || trial.CoveredDefectTypes < 0)
            issues.Add($"{label}: invalid-defect-type-count: 缺陷类型数量不能为负数");
        else if (trial.ExpectedDefectTypes > 0 && trial.CoveredDefectTypes > trial.ExpectedDefectTypes)
            issues.Add($"{label}: invalid-defect-type-count: 覆盖缺陷类型数 {trial.CoveredDefectTypes} 超过应覆盖数 {trial.ExpectedDefectTypes}");

        if (trial.PositiveSamples is { } declaredPositive)
        {
            if (declaredPositive < 0) issues.Add($"{label}: invalid-positive-samples: 正样本数不能为负数");
            else if (declaredPositive != positive) issues.Add($"{label}: sample-count-mismatch: 正样本数 {declaredPositive} 与混淆矩阵正样本 {positive} 不一致");
        }
        if (trial.NegativeSamples is { } declaredNegative)
        {
            if (declaredNegative < 0) issues.Add($"{label}: invalid-negative-samples: 负样本数不能为负数");
            else if (declaredNegative != negative) issues.Add($"{label}: sample-count-mismatch: 负样本数 {declaredNegative} 与混淆矩阵负样本 {negative} 不一致");
        }
        if (trial.ValidationSampleCount is { } declaredTotal)
        {
            var expectedTotal = trial.ReviewPolicy == ReviewDispositionPolicy.ExcludeFromJudged
                ? positive + negative + trial.ReviewCount
                : positive + negative;
            if (declaredTotal < 0) issues.Add($"{label}: invalid-validation-sample-count: 验证集样本数不能为负数");
            else if (declaredTotal != expectedTotal)
                issues.Add($"{label}: sample-count-mismatch: 验证集样本数 {declaredTotal} 与统计样本合计 {expectedTotal} 不一致");
        }

        if (trial.Measurement is { UnitConsistent: false } or { CoordinateFrameConsistent: false })
            issues.Add($"{label}: unit-or-frame-mismatch: {trial.Measurement.ConsistencyIssue ?? "测量单位或坐标系不一致"}");

        ValidateNonNegativeFinite(trial.MeasurementStdDevPx, "测量标准差", label, issues);
        ValidateNonNegativeFinite(trial.CycleTimeMs, "节拍", label, issues);
        ValidateNonNegativeFinite(trial.P95CycleTimeMs, "P95 执行时间", label, issues);
        ValidateNonNegativeFinite(trial.P99CycleTimeMs, "P99 执行时间", label, issues);
        ValidateNonNegativeFinite(trial.ParameterSensitivity, "参数变化敏感度", label, issues);
        if (trial.MeasurementBiasPx is { } bias && !double.IsFinite(bias))
            issues.Add($"{label}: invalid-measurement-bias: 测量偏差必须为有限数值");
        if (trial.P95CycleTimeMs is { } p95 && trial.P99CycleTimeMs is { } p99
            && double.IsFinite(p95) && double.IsFinite(p99) && p99 < p95)
            issues.Add($"{label}: invalid-cycle-percentile: P99 ({p99}) 不能小于 P95 ({p95})");
    }

    private static void ValidateNonNegativeFinite(double? value, string name, string label, List<string> issues)
    {
        if (value is not { } number) return;
        if (!double.IsFinite(number) || number < 0)
            issues.Add($"{label}: invalid-{NameKey(name)}: {name}必须为非负有限数值，实际 {number}");
    }

    private static string NameKey(string name) => name switch
    {
        "测量标准差" => "measurement-stddev",
        "节拍" => "cycle-time",
        "P95 执行时间" => "p95-cycle-time",
        "P99 执行时间" => "p99-cycle-time",
        "参数变化敏感度" => "parameter-sensitivity",
        _ => "numeric"
    };

    private static Evaluation Evaluate(
        OptimizationObjective objective,
        AggregatedTrial item,
        double maxStd,
        double maxCycle,
        double maxP95,
        double maxP99,
        double maxBias,
        double maxSensitivity)
    {
        if (item.TrialCount == 0)
        {
            return new Evaluation(
                EvaluationEvidenceStatus.Missing,
                MissingScore,
                ["no-evidence"],
                ["no-evidence: 未提供该候选的验证结果，不能参与优劣判断"]);
        }

        if (item.InvalidIssues.Count > 0)
        {
            var invalidMetrics = new List<string> { "证据状态=Invalid" };
            invalidMetrics.AddRange(item.InvalidIssues.Select(issue => $"无效={issue}"));
            return new Evaluation(
                EvaluationEvidenceStatus.Invalid,
                InvalidPenalty,
                invalidMetrics,
                item.InvalidIssues);
        }

        var trial = item.Trial;
        var positive = (long)trial.TruePositives + trial.FalseNegatives;
        var negative = (long)trial.TrueNegatives + trial.FalsePositives;
        var total = positive + negative;
        var falseNegativeRate = positive > 0 ? (double)trial.FalseNegatives / positive : (double?)null;
        var falsePositiveRate = negative > 0 ? (double)trial.FalsePositives / negative : (double?)null;
        var validationAccuracy = total > 0 ? (double)(trial.TruePositives + trial.TrueNegatives) / total : (double?)null;

        var issues = new List<string>();
        var metrics = new List<string>
        {
            $"正样本={positive}",
            $"负样本={negative}",
            $"漏检={trial.FalseNegatives}",
            $"误检={trial.FalsePositives}"
        };

        if (falseNegativeRate is { } fnRate)
            metrics.Add($"漏检率={Percent(fnRate)}");
        else
        {
            metrics.Add("漏检率=无正样本（不可判定）");
            issues.Add("no-positive-samples: 无正样本，不能声称零漏检");
        }

        if (falsePositiveRate is { } fpRate)
            metrics.Add($"误检率={Percent(fpRate)}");
        else
        {
            metrics.Add("误检率=无负样本（不可判定）");
            issues.Add("no-negative-samples: 无负样本，不能声称零误检");
        }

        double coverageGap;
        if (trial.ExpectedDefectTypes > 0)
        {
            var coverage = Math.Min(1.0, (double)trial.CoveredDefectTypes / trial.ExpectedDefectTypes);
            coverageGap = Math.Max(0, 1.0 - coverage);
            metrics.Add($"缺陷类型覆盖={trial.CoveredDefectTypes}/{trial.ExpectedDefectTypes}");
            if (trial.CoveredDefectTypes < trial.ExpectedDefectTypes)
                issues.Add($"incomplete-defect-type-coverage: 缺陷类型覆盖不足 ({trial.CoveredDefectTypes}/{trial.ExpectedDefectTypes})，结论不能代表全部缺陷");
        }
        else
        {
            coverageGap = 0;
            metrics.Add("缺陷类型覆盖=未声明");
            metrics.Add("缺少缺陷类型覆盖证据");
        }

        if (validationAccuracy is { } accuracy)
            metrics.Add($"验证集准确率={Percent(accuracy)}");
        else
            issues.Add("no-validation-samples: 验证集样本为空，无法评估验证集表现");
        if (trial.ValidationSampleCount is { } validationSamples)
            metrics.Add($"验证集样本={validationSamples}");
        if (trial.ExecutionErrors > 0)
            metrics.Add($"执行异常={trial.ExecutionErrors}");
        if (item.TrialCount > 1)
            metrics.Add($"重复评估={item.TrialCount}(已聚合)");

        if (trial.MeasurementStdDevPx is { } std) metrics.Add($"测量标准差={std:0.###}px");
        else metrics.Add("缺少稳定性证据");
        if (trial.CycleTimeMs is { } cycleTime) metrics.Add($"节拍={cycleTime:0.#}ms");
        else metrics.Add("缺少节拍证据");
        if (trial.P95CycleTimeMs is { } p95) metrics.Add($"P95={p95:0.#}ms");
        else metrics.Add("缺少P95证据");
        if (trial.P99CycleTimeMs is { } p99) metrics.Add($"P99={p99:0.#}ms");
        else metrics.Add("缺少P99证据");
        if (trial.MeasurementBiasPx is { } bias) metrics.Add($"测量偏差={bias:0.####}px");
        else metrics.Add("缺少测量偏差证据");
        if (trial.ParameterSensitivity is { } sensitivity) metrics.Add($"参数敏感度={sensitivity:0.###}");
        else metrics.Add("缺少参数敏感度证据");

        var status = issues.Count > 0 ? EvaluationEvidenceStatus.Insufficient : EvaluationEvidenceStatus.Valid;
        metrics.Add($"证据状态={status}");

        // 稳定性：合法 0 标准差 => 成本 0；缺失 => 成本 1 且附加 0.15 缺失惩罚。
        var stabilityCost = trial.MeasurementStdDevPx is { } stdValue ? stdValue / maxStd : 1.0;
        double cycleCost;
        if (trial.P99CycleTimeMs is { } p99Value) cycleCost = p99Value / maxP99;
        else if (trial.P95CycleTimeMs is { } p95Value) cycleCost = p95Value / maxP95;
        else if (trial.CycleTimeMs is { } cycleValue) cycleCost = cycleValue / maxCycle;
        else cycleCost = 1.0;
        var biasCost = trial.MeasurementBiasPx is { } biasValue ? Math.Abs(biasValue) / maxBias : 1.0;
        var sensitivityCost = trial.ParameterSensitivity is { } sensitivityValue ? sensitivityValue / maxSensitivity : 1.0;
        var validationError = validationAccuracy is { } accuracyValue ? 1.0 - accuracyValue : 1.0;

        var missingPenalty = 0.0;
        if (trial.MeasurementStdDevPx is null) missingPenalty += 0.15;
        if (trial.CycleTimeMs is null && trial.P95CycleTimeMs is null && trial.P99CycleTimeMs is null) missingPenalty += 0.05;
        if (trial.P95CycleTimeMs is null) missingPenalty += 0.01;
        if (trial.P99CycleTimeMs is null) missingPenalty += 0.01;
        if (trial.MeasurementBiasPx is null) missingPenalty += 0.05;
        if (trial.ParameterSensitivity is null) missingPenalty += 0.05;
        if (trial.ExpectedDefectTypes <= 0) missingPenalty += 0.05;

        var baseScore = Score(
            objective,
            falseNegativeRate ?? 1.0,
            falsePositiveRate ?? 1.0,
            stabilityCost,
            cycleCost,
            validationError,
            coverageGap,
            biasCost,
            sensitivityCost) + missingPenalty;
        var score = baseScore + (status == EvaluationEvidenceStatus.Insufficient ? InsufficientPenalty : 0);

        return new Evaluation(status, score, metrics, issues);
    }

    private static double Score(
        OptimizationObjective objective,
        double falseNegativeRate,
        double falsePositiveRate,
        double stability,
        double cycle,
        double validationError,
        double coverageGap,
        double measurementBias,
        double parameterSensitivity) => objective switch
    {
        OptimizationObjective.MinimizeFalseNegatives =>
            falseNegativeRate * 1.0 + falsePositiveRate * 0.4
            + stability * 0.15 + cycle * 0.05
            + validationError * 0.10 + coverageGap * 0.20 + measurementBias * 0.10 + parameterSensitivity * 0.05,
        OptimizationObjective.MinimizeFalsePositives =>
            falseNegativeRate * 0.4 + falsePositiveRate * 1.0
            + stability * 0.15 + cycle * 0.05
            + validationError * 0.10 + coverageGap * 0.20 + measurementBias * 0.10 + parameterSensitivity * 0.05,
        OptimizationObjective.MaximizeStability =>
            falseNegativeRate * 0.3 + falsePositiveRate * 0.2
            + stability * 1.0 + cycle * 0.1
            + validationError * 0.10 + coverageGap * 0.20 + measurementBias * 0.10 + parameterSensitivity * 0.05,
        OptimizationObjective.MinimizeCycleTime =>
            falseNegativeRate * 0.3 + falsePositiveRate * 0.2
            + stability * 0.1 + cycle * 1.0
            + validationError * 0.10 + coverageGap * 0.20 + measurementBias * 0.10 + parameterSensitivity * 0.05,
        _ => falseNegativeRate + falsePositiveRate + stability + cycle
            + validationError + coverageGap + measurementBias + parameterSensitivity
    };

    private static double? MaxNullable(IEnumerable<double?> values)
    {
        double? max = null;
        foreach (var value in values)
        {
            if (value is not { } number || !double.IsFinite(number) || number < 0) continue;
            max = max is null ? number : Math.Max(max.Value, number);
        }
        return max;
    }

    private static double? WeightedMeanNullable(IReadOnlyList<OptimizationTrial> trials)
    {
        double weighted = 0;
        double weightTotal = 0;
        var found = false;
        foreach (var trial in trials)
        {
            if (trial.MeasurementBiasPx is not { } bias || !double.IsFinite(bias)) continue;
            found = true;
            var totalSamples = (long)trial.TruePositives + trial.FalseNegatives + trial.TrueNegatives + trial.FalsePositives;
            var weight = Math.Max(1.0, totalSamples);
            weighted += bias * weight;
            weightTotal += weight;
        }
        return found && weightTotal > 0 ? weighted / weightTotal : null;
    }

    private static double MaxNonNegative(IEnumerable<double?> values)
    {
        var max = 1e-9;
        foreach (var value in values)
            if (value is { } number && double.IsFinite(number) && number >= 0)
                max = Math.Max(max, number);
        return max;
    }

    private static double MaxAbs(IEnumerable<double?> values)
    {
        var max = 1e-9;
        foreach (var value in values)
            if (value is { } number && double.IsFinite(number))
                max = Math.Max(max, Math.Abs(number));
        return max;
    }

    private static string Percent(double ratio) => $"{ratio * 100:0.##}%";

    private static string Rationale(OptimizationObjective objective, EvaluationEvidenceStatus status)
    {
        var text = objective switch
        {
            OptimizationObjective.MinimizeFalseNegatives => "漏检优先评分：漏检率权重 1.0，误检率 0.4。",
            OptimizationObjective.MinimizeFalsePositives => "误检优先评分：误检率权重 1.0，漏检率 0.4。",
            OptimizationObjective.MaximizeStability => "稳定性优先评分：测量标准差权重 1.0。",
            OptimizationObjective.MinimizeCycleTime => "节拍优先评分：检测耗时权重 1.0。",
            _ => "确定性加权评分。"
        };
        return status switch
        {
            EvaluationEvidenceStatus.Valid => text + " 证据有效，可参与推荐。",
            EvaluationEvidenceStatus.Missing => text + " 无验证证据，不参与推荐。",
            EvaluationEvidenceStatus.Insufficient => text + " 验证证据不足，不参与推荐。",
            EvaluationEvidenceStatus.Invalid => text + " 验证数据无效，不参与推荐。",
            _ => text
        };
    }
}
