using System.Globalization;
using System.Text.RegularExpressions;

namespace VisionStudio.Optimization;

/// <summary>从自然语言需求解析出的硬约束（0/ null 表示未限制）。</summary>
public sealed record OptimizationConstraints(
    double? MaxCycleTimeMs = null,
    double? MaxP95CycleTimeMs = null,
    double? MaxP99CycleTimeMs = null,
    double? MaxMeasurementStdDevPx = null,
    double? MaxMeasurementBiasPx = null,
    double? MaxParameterSensitivity = null,
    int? MinPositiveSamples = null,
    int? MinNegativeSamples = null,
    int? RequiredDefectTypes = null,
    double? MinCriticalDefectRecall = null,
    IReadOnlyDictionary<string, double>? MinDefectRecallByType = null,
    double? MaxMae = null,
    double? MaxRmse = null,
    double? MaxAbsoluteError = null);

/// <summary>自然语言优化需求的结构化解释结果（可审计，不依赖大模型）。</summary>
public sealed record OptimizationInterpretation(
    OptimizationObjective Objective,
    string ObjectiveReason,
    OptimizationConstraints Constraints,
    IReadOnlyList<string> RecognizedClauses,
    IReadOnlyList<string> Warnings);

public sealed record ConstraintCheckResult(
    bool Passed,
    IReadOnlyList<string> Violations,
    IReadOnlyList<string> Checks);

