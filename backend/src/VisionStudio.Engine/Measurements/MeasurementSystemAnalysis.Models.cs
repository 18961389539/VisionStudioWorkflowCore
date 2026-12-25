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
