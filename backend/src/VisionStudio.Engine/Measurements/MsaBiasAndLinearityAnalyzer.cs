namespace VisionStudio.Engine.Measurements;

public static class MsaBiasAndLinearityAnalyzer
{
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
        var sd = MsaMath.SampleStdDev(measurements);
        var bias = mean - reference;
        var se = sd / Math.Sqrt(measurements.Count);
        var t = se <= 0 ? (Math.Abs(bias) <= 1e-12 ? 0 : double.PositiveInfinity) : bias / se;
        const double z = 1.959963984540054; // 95% 双侧
        var half = z * se;
        var significant = se <= 0 ? Math.Abs(bias) > 1e-12 : Math.Abs(t) > z;
        return new BiasResult(measurements.Count, reference, MsaMath.Round(mean), MsaMath.Round(sd), MsaMath.Round(bias),
            MsaMath.Round(tolerance is > 0 ? bias / tolerance.Value * 100 : 0), MsaMath.Round(t), MsaMath.Round(bias - half), MsaMath.Round(bias + half), significant);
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
                    MsaMath.Round(g.Key), measured.Length, MsaMath.Round(meanMeasured),
                    MsaMath.Round(meanMeasured - g.Key), MsaMath.Round(MsaMath.SampleStdDev(measured)));
            })
            .ToArray();
        var distinctReferences = referenceSummaries.Length;
        var minReplicates = referenceSummaries.Min(summary => summary.Replicates);
        var referenceRange = samples.Max(s => s.Reference) - samples.Min(s => s.Reference);
        var meanBias = samples.Average(s => s.Measured - s.Reference);

        // 参考值全部相同（sxx=0）时斜率/线性不可估计，不能谎报 acceptable；仍如实报告分组与偏倚。
        if (sxx <= 0 || distinctReferences < 2)
            return new LinearityResult(
                n, 0, MsaMath.Round(meanY), double.NaN, double.NaN, "not-estimable",
                MsaMath.Round(meanBias), double.NaN, 0, double.NaN, double.NaN, double.NaN,
                MsaMath.Round(referenceRange), distinctReferences, minReplicates, referenceSummaries);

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
            var halfWidth = MsaMath.TCritical95(n - 2) * slopeStdError;
            ciLow = slope - halfWidth;
            ciHigh = slope + halfWidth;
        }

        var verdict = linearity <= 1e-6 || r2 >= 0.98 ? "acceptable" : "review";
        return new LinearityResult(
            n, MsaMath.Round(slope), MsaMath.Round(intercept), MsaMath.Round(r2), MsaMath.Round(linearity), verdict,
            MsaMath.Round(meanBias), MsaMath.Round(residualSd), MsaMath.Round(maxAbsResidual),
            MsaMath.Round(slopeStdError), MsaMath.Round(ciLow), MsaMath.Round(ciHigh),
            MsaMath.Round(referenceRange), distinctReferences, minReplicates, referenceSummaries);
    }
}
