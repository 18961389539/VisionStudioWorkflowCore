using System.Globalization;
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
        var unit = NormalizeUnit(request.Unit);
        var evidence = AssessEvidence(request.AcquisitionMode, samples);
        if (samples.Length == 0 && request.StudyType != MetrologyStudyType.UncertaintyBudget)
            return Invalid("noSamples", evidence, "至少需要 1 个样本；能力验证建议 25 个以上，1000 次连续测量也可直接导入。", unit);

        return request.StudyType switch
        {
            MetrologyStudyType.Repeatability => EvaluateRepeatability(request, samples, evidence, unit),
            MetrologyStudyType.GageRr => EvaluateGageRr(request, samples, evidence, unit),
            MetrologyStudyType.Bias => EvaluateBias(request, samples, evidence, unit),
            MetrologyStudyType.Linearity => EvaluateLinearity(request, samples, evidence, unit),
            MetrologyStudyType.Stability => EvaluateStability(request, samples, evidence, unit),
            MetrologyStudyType.LoadingRepeatability => EvaluateLoadingRepeatability(request, samples, evidence, unit),
            MetrologyStudyType.GaugeCapability => EvaluateGaugeCapability(request, samples, evidence, unit),
            MetrologyStudyType.ProcessCapability => EvaluateProcessCapability(request, samples, evidence, unit),
            MetrologyStudyType.UncertaintyBudget => EvaluateUncertaintyBudget(request, samples, evidence, unit),
            MetrologyStudyType.Guardband => EvaluateGuardbandStudy(request, samples, evidence, unit),
            _ => throw new ApiValidationException($"Unsupported metrology study type '{request.StudyType}'.")
        };
    }

    private static MetrologyEvaluation EvaluateRepeatability(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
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
            Detail: FormattableString.Invariant($"重复性：连续 {samples.Count} 次测量的样本标准差 s={Fmt(sd)}；扩展不确定度 U=3s={Fmt(expanded)}（覆盖因子 k=3，约 99.7%）；总误差=|偏倚|+3s={(totalError is null ? "未提供参考值" : Fmt(totalError.Value))}；公差占比=6s/公差×100={(percentTolerance is null ? "未提供公差" : Fmt(percentTolerance.Value) + "%")}。"),
            Unit: unit,
            CoverageFactor: 3);
        statistics = WithCharts(statistics, request, samples);
        return Finish(grade, reason, statistics, evidence, claim, request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateGageRr(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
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
        catch (InvalidOperationException ex)
        {
            throw new ApiValidationException($"GR&R data is invalid: {ex.Message}");
        }

        var values = samples.Select(sample => sample.Value).ToArray();
        // 公差占比口径（AIAG %Tolerance）：grr.Grr 为 6σ 研究变差（6·σ_GRR），公差占比 = 6σ_GRR / Tolerance × 100。
        // 注意与 %GRR（= 6σ_GRR / 6σ_TV × 100，研究变差占比）以及扩展不确定度（k·σ_GRR）区分。
        var percentTolerance = request.Tolerance is > 0 ? grr.Grr / request.Tolerance.Value * 100 : (double?)null;
        var resolution = MeasurementSystemAnalysis.Resolution(values, request.Tolerance is > 0 ? request.Tolerance : null);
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
        else if (grr.DistinctCategories < 5 || resolution.Verdict is "coarse" or "insufficient-resolution")
        {
            // 统计变差占比合格，但测量系统分辨能力不足（ndc<5 或 10% 分辨率法则不合格）不能判 Pass。
            grade = GradeUncertain;
            reason = "discriminationInsufficient";
        }
        else
        {
            grade = GradePass;
            reason = "grrAcceptable";
        }

        var k = grr.CoverageFactor;
        var toleranceText = percentTolerance is { } pt ? FormattableString.Invariant($"{pt:0.######}%") : "未提供公差";
        var detail = FormattableString.Invariant(
            $"ANOVA：{grr.Appraisers} 评价人 × {grr.Parts} 工件 × {grr.Trials} 重复；研究变差（6σ）：EV={grr.Repeatability:0.######}，AV={grr.Reproducibility:0.######}，GR&R={grr.Grr:0.######}，PV={grr.PartVariation:0.######}，TV={grr.TotalVariation:0.######}；GR&R 标准差 σ_GRR={grr.GrrStandardDeviation:0.######}；扩展不确定度 U=k·σ_GRR={grr.ExpandedUncertainty:0.######}（覆盖因子 k={k:0.##}，约 95%）；%GRR（研究变差占比）=6σ_GRR/TV×100={grr.PercentGrr:0.######}%；公差占比=6σ_GRR/公差×100={toleranceText}；%EV={grr.PercentEv:0.##}%，%AV={grr.PercentAv:0.##}%，%PV={grr.PercentPv:0.##}%；分辨类别 ndc={grr.DistinctCategories:0.##}；最小步进/分辨率={resolution.EstimatedResolution:0.######}（{resolution.Verdict}）。");
        var statistics = new MetrologyStatistics(
            samples.Count, Round(values.Average()), Round(SampleStdDev(values)), Round(values.Min()), Round(values.Max()),
            Range: Round(values.Max() - values.Min()),
            RepeatabilityStdDev: grr.RepeatabilityStdDev, ExpandedUncertainty: grr.ExpandedUncertainty,
            PercentTolerance: Round(percentTolerance),
            Grr: grr.Grr, PercentGrr: grr.PercentGrr, Reproducibility: grr.Reproducibility,
            DistinctCategories: grr.DistinctCategories,
            Detail: detail,
            Unit: unit,
            CoverageFactor: k,
            GrrStandardDeviation: grr.GrrStandardDeviation,
            ReproducibilityStdDev: grr.ReproducibilityStdDev,
            PercentEv: grr.PercentEv, PercentAv: grr.PercentAv, PercentPv: grr.PercentPv,
            MeasurementResolution: resolution.EstimatedResolution,
            ResolutionAdequate: resolution.Adequate,
            ResolutionVerdict: resolution.Verdict);
        statistics = WithCharts(statistics, request, samples);
        var claim = percentTolerance is not null ? "Assessed" : "NotAssessed";
        return Finish(grade, reason, statistics, evidence, claim, request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateBias(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
    {
        if (request.ReferenceValue is not { } reference)
            return Invalid("referenceMissing", evidence, "偏倚分析必须提供标准件参考值（ReferenceValue）。", unit);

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

        var expanded = Round(3 * bias.StdDev);
        var statistics = new MetrologyStatistics(
            samples.Count, bias.Mean, bias.StdDev, values.Min(), values.Max(), values.Max() - values.Min(),
            Bias: bias.Bias, BiasPercent: Round(biasRatio), RepeatabilityStdDev: bias.StdDev,
            ExpandedUncertainty: expanded,
            Detail: FormattableString.Invariant($"偏倚=实测均值−参考值；参考值 {Fmt(reference)}，偏倚 {Fmt(bias.Bias)}，标准差 {Fmt(bias.StdDev)}；95% 置信区间 [{Fmt(bias.CiLow)}, {Fmt(bias.CiHigh)}]（正态近似 z=1.96）；t={Fmt(bias.TValue)}；扩展不确定度 U=3s={Fmt(expanded)}（k=3）；偏倚/允许值×100={(biasRatio is null ? "未提供允许值" : Fmt(biasRatio.Value) + "%")}。"),
            Unit: unit,
            CoverageFactor: 3);
        statistics = WithCharts(statistics, request, samples);
        var claim = allowance is > 0 ? "Assessed" : "NotAssessed";
        return Finish(grade, reason, statistics, evidence, claim, request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateLinearity(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
    {
        var fallbackReference = request.ReferenceValue is { } requestReference && double.IsFinite(requestReference)
            ? requestReference
            : (double?)null;
        var points = new List<(double Reference, double Measured)>();
        var missingReference = 0;
        foreach (var sample in samples)
        {
            double? reference = sample.Reference is { } sampleReference && double.IsFinite(sampleReference)
                ? sampleReference
                : fallbackReference;
            if (reference is null)
            {
                missingReference++;
                continue;
            }
            points.Add((reference.Value, sample.Value));
        }

        if (points.Count < 2)
            return Invalid("referenceMissing", evidence,
                FormattableString.Invariant($"线性分析至少需要 2 个不同参考点（每条样本的 Reference 或试验 ReferenceValue）；当前有效参考点 {points.Count} 个，缺失参考值样本 {missingReference} 个。"), unit);

        var distinctReferences = points.Select(point => point.Reference).Distinct().Count();
        if (distinctReferences < 2)
            return Invalid("referenceDegenerate", evidence,
                FormattableString.Invariant($"线性分析明确拒绝退化输入：{points.Count} 个有效参考点仅覆盖 {distinctReferences} 个不同参考值（参考值全部相同，参考量程 0），斜率/线性/残差均不可估计；缺失参考值样本 {missingReference} 个。"), unit);

        var linearity = MeasurementSystemAnalysis.Linearity(points);
        var grade = linearity.Verdict == "acceptable" ? GradePass : GradeFail;
        var reason = linearity.Verdict == "acceptable" ? "linearityAcceptable" : "linearityExceeded";
        if (grade == GradePass && linearity.MinReplicates < 2)
        {
            // 每个参考值只测 1 次无法评估重复性/残差，不直接给 Pass。
            grade = GradeUncertain;
            reason = "linearityReplicatesInsufficient";
        }
        if (grade == GradePass && request.Tolerance is > 0 && linearity.ReferenceRange < request.Tolerance.Value)
        {
            // 参考点覆盖范围小于客户公差带时，回归结论不能外推到整个公差范围。
            grade = GradeUncertain;
            reason = "referenceCoverageInsufficient";
        }

        var values = samples.Select(sample => sample.Value).ToArray();
        var detail = FormattableString.Invariant(
            $"OLS 回归（实测值对参考值）：斜率={Fmt(linearity.Slope)}，截距={Fmt(linearity.Intercept)}，R²={Fmt(linearity.RSquared)}，线性=|斜率−1|×参考量程={Fmt(linearity.Linearity)}；斜率标准误={Fmt(linearity.SlopeStandardError)}，斜率 95% CI=[{Fmt(linearity.SlopeCiLow)}, {Fmt(linearity.SlopeCiHigh)}]；残差标准差={Fmt(linearity.ResidualStandardDeviation)}，最大|残差|={Fmt(linearity.MaxAbsResidual)}，平均偏倚={Fmt(linearity.MeanBias)}；有效点 {linearity.Points}，不同参考值 {linearity.DistinctReferences} 个，参考量程 {Fmt(linearity.ReferenceRange)}，每个参考值最少重复 {linearity.MinReplicates} 次，缺失参考值样本 {missingReference} 个；回归判定 {linearity.Verdict}。");
        var statistics = new MetrologyStatistics(
            samples.Count, Round(values.Average()), Round(SampleStdDev(values)), Round(values.Min()), Round(values.Max()),
            Range: Round(values.Max() - values.Min()),
            Slope: linearity.Slope, RSquared: linearity.RSquared,
            Detail: detail,
            Unit: unit,
            Intercept: linearity.Intercept,
            SlopeCiLow: NullIfNaN(linearity.SlopeCiLow),
            SlopeCiHigh: NullIfNaN(linearity.SlopeCiHigh),
            SlopeStandardError: NullIfNaN(linearity.SlopeStandardError),
            ResidualStandardDeviation: NullIfNaN(linearity.ResidualStandardDeviation),
            MaxAbsResidual: linearity.MaxAbsResidual,
            MeanBias: linearity.MeanBias,
            ReferenceRange: linearity.ReferenceRange,
            DistinctReferences: linearity.DistinctReferences,
            MissingReferenceSamples: missingReference,
            MinReplicatesPerReference: linearity.MinReplicates,
            LinearityReferences: linearity.ReferenceSummaries);
        statistics = WithCharts(statistics, request, samples);
        return Finish(grade, reason, statistics, evidence, "Assessed", request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateStability(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
    {
        // 8.1：周期排序优先使用实际采集时间 MeasuredAt，其次数值型周期编号，再次显式 PeriodOrder，最后输入顺序；
        // 绝不能按 Ordinal 字符串排序（1,10,11,12,2…），否则趋势斜率与控制带顺序全部失真。
        var ordered = MetrologyGrouping.OrderStabilityGroups(samples, request.PeriodOrder, out var basis);
        var groups = ordered
            .Select(group => (Period: group.Key, Values: (IReadOnlyList<double>)group.Samples.Select(sample => sample.Value).ToArray()))
            .ToArray();
        if (groups.Length < 2)
            return Invalid("stabilitySubgroupsMissing", evidence, "稳定性分析至少需要 2 个周期子组（用 Load 或 Trial 标记）。", unit);

        var stability = MeasurementSystemAnalysis.Stability(groups);
        var grade = stability.OutOfControlSubgroups > 0 ? GradeFail : GradePass;
        var reason = stability.OutOfControlSubgroups > 0 ? "stabilityOutOfControl" : "stable";
        var values = samples.Select(sample => sample.Value).ToArray();
        var periodOrder = ordered.Select(group => group.Key).ToArray();
        var statistics = new MetrologyStatistics(
            samples.Count, Round(values.Average()), Round(SampleStdDev(values)), Round(values.Min()), Round(values.Max()),
            Range: Round(values.Max() - values.Min()),
            Slope: stability.SlopePerSubgroup,
            OutOfControlSubgroups: stability.OutOfControlSubgroups,
            Detail: FormattableString.Invariant($"周期排序依据：{MetrologyGrouping.DescribeBasis(basis)}；周期顺序：{string.Join(" → ", periodOrder)}；子组 {stability.Subgroups}；总均值 {Fmt(stability.GrandMean)}；趋势斜率 {Fmt(stability.SlopePerSubgroup)}/子组；控制带 [{Fmt(stability.LowerControl)}, {Fmt(stability.UpperControl)}]（总均值±3σ，σ 为全部样本的样本标准差）；越限子组 {stability.OutOfControlSubgroups}。"),
            Unit: unit,
            OrderingBasis: basis,
            PeriodOrder: periodOrder);
        statistics = WithCharts(statistics, request, samples, ordered);
        return Finish(grade, reason, statistics, evidence, "NotAssessed", request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateLoadingRepeatability(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
    {
        var loadGroups = MetrologyGrouping.LoadGroups(samples);
        var loads = loadGroups
            .Select(group => (IReadOnlyList<double>)group.Samples.Select(sample => sample.Value).ToArray())
            .ToArray();
        if (loads.Length < 2)
            return Invalid("loadCyclesMissing", evidence, "重新装夹测试至少需要 2 次装夹（用 Load 标记每次装夹）。", unit);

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
        // 公差占比 = 6·s_total / 允许值 × 100（6σ 研究变差口径）；扩展不确定度 U = 3·s_total（k=3）。
        var percentTolerance = allowance is > 0 ? loading.TotalStdDev * 6 / allowance.Value * 100 : (double?)null;
        var expanded = 3 * loading.TotalStdDev;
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
        var toleranceText = percentTolerance is { } pt ? FormattableString.Invariant($"{pt:0.######}%") : "未提供允许值";
        var statistics = new MetrologyStatistics(
            samples.Count, Round(values.Average()), Round(SampleStdDev(values)), Round(values.Min()), Round(values.Max()),
            Range: Round(values.Max() - values.Min()),
            RepeatabilityStdDev: loading.WithinLoadStdDev, ExpandedUncertainty: Round(expanded),
            PercentTolerance: Round(percentTolerance),
            Detail: FormattableString.Invariant($"重复装夹方差分解：装夹内 SD={Fmt(loading.WithinLoadStdDev)}，装夹间 SD={Fmt(loading.BetweenLoadStdDev)}，总 SD=√(s_w²+s_b²)={Fmt(loading.TotalStdDev)}；公差占比=6·总SD/允许值×100={toleranceText}；扩展不确定度 U=3·总SD={Fmt(expanded)}（k=3）；装夹次数 {loading.Loads} × 每次重复 {loading.RepeatsPerLoad}。"),
            Unit: unit,
            CoverageFactor: 3);
        statistics = WithCharts(statistics, request, samples);
        var claim = percentTolerance is not null ? "Assessed" : "NotAssessed";
        return Finish(grade, reason, statistics, evidence, claim, request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateGaugeCapability(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
    {
        if (request.ReferenceValue is not { } reference || !double.IsFinite(reference))
            return Invalid("referenceMissing", evidence, "Cg/Cgk 量具能力分析必须提供标准件参考值 ReferenceValue。", unit);
        var tolerance = ResolveTolerance(request);
        if (tolerance is not > 0)
            return Invalid("toleranceMissing", evidence, "Cg/Cgk 量具能力分析必须提供公差 Tolerance（或上下限 LowerLimit/UpperLimit）。", unit);

        var values = samples.Select(sample => sample.Value).ToArray();
        var share = request.GaugeToleranceShare ?? 0.20;
        var sigmaSpan = request.GaugeStudySigma ?? 6.0;
        GaugeCapabilityResult gc;
        try
        {
            gc = MeasurementSystemAnalysis.GaugeCapability(values, reference, tolerance.Value, share, sigmaSpan);
        }
        catch (InvalidOperationException ex)
        {
            throw new ApiValidationException($"Gauge capability input is invalid: {ex.Message}");
        }

        var resolution = MeasurementSystemAnalysis.Resolution(values, tolerance.Value);
        var grade = !gc.Estimated
            ? (gc.Verdict == "out-of-spec" ? GradeFail : GradeUncertain)
            : gc.Verdict switch
            {
                "capable" => GradePass,
                "marginal" => GradeUncertain,
                _ => GradeFail
            };
        var reason = !gc.Estimated ? gc.Verdict : gc.Verdict switch
        {
            "capable" => "gaugeCapable",
            "marginal" => "gaugeMarginal",
            _ => "gaugeNotCapable"
        };

        var statistics = new MetrologyStatistics(
            samples.Count,
            gc.Mean,
            double.IsFinite(gc.StdDev) ? gc.StdDev : 0,
            Round(values.Min()),
            Round(values.Max()),
            Round(values.Max() - values.Min()),
            Bias: gc.Bias,
            BiasPercent: Round(PercentOf(gc.Bias, tolerance)),
            RepeatabilityStdDev: double.IsFinite(gc.StdDev) ? gc.StdDev : null,
            PercentTolerance: double.IsFinite(gc.StdDev) ? Round(sigmaSpan * gc.StdDev / tolerance.Value * 100.0) : null,
            Detail: FormattableString.Invariant(
                $"Type 1 量具能力（{share:P0} 公差 / {sigmaSpan:0}σ）：Cg={(double.IsFinite(gc.Cg) ? Fmt(gc.Cg) : "N/A")}，Cgk={(double.IsFinite(gc.Cgk) ? Fmt(gc.Cgk) : "N/A")}，偏倚={Fmt(gc.Bias)}，标准差={(double.IsFinite(gc.StdDev) ? Fmt(gc.StdDev) : "N/A")}；判定={gc.Verdict}。{(gc.Message is null ? "" : " " + gc.Message)}"),
            Unit: unit,
            MeasurementResolution: resolution.EstimatedResolution,
            ResolutionAdequate: resolution.Adequate,
            ResolutionVerdict: resolution.Verdict,
            Cg: NullIfNaN(gc.Cg),
            Cgk: NullIfNaN(gc.Cgk));
        statistics = WithCharts(statistics, request, samples);
        return Finish(grade, reason, statistics, evidence, "Assessed", request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateProcessCapability(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
    {
        if (!TryResolveLimits(request, out var lsl, out var usl))
            return Invalid("specLimitsMissing", evidence, "Cp/Cpk 过程能力分析必须提供规格下限 LowerLimit 与规格上限 UpperLimit（或 ReferenceValue + Tolerance）。", unit);

        var values = samples.Select(sample => sample.Value).ToArray();
        CapabilityResult cap;
        try
        {
            cap = MeasurementSystemAnalysis.Capability(values, lsl, usl);
        }
        catch (InvalidOperationException ex)
        {
            throw new ApiValidationException($"Process capability input is invalid: {ex.Message}");
        }

        var resolution = MeasurementSystemAnalysis.Resolution(values, usl - lsl);
        var grade = !cap.Estimated
            ? (cap.Verdict == "out-of-spec" ? GradeFail : GradeUncertain)
            : cap.Verdict switch
            {
                "capable" => GradePass,
                "marginal" => GradeUncertain,
                _ => GradeFail
            };
        var reason = !cap.Estimated ? cap.Verdict : cap.Verdict switch
        {
            "capable" => "processCapable",
            "marginal" => "processMarginal",
            _ => "processNotCapable"
        };

        var statistics = new MetrologyStatistics(
            samples.Count,
            cap.Mean,
            double.IsFinite(cap.StdDev) ? cap.StdDev : 0,
            Round(values.Min()),
            Round(values.Max()),
            Round(values.Max() - values.Min()),
            Bias: request.ReferenceValue is { } refVal ? Round(cap.Mean - refVal) : null,
            PercentTolerance: double.IsFinite(cap.StdDev) ? Round(6 * cap.StdDev / (usl - lsl) * 100.0) : null,
            Detail: FormattableString.Invariant(
                $"过程能力（LSL={Fmt(lsl)}, USL={Fmt(usl)}）：Cp={(double.IsFinite(cap.Cp) ? Fmt(cap.Cp) : "N/A")}，Cpk={(double.IsFinite(cap.Cpk) ? Fmt(cap.Cpk) : "N/A")}，Cpu={(double.IsFinite(cap.Cpu) ? Fmt(cap.Cpu) : "N/A")}，Cpl={(double.IsFinite(cap.Cpl) ? Fmt(cap.Cpl) : "N/A")}；判定={cap.Verdict}。{(cap.Message is null ? "" : " " + cap.Message)}"),
            Unit: unit,
            MeasurementResolution: resolution.EstimatedResolution,
            ResolutionAdequate: resolution.Adequate,
            ResolutionVerdict: resolution.Verdict,
            Cp: NullIfNaN(cap.Cp),
            Cpk: NullIfNaN(cap.Cpk),
            Cpu: NullIfNaN(cap.Cpu),
            Cpl: NullIfNaN(cap.Cpl));
        statistics = WithCharts(statistics, request, samples);
        return Finish(grade, reason, statistics, evidence, "Assessed", request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateUncertaintyBudget(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
    {
        var components = new List<UncertaintyBudgetComponentInput>(request.UncertaintyComponents ?? []);
        var values = samples.Select(sample => sample.Value).ToArray();
        if (values.Length >= 2 && !components.Any(c =>
                string.Equals(c.Category?.Trim(), "TypeA", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Category?.Trim(), "A", StringComparison.OrdinalIgnoreCase)))
        {
            var (_, sd) = MeanAndStdDev(values);
            components.Insert(0, new UncertaintyBudgetComponentInput(
                "重复性 (Type A)",
                "TypeA",
                UncertaintyDistribution.Normal,
                sd / Math.Sqrt(values.Length),
                1.0,
                values.Length - 1));
        }

        if (components.Count == 0)
            return Invalid("budgetComponentsMissing", evidence, "测量不确定度预算至少需要 1 个不确定度分量，或提供 ≥2 个重复测量样本以自动生成 Type A 分量。", unit);

        UncertaintyBudgetResult budget;
        try
        {
            budget = MeasurementSystemAnalysis.UncertaintyBudget(components, request.CoverageFactor);
        }
        catch (InvalidOperationException ex)
        {
            throw new ApiValidationException($"Uncertainty budget input is invalid: {ex.Message}");
        }

        var (mean, stdDev) = values.Length > 0 ? MeanAndStdDev(values) : (0d, 0d);
        var min = values.Length > 0 ? values.Min() : 0d;
        var max = values.Length > 0 ? values.Max() : 0d;
        var tolerance = ResolveTolerance(request);
        var percentTolerance = tolerance is > 0 ? (2.0 * budget.ExpandedUncertainty) / tolerance.Value * 100.0 : (double?)null;

        string grade;
        string reason;
        string claim;
        if (request.AccuracyRequirement is > 0)
        {
            claim = "Assessed";
            if (budget.ExpandedUncertainty <= request.AccuracyRequirement.Value)
            {
                grade = GradePass;
                reason = "uncertaintyWithinRequirement";
            }
            else
            {
                grade = GradeFail;
                reason = "uncertaintyExceeded";
            }
        }
        else if (percentTolerance is not null)
        {
            claim = "Assessed";
            grade = percentTolerance <= 25.0 ? GradePass : percentTolerance <= 33.3 ? GradeUncertain : GradeFail;
            reason = percentTolerance <= 25.0 ? "turAdequate" : percentTolerance <= 33.3 ? "turMarginal" : "turInsufficient";
        }
        else
        {
            claim = "NotAssessed";
            grade = GradeUncertain;
            reason = "accuracyRequirementMissing";
        }

        var effDf = double.IsFinite(budget.EffectiveDegreesOfFreedom) ? Fmt(budget.EffectiveDegreesOfFreedom) : "∞";
        var statistics = new MetrologyStatistics(
            samples.Count,
            Round(mean),
            Round(stdDev),
            Round(min),
            Round(max),
            Round(max - min),
            ExpandedUncertainty: budget.ExpandedUncertainty,
            PercentTolerance: Round(percentTolerance),
            Detail: FormattableString.Invariant(
                $"GUM 不确定度预算（{budget.Components.Count} 个分量）：合成标准不确定度 u_c={Fmt(budget.CombinedStandardUncertainty)}，有效自由度 ν_eff={effDf}，包含因子 k={Fmt(budget.CoverageFactor)}，扩展不确定度 U={Fmt(budget.ExpandedUncertainty)}；Type A 占比 {Fmt(budget.TypeAVariancePercent)}%，Type B 占比 {Fmt(budget.TypeBVariancePercent)}%。"),
            Unit: unit,
            CoverageFactor: budget.CoverageFactor,
            CombinedUncertainty: budget.CombinedStandardUncertainty,
            EffectiveDegreesOfFreedom: NullIfNaN(double.IsFinite(budget.EffectiveDegreesOfFreedom) ? budget.EffectiveDegreesOfFreedom : double.NaN),
            TypeAVariancePercent: budget.TypeAVariancePercent,
            TypeBVariancePercent: budget.TypeBVariancePercent,
            UncertaintyComponents: budget.Components);
        statistics = WithCharts(statistics, request, samples);

        if (samples.Count == 0)
            return new MetrologyEvaluation(MetrologyStudyStatus.Completed, grade, reason, statistics, evidence, claim);

        return Finish(grade, reason, statistics, evidence, claim, request.AcquisitionMode);
    }

    private static MetrologyEvaluation EvaluateGuardbandStudy(
        MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples, MetrologyEvidence evidence, string unit)
    {
        if (!TryResolveLimits(request, out var lsl, out var usl))
            return Invalid("specLimitsMissing", evidence, "临界尺寸保护带判定必须提供规格下限 LowerLimit 与规格上限 UpperLimit（或 ReferenceValue + Tolerance）。", unit);

        var values = samples.Select(sample => sample.Value).ToArray();
        var (mean, sd) = MeanAndStdDev(values);

        double? expanded = request.ExpandedUncertainty;
        double? coverage = request.CoverageFactor;
        if (expanded is null && request.UncertaintyComponents is { Count: > 0 })
        {
            var budget = MeasurementSystemAnalysis.UncertaintyBudget(request.UncertaintyComponents, request.CoverageFactor);
            expanded = budget.ExpandedUncertainty;
            coverage = budget.CoverageFactor;
        }
        else if (expanded is null)
        {
            coverage ??= 2.0;
            expanded = coverage.Value * sd;
        }

        var rule = request.GuardbandRule ?? GuardbandRule.Iso14253_1;
        var multiplier = request.GuardbandMultiplier ?? 1.0;

        GuardbandResult gb;
        try
        {
            gb = MeasurementSystemAnalysis.EvaluateGuardbandBatch(values, lsl, usl, expanded.Value, rule, multiplier);
        }
        catch (InvalidOperationException ex)
        {
            throw new ApiValidationException($"Guardband input is invalid: {ex.Message}");
        }

        var grade = gb.Verdict switch
        {
            "Conformant" => GradePass,
            "NonConformant" => GradeFail,
            _ => GradeUncertain
        };
        var reason = gb.Verdict switch
        {
            "Conformant" => "guardbandConformant",
            "NonConformant" => "guardbandNonConformant",
            _ => "guardbandReview"
        };

        var turText = double.IsFinite(gb.Tur) ? Fmt(gb.Tur) : "∞";
        var statistics = new MetrologyStatistics(
            samples.Count,
            Round(mean),
            Round(sd),
            Round(values.Min()),
            Round(values.Max()),
            Round(values.Max() - values.Min()),
            ExpandedUncertainty: gb.ExpandedUncertainty,
            PercentTolerance: Round((2.0 * gb.ExpandedUncertainty) / (usl - lsl) * 100.0),
            Detail: FormattableString.Invariant(
                $"临界尺寸保护带判定（{gb.Rule}，倍率 {Fmt(gb.Multiplier)}）：规格 [{Fmt(lsl)}, {Fmt(usl)}]，扩展不确定度 U={Fmt(gb.ExpandedUncertainty)}，保护带宽度 g={Fmt(gb.GuardbandWidth)}，接收限 [{Fmt(gb.AcceptanceLower)}, {Fmt(gb.AcceptanceUpper)}]，TUR={turText}；合格 {gb.ConformantCount} / 待复核 {gb.ReviewCount} / 不合格 {gb.NonConformantCount}。"),
            Unit: unit,
            CoverageFactor: coverage,
            AcceptanceLower: gb.AcceptanceLower,
            AcceptanceUpper: gb.AcceptanceUpper,
            RejectionLower: gb.RejectionLower,
            RejectionUpper: gb.RejectionUpper,
            GuardbandWidth: gb.GuardbandWidth,
            Tur: double.IsFinite(gb.Tur) ? gb.Tur : null,
            GuardbandVerdict: gb.Verdict,
            ConformantCount: gb.ConformantCount,
            ReviewCount: gb.ReviewCount,
            NonConformantCount: gb.NonConformantCount);
        statistics = WithCharts(statistics, request, samples);
        return Finish(grade, reason, statistics, evidence, "Assessed", request.AcquisitionMode);
    }

    private static double? ResolveTolerance(MetrologyStudyRequest request)
    {
        if (request.Tolerance is > 0) return request.Tolerance.Value;
        if (request.LowerLimit is { } lsl && request.UpperLimit is { } usl
            && double.IsFinite(lsl) && double.IsFinite(usl) && usl > lsl)
            return usl - lsl;
        return null;
    }

    private static bool TryResolveLimits(MetrologyStudyRequest request, out double lsl, out double usl)
    {
        if (request.LowerLimit is { } lower && request.UpperLimit is { } upper
            && double.IsFinite(lower) && double.IsFinite(upper) && upper > lower)
        {
            lsl = lower;
            usl = upper;
            return true;
        }
        if (request.ReferenceValue is { } reference && request.Tolerance is > 0
            && double.IsFinite(reference) && double.IsFinite(request.Tolerance.Value))
        {
            var half = request.Tolerance.Value / 2.0;
            lsl = reference - half;
            usl = reference + half;
            return true;
        }
        lsl = 0;
        usl = 0;
        return false;
    }

    private static MetrologyEvaluation Finish(
        string grade, string reason, MetrologyStatistics statistics, MetrologyEvidence evidence,
        string accuracyClaim, MetrologyAcquisitionMode mode)
    {
        // 采集证据不足：结果无效，绝不静默当成真实重复测量。
        if (evidence.Status is "Missing" or "Insufficient" or "Conflicted")
            return new MetrologyEvaluation(MetrologyStudyStatus.Invalid, GradeInvalid, EvidenceReason(evidence.Status), statistics, evidence, "NotAssessed");

        // 固定图像重复：只能证明算法重复性，不包含重新采集/对焦/装夹/温漂变异。
        // 因此无论统计结果如何都不做精度声明（NotAssessed），且绝不允许判 Pass 成为完整设备精度验收。
        if (mode == MetrologyAcquisitionMode.FixedImageRepeat)
        {
            accuracyClaim = "NotAssessed";
            if (grade == GradePass)
            {
                grade = GradeUncertain;
                reason = "fixedImageOnly";
            }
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

    private static MetrologyEvaluation Invalid(string reasonCode, MetrologyEvidence evidence, string detail, string unit)
        => new(MetrologyStudyStatus.Invalid, GradeInvalid, reasonCode,
            new MetrologyStatistics(0, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, Detail: detail, Unit: unit),
            evidence, "NotAssessed");

    private static string NormalizeUnit(string? unit)
    {
        var trimmed = unit?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return "未指定";
        if (trimmed.Length > 24)
            throw new ApiValidationException("Measurement unit must be at most 24 characters.");
        return trimmed;
    }

    private static MetrologyStatistics WithCharts(
        MetrologyStatistics statistics, MetrologyStudyRequest request, IReadOnlyList<MetrologySample> samples,
        IReadOnlyList<MetrologyGrouping.PeriodGroup>? periodGroups = null)
        => statistics with
        {
            Charts = MetrologyCharts.Build(request.StudyType, samples, statistics, request.Tolerance,
                request.ReferenceValue, periodGroups)
        };

    private static string Fmt(double value)
        => double.IsFinite(value) ? value.ToString("0.######", CultureInfo.InvariantCulture) : "—";

    private static double? NullIfNaN(double value)
        => double.IsFinite(value) ? Math.Round(value, 6) : null;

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