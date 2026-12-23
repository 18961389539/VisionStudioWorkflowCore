namespace VisionStudio.Engine.Measurements;

/// <summary>一次 GR&amp;R 试验记录：评价人 × 零件 × 重复(trial) 的测量值。</summary>
public sealed record GrrMeasurement(string Appraiser, string Part, int Trial, double Value);

/// <summary>
/// GR&amp;R（量具重复性与再现性，ANOVA 法）结果。
/// <para>
/// 口径区分（AIAG ANOVA 法）：
/// <list type="bullet">
/// <item><see cref="Repeatability"/>/<see cref="Reproducibility"/>/<see cref="Grr"/>/<see cref="PartVariation"/>/<see cref="TotalVariation"/>
/// 均为 6σ 研究变差（Study Variation）；例如 <see cref="Grr"/> = 6·σ_GRR。</item>
/// <item><see cref="GrrStandardDeviation"/>、<see cref="RepeatabilityStdDev"/>、<see cref="ReproducibilityStdDev"/> 为标准差（1σ）口径。</item>
/// <item><see cref="ExpandedUncertainty"/> = <see cref="CoverageFactor"/> × σ_GRR（覆盖因子 k=2，约 95%）。</item>
/// <item><see cref="PercentGrr"/> = 6σ_GRR / 6σ_Total × 100（%Study Variation）；公差占比由上层用 6σ_GRR / Tolerance × 100 计算。</item>
/// <item><see cref="DistinctCategories"/> 为测量系统分辨类别数 ndc = 1.41·PV/GRR；零 GR&amp;R 且有零件变差时记为 999999（视为无穷）。</item>
/// </list>
/// </para>
/// </summary>
public sealed record GrrResult(
    int Appraisers,
    int Parts,
    int Trials,
    double Repeatability,
    double Reproducibility,
    double Grr,
    double PartVariation,
    double TotalVariation,
    double PercentEv,
    double PercentAv,
    double PercentGrr,
    double PercentPv,
    double DistinctCategories,
    string Verdict,
    double GrrStandardDeviation = 0,
    double RepeatabilityStdDev = 0,
    double ReproducibilityStdDev = 0,
    double ExpandedUncertainty = 0,
    double CoverageFactor = 2);

/// <summary>偏倚分析结果。</summary>
public sealed record BiasResult(
    int Samples,
    double Reference,
    double Mean,
    double StdDev,
    double Bias,
    double BiasPercent,
    double TValue,
    double CiLow,
    double CiHigh,
    bool Significant);

/// <summary>线性分析中单个参考值分组的汇总：重复次数、均值、平均偏倚与组内标准差。</summary>
public sealed record LinearityReferenceSummary(
    double Reference,
    int Replicates,
    double MeanMeasured,
    double MeanBias,
    double StdDev);

/// <summary>
/// 线性分析结果（实测值对参考值的一元普通最小二乘回归）。
/// <para>
/// <see cref="ResidualStandardDeviation"/>、<see cref="SlopeStandardError"/>、<see cref="SlopeCiLow"/>/<see cref="SlopeCiHigh"/>
/// 在点数 n ≤ 2 时不可估计，返回 <see cref="double.NaN"/>；n &gt; 2 时按自由度 n−2 与 t 分布 95% 双侧临界值计算。
/// 参考值全部相同时 <see cref="Verdict"/> = "not-estimable"（退化为不可估计，不谎报 acceptable）。
/// </para>
/// </summary>
public sealed record LinearityResult(
    int Points,
    double Slope,
    double Intercept,
    double RSquared,
    double Linearity,
    string Verdict,
    double MeanBias = 0,
    double ResidualStandardDeviation = double.NaN,
    double MaxAbsResidual = 0,
    double SlopeStandardError = double.NaN,
    double SlopeCiLow = double.NaN,
    double SlopeCiHigh = double.NaN,
    double ReferenceRange = 0,
    int DistinctReferences = 0,
    int MinReplicates = 0,
    IReadOnlyList<LinearityReferenceSummary>? ReferenceSummaries = null);

/// <summary>稳定性分析结果（按周期子组的趋势与均值±3σ 控制带）。</summary>
public sealed record StabilityResult(
    int Subgroups,
    double GrandMean,
    double SlopePerSubgroup,
    double UpperControl,
    double LowerControl,
    int OutOfControlSubgroups);

/// <summary>
/// 过程能力结果（Cp/Cpk 及单侧 Cpu/Cpl）。
/// <para>
/// <see cref="Estimated"/>=false 表示能力指数不可估计（零方差且均值超差、零方差且均值合格、样本不足或数据无效），
/// 此时 Cp/Cpu/Cpl/Cpk 为 <see cref="double.NaN"/>，绝不能当作"合格"。<see cref="Verdict"/> 给出稳定原因：
/// capable/marginal/not-capable/out-of-spec/not-estimable/insufficient-samples/invalid-data。
/// </para>
/// </summary>
public sealed record CapabilityResult(
    int Samples,
    double Mean,
    double StdDev,
    double Lsl,
    double Usl,
    double Cp,
    double Cpk,
    double Cpu,
    double Cpl,
    string Verdict,
    bool Estimated = true,
    bool InSpec = true,
    bool ResolutionRisk = false,
    string? Message = null);

/// <summary>测量系统分辨率检查结果：可观测到的最小步进与"10% 法则"判定。</summary>
public sealed record ResolutionResult(
    int Samples,
    int DistinctValues,
    double EstimatedResolution,
    bool Adequate,
    string Verdict,
    string Message);

/// <summary>工装重复装夹误差分析结果：同一零件多次装夹/松开后的重复性。</summary>
public sealed record LoadingRepeatabilityResult(
    int Loads,
    int RepeatsPerLoad,
    double WithinLoadStdDev,
    double BetweenLoadStdDev,
    double TotalStdDev,
    string Verdict);

/// <summary>Type 1 量具能力分析结果（Cg / Cgk）。</summary>
public sealed record GaugeCapabilityResult(
    int Samples,
    double Reference,
    double Tolerance,
    double ToleranceShare,
    double SigmaSpan,
    double Mean,
    double StdDev,
    double Bias,
    double Cg,
    double Cgk,
    string Verdict,
    bool Estimated = true,
    bool ResolutionRisk = false,
    string? Message = null);

