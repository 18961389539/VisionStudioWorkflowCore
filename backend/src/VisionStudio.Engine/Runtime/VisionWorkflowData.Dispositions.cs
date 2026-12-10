using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace VisionStudio.Engine.Runtime;

public sealed partial class VisionWorkflowData
{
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
    private readonly Dictionary<string, string> _scopedDispositions = new(StringComparer.OrdinalIgnoreCase);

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
    public DispositionContribution RecordDisposition(string nodeId, string disposition, bool sticky = false,
        ParallelDispositionKind? kind = null)
    {
        if (ParallelDispositions.TryGetBranchScope(nodeId, out var regionId, out var branchName))
        {
            var previous = ParallelDispositions.GetBranchDisposition(regionId, branchName);
            var branchDisposition = ParallelDispositions.ContributeBranchDisposition(regionId, branchName, disposition, kind);
            return new DispositionContribution(disposition, ScopedToBranch: true, regionId, branchName, branchDisposition,
                ScopeId: $"{regionId}.{branchName}", PreviousDisposition: previous);
        }

        var scopeId = DispositionScopeId(nodeId);
        // sticky 是作用域级策略：第一次写入声明后，本作用域后续写入一律按 any-NG 合并，
        // 直到显式 reset 清空。forEach 体天然跨迭代 any-NG，无需声明。
        if (sticky) _stickyScopes.Add(scopeId);
        _scopedDispositions.TryGetValue(scopeId, out var previousDisposition);
        var aggregate = _forEachBodyNodeIds.Contains(nodeId) || _stickyScopes.Contains(scopeId);
        var next = aggregate && previousDisposition is not null
            ? ParallelDispositionTracker.Combine(previousDisposition, disposition)
            : disposition;
        _scopedDispositions[scopeId] = next;
        // 对外可见的 QualityDisposition 是各作用域结果的任意 NG 汇总；reset 只清当前作用域。
        QualityDisposition = _scopedDispositions.Count == 0
            ? null
            : _scopedDispositions.Values.Aggregate(ParallelDispositionTracker.Combine);
        return new DispositionContribution(disposition, ScopedToBranch: false, ScopeId: scopeId, PreviousDisposition: previousDisposition);
    }

    private string DispositionScopeId(string nodeId)
        => _forEachBodyLoops.TryGetValue(nodeId, out var loopId) ? $"forEach:{loopId}" : "run";

    /// <summary>Clears the disposition of the scope that owns <paramref name="nodeId"/>; used by an explicit reset.</summary>
    public bool ResetDisposition(string nodeId)
    {
        if (ParallelDispositions.TryGetBranchScope(nodeId, out var regionId, out var branchName))
            return ParallelDispositions.ResetBranch(regionId, branchName);
        var scopeId = DispositionScopeId(nodeId);
        _stickyScopes.Remove(scopeId);
        _scopedDispositions.Remove(scopeId);
        QualityDisposition = _scopedDispositions.Count == 0
            ? null
            : _scopedDispositions.Values.Aggregate(ParallelDispositionTracker.Combine);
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
        var kinds = ParallelDispositions.BranchDispositionKinds(view.RegionId);
        var (aggregate, satisfied) = ParallelDispositionTracker.Evaluate(view, dispositions, quorum, normalized, kinds);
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
}
