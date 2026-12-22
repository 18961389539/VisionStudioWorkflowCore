namespace VisionStudio.Optimization;

/// <summary>单候选的确定性评估结果：证据状态、约束满足情况、目标评分与可解释明细。</summary>
public sealed record CandidateEvaluation(
    string CandidateId,
    IReadOnlyDictionary<string, double> Values,
    EvaluationEvidenceStatus EvidenceStatus,
    bool ConstraintsSatisfied,
    bool EligibleForRecommendation,
    double Score,
    OptimizationTrial Trial,
    IReadOnlyList<string> Metrics,
    IReadOnlyList<string> EvidenceIssues,
    IReadOnlyList<string> ConstraintViolations)
{
    /// <summary>证据有效且所有硬约束均满足，才允许进入推荐候补。</summary>
    public bool IsUsable => EvidenceStatus == EvaluationEvidenceStatus.Valid && ConstraintsSatisfied;
}

/// <summary>
/// 候选评估器：复用 ParameterRanker 的证据判定/评分，再叠加目标约束（执行时间、标准差等）校验。
/// 证据与约束分开记录，报告可以分别解释“为什么不是有效证据”和“为什么没达到工程约束”。
/// </summary>
public static class CandidateEvaluator
{
    public static CandidateEvaluation Evaluate(
        OptimizationObjective objective,
        OptimizationConstraints constraints,
        OptimizationCandidate candidate,
        OptimizationTrial trial,
        string? nodeId = null)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(trial);

        var plan = new OptimizationPlan(
            PlanId: "candidate-evaluation",
            NodeId: nodeId ?? "node",
            Objective: objective,
            Parameters: [],
            Candidates: [candidate],
            MaxCandidates: 1,
            Strategy: "SingleCandidate",
            Rationale: "评估单个候选方案。");
        var ranking = ParameterRanker.Rank(plan, [trial]);
        var entry = ranking.Ranking.Single();
        var constraintResult = ParameterConstraintValidator.ValidateTrial(trial, constraints);
        var metrics = new List<string>(entry.Metrics);
        metrics.Add(constraintResult.Passed ? "约束=通过" : $"约束=未通过({constraintResult.Violations.Count})");

        return new CandidateEvaluation(
            candidate.CandidateId,
            candidate.Values,
            entry.EvidenceStatus,
            constraintResult.Passed,
            entry.EvidenceStatus == EvaluationEvidenceStatus.Valid && constraintResult.Passed,
            entry.Score,
            trial,
            metrics,
            entry.EvidenceIssues ?? [],
            constraintResult.Violations);
    }
}