/// <summary>不确定度分量概率分布。</summary>
public enum UncertaintyDistribution
{
    Normal,
    Rectangular,
    Triangular,
    UShaped
}

/// <summary>GUM 不确定度预算单条分量输入。</summary>
public sealed record UncertaintyBudgetComponentInput(
    string Name,
    string Category,
    UncertaintyDistribution Distribution,
    double HalfWidthOrStdDev,
    double SensitivityCoefficient = 1.0,
    double? DegreesOfFreedom = null,
    double Divisor = 0);

/// <summary>GUM 不确定度预算单条分量计算结果。</summary>
public sealed record UncertaintyBudgetComponentResult(
    string Name,
    string Category,
    UncertaintyDistribution Distribution,
    double HalfWidthOrStdDev,
    double Divisor,
    double SensitivityCoefficient,
    double StandardUncertainty,
    double VarianceContribution,
    double ContributionPercent,
    double? DegreesOfFreedom);

/// <summary>GUM 测量不确定度预算汇总结果。</summary>
public sealed record UncertaintyBudgetResult(
    double CombinedStandardUncertainty,
    double EffectiveDegreesOfFreedom,
    double CoverageFactor,
    double ExpandedUncertainty,
    double TypeAVariancePercent,
    double TypeBVariancePercent,
    IReadOnlyList<UncertaintyBudgetComponentResult> Components);

/// <summary>临界尺寸保护带判定规范。</summary>
public enum GuardbandRule
{
    Iso14253_1,
    AsmeB89_7_3_1,
    IlacG8,
    SimpleAcceptance,
    CustomMultiplier
}

/// <summary>临界尺寸保护带判定结果。</summary>
public sealed record GuardbandResult(
    double Lsl,
    double Usl,
    double ExpandedUncertainty,
    GuardbandRule Rule,
    double Multiplier,
    double GuardbandWidth,
    double AcceptanceLower,
    double AcceptanceUpper,
    double RejectionLower,
    double RejectionUpper,
    double Tur,
    double? Measurement = null,
    string? Verdict = null,
    int TotalSamples = 0,
    int ConformantCount = 0,
    int ReviewCount = 0,
    int NonConformantCount = 0);

/// <summary>一份测量系统分析报告，可渲染为 Markdown 用于“自动生成测量验证报告”。</summary>
public sealed record MsaReport(
    string Title,
    DateTimeOffset GeneratedAtUtc,
    GrrResult? Grr = null,
    BiasResult? Bias = null,
    LinearityResult? Linearity = null,
    StabilityResult? Stability = null,
    CapabilityResult? Capability = null,
    string? Notes = null,
    ResolutionResult? Resolution = null,
    LoadingRepeatabilityResult? LoadingRepeatability = null,
    GaugeCapabilityResult? GaugeCapability = null,
    UncertaintyBudgetResult? UncertaintyBudget = null,
    GuardbandResult? Guardband = null);

/// <summary>
/// 独立 MSA（测量系统分析）模块：重复性/再现性/GR&amp;R、偏倚、线性、稳定性、Cp/Cpk、
/// 测量系统分辨率、工装重复装夹误差与报告生成。
/// 纯统计实现、无原生依赖，供汽车零部件/精密加工/连接器等客户做量具验收。
/// </summary>
public static class MeasurementSystemAnalysis
{
    /// <summary>GR&amp;R 判定阈值（AIAG）：%GRR &lt; 10% 可接受，10~30% 有条件接受，&gt; 30% 不可接受。</summary>
    public static GrrResult Grr(IReadOnlyList<GrrMeasurement> data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var appraisers = data.Select(m => m.Appraiser).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var parts = data.Select(m => m.Part).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (appraisers.Length < 2 || parts.Length < 2)
            throw new InvalidOperationException("GR&R requires at least 2 appraisers and 2 parts.");
        var trials = data.Select(m => m.Trial).Distinct().Count();
        if (trials < 2) throw new InvalidOperationException("GR&R requires at least 2 trials (replicates).");
        if (data.Any(m => !double.IsFinite(m.Value)))
            throw new InvalidOperationException("GR&R requires finite measurement values.");

        var a = appraisers.Length; var n = parts.Length; var r = trials;
        var cells = new Dictionary<(string Part, string Appraiser), double[]>();
        foreach (var part in parts)
        foreach (var appraiser in appraisers)
        {
            var values = data.Where(m => m.Part == part && m.Appraiser == appraiser).Select(m => m.Value).OrderBy(v => v).ToArray();
            if (values.Length != r)
                throw new InvalidOperationException("GR&R data must be balanced: every part/appraiser cell needs exactly the same number of trials.");
            cells[(part, appraiser)] = values;
        }

        var grand = data.Average(m => m.Value);
        double PartMean(string part) => appraisers.Average(app => cells[(part, app)].Average());
        double AppraiserMean(string appraiser) => parts.Average(part => cells[(part, appraiser)].Average());

        double ssPart = 0, ssAppr = 0, ssInter = 0, ssTotal = 0;
        foreach (var m in data) ssTotal += (m.Value - grand) * (m.Value - grand);
        foreach (var part in parts) { var d = PartMean(part) - grand; ssPart += a * r * d * d; }
        foreach (var app in appraisers) { var d = AppraiserMean(app) - grand; ssAppr += n * r * d * d; }
        foreach (var part in parts)
        foreach (var app in appraisers)
        {
            var expected = PartMean(part) + AppraiserMean(app) - grand;
            ssInter += r * (cells[(part, app)].Average() - expected) * (cells[(part, app)].Average() - expected);
        }
        var ssError = ssTotal - ssPart - ssAppr - ssInter;
        if (ssError < 0) ssError = 0;

        var dfAppr = a - 1; var dfPart = n - 1; var dfInter = (a - 1) * (n - 1); var dfError = a * n * (r - 1);
        var msAppr = ssAppr / dfAppr; var msPart = ssPart / dfPart;
        var msInter = dfInter > 0 ? ssInter / dfInter : 0; var msError = dfError > 0 ? ssError / dfError : 0;

        var varError = msError;
        var varInter = Math.Max(0, (msInter - msError) / r);
        var varAppr = Math.Max(0, (msAppr - msInter) / (n * r));
        var varPart = Math.Max(0, (msPart - msInter) / (a * r));

        // 标准差（1σ）口径：σ_e=√varError，σ_a=√(varAppr+varInter)，σ_GRR=√(varError+varAppr+varInter)。
        var sigmaError = Math.Sqrt(varError);
        var sigmaAppr = Math.Sqrt(varAppr + varInter);
        var sigmaGrr = Math.Sqrt(varError + varAppr + varInter);
        var sigmaPart = Math.Sqrt(varPart);
        // 研究变差（6σ）口径：EV/AV/GRR/PV/TV 均为 6σ。
        var ev = 6 * sigmaError;
        var av = 6 * sigmaAppr;
        var grr = 6 * sigmaGrr;
        var pv = 6 * sigmaPart;
        var tv = Math.Sqrt(grr * grr + pv * pv);
        var pctGrr = tv <= 0 ? 0 : grr / tv * 100;
        // AIAG ndc = 1.41·PV/GRR = 1.41·σ_part/σ_GRR；零 GR&R 且存在零件变差时视为无穷（JSON 安全哨兵 999999）。
        const double zeroGrrNdcSentinel = 999999;
        var ndc = sigmaGrr <= 0 ? (sigmaPart <= 0 ? 0 : zeroGrrNdcSentinel) : 1.41 * sigmaPart / sigmaGrr;
        // 扩展不确定度：标准不确定度取 σ_GRR，覆盖因子 k=2（约 95%），U = k·σ_GRR。
        const double coverageFactor = 2;

        return new GrrResult(a, n, r,
            Round(ev), Round(av), Round(grr), Round(pv), Round(tv),
            Round(tv <= 0 ? 0 : ev / tv * 100),
            Round(tv <= 0 ? 0 : av / tv * 100),
            Round(pctGrr),
            Round(tv <= 0 ? 0 : pv / tv * 100),
            Round(ndc),
            Verdict(pctGrr),
            GrrStandardDeviation: Round(sigmaGrr),
            RepeatabilityStdDev: Round(sigmaError),
            ReproducibilityStdDev: Round(sigmaAppr),
            ExpandedUncertainty: Round(coverageFactor * sigmaGrr),
            CoverageFactor: coverageFactor);
    }

