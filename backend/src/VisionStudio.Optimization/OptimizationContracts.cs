namespace VisionStudio.Optimization;

/// <summary>第三阶段优化目标。排序权重由确定性算法固定，LLM 不参与打分。</summary>
public enum OptimizationObjective
{
    MinimizeFalseNegatives,
    MinimizeFalsePositives,
    MaximizeStability,
    MinimizeCycleTime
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
/// </summary>
public sealed record OptimizationTrial(
    string CandidateId,
    int FalseNegatives = 0,
    int FalsePositives = 0,
    int TruePositives = 0,
    int TrueNegatives = 0,
    double? MeasurementStdDevPx = null,
    double? CycleTimeMs = null);

public sealed record OptimizationRankEntry(
    int Rank,
    string CandidateId,
    IReadOnlyDictionary<string, double> Values,
    double Score,
    IReadOnlyList<string> Metrics,
    string Rationale);

public sealed record OptimizationRanking(
    string PlanId,
    OptimizationObjective Objective,
    IReadOnlyList<OptimizationRankEntry> Ranking,
    string Note);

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