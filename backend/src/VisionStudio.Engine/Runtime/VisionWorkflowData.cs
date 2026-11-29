using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace VisionStudio.Engine.Runtime;

public sealed record VisionNodeFault(string NodeId, Exception Exception, string Error);

/// <summary>flow.forEach continueOnError 汇总的一条失败项；Index 是当前集合的零基序号。</summary>
public sealed record ForEachIterationFailure(int Index, int? SourceIndex, string NodeId, string Error);

/// <summary>flow.merge 的到达台账：arrived/missing 使用合并节点上的控制端口名。</summary>
public sealed record MergeArrivalView(
    IReadOnlyList<string> ArrivedCases,
    IReadOnlyList<string> MissingCases,
    string Policy,
    bool PolicySatisfied,
    bool Duplicate);

/// <summary>flow.while 每轮条件采样记录：requireFreshCondition 失败时可定位缺失迭代号与来源。</summary>
public sealed record LoopConditionSample(int Iteration, string NodeId, string Port, bool Executed, bool? Condition);

/// <summary>flow.try 的重试资格：非确定性/带动作的 body 不再被编译期拒绝，而是明确报告 retryable=false。</summary>
public sealed record TryRetryEligibility(bool Retryable, string Reason)
{
    public static TryRetryEligibility Pipeline { get; } = new(true, "deterministic-pipeline-body");
}

/// <summary>
/// Per-run in-memory state. Workflow Core owns scheduling; this object owns native vision data.
/// persistState=false is required because OpenCV Mat must never cross a persistence boundary.
/// </summary>
public sealed class VisionWorkflowData : IDisposable
{
    private VisionNodeFault? _fault;
    private string? _lastFaultedNodeId;
    private readonly object _resourceGate = new();
    private readonly object _debugGate = new();
    /// <summary>序列化节点图像捕获的预算检查与记账：并行分支会并发捕获，读-判-写必须原子。</summary>
    private readonly object _imageGate = new();
    private readonly List<IDisposable> _ownedResources = [];
    private readonly Dictionary<string, List<IDisposable>> _resourcesByNode = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IDisposable, int> _resourceRefCounts = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentQueue<NodeRunReport> _nodeReports = new();
    private readonly ConcurrentQueue<VisionOverlay> _overlays = new();
    private readonly ConcurrentDictionary<string, bool> _branchConditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _switchSelections = new(StringComparer.OrdinalIgnoreCase);
    // 通用循环（flow.while / flow.repeat / flow.break）的跨迭代状态：
    // 条件槽由循环末尾的采样步写入，Workflow Core 的 While 原语每轮重新求值 Condition 表达式。
    private readonly ConcurrentDictionary<string, bool> _loopConditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _loopBreaks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _loopCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _loopTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _loopKinds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _nodeExecutionCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _loopConditionStartCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _loopGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _loopEndTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _forEachIterationIndices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _forEachIterationFailed = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<ForEachIterationFailure>> _forEachFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _mergeExecutions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<LoopConditionSample>> _loopConditionSamples = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _loopStartTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _loopLastEndTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<double>> _loopIterationTimings = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, TryRetryEligibility> _tryRetryEligibility =
        new Dictionary<string, TryRetryEligibility>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<StructuredControlRegion> _controlRegions = [];
    private readonly ConcurrentDictionary<string, bool> _trySucceeded = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _tryRegionGate = new();
    private readonly object _tryAttemptGate = new();
    private IReadOnlyDictionary<string, IReadOnlyList<string>>? _tryBodyNodeIds;
    private string? _activeTryNodeId;
    private int _activeTryAttempt;
    private readonly ConcurrentDictionary<string, ControlFlowDecision> _controlFlowDecisions = new(StringComparer.OrdinalIgnoreCase);
    private long _timelineOrigin;
    private long _executionSequence;
    private int _completedNodeCount;
    private Action<NodeRunProgressEvent>? _progressObserver;
    private HashSet<string> _breakpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _executedNodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<NodeImageKey, RunNodeImage> _nodeImages = new(NodeImageKeyComparer.Instance);
    private const int MaxNodeImages = 32;
    /// <summary>单次运行全部节点图像的编码字节总预算：高分辨率/多图像节点不能只靠张数上限约束内存。</summary>
    private const long MaxNodeImagesTotalBytes = 16L * 1024 * 1024;
    private long _nodeImageBytes;
    private readonly Dictionary<string, RunCaliperCircleDiagnostic> _caliperDiagnostics = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RunCaliperEdgeDiagnostic> _caliperEdgeDiagnostics = new(StringComparer.OrdinalIgnoreCase);
    private const long MaxCaliperDiagnosticBytes = 16L * 1024 * 1024;
    private long _caliperDiagnosticBytes;
    private bool _resumeSkipCompleted;
    private string? _forceExecuteNodeId;
    private WorkflowDefinition _definition = new("empty", "Empty", [], []);
    private IReadOnlyDictionary<string, NodeDefinition> _nodesById =
        new Dictionary<string, NodeDefinition>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, IReadOnlyList<EdgeDefinition>> _incomingDataEdges =
        new Dictionary<string, IReadOnlyList<EdgeDefinition>>(StringComparer.OrdinalIgnoreCase);

    public WorkflowDefinition Definition
    {
        get => _definition;
        set
        {
            _definition = value;
            _nodesById = value.Nodes
                .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
            _incomingDataEdges = value.Edges
                .Where(e => !WorkflowGraph.IsControlEdge(e))
                .GroupBy(e => e.TargetNodeId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => (IReadOnlyList<EdgeDefinition>)x.ToArray(), StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Identity of the compiled plan currently executing this data, set by the runner from its plan lease
    /// (workflow id + content fingerprint + catalog revision). Host-owned executors key PerNode plugin
    /// instances by it so two workflows that reuse a node id never share state; the plan cache releases
    /// the matching instances when the entry leaves the cache.
    /// </summary>
    public string? WorkflowScope { get; set; }
    public string? RunId { get; set; }

    /// <summary>
    /// A02：本次执行的设备命令所有权令牌（由运行入口的租约环境捕获）。节点运行时在真实派发前
    /// 重入该环境——即使 Workflow Core 的调度边界丢失执行上下文，派发仍携带正确的所有权身份；
    /// 令牌被换代/撤销后，旧执行的后续派发会在派发边界被拒绝。
    /// </summary>
    public IDeviceCommandOwnershipToken? Ownership { get; set; }

    /// <summary>
    /// 模型资产读取端口（P0）：由运行入口从 <see cref="VisionRunOptions.ModelAssets"/> 或宿主注册的实现注入，
    /// 沿 数据 → 派发器 → 执行上下文 传下去，节点据此解析 modelAssetId，不依赖 Api 程序集。
    /// </summary>
    public IModelAssetSource? ModelAssets { get; set; }

    public NodeDefinition RequireNode(string nodeId) => _nodesById.TryGetValue(nodeId, out var node)
        ? node
        : throw new InvalidOperationException($"Node '{nodeId}' was not found in the visual workflow definition.");

    public IReadOnlyList<EdgeDefinition> IncomingDataEdges(string nodeId) =>
        _incomingDataEdges.TryGetValue(nodeId, out var edges) ? edges : [];

    public ConcurrentDictionary<string, IReadOnlyDictionary<string, VisionValue>> OutputsByNode { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Bounded, frozen per-node lists consumed by the structured Workflow Core Foreach primitive.</summary>
    public ConcurrentDictionary<string, IReadOnlyList<VisionDetection>> ForEachCollections { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, IReadOnlyList<string>> PipelineSegments { get; set; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    // Retained for source compatibility with V0.28 plugins; the recursive compiler no longer reads
    // this global value because nested If nodes must not overwrite their parent's condition.
    public bool BranchCondition { get; set; }

    public void SetBranchCondition(string nodeId, bool condition, string nodeType = "flow.if")
    {
        BranchCondition = condition;
        _branchConditions[nodeId] = condition;
        _controlFlowDecisions[nodeId] = new ControlFlowDecision(
            nodeId,
            nodeType,
            [condition ? "true" : "false"],
            condition ? "true" : "false",
            condition);
    }

    public bool GetBranchCondition(string nodeId) => _branchConditions.TryGetValue(nodeId, out var value)
        ? value
        : throw new InvalidOperationException($"Branch condition for If node '{nodeId}' has not been evaluated.");

    /// <summary>Read-only view for Workflow Core's expression evaluator, which restricts arbitrary method calls.</summary>
    public IReadOnlyDictionary<string, bool> BranchConditions => _branchConditions;

    public void SetSwitchSelection(string nodeId, string selectedPort)
    {
        if (!selectedPort.Equals("default", StringComparison.OrdinalIgnoreCase) &&
            !System.Text.RegularExpressions.Regex.IsMatch(selectedPort, "^case([1-9]|1[0-6])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new InvalidOperationException($"Switch '{nodeId}' selected invalid branch '{selectedPort}'.");
        _switchSelections[nodeId] = selectedPort;
        _controlFlowDecisions[nodeId] = new ControlFlowDecision(nodeId, "flow.switch", [selectedPort], selectedPort);
    }

    public string GetSwitchSelection(string nodeId) => _switchSelections.TryGetValue(nodeId, out var value)
        ? value
        : throw new InvalidOperationException($"Branch selection for Switch node '{nodeId}' has not been evaluated.");

    public IReadOnlyDictionary<string, string> SwitchSelections => _switchSelections;

    // ===== 通用循环（flow.while / flow.repeat / flow.break，2026-10-26） =====

    /// <summary>
    /// 循环条件槽。编译期把 flow.while 编译成 Workflow Core 的 While 原语，Condition 表达式为
    /// <c>data.LoopConditions[id] &amp;&amp; data.LoopBreaks[id] == false &amp;&amp; 迭代预算</c>；
    /// 每轮循环体末尾由采样步写入本轮条件，因此 Condition 每轮都会被重新求值。
    /// </summary>
    public IReadOnlyDictionary<string, bool> LoopConditions => _loopConditions;

    /// <summary>中断标志：flow.break 置位后，本轮剩余步骤被跳过，下一轮条件求值直接失败从而退出循环。</summary>
    public IReadOnlyDictionary<string, bool> LoopBreaks => _loopBreaks;

    public IReadOnlyDictionary<string, int> LoopCounters => _loopCounters;

    public IReadOnlyDictionary<string, int> LoopTotals => _loopTotals;

    /// <summary>循环种类（while / repeat），仅用于诊断与追溯。</summary>
    public IReadOnlyDictionary<string, string> LoopKinds => _loopKinds;

    /// <summary>
    /// 循环开始前重置状态。条件槽初始为 true —— flow.while 是 **do-while** 语义
    /// （先执行循环体再判断），这与"先拍一次、不 OK 就重拍"的产线用法一致，
    /// 也避开了"条件来自循环体、首轮却还没有值"的求值死区。
    /// </summary>
    public void BeginLoop(string nodeId, string kind, int total = 0)
    {
        _loopKinds[nodeId] = kind;
        _loopConditions[nodeId] = true;
        _loopBreaks[nodeId] = false;
        _loopCounters[nodeId] = 0;
        _loopTotals[nodeId] = total;
        _loopConditionStartCounts.TryRemove(nodeId, out _);
        // 每次进入循环生成新的代数：嵌套循环每轮重新进入内层循环时，loopEnd 的迭代 token 必须重新唯一，
        // 否则“第 2 轮外层的第 1 次内层迭代”会被误判为重放。
        _loopGenerations.AddOrUpdate(nodeId, 1, (_, value) => value + 1);
        var started = Stopwatch.GetTimestamp();
        _loopStartTicks[nodeId] = started;
        _loopLastEndTicks[nodeId] = started;
        _loopIterationTimings.TryRemove(nodeId, out _);
    }

    /// <summary>累计一轮循环耗时；每轮结束时由 VisionLoopStep 调用，用于逐迭代性能诊断。</summary>
    public void RecordLoopIteration(string nodeId)
    {
        var now = Stopwatch.GetTimestamp();
        var last = _loopLastEndTicks.TryGetValue(nodeId, out var previous) ? previous : now;
        var elapsedMs = Stopwatch.GetElapsedTime(last, now).TotalMilliseconds;
        _loopIterationTimings.GetOrAdd(nodeId, _ => new ConcurrentQueue<double>()).Enqueue(elapsedMs);
        _loopLastEndTicks[nodeId] = now;
    }

    public double LoopElapsedMs(string nodeId)
        => _loopStartTicks.TryGetValue(nodeId, out var started)
            ? Stopwatch.GetElapsedTime(started).TotalMilliseconds
            : 0;

    public IReadOnlyList<double> LoopIterationTimings(string nodeId)
        => _loopIterationTimings.TryGetValue(nodeId, out var queue) ? queue.ToArray() : [];

    /// <summary>当前循环调用的代数（BeginLoop 递增）；用于构造不会被嵌套循环误撞的迭代 token。</summary>
    public int LoopGeneration(string nodeId) => _loopGenerations.TryGetValue(nodeId, out var value) ? value : 0;

    /// <summary>
    /// 登记一次 loopEnd 到达。token 由运行 + 循环 + 代数 + 迭代号组成；同一 token 第二次出现
    /// 说明旧迭代被重放，必须拒绝而不是再次进入循环体。
    /// </summary>
    public string RegisterLoopEndToken(string loopNodeId, int iteration)
    {
        var token = $"{RunId ?? "run"}:{loopNodeId}:{LoopGeneration(loopNodeId)}:{iteration}";
        if (!_loopEndTokens.TryAdd(token, loopNodeId))
            throw new InvalidOperationException(
                $"flow.loopEnd '{loopNodeId}' received a replayed iteration token '{token}'; the loop body must not re-enter a completed iteration.");
        return token;
    }

    /// <summary>进入 forEach 的某一项：索引变化时清除上一项的失败标记（同一项内后续节点会被跳过）。</summary>
    public void BeginForEachIteration(string loopNodeId, int index)
    {
        if (_forEachIterationIndices.TryGetValue(loopNodeId, out var current) && current == index)
        {
            // 同一项的后续节点：保留失败标记。
            return;
        }
        _forEachIterationIndices[loopNodeId] = index;
        _forEachIterationFailed[loopNodeId] = false;
    }

    public bool IsForEachIterationFailed(string loopNodeId)
        => _forEachIterationFailed.TryGetValue(loopNodeId, out var failed) && failed;

    public void MarkForEachIterationFailed(string loopNodeId) => _forEachIterationFailed[loopNodeId] = true;

    /// <summary>记录一条 forEach 失败项，并把 failedCount / failedItemsJson 写回循环节点输出。</summary>
    public void RecordForEachFailure(string loopNodeId, int index, int? sourceIndex, string nodeId, Exception exception)
    {
        var queue = _forEachFailures.GetOrAdd(loopNodeId, _ => new ConcurrentQueue<ForEachIterationFailure>());
        queue.Enqueue(new ForEachIterationFailure(index, sourceIndex, nodeId, exception.Message));
        MarkForEachIterationFailed(loopNodeId);
        var failures = queue.ToArray();
        if (OutputsByNode.TryGetValue(loopNodeId, out var outputs))
        {
            var updated = new Dictionary<string, VisionValue>(outputs, StringComparer.OrdinalIgnoreCase)
            {
                ["failedCount"] = VisionValue.Integer(failures.Length),
                ["failedItemsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(failures)),
                ["itemValid"] = VisionValue.Boolean(false)
            };
            OutputsByNode[loopNodeId] = updated;
        }
    }

    public IReadOnlyList<ForEachIterationFailure> ForEachFailures(string loopNodeId)
        => _forEachFailures.TryGetValue(loopNodeId, out var queue) ? queue.ToArray() : [];

    /// <summary>
    /// forEach 完成时清空逐项上下文：done 路径不能读到最后一轮的 index/center 等残留值。
    /// 计数、失败台账和原始列表保留。
    /// </summary>
    public void CompleteForEach(string loopNodeId)
    {
        if (!OutputsByNode.TryGetValue(loopNodeId, out var existing)) return;
        var processedCount = existing.TryGetValue("count", out var count) && count.Value is long value ? value : 0;
        var outputs = new Dictionary<string, VisionValue>(existing, StringComparer.OrdinalIgnoreCase)
        {
            ["index"] = VisionValue.Integer(-1),
            ["sourceIndex"] = VisionValue.Integer(-1),
            ["center"] = VisionValue.Point(new VisionPoint2D(0, 0)),
            ["circle"] = VisionValue.Circle(new VisionCircle(0, 0, 0)),
            ["rectangle"] = VisionValue.Rectangle(new VisionRectangle2D(0, 0, 0, 0)),
            ["x"] = VisionValue.Double(0),
            ["y"] = VisionValue.Double(0),
            ["itemValid"] = VisionValue.Boolean(false),
            ["processedCount"] = VisionValue.Integer(processedCount),
            ["exitSource"] = VisionValue.String("completed"),
            ["totalElapsedMs"] = VisionValue.Double(Math.Round(LoopElapsedMs(loopNodeId), 3))
        };
        outputs.Remove("confidence");
        outputs.Remove("classId");
        OutputsByNode[loopNodeId] = outputs;
    }

    /// <summary>节点位于哪个 flow.forEach 循环体内；不在任何 forEach 体内返回 null。</summary>
    public string? ForEachLoopForNode(string nodeId)
        => _forEachBodyLoops.TryGetValue(nodeId, out var loopId) ? loopId : null;

    /// <summary>当前 forEach 迭代项（Index 来自循环节点的 index 输出，SourceIndex 来自原始检测）。</summary>
    public (int Index, int? SourceIndex)? CurrentForEachItem(string loopNodeId)
    {
        if (!OutputsByNode.TryGetValue(loopNodeId, out var outputs)) return null;
        if (!outputs.TryGetValue("index", out var indexValue) || indexValue.Value is not long index) return null;
        int? sourceIndex = null;
        if (outputs.TryGetValue("sourceIndex", out var sourceValue) && sourceValue.Value is long source) sourceIndex = (int)source;
        else if (ForEachCollections.TryGetValue(loopNodeId, out var collection) && index >= 0 && index < collection.Count)
            sourceIndex = collection[(int)index].SourceIndex;
        return ((int)index, sourceIndex);
    }

    /// <summary>
    /// flow.merge 的到达台账：从结构化控制区域反推“哪个分支实际到达”，并给出缺失端口。
    /// 非结构化/旧版线性控制流返回 null，调用方保持原有标记语义。
    /// </summary>
    public MergeArrivalView? DescribeMergeArrival(string mergeNodeId, string? executionScope = null)
    {
        var region = _controlRegions.FirstOrDefault(candidate =>
            candidate.JoinNodeId.Equals(mergeNodeId, StringComparison.OrdinalIgnoreCase) &&
            candidate.Kind is "If" or "IfBoolean" or "Switch" or "Try");
        if (region is null) return null;

        var incoming = Definition.Edges
            .Where(edge => WorkflowGraph.IsControlEdge(edge) && edge.TargetNodeId.Equals(mergeNodeId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var portByBranch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var edge in incoming)
        {
            var branch = region.BranchNodeIds.FirstOrDefault(pair => pair.Value.Contains(edge.SourceNodeId, StringComparer.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(branch.Key))
                throw new InvalidOperationException(
                    $"flow.merge '{mergeNodeId}' input '{edge.TargetPort}' is not reachable from any branch of {region.Kind} '{region.ControlNodeId}'.");
            portByBranch[branch.Key] = edge.TargetPort;
        }
        if (portByBranch.Count != portByBranch.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            throw new InvalidOperationException(
                $"flow.merge '{mergeNodeId}' assigns more than one branch to the same input port; each branch needs its own reachable merge port.");

        var executedBranch = region.Kind switch
        {
            "If" or "IfBoolean" => _branchConditions.TryGetValue(region.ControlNodeId, out var condition) && condition ? "true" : "false",
            "Switch" => _switchSelections.TryGetValue(region.ControlNodeId, out var selected) ? selected : string.Empty,
            "Try" => _trySucceeded.TryGetValue(region.ControlNodeId, out var succeeded) && succeeded ? "success" : "error",
            _ => string.Empty
        };
        var arrived = portByBranch.TryGetValue(executedBranch, out var port) ? new[] { port } : [];
        var allPorts = incoming.Select(edge => edge.TargetPort).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var missing = allPorts.Where(candidate => !arrived.Contains(candidate, StringComparer.OrdinalIgnoreCase)).ToArray();
        var policy = RequireNode(mergeNodeId).GetString("policy", "any").Trim().ToLowerInvariant();
        var satisfied = policy == "all" ? missing.Length == 0 : arrived.Length > 0;
        // 同一个 merge 在循环里每轮都会合法执行一次；重复 token 只在同一轮/同一迭代内判定。
        var duplicate = !_mergeExecutions.TryAdd(executionScope ?? mergeNodeId, true);
        return new MergeArrivalView(arrived, missing, policy, satisfied, duplicate);
    }

    public void SetLoopCondition(string nodeId, bool condition) => _loopConditions[nodeId] = condition;

    public void RequestLoopBreak(string nodeId) => _loopBreaks[nodeId] = true;

    public void RecordNodeExecution(string nodeId)
    {
        if (_nodeExecutionCounts.ContainsKey(nodeId))
            _nodeExecutionCounts.AddOrUpdate(nodeId, 1, (_, value) => value + 1);
    }

    public void BeginLoopConditionSample(string loopNodeId, string sourceNodeId) =>
        _loopConditionStartCounts[loopNodeId] = _nodeExecutionCounts.GetOrAdd(sourceNodeId, 0);

    public bool WasLoopConditionSourceExecuted(string loopNodeId, string sourceNodeId) =>
        _loopConditionStartCounts.TryGetValue(loopNodeId, out var start) && GetNodeExecutionCount(sourceNodeId) > start;

    /// <summary>记录一次 while 条件采样；迭代号采用 1 基，与 node 文档/验收口径一致。</summary>
    public void RecordLoopConditionSample(string loopNodeId, int iteration, string sourceNodeId, string sourcePort,
        bool executed, bool? condition)
    {
        var queue = _loopConditionSamples.GetOrAdd(loopNodeId, _ => new ConcurrentQueue<LoopConditionSample>());
        queue.Enqueue(new LoopConditionSample(iteration, sourceNodeId, sourcePort, executed, condition));
    }

    public IReadOnlyList<LoopConditionSample> LoopConditionSamples(string loopNodeId)
        => _loopConditionSamples.TryGetValue(loopNodeId, out var queue) ? queue.ToArray() : [];

    private long GetNodeExecutionCount(string nodeId) =>
        _nodeExecutionCounts.TryGetValue(nodeId, out var value) ? value : 0;

    public int IncrementLoopCounter(string nodeId) => _loopCounters.AddOrUpdate(nodeId, 1, (_, value) => value + 1);

    public int GetLoopCounter(string nodeId) => _loopCounters.TryGetValue(nodeId, out var value) ? value : 0;

    public int GetLoopTotal(string nodeId) => _loopTotals.TryGetValue(nodeId, out var value) ? value : 0;

    public bool IsLoopBroken(string nodeId) => _loopBreaks.TryGetValue(nodeId, out var value) && value;

    public void PublishLoopExit(string nodeId, int iterations, string reason)
    {
        if (!OutputsByNode.TryGetValue(nodeId, out var existing))
            throw new InvalidOperationException($"Loop node '{nodeId}' has no outputs.");
        var outputs = new Dictionary<string, VisionValue>(existing, StringComparer.OrdinalIgnoreCase)
        {
            ["iterations"] = VisionValue.Integer(iterations),
            ["exitReason"] = VisionValue.String(reason),
            // exitSource 是稳定机器可读码；exitReason 保留既有 completed/break 语义。
            ["exitSource"] = VisionValue.String(reason switch
            {
                "break" => "manualBreak",
                "conditionFalse" => "conditionFalse",
                "iterationLimit" => "iterationLimit",
                "timeBudgetExceeded" => "timeBudgetExceeded",
                "completed" => "completed",
                _ => reason
            }),
            ["limitReached"] = VisionValue.Boolean(reason == "iterationLimit"),
            ["totalElapsedMs"] = VisionValue.Double(Math.Round(LoopElapsedMs(nodeId), 3)),
            ["iterationTimingsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(
                LoopIterationTimings(nodeId).Select(ms => Math.Round(ms, 3)).ToArray()))
        };
        var samples = LoopConditionSamples(nodeId);
        if (samples.Count > 0)
        {
            var retained = samples.TakeLast(200).ToArray();
            outputs["conditionSampleCount"] = VisionValue.Integer(samples.Count);
            outputs["conditionSamplesJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(retained));
            outputs["conditionSource"] = VisionValue.String($"{retained[^1].NodeId}.{retained[^1].Port}");
        }
        OutputsByNode[nodeId] = outputs;
    }

    /// <summary>
    /// 把本轮序号写入循环节点的输出，供循环体内的节点通过 index/total/isLast 端口读取。
    /// 与 ForEach 把当前 detection 写进 OutputsByNode 的做法一致，因此数据边解析路径不变。
    /// </summary>
    public void PublishLoopIteration(string nodeId, int index, int total)
    {
        var outputs = OutputsByNode.TryGetValue(nodeId, out var existing)
            ? new Dictionary<string, VisionValue>(existing, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase);
        outputs["index"] = VisionValue.Integer(index);
        outputs["total"] = VisionValue.Integer(total);
        outputs["isLast"] = VisionValue.Boolean(total > 0 && index >= total - 1);
        outputs["iteration"] = VisionValue.Integer(index + 1);
        OutputsByNode[nodeId] = outputs;
    }

    public IReadOnlyDictionary<string, bool> TrySucceeded => _trySucceeded;

    public IReadOnlyList<string> GetTryBodyNodeIds(string nodeId)
    {
        lock (_tryRegionGate)
        {
            _tryBodyNodeIds ??= new StructuredWorkflowIrBuilder(
                Definition,
                Definition.Edges.Where(WorkflowGraph.IsControlEdge).ToArray()).Build().TryBodies;
            return _tryBodyNodeIds.TryGetValue(nodeId, out var ids)
                ? ids
                : throw new InvalidOperationException($"Try region '{nodeId}' is missing from the compiled workflow structure.");
        }
    }

    public void SetTryOutcome(string nodeId, bool succeeded, string? error, int attempts)
    {
        _trySucceeded[nodeId] = succeeded;
        _controlFlowDecisions[nodeId] = new ControlFlowDecision(nodeId, "flow.try", [succeeded ? "success" : "error"], succeeded ? "success" : "error", succeeded);
    }

    public void ConfigureTryRetryEligibility(IReadOnlyDictionary<string, TryRetryEligibility> eligibility)
        => _tryRetryEligibility = eligibility;

    public TryRetryEligibility RetryEligibilityFor(string nodeId)
        => _tryRetryEligibility.TryGetValue(nodeId, out var eligibility) ? eligibility : TryRetryEligibility.Pipeline;

    public void BeginTryAttempt(string nodeId, int attempt, IReadOnlyList<string> bodyNodeIds)
    {
        // A previous attempt may have produced early body outputs before a later node failed.
        // Drop the entire attempt's cached values before retrying; data edges into the error region
        // are rejected by the compiler, so failed/partial results cannot leak into recovery logic.
        foreach (var bodyNodeId in bodyNodeIds)
            OutputsByNode.TryRemove(bodyNodeId, out _);
        lock (_tryAttemptGate) { _activeTryNodeId = nodeId; _activeTryAttempt = attempt; }
    }

    public void ClearTryBodyOutputs(IEnumerable<string> bodyNodeIds)
    {
        foreach (var bodyNodeId in bodyNodeIds)
            OutputsByNode.TryRemove(bodyNodeId, out _);
    }

    public (string NodeId, int Attempt)? CurrentTryAttempt
    {
        get { lock (_tryAttemptGate) return _activeTryNodeId is null ? null : (_activeTryNodeId, _activeTryAttempt); }
    }

    public void EndTryAttempt()
    {
        lock (_tryAttemptGate) { _activeTryNodeId = null; _activeTryAttempt = 0; }
    }

    public void ClearHandledTryError(string nodeId, Exception exception)
    {
        var fault = Fault;
        if (fault is not null && fault.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase) &&
            ReferenceEquals(fault.Exception, exception))
            Interlocked.CompareExchange(ref _fault, null, fault);
    }

    /// <summary>
    /// Starts one run of a Parallel region: fresh branch execution ids, cleared terminal states and a
    /// cleared Join cache, then records the control-flow decision for the report timeline.
    /// </summary>
    public void MarkParallelBranches(string nodeId)
    {
        BeginParallelRegion(nodeId);
        _controlFlowDecisions[nodeId] = new ControlFlowDecision(
            nodeId,
            "flow.parallel",
            ["branch1", "branch2"]);
    }

    /// <summary>
    /// Starts a new run of a Parallel region. Called by the flow.parallel marker, and by the fanout
    /// node itself for implicit parallels (which have no marker), so a loop iteration never reads
    /// the previous iteration's branch states or Join cache.
    /// </summary>
    public string BeginParallelRegion(string regionId) => ParallelDispositions.BeginRegionRun(regionId);

    /// <summary>True when the node is the fanout point of a Parallel region (explicit or implicit).</summary>
    public bool IsParallelRegionEntry(string nodeId) => ParallelDispositions.RegionById(nodeId) is not null;

    /// <summary>Branch labels/timeout published by flow.parallel; consumed by the branch scheduler.</summary>
    public void ConfigureParallelBranches(string nodeId, IReadOnlyList<string> labels, int timeoutMs)
    {
        if (labels.Count > 0) ParallelDispositions.ConfigureBranches(nodeId, labels);
        if (timeoutMs > 0) _parallelBranchTimeouts[nodeId] = timeoutMs;
    }

    public int ParallelBranchTimeoutMs(string regionId)
        => _parallelBranchTimeouts.TryGetValue(regionId, out var timeout) ? timeout : 0;

    public void MarkBranchRunning(string regionId, string branchName) => ParallelDispositions.MarkBranchRunning(regionId, branchName);
    public void CompleteBranch(string regionId, string branchName, double elapsedMs) => ParallelDispositions.CompleteBranch(regionId, branchName, elapsedMs);
    public void FailBranch(string regionId, string branchName, double elapsedMs, string error) => ParallelDispositions.FailBranch(regionId, branchName, elapsedMs, error);
    public void CancelBranch(string regionId, string branchName, double elapsedMs, string reason) => ParallelDispositions.CancelBranch(regionId, branchName, elapsedMs, reason);
    public void RequestBranchCancellation(string regionId, string branchName, string reason) => ParallelDispositions.RequestBranchCancellation(regionId, branchName, reason);
    public void RegisterBranchCanceller(string regionId, string branchName, Action cancel) => ParallelDispositions.RegisterBranchCanceller(regionId, branchName, cancel);
    public void UnregisterBranchCanceller(string regionId, string branchName) => ParallelDispositions.UnregisterBranchCanceller(regionId, branchName);

    /// <summary>Stops every sibling branch of the region that owns <paramref name="nodeId"/>.</summary>
    public IReadOnlyList<string> CancelSiblingBranches(string nodeId, string reason)
        => ParallelDispositions.CancelSiblings(nodeId, reason);
    public string? CancellationReasonForNode(string nodeId) => ParallelDispositions.CancellationReasonForNode(nodeId);

    public IReadOnlyList<ControlFlowDecision> SnapshotControlFlowDecisions()
        => _controlFlowDecisions.Values.OrderBy(x => x.NodeId, StringComparer.OrdinalIgnoreCase).ToArray();
    public string? QualityDisposition { get; set; }
    public string? Error => Fault?.Error;

    /// <summary>
    /// 首个未处理故障的原子快照：错误文本、节点标识和原始异常始终属于同一次失败。
    /// 并行分支后续失败仍各自留节点报告，但不能覆盖运行级归因。
    /// </summary>
    public VisionNodeFault? Fault => Volatile.Read(ref _fault);
    public Exception? FaultedException => Fault?.Exception;
    public string? FaultedNodeId => Fault?.NodeId;
    public string? LastFaultedNodeId => Volatile.Read(ref _lastFaultedNodeId);

    public void RecordFault(string nodeId, Exception exception)
    {
        var fault = new VisionNodeFault(nodeId, exception, $"{nodeId}: {exception.Message}");
        Interlocked.CompareExchange(ref _fault, fault, null);
        Volatile.Write(ref _lastFaultedNodeId, nodeId);
    }

    /// <summary>Branch-scoped disposition tracker; Empty unless the workflow contains Parallel regions.</summary>
    public ParallelDispositionTracker ParallelDispositions { get; private set; } = ParallelDispositionTracker.Empty;
    private HashSet<string> _forEachBodyNodeIds = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _forEachBodyLoops = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _parallelBranchTimeouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _stickyScopes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Configures Parallel branch scoping and ForEach any-NG aggregation from structured regions.</summary>
    public void ConfigureParallelDispositions(IReadOnlyList<StructuredControlRegion> regions)
    {
        _controlRegions = regions;
        ParallelDispositions = ParallelDispositionTracker.FromRegions(regions);
        _forEachBodyLoops = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var region in regions.Where(region => region.Kind.Equals("ForEach", StringComparison.OrdinalIgnoreCase)))
        {
            if (!region.BranchNodeIds.TryGetValue("body", out var nodes)) continue;
            foreach (var nodeId in nodes) _forEachBodyLoops[nodeId] = region.ControlNodeId;
        }
        _forEachBodyNodeIds = _forEachBodyLoops.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Records one flow.result. Inside a Parallel branch the value is held in the branch slot
    /// (any-NG) until the paired Join merges it. ForEach bodies aggregate any-NG across iterations.
    /// Outside those scopes the default stays explicit overwrite — a retry that finally passes must
    /// be able to clear an earlier NG; sticky=true keeps any-NG until flow.result runs with resetScope.
    /// </summary>
    public DispositionContribution RecordDisposition(string nodeId, string disposition, bool sticky = false)
    {
        if (ParallelDispositions.TryGetBranchScope(nodeId, out var regionId, out var branchName))
        {
            var previous = ParallelDispositions.GetBranchDisposition(regionId, branchName);
            var branchDisposition = ParallelDispositions.ContributeBranchDisposition(regionId, branchName, disposition);
            return new DispositionContribution(disposition, ScopedToBranch: true, regionId, branchName, branchDisposition,
                ScopeId: $"{regionId}.{branchName}", PreviousDisposition: previous);
        }

        var scopeId = _forEachBodyLoops.TryGetValue(nodeId, out var loopId) ? $"forEach:{loopId}" : "run";
        // sticky 是作用域级策略：第一次写入声明后，本作用域后续写入一律按 any-NG 合并，
        // 直到显式 reset 清空。forEach 体天然跨迭代 any-NG，无需声明。
        if (sticky) _stickyScopes.Add(scopeId);
        var previousDisposition = QualityDisposition;
        var aggregate = _forEachBodyNodeIds.Contains(nodeId) || _stickyScopes.Contains(scopeId);
        QualityDisposition = aggregate && previousDisposition is not null
            ? ParallelDispositionTracker.Combine(previousDisposition, disposition)
            : disposition;
        return new DispositionContribution(disposition, ScopedToBranch: false, ScopeId: scopeId, PreviousDisposition: previousDisposition);
    }

    /// <summary>Clears the disposition of the scope that owns <paramref name="nodeId"/>; used by an explicit reset.</summary>
    public bool ResetDisposition(string nodeId)
    {
        if (ParallelDispositions.TryGetBranchScope(nodeId, out var regionId, out var branchName))
            return ParallelDispositions.ResetBranch(regionId, branchName);
        _stickyScopes.Remove(_forEachBodyLoops.TryGetValue(nodeId, out var loopId) ? $"forEach:{loopId}" : "run");
        QualityDisposition = null;
        return true;
    }

    /// <summary>
    /// Applies a Parallel join aggregation. Top-level joins merge into the run disposition with
    /// any-NG semantics; nested joins already propagated into their parent branch slot.
    /// </summary>
    public ParallelJoinAggregation? ApplyParallelJoin(string joinNodeId)
        => ApplyParallelJoin(joinNodeId, ParallelMergePolicies.AnyNg, 0);

    /// <summary>
    /// Applies a Parallel join aggregation. Top-level joins merge into the run disposition with
    /// any-NG semantics; nested joins already propagated into their parent branch slot.
    /// Branch states produced by the concurrent scheduler are kept; branches executed by the
    /// sequential fallback are derived from their node reports so the report is still complete.
    /// </summary>
    public ParallelJoinAggregation? ApplyParallelJoin(string joinNodeId, string? policy, int quorum)
    {
        if (ParallelDispositions.TryGetCachedJoin(joinNodeId, out var cached)) return cached with { Duplicate = true };
        var view = ParallelDispositions.RegionForJoin(joinNodeId);
        if (view is null) return null;

        var normalized = ParallelMergePolicies.Normalize(policy);
        var executions = new Dictionary<string, ParallelBranchExecution>(StringComparer.OrdinalIgnoreCase);
        foreach (var branchName in view.BranchNames)
            executions[branchName] = ResolveBranchExecution(view, branchName);

        var dispositions = ParallelDispositions.BranchDispositions(view.RegionId);
        var (aggregate, satisfied) = ParallelDispositionTracker.Evaluate(view, dispositions, quorum, normalized);
        if (aggregate is not null && view.ParentRegionId is not null && view.ParentBranchName is not null)
            ParallelDispositions.ContributeBranchDisposition(view.ParentRegionId, view.ParentBranchName, aggregate);
        if (aggregate is not null && view.ParentRegionId is null)
            QualityDisposition = QualityDisposition is null
                ? aggregate
                : ParallelDispositionTracker.Combine(QualityDisposition, aggregate);

        var aggregation = new ParallelJoinAggregation(view.RegionId, dispositions, aggregate, view.ParentRegionId,
            executions, normalized, satisfied);
        ParallelDispositions.CacheJoin(joinNodeId, aggregation);
        return aggregation;
    }

    /// <summary>
    /// Resolves one branch's final state. Concurrent runs already recorded a terminal state; the
    /// sequential fallback leaves it Pending/Running, so the node reports and the run fault decide.
    /// </summary>
    private ParallelBranchExecution ResolveBranchExecution(ParallelRegionView view, string branchName)
    {
        var recorded = ParallelDispositions.GetBranchExecution(view.RegionId, branchName);
        if (recorded is { IsTerminal: true }) return recorded;
        var executionId = recorded?.ExecutionId ?? $"{view.RegionId}/{branchName}";
        var label = view.BranchLabels.GetValueOrDefault(branchName, branchName);

        var reported = SnapshotReports().Where(report => view.ContainsBranchNode(branchName, report.NodeId)).ToArray();
        var fault = Fault;
        if (fault is not null && view.ContainsBranchNode(branchName, fault.NodeId))
            return new ParallelBranchExecution(view.RegionId, branchName, executionId, label,
                ParallelBranchStatus.Failed, recorded?.ElapsedMs ?? 0, fault.Error);
        if (reported.Length == 0)
            return new ParallelBranchExecution(view.RegionId, branchName, executionId, label, ParallelBranchStatus.Missing);
        var failed = reported.FirstOrDefault(report => !report.Success);
        if (failed is not null)
            return new ParallelBranchExecution(view.RegionId, branchName, executionId, label,
                ParallelBranchStatus.Failed, recorded?.ElapsedMs ?? 0, failed.Error);
        return new ParallelBranchExecution(view.RegionId, branchName, executionId, label,
            ParallelBranchStatus.Completed, reported.Max(report => report.EndOffsetMs) - reported.Min(report => report.StartOffsetMs));
    }

    public DebugRunMode DebugMode { get; private set; } = DebugRunMode.Full;
    public string? TargetNodeId { get; private set; }
    public bool Halted { get; private set; }
    public string? HaltNodeId { get; private set; }
    public string? HaltReason { get; private set; }
    public bool ReportStartReached { get; private set; }

    public void Configure(VisionRunOptions? options)
    {
        options ??= new VisionRunOptions();
        DebugMode = options.Mode;
        TargetNodeId = options.TargetNodeId;
        _breakpoints = new HashSet<string>(options.Breakpoints ?? [], StringComparer.OrdinalIgnoreCase);
        ReportStartReached = DebugMode is not (DebugRunMode.RunFromNode or DebugRunMode.RunNode);
        CaptureNodeImages = options.CaptureNodeImages;
        _progressObserver = options.ProgressObserver;
        _completedNodeCount = 0;
    }

    public StepDebugDecision BeforeNode(string nodeId)
    {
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

    /// <summary>Forces the next observation of <paramref name="nodeId"/> to execute (debug-session run-node).</summary>
    public void ForceExecuteNode(string nodeId)
    {
        lock (_debugGate) _forceExecuteNodeId = nodeId;
    }

    public bool HasExecuted(string nodeId) => _executedNodes.ContainsKey(nodeId);

    public IReadOnlyList<string> ExecutedNodeIds =>
        _executedNodes.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Clears a captured execution error without touching reports/outputs (used by interactive node runs).</summary>
    public void ClearError()
    {
        Interlocked.Exchange(ref _fault, null);
        Volatile.Write(ref _lastFaultedNodeId, null);
    }

    /// <summary>When true, each node's image output is captured for interactive inspection.</summary>
    public bool CaptureNodeImages { get; private set; }

    /// <summary>
    /// Captures every image-typed output of a node. Mask ports use lossless PNG; other images use JPEG.
    /// Live Mats are disposed with the run data, so re-executions replace the previous captures for that node.
    /// Bounded by <see cref="MaxNodeImages"/> and a total encoded-byte budget
    /// (<see cref="MaxNodeImagesTotalBytes"/>) and never allowed to fail the run.
    /// </summary>
    public void CaptureNodeImage(string nodeId, IReadOnlyDictionary<string, VisionValue> outputs)
    {
        if (!CaptureNodeImages) return;
        var captures = new List<RunNodeImage>();
        foreach (var (portName, value) in outputs)
        {
            if (value.Type is not (VisionDataType.Image or VisionDataType.DomainImage) || value.Value is not IVisionImage image || image.NativeImage is not Mat mat) continue;
            try
            {
                var maskPort = portName.Contains("mask", StringComparison.OrdinalIgnoreCase);
                var extension = maskPort ? ".png" : ".jpg";
                if (!Cv2.ImEncode(extension, mat, out var bytes)) continue;
                captures.Add(new RunNodeImage(nodeId, portName, bytes, image.Width, image.Height,
                    maskPort ? "image/png" : "image/jpeg"));
            }
            catch { /* 图像捕获失败不应影响运行 */ }
        }

        // 更新、移除旧输出以及预算记账作为一个整体串行化。若节点重执行时输出端口集合发生变化，
        // 不应让上一次执行留下的端口图像继续冒充本次结果。
        lock (_imageGate)
        {
            foreach (var key in _nodeImages.Keys.Where(key => StringComparer.OrdinalIgnoreCase.Equals(key.NodeId, nodeId)).ToArray())
            {
                if (_nodeImages.TryRemove(key, out var previous)) _nodeImageBytes -= previous.Bytes.Length;
            }

            foreach (var capture in captures)
            {
                if (_nodeImages.Count >= MaxNodeImages) continue;
                var nextBytes = _nodeImageBytes + capture.Bytes.LongLength;
                if (nextBytes > MaxNodeImagesTotalBytes) continue;
                _nodeImages[new NodeImageKey(nodeId, capture.PortName)] = capture;
                _nodeImageBytes = nextBytes;
            }
        }
    }

    public IReadOnlyList<RunNodeImage> SnapshotNodeImages() => _nodeImages.Values
        .OrderBy(image => image.NodeId, StringComparer.OrdinalIgnoreCase)
        .ThenBy(image => image.PortName, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public void ClearCaliperDiagnostic(string nodeId)
    {
        lock (_imageGate)
        {
            if (_caliperDiagnostics.Remove(nodeId, out var previous)) _caliperDiagnosticBytes -= previous.Data.EstimatedBytes;
            if (_caliperEdgeDiagnostics.Remove(nodeId, out var previousEdge)) _caliperDiagnosticBytes -= previousEdge.Data.EstimatedBytes;
        }
    }

    public bool CaptureCaliperDiagnostic(string nodeId, long sequence, CaliperCircleDiagnostic diagnostic)
    {
        if (!CaptureNodeImages) return false;
        lock (_imageGate)
        {
            if (_caliperDiagnostics.Remove(nodeId, out var previous)) _caliperDiagnosticBytes -= previous.Data.EstimatedBytes;
            if (_caliperDiagnosticBytes + diagnostic.EstimatedBytes > MaxCaliperDiagnosticBytes) return false;
            _caliperDiagnostics[nodeId] = new(nodeId, sequence, diagnostic);
            _caliperDiagnosticBytes += diagnostic.EstimatedBytes;
            return true;
        }
    }

    public IReadOnlyList<RunCaliperCircleDiagnostic> SnapshotCaliperDiagnostics()
    {
        lock (_imageGate) return _caliperDiagnostics.Values.ToArray();
    }

    public bool CaptureCaliperEdgeDiagnostic(string nodeId, long sequence, CaliperEdgeDiagnostic diagnostic)
    {
        if (!CaptureNodeImages) return false;
        lock (_imageGate)
        {
            if (_caliperEdgeDiagnostics.Remove(nodeId, out var previous)) _caliperDiagnosticBytes -= previous.Data.EstimatedBytes;
            if (_caliperDiagnosticBytes + diagnostic.EstimatedBytes > MaxCaliperDiagnosticBytes) return false;
            _caliperEdgeDiagnostics[nodeId] = new(nodeId, sequence, diagnostic);
            _caliperDiagnosticBytes += diagnostic.EstimatedBytes;
            return true;
        }
    }

    public IReadOnlyList<RunCaliperEdgeDiagnostic> SnapshotCaliperEdgeDiagnostics()
    {
        lock (_imageGate) return _caliperEdgeDiagnostics.Values.ToArray();
    }

    private readonly record struct NodeImageKey(string NodeId, string PortName);

    private sealed class NodeImageKeyComparer : IEqualityComparer<NodeImageKey>
    {
        public static NodeImageKeyComparer Instance { get; } = new();

        public bool Equals(NodeImageKey left, NodeImageKey right)
            => StringComparer.OrdinalIgnoreCase.Equals(left.NodeId, right.NodeId)
                && StringComparer.OrdinalIgnoreCase.Equals(left.PortName, right.PortName);

        public int GetHashCode(NodeImageKey key)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.NodeId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(key.PortName));
    }

    public void BeginExecutionTimeline()
    {
        Interlocked.Exchange(ref _executionSequence, 0);
        Interlocked.Exchange(ref _completedNodeCount, 0);
        Volatile.Write(ref _timelineOrigin, Stopwatch.GetTimestamp());
    }

    public (long Sequence, double StartOffsetMs) BeginNodeObservation(string? nodeId = null)
    {
        var sequence = Interlocked.Increment(ref _executionSequence);
        if (!string.IsNullOrEmpty(nodeId))
        {
            TryEmitProgress(new NodeRunProgressEvent(
                RunId ?? string.Empty,
                Definition.Id,
                nodeId,
                "running",
                Volatile.Read(ref _completedNodeCount),
                Definition.Nodes.Count));
        }
        return (sequence, CurrentExecutionOffsetMs());
    }

    public double CurrentExecutionOffsetMs()
    {
        var origin = Volatile.Read(ref _timelineOrigin);
        return origin == 0 ? 0 : Stopwatch.GetElapsedTime(origin).TotalMilliseconds;
    }

    public void AddReport(NodeRunReport report)
    {
        if (ParallelDispositions.TryGetBranchScope(report.NodeId, out var regionId, out var branchName))
            report = report with
            {
                Summary = new Dictionary<string, object?>(report.Summary)
                {
                    [NodeSummaryKeys.ParallelRegionId] = regionId,
                    [NodeSummaryKeys.ParallelBranch] = branchName
                }
            };
        _nodeReports.Enqueue(report);
        if (report.Success) _executedNodes[report.NodeId] = true;
        var completed = Interlocked.Increment(ref _completedNodeCount);
        TryEmitProgress(new NodeRunProgressEvent(
            RunId ?? string.Empty,
            Definition.Id,
            report.NodeId,
            report.Success ? "ok" : "error",
            completed,
            Definition.Nodes.Count,
            report.Success,
            report.DurationMs));
    }

    private void TryEmitProgress(NodeRunProgressEvent evt)
    {
        if (_progressObserver is not { } observer) return;
        try { observer(evt); }
        catch { /* 实时进度推送失败不得影响工作流执行 */ }
    }
    public IReadOnlyList<NodeRunReport> SnapshotReports() => _nodeReports.ToArray();

    public void AddOverlays(string nodeId, IReadOnlyList<VisionOverlay>? overlays)
    {
        if (overlays is null) return;
        foreach (var overlay in overlays)
            _overlays.Enqueue(overlay.ForNode(nodeId));
    }

    public IReadOnlyList<VisionOverlay> SnapshotOverlays() => _overlays.ToArray();

    public void TrackOutputs(IReadOnlyDictionary<string, VisionValue> outputs) => TrackOutputs(string.Empty, outputs);

    /// <summary>
    /// 记录节点输出持有的可释放资源。保存节点归属与引用计数，使并行分支被取消/失败时可以
    /// 只释放该分支的资源；仍被其他分支引用的对象保留到运行结束。
    /// </summary>
    public void TrackOutputs(string nodeId, IReadOnlyDictionary<string, VisionValue> outputs)
    {
        lock (_resourceGate)
        {
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                foreach (var resource in outputs.Values.Select(v => v.Value).OfType<IDisposable>())
                    if (_ownedResources.All(x => !ReferenceEquals(x, resource))) _ownedResources.Add(resource);
                return;
            }

            if (!_resourcesByNode.TryGetValue(nodeId, out var owned))
                _resourcesByNode[nodeId] = owned = [];
            foreach (var resource in outputs.Values.Select(v => v.Value).OfType<IDisposable>())
            {
                if (owned.Any(x => ReferenceEquals(x, resource))) continue;
                owned.Add(resource);
                _resourceRefCounts[resource] = _resourceRefCounts.TryGetValue(resource, out var count) ? count + 1 : 1;
                if (_ownedResources.All(x => !ReferenceEquals(x, resource))) _ownedResources.Add(resource);
            }
        }
    }

    /// <summary>释放一个节点持有的资源与输出；返回实际处置的资源数。</summary>
    public int ReleaseNodeResources(string nodeId)
    {
        lock (_resourceGate)
        {
            if (!_resourcesByNode.Remove(nodeId, out var resources)) return 0;
            var released = 0;
            foreach (var resource in resources)
            {
                if (_resourceRefCounts.TryGetValue(resource, out var count) && count > 1)
                {
                    _resourceRefCounts[resource] = count - 1;
                    continue;
                }
                _resourceRefCounts.Remove(resource);
                _ownedResources.RemoveAll(candidate => ReferenceEquals(candidate, resource));
                try { resource.Dispose(); released++; } catch { /* 释放失败不得掩盖原始分支错误 */ }
            }
            OutputsByNode.TryRemove(nodeId, out _);
            return released;
        }
    }

    /// <summary>并行分支被取消/失败时释放该分支已产出的图像等资源；设备/连接仍由运行级租约收尾。</summary>
    public int ReleaseBranchResources(string regionId, string branchName)
    {
        var region = _controlRegions.FirstOrDefault(candidate =>
            candidate.ControlNodeId.Equals(regionId, StringComparison.OrdinalIgnoreCase) &&
            candidate.BranchNodeIds.ContainsKey(branchName));
        if (region is null || !region.BranchNodeIds.TryGetValue(branchName, out var nodeIds)) return 0;
        var released = 0;
        foreach (var nodeId in nodeIds) released += ReleaseNodeResources(nodeId);
        return released;
    }

    public ReplayInputArtifact? BuildReplayInput()
    {
        var reports = SnapshotReports();
        foreach (var report in reports)
        {
            if (!OutputsByNode.TryGetValue(report.NodeId, out var outputs)) continue;
            if (!outputs.TryGetValue("image", out var value) || value.Type != VisionDataType.Image || value.Value is not IVisionImage image) continue;
            if (image.NativeImage is not Mat mat) continue;
            Cv2.ImEncode(".png", mat, out var png);
            return new ReplayInputArtifact(png, report.NodeId, image.Width, image.Height);
        }
        return null;
    }

    public RunImageArtifacts CaptureArtifacts(string runId, string disposition, RunArtifactOptions options)
    {
        var reports = SnapshotReports();
        Mat? preview = null;
        Mat? replay = null;
        string? source = null;
        if (RunArtifactSampling.Include(runId, disposition, options.PreviewSampleEvery))
        {
            foreach (var report in reports.Reverse())
            {
                preview = ImageForNode(report.NodeId);
                if (preview is not null) break;
            }
        }
        if (RunArtifactSampling.Include(runId, disposition, options.ReplaySampleEvery, replay: true))
        {
            foreach (var report in reports)
            {
                replay = ImageForNode(report.NodeId);
                if (replay is not null) { source = report.NodeId; break; }
            }
        }
        return RunImageArtifacts.Capture(preview, replay, source, options.MaxRawBytes);
    }

    private Mat? ImageForNode(string id)
        => OutputsByNode.TryGetValue(id, out var outputs) && outputs.TryGetValue("image", out var value)
            && value.Type == VisionDataType.Image && value.Value is IVisionImage image
                ? image.NativeImage as Mat : null;

    public VisionPreview? BuildPreview()
    {
        var reports = SnapshotReports();
        for (var i = reports.Count - 1; i >= 0; i--)
        {
            var nodeId = reports[i].NodeId;
            if (!OutputsByNode.TryGetValue(nodeId, out var outputs)) continue;
            if (!outputs.TryGetValue("image", out var value) || value.Type != VisionDataType.Image || value.Value is not IVisionImage image) continue;
            if (image.NativeImage is not Mat mat) continue;
            Cv2.ImEncode(".jpg", mat, out var jpeg);
            return new VisionPreview(jpeg, image.Width, image.Height);
        }
        return null;
    }

    public void Dispose()
    {
        lock (_resourceGate)
        {
            for (var i = _ownedResources.Count - 1; i >= 0; i--)
            {
                try { _ownedResources[i].Dispose(); }
                catch { /* best-effort cleanup in MVP */ }
            }
            _ownedResources.Clear();
        }
    }
}

public enum StepDebugDecision
{
    Execute,
    HaltBefore,
    Skip
}
