using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Measurements;

namespace VisionStudio.Api.Metrology;

/// <summary>
/// 计量试验统计核心（纯函数，便于单元测试与复算）。
///
/// 设计原则：
/// - **不伪造精度**：未提供客户公差/精度要求时 AccuracyClaim=NotAssessed，结论最高 Uncertain，
///   绝不输出"精度 0.01 mm"这类统一承诺。
/// - **不混淆采集方式**：固定图像重复只能证明算法重复性，服务端强制降级为 Uncertain 并在报告中声明；
///   真实重新采集要求每个样本有唯一 captureId，缺失即 Invalid。
/// - **统计口径沿用 MSA**：GR&amp;R / 偏倚 / 线性 / 稳定性 / 装夹重复性复用 MeasurementSystemAnalysis，
///   避免第二套统计实现。
/// </summary>
public static class MetrologyCalculator
{
    public const int MaxSamples = 10000;
    public const int MinSamples = 2;

    private const string GradePass = "Pass";
    private const string GradeFail = "Fail";
    private const string GradeUncertain = "Uncertain";
    private const string GradeInvalid = "Invalid";

    public static MetrologyEvaluation Evaluate(MetrologyStudyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0) throw new ApiValidationException("Metrology study name is required.");
        if (name.Length > 120) throw new ApiValidationException("Metrology study name must be at most 120 characters.");

        var samples = (request.Samples ?? []).OrderBy(sample => sample.Index).ToArray();
        ValidateSamples(samples);
        var evidence = AssessEvidence(request.AcquisitionMode, samples);
        if (samples.Length == 0)
            return Invalid("noSamples", evidence, "至少需要 1 个样本；能力验证建议 25 个以上，1000 次连续测量也可直接导入。");

