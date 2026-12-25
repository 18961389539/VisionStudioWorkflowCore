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
    private IReadOnlyList<BreakpointCondition> _conditionalBreakpoints = [];
    private string? _explicitSingleNodeId;
    public NodeIntermediateCache? IntermediateCache { get; private set; }
    public NodeCacheContext? CacheContext { get; private set; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _nodeCacheKeys =
        new(StringComparer.OrdinalIgnoreCase);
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
        _conditionalBreakpoints = options.Mode == DebugRunMode.Breakpoints && options.ConditionalBreakpoints is { Count: > 0 }
            ? options.ConditionalBreakpoints
            : [];
        IntermediateCache = options.IntermediateCache;
        CacheContext = options.CacheContext;
        _nodeCacheKeys.Clear();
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

    /// <summary>
    /// 字段级条件断点：检查节点输出摘要（或 param.* 参数）是否满足配置的条件表达式。
    /// </summary>
    public bool HaltOnConditionalSummary(NodeDefinition node, IReadOnlyDictionary<string, object?> summary)
    {
        if (_conditionalBreakpoints.Count == 0) return false;
        foreach (var cond in _conditionalBreakpoints)
        {
            if (!string.Equals(cond.NodeId, "*", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(cond.NodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!TryResolveConditionField(node, summary, cond.Field, out var actual))
                continue;

            if (!EvaluateCondition(actual, cond.Operator, cond.Value))
                continue;

            lock (_debugGate)
            {
                if (Halted) return false;
                Halted = true;
                HaltNodeId = node.Id;
                HaltReason = $"Conditional breakpoint matched: {cond.Field} {cond.Operator} {cond.Value} (actual={actual ?? "null"}).";
                return true;
            }
        }
        return false;
    }

    internal void RecordNodeCacheKey(string nodeId, string cacheKey) => _nodeCacheKeys[nodeId] = cacheKey;

    internal IReadOnlyDictionary<string, string>? GetUpstreamCacheKeys(string nodeId)
    {
        var edges = IncomingDataEdges(nodeId);
        if (edges.Count == 0) return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var edge in edges)
        {
            if (_nodeCacheKeys.TryGetValue(edge.SourceNodeId, out var key))
                map[edge.SourceNodeId] = key;
        }
        return map.Count > 0 ? map : null;
    }

    private static bool TryResolveConditionField(
        NodeDefinition node,
        IReadOnlyDictionary<string, object?> summary,
        string field,
        out object? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(field)) return false;
        var trimmed = field.Trim();
        if (trimmed.StartsWith("param.", StringComparison.OrdinalIgnoreCase))
        {
            var paramKey = trimmed["param.".Length..];
            if (node.Parameters is not null && node.Parameters.TryGetValue(paramKey, out var jsonEl))
            {
                value = jsonEl.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.Number => jsonEl.TryGetDouble(out var d) ? d : jsonEl.GetRawText(),
                    System.Text.Json.JsonValueKind.String => jsonEl.GetString(),
                    System.Text.Json.JsonValueKind.True => true,
                    System.Text.Json.JsonValueKind.False => false,
                    _ => jsonEl.GetRawText()
                };
                return true;
            }
            return false;
        }

        if (string.Equals(trimmed, "nodeId", StringComparison.OrdinalIgnoreCase))
        {
            value = node.Id;
            return true;
        }
        if (string.Equals(trimmed, "nodeType", StringComparison.OrdinalIgnoreCase))
        {
            value = node.Type;
            return true;
        }
        if (string.Equals(trimmed, "output", StringComparison.OrdinalIgnoreCase))
        {
            return summary.TryGetValue("disposition", out value) || summary.TryGetValue("output", out value);
        }

        var summaryKey = trimmed.StartsWith("summary.", StringComparison.OrdinalIgnoreCase)
            ? trimmed["summary.".Length..]
            : trimmed.StartsWith("result.", StringComparison.OrdinalIgnoreCase)
                ? trimmed["result.".Length..]
                : trimmed;
        return summary.TryGetValue(summaryKey, out value);
    }

    private static bool EvaluateCondition(object? actual, string op, string expected)
    {
        if (actual is null) return string.Equals(op, "==", StringComparison.Ordinal) && string.Equals(expected, "null", StringComparison.OrdinalIgnoreCase);
        var actualText = Convert.ToString(actual, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        if (string.Equals(op, "contains", StringComparison.OrdinalIgnoreCase))
            return actualText.Contains(expected, StringComparison.OrdinalIgnoreCase);

        if (double.TryParse(actualText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var actualNum) &&
            double.TryParse(expected, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var expectedNum))
        {
            return op switch
            {
                "==" or "=" => Math.Abs(actualNum - expectedNum) <= 1e-9,
                "!=" => Math.Abs(actualNum - expectedNum) > 1e-9,
                ">" => actualNum > expectedNum,
                ">=" => actualNum >= expectedNum,
                "<" => actualNum < expectedNum,
                "<=" => actualNum <= expectedNum,
                _ => false
            };
        }

        return op switch
        {
            "==" or "=" => string.Equals(actualText, expected, StringComparison.OrdinalIgnoreCase),
            "!=" => !string.Equals(actualText, expected, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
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
