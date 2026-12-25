namespace VisionStudio.Engine.Measurements;

/// <summary>
/// 独立 MSA（测量系统分析）模块：重复性/再现性/GR&amp;R、偏倚、线性、稳定性、Cp/Cpk、
/// 测量系统分辨率、工装重复装夹误差与报告生成。
/// 纯统计实现、无原生依赖，供汽车零部件/精密加工/连接器等客户做量具验收。
/// </summary>
public static class MeasurementSystemAnalysis
{
    /// <summary>GR&amp;R 判定阈值（AIAG）：%GRR &lt; 10% 可接受，10~30% 有条件接受，&gt; 30% 不可接受。</summary>
    public static GrrResult Grr(IReadOnlyList<GrrMeasurement> data)
        => MsaGrrAnalyzer.Grr(data);

    /// <summary>偏倚分析：测量序列相对参考（真值）的系统偏差，t 统计量用正态近似给出 95% 置信区间。</summary>
    public static BiasResult Bias(IReadOnlyList<double> measurements, double reference, double? tolerance = null)
        => MsaBiasAndLinearityAnalyzer.Bias(measurements, reference, tolerance);

    /// <summary>线性分析：对 (参考值, 实测值) 做一元回归，给出斜率/截距/R² 与线性指标。</summary>
    public static LinearityResult Linearity(IReadOnlyList<(double Reference, double Measured)> samples)
        => MsaBiasAndLinearityAnalyzer.Linearity(samples);

    /// <summary>稳定性分析：按周期子组均值拟合线性趋势，并给出均值±3σ 控制带与越限子组数。</summary>
    public static StabilityResult Stability(IReadOnlyList<(string Period, IReadOnlyList<double> Values)> subgroups)
        => MsaStabilityAndCapabilityAnalyzer.Stability(subgroups);

    /// <summary>
    /// 过程能力：Cp/Cpk 与单侧 Cpu/Cpl。零方差、非有限数据、样本不足等边界不再产生 +∞/capable：
    /// 这些情形返回 Estimated=false 与稳定的 Verdict，能力指数为 NaN（不可估计），绝不判合格。
    /// </summary>
    public static CapabilityResult Capability(IReadOnlyList<double> data, double lsl, double usl)
        => MsaStabilityAndCapabilityAnalyzer.Capability(data, lsl, usl);

    /// <summary>
    /// 测量系统分辨率检查：给出可观测到的最小步进，并按"10% 公差法则"（分辨率应 ≤ 公差 10%）判定。
    /// 未提供公差时仅报告步进与不同取值数，不做硬判定。
    /// </summary>
    public static ResolutionResult Resolution(IReadOnlyList<double> data, double? tolerance = null)
        => MsaStabilityAndCapabilityAnalyzer.Resolution(data, tolerance);

    /// <summary>
    /// 工装重复装夹误差分析：同一零件多次装夹/松开，分离夹持内重复性（within-load）与装夹间误差（between-load）。
    /// 每个 load 为一次装夹后的重复测量序列（长度一致）。
    /// </summary>
    public static LoadingRepeatabilityResult LoadingRepeatability(IReadOnlyList<IReadOnlyList<double>> loads)
        => MsaGrrAnalyzer.LoadingRepeatability(loads);

    /// <summary>
    /// Type 1 量具能力分析（Cg / Cgk）：同一标准件连续重复测量，默认按 20% 公差宽度与 6σ 研究跨度计算。
    /// </summary>
    public static GaugeCapabilityResult GaugeCapability(
        IReadOnlyList<double> data,
        double reference,
        double tolerance,
        double toleranceShare = 0.20,
        double sigmaSpan = 6.0)
        => MsaStabilityAndCapabilityAnalyzer.GaugeCapability(data, reference, tolerance, toleranceShare, sigmaSpan);

    /// <summary>
    /// GUM 测量不确定度预算：汇总 Type A 与 Type B 分量，计算合成标准不确定度 u_c、
    /// Welch-Satterthwaite 有效自由度 ν_eff、包含因子 k 与扩展不确定度 U。
    /// </summary>
    public static UncertaintyBudgetResult UncertaintyBudget(
        IReadOnlyList<UncertaintyBudgetComponentInput> components,
        double? coverageFactor = null)
        => MsaUncertaintyAndGuardband.UncertaintyBudget(components, coverageFactor);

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
        => MsaUncertaintyAndGuardband.EvaluateGuardband(lsl, usl, expandedUncertainty, measurement, rule, customMultiplier);

    /// <summary>批量样本的保护带判定统计。</summary>
    public static GuardbandResult EvaluateGuardbandBatch(
        IReadOnlyList<double> measurements,
        double lsl,
        double usl,
        double expandedUncertainty,
        GuardbandRule rule = GuardbandRule.Iso14253_1,
        double customMultiplier = 1.0)
        => MsaUncertaintyAndGuardband.EvaluateGuardbandBatch(measurements, lsl, usl, expandedUncertainty, rule, customMultiplier);

    /// <summary>自动生成测量验证报告（Markdown）。</summary>
    public static string RenderMarkdown(MsaReport report)
        => MsaReportRenderer.RenderMarkdown(report);
}
