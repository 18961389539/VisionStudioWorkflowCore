namespace VisionStudio.Optimization;

/// <summary>第三阶段优化目标。排序权重由确定性算法固定，LLM 不参与打分。</summary>
public enum OptimizationObjective
{
    MinimizeFalseNegatives,
    MinimizeFalsePositives,
    MaximizeStability,
    MinimizeCycleTime
}

/// <summary>
/// AI 优化评估时对 REVIEW（待人工复核）样本的处置策略，并在报告中显式说明。
/// </summary>
public enum ReviewDispositionPolicy
{
    /// <summary>将 REVIEW 视作 NG（保守防漏检策略）。</summary>
    TreatAsNg,
    /// <summary>将 REVIEW 视作 OK（宽松放行策略，仅在人工复核可兜底时使用）。</summary>
    TreatAsOk,
    /// <summary>将 REVIEW 单独统计为待复核，不计入 OK/NG 已判定混淆矩阵。</summary>
    ExcludeFromJudged,
    /// <summary>将 REVIEW 视作未通过（预期 NG 计漏检、预期 OK 计误检）。</summary>
    TreatAsFailure
}

public static class ReviewDispositionPolicyExtensions
{
    public static string Describe(this ReviewDispositionPolicy policy) => policy switch
    {
        ReviewDispositionPolicy.TreatAsNg => "TreatAsNg（将 REVIEW 归为 NG 进行保守评估）",
        ReviewDispositionPolicy.TreatAsOk => "TreatAsOk（将 REVIEW 归为 OK 进行宽松评估）",
        ReviewDispositionPolicy.ExcludeFromJudged => "ExcludeFromJudged（将 REVIEW 单独统计为待复核，不计入 OK/NG 混淆矩阵）",
        ReviewDispositionPolicy.TreatAsFailure => "TreatAsFailure（将 REVIEW 视为未命中，按预期标签计入漏检或误检）",
        _ => policy.ToString()
    };
}

/// <summary>
/// 候选方案证据状态（2026-12-22 P0 参数优化可信度）：
/// 只有 <see cref="Valid"/> 的候选才可以成为推荐方案；缺失/不足/无效证据必须显式降级并说明原因。
/// </summary>
public enum EvaluationEvidenceStatus
{
    /// <summary>未提供该候选的验证结果。</summary>
    Missing,
    /// <summary>有验证记录但缺正样本/负样本/缺陷类型覆盖等必要条件，无法支撑结论。</summary>
    Insufficient,
    /// <summary>验证数据自相矛盾或包含非法数值（负数、NaN/Infinity、样本数不一致等）。</summary>
    Invalid,
    /// <summary>正负样本与缺陷类型覆盖满足要求，可参与推荐排序。</summary>
    Valid
}

/// <summary>多标签缺陷标注：支持同一样本包含多种缺陷、严重度、区域与关键缺陷标记。</summary>
public sealed record DefectAnnotation(
    string DefectType,
    string Severity = "Major",
    string? RegionId = null,
    bool Critical = false);

/// <summary>单种缺陷类型的独立召回率统计。</summary>
public sealed record DefectRecallMetric(
    string DefectType,
    int ExpectedCount,
    int DetectedCount,
    double Recall,
    bool Critical,
    double? MinRequiredRecall = null,
    bool Passed = true);

/// <summary>按尺寸/位置/角度等维度分段统计的测量误差。</summary>
public sealed record SegmentedMeasurementError(
    string Dimension,
    string Bucket,
    int SampleCount,
    double MeanBias,
    double Mae,
    double Rmse,
    double MaxAbsoluteError);

/// <summary>
/// 统一测量评估指标：
/// 区分同一工件重复采集重复性（RepeatabilityStdDev）、测量偏差（MeanBias）、
/// 平均绝对误差（MAE）、均方根误差（RMSE）、最大/P95 绝对误差、分段误差与单位/坐标系一致性。
/// </summary>
public sealed record MeasurementEvaluationSummary(
    string? Unit,
    string? CoordinateFrame,
    bool UnitConsistent,
    bool CoordinateFrameConsistent,
    string? ConsistencyIssue,
    double? RepeatabilityStdDev,
    double? MeanBias,
    double? Mae,
    double? Rmse,
    double? MaxAbsoluteError,
    double? P95AbsoluteError,
    int RepeatGroupCount,
    int ErrorSampleCount,
    IReadOnlyList<SegmentedMeasurementError> SizeBucketErrors,
    IReadOnlyList<SegmentedMeasurementError> PositionBucketErrors,
    IReadOnlyList<SegmentedMeasurementError> AngleBucketErrors);
/// <summary>一个参数的搜索范围（含当前值，用于把现状纳入候选）。</summary>
public sealed record ParameterRange(
    string Parameter,
    double Min,
    double Max,
    double Step,
    double Current);

/// <summary>一个待验证的参数组合。</summary>
public sealed record OptimizationCandidate(
    string CandidateId,
    IReadOnlyDictionary<string, double> Values);

