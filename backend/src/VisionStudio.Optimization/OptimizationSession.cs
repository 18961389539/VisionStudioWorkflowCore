using System.Globalization;

namespace VisionStudio.Optimization;

public enum OptimizationSessionStatus
{
    Pending,
    Running,
    AwaitingApproval,
    Adopting,
    Adopted,
    RecoveryRequired,
    Rejected,
    NoUsableCandidate,
    Failed
}

/// <summary>自动调参会话请求：自然语言目标/约束 + 节点 + 已标注数据集 + 可选搜索范围。</summary>
public sealed record OptimizationSessionRequest(
    string NodeId,
    string DatasetId,
    string RequirementText,
    IReadOnlyList<ParameterRange>? Ranges = null,
    int MaxCandidates = 16,
    OptimizationObjective? ObjectiveOverride = null,
    double HoldoutFraction = 0.3,
    IReadOnlyDictionary<string, double>? CurrentParameters = null,
    string? WorkflowId = null,
    /// <summary>候选参数将被写回的基线工作流 JSON 快照（不透明字符串，用于采用方案时生成新版本）。</summary>
    string? WorkflowJson = null,
    /// <summary>可选：由服务预先分配的会话 ID。</summary>
    string? SessionId = null,
    /// <summary>AI 优化评估时对 REVIEW 样本的处置策略，默认 TreatAsNg，并在报告中显式说明。</summary>
    ReviewDispositionPolicy ReviewPolicy = ReviewDispositionPolicy.TreatAsNg,
    /// <summary>优化启动时绑定的配方 ID（可选）。</summary>
    string? BaseJobId = null,
    /// <summary>优化启动时对应的配方版本号（可选）。</summary>
    int? BaseJobVersion = null,
    /// <summary>优化启动时基线工作流内容哈希。</summary>
    string? BaseWorkflowHash = null,
    /// <summary>数据集防泄漏分组拆分策略。</summary>
    DatasetSplitStrategy SplitStrategy = DatasetSplitStrategy.ByProductSerialNumber,
    /// <summary>确定性拆分随机种子。</summary>
    string SplitSeed = "optimization-holdout-v1",
    /// <summary>关键缺陷最低召回率要求（0..1，未配置且缺陷标记为 Critical 时默认 1.0）。</summary>
    double? MinCriticalDefectRecall = null,
    /// <summary>按缺陷类型配置的最低召回率要求（0..1）。</summary>
    IReadOnlyDictionary<string, double>? MinDefectRecallByType = null);

public sealed record OptimizationMetricsSnapshot(
    string? CandidateId,
    int SampleCount,
    int PositiveSamples,
    int NegativeSamples,
    int FalseNegatives,
    int FalsePositives,
    int Errors,
    double? FalseNegativeRate,
    double? FalsePositiveRate,
    double? MeasurementStdDevPx,
    double? MeasurementBiasPx,
    double? AverageCycleTimeMs,
    double? P95CycleTimeMs,
    double? P99CycleTimeMs,
    double? ValidationAccuracy,
    int ExpectedDefectTypes,
    int CoveredDefectTypes,
    EvaluationEvidenceStatus EvidenceStatus,
    int ReviewCount = 0,
    double? PendingReviewRate = null,
    ReviewDispositionPolicy ReviewPolicy = ReviewDispositionPolicy.TreatAsNg,
    MeasurementEvaluationSummary? Measurement = null)
{
    public static OptimizationMetricsSnapshot FromTrial(string? candidateId, OptimizationTrial? trial, EvaluationEvidenceStatus status)
    {
        if (trial is null)
            return new OptimizationMetricsSnapshot(candidateId, 0, 0, 0, 0, 0, 0, null, null, null, null, null, null, null, null, 0, 0, status);
        var positive = (long)trial.TruePositives + trial.FalseNegatives;
        var negative = (long)trial.TrueNegatives + trial.FalsePositives;
        var total = positive + negative;
        var sampleDenominator = trial.ValidationSampleCount is > 0 ? trial.ValidationSampleCount.Value : total;
        return new OptimizationMetricsSnapshot(
            candidateId,
            SampleCount: (int)Math.Min(int.MaxValue, total),
            PositiveSamples: (int)Math.Min(int.MaxValue, positive),
            NegativeSamples: (int)Math.Min(int.MaxValue, negative),
            trial.FalseNegatives,
            trial.FalsePositives,
            trial.ExecutionErrors,
            FalseNegativeRate: positive > 0 ? (double)trial.FalseNegatives / positive : null,
            FalsePositiveRate: negative > 0 ? (double)trial.FalsePositives / negative : null,
            trial.MeasurementStdDevPx,
            trial.MeasurementBiasPx,
            trial.CycleTimeMs,
            trial.P95CycleTimeMs,
            trial.P99CycleTimeMs,
            ValidationAccuracy: total > 0 ? (double)(trial.TruePositives + trial.TrueNegatives) / total : null,
            ExpectedDefectTypes: trial.ExpectedDefectTypes,
            CoveredDefectTypes: trial.CoveredDefectTypes,
            status,
            ReviewCount: trial.ReviewCount,
            PendingReviewRate: sampleDenominator > 0 ? (double)trial.ReviewCount / sampleDenominator : null,
            ReviewPolicy: trial.ReviewPolicy,
            Measurement: trial.Measurement);
    }
}

public sealed record OptimizationBeforeAfterMetric(string Metric, string Before, string After);

public sealed record OptimizationCandidateReport(
    string CandidateId,
    IReadOnlyDictionary<string, double> Values,
    EvaluationEvidenceStatus EvidenceStatus,
    bool ConstraintsSatisfied,
    bool EligibleForRecommendation,
    bool OnParetoFront,
    bool HoldoutEvaluated,
    bool HoldoutPassed,
    double Score,
    OptimizationMetricsSnapshot Metrics,
    IReadOnlyList<string> MetricNotes,
    IReadOnlyList<string> EvidenceIssues,
    IReadOnlyList<string> ConstraintViolations);

/// <summary>自动调参报告：完整解释“输入 → 候选 → 隔离验证 → 独立复核 → 前后对比”。</summary>
public sealed record OptimizationReport(
    string SessionId,
    string NodeId,
    string DatasetId,
    string RequirementText,
    OptimizationObjective Objective,
    string ObjectiveReason,
    OptimizationConstraints Constraints,
    IReadOnlyList<string> RecognizedClauses,
    IReadOnlyList<string> Warnings,
    OptimizationPlan Plan,
    OptimizationRanking Ranking,
    OptimizationCandidateReport? Baseline,
    OptimizationCandidateReport? Recommended,
    IReadOnlyList<OptimizationBeforeAfterMetric> BeforeAfter,
    IReadOnlyList<string> ParetoFrontCandidateIds,
    HoldoutValidationResult? Holdout,
    IReadOnlyList<OptimizationFailedSample> BaselineFailedSamples,
    IReadOnlyList<OptimizationCandidateReport> Candidates,
    string Summary,
    DateTimeOffset GeneratedAt,
    ReviewDispositionPolicy ReviewPolicy = ReviewDispositionPolicy.TreatAsNg,
    string? ReviewPolicyDescription = null,
    HoldoutValidationResult? FinalAcceptance = null,
    DatasetSplitStrategy SplitStrategy = DatasetSplitStrategy.ByProductSerialNumber,
    string? SplitSummary = null);

public sealed record OptimizationSession(
    string SessionId,
    OptimizationSessionStatus Status,
    OptimizationSessionRequest Request,
    OptimizationReport? Report,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? DecidedBy = null,
    DateTimeOffset? DecidedAt = null,
    string? DecisionNote = null,
    string? AdoptedCandidateId = null,
    string? AdoptedJobId = null,
    int? AdoptedJobVersion = null,
    string? AdoptionIdempotencyKey = null);

/// <summary>优化前后对比表构建（固定口径，UI 与报告共用）。</summary>
public static class OptimizationBeforeAfter
{
    public static IReadOnlyList<OptimizationBeforeAfterMetric> Build(
        OptimizationMetricsSnapshot? baseline,
        OptimizationMetricsSnapshot? recommended)
    {
        if (baseline is null || recommended is null) return [];
        return
        [
            new("样本数量", Count(baseline.SampleCount), Count(recommended.SampleCount)),
            new("漏检数量", Count(baseline.FalseNegatives), Count(recommended.FalseNegatives)),
            new("误检数量", Count(baseline.FalsePositives), Count(recommended.FalsePositives)),
            new("漏检率", Rate(baseline.FalseNegativeRate), Rate(recommended.FalseNegativeRate)),
            new("误检率", Rate(baseline.FalsePositiveRate), Rate(recommended.FalsePositiveRate)),
            new("测量标准差", Px(baseline.MeasurementStdDevPx), Px(recommended.MeasurementStdDevPx)),
            new("平均执行时间", Milliseconds(baseline.AverageCycleTimeMs), Milliseconds(recommended.AverageCycleTimeMs)),
            new("P99执行时间", Milliseconds(baseline.P99CycleTimeMs), Milliseconds(recommended.P99CycleTimeMs)),
            new("验证集准确率", Rate(baseline.ValidationAccuracy), Rate(recommended.ValidationAccuracy)),
            new("执行异常", Count(baseline.Errors), Count(recommended.Errors))
        ];
    }

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Rate(double? value) => value is { } ratio ? $"{ratio * 100:0.##}%" : "不可判定";
    private static string Px(double? value) => value is { } number ? $"{number:0.###} px" : "—";
    private static string Milliseconds(double? value) => value is { } number ? $"{number:0.#} ms" : "—";
}
