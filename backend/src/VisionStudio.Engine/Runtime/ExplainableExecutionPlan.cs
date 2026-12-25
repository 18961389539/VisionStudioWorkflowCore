using System.Text.Json;

namespace VisionStudio.Engine.Runtime;

public sealed record NodeExecutionExplainability(
    string NodeId,
    string NodeType,
    double WaitMs,
    double ExecutionMs,
    bool UsedCpu,
    bool UsedGpu,
    bool CacheHit,
    string? FusedSegmentId);

public sealed record ExplainableExecutionPlan(
    string RunId,
    string PlanVersion,
    string CompileFingerprint,
    IReadOnlyList<string> CacheHits,
    IReadOnlyList<IReadOnlyList<string>> FusedNodeSegments,
    IReadOnlyList<NodeExecutionExplainability> NodeTimings,
    double TotalWaitMs,
    double TotalExecutionMs,
    int PeakCpuSlots,
    int PeakGpuSlots,
    string? CancellationReason,
    string? TimeoutReason)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static ExplainableExecutionPlan? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<ExplainableExecutionPlan>(json, JsonOptions);
    }
}

public sealed class ExplainableExecutionPlanBuilder(string runId, string planVersion, string compileFingerprint)
{
    private readonly List<string> _cacheHits = [];
    private readonly List<IReadOnlyList<string>> _fusedSegments = [];
    private readonly List<NodeExecutionExplainability> _nodeTimings = [];
    private int _peakCpu;
    private int _peakGpu;
    private string? _cancellationReason;
    private string? _timeoutReason;

    public void RecordCacheHit(string cacheKeyOrNodeId) => _cacheHits.Add(cacheKeyOrNodeId);

    public void RecordFusedSegment(IReadOnlyList<string> nodeIds) => _fusedSegments.Add(nodeIds);

    public void RecordNode(
        string nodeId,
        string nodeType,
        double waitMs,
        double executionMs,
        bool usedCpu,
        bool usedGpu,
        bool cacheHit = false,
        string? fusedSegmentId = null)
    {
        _nodeTimings.Add(new NodeExecutionExplainability(
            nodeId, nodeType, waitMs, executionMs, usedCpu, usedGpu, cacheHit, fusedSegmentId));
    }

    public void RecordPeakConcurrency(int cpuSlots, int gpuSlots)
    {
        _peakCpu = Math.Max(_peakCpu, cpuSlots);
        _peakGpu = Math.Max(_peakGpu, gpuSlots);
    }

    public void SetCancellationReason(string reason) => _cancellationReason = reason;

    public void SetTimeoutReason(string reason) => _timeoutReason = reason;

    public ExplainableExecutionPlan Build() => new(
        runId,
        planVersion,
        compileFingerprint,
        [.. _cacheHits],
        [.. _fusedSegments],
        [.. _nodeTimings],
        _nodeTimings.Sum(n => n.WaitMs),
        _nodeTimings.Sum(n => n.ExecutionMs),
        _peakCpu,
        _peakGpu,
        _cancellationReason,
        _timeoutReason);
}
