namespace VisionStudio.Engine.Runtime;

/// <summary>
/// 一次周期带上的配方与帧身份。节点报告和运行结果都从这里抄一份，
/// 现场追查“偶发慢、偶发漏检、偶发设备超时”时不用再把日志和图像时间戳对到一起。
/// </summary>
public sealed record ExecutionTraceContext(
    string? RecipeVersion = null,
    string? FrameId = null,
    long? DeviceTimestampNs = null,
    DateTimeOffset? HostTimestamp = null);

/// <summary>节点开始时采到的宿主时钟与工作集。并行分支各自持有自己的样本。</summary>
public readonly record struct ExecutionSample(long MemoryBefore, long MemoryAfter, DateTimeOffset HostTimestamp);

public static class ExecutionDiagnostics
{
    public static long SampleWorkingSet() => Environment.WorkingSet;

    public static string CreateNodeExecutionId(string? runId, string nodeId, long sequence)
    {
        var scope = string.IsNullOrWhiteSpace(runId) ? "node" : runId;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{scope}:{nodeId}:{sequence}");
    }

    public static NodeRunReport StampNode(
        NodeRunReport report,
        string? runId,
        ExecutionTraceContext? trace,
        ExecutionSample? sample)
    {
        var host = sample is { HostTimestamp: var stamped } && stamped != default
            ? stamped
            : trace?.HostTimestamp ?? DateTimeOffset.UtcNow;
        return report with
        {
            NodeExecutionId = report.NodeExecutionId ?? CreateNodeExecutionId(runId, report.NodeId, report.ExecutionSequence),
            RecipeVersion = report.RecipeVersion ?? trace?.RecipeVersion,
            FrameId = report.FrameId ?? trace?.FrameId,
            DeviceTimestampNs = report.DeviceTimestampNs ?? trace?.DeviceTimestampNs,
            HostTimestamp = report.HostTimestamp ?? host,
            AlgorithmBackend = report.AlgorithmBackend ?? ReadBackend(report.Summary),
            MemoryBeforeBytes = report.MemoryBeforeBytes ?? sample?.MemoryBefore,
            MemoryAfterBytes = report.MemoryAfterBytes ?? sample?.MemoryAfter
        };
    }

    public static WorkflowRunResult StampRun(WorkflowRunResult result, ExecutionTraceContext? trace, long memoryBefore) =>
        result with
        {
            RecipeVersion = result.RecipeVersion ?? trace?.RecipeVersion,
            FrameId = result.FrameId ?? trace?.FrameId,
            DeviceTimestampNs = result.DeviceTimestampNs ?? trace?.DeviceTimestampNs,
            HostTimestamp = result.HostTimestamp ?? trace?.HostTimestamp ?? result.StartedAt,
            MemoryBeforeBytes = result.MemoryBeforeBytes ?? memoryBefore,
            MemoryAfterBytes = result.MemoryAfterBytes ?? SampleWorkingSet()
        };

    private static string? ReadBackend(IReadOnlyDictionary<string, object?> summary)
    {
        if (summary.TryGetValue(NodeSummaryKeys.AlgorithmBackend, out var value) && value is string text && text.Length > 0)
            return text;
        return null;
    }
}

/// <summary>节点执行优先级。数值越大越先拿到并行槽；未配置为 0，声明顺序保持不变。</summary>
public static class NodePriority
{
    public const string ParameterName = "__priority";
    public const int Min = -1000;
    public const int Max = 1000;

    public static int Resolve(NodeDefinition node) => Math.Clamp(node.GetInt(ParameterName, 0), Min, Max);

    /// <summary>全部为 0 时返回 null，调用方继续按声明顺序启动，避免无优先级流程多一次排序。</summary>
    public static int[]? TryExecutionOrder(VisionWorkflowData data, IReadOnlyList<PipelineBranchWork> branches)
    {
        var priorities = new int[branches.Count];
        var any = false;
        for (var index = 0; index < branches.Count; index++)
        {
            var priority = 0;
            var seen = false;
            foreach (var nodeId in branches[index].NodeIds)
            {
                var nodePriority = Resolve(data.RequireNode(nodeId));
                if (!seen || nodePriority > priority) priority = nodePriority;
                seen = true;
                if (nodePriority != 0) any = true;
            }
            priorities[index] = priority;
        }

        if (!any) return null;
        return Enumerable.Range(0, branches.Count)
            .OrderByDescending(index => priorities[index])
            .ThenBy(index => index)
            .ToArray();
    }
}
