namespace VisionStudio.Abstractions;

/// <summary>
/// 数据集验证、验收报告与 AI 调参共用的混淆矩阵。
/// 已判定准确率只统计四类已判定结果；自动覆盖率以全部已标签样本为分母。
/// 漏放与误检的分母分别使用真 NG、真 OK 总数，零分母时返回 null 表示无样本。
/// </summary>
public sealed record QualityConfusionMatrix(
    int ExpectedOkTotal = 0,
    int ExpectedNgTotal = 0,
    int UnlabeledTotal = 0,
    int TrueOk = 0,
    int TrueNg = 0,
    int FalseOk = 0,
    int FalseNg = 0,
    int Review = 0,
    int Error = 0,
    int Unknown = 0,
    int Skipped = 0,
    int Cancelled = 0,
    int ExpectedOkReview = 0,
    int ExpectedNgReview = 0,
    int ExpectedOkError = 0,
    int ExpectedNgError = 0,
    int ExpectedOkUnknown = 0,
    int ExpectedNgUnknown = 0,
    int ExpectedOkSkipped = 0,
    int ExpectedNgSkipped = 0,
    int ExpectedOkCancelled = 0,
    int ExpectedNgCancelled = 0)
{
    public int LabeledTotal => ExpectedOkTotal + ExpectedNgTotal;

    public int JudgedTotal => TrueOk + TrueNg + FalseOk + FalseNg;

    public double? JudgedAccuracy => JudgedTotal == 0
        ? null
        : (double)(TrueOk + TrueNg) / JudgedTotal;

    public double? AutomaticCoverage => LabeledTotal == 0
        ? null
        : (double)JudgedTotal / LabeledTotal;

    /// <summary>误检率：真 OK 中被自动判为 NG 的比例。</summary>
    public double? FalsePositiveRate => ExpectedOkTotal == 0
        ? null
        : (double)FalseNg / ExpectedOkTotal;

    /// <summary>漏放率：真 NG 中被自动判为 OK 的比例。</summary>
    public double? FalseNegativeRate => ExpectedNgTotal == 0
        ? null
        : (double)FalseOk / ExpectedNgTotal;

    public double? ExpectedNgReviewRate => ExpectedNgTotal == 0
        ? null
        : (double)ExpectedNgReview / ExpectedNgTotal;

    public double? ExpectedNgErrorRate => ExpectedNgTotal == 0
        ? null
        : (double)ExpectedNgError / ExpectedNgTotal;

    public double? ExpectedNgUnknownRate => ExpectedNgTotal == 0
        ? null
        : (double)ExpectedNgUnknown / ExpectedNgTotal;

    public double? ExpectedNgUnresolvedRate => ExpectedNgTotal == 0
        ? null
        : (double)(ExpectedNgReview + ExpectedNgError + ExpectedNgUnknown
            + ExpectedNgSkipped + ExpectedNgCancelled) / ExpectedNgTotal;
}