    /// <summary>偏倚分析：测量序列相对参考（真值）的系统偏差，t 统计量用正态近似给出 95% 置信区间。</summary>
    public static BiasResult Bias(IReadOnlyList<double> measurements, double reference, double? tolerance = null)
    {
        ArgumentNullException.ThrowIfNull(measurements);
        if (measurements.Count < 2) throw new InvalidOperationException("Bias analysis requires at least 2 measurements.");
        if (!double.IsFinite(reference)) throw new InvalidOperationException("Bias analysis requires a finite reference value.");
        if (tolerance is { } tol && !double.IsFinite(tol)) throw new InvalidOperationException("Bias analysis tolerance must be finite when provided.");
        if (measurements.Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException("Bias analysis requires finite measurement values.");

        var mean = measurements.Average();
        var sd = SampleStdDev(measurements);
        var bias = mean - reference;
        var se = sd / Math.Sqrt(measurements.Count);
        var t = se <= 0 ? (Math.Abs(bias) <= 1e-12 ? 0 : double.PositiveInfinity) : bias / se;
        const double z = 1.959963984540054; // 95% 双侧
        var half = z * se;
        var significant = se <= 0 ? Math.Abs(bias) > 1e-12 : Math.Abs(t) > z;
        return new BiasResult(measurements.Count, reference, Round(mean), Round(sd), Round(bias),
            Round(tolerance is > 0 ? bias / tolerance.Value * 100 : 0), Round(t), Round(bias - half), Round(bias + half), significant);
    }

    /// <summary>线性分析：对 (参考值, 实测值) 做一元回归，给出斜率/截距/R² 与线性指标。</summary>
    public static LinearityResult Linearity(IReadOnlyList<(double Reference, double Measured)> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count < 2) throw new InvalidOperationException("Linearity analysis requires at least 2 points.");
        if (samples.Any(s => !double.IsFinite(s.Reference) || !double.IsFinite(s.Measured)))
            throw new InvalidOperationException("Linearity analysis requires finite reference and measured values.");

        var n = samples.Count;
        var meanX = samples.Average(s => s.Reference);
        var meanY = samples.Average(s => s.Measured);
        double sxx = 0, sxy = 0, syy = 0;
        foreach (var (x, y) in samples)
        {
            sxx += (x - meanX) * (x - meanX);
            sxy += (x - meanX) * (y - meanY);
            syy += (y - meanY) * (y - meanY);
        }

        // 每个参考值的重复次数、均值、平均偏倚与组内标准差；按参考值升序输出。
        var referenceSummaries = samples
            .GroupBy(s => s.Reference)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var measured = g.Select(s => s.Measured).ToArray();
                var meanMeasured = measured.Average();
                return new LinearityReferenceSummary(
                    Round(g.Key), measured.Length, Round(meanMeasured),
                    Round(meanMeasured - g.Key), Round(SampleStdDev(measured)));
            })
            .ToArray();
        var distinctReferences = referenceSummaries.Length;
        var minReplicates = referenceSummaries.Min(summary => summary.Replicates);
        var referenceRange = samples.Max(s => s.Reference) - samples.Min(s => s.Reference);
        var meanBias = samples.Average(s => s.Measured - s.Reference);

        // 参考值全部相同（sxx=0）时斜率/线性不可估计，不能谎报 acceptable；仍如实报告分组与偏倚。
        if (sxx <= 0 || distinctReferences < 2)
            return new LinearityResult(
                n, 0, Round(meanY), double.NaN, double.NaN, "not-estimable",
                Round(meanBias), double.NaN, 0, double.NaN, double.NaN, double.NaN,
                Round(referenceRange), distinctReferences, minReplicates, referenceSummaries);

        var slope = sxy / sxx;
        var intercept = meanY - slope * meanX;
        var r2 = syy <= 0 ? 1 : sxy * sxy / (sxx * syy);
        // 线性 = 斜率相对参考量程的偏差幅度，越接近 0 越线性。
        var range = referenceRange;
        var linearity = Math.Abs(slope - 1) * range;

        // 拟合残差与斜率区间：残差 r_i = y_i − (截距 + 斜率·x_i)。
        double sse = 0, maxAbsResidual = 0;
        foreach (var (x, y) in samples)
        {
            var residual = y - (intercept + slope * x);
            sse += residual * residual;
            maxAbsResidual = Math.Max(maxAbsResidual, Math.Abs(residual));
        }
        double residualSd = double.NaN, slopeStdError = double.NaN, ciLow = double.NaN, ciHigh = double.NaN;
        if (n > 2)
        {
            residualSd = Math.Sqrt(sse / (n - 2));
            slopeStdError = residualSd / Math.Sqrt(sxx);
            var halfWidth = TCritical95(n - 2) * slopeStdError;
            ciLow = slope - halfWidth;
            ciHigh = slope + halfWidth;
        }

        var verdict = linearity <= 1e-6 || r2 >= 0.98 ? "acceptable" : "review";
        return new LinearityResult(
            n, Round(slope), Round(intercept), Round(r2), Round(linearity), verdict,
            Round(meanBias), Round(residualSd), Round(maxAbsResidual),
            Round(slopeStdError), Round(ciLow), Round(ciHigh),
            Round(referenceRange), distinctReferences, minReplicates, referenceSummaries);
    }

    /// <summary>t 分布 95% 双侧临界值 t(0.975, df)：df≤30 查表，df&gt;30 用 1.96+2.4/df 近似。</summary>
    private static double TCritical95(int df)
    {
        if (df <= 0) return double.NaN;
        if (df <= 30)
            return df switch
            {
                1 => 12.706, 2 => 4.303, 3 => 3.182, 4 => 2.776, 5 => 2.571,
                6 => 2.447, 7 => 2.365, 8 => 2.306, 9 => 2.262, 10 => 2.228,
                11 => 2.201, 12 => 2.179, 13 => 2.160, 14 => 2.145, 15 => 2.131,
                16 => 2.120, 17 => 2.110, 18 => 2.101, 19 => 2.093, 20 => 2.086,
                21 => 2.080, 22 => 2.074, 23 => 2.069, 24 => 2.064, 25 => 2.060,
                26 => 2.056, 27 => 2.052, 28 => 2.048, 29 => 2.045,
                _ => 2.042
            };
        return 1.96 + 2.4 / df;
    }

    /// <summary>稳定性分析：按周期子组均值拟合线性趋势，并给出均值±3σ 控制带与越限子组数。</summary>
    public static StabilityResult Stability(IReadOnlyList<(string Period, IReadOnlyList<double> Values)> subgroups)
    {
        ArgumentNullException.ThrowIfNull(subgroups);
        if (subgroups.Count < 2) throw new InvalidOperationException("Stability analysis requires at least 2 subgroups.");
        if (subgroups.Any(g => g.Values is null || g.Values.Count == 0))
            throw new InvalidOperationException("Every stability subgroup requires at least one measurement.");
        if (subgroups.SelectMany(g => g.Values).Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException("Stability analysis requires finite measurement values.");

        var means = subgroups.Select(g => g.Values.Average()).ToArray();
        var grand = means.Average();
        var slope = Slope(means);
        var within = subgroups.SelectMany(g => g.Values).ToArray();
        var sigma = within.Length > 1 ? SampleStdDev(within) : 0;
        var upper = grand + 3 * sigma;
        var lower = grand - 3 * sigma;
        var outOfControl = means.Count(mean => mean > upper || mean < lower);
        return new StabilityResult(subgroups.Count, Round(grand), Round(slope), Round(upper), Round(lower), outOfControl);
    }

    /// <summary>
    /// 过程能力：Cp/Cpk 与单侧 Cpu/Cpl。零方差、非有限数据、样本不足等边界不再产生 +∞/capable：
    /// 这些情形返回 Estimated=false 与稳定的 Verdict，能力指数为 NaN（不可估计），绝不判合格。
    /// </summary>
    public static CapabilityResult Capability(IReadOnlyList<double> data, double lsl, double usl)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!double.IsFinite(lsl) || !double.IsFinite(usl))
            throw new InvalidOperationException("Capability requires finite LSL and USL.");
        if (!(usl > lsl)) throw new InvalidOperationException("Capability requires USL > LSL.");

        // 数据存在 NaN/Infinity → 数据无效（返回可报告结果，而不是静默 NaN 判定）。
        if (data.Count == 0 || data.Any(v => !double.IsFinite(v)))
            return new CapabilityResult(data.Count, double.NaN, double.NaN, lsl, usl,
                double.NaN, double.NaN, double.NaN, double.NaN,
                "invalid-data", Estimated: false, InSpec: false,
                Message: "Measurement data contains NaN or Infinity; capability cannot be computed.");

        if (data.Count < 2)
            return new CapabilityResult(data.Count, Round(data.Average()), double.NaN, lsl, usl,
                double.NaN, double.NaN, double.NaN, double.NaN,
                "insufficient-samples", Estimated: false, InSpec: false,
                Message: "At least 2 samples are required to estimate process capability.");

        var mean = data.Average();
        var sd = SampleStdDev(data);
        var inSpec = mean >= lsl && mean <= usl;

        if (sd <= 0)
        {
            // 标准差为零：先看均值是否已经超差 —— 全部相同但仍超差说明整批不合格，而能力指数不可估计。
            if (!inSpec)
                return new CapabilityResult(data.Count, Round(mean), Round(sd), lsl, usl,
                    double.NaN, double.NaN, double.NaN, double.NaN,
                    "out-of-spec", Estimated: false, InSpec: false, ResolutionRisk: true,
                    Message: "All measurements are identical but the mean is outside the specification limits; the lot is nonconforming. Cp/Cpu/Cpl/Cpk are not estimable with zero variation.");

            return new CapabilityResult(data.Count, Round(mean), Round(sd), lsl, usl,
                double.NaN, double.NaN, double.NaN, double.NaN,
                "not-estimable", Estimated: false, InSpec: true, ResolutionRisk: true,
                Message: "All measurements are identical (zero variation); process capability cannot be reliably estimated. Verify gauge resolution and re-collect data with real process variation.");
        }

        var cp = (usl - lsl) / (6 * sd);
        var cpu = (usl - mean) / (3 * sd);
        var cpl = (mean - lsl) / (3 * sd);
        var cpk = Math.Min(cpu, cpl);
        var verdict = cpk >= 1.33 ? "capable" : cpk >= 1.0 ? "marginal" : "not-capable";

        // 分辨率风险：可观测的不同取值过少（相邻最小步进相对流程变化过粗）提示量具分辨率可能不足。
        var distinct = data.Distinct().Count();
        var resolutionRisk = distinct <= 1 || (distinct <= 2 && data.Count >= 5);

        return new CapabilityResult(data.Count, Round(mean), Round(sd), lsl, usl,
            Round(cp), Round(cpk), Round(cpu), Round(cpl), verdict,
            Estimated: true, InSpec: inSpec, ResolutionRisk: resolutionRisk,
            Message: resolutionRisk ? "Very few distinct measurement values observed; verify measurement system resolution." : null);
    }

    /// <summary>
    /// 测量系统分辨率检查：给出可观测到的最小步进，并按"10% 公差法则"（分辨率应 ≤ 公差 10%）判定。
    /// 未提供公差时仅报告步进与不同取值数，不做硬判定。
    /// </summary>
    public static ResolutionResult Resolution(IReadOnlyList<double> data, double? tolerance = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Count == 0 || data.Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException("Resolution check requires finite measurement values.");
        if (tolerance is { } tol && !(tol > 0))
            throw new InvalidOperationException("Resolution check tolerance must be > 0 when provided.");

        var distinct = data.Distinct().OrderBy(v => v).ToArray();
        var distinctCount = distinct.Length;
        var step = distinctCount >= 2
            ? distinct.Zip(distinct.Skip(1), (a, b) => b - a).Min()
            : 0d;

        if (distinctCount < 2)
            return new ResolutionResult(data.Count, distinctCount, Round(step), false, "insufficient-resolution",
                "Measurements show no variation; gauge resolution may be coarser than the process variation.");

        if (tolerance is { } t)
        {
            var ratio = step / t;
            var adequate = ratio <= 0.1;
            return new ResolutionResult(data.Count, distinctCount, Round(step), adequate,
                adequate ? "adequate" : "coarse",
                adequate
                    ? $"Resolution {step} is within 10% of tolerance {t}."
                    : $"Resolution {step} is {ratio:P0} of tolerance {t}; industry guidance recommends <= 10% (rule of 10).");
        }

        return new ResolutionResult(data.Count, distinctCount, Round(step), true, "adequate",
            $"Distinct values: {distinctCount}; smallest step {step}. Provide a tolerance to apply the 10% rule.");
    }

    /// <summary>
    /// 工装重复装夹误差分析：同一零件多次装夹/松开，分离夹持内重复性（within-load）与装夹间误差（between-load）。
    /// 每个 load 为一次装夹后的重复测量序列（长度一致）。
    /// </summary>
    public static LoadingRepeatabilityResult LoadingRepeatability(IReadOnlyList<IReadOnlyList<double>> loads)
    {
        ArgumentNullException.ThrowIfNull(loads);
        if (loads.Count < 2) throw new InvalidOperationException("Loading repeatability requires at least 2 load cycles.");
        if (loads.Any(l => l is null || l.Count < 2))
            throw new InvalidOperationException("Each load cycle requires at least 2 repeated measurements.");
        var repeats = loads[0].Count;
        if (loads.Any(l => l.Count != repeats))
            throw new InvalidOperationException("Every load cycle must have the same number of repeated measurements.");
        if (loads.SelectMany(l => l).Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException("Loading repeatability requires finite measurement values.");

        double ssWithin = 0; var dfWithin = 0;
        foreach (var load in loads)
        {
            var m = load.Average();
            foreach (var v in load) ssWithin += (v - m) * (v - m);
            dfWithin += load.Count - 1;
        }
        var withinVar = dfWithin > 0 ? ssWithin / dfWithin : 0;
        var loadMeans = loads.Select(l => l.Average()).ToArray();
        var betweenVar = SampleVariance(loadMeans);

        var within = Math.Sqrt(withinVar);
        var between = Math.Sqrt(Math.Max(0, betweenVar));
        var total = Math.Sqrt(within * within + between * between);
        var verdict = total <= 0 ? "acceptable" : "review";
        return new LoadingRepeatabilityResult(loads.Count, repeats, Round(within), Round(between), Round(total), verdict);
    }

    /// <summary>
    /// Type 1 量具能力分析（Cg / Cgk）：同一标准件连续重复测量，默认按 20% 公差宽度与 6σ 研究跨度计算。
    /// Cg = (toleranceShare * T) / (sigmaSpan * s)，Cgk = (toleranceShare * T / 2 - |bias|) / ((sigmaSpan / 2) * s)。
    /// </summary>
    public static GaugeCapabilityResult GaugeCapability(
        IReadOnlyList<double> data,
        double reference,
        double tolerance,
        double toleranceShare = 0.20,
        double sigmaSpan = 6.0)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!double.IsFinite(reference))
            throw new InvalidOperationException("Gauge capability requires finite reference.");
        if (!double.IsFinite(tolerance) || !(tolerance > 0))
            throw new InvalidOperationException("Gauge capability requires finite tolerance > 0.");
        if (!double.IsFinite(toleranceShare) || toleranceShare <= 0 || toleranceShare > 1)
            throw new InvalidOperationException("Gauge capability toleranceShare must be in (0, 1].");
        if (!double.IsFinite(sigmaSpan) || !(sigmaSpan > 0))
            throw new InvalidOperationException("Gauge capability sigmaSpan must be > 0.");

        if (data.Count == 0 || data.Any(v => !double.IsFinite(v)))
            return new GaugeCapabilityResult(data.Count, reference, tolerance, toleranceShare, sigmaSpan,
                double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
                "invalid-data", Estimated: false,
                Message: "Measurement data contains NaN or Infinity; Cg/Cgk cannot be computed.");

        if (data.Count < 2)
            return new GaugeCapabilityResult(data.Count, reference, tolerance, toleranceShare, sigmaSpan,
                Round(data[0]), double.NaN, Round(data[0] - reference), double.NaN, double.NaN,
                "insufficient-samples", Estimated: false,
                Message: "At least 2 samples are required to estimate Cg/Cgk.");

        var mean = data.Average();
        var sd = SampleStdDev(data);
        var bias = mean - reference;
        var studyWidth = tolerance * toleranceShare;

        if (sd <= 0)
        {
            var outOfBand = Math.Abs(bias) > studyWidth / 2.0;
            return new GaugeCapabilityResult(data.Count, reference, tolerance, toleranceShare, sigmaSpan,
                Round(mean), Round(sd), Round(bias), double.NaN, double.NaN,
                outOfBand ? "out-of-spec" : "not-estimable", Estimated: false, ResolutionRisk: true,
                Message: outOfBand
                    ? "All measurements are identical and bias exceeds half of the gauge study tolerance band."
                    : "All measurements are identical (zero variation); Cg/Cgk cannot be reliably estimated.");
        }

        var cg = studyWidth / (sigmaSpan * sd);
        var cgk = (studyWidth / 2.0 - Math.Abs(bias)) / ((sigmaSpan / 2.0) * sd);
        var verdict = cg >= 1.33 && cgk >= 1.33 ? "capable"
            : cg >= 1.0 && cgk >= 1.0 ? "marginal"
            : "not-capable";

        var distinct = data.Distinct().Count();
        var resolutionRisk = distinct <= 1 || (distinct <= 2 && data.Count >= 5);

        return new GaugeCapabilityResult(
            data.Count,
            Round(reference),
            Round(tolerance),
            toleranceShare,
            sigmaSpan,
            Round(mean),
            Round(sd),
            Round(bias),
            Round(cg),
            Round(cgk),
            verdict,
            Estimated: true,
            ResolutionRisk: resolutionRisk,
            Message: resolutionRisk ? "Very few distinct measurement values observed; verify measurement system resolution." : null);
    }

    /// <summary>
    /// GUM 测量不确定度预算：汇总 Type A 与 Type B 分量，计算合成标准不确定度 u_c、
    /// Welch-Satterthwaite 有效自由度 ν_eff、包含因子 k 与扩展不确定度 U。
    /// </summary>
    public static UncertaintyBudgetResult UncertaintyBudget(
        IReadOnlyList<UncertaintyBudgetComponentInput> components,
        double? coverageFactor = null)
    {
        ArgumentNullException.ThrowIfNull(components);
        if (components.Count == 0)
            throw new InvalidOperationException("Uncertainty budget requires at least 1 component.");
        if (coverageFactor is { } kOverride && (!double.IsFinite(kOverride) || kOverride <= 0))
            throw new InvalidOperationException("Coverage factor must be positive and finite.");

        var results = new List<UncertaintyBudgetComponentResult>(components.Count);
        double totalVariance = 0;
        double typeAVariance = 0;
        double typeBVariance = 0;
        double wsDenominator = 0;

        foreach (var comp in components)
        {
            if (string.IsNullOrWhiteSpace(comp.Name))
                throw new InvalidOperationException("Every uncertainty component requires a non-empty Name.");
            if (!double.IsFinite(comp.HalfWidthOrStdDev) || comp.HalfWidthOrStdDev < 0)
                throw new InvalidOperationException($"Component '{comp.Name}' HalfWidthOrStdDev must be finite and >= 0.");
            if (!double.IsFinite(comp.SensitivityCoefficient))
                throw new InvalidOperationException($"Component '{comp.Name}' SensitivityCoefficient must be finite.");
            var degreesOfFreedom = comp.DegreesOfFreedom ?? double.PositiveInfinity;
            if (degreesOfFreedom <= 0 || double.IsNaN(degreesOfFreedom))
                throw new InvalidOperationException($"Component '{comp.Name}' DegreesOfFreedom must be > 0 (or +Infinity).");

            var divisor = comp.Divisor > 0 && double.IsFinite(comp.Divisor)
                ? comp.Divisor
                : comp.Distribution switch
                {
                    UncertaintyDistribution.Normal => 1.0,
                    UncertaintyDistribution.Rectangular => Math.Sqrt(3.0),
                    UncertaintyDistribution.Triangular => Math.Sqrt(6.0),
                    UncertaintyDistribution.UShaped => Math.Sqrt(2.0),
                    _ => 1.0
                };

            var ui = Math.Abs(comp.SensitivityCoefficient) * (comp.HalfWidthOrStdDev / divisor);
            var vi = ui * ui;
            totalVariance += vi;

            var isTypeA = string.Equals(comp.Category?.Trim(), "TypeA", StringComparison.OrdinalIgnoreCase)
                || string.Equals(comp.Category?.Trim(), "A", StringComparison.OrdinalIgnoreCase);
            if (isTypeA) typeAVariance += vi;
            else typeBVariance += vi;

            if (double.IsFinite(degreesOfFreedom))
                wsDenominator += (vi * vi) / degreesOfFreedom;

            results.Add(new UncertaintyBudgetComponentResult(
                comp.Name.Trim(),
                isTypeA ? "TypeA" : "TypeB",
                comp.Distribution,
                Round(comp.HalfWidthOrStdDev),
                Round(divisor),
                Round(comp.SensitivityCoefficient),
                Round(ui),
                vi,
                0,
                double.IsFinite(degreesOfFreedom) ? degreesOfFreedom : null));
        }

        var uc = Math.Sqrt(totalVariance);
        var effectiveDf = wsDenominator > 0 && uc > 0
            ? Math.Pow(uc, 4) / wsDenominator
            : double.PositiveInfinity;

        var k = coverageFactor ?? (double.IsFinite(effectiveDf)
            ? TCritical95((int)Math.Clamp(Math.Floor(effectiveDf), 1, int.MaxValue))
            : 2.0);
        var expanded = k * uc;

        var finalized = results.Select(r => r with
        {
            VarianceContribution = Round(r.VarianceContribution),
            ContributionPercent = totalVariance > 0 ? Round(r.VarianceContribution / totalVariance * 100.0) : 0.0
        }).ToArray();

        return new UncertaintyBudgetResult(
            Round(uc),
            double.IsFinite(effectiveDf) ? Round(effectiveDf) : double.PositiveInfinity,
            Round(k),
            Round(expanded),
            totalVariance > 0 ? Round(typeAVariance / totalVariance * 100.0) : 0.0,
            totalVariance > 0 ? Round(typeBVariance / totalVariance * 100.0) : 0.0,
            finalized);
    }

    /// <summary>
    /// 临界尺寸保护带判定（ISO 14253-1 / ASME B89.7.3.1 / ILAC-G8）：
    /// 依据扩展不确定度 U 与保护带倍率收紧合格接收限 [LSL+g, USL-g] 并放宽拒收限 [LSL-g, USL+g]。
    /// </summary>
    public static GuardbandResult EvaluateGuardband(
        double lsl,
        double usl,
        double expandedUncertainty,
        double? measurement = null,
        GuardbandRule rule = GuardbandRule.Iso14253_1,
        double customMultiplier = 1.0)
    {
        if (!double.IsFinite(lsl) || !double.IsFinite(usl) || !(usl > lsl))
            throw new InvalidOperationException("Guardband requires finite LSL < USL.");
        if (!double.IsFinite(expandedUncertainty) || expandedUncertainty < 0)
            throw new InvalidOperationException("Guardband requires finite expandedUncertainty >= 0.");
        if (!double.IsFinite(customMultiplier) || customMultiplier < 0)
            throw new InvalidOperationException("Guardband customMultiplier must be finite and >= 0.");
        if (measurement is { } m && !double.IsFinite(m))
            throw new InvalidOperationException("Guardband measurement must be finite.");

        var multiplier = rule switch
        {
            GuardbandRule.SimpleAcceptance => 0.0,
            GuardbandRule.Iso14253_1 => 1.0,
            GuardbandRule.IlacG8 => 1.0,
            GuardbandRule.AsmeB89_7_3_1 => customMultiplier,
            GuardbandRule.CustomMultiplier => customMultiplier,
            _ => 1.0
        };

        var guardbandWidth = multiplier * expandedUncertainty;
        var acceptanceLower = lsl + guardbandWidth;
        var acceptanceUpper = usl - guardbandWidth;
        var rejectionLower = lsl - guardbandWidth;
        var rejectionUpper = usl + guardbandWidth;
        var tur = expandedUncertainty > 0 ? (usl - lsl) / (2.0 * expandedUncertainty) : double.PositiveInfinity;

        string? verdict = null;
        int conformant = 0, review = 0, nonConformant = 0;
        if (measurement is { } val)
        {
            verdict = ClassifyGuardband(val, acceptanceLower, acceptanceUpper, rejectionLower, rejectionUpper);
            if (verdict == "Conformant") conformant = 1;
            else if (verdict == "NonConformant") nonConformant = 1;
            else review = 1;
        }

        return new GuardbandResult(
            Round(lsl),
            Round(usl),
            Round(expandedUncertainty),
            rule,
            Round(multiplier),
            Round(guardbandWidth),
            Round(acceptanceLower),
            Round(acceptanceUpper),
            Round(rejectionLower),
            Round(rejectionUpper),
            double.IsFinite(tur) ? Round(tur) : double.PositiveInfinity,
            measurement is { } mv ? Round(mv) : null,
            verdict,
            measurement is null ? 0 : 1,
            conformant,
            review,
            nonConformant);
    }

    /// <summary>批量样本的保护带判定统计。</summary>
    public static GuardbandResult EvaluateGuardbandBatch(
        IReadOnlyList<double> measurements,
        double lsl,
        double usl,
        double expandedUncertainty,
        GuardbandRule rule = GuardbandRule.Iso14253_1,
        double customMultiplier = 1.0)
    {
        ArgumentNullException.ThrowIfNull(measurements);
        if (measurements.Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException("Guardband batch requires finite measurements.");

        var baseResult = EvaluateGuardband(lsl, usl, expandedUncertainty, null, rule, customMultiplier);
        int conformant = 0, review = 0, nonConformant = 0;
        foreach (var val in measurements)
        {
            var v = ClassifyGuardband(val, baseResult.AcceptanceLower, baseResult.AcceptanceUpper,
                baseResult.RejectionLower, baseResult.RejectionUpper);
            if (v == "Conformant") conformant++;
            else if (v == "NonConformant") nonConformant++;
            else review++;
        }

        var overallVerdict = measurements.Count == 0
            ? null
            : nonConformant > 0
                ? "NonConformant"
                : review > 0
                    ? "GuardbandReview"
                    : "Conformant";

        return baseResult with
        {
            Verdict = overallVerdict,
            TotalSamples = measurements.Count,
            ConformantCount = conformant,
            ReviewCount = review,
            NonConformantCount = nonConformant
        };
    }

    private static string ClassifyGuardband(
        double value,
        double acceptanceLower,
        double acceptanceUpper,
        double rejectionLower,
        double rejectionUpper)
    {
        if (acceptanceLower <= acceptanceUpper && value >= acceptanceLower && value <= acceptanceUpper)
            return "Conformant";
        if (value < rejectionLower || value > rejectionUpper)
            return "NonConformant";
        return "GuardbandReview";
    }

    /// <summary>自动生成测量验证报告（Markdown）。</summary>
    public static string RenderMarkdown(MsaReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new System.Text.StringBuilder();
        sb.Append("# ").AppendLine(report.Title);
        sb.Append("Generated (UTC): ").AppendLine(report.GeneratedAtUtc.ToString("u"));
        sb.AppendLine();
        if (report.Grr is { } grr)
        {
            sb.AppendLine("## GR&R (ANOVA)");
            sb.AppendFormat("- Appraisers/Parts/Trials: {0}/{1}/{2}\n", grr.Appraisers, grr.Parts, grr.Trials);
            sb.AppendFormat("- Repeatability (EV): {0}  Reproducibility (AV): {1}  GRR: {2}\n", grr.Repeatability, grr.Reproducibility, grr.Grr);
            sb.AppendFormat("- %EV: {0}%  %AV: {1}%  %GRR: {2}%  %PV: {3}%\n", grr.PercentEv, grr.PercentAv, grr.PercentGrr, grr.PercentPv);
            sb.AppendFormat("- Distinct categories (ndc): {0}  Verdict: {1}\n", grr.DistinctCategories, grr.Verdict);
            sb.AppendLine();
        }
        if (report.Bias is { } bias)
        {
            sb.AppendLine("## Bias");
            sb.AppendFormat("- n: {0}  Reference: {1}  Mean: {2}  Bias: {3}  t: {4}\n", bias.Samples, bias.Reference, bias.Mean, bias.Bias, bias.TValue);
            sb.AppendFormat("- 95% CI: [{0}, {1}]  Significant: {2}\n", bias.CiLow, bias.CiHigh, bias.Significant);
            sb.AppendLine();
        }
        if (report.Linearity is { } linearity)
        {
            sb.AppendLine("## Linearity");
            sb.AppendFormat("- Slope: {0}  Intercept: {1}  R²: {2}  Linearity: {3}  {4}\n",
                linearity.Slope, linearity.Intercept, linearity.RSquared, linearity.Linearity, linearity.Verdict);
            sb.AppendLine();
        }
        if (report.Stability is { } stability)
        {
            sb.AppendLine("## Stability");
            sb.AppendFormat("- Subgroups: {0}  Grand mean: {1}  Slope/subgroup: {2}\n", stability.Subgroups, stability.GrandMean, stability.SlopePerSubgroup);
            sb.AppendFormat("- Control band: [{0}, {1}]  Out-of-control: {2}\n", stability.LowerControl, stability.UpperControl, stability.OutOfControlSubgroups);
            sb.AppendLine();
        }
        if (report.Capability is { } capability)
        {
            sb.AppendLine("## Capability");
            sb.AppendFormat("- Status: {0}  (estimated={1}, inSpec={2}, resolutionRisk={3})\n",
                capability.Verdict, capability.Estimated, capability.InSpec, capability.ResolutionRisk);
            if (capability.Estimated)
                sb.AppendFormat("- Cp: {0}  Cpk: {1}  Cpu: {2}  Cpl: {3}\n",
                    capability.Cp, capability.Cpk, capability.Cpu, capability.Cpl);
            else
                sb.AppendLine("- Capability indices not estimable (see note).");
            if (!string.IsNullOrWhiteSpace(capability.Message))
                sb.Append("- ").AppendLine(capability.Message);
            sb.AppendLine();
        }
        if (report.Resolution is { } resolution)
        {
            sb.AppendLine("## Resolution");
            sb.AppendFormat("- Distinct values: {0}  Estimated resolution: {1}  Adequate: {2}  Verdict: {3}\n",
                resolution.DistinctValues, resolution.EstimatedResolution, resolution.Adequate, resolution.Verdict);
            sb.Append("- ").AppendLine(resolution.Message);
            sb.AppendLine();
        }
        if (report.LoadingRepeatability is { } loading)
        {
            sb.AppendLine("## Loading Repeatability (fixture clamp/unclamp)");
            sb.AppendFormat("- Loads x Repeats: {0}x{1}  Within SD: {2}  Between SD: {3}  Total SD: {4}  Verdict: {5}\n",
                loading.Loads, loading.RepeatsPerLoad, loading.WithinLoadStdDev, loading.BetweenLoadStdDev, loading.TotalStdDev, loading.Verdict);
            sb.AppendLine();
        }
        if (report.GaugeCapability is { } gc)
        {
            sb.AppendLine("## Gauge Capability (Cg / Cgk)");
            sb.AppendFormat("- Status: {0}  (estimated={1}, resolutionRisk={2})\n", gc.Verdict, gc.Estimated, gc.ResolutionRisk);
            if (gc.Estimated)
                sb.AppendFormat("- Cg: {0}  Cgk: {1}  Bias: {2}  StdDev: {3}\n", gc.Cg, gc.Cgk, gc.Bias, gc.StdDev);
            if (!string.IsNullOrWhiteSpace(gc.Message))
                sb.Append("- ").AppendLine(gc.Message);
            sb.AppendLine();
        }
        if (report.UncertaintyBudget is { } budget)
        {
            sb.AppendLine("## Uncertainty Budget (GUM)");
            sb.AppendFormat("- Combined u_c: {0}  k: {1}  Expanded U: {2}  v_eff: {3}\n",
                budget.CombinedStandardUncertainty, budget.CoverageFactor, budget.ExpandedUncertainty, budget.EffectiveDegreesOfFreedom);
            sb.AppendFormat("- Type A: {0}%  Type B: {1}%\n", budget.TypeAVariancePercent, budget.TypeBVariancePercent);
            sb.AppendLine();
        }
        if (report.Guardband is { } gb)
        {
            sb.AppendLine("## Guardband Decision");
            sb.AppendFormat("- Rule: {0}  LSL/USL: [{1}, {2}]  Acceptance: [{3}, {4}]  TUR: {5}\n",
                gb.Rule, gb.Lsl, gb.Usl, gb.AcceptanceLower, gb.AcceptanceUpper, gb.Tur);
            if (!string.IsNullOrWhiteSpace(gb.Verdict))
                sb.AppendFormat("- Verdict: {0}  (Conformant={1}, Review={2}, NonConformant={3})\n",
                    gb.Verdict, gb.ConformantCount, gb.ReviewCount, gb.NonConformantCount);
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(report.Notes))
            sb.AppendLine(report.Notes);
        return sb.ToString();
    }

    private static string Verdict(double percentGrr)
        => percentGrr < 10 ? "acceptable" : percentGrr <= 30 ? "conditional" : "not-acceptable";

    private static double SampleVariance(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return 0;
        var mean = values.Average();
        var sumSq = values.Sum(value => (value - mean) * (value - mean));
        return sumSq / (values.Count - 1);
    }

    private static double SampleStdDev(IReadOnlyList<double> values) => Math.Sqrt(SampleVariance(values));

    /// <summary>对等间隔序列做最小二乘斜率（x 取 0..n-1）。</summary>
    private static double Slope(IReadOnlyList<double> values)
    {
        var n = values.Count;
        if (n < 2) return 0;
        var meanX = (n - 1) / 2.0;
        var meanY = values.Average();
        double sxx = 0, sxy = 0;
        for (var i = 0; i < n; i++)
        {
            sxx += (i - meanX) * (i - meanX);
            sxy += (i - meanX) * (values[i] - meanY);
        }
        return sxx <= 0 ? 0 : sxy / sxx;
    }

    private static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 6) : value;
}