/// <summary>确定性参数搜索计划。不执行任何运行或设备动作。</summary>
public sealed record OptimizationPlan(
    string PlanId,
    string NodeId,
    OptimizationObjective Objective,
    IReadOnlyList<ParameterRange> Parameters,
    IReadOnlyList<OptimizationCandidate> Candidates,
    int MaxCandidates,
    string Strategy,
    string Rationale);

/// <summary>
/// 一次候选评估结果（由现有数据集验证/离线回放产生后回填）。
/// 缺省指标表示没有证据，排名会显式降级而不是当作 0 处理。
/// 同一 CandidateId 的多条记录会聚合（混淆矩阵求和、重复性取最差、时间取最大值），见 ParameterRanker。
/// </summary>
public sealed record OptimizationTrial(
    string CandidateId,
    int FalseNegatives = 0,
    int FalsePositives = 0,
    int TruePositives = 0,
    int TrueNegatives = 0,
    double? MeasurementStdDevPx = null,
    double? CycleTimeMs = null,
    /// <summary>验证集应覆盖的缺陷类型数（0 = 未声明，不参与覆盖率判定）。</summary>
    int ExpectedDefectTypes = 0,
    /// <summary>验证集实际覆盖的缺陷类型数。</summary>
    int CoveredDefectTypes = 0,
    /// <summary>测量偏差（带符号，px）；评分使用绝对值归一化。</summary>
    double? MeasurementBiasPx = null,
    /// <summary>P95 执行时间（ms），与 P99 一起用于节拍与长尾评分。</summary>
    double? P95CycleTimeMs = null,
    /// <summary>P99 执行时间（ms）。</summary>
    double? P99CycleTimeMs = null,
    /// <summary>参数变化敏感度（同一参数扰动下输出变化量）；越低越稳定，0 合法。</summary>
    double? ParameterSensitivity = null,
    /// <summary>显式正样本数；提供时必须等于 TruePositives + FalseNegatives。</summary>
    int? PositiveSamples = null,
    /// <summary>显式负样本数；提供时必须等于 TrueNegatives + FalsePositives。</summary>
    int? NegativeSamples = null,
    /// <summary>验证集样本总数；提供时必须等于正样本 + 负样本（ExcludeFromJudged 模式下加上未计入的 REVIEW 样本数）。</summary>
    int? ValidationSampleCount = null,
    /// <summary>执行异常（超时/节点失败等）次数；异常按期望标签保守计入漏检或误检，同时在此单独披露。</summary>
    int ExecutionErrors = 0,
    /// <summary>判定为 REVIEW（待人工复核）的样本数。</summary>
    int ReviewCount = 0,
    /// <summary>判定为 UNKNOWN（未知）的样本数。</summary>
    int UnknownCount = 0,
    /// <summary>判定为 SKIPPED 的样本数。</summary>
    int SkippedCount = 0,
    /// <summary>判定为 CANCELLED 的样本数。</summary>
    int CancelledCount = 0,
    /// <summary>本次评估使用的 REVIEW 处置策略。</summary>
    ReviewDispositionPolicy ReviewPolicy = ReviewDispositionPolicy.TreatAsNg,
    /// <summary>每种缺陷类型的独立召回率明细。</summary>
    IReadOnlyList<DefectRecallMetric>? DefectRecalls = null,
    /// <summary>重构后的测量统计（重复性、偏差、MAE、RMSE、分段误差与单位/坐标系一致性）。</summary>
    MeasurementEvaluationSummary? Measurement = null);

public sealed record OptimizationRankEntry(
    int Rank,
    string CandidateId,
    IReadOnlyDictionary<string, double> Values,
    double Score,
    IReadOnlyList<string> Metrics,
    string Rationale,
    /// <summary>该候选的证据状态；仅 Valid 可以成为推荐方案。</summary>
    EvaluationEvidenceStatus EvidenceStatus = EvaluationEvidenceStatus.Missing,
    /// <summary>证据问题码/说明（无样本、覆盖率不足、非法数值等）。</summary>
    IReadOnlyList<string>? EvidenceIssues = null);

public sealed record OptimizationRanking(
    string PlanId,
    OptimizationObjective Objective,
    IReadOnlyList<OptimizationRankEntry> Ranking,
    string Note,
    /// <summary>推荐方案 ID；所有候选均无有效证据时为 null（明确无可用方案）。</summary>
    string? RecommendedCandidateId = null);

public sealed record OptimizationPlanRequest(
    string NodeId,
    OptimizationObjective Objective,
    IReadOnlyList<ParameterRange> Parameters,
    int MaxCandidates = 48);

public sealed record OptimizationRankRequest(
    OptimizationPlan Plan,
    IReadOnlyList<OptimizationTrial> Trials);
public sealed record OptimizationRankResponse(
    string SuggestionId,
    OptimizationRanking Ranking);