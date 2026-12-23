using System.Security.Cryptography;
using System.Text;

namespace VisionStudio.Optimization;

public enum DatasetSplitStrategy
{
    ByItem,
    ByProductSerialNumber,
    ByCaptureGroup,
    ByProductionBatch,
    ByTimeWindow,
    ByImageContent
}

public sealed record OptimizationDatasetSplit(
    IReadOnlyList<OptimizationDatasetItem> Tuning,
    IReadOnlyList<OptimizationDatasetItem> Holdout);

public sealed record OptimizationThreeWayDatasetSplit(
    IReadOnlyList<OptimizationDatasetItem> Tuning,
    IReadOnlyList<OptimizationDatasetItem> Validation,
    IReadOnlyList<OptimizationDatasetItem> FinalAcceptance,
    DatasetSplitStrategy Strategy,
    string Seed,
    int UniqueGroupCount,
    IReadOnlyList<string> Warnings);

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
    public static OptimizationThreeWayDatasetSplit SplitThreeWay(
        IReadOnlyList<OptimizationDatasetItem> items,
        double tuningFraction = 0.6,
        double validationFraction = 0.2,
        double finalAcceptanceFraction = 0.2,
        DatasetSplitStrategy strategy = DatasetSplitStrategy.ByProductSerialNumber,
        string seed = "optimization-holdout-v1",
        TimeSpan? timeWindow = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            return new OptimizationThreeWayDatasetSplit([], [], [], strategy, seed, 0, ["empty-dataset: 数据集为空，无法拆分。"]);

        var totalFraction = tuningFraction + validationFraction + finalAcceptanceFraction;
        if (totalFraction <= 0) { tuningFraction = 0.6; validationFraction = 0.2; finalAcceptanceFraction = 0.2; totalFraction = 1.0; }
        var valRatio = Math.Clamp(validationFraction / totalFraction, 0, 0.45);
        var finalRatio = Math.Clamp(finalAcceptanceFraction / totalFraction, 0, 0.45);

        var groups = BuildAtomicGroups(items, strategy, timeWindow);
        var warnings = new List<string>();
        var tuning = new List<OptimizationDatasetItem>();
        var validation = new List<OptimizationDatasetItem>();
        var finalAcceptance = new List<OptimizationDatasetItem>();

        foreach (var stratum in groups.GroupBy(g => g.Label, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = stratum
                .OrderBy(g => StableHash($"{seed}|{g.Key}"), StringComparer.Ordinal)
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .ToArray();

            if (ordered.Length < 3)
            {
                warnings.Add($"insufficient-groups-{stratum.Key}: 标签 {stratum.Key} 仅有 {ordered.Length} 个独立分组，不足以同时分配调参/验证/最终验收集。");
                if (ordered.Length == 1)
                {
                    tuning.AddRange(ordered[0].Items);
                }
                else
                {
                    tuning.AddRange(ordered[0].Items);
                    validation.AddRange(ordered[1].Items);
                }
                continue;
            }

            var valCount = Math.Max(1, (int)Math.Round(ordered.Length * valRatio, MidpointRounding.AwayFromZero));
            var finalCount = Math.Max(1, (int)Math.Round(ordered.Length * finalRatio, MidpointRounding.AwayFromZero));
            while (valCount + finalCount >= ordered.Length)
            {
                if (valCount >= finalCount && valCount > 1) valCount--;
                else if (finalCount > 1) finalCount--;
                else break;
            }
            var tuningCount = ordered.Length - valCount - finalCount;

            for (var i = 0; i < ordered.Length; i++)
            {
                if (i < tuningCount) tuning.AddRange(ordered[i].Items);
                else if (i < tuningCount + valCount) validation.AddRange(ordered[i].Items);
                else finalAcceptance.AddRange(ordered[i].Items);
            }
        }

        return new OptimizationThreeWayDatasetSplit(
            tuning,
            validation,
            finalAcceptance,
            strategy,
            seed,
            groups.Count,
            warnings);
    }

    private sealed record SampleGroup(string Key, string Label, IReadOnlyList<OptimizationDatasetItem> Items);

    private static List<SampleGroup> BuildAtomicGroups(
        IReadOnlyList<OptimizationDatasetItem> items,
        DatasetSplitStrategy strategy,
        TimeSpan? timeWindow)
    {
        // Union-Find：同一策略分组键以及相同图像内容哈希（重复/增强图）始终合并到同一原子分组，防止任何跨集泄漏。
        var parent = Enumerable.Range(0, items.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }
        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        var primaryKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var serialKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var batchKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var captureGroupKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var contentHashes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var window = timeWindow is { Ticks: > 0 } ? timeWindow.Value : TimeSpan.FromMinutes(10);

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var key = ResolveGroupKey(item, strategy, window);
            if (primaryKeys.TryGetValue(key, out var firstIdx)) Union(firstIdx, i);
            else primaryKeys[key] = i;

            // 实物编号、生产批次与采集组始终作为强隔离键：无论主策略是什么，
            // 同一实物/批次/近重复图像都不能跨调参、验证与最终盲测集合。
            UnionSharedKey(serialKeys, item.ProductSerialNumber, i);
            UnionSharedKey(batchKeys, item.ProductionBatch, i);
            UnionSharedKey(captureGroupKeys, item.CaptureGroupId, i);
            if (!string.IsNullOrWhiteSpace(item.ImageContentHash))
            {
                UnionSharedKey(contentHashes, item.ImageContentHash, i);
            }
        }

        void UnionSharedKey(Dictionary<string, int> keys, string? raw, int index)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var normalized = raw.Trim();
            if (keys.TryGetValue(normalized, out var firstIdx)) Union(firstIdx, index);
            else keys[normalized] = index;
        }

        var grouped = new Dictionary<int, List<OptimizationDatasetItem>>();
        for (var i = 0; i < items.Count; i++)
        {
            var root = Find(i);
            if (!grouped.TryGetValue(root, out var list))
            {
                list = [];
                grouped[root] = list;
            }
            list.Add(items[i]);
        }

        var result = new List<SampleGroup>(grouped.Count);
        foreach (var list in grouped.Values)
        {
            var canonicalKey = list
                .Select(item => ResolveGroupKey(item, strategy, window))
                .OrderBy(k => k, StringComparer.Ordinal)
                .First();
            var label = list.Any(item => NormalizeExpected(item.ExpectedDisposition) == "NG") ? "NG" : "OK";
            result.Add(new SampleGroup(canonicalKey, label, list));
        }
        return result;
    }

    private static string ResolveGroupKey(OptimizationDatasetItem item, DatasetSplitStrategy strategy, TimeSpan window)
    {
        return strategy switch
        {
            DatasetSplitStrategy.ByProductSerialNumber => NonEmpty(item.ProductSerialNumber)
                ?? NonEmpty(item.ImageContentHash)
                ?? NonEmpty(item.CaptureGroupId)
                ?? $"item:{item.ItemId}",
            DatasetSplitStrategy.ByCaptureGroup => NonEmpty(item.CaptureGroupId)
                ?? NonEmpty(item.ProductSerialNumber)
                ?? $"item:{item.ItemId}",
            DatasetSplitStrategy.ByProductionBatch => NonEmpty(item.ProductionBatch)
                ?? NonEmpty(item.ProductSerialNumber)
                ?? $"item:{item.ItemId}",
            DatasetSplitStrategy.ByTimeWindow => item.CapturedAt is { } ts
                ? $"tw:{ts.ToUniversalTime().UtcTicks / window.Ticks}"
                : $"item:{item.ItemId}",
            DatasetSplitStrategy.ByImageContent => NonEmpty(item.ImageContentHash)
                ?? NonEmpty(item.SourceRef)
                ?? $"item:{item.ItemId}",
            _ => $"item:{item.ItemId}"
        };

        static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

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
        CancellationToken ct,
        ReviewDispositionPolicy reviewPolicy = ReviewDispositionPolicy.TreatAsNg)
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

        var trial = await executor.ExecuteAsync(sessionId, candidate.CandidateId, nodeId, candidate.Values, holdoutItems, ct, reviewPolicy);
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
