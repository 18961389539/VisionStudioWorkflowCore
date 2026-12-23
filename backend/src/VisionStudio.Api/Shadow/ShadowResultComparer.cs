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
    double? AgreementRate,
    double PrimaryAverageDurationMs,
    double PrimaryP99DurationMs,
    double ShadowAverageDurationMs,
    double ShadowP99DurationMs,
    long FrameConsistencyChecked = 0,
    long FrameConsistencyMatched = 0,
    long FrameConsistencyMismatched = 0,
    double? FrameConsistencyRate = null,
    long ValidComparableCount = 0,
    long ComparableDisagreementCount = 0,
    long FrameMissingCount = 0,
    double? FrameVerificationCoverageRate = null,
    double? FrameSameRate = null);

/// <summary>
/// 影子运行结果比对器：使用统一 <see cref="QualityDisposition"/> 口径统计正式配方与候选配方的
/// OK/NG/REVIEW/ERROR 分布、有界窗口分位数/平均耗时与判定不一致数量。
/// 零样本时 <see cref="ShadowComparisonMetrics.AgreementRate"/> 返回 null（样本不足），避免误导为 100%。
/// </summary>
public sealed class ShadowResultComparer(int durationWindowSize = ShadowResultComparer.DefaultDurationWindowSize)
{
    public const int DefaultDurationWindowSize = 4096;

    private readonly object _sync = new();
    private long _total;
    private long _primaryOk, _primaryNg, _primaryReview, _primaryError;
    private long _shadowOk, _shadowNg, _shadowReview, _shadowError;
    private long _disagreements;
    private long _frameChecked;
    private long _frameMatched;
    private long _frameMismatched;
    private long _frameMissing;
    private long _comparableDisagreements;
    private readonly BoundedDurationWindow _primaryDurations = new(Math.Max(16, durationWindowSize));
    private readonly BoundedDurationWindow _shadowDurations = new(Math.Max(16, durationWindowSize));

    public bool RecordComparison(
        string primaryDispositionRaw,
        double primaryDurationMs,
        string shadowDispositionRaw,
        double shadowDurationMs,
        bool shadowSuccess,
        string? primaryFrameHash = null,
        string? shadowFrameHash = null)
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
            if (!string.IsNullOrWhiteSpace(primaryFrameHash) && !string.IsNullOrWhiteSpace(shadowFrameHash))
            {
                _frameChecked++;
                if (string.Equals(primaryFrameHash.Trim(), shadowFrameHash.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    _frameMatched++;
                    if (disagreed) _comparableDisagreements++;
                }
                else
                    _frameMismatched++;
            }
            else
            {
                _frameMissing++;
            }
            if (double.IsFinite(primaryDurationMs) && primaryDurationMs >= 0) _primaryDurations.Add(primaryDurationMs);
            if (double.IsFinite(shadowDurationMs) && shadowDurationMs >= 0) _shadowDurations.Add(shadowDurationMs);
        }

        return disagreed;
    }

    public ShadowComparisonMetrics Snapshot()
    {
        lock (_sync)
        {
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
                AgreementRate: _frameMatched > 0
                    ? (double)(_frameMatched - _comparableDisagreements) / _frameMatched
                    : null,
                PrimaryAverageDurationMs: _primaryDurations.Average,
                PrimaryP99DurationMs: _primaryDurations.Percentile(0.99),
                ShadowAverageDurationMs: _shadowDurations.Average,
                ShadowP99DurationMs: _shadowDurations.Percentile(0.99),
                FrameConsistencyChecked: _frameChecked,
                FrameConsistencyMatched: _frameMatched,
                FrameConsistencyMismatched: _frameMismatched,
                FrameConsistencyRate: _frameChecked > 0 ? (double)_frameMatched / _frameChecked : null,
                ValidComparableCount: _frameMatched,
                ComparableDisagreementCount: _comparableDisagreements,
                FrameMissingCount: _frameMissing,
                FrameVerificationCoverageRate: _total > 0 ? (double)_frameChecked / _total : null,
                FrameSameRate: _frameChecked > 0 ? (double)_frameMatched / _frameChecked : null);
        }
    }

    private sealed class BoundedDurationWindow(int capacity)
    {
        private readonly double[] _ring = new double[capacity];
        private int _head;
        private int _count;
        private long _totalCount;
        private double _totalSum;

        public void Add(double value)
        {
            _ring[_head] = value;
            _head = (_head + 1) % _ring.Length;
            if (_count < _ring.Length) _count++;
            _totalCount++;
            _totalSum += value;
        }

        public double Average => _totalCount > 0 ? _totalSum / _totalCount : 0;

        public double Percentile(double p)
        {
            if (_count == 0) return 0;
            var snapshot = new double[_count];
            Array.Copy(_ring, snapshot, _count);
            Array.Sort(snapshot);
            var idx = (snapshot.Length - 1) * p;
            var lo = (int)Math.Floor(idx);
            var hi = (int)Math.Ceiling(idx);
            return lo == hi ? snapshot[lo] : snapshot[lo] + (snapshot[hi] - snapshot[lo]) * (idx - lo);
        }
    }
}