/// <summary>
/// 参数约束解析与校验器：把工程师自然语言需求转换为确定性的目标 + 约束，并校验候选与评估结果。
/// 所有正则解析都在本地完成，数值可复现、可审计；大模型只适合做解释，不参与约束求值。
/// </summary>
public static class ParameterConstraintValidator
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex PriorityFalseNegative = new(
        @"(优先|首要|主要|第一)[^,，。.;\n]{0,16}(漏检|漏报|false\s*negative|missed\s*defect)", Options);
    private static readonly Regex PriorityFalsePositive = new(
        @"(优先|首要|主要|第一)[^,，。.;\n]{0,16}(误检|误报|false\s*positive|overkill)", Options);
    private static readonly Regex PriorityStability = new(
        @"(优先|首要|主要|第一)[^,，。.;\n]{0,16}(稳定|标准差|重复性|stability|repeatab)", Options);
    private static readonly Regex PriorityCycleTime = new(
        @"(优先|首要|主要|第一)[^,，。.;\n]{0,16}(节拍|执行时间|耗时|速度|cycle\s*time|execution\s*time|latency|speed)", Options);

    private const string UpperBound = @"(?:不能超过|不超过|不得大于|不得高于|小于等于|小于|低于|不高于|less\s+than|no\s+more\s+than|not\s+exceed|below|under|<=|≤|<|max(?:imum)?\s*(?:is|of)?\s*|at\s+most\s+)";
    private const string LowerBound = @"(?:至少|不少于|不低于|大于等于|>=|≥|at\s+least\s+)";

    public static OptimizationInterpretation ParseRequirement(
        string requirement,
        OptimizationObjective? objectiveOverride = null)
    {
        if (string.IsNullOrWhiteSpace(requirement))
            throw new ArgumentException("优化需求不能为空。", nameof(requirement));
        var text = requirement.Trim();
        var working = text;
        var clauses = new List<string>();
        var warnings = new List<string>();

        double? maxCycle = null, maxP95 = null, maxP99 = null, maxStd = null, maxBias = null, maxSensitivity = null;
        int? minPositive = null, minNegative = null, minDefectTypes = null;

        // 解析顺序：越具体的指标越先匹配并消费，避免 "P99执行时间不超过15ms" 又被通用执行时间重复匹配。
        ExtractUpperBound(ref working, @"p99(?:\s*(?:执行时间|耗时|cycle\s*time))?", "ms", value =>
        {
            maxP99 = value;
            clauses.Add($"P99执行时间 ≤ {Format(value)}ms");
        }, warnings, "P99执行时间");
        ExtractUpperBound(ref working, @"p95(?:\s*(?:执行时间|耗时|cycle\s*time))?", "ms", value =>
        {
            maxP95 = value;
            clauses.Add($"P95执行时间 ≤ {Format(value)}ms");
        }, warnings, "P95执行时间");
        ExtractUpperBound(ref working, @"(?:平均执行时间|平均耗时|均值耗时|average\s*(?:cycle|execution)?\s*time)", "ms", value =>
        {
            maxCycle = value;
            clauses.Add($"平均执行时间 ≤ {Format(value)}ms");
        }, warnings, "平均执行时间");
        ExtractUpperBound(ref working, @"(?:单次执行时间|执行时间|单次耗时|耗时|节拍|cycle\s*time|execution\s*time|latency)", "ms", value =>
        {
            // "单次执行时间不能超过15ms" 按 P99 长尾口径约束，保证单次最坏执行也满足目标。
            if (maxP99 is null)
            {
                maxP99 = value;
                clauses.Add($"单次执行时间(P99) ≤ {Format(value)}ms");
            }
        }, warnings, "单次执行时间");
        ExtractUpperBound(ref working, @"(?:重复测量标准差|重复性标准差|测量标准差|标准差|repeatability|repeat\s*measurement\s*std(?:dev)?|standard\s*deviation|std(?:ev)?)", "px", value =>
        {
            maxStd = value;
            clauses.Add($"重复测量标准差 ≤ {Format(value)}px");
        }, warnings, "重复测量标准差", allowPixelOnly: true);
        ExtractUpperBound(ref working, @"(?:测量偏差|偏差|measurement\s*bias|bias)", "px", value =>
        {
            maxBias = Math.Abs(value);
            clauses.Add($"测量偏差绝对值 ≤ {Format(Math.Abs(value))}px");
        }, warnings, "测量偏差", allowPixelOnly: true);
        ExtractUpperBound(ref working, @"(?:参数变化敏感度|参数敏感度|敏感度|parameter\s*sensitivity|sensitivity)", "", value =>
        {
            maxSensitivity = value;
            clauses.Add($"参数变化敏感度 ≤ {Format(value)}");
        }, warnings, "参数变化敏感度", allowPixelOnly: false, allowUnitless: true);

        minPositive = ExtractLowerBound(ref working, @"(?:正样本|缺陷样本|positive\s*samples?)", value =>
        {
            minPositive = value;
            clauses.Add($"正样本 ≥ {value}");
        });
        minNegative = ExtractLowerBound(ref working, @"(?:负样本|正常样本|negative\s*samples?)", value =>
        {
            minNegative = value;
            clauses.Add($"负样本 ≥ {value}");
        });
        minDefectTypes = ExtractLowerBound(ref working, @"(?:缺陷类型|defect\s*types?)", value =>
        {
            minDefectTypes = value;
            clauses.Add($"缺陷类型覆盖 ≥ {value}");
        });

        var (objective, reason) = objectiveOverride is { } overridden
            ? (overridden, "使用调用方显式指定的优化目标。")
            : DetectObjective(text);
        if (objectiveOverride is { } explicitObjective && explicitObjective != DetectObjective(text).Objective)
            warnings.Add($"自然语言目标与显式目标不一致，已采用显式目标 {explicitObjective}。");

        return new OptimizationInterpretation(
            objective,
            reason,
            new OptimizationConstraints(maxCycle, maxP95, maxP99, maxStd, maxBias, maxSensitivity, minPositive, minNegative, minDefectTypes),
            clauses,
            warnings);
    }

    /// <summary>校验计划中的候选是否在参数范围内（步骤/范围/有限值）。</summary>
    public static IReadOnlyList<string> ValidatePlan(OptimizationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var violations = new List<string>();
        if (plan.Parameters.Count == 0) violations.Add("优化计划没有可调参数范围。");
        if (plan.Candidates.Count == 0) violations.Add("优化计划没有候选参数组合。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in plan.Candidates)
        {
            var parameterViolations = ValidateParameters(candidate.Values, plan.Parameters);
            violations.AddRange(parameterViolations.Select(v => $"候选 {candidate.CandidateId}: {v}"));
            var fingerprint = string.Join("|", plan.Parameters.OrderBy(p => p.Parameter, StringComparer.Ordinal)
                .Select(p => $"{p.Parameter}={candidate.Values.GetValueOrDefault(p.Parameter).ToString("R", CultureInfo.InvariantCulture)}"));
            if (!seen.Add(fingerprint)) violations.Add($"候选 {candidate.CandidateId}: 与其它候选参数组合完全重复。");
        }
        return violations;
    }

    public static IReadOnlyList<string> ValidateParameters(
        IReadOnlyDictionary<string, double> values,
        IReadOnlyList<ParameterRange> ranges)
    {
        var violations = new List<string>();
        foreach (var range in ranges)
        {
            if (!values.TryGetValue(range.Parameter, out var value))
            {
                violations.Add($"缺少参数 '{range.Parameter}' 的取值。");
                continue;
            }
            if (!double.IsFinite(value))
            {
                violations.Add($"参数 '{range.Parameter}' 不是有限数值。");
                continue;
            }
            if (value < range.Min - 1e-9 || value > range.Max + 1e-9)
                violations.Add($"参数 '{range.Parameter}'={Format(value)} 超出允许范围 [{Format(range.Min)}, {Format(range.Max)}]。");
        }
        return violations;
    }

    /// <summary>校验单次候选评估是否满足硬约束；缺少约束所需指标时按未通过处理（不能确认即不能放行）。</summary>
    public static ConstraintCheckResult ValidateTrial(OptimizationTrial trial, OptimizationConstraints constraints)
    {
        ArgumentNullException.ThrowIfNull(trial);
        ArgumentNullException.ThrowIfNull(constraints);
        var checks = new List<string>();
        var violations = new List<string>();

        void Upper(string label, double? actual, double? limit, string unit)
        {
            if (limit is null) return;
            checks.Add($"{label} ≤ {Format(limit.Value)}{unit}");
            if (actual is null)
            {
                violations.Add($"{label}缺少证据，无法确认是否满足 ≤ {Format(limit.Value)}{unit}");
                return;
            }
            if (!double.IsFinite(actual.Value) || actual.Value > limit.Value + 1e-9)
                violations.Add($"{label}={Format(actual.Value)}{unit} 超过上限 {Format(limit.Value)}{unit}");
        }

        Upper("平均执行时间", trial.CycleTimeMs, constraints.MaxCycleTimeMs, "ms");
        Upper("P95执行时间", trial.P95CycleTimeMs, constraints.MaxP95CycleTimeMs, "ms");
        Upper("P99执行时间", trial.P99CycleTimeMs, constraints.MaxP99CycleTimeMs, "ms");
        Upper("重复测量标准差", trial.MeasurementStdDevPx, constraints.MaxMeasurementStdDevPx, "px");
        Upper("测量偏差", trial.MeasurementBiasPx is { } bias ? Math.Abs(bias) : null, constraints.MaxMeasurementBiasPx, "px");
        Upper("参数变化敏感度", trial.ParameterSensitivity, constraints.MaxParameterSensitivity, string.Empty);

        if (constraints.MinPositiveSamples is { } minPositive)
        {
            checks.Add($"正样本 ≥ {minPositive}");
            var positive = (long)trial.TruePositives + trial.FalseNegatives;
            if (positive < minPositive) violations.Add($"正样本数 {positive} 少于要求 {minPositive}，漏检结论不可靠。");
        }
        if (constraints.MinNegativeSamples is { } minNegative)
        {
            checks.Add($"负样本 ≥ {minNegative}");
            var negative = (long)trial.TrueNegatives + trial.FalsePositives;
            if (negative < minNegative) violations.Add($"负样本数 {negative} 少于要求 {minNegative}，误检结论不可靠。");
        }
        if (constraints.RequiredDefectTypes is { } requiredTypes)
        {
            checks.Add($"缺陷类型覆盖 ≥ {requiredTypes}");
            if (trial.CoveredDefectTypes < requiredTypes)
                violations.Add($"缺陷类型覆盖 {trial.CoveredDefectTypes} 少于要求 {requiredTypes}。");
        }

        if (trial.Measurement is { } meas)
        {
            if (!meas.UnitConsistent || !meas.CoordinateFrameConsistent)
                violations.Add(meas.ConsistencyIssue ?? "测量单位或坐标系不一致。");
            var unitSuffix = string.IsNullOrWhiteSpace(meas.Unit) ? "" : meas.Unit;
            Upper("测量MAE", meas.Mae, constraints.MaxMae, unitSuffix);
            Upper("测量RMSE", meas.Rmse, constraints.MaxRmse, unitSuffix);
            Upper("最大绝对误差", meas.MaxAbsoluteError, constraints.MaxAbsoluteError, unitSuffix);
        }

        if (trial.DefectRecalls is { Count: > 0 })
        {
            foreach (var metric in trial.DefectRecalls)
            {
                double? requiredRecall = null;
                if (constraints.MinDefectRecallByType is not null
                    && constraints.MinDefectRecallByType.TryGetValue(metric.DefectType, out var perType))
                {
                    requiredRecall = perType;
                }
                else if (metric.Critical)
                {
                    requiredRecall = constraints.MinCriticalDefectRecall ?? 1.0;
                }

                if (requiredRecall is { } threshold)
                {
                    if (metric.Recall + 1e-9 < threshold)
                        violations.Add($"关键缺陷 '{metric.DefectType}' 召回率 {metric.Recall:P1} 低于最低要求 {threshold:P1}（检出 {metric.DetectedCount}/{metric.ExpectedCount}）。");
                    else
                        checks.Add($"关键缺陷 '{metric.DefectType}' 召回率={metric.Recall:P1}（要求>={threshold:P1}）");
                }
            }
        }

        return new ConstraintCheckResult(violations.Count == 0, violations, checks);
    }

    private static (OptimizationObjective Objective, string Reason) DetectObjective(string text)
    {
        if (PriorityFalseNegative.IsMatch(text))
            return (OptimizationObjective.MinimizeFalseNegatives, "检测到“优先降低漏检”类目标。");
        if (PriorityFalsePositive.IsMatch(text))
            return (OptimizationObjective.MinimizeFalsePositives, "检测到“优先降低误检”类目标。");
        if (PriorityStability.IsMatch(text))
            return (OptimizationObjective.MaximizeStability, "检测到“优先提高稳定性”类目标。");
        if (PriorityCycleTime.IsMatch(text))
            return (OptimizationObjective.MinimizeCycleTime, "检测到“优先缩短节拍/执行时间”类目标。");

        var scores = new Dictionary<OptimizationObjective, int>
        {
            [OptimizationObjective.MinimizeFalseNegatives] = Regex.Matches(text, @"漏检|漏报|false\s*negative|missed\s*defect", Options).Count,
            [OptimizationObjective.MinimizeFalsePositives] = Regex.Matches(text, @"误检|误报|false\s*positive|overkill", Options).Count,
            [OptimizationObjective.MaximizeStability] = Regex.Matches(text, @"稳定|标准差|重复性|stability|repeatab", Options).Count,
            [OptimizationObjective.MinimizeCycleTime] = Regex.Matches(text, @"节拍|执行时间|耗时|速度|cycle\s*time|execution\s*time|latency|speed", Options).Count
        };
        var winner = scores.OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key)
            .First();
        return winner.Value > 0
            ? (winner.Key, $"按需求关键词命中次数选择目标（{winner.Value} 次命中）。")
            : (OptimizationObjective.MinimizeFalseNegatives, "未识别到明确目标，默认优先降低漏检率。");
    }

    private static void ExtractUpperBound(
        ref string text,
        string markerPattern,
        string defaultUnit,
        Action<double> apply,
        List<string> warnings,
        string label,
        bool allowPixelOnly = false,
        bool allowUnitless = true)
    {
        var pattern = $@"(?:{markerPattern})\s*[^0-9]{{0,26}}?{UpperBound}\s*(?<num>\d+(?:\.\d+)?)\s*(?<unit>ms|毫秒|s|秒|px|像素|pixel)?";
        var match = Regex.Match(text, pattern, Options);
        if (!match.Success) return;
        if (!double.TryParse(match.Groups["num"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number) || number < 0)
        {
            warnings.Add($"{label}约束数值无效，已忽略：{match.Value}");
            text = ReplaceMatch(text, match, ' ');
            return;
        }
        var unit = match.Groups["unit"].Success ? match.Groups["unit"].Value.ToLowerInvariant() : string.Empty;
        double? converted = defaultUnit switch
        {
            "ms" => unit switch { "" or "ms" or "毫秒" => number, "s" or "秒" => number * 1000, _ => null },
            "px" => unit switch { "" or "px" or "像素" or "pixel" => number, _ => null },
            _ => unit.Length == 0 ? number : null
        };
        if (converted is null)
        {
            warnings.Add($"{label}约束单位 '{unit}' 不受支持（仅支持 {(defaultUnit == "ms" ? "ms/毫秒/s/秒" : "px/像素")}），已忽略：{match.Value}");
            text = ReplaceMatch(text, match, ' ');
            return;
        }
        apply(converted.Value);
        text = ReplaceMatch(text, match, ' ');
    }

    private static int? ExtractLowerBound(ref string text, string markerPattern, Action<int> apply)
    {
        var pattern = $@"(?:{markerPattern})\s*[^0-9]{{0,18}}?{LowerBound}\s*(?<num>\d+)";
        var match = Regex.Match(text, pattern, Options);
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number < 0) return null;
        apply(number);
        text = ReplaceMatch(text, match, ' ');
        return number;
    }

    private static string ReplaceMatch(string text, Match match, char replacement)
        => text[..match.Index] + new string(replacement, match.Length) + text[(match.Index + match.Length)..];

    private static string Format(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
