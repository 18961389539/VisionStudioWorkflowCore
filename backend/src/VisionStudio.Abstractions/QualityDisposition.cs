namespace VisionStudio.Abstractions;

/// <summary>
/// 统一质量判定类型：生产控制台、历史追溯、数据集验证、AI 调参与报表共用同一基础判定语义。
/// 未知或缺失判定一律归为 <see cref="Unknown"/>，不得默认作为 <see cref="Ok"/>。
/// </summary>
public enum QualityDisposition
{
    Unknown,
    Ok,
    Ng,
    Review,
    Error,
    Skipped,
    Cancelled
}

/// <summary>按统一质量判定分类的计数快照。</summary>
public sealed record QualityDispositionCounts(
    long Ok = 0,
    long Ng = 0,
    long Review = 0,
    long Error = 0,
    long Unknown = 0,
    long Skipped = 0,
    long Cancelled = 0)
{
    public long Total => Ok + Ng + Review + Error + Unknown + Skipped + Cancelled;
}

/// <summary>人工复核统计（用于计算人工复核通过率及复核前后对比）。</summary>
public sealed record ManualReviewCounts(
    long TotalReviewed = 0,
    long PassedToOk = 0,
    long RejectedToNg = 0);

/// <summary>
/// 统一质量指标口径（百分比以 0..1 比例返回）：
/// - FirstPassYield: 一次直接通过率 = 初始 OK / 总数
/// - JudgedPassRate: 已判定产品合格率 = 当前 OK / (当前 OK + 当前 NG)
/// - PendingReviewRate: 待复核比例 = 当前 REVIEW / 总数
/// - SystemErrorRate: 系统异常率 = 当前 ERROR / 总数
/// - ManualReviewPassRate: 人工复核通过率 = 复核通过(OK)数 / 已人工复核总数
/// - FinalPassRate: 最终合格率 = 当前(复核后) OK / 总数
/// </summary>
public sealed record QualityMetricsSummary(
    long Total,
    long Ok,
    long Ng,
    long Review,
    long Error,
    long Unknown,
    long Skipped,
    long Cancelled,
    long InitialOk,
    long InitialNg,
    long InitialReview,
    long ManualReviewTotal,
    long ManualReviewPassed,
    double? FirstPassYield,
    double? JudgedPassRate,
    double? PendingReviewRate,
    double? SystemErrorRate,
    double? ManualReviewPassRate,
    double? FinalPassRate);

/// <summary>统一质量判定解析、序列化与六项核心指标计算。</summary>
public static class QualityDispositions
{
    public static QualityDisposition Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return QualityDisposition.Unknown;
        return value.Trim().ToUpperInvariant() switch
        {
            "OK" => QualityDisposition.Ok,
            "NG" => QualityDisposition.Ng,
            "REVIEW" => QualityDisposition.Review,
            "ERROR" => QualityDisposition.Error,
            "SKIPPED" => QualityDisposition.Skipped,
            "CANCELLED" or "CANCELED" => QualityDisposition.Cancelled,
            _ => QualityDisposition.Unknown
        };
    }

    /// <summary>
    /// 结合执行是否成功解析最终质量判定：
    /// - 执行失败时：取消 -> Cancelled，跳过 -> Skipped，其余 -> Error；
    /// - 执行成功时：仅识别明确的 OK/NG/REVIEW/ERROR/SKIPPED/CANCELLED，缺失或未知一律为 Unknown。
    /// </summary>
    public static QualityDisposition Resolve(
        bool executionSuccess,
        string? rawDisposition,
        string? errorCode = null,
        bool isCancelled = false)
    {
        if (!executionSuccess)
        {
            var parsed = Parse(rawDisposition);
            if (isCancelled
                || string.Equals(errorCode, "Cancelled", StringComparison.OrdinalIgnoreCase)
                || parsed == QualityDisposition.Cancelled)
                return QualityDisposition.Cancelled;
            if (parsed == QualityDisposition.Skipped)
                return QualityDisposition.Skipped;
            return QualityDisposition.Error;
        }

        return Parse(rawDisposition);
    }

    public static string ToWireString(this QualityDisposition disposition) => disposition switch
    {
        QualityDisposition.Ok => "OK",
        QualityDisposition.Ng => "NG",
        QualityDisposition.Review => "REVIEW",
        QualityDisposition.Error => "ERROR",
        QualityDisposition.Skipped => "SKIPPED",
        QualityDisposition.Cancelled => "CANCELLED",
        _ => "UNKNOWN"
    };

    public static QualityMetricsSummary ComputeMetrics(
        QualityDispositionCounts current,
        QualityDispositionCounts? initial = null,
        ManualReviewCounts? manualReview = null)
    {
        var total = current.Total;
        var init = initial ?? current;
        var review = manualReview ?? new ManualReviewCounts();
        var judged = current.Ok + current.Ng;

        return new QualityMetricsSummary(
            Total: total,
            Ok: current.Ok,
            Ng: current.Ng,
            Review: current.Review,
            Error: current.Error,
            Unknown: current.Unknown,
            Skipped: current.Skipped,
            Cancelled: current.Cancelled,
            InitialOk: init.Ok,
            InitialNg: init.Ng,
            InitialReview: init.Review,
            ManualReviewTotal: review.TotalReviewed,
            ManualReviewPassed: review.PassedToOk,
            FirstPassYield: total > 0 ? (double)init.Ok / total : null,
            JudgedPassRate: judged > 0 ? (double)current.Ok / judged : null,
            PendingReviewRate: total > 0 ? (double)current.Review / total : null,
            SystemErrorRate: total > 0 ? (double)current.Error / total : null,
            ManualReviewPassRate: review.TotalReviewed > 0 ? (double)review.PassedToOk / review.TotalReviewed : null,
            FinalPassRate: total > 0 ? (double)current.Ok / total : null);
    }
}
