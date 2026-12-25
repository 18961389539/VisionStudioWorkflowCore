namespace VisionStudio.Engine.Measurements;

internal static class MsaMath
{
    public static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 6) : value;

    public static double SampleVariance(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return 0;
        var mean = values.Average();
        var sumSq = values.Sum(value => (value - mean) * (value - mean));
        return sumSq / (values.Count - 1);
    }

    public static double SampleStdDev(IReadOnlyList<double> values) => Math.Sqrt(SampleVariance(values));

    /// <summary>对等间隔序列做最小二乘斜率（x 取 0..n-1）。</summary>
    public static double Slope(IReadOnlyList<double> values)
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

    /// <summary>t 分布 95% 双侧临界值 t(0.975, df)：df≤30 查表，df&gt;30 用 1.96+2.4/df 近似。</summary>
    public static double TCritical95(int df)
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
}

public static class MsaGrrAnalyzer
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
            MsaMath.Round(ev), MsaMath.Round(av), MsaMath.Round(grr), MsaMath.Round(pv), MsaMath.Round(tv),
            MsaMath.Round(tv <= 0 ? 0 : ev / tv * 100),
            MsaMath.Round(tv <= 0 ? 0 : av / tv * 100),
            MsaMath.Round(pctGrr),
            MsaMath.Round(tv <= 0 ? 0 : pv / tv * 100),
            MsaMath.Round(ndc),
            Verdict(pctGrr),
            GrrStandardDeviation: MsaMath.Round(sigmaGrr),
            RepeatabilityStdDev: MsaMath.Round(sigmaError),
            ReproducibilityStdDev: MsaMath.Round(sigmaAppr),
            ExpandedUncertainty: MsaMath.Round(coverageFactor * sigmaGrr),
            CoverageFactor: coverageFactor);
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
        var betweenVar = MsaMath.SampleVariance(loadMeans);

        var within = Math.Sqrt(withinVar);
        var between = Math.Sqrt(Math.Max(0, betweenVar));
        var total = Math.Sqrt(within * within + between * between);
        var verdict = total <= 0 ? "acceptable" : "review";
        return new LoadingRepeatabilityResult(loads.Count, repeats, MsaMath.Round(within), MsaMath.Round(between), MsaMath.Round(total), verdict);
    }

    private static string Verdict(double percentGrr)
        => percentGrr < 10 ? "acceptable" : percentGrr <= 30 ? "conditional" : "not-acceptable";
}
