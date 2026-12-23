namespace VisionStudio.Engine.Runtime;

public sealed partial class VisionWorkflowData
{
    public DebugRunMode DebugMode { get; private set; } = DebugRunMode.Full;
    public string? TargetNodeId { get; private set; }
    public bool AllowSideEffects { get; private set; }
    public bool ForbidSideEffects { get; private set; }
    public SharedImageFrame? InjectedShadowFrame { get; private set; }
    public bool DryRunSideEffects { get; private set; }
    private HashSet<string> _dryRunNodeIds = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _conditionalSideEffectNodeIds = new(StringComparer.OrdinalIgnoreCase);
    private Func<NodeDefinition, bool>? _requiresSideEffectApproval;
    private bool _breakOnNg;
    private string? _explicitSingleNodeId;
    public bool Halted { get; private set; }
    public string? HaltNodeId { get; private set; }
    public string? HaltReason { get; private set; }
    public bool ReportStartReached { get; private set; }
    public ExecutionTraceContext? Trace { get; private set; }
    public RealtimeResourcePolicy? Realtime { get; private set; }

    public void Configure(VisionRunOptions? options)
    {
        options ??= new VisionRunOptions();
        DebugMode = options.Mode;
        TargetNodeId = options.TargetNodeId;
        AllowSideEffects = options.AllowSideEffects;
        ForbidSideEffects = options.ForbidSideEffects;
        InjectedShadowFrame = options.InjectedShadowFrame;
        DryRunSideEffects = options.Mode != DebugRunMode.Full && options.DryRunSideEffects;
        _dryRunNodeIds = options.Mode != DebugRunMode.Full && options.DryRunNodeIds is { Count: > 0 }
            ? new HashSet<string>(options.DryRunNodeIds, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _breakpoints = new HashSet<string>(options.Breakpoints ?? [], StringComparer.OrdinalIgnoreCase);
        _breakOnNg = options.Mode == DebugRunMode.Breakpoints && options.BreakOnNg;
        ReportStartReached = DebugMode is not (DebugRunMode.RunFromNode or DebugRunMode.RunNode);
        CaptureNodeImages = options.CaptureNodeImages;
        _progressObserver = options.ProgressObserver;
        _completedNodeCount = 0;
        Trace = options.Trace;
        Realtime = options.Realtime;
    }

    public void ConfigureSideEffectGuard(
        Func<NodeDefinition, bool> requiresSideEffectApproval,
        IReadOnlyList<StructuredControlRegion> regions)
    {
        _requiresSideEffectApproval = requiresSideEffectApproval;
        _conditionalSideEffectNodeIds = DebugSideEffectPolicy.CollectConditionalBranchNodeIds(regions);
    }

    public bool RequiresSideEffectApproval(NodeDefinition node)
        => _requiresSideEffectApproval?.Invoke(node) == true;

    public bool IsDryRunNode(NodeDefinition node)
        => DebugMode != DebugRunMode.Full &&
           (DryRunSideEffects || _dryRunNodeIds.Contains(node.Id) || node.GetBool("__dryRun", false));

    public bool ShouldBlockConditionalSideEffect(NodeDefinition node)
    {
        if (ForbidSideEffects && RequiresSideEffectApproval(node)) return true;
        if (DebugMode == DebugRunMode.Full || AllowSideEffects || IsDryRunNode(node)) return false;
        if (!_conditionalSideEffectNodeIds.Contains(node.Id)) return false;
        if (string.Equals(node.Id, Volatile.Read(ref _explicitSingleNodeId), StringComparison.OrdinalIgnoreCase))
            return false;
        if (DebugMode is DebugRunMode.RunNode or DebugRunMode.RunFromNode &&
            string.Equals(node.Id, TargetNodeId, StringComparison.OrdinalIgnoreCase))
            return false;
        return RequiresSideEffectApproval(node);
    }

    public StepDebugDecision BeforeNode(string nodeId)
    {
        // 生产 Full 模式没有断点、强制执行或恢复跳过：直接放行（2026-12-01）。
        // 旧实现每个节点都要取 _debugGate，并行分支会在这个全局锁上互相串行。
        if (DebugMode == DebugRunMode.Full &&
            Volatile.Read(ref _forceExecuteNodeId) is null &&
            !Volatile.Read(ref _resumeSkipCompleted) &&
            !Halted)
            return StepDebugDecision.Execute;

        lock (_debugGate)
        {
            if (_forceExecuteNodeId is { } forced && forced.Equals(nodeId, StringComparison.OrdinalIgnoreCase))
            {
                // Debug-session "run node with cached inputs": execute exactly this node even while halted.
                _forceExecuteNodeId = null;
                return StepDebugDecision.Execute;
            }

            if (Halted) return StepDebugDecision.Skip;

            if (_resumeSkipCompleted && _executedNodes.ContainsKey(nodeId))
            {
                // Session resume: nodes already executed in earlier segments stay skipped. Their cached
                // outputs feed newly executed nodes and their side effects are never re-fired.
                return StepDebugDecision.Skip;
            }

            if (DebugMode == DebugRunMode.Breakpoints && _breakpoints.Contains(nodeId))
            {
                Halted = true;
                HaltNodeId = nodeId;
                HaltReason = "Breakpoint reached before node execution.";
                return StepDebugDecision.HaltBefore;
            }

            if ((DebugMode is DebugRunMode.RunFromNode or DebugRunMode.RunNode) && !ReportStartReached &&
                nodeId.Equals(TargetNodeId, StringComparison.OrdinalIgnoreCase))
            {
                ReportStartReached = true;
            }

            return StepDebugDecision.Execute;
        }
    }

    public NodeExecutionPhase CurrentPhase =>
        (DebugMode is DebugRunMode.RunFromNode or DebugRunMode.RunNode) && !ReportStartReached
            ? NodeExecutionPhase.Warmup
            : NodeExecutionPhase.Run;

    public void AfterNode(string nodeId)
    {
        // 只有 RunNode 模式会在目标节点执行后暂停；Full/断点模式下这里不产生任何状态变化。
        if (DebugMode != DebugRunMode.RunNode) return;

        lock (_debugGate)
        {
            if (DebugMode == DebugRunMode.RunNode && nodeId.Equals(TargetNodeId, StringComparison.OrdinalIgnoreCase))
            {
                Halted = true;
                HaltNodeId = nodeId;
                HaltReason = "Run Node target completed.";
            }
        }
    }

    /// <summary>
    /// Debug-session resume: clears the halt that stopped the previous segment (the hit breakpoint is
    /// consumed so the next segment steps past it) and switches into skip-completed mode so already
    /// executed nodes are not re-run and their cached outputs keep feeding downstream inputs.
    /// </summary>
    public void ResumeFromHalt()
    {
        lock (_debugGate)
        {
            if (HaltNodeId is { } haltedNode) _breakpoints.Remove(haltedNode);
            Halted = false;
            HaltNodeId = null;
            HaltReason = null;
            _resumeSkipCompleted = true;
        }
    }

    /// <summary>
    /// NG breakpoint: after a node reports disposition=NG in Breakpoints mode, halt with this node as
    /// the halt point. ResumeFromHalt clears the halt and skips the already executed node on continue.
    /// </summary>
    public bool HaltOnNgSummary(string nodeId, IReadOnlyDictionary<string, object?> summary)
    {
        if (!_breakOnNg || !summary.TryGetValue("disposition", out var raw) || raw is null
            || !string.Equals(raw.ToString(), "NG", StringComparison.OrdinalIgnoreCase)) return false;
        lock (_debugGate)
        {
            if (Halted) return false;
            Halted = true;
            HaltNodeId = nodeId;
            HaltReason = $"NG breakpoint reached after node execution (disposition={raw}).";
            return true;
        }
    }

    /// <summary>Forces the next observation of <paramref name="nodeId"/> to execute (debug-session run-node).</summary>
    public void ForceExecuteNode(string nodeId)
    {
        lock (_debugGate)
        {
            _forceExecuteNodeId = nodeId;
            Volatile.Write(ref _explicitSingleNodeId, nodeId);
        }
    }

    public void ClearExplicitSingleNode() => Volatile.Write(ref _explicitSingleNodeId, null);

    public bool HasExecuted(string nodeId) => _executedNodes.ContainsKey(nodeId);

    public IReadOnlyList<string> ExecutedNodeIds =>
        _executedNodes.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Clears a captured execution error without touching reports/outputs (used by interactive node runs).</summary>
    public void ClearError()
    {
        Interlocked.Exchange(ref _fault, null);
        Volatile.Write(ref _lastFaultedNodeId, null);
    }
}
