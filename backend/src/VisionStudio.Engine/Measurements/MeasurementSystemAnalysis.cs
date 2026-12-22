namespace VisionStudio.Engine.Measurements;

/// <summary>一次 GR&amp;R 试验记录：评价人 × 零件 × 重复(trial) 的测量值。</summary>
public sealed record GrrMeasurement(string Appraiser, string Part, int Trial, double Value);

/// <summary>GR&amp;R（量具重复性与再现性，ANOVA 法）结果。各项标准差为 6σ 研究变异口径。</summary>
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
    string Verdict);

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

/// <summary>线性分析结果（偏倚对参考值的一元回归）。</summary>
public sealed record LinearityResult(
    int Points,
    double Slope,
    double Intercept,
    double RSquared,
    double Linearity,
    string Verdict);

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
    LoadingRepeatabilityResult? LoadingRepeatability = null);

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

        var ev = 6 * Math.Sqrt(varError);
        var av = 6 * Math.Sqrt(varAppr + varInter);
        var grr = Math.Sqrt(ev * ev + av * av);
        var pv = 6 * Math.Sqrt(varPart);
        var tv = Math.Sqrt(grr * grr + pv * pv);
        var pctGrr = tv <= 0 ? 0 : grr / tv * 100;
        var ndc = grr <= 0 ? 0 : 1.41 * pv / grr;

        return new GrrResult(a, n, r,
            Round(ev), Round(av), Round(grr), Round(pv), Round(tv),
            Round(tv <= 0 ? 0 : ev / tv * 100),
            Round(tv <= 0 ? 0 : av / tv * 100),
            Round(pctGrr),
            Round(tv <= 0 ? 0 : pv / tv * 100),
            Round(ndc),
            Verdict(pctGrr));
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
        // 参考值全部相同（sxx=0）时斜率/线性不可估计，不能谎报 acceptable。
        if (sxx <= 0)
            return new LinearityResult(n, 0, Round(meanY), double.NaN, 0, "not-estimable");
        var slope = sxy / sxx;
        var intercept = meanY - slope * meanX;
        var r2 = syy <= 0 ? 1 : sxy * sxy / (sxx * syy);
        // 线性 = 斜率相对参考量程的偏差幅度，越接近 0 越线性。
        var range = samples.Max(s => s.Reference) - samples.Min(s => s.Reference);
        var linearity = Math.Abs(slope - 1) * range;
        var verdict = linearity <= 1e-6 || r2 >= 0.98 ? "acceptable" : "review";
        return new LinearityResult(n, Round(slope), Round(intercept), Round(r2), Round(linearity), verdict);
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

    private static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 4) : value;
}