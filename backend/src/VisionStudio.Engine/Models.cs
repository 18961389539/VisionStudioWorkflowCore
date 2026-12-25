using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine;

public enum NodeExecutionPhase
{
    Warmup,
    Run
}

public sealed record VisionValueSnapshot(
    string Type,
    string Display,
    object? Value = null);

public sealed record NodeRunReport(
    string NodeId,
    string NodeType,
    bool Success,
    double DurationMs,
    IReadOnlyDictionary<string, object?> Summary,
    string? Error = null,
    NodeExecutionPhase Phase = NodeExecutionPhase.Run,
    IReadOnlyDictionary<string, VisionValueSnapshot>? Inputs = null,
    IReadOnlyDictionary<string, VisionValueSnapshot>? Outputs = null,
    long ExecutionSequence = 0,
    double StartOffsetMs = 0,
    double EndOffsetMs = 0)
{
    /// <summary>一次节点执行的稳定身份：<c>{RunId}:{NodeId}:{ExecutionSequence}</c>。</summary>
    public string? NodeExecutionId { get; init; }
    public string? RecipeVersion { get; init; }
    public string? FrameId { get; init; }
    public long? DeviceTimestampNs { get; init; }
    public DateTimeOffset? HostTimestamp { get; init; }
    public string? AlgorithmBackend { get; init; }
    public long? MemoryBeforeBytes { get; init; }
    public long? MemoryAfterBytes { get; init; }
}

public enum DebugRunMode
{
    Full,
    RunNode,
    RunFromNode,
    Breakpoints
}

public sealed record NodeRunProgressEvent(
    string RunId,
    string WorkflowId,
    string NodeId,
    string State,
    int CompletedCount,
    int TotalCount,
    bool? Success = null,
    double? DurationMs = null);

/// <summary>字段级条件断点：当节点输出摘要或参数满足指定条件时暂停执行。</summary>
public sealed record BreakpointCondition(
    string NodeId,
    string Field,
    string Operator,
    string Value)
{
    private static readonly string[] SupportedOperators = ["!=", ">=", "<=", "==", ">", "<", "=", "contains"];

    public static bool TryParseExpression(string expression, out BreakpointCondition? condition, string defaultNodeId = "*")
    {
        condition = null;
        if (string.IsNullOrWhiteSpace(expression)) return false;
        var text = expression.Trim();
        foreach (var op in SupportedOperators)
        {
            var idx = op == "contains"
                ? text.IndexOf(" contains ", StringComparison.OrdinalIgnoreCase)
                : text.IndexOf(op, StringComparison.Ordinal);
            if (idx <= 0) continue;

            var field = text[..idx].Trim();
            var valueOffset = op == "contains" ? idx + " contains ".Length : idx + op.Length;
            var value = text[valueOffset..].Trim().Trim('"', '\'');
            if (string.IsNullOrEmpty(field) || string.IsNullOrEmpty(value)) return false;

            var targetNodeId = defaultNodeId;
            if (string.Equals(field, "nodeId", StringComparison.OrdinalIgnoreCase) && (op == "==" || op == "="))
                targetNodeId = value;

            condition = new BreakpointCondition(targetNodeId, field, op == "=" ? "==" : op, value);
            return true;
        }
        return false;
    }
}

public sealed record VisionRunOptions(
    DebugRunMode Mode = DebugRunMode.Full,
    string? TargetNodeId = null,
    IReadOnlyList<string>? Breakpoints = null,
    int TimeoutMs = 10000,
    [property: System.Text.Json.Serialization.JsonIgnore] RunArtifactOptions? Artifacts = null,
    bool AllowSideEffects = false,
    bool CaptureNodeImages = false,
    [property: System.Text.Json.Serialization.JsonIgnore] IModelAssetSource? ModelAssets = null,
    [property: System.Text.Json.Serialization.JsonIgnore] Action<NodeRunProgressEvent>? ProgressObserver = null,
    bool BreakOnNg = false,
    IReadOnlyList<BreakpointCondition>? ConditionalBreakpoints = null)
{
    /// <summary>可选的节点中间结果与诊断缓存（用于调试/调参预览时跳过未受影响的上游节点）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public NodeIntermediateCache? IntermediateCache { get; init; }

    /// <summary>可选的跨运行缓存上下文（节点/标定/模型/后端版本与运行环境）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public NodeCacheContext? CacheContext { get; init; }
    /// <summary>
    /// Whether an inline run encodes the full-resolution PNG replay input. Preview-only runs
    /// (tuning previews, dataset validation, plugin benchmarks) turn this off. Editor ad-hoc/debug
    /// runs keep it: their traces are used to add dataset items and replay from trace.
    /// Deferred/production runs control replay through <see cref="RunArtifactOptions"/> instead.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CaptureReplayInput { get; init; } = true;

    /// <summary>
    /// Debug-only switch: when true (and Mode != Full), nodes with external side effects skip real
    /// hardware/network writes and return deterministic mock outputs conforming to their catalog contracts.
    /// Ignored in Full mode so production runs never silently skip real device writes.
    /// </summary>
    public bool DryRunSideEffects { get; init; } = false;

    /// <summary>
    /// Optional per-node Dry-Run list for debug runs (Mode != Full): listed side-effect nodes run in
    /// mock mode while unlisted side-effect nodes still require AllowSideEffects.
    /// </summary>
    public IReadOnlyList<string>? DryRunNodeIds { get; init; } = null;

    /// <summary>本周期的配方版本、帧号和设备时钟。为空时报告里这些字段留空。</summary>
    public ExecutionTraceContext? Trace { get; init; }

    /// <summary>本周期的队列、超时、内存和并行度。为空时不额外收紧。</summary>
    public RealtimeResourcePolicy? Realtime { get; init; }

    /// <summary>为 true 时在运行结束后保留首张采集/输入图像为引用计数共享帧（Shadow Mode 使用）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CaptureShadowFrame { get; init; } = false;

    /// <summary>Shadow Mode 注入的只读共享帧；存在时候选配方自动替换相机采集节点而不再触发相机。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SharedImageFrame? InjectedShadowFrame { get; init; }

    /// <summary>为 true 时运行时硬性禁止一切外部设备写入或副作用节点执行（Shadow Mode 安全守卫）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ForbidSideEffects { get; init; } = false;
}

public sealed record ControlFlowDecision(
    string NodeId,
    string NodeType,
    IReadOnlyList<string> ActiveBranches,
    string? SelectedBranch = null,
    bool? Condition = null);

public sealed record ReplayInputArtifact(
    byte[] Png,
    string SourceNodeId,
    int Width,
    int Height);

public sealed record ReplayFrameSetFrameArtifact(
    byte[] Png,
    string CameraId,
    long Sequence,
    DateTimeOffset HostTimestamp,
    long? DeviceTimestampNs,
    long? TriggerId,
    string PixelFormat,
    int Width,
    int Height);

public sealed record ReplayFrameSetArtifact(
    string SourceNodeId,
    string GroupId,
    string TimestampBasis,
    double TriggerSkewUs,
    bool WithinTolerance,
    IReadOnlyList<string> CameraOrder,
    IReadOnlyList<ReplayFrameSetFrameArtifact> Frames);

/// <summary>
/// One image output port captured while a run executes (interactive debugging support).
/// Encoded at capture time because live Mats are disposed with the run data; masks are kept lossless.
/// </summary>
public sealed record RunNodeImage(
    string NodeId,
    string PortName,
    byte[] Bytes,
    int Width,
    int Height,
    string ContentType = "image/jpeg");

public sealed record WorkflowRunResult(
    string RunId,
    bool Success,
    double TotalDurationMs,
    bool PreviewAvailable,
    int PreviewWidth,
    int PreviewHeight,
    IReadOnlyList<NodeRunReport> NodeReports,
    IReadOnlyList<VisionOverlay> Overlays,
    byte[]? PreviewJpeg,
    string? Error = null,
    string DebugState = "Complete",
    string? HaltNodeId = null,
    string? HaltReason = null,
    string? QualityDisposition = null,
    IReadOnlyList<ControlFlowDecision>? ControlFlowDecisions = null,
    ReplayInputArtifact? ReplayInput = null,
    ReplayFrameSetArtifact? ReplayFrameSet = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public RunImageArtifacts? DeferredArtifacts { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public SharedImageFrame? CapturedShadowFrame { get; init; }
    public string? InputFrameHash { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>
    /// Structured failure classification (<see cref="VisionRunErrorCodes"/>) for runs that did not complete
    /// normally. <see cref="Error"/> stays the human-readable message; trace records persist this code so
    /// timeout, cancellation, node faults and host faults remain distinguishable.
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Per-node image outputs captured during the run (only when <see cref="VisionRunOptions.CaptureNodeImages"/>
    /// is enabled). Kept out of JSON payloads: images are served through the run image endpoints.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<RunNodeImage>? NodeImages { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<RunCaliperCircleDiagnostic>? CaliperDiagnostics { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<RunCaliperEdgeDiagnostic>? CaliperEdgeDiagnostics { get; init; }

    public string? RecipeVersion { get; init; }
    public string? FrameId { get; init; }
    public long? DeviceTimestampNs { get; init; }
    public DateTimeOffset? HostTimestamp { get; init; }
    public long? MemoryBeforeBytes { get; init; }
    public long? MemoryAfterBytes { get; init; }
}

/// <summary>Structured run failure codes carried by <see cref="WorkflowRunResult.ErrorCode"/>.</summary>
public static class VisionRunErrorCodes
{
    public const string Timeout = "timeout";
    public const string Cancelled = "cancelled";
    public const string NodeFailure = "node_failure";
    /// <summary>单个节点超出自身 <c>__timeoutMs</c> 预算。与整轮 <see cref="Timeout"/> 区分，便于直接定位节点。</summary>
    public const string NodeTimeout = "node_timeout";
    public const string RuntimeError = "runtime_error";
    public const string MemoryBudget = "memory_budget";
    public const string DiskSpace = "disk_space";
    public const string Backpressure = "backpressure";
    public const string FrameDropped = "frame_dropped";
}

public sealed record DebugRunRequest(WorkflowDefinition Workflow, VisionRunOptions Options);
