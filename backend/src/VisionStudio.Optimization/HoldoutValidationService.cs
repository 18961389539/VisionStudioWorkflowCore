using System.Security.Cryptography;
using System.Text;

namespace VisionStudio.Optimization;

public sealed record OptimizationDatasetSplit(
    IReadOnlyList<OptimizationDatasetItem> Tuning,
    IReadOnlyList<OptimizationDatasetItem> Holdout);

public sealed record HoldoutValidationResult(
    string CandidateId,
    bool Performed,
    bool Passed,
    int ItemCount,
    EvaluationEvidenceStatus EvidenceStatus,
    bool ConstraintsSatisfied,
    IReadOnlyList<string> Violations,
    OptimizationTrial? Trial,
    string Summary);

/// <summary>
/// 独立验证集服务：调参阶段与复核阶段使用互不重叠的数据子集（按 ItemId 哈希分层抽样，确定性可复现）。
/// 候选只有在独立验证集上同样满足“证据有效 + 硬约束通过”才允许推荐，防止对调参集过拟合。
/// </summary>
public sealed class HoldoutValidationService(DatasetTrialExecutor executor)
{
    public static OptimizationDatasetSplit Split(
        IReadOnlyList<OptimizationDatasetItem> items,
        double holdoutFraction = 0.3,
        string seed = "optimization-holdout-v1")
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0) return new OptimizationDatasetSplit([], []);
        var fraction = Math.Clamp(holdoutFraction, 0, 0.5);
        if (fraction <= 0) return new OptimizationDatasetSplit(items, []);

        var holdoutIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in items
                     .GroupBy(item => NormalizeExpected(item.ExpectedDisposition), StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group
                .OrderBy(item => StableHash(seed + "|" + item.ItemId), StringComparer.Ordinal)
                .ThenBy(item => item.ItemId, StringComparer.Ordinal)
                .ToArray();
            // 每类至少留 2 条才能同时保留调参样本与独立验证样本，并维持正负样本证据完整性。
            if (ordered.Length < 2) continue;
            var holdoutCount = Math.Clamp((int)Math.Round(ordered.Length * fraction, MidpointRounding.AwayFromZero), 1, ordered.Length - 1);
            foreach (var item in ordered.OrderByDescending(item => StableHash(seed + "|" + item.ItemId), StringComparer.Ordinal)
                         .ThenBy(item => item.ItemId, StringComparer.Ordinal)
                         .Take(holdoutCount))
                holdoutIds.Add(item.ItemId);
        }

        var holdout = items.Where(item => holdoutIds.Contains(item.ItemId)).ToArray();
        var tuning = items.Where(item => !holdoutIds.Contains(item.ItemId)).ToArray();
        return new OptimizationDatasetSplit(tuning, holdout);
    }

    public async Task<HoldoutValidationResult> ValidateAsync(
        string sessionId,
        string nodeId,
        OptimizationObjective objective,
        OptimizationConstraints constraints,
        OptimizationCandidate candidate,
        IReadOnlyList<OptimizationDatasetItem> holdoutItems,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(holdoutItems);
        if (holdoutItems.Count == 0)
        {
            return new HoldoutValidationResult(
                candidate.CandidateId,
                Performed: false,
                Passed: false,
                ItemCount: 0,
                EvidenceStatus: EvaluationEvidenceStatus.Missing,
                ConstraintsSatisfied: false,
                Violations: ["no-holdout-samples: 没有可用的独立验证集样本，无法复核推荐方案"],
                Trial: null,
                Summary: "无独立验证集样本：不能给出推荐方案，请补充带 OK/NG 标注的验证样本。");
        }

        var trial = await executor.ExecuteAsync(sessionId, candidate.CandidateId, nodeId, candidate.Values, holdoutItems, ct);
        var evaluation = CandidateEvaluator.Evaluate(objective, constraints, candidate, trial, nodeId);
        var violations = evaluation.EvidenceIssues.Concat(evaluation.ConstraintViolations).Distinct(StringComparer.Ordinal).ToArray();
        var passed = evaluation.IsUsable;
        var summary = passed
            ? $"独立验证集通过：{holdoutItems.Count} 条样本，漏检 {trial.FalseNegatives}，误检 {trial.FalsePositives}，P99 {trial.P99CycleTimeMs:0.#}ms。"
            : $"独立验证集未通过（{holdoutItems.Count} 条样本）：{(violations.Length == 0 ? "证据不足" : string.Join("；", violations.Take(3)))}。";
        return new HoldoutValidationResult(
            candidate.CandidateId,
            Performed: true,
            Passed: passed,
            ItemCount: holdoutItems.Count,
            evaluation.EvidenceStatus,
            evaluation.ConstraintsSatisfied,
            violations,
            trial,
            summary);
    }

    private static string NormalizeExpected(string value)
        => (value ?? string.Empty).Trim().ToUpperInvariant() == "NG" ? "NG" : "OK";

    private static string StableHash(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