        return request.StudyType switch
        {
            MetrologyStudyType.Repeatability => EvaluateRepeatability(request, samples, evidence),
            MetrologyStudyType.GageRr => EvaluateGageRr(request, samples, evidence),
            MetrologyStudyType.Bias => EvaluateBias(request, samples, evidence),
            MetrologyStudyType.Linearity => EvaluateLinearity(request, samples, evidence),
            MetrologyStudyType.Stability => EvaluateStability(request, samples, evidence),
            MetrologyStudyType.LoadingRepeatability => EvaluateLoadingRepeatability(request, samples, evidence),
            _ => throw new ApiValidationException($"Unsupported metrology study type '{request.StudyType}'.")
        };
    }

    private static MetrologyEvaluation EvaluateRepeatability(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence)
    {
        var values = samples.Select(sample => sample.Value).ToArray();
        var (mean, sd) = MeanAndStdDev(values);
        var min = values.Min();
        var max = values.Max();
        var bias = request.ReferenceValue is { } reference ? mean - reference : (double?)null;
        var expanded = 3 * sd;
        var totalError = bias is { } biasValue ? Math.Abs(biasValue) + expanded : (double?)null;
        var percentTolerance = request.Tolerance is > 0 ? 6 * sd / request.Tolerance.Value * 100 : (double?)null;

        var claim = request.AccuracyRequirement is > 0 ? "Assessed" : "NotAssessed";
        string grade;
        string reason;
        if (bias is null)
        {
            grade = GradeUncertain;
            reason = "referenceMissing";
        }
        else if (request.AccuracyRequirement is not > 0)
        {
            grade = GradeUncertain;
            reason = "accuracyRequirementMissing";
        }
        else if (totalError <= request.AccuracyRequirement)
        {
            grade = GradePass;
            reason = "accuracyMet";
        }
        else
        {
            grade = GradeFail;
            reason = "accuracyExceeded";
        }

        if (percentTolerance is > 30 && grade != GradeFail)
        {
            grade = GradeFail;
            reason = "toleranceConsumed";
        }

        var statistics = new MetrologyStatistics(
            samples.Count, Round(mean), Round(sd), Round(min), Round(max), Round(max - min),
            Bias: Round(bias), BiasPercent: Round(PercentOf(bias, request.Tolerance)),
            RepeatabilityStdDev: Round(sd), ExpandedUncertainty: Round(expanded), TotalError: Round(totalError),
            PercentTolerance: Round(percentTolerance),
            Detail: $"连续 {samples.Count} 次测量；扩展不确定度按 3σ，总误差 = |偏倚| + 3σ。");
        return Finish(grade, reason, statistics, evidence, claim, request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateGageRr(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence)
    {
        var incomplete = samples.FirstOrDefault(sample =>
            string.IsNullOrWhiteSpace(sample.Appraiser) || string.IsNullOrWhiteSpace(sample.Part) || sample.Trial is null);
        if (incomplete is not null)
            throw new ApiValidationException(
                $"GR&R sample #{incomplete.Index} requires Appraiser, Part and Trial. 多人员 GR&R 不能缺少评价人/工件/重复序号。");

        GrrResult grr;
        try
        {
            grr = MeasurementSystemAnalysis.Grr(samples
                .Select(sample => new GrrMeasurement(sample.Appraiser!, sample.Part!, sample.Trial!.Value, sample.Value))
                .ToArray());
        }
        catch (InvalidOperationException exception)
        {
            throw new ApiValidationException($"GR&R data is invalid: {exception.Message}");
        }

        var percentTolerance = request.Tolerance is > 0 ? grr.Grr / request.Tolerance.Value * 100 : (double?)null;
        string grade;
        string reason;
        if (grr.PercentGrr > 30 || percentTolerance is > 30)
        {
            grade = GradeFail;
            reason = percentTolerance is > 30 ? "toleranceConsumed" : "grrExceeded";
        }
        else if (grr.PercentGrr > 10 || percentTolerance is > 10)
        {
            grade = GradeUncertain;
            reason = "grrMarginal";
        }
        else
        {
            grade = GradePass;
            reason = "grrAcceptable";
        }

        var values = samples.Select(sample => sample.Value).ToArray();
        var statistics = new MetrologyStatistics(
            samples.Count, Round(values.Average()), Round(SampleStdDev(values)), Round(values.Min()), Round(values.Max()),
            Range: Round(values.Max() - values.Min()),
            RepeatabilityStdDev: grr.Repeatability, ExpandedUncertainty: grr.Grr,
            PercentTolerance: Round(percentTolerance),
            Grr: grr.Grr, PercentGrr: grr.PercentGrr, Reproducibility: grr.Reproducibility,
            DistinctCategories: grr.DistinctCategories,
            Detail: $"{grr.Appraisers} 评价人 × {grr.Parts} 工件 × {grr.Trials} 重复；%EV={grr.PercentEv:0.##}% %AV={grr.PercentAv:0.##}%。");
        var claim = percentTolerance is not null ? "Assessed" : "NotAssessed";
        return Finish(grade, reason, statistics, evidence, claim, request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateBias(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence)
    {
        if (request.ReferenceValue is not { } reference)
            return Invalid("referenceMissing", evidence, "偏倚分析必须提供标准件参考值（ReferenceValue）。");

        var values = samples.Select(sample => sample.Value).ToArray();
        var bias = MeasurementSystemAnalysis.Bias(values, reference, request.Tolerance);
        var allowance = request.Tolerance ?? request.AccuracyRequirement;
        var biasRatio = allowance is > 0 ? Math.Abs(bias.Bias) / allowance.Value * 100 : (double?)null;

        string grade;
        string reason;
        if (biasRatio is > 10)
        {
            grade = GradeFail;
            reason = "biasExceeded";
        }
        else if (biasRatio is not null)
        {
            grade = bias.Significant ? GradeUncertain : GradePass;
            reason = bias.Significant ? "biasSignificant" : "biasWithin";
        }
        else
        {
            // 统计显著与否只说明“有偏倚”，没有客户精度要求就无法宣判合格/不合格。
            grade = GradeUncertain;
            reason = "accuracyRequirementMissing";
        }

        var statistics = new MetrologyStatistics(
            samples.Count, bias.Mean, bias.StdDev, values.Min(), values.Max(), values.Max() - values.Min(),
            Bias: bias.Bias, BiasPercent: Round(biasRatio), RepeatabilityStdDev: bias.StdDev,
            ExpandedUncertainty: Round(3 * bias.StdDev),
            Detail: $"参考值 {reference}；95% 置信区间 [{bias.CiLow}, {bias.CiHigh}]；t={bias.TValue}。");
        var claim = allowance is > 0 ? "Assessed" : "NotAssessed";
        return Finish(grade, reason, statistics, evidence, claim, request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateLinearity(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence)
    {
        var points = samples
            .Select(sample => (Reference: sample.Reference ?? request.ReferenceValue, Measured: sample.Value))
            .Where(point => point.Reference is { } value && double.IsFinite(value))
            .Select(point => (Reference: point.Reference!.Value, point.Measured))
            .ToArray();
        if (points.Length < 2)
            return Invalid("referenceMissing", evidence, "线性分析至少需要 2 个不同参考点（每条样本的 Reference 或试验 ReferenceValue）。");

        var linearity = MeasurementSystemAnalysis.Linearity(points);
        var grade = linearity.Verdict == "acceptable" ? GradePass : GradeFail;
        var reason = linearity.Verdict == "acceptable" ? "linearityAcceptable" : "linearityExceeded";
        var values = samples.Select(sample => sample.Value).ToArray();
        var statistics = new MetrologyStatistics(
            samples.Count, Round(values.Average()), Round(SampleStdDev(values)), Round(values.Min()), Round(values.Max()),
            Range: Round(values.Max() - values.Min()),
            Slope: linearity.Slope, RSquared: linearity.RSquared,
            Detail: $"截距 {linearity.Intercept}；线性 {linearity.Linearity}；判定 {linearity.Verdict}。");
        return Finish(grade, reason, statistics, evidence, "Assessed", request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateStability(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence)
    {
        var groups = samples
            .GroupBy(sample => string.IsNullOrWhiteSpace(sample.Load)
                ? sample.Trial?.ToString() ?? $"bucket-{sample.Index / 10}"
                : sample.Load!)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => (Period: group.Key, Values: (IReadOnlyList<double>)group.Select(sample => sample.Value).ToArray()))
            .ToArray();
        if (groups.Length < 2)
            return Invalid("stabilitySubgroupsMissing", evidence, "稳定性分析至少需要 2 个周期子组（用 Load 或 Trial 标记）。");

        var stability = MeasurementSystemAnalysis.Stability(groups);
        var grade = stability.OutOfControlSubgroups > 0 ? GradeFail : GradePass;
        var reason = stability.OutOfControlSubgroups > 0 ? "stabilityOutOfControl" : "stable";
        var values = samples.Select(sample => sample.Value).ToArray();
        var statistics = new MetrologyStatistics(
            samples.Count, Round(values.Average()), Round(SampleStdDev(values)), Round(values.Min()), Round(values.Max()),
            Range: Round(values.Max() - values.Min()),
            Slope: stability.SlopePerSubgroup,
            OutOfControlSubgroups: stability.OutOfControlSubgroups,
            Detail: $"子组 {stability.Subgroups}；控制带 [{stability.LowerControl}, {stability.UpperControl}]。");
        return Finish(grade, reason, statistics, evidence, "NotAssessed", request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateLoadingRepeatability(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence)
    {
        var loads = samples
            .GroupBy(sample => sample.Load ?? $"load-{sample.Trial ?? sample.Index}")
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => (IReadOnlyList<double>)group.Select(sample => sample.Value).ToArray())
            .ToArray();
        if (loads.Length < 2)
            return Invalid("loadCyclesMissing", evidence, "重新装夹测试至少需要 2 次装夹（用 Load 标记每次装夹）。");

        LoadingRepeatabilityResult loading;
        try
        {
            loading = MeasurementSystemAnalysis.LoadingRepeatability(loads);
        }
        catch (InvalidOperationException exception)
        {
            throw new ApiValidationException($"Loading repeatability data is invalid: {exception.Message}");
        }

        var allowance = request.Tolerance ?? request.AccuracyRequirement;
        var percentTolerance = allowance is > 0 ? loading.TotalStdDev * 6 / allowance.Value * 100 : (double?)null;
        string grade;
        string reason;
        if (percentTolerance is > 30)
        {
            grade = GradeFail;
            reason = "loadingToleranceConsumed";
        }
        else if (percentTolerance is > 10)
        {
            grade = GradeUncertain;
            reason = "loadingMarginal";
        }
        else if (percentTolerance is not null)
        {
            grade = GradePass;
            reason = "loadingAcceptable";
        }
        else
        {
            grade = GradeUncertain;
            reason = "accuracyRequirementMissing";
        }

        var values = samples.Select(sample => sample.Value).ToArray();
        var statistics = new MetrologyStatistics(
            samples.Count, Round(values.Average()), Round(SampleStdDev(values)), Round(values.Min()), Round(values.Max()),
            Range: Round(values.Max() - values.Min()),
            RepeatabilityStdDev: loading.WithinLoadStdDev, ExpandedUncertainty: loading.TotalStdDev,
            PercentTolerance: Round(percentTolerance),
            Detail: $"装夹内 SD={loading.WithinLoadStdDev}；装夹间 SD={loading.BetweenLoadStdDev}；总 SD={loading.TotalStdDev}。");
        var claim = percentTolerance is not null ? "Assessed" : "NotAssessed";
        return Finish(grade, reason, statistics, evidence, claim, request.AcquisitionMode);
    }

    private static MetrologyEvaluation Finish(
        string grade, string reason, MetrologyStatistics statistics, MetrologyEvidence evidence,
        string accuracyClaim, MetrologyAcquisitionMode mode)
    {
        // 采集证据不足：结果无效，绝不静默当成真实重复测量。
        if (evidence.Status is "Missing" or "Insufficient" or "Conflicted")
            return new MetrologyEvaluation(MetrologyStudyStatus.Invalid, GradeInvalid, EvidenceReason(evidence.Status), statistics, evidence, "NotAssessed");

        // 固定图像重复：只能证明算法重复性；即使统计表现很好，也不能给出完整的测量系统验收结论。
        if (mode == MetrologyAcquisitionMode.FixedImageRepeat && grade == GradePass)
        {
            grade = GradeUncertain;
            reason = "fixedImageOnly";
            accuracyClaim = "NotAssessed";
        }

        return new MetrologyEvaluation(MetrologyStudyStatus.Completed, grade, reason, statistics, evidence, accuracyClaim);
    }

    private static MetrologyEvidence AssessEvidence(MetrologyAcquisitionMode mode, IReadOnlyList<MetrologySample> samples)
    {
        var captureIds = samples
            .Where(sample => !string.IsNullOrWhiteSpace(sample.CaptureId))
            .Select(sample => sample.CaptureId!.Trim())
            .Distinct(StringComparer.Ordinal)
            .Count();
        var imageHashes = samples
            .Where(sample => !string.IsNullOrWhiteSpace(sample.ImageHash))
            .Select(sample => sample.ImageHash!.Trim())
            .Distinct(StringComparer.Ordinal)
            .Count();

        if (mode == MetrologyAcquisitionMode.FixedImageRepeat)
        {
            if (imageHashes > 1)
            {
                return new MetrologyEvidence(captureIds, imageHashes, false, "Conflicted",
                    "FixedImageRepeat 模式出现多个图像哈希：样本并非同一固定图像，采集方式声明与证据矛盾。");
            }
            return new MetrologyEvidence(captureIds, imageHashes, false, "FixedImageOnly",
                "固定图像重复计算：只反映算法重复性，不包含重新采集、对焦、装夹与温漂变异，不能作为 GR&R 或设备验收结论。");
        }

        var withCapture = samples.Count(sample => !string.IsNullOrWhiteSpace(sample.CaptureId));
        if (withCapture == 0)
        {
            return new MetrologyEvidence(captureIds, imageHashes, false, "Missing",
                "LiveReacquire 模式要求每个样本提供 captureId（真实采集编号）；缺失采集证据时结果无效。");
        }
        if (captureIds < samples.Count)
        {
            return new MetrologyEvidence(captureIds, imageHashes, false, "Insufficient",
                $"LiveReacquire 的采集证据不足：仅 {captureIds}/{samples.Count} 个唯一样本编号，存在复用同一采集冒充重复测量的风险。");
        }
        return new MetrologyEvidence(captureIds, imageHashes, true, "Proven",
            "每个样本都有唯一 captureId，真实重新采集证据成立。");
    }

    private static void ValidateSamples(IReadOnlyList<MetrologySample> samples)
    {
        if (samples.Count > MaxSamples)
            throw new ApiValidationException($"A metrology study supports at most {MaxSamples} samples per request.");
        if (samples.Any(sample => !double.IsFinite(sample.Value)))
            throw new ApiValidationException("All measurement values must be finite numbers.");
        if (samples.Select(sample => sample.Index).Distinct().Count() != samples.Count)
            throw new ApiValidationException("Sample indexes must be unique; duplicated indexes make the evidence untraceable.");
        if (samples.Any(sample => sample.Index < 0))
            throw new ApiValidationException("Sample indexes must be non-negative.");
        if (samples.Count is > 0 and < MinSamples)
            throw new ApiValidationException($"At least {MinSamples} samples are required to estimate repeatability.");
    }

    private static MetrologyEvaluation Invalid(string reasonCode, MetrologyEvidence evidence, string detail)
        => new(MetrologyStudyStatus.Invalid, GradeInvalid, reasonCode,
            new MetrologyStatistics(0, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, Detail: detail),
            evidence, "NotAssessed");

    private static string EvidenceReason(string status) => status switch
    {
        "Missing" => "acquisitionEvidenceMissing",
        "Insufficient" => "acquisitionEvidenceInsufficient",
        "Conflicted" => "acquisitionEvidenceConflict",
        _ => "acquisitionEvidenceInvalid"
    };

    private static (double Mean, double StdDev) MeanAndStdDev(IReadOnlyList<double> values)
        => (values.Average(), SampleStdDev(values));

    private static double SampleStdDev(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return 0;
        var mean = values.Average();
        return Math.Sqrt(values.Sum(value => (value - mean) * (value - mean)) / (values.Count - 1));
    }

    private static double? PercentOf(double? value, double? denominator)
        => value is { } number && denominator is > 0 ? Math.Abs(number) / denominator.Value * 100 : null;

    private static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 6) : value;

    private static double? Round(double? value) => value is { } number ? Round(number) : null;
}