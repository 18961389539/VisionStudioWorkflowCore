using VisionStudio.Abstractions;

namespace VisionStudio.Api.Shadow;

public sealed record ShadowComparisonMetrics(
    long TotalCompared,
    long PrimaryOk,
    long PrimaryNg,
    long PrimaryReview,
    long PrimaryError,
    long ShadowOk,
    long ShadowNg,
    long ShadowReview,
    long ShadowError,
    long DisagreementCount,
    double AgreementRate,
    double PrimaryAverageDurationMs,
    double PrimaryP99DurationMs,
    double ShadowAverageDurationMs,
    double ShadowP99DurationMs);

/// <summary>
/// 影子运行结果比对器：使用统一 <see cref="QualityDisposition"/> 口径统计正式配方与候选配方的
/// OK/NG/REVIEW/ERROR 分布、平均耗时、P99 耗时与判定不一致数量。
/// </summary>
public sealed class ShadowResultComparer
{
    private readonly object _sync = new();
    private long _total;
    private long _primaryOk, _primaryNg, _primaryReview, _primaryError;
    private long _shadowOk, _shadowNg, _shadowReview, _shadowError;
    private long _disagreements;
    private readonly List<double> _primaryDurations = [];
    private readonly List<double> _shadowDurations = [];

    public bool RecordComparison(
        string primaryDispositionRaw,
        double primaryDurationMs,
        string shadowDispositionRaw,
        double shadowDurationMs,
        bool shadowSuccess)
    {
        var primary = QualityDispositions.Parse(primaryDispositionRaw);
        var shadow = QualityDispositions.Resolve(shadowSuccess, shadowDispositionRaw);
        var disagreed = primary != shadow;

        lock (_sync)
        {
            _total++;
            switch (primary)
            {
                case QualityDisposition.Ok: _primaryOk++; break;
                case QualityDisposition.Ng: _primaryNg++; break;
                case QualityDisposition.Review: _primaryReview++; break;
                default: _primaryError++; break;
            }
            switch (shadow)
            {
                case QualityDisposition.Ok: _shadowOk++; break;
                case QualityDisposition.Ng: _shadowNg++; break;
                case QualityDisposition.Review: _shadowReview++; break;
                default: _shadowError++; break;
            }
            if (disagreed) _disagreements++;
            if (double.IsFinite(primaryDurationMs) && primaryDurationMs >= 0) _primaryDurations.Add(primaryDurationMs);
            if (double.IsFinite(shadowDurationMs) && shadowDurationMs >= 0) _shadowDurations.Add(shadowDurationMs);
        }

        return disagreed;
    }

    public ShadowComparisonMetrics Snapshot()
    {
        lock (_sync)
        {
            var pSorted = _primaryDurations.OrderBy(x => x).ToArray();
            var sSorted = _shadowDurations.OrderBy(x => x).ToArray();
            return new ShadowComparisonMetrics(
                TotalCompared: _total,
                PrimaryOk: _primaryOk,
                PrimaryNg: _primaryNg,
                PrimaryReview: _primaryReview,
                PrimaryError: _primaryError,
                ShadowOk: _shadowOk,
                ShadowNg: _shadowNg,
                ShadowReview: _shadowReview,
                ShadowError: _shadowError,
                DisagreementCount: _disagreements,
                AgreementRate: _total > 0 ? (double)(_total - _disagreements) / _total : 1.0,
                PrimaryAverageDurationMs: pSorted.Length > 0 ? pSorted.Average() : 0,
                PrimaryP99DurationMs: Percentile(pSorted, 0.99),
                ShadowAverageDurationMs: sSorted.Length > 0 ? sSorted.Average() : 0,
                ShadowP99DurationMs: Percentile(sSorted, 0.99));
        }
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var idx = (sorted.Length - 1) * p;
        var lo = (int)Math.Floor(idx);
        var hi = (int)Math.Ceiling(idx);
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }
}
