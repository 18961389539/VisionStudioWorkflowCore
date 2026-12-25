namespace VisionStudio.Engine.Measurements;

public static class MsaStabilityAndCapabilityAnalyzer
{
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
        var slope = MsaMath.Slope(means);
        var within = subgroups.SelectMany(g => g.Values).ToArray();
        var sigma = within.Length > 1 ? MsaMath.SampleStdDev(within) : 0;
        var upper = grand + 3 * sigma;
        var lower = grand - 3 * sigma;
        var outOfControl = means.Count(mean => mean > upper || mean < lower);
        return new StabilityResult(subgroups.Count, MsaMath.Round(grand), MsaMath.Round(slope), MsaMath.Round(upper), MsaMath.Round(lower), outOfControl);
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
            return new CapabilityResult(data.Count, MsaMath.Round(data.Average()), double.NaN, lsl, usl,
                double.NaN, double.NaN, double.NaN, double.NaN,
                "insufficient-samples", Estimated: false, InSpec: false,
                Message: "At least 2 samples are required to estimate process capability.");

        var mean = data.Average();
        var sd = MsaMath.SampleStdDev(data);
        var inSpec = mean >= lsl && mean <= usl;

        if (sd <= 0)
        {
            // 标准差为零：先看均值是否已经超差 —— 全部相同但仍超差说明整批不合格，而能力指数不可估计。
            if (!inSpec)
                return new CapabilityResult(data.Count, MsaMath.Round(mean), MsaMath.Round(sd), lsl, usl,
                    double.NaN, double.NaN, double.NaN, double.NaN,
                    "out-of-spec", Estimated: false, InSpec: false, ResolutionRisk: true,
                    Message: "All measurements are identical but the mean is outside the specification limits; the lot is nonconforming. Cp/Cpu/Cpl/Cpk are not estimable with zero variation.");

            return new CapabilityResult(data.Count, MsaMath.Round(mean), MsaMath.Round(sd), lsl, usl,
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

        return new CapabilityResult(data.Count, MsaMath.Round(mean), MsaMath.Round(sd), lsl, usl,
            MsaMath.Round(cp), MsaMath.Round(cpk), MsaMath.Round(cpu), MsaMath.Round(cpl), verdict,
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
            return new ResolutionResult(data.Count, distinctCount, MsaMath.Round(step), false, "insufficient-resolution",
                "Measurements show no variation; gauge resolution may be coarser than the process variation.");

        if (tolerance is { } t)
        {
            var ratio = step / t;
            var adequate = ratio <= 0.1;
            return new ResolutionResult(data.Count, distinctCount, MsaMath.Round(step), adequate,
                adequate ? "adequate" : "coarse",
                adequate
                    ? $"Resolution {step} is within 10% of tolerance {t}."
                    : $"Resolution {step} is {ratio:P0} of tolerance {t}; industry guidance recommends <= 10% (rule of 10).");
        }

        return new ResolutionResult(data.Count, distinctCount, MsaMath.Round(step), true, "adequate",
            $"Distinct values: {distinctCount}; smallest step {step}. Provide a tolerance to apply the 10% rule.");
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
                MsaMath.Round(data[0]), double.NaN, MsaMath.Round(data[0] - reference), double.NaN, double.NaN,
                "insufficient-samples", Estimated: false,
                Message: "At least 2 samples are required to estimate Cg/Cgk.");

        var mean = data.Average();
        var sd = MsaMath.SampleStdDev(data);
        var bias = mean - reference;
        var studyWidth = tolerance * toleranceShare;

        if (sd <= 0)
        {
            var outOfBand = Math.Abs(bias) > studyWidth / 2.0;
            return new GaugeCapabilityResult(data.Count, reference, tolerance, toleranceShare, sigmaSpan,
                MsaMath.Round(mean), MsaMath.Round(sd), MsaMath.Round(bias), double.NaN, double.NaN,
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
            MsaMath.Round(reference),
            MsaMath.Round(tolerance),
            toleranceShare,
            sigmaSpan,
            MsaMath.Round(mean),
            MsaMath.Round(sd),
            MsaMath.Round(bias),
            MsaMath.Round(cg),
            MsaMath.Round(cgk),
            verdict,
            Estimated: true,
            ResolutionRisk: resolutionRisk,
            Message: resolutionRisk ? "Very few distinct measurement values observed; verify measurement system resolution." : null);
    }
}
