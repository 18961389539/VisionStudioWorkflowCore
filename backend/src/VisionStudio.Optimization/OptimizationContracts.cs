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
    /// <summary>验证集样本总数；提供时必须等于正样本 + 负样本。</summary>
    int? ValidationSampleCount = null,
    /// <summary>执行异常（超时/节点失败等）次数；异常按期望标签保守计入漏检或误检，同时在此单独披露。</summary>
    int ExecutionErrors = 0);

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