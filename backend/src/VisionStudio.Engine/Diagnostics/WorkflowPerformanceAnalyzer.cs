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
    int HeatLevel);

/// <summary>一份工作流性能报告：热力图数据 + 最慢排名 + 关键路径 + 资源统计。</summary>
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
    int TotalAvgImageCopies);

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
        int heatLevels = DefaultHeatLevels)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (slowestTop <= 0) slowestTop = 5;
        if (heatLevels < 2) heatLevels = 2;

        var steady = samples.Where(sample => sample.Phase == NodeExecutionPhase.Run).ToArray();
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
            HeatLevel(item.AvgMs, maxAvg, heatLevels))).ToArray();

        var slowest = nodes
            .OrderByDescending(node => node.P99Ms)
            .ThenByDescending(node => node.AvgMs)
            .ThenBy(node => node.NodeId, StringComparer.OrdinalIgnoreCase)
            .Take(slowestTop)
            .ToArray();

        var avgById = groups.ToDictionary(item => item.NodeId, item => item.AvgMs, StringComparer.OrdinalIgnoreCase);
        var criticalPath = graph is null ? Array.Empty<string>() : ComputeCriticalPath(graph, avgById);

        return new WorkflowPerformanceReport(
            steady.Length,
            nodes.Length,
            Round(totalAvg),
            nodes,
            slowest,
            criticalPath,
            Round(nodes.Sum(node => node.CpuMs)),
            Round(nodes.Sum(node => node.GpuMs)),
            Round(nodes.Sum(node => node.AvgMemoryBytes)),
            nodes.Sum(node => node.AvgImageCopies));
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
}