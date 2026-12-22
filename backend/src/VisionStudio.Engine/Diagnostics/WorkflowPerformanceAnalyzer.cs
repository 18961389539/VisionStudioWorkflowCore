using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Diagnostics;

/// <summary>一个节点一次执行（或一批执行中的一个样本）的性能样本。</summary>
public sealed record NodeTimingSample(
    string NodeId,
    string NodeType,
    double DurationMs,
    long? MemoryBeforeBytes = null,
    long? MemoryAfterBytes = null,
    string? Backend = null,
    NodeExecutionPhase Phase = NodeExecutionPhase.Run,
    int ImageCopies = 0);

/// <summary>单个节点的性能聚合。</summary>
public sealed record NodePerformance(
    string NodeId,
    string NodeType,
    int Samples,
    double AvgMs,
    double P99Ms,
    double MaxMs,
    double SharePct,
    double AvgMemoryBytes,
    int AvgImageCopies,
    double CpuMs,
    double GpuMs,
    int HeatLevel,
    double P95Ms = 0);

/// <summary>一条可执行的性能优化建议（稳定 code + 分级 + 关联节点）。</summary>
public sealed record PerformanceSuggestion(string Code, string Severity, string? NodeId, string Message);

/// <summary>内存增长趋势上的一个点：按执行顺序的节点平均内存与累计内存。</summary>
public sealed record MemoryTrendPoint(string NodeId, double AvgMemoryBytes, double CumulativeMemoryBytes);

/// <summary>一份工作流性能报告：热力图数据 + 最慢排名 + 关键路径 + 资源统计 + 节拍/建议/时间轴/内存趋势/并行层级。</summary>
public sealed record WorkflowPerformanceReport(
    int SampleCount,
    int NodeCount,
    double TotalAvgMs,
    IReadOnlyList<NodePerformance> Nodes,
    IReadOnlyList<NodePerformance> Slowest,
    IReadOnlyList<string> CriticalPath,
    double TotalCpuMs,
    double TotalGpuMs,
    double TotalAvgMemoryBytes,
    int TotalAvgImageCopies,
    double? CycleTargetMs = null,
    bool CycleOverTarget = false,
    IReadOnlyList<PerformanceSuggestion>? Suggestions = null,
    IReadOnlyList<string>? Timeline = null,
    IReadOnlyList<MemoryTrendPoint>? MemoryTrend = null,
    IReadOnlyList<IReadOnlyList<string>>? ParallelLevels = null);

public sealed record NodePerformanceDelta(
    string NodeId,
    string NodeType,
    double BeforeAvgMs,
    double AfterAvgMs,
    double DeltaMs,
    double DeltaPct);

/// <summary>两次运行/两次参数修改之间的性能对比。</summary>
public sealed record PerformanceComparison(
    double BeforeTotalAvgMs,
    double AfterTotalAvgMs,
    double DeltaMs,
    double DeltaPct,
    IReadOnlyList<NodePerformanceDelta> Nodes);

/// <summary>
/// 工作流性能分析器：把节点耗时样本聚合成画布可直接消费的数据。
/// 纯函数、无副作用、可单测；数据来源为 <see cref="WorkflowRunResult"/> 的 NodeReports（或任意 NodeTimingSample 序列）。
/// </summary>
public static class WorkflowPerformanceAnalyzer
{
    public const int DefaultHeatLevels = 5;

    /// <summary>把一次运行结果转换为性能样本（图像“复制/产出”以 image 类型输出数量作近似代理）。</summary>
    public static IReadOnlyList<NodeTimingSample> SamplesFromRun(WorkflowRunResult run)
        => run.NodeReports.Select(report => new NodeTimingSample(
            report.NodeId,
            report.NodeType,
            report.DurationMs,
            report.MemoryBeforeBytes,
            report.MemoryAfterBytes,
            report.AlgorithmBackend,
            report.Phase,
            CountImageOutputs(report))).ToArray();

    public static WorkflowPerformanceReport Analyze(
        IReadOnlyList<NodeTimingSample> samples,
        WorkflowDefinition? graph = null,
        int slowestTop = 5,
        int heatLevels = DefaultHeatLevels,
        double? cycleTargetMs = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (slowestTop <= 0) slowestTop = 5;
        if (heatLevels < 2) heatLevels = 2;

        var steady = samples.Where(sample => sample.Phase == NodeExecutionPhase.Run).ToArray();
        // 时间轴：按样本出现顺序（即执行顺序）去重的节点序列。
        var timeline = steady.Select(sample => sample.NodeId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var groups = steady
            .GroupBy(sample => (sample.NodeId, sample.NodeType))
            .Select(group =>
            {
                var durations = group.Select(sample => Math.Max(0, sample.DurationMs)).OrderBy(value => value).ToArray();
                var avg = durations.Length == 0 ? 0 : durations.Average();
                var memory = group.Select(sample =>
                {
                    if (sample.MemoryBeforeBytes is { } before && sample.MemoryAfterBytes is { } after)
                        return (double)Math.Max(0, after - before);
                    return 0d;
                }).Average();
                var cpu = group.Where(sample => !IsGpu(sample.Backend)).Sum(sample => Math.Max(0, sample.DurationMs));
                var gpu = group.Where(sample => IsGpu(sample.Backend)).Sum(sample => Math.Max(0, sample.DurationMs));
                return new
                {
                    group.Key.NodeId,
                    group.Key.NodeType,
                    Samples = durations.Length,
                    AvgMs = avg,
                    P95Ms = NearestRank(durations, 0.95),
                    P99Ms = NearestRank(durations, 0.99),
                    MaxMs = durations.Length == 0 ? 0 : durations[^1],
                    AvgMemory = memory,
                    AvgImageCopies = group.Average(sample => (double)Math.Max(0, sample.ImageCopies)),
                    CpuMs = cpu,
                    GpuMs = gpu
                };
            })
            .OrderBy(item => item.NodeId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var totalAvg = groups.Sum(item => item.AvgMs);
        var maxAvg = groups.Length == 0 ? 0 : groups.Max(item => item.AvgMs);

        var nodes = groups.Select(item => new NodePerformance(
            item.NodeId,
            item.NodeType,
            item.Samples,
            Round(item.AvgMs),
            Round(item.P99Ms),
            Round(item.MaxMs),
            Round(totalAvg <= 0 ? 0 : item.AvgMs / totalAvg * 100),
            Round(item.AvgMemory),
            (int)Math.Round(item.AvgImageCopies),
            Round(item.CpuMs),
            Round(item.GpuMs),
            HeatLevel(item.AvgMs, maxAvg, heatLevels),
            Round(item.P95Ms))).ToArray();

        var slowest = nodes
            .OrderByDescending(node => node.P99Ms)
            .ThenByDescending(node => node.AvgMs)
            .ThenBy(node => node.NodeId, StringComparer.OrdinalIgnoreCase)
            .Take(slowestTop)
            .ToArray();

        var avgById = groups.ToDictionary(item => item.NodeId, item => item.AvgMs, StringComparer.OrdinalIgnoreCase);
        var criticalPath = graph is null ? Array.Empty<string>() : ComputeCriticalPath(graph, avgById);

        var totalCpu = Round(nodes.Sum(node => node.CpuMs));
        var totalGpu = Round(nodes.Sum(node => node.GpuMs));
        var target = cycleTargetMs is { } targetMs && targetMs > 0 ? targetMs : (double?)null;
        var overTarget = target is { } t && totalAvg > t;

        // 内存增长趋势：按时间轴顺序累计各节点平均内存。
        var memoryById = groups.ToDictionary(item => item.NodeId, item => item.AvgMemory, StringComparer.OrdinalIgnoreCase);
        var memoryTrend = new List<MemoryTrendPoint>(timeline.Length);
        double cumulative = 0;
        foreach (var id in timeline)
        {
            var avgMemory = memoryById.TryGetValue(id, out var value) ? value : 0;
            cumulative += avgMemory;
            memoryTrend.Add(new MemoryTrendPoint(id, Round(avgMemory), Round(cumulative)));
        }

        var parallelLevels = graph is null ? null : ComputeParallelLevels(graph);

        var suggestions = BuildSuggestions(nodes, criticalPath, totalAvg, totalCpu, totalGpu, target, overTarget);

        return new WorkflowPerformanceReport(
            steady.Length,
            nodes.Length,
            Round(totalAvg),
            nodes,
            slowest,
            criticalPath,
            totalCpu,
            totalGpu,
            Round(nodes.Sum(node => node.AvgMemoryBytes)),
            nodes.Sum(node => node.AvgImageCopies),
            target,
            overTarget,
            suggestions,
            timeline,
            memoryTrend,
            parallelLevels);
    }

    /// <summary>对比两份报告（before/after），返回每节点耗时变化与总变化；用于“参数修改前后性能对比”。</summary>
    public static PerformanceComparison Compare(WorkflowPerformanceReport before, WorkflowPerformanceReport after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var beforeById = before.Nodes.ToDictionary(node => node.NodeId, StringComparer.OrdinalIgnoreCase);
        var deltas = after.Nodes.Select(node =>
        {
            var beforeAvg = beforeById.TryGetValue(node.NodeId, out var existing) ? existing.AvgMs : 0;
            var delta = node.AvgMs - beforeAvg;
            var pct = beforeAvg <= 0 ? (node.AvgMs <= 0 ? 0 : 100) : delta / beforeAvg * 100;
            return new NodePerformanceDelta(node.NodeId, node.NodeType, beforeAvg, node.AvgMs, Round(delta), Round(pct));
        })
        .OrderByDescending(item => Math.Abs(item.DeltaMs))
        .ToArray();

        var totalDelta = after.TotalAvgMs - before.TotalAvgMs;
        var totalPct = before.TotalAvgMs <= 0 ? (after.TotalAvgMs <= 0 ? 0 : 100) : totalDelta / before.TotalAvgMs * 100;
        return new PerformanceComparison(before.TotalAvgMs, after.TotalAvgMs, Round(totalDelta), Round(totalPct), deltas);
    }

    private static IReadOnlyList<PerformanceSuggestion> BuildSuggestions(
        NodePerformance[] nodes,
        IReadOnlyList<string> criticalPath,
        double totalAvg,
        double totalCpu,
        double totalGpu,
        double? cycleTarget,
        bool overTarget)
    {
        var suggestions = new List<PerformanceSuggestion>();

        // 1) 瓶颈节点：耗时占比最高的节点。
        if (nodes.Length > 0)
        {
            var bottleneck = nodes.OrderByDescending(node => node.SharePct).ThenBy(node => node.NodeId, StringComparer.OrdinalIgnoreCase).First();
            if (bottleneck.SharePct >= 25)
                suggestions.Add(new PerformanceSuggestion(
                    "bottleneck", "warning", bottleneck.NodeId,
                    $"节点 {bottleneck.NodeId}（{bottleneck.NodeType}）占总耗时 {bottleneck.SharePct:F1}%，是主要瓶颈；优先缩小 ROI/分辨率、降低搜索范围或拆分并行化。"));
        }

        // 2) 长尾抖动：P99 远高于平均。
        foreach (var node in nodes
            .Where(node => node.AvgMs > 0 && node.P99Ms > node.AvgMs * 2)
            .OrderByDescending(node => node.P99Ms)
            .Take(3))
        {
            suggestions.Add(new PerformanceSuggestion(
                "tail-latency", "warning", node.NodeId,
                $"节点 {node.NodeId} P99={node.P99Ms:F1}ms 远超平均 {node.AvgMs:F1}ms，存在长尾抖动；排查 GC/内存分配、GPU 排队或首次加载。"));
        }

        // 3) 节拍超限。
        if (overTarget && cycleTarget is { } target)
            suggestions.Add(new PerformanceSuggestion(
                "cycle-over", "critical", null,
                $"平均节拍 {totalAvg:F1}ms 超过目标 {target:F1}ms（超 {Round((totalAvg - target) / target * 100):F1}%）；优先优化关键路径上的最慢节点。"));

        // 4) 关键路径提示：优化最重节点收益最大。
        if (criticalPath.Count > 1)
        {
            var heaviest = criticalPath
                .Select(id => nodes.FirstOrDefault(node => node.NodeId.Equals(id, StringComparison.OrdinalIgnoreCase)))
                .Where(node => node is not null)
                .OrderByDescending(node => node!.AvgMs)
                .FirstOrDefault();
            if (heaviest is not null)
                suggestions.Add(new PerformanceSuggestion(
                    "critical-path", "info", heaviest.NodeId,
                    $"关键路径：{string.Join(" → ", criticalPath)}；其中 {heaviest.NodeId} 最慢（{heaviest.AvgMs:F1}ms），优化它收益最大。不在关键路径上的节点可并行执行。"));
        }

        // 5) GPU 受限。
        if (totalGpu > totalCpu && nodes.Any(node => node.GpuMs > 0))
            suggestions.Add(new PerformanceSuggestion(
                "gpu-bound", "info", null,
                $"GPU 耗时（{totalGpu:F1}ms）高于 CPU（{totalCpu:F1}ms），整体受 GPU 限制；考虑批处理、显存预算或减少 GPU 节点排队。"));

        return suggestions;
    }

    private static int CountImageOutputs(NodeRunReport report)
        => report.Outputs?.Values.Count(value => value.Type.Contains("image", StringComparison.OrdinalIgnoreCase)) ?? 0;

    private static bool IsGpu(string? backend)
        => backend is not null && (backend.Contains("gpu", StringComparison.OrdinalIgnoreCase)
            || backend.Contains("cuda", StringComparison.OrdinalIgnoreCase)
            || backend.Contains("onnx", StringComparison.OrdinalIgnoreCase)
            || backend.Contains("tensorrt", StringComparison.OrdinalIgnoreCase)
            || backend.Contains("directml", StringComparison.OrdinalIgnoreCase));

    private static int HeatLevel(double value, double max, int heatLevels)
        => max <= 0 ? 0 : (int)Math.Round(value / max * (heatLevels - 1), MidpointRounding.AwayFromZero);

    private static double NearestRank(double[] sorted, double percentile)
    {
        if (sorted.Length == 0) return 0;
        var rank = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }

    private static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 3) : 0;

    private static IReadOnlyList<string> ComputeCriticalPath(WorkflowDefinition graph, IReadOnlyDictionary<string, double> avgById)
    {
        var ids = graph.Nodes.Select(node => node.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return Array.Empty<string>();

        var outgoing = ids.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        foreach (var edge in graph.Edges)
            if (ids.Contains(edge.SourceNodeId) && ids.Contains(edge.TargetNodeId))
                outgoing[edge.SourceNodeId].Add(edge.TargetNodeId);

        double Weight(string id) => avgById.TryGetValue(id, out var value) ? value : 0;

        var memo = new Dictionary<string, (double Weight, List<string> Path)>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        (double Weight, List<string> Path) Best(string id)
        {
            if (memo.TryGetValue(id, out var cached)) return cached;
            if (!visiting.Add(id)) return (Weight(id), [id]); // cycle guard

            var bestWeight = Weight(id);
            var bestPath = new List<string> { id };
            foreach (var next in outgoing[id])
            {
                var (weight, path) = Best(next);
                if (Weight(id) + weight > bestWeight)
                {
                    bestWeight = Weight(id) + weight;
                    bestPath = [id, .. path];
                }
            }
            visiting.Remove(id);
            memo[id] = (bestWeight, bestPath);
            return (bestWeight, bestPath);
        }

        var best = (Weight: 0d, Path: new List<string>());
        foreach (var id in ids)
        {
            var candidate = Best(id);
            if (candidate.Weight > best.Weight) best = candidate;
        }
        return best.Path;
    }

    /// <summary>按最长路径深度把节点分层：同一层（depth 相同）的节点彼此无依赖，可并行执行。</summary>
    private static IReadOnlyList<IReadOnlyList<string>> ComputeParallelLevels(WorkflowDefinition graph)
    {
        var ids = graph.Nodes.Select(node => node.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return Array.Empty<IReadOnlyList<string>>();

        var outgoing = ids.ToDictionary(id => id, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        var indegree = ids.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        foreach (var edge in graph.Edges)
        {
            if (!ids.Contains(edge.SourceNodeId) || !ids.Contains(edge.TargetNodeId)) continue;
            outgoing[edge.SourceNodeId].Add(edge.TargetNodeId);
            indegree[edge.TargetNodeId]++;
        }

        var depth = ids.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(indegree.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        var remaining = new Dictionary<string, int>(indegree, StringComparer.OrdinalIgnoreCase);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            foreach (var next in outgoing[id])
            {
                depth[next] = Math.Max(depth[next], depth[id] + 1);
                if (--remaining[next] == 0) queue.Enqueue(next);
            }
        }

        return ids
            .GroupBy(id => depth[id])
            .OrderBy(group => group.Key)
            .Select(group => (IReadOnlyList<string>)group.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray())
            .ToArray();
    }
}