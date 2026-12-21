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

/// <summary>过程能力结果（Cp/Cpk 及单侧 Cpu/Cpl）。</summary>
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
    string? Notes = null);

/// <summary>
/// 独立 MSA（测量系统分析）模块：重复性/再现性/GR&amp;R、偏倚、线性、稳定性、Cp/Cpk 与报告生成。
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
        var slope = sxx <= 0 ? 0 : sxy / sxx;
        var intercept = meanY - slope * meanX;
        var r2 = sxx <= 0 || syy <= 0 ? 1 : sxy * sxy / (sxx * syy);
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
        var means = subgroups.Select(g => g.Values.Count == 0 ? 0 : g.Values.Average()).ToArray();
        var grand = means.Average();
        var slope = Slope(means);
        var within = subgroups.SelectMany(g => g.Values).ToArray();
        var sigma = within.Length > 1 ? SampleStdDev(within) : 0;
        var upper = grand + 3 * sigma;
        var lower = grand - 3 * sigma;
        var outOfControl = means.Count(mean => mean > upper || mean < lower);
        return new StabilityResult(subgroups.Count, Round(grand), Round(slope), Round(upper), Round(lower), outOfControl);
    }

    /// <summary>过程能力：Cp/Cpk 与单侧 Cpu/Cpl。</summary>
    public static CapabilityResult Capability(IReadOnlyList<double> data, double lsl, double usl)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Count < 2) throw new InvalidOperationException("Capability analysis requires at least 2 samples.");
        if (!(usl > lsl)) throw new InvalidOperationException("Capability requires USL > LSL.");
        var mean = data.Average();
        var sd = SampleStdDev(data);
        var cp = sd <= 0 ? double.PositiveInfinity : (usl - lsl) / (6 * sd);
        var cpu = sd <= 0 ? double.PositiveInfinity : (usl - mean) / (3 * sd);
        var cpl = sd <= 0 ? double.PositiveInfinity : (mean - lsl) / (3 * sd);
        var cpk = Math.Min(cpu, cpl);
        var verdict = cpk >= 1.33 ? "capable" : cpk >= 1.0 ? "marginal" : "not-capable";
        return new CapabilityResult(data.Count, Round(mean), Round(sd), lsl, usl, Round(cp), Round(cpk), Round(cpu), Round(cpl), verdict);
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
            sb.AppendFormat("- Cp: {0}  Cpk: {1}  Cpu: {2}  Cpl: {3}  Verdict: {4}\n",
                capability.Cp, capability.Cpk, capability.Cpu, capability.Cpl, capability.Verdict);
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(report.Notes))
            sb.AppendLine(report.Notes);
        return sb.ToString();
    }

    private static string Verdict(double percentGrr)
        => percentGrr < 10 ? "acceptable" : percentGrr <= 30 ? "conditional" : "not-acceptable";

    private static double SampleStdDev(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return 0;
        var mean = values.Average();
        var sumSq = values.Sum(value => (value - mean) * (value - mean));
        return Math.Sqrt(sumSq / (values.Count - 1));
    }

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