using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Lightweight in-process executor for contiguous hot-path compute nodes. Workflow Core
/// schedules one pipeline segment while this class executes its member nodes, preserving
/// node-level reports/debug semantics through VisionNodeRuntime. Nodes that belong to
/// different branches of the same parallel region run concurrently (branch order kept).
///
/// Branch contract: each branch owns a linked cancellation source. When one branch fails, its
/// siblings are cancelled before they can start another node, so the Join is a real barrier
/// instead of a wait for work that will never be used. A branch that stops because a sibling
/// failed is reported as cancelled, not failed: the root cause stays attributed to the branch
/// that actually threw.
/// </summary>
public sealed class VisionPipelineExecutor(VisionNodeRuntime nodeRuntime)
{
    public async ValueTask ExecuteAsync(
        VisionWorkflowData data,
        string segmentId,
        CancellationToken cancellationToken)
    {
        if (!data.PipelineSegments.TryGetValue(segmentId, out var nodeIds))
            throw new InvalidOperationException($"Pipeline segment '{segmentId}' was not found in the compiled execution plan.");

        // 分支布局随编译计划预生成（2026-12-01）：旧实现每次进入段——循环体内就是每一轮——
        // 都要重建 Dictionary、拼接 region::branch 字符串键并分配 record/List。计划缺失时
        // （直接构造数据执行的测试/嵌入式路径）回退到按运行时台账推导，行为与旧实现一致。
        var plan = data.PipelineBranchPlans.TryGetValue(segmentId, out var compiledPlan)
            ? compiledPlan
            : PipelineBranchPlanner.FromRuntime(data, nodeIds);
        if (plan is null)
        {
            foreach (var nodeId in nodeIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var outcome = await nodeRuntime.ExecuteAsync(data, nodeId, cancellationToken);
                if (data.Halted || outcome == VisionNodeRuntimeOutcome.HaltedBefore)
                    break;
            }
            return;
        }

        await ExecuteBranchesAsync(data, plan, cancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteBranchesAsync(
        VisionWorkflowData data,
        PipelineBranchPlan plan,
        CancellationToken cancellationToken)
    {
        var regionId = plan.RegionId;
        var branches = plan.Branches;
        var timeoutMs = data.ParallelBranchTimeoutMs(regionId);
        var sources = new CancellationTokenSource?[branches.Count];
        // 分支是否仍在执行（1/0）：区域级 Timer 用它决定超时归属——仍运行的第一个分支记
        // timeout，其余兄弟记 sibling-timeout，与被替换掉的逐分支 Timer 归因保持一致。
        var active = new int[branches.Count];
        Exception? firstFailure = null;
        var regionStarted = Stopwatch.GetTimestamp();
        Timer? regionTimer = null;

        try
        {
            for (var index = 0; index < branches.Count; index++)
            {
                var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                sources[index] = source;
                // 节点运行时要能"立刻"停掉兄弟分支，而不必等到异常冒泡到本执行器。
                data.RegisterBranchCanceller(regionId, branches[index].BranchName, source.Cancel);
            }

            if (timeoutMs > 0)
            {
                // 超时是区域级的：所有分支共享同一个 branchTimeoutMs，一个 Timer 足够。
                // 旧实现给每个分支各建一个 Timer + 闭包，并行区域在循环里每轮都会重复分配。
                regionTimer = new Timer(_ =>
                {
                    try
                    {
                        var attributed = false;
                        for (var index = 0; index < branches.Count; index++)
                        {
                            if (Volatile.Read(ref active[index]) == 0) continue;
                            // 超时原因必须在取消前写入：节点侧要靠它区分"兄弟失败"与"本分支超时"。
                            data.RequestBranchCancellation(regionId, branches[index].BranchName,
                                attributed
                                    ? ParallelCancellationReasons.SiblingTimedOut
                                    : ParallelCancellationReasons.Timeout);
                            attributed = true;
                        }
                        for (var index = 0; index < sources.Length; index++)
                        {
                            try { sources[index]!.Cancel(); }
                            catch (ObjectDisposedException) { /* 分支已结束 */ }
                        }
                    }
                    catch (ObjectDisposedException) { /* 运行已结束，竞态可忽略 */ }
                }, null, timeoutMs, Timeout.Infinite);
            }

            async Task RunBranchAsync(int branchIndex)
            {
                var branch = branches[branchIndex];
                var token = sources[branchIndex]!.Token;
                Volatile.Write(ref active[branchIndex], 1);
                data.MarkBranchRunning(regionId, branch.BranchName);
                var started = Stopwatch.GetTimestamp();
                try
                {
                    var haltedInBranch = false;
                    foreach (var nodeId in branch.NodeIds)
                    {
                        token.ThrowIfCancellationRequested();
                        var outcome = await nodeRuntime.ExecuteAsync(data, nodeId, token).ConfigureAwait(false);
                        if (data.Halted || outcome == VisionNodeRuntimeOutcome.HaltedBefore)
                        {
                            haltedInBranch = true;
                            break;
                        }
                    }
                    if (!haltedInBranch && !data.Halted)
                        data.CompleteBranch(regionId, branch.BranchName, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // 兄弟失败或本分支超时：记录为 cancelled，不抢占根因归因。
                    var reason = ResolveCancellationReason(data, regionId, branch, timeoutMs);
                    data.CancelBranch(regionId, branch.BranchName, Stopwatch.GetElapsedTime(started).TotalMilliseconds, reason);
                    // 已取消的分支不会再被 Join 消费；释放其图像等输出资源，避免等待运行结束才回收。
                    data.ReleaseBranchResources(regionId, branch.BranchName);
                }
                catch (Exception ex)
                {
                    data.FailBranch(regionId, branch.BranchName, Stopwatch.GetElapsedTime(started).TotalMilliseconds, ex.Message);
                    data.ReleaseBranchResources(regionId, branch.BranchName);
                    Interlocked.CompareExchange(ref firstFailure, ex, null);
                    for (var sibling = 0; sibling < branches.Count; sibling++)
                    {
                        if (sibling == branchIndex) continue;
                        data.RequestBranchCancellation(regionId, branches[sibling].BranchName, ParallelCancellationReasons.SiblingFailed);
                        try { sources[sibling]!.Cancel(); }
                        catch (ObjectDisposedException) { /* 兄弟已结束 */ }
                    }
                }
                finally
                {
                    Volatile.Write(ref active[branchIndex], 0);
                    data.UnregisterBranchCanceller(regionId, branch.BranchName);
                }
            }

            var tasks = new Task?[branches.Count];
            var priorityOrder = NodePriority.TryExecutionOrder(data, branches);
            var parallelism = data.Realtime?.MaxParallelism ?? 0;
            var limit = parallelism > 0 && parallelism < branches.Count;
            var order = priorityOrder ?? Enumerable.Range(0, branches.Count).ToArray();
            OperationCanceledException? slotWaitCancelled = null;
            SemaphoreSlim? slots = null;
            if (!limit)
            {
                foreach (var index in order)
                {
                    var branchIndex = index;
                    tasks[branchIndex] = Task.Run(() => RunBranchAsync(branchIndex), CancellationToken.None);
                }
            }
            else
            {
                slots = new SemaphoreSlim(parallelism, parallelism);
                try
                {
                    foreach (var index in order)
                    {
                        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                        var branchIndex = index;
                        tasks[branchIndex] = Task.Run(async () =>
                        {
                            try { await RunBranchAsync(branchIndex).ConfigureAwait(false); }
                            finally { slots.Release(); }
                        }, CancellationToken.None);
                    }
                }
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                {
                    slotWaitCancelled = ex;
                    for (var sibling = 0; sibling < sources.Length; sibling++)
                    {
                        try { sources[sibling]?.Cancel(); }
                        catch (ObjectDisposedException) { /* 分支已结束 */ }
                    }
                }
            }

            try
            {
                var pending = new List<Task>(branches.Count);
                for (var index = 0; index < tasks.Length; index++)
                    if (tasks[index] is { } task) pending.Add(task);
                if (pending.Count > 0)
                    await Task.WhenAll(pending).ConfigureAwait(false);
                if (slotWaitCancelled is not null && firstFailure is null)
                    throw slotWaitCancelled;
            }
            finally
            {
                slots?.Dispose();
            }
        }
        finally
        {
            regionTimer?.Dispose();
            foreach (var source in sources) source?.Dispose();
        }

        // 失败优先：异常链路必须原样上行（NodeTimeoutException / IntentionalWorkflowFailureException
        // 的类型决定运行错误码，不能被包装掉）。
        if (firstFailure is not null) ExceptionDispatchInfo.Capture(firstFailure).Throw();

        ThrowIfBranchTimedOut(data, regionId, timeoutMs, Stopwatch.GetElapsedTime(regionStarted));
    }

    private static string ResolveCancellationReason(VisionWorkflowData data, string regionId, PipelineBranchWork branch, int timeoutMs)
    {
        if (branch.NodeIds.Count > 0 && data.CancellationReasonForNode(branch.NodeIds[0]) is { } recorded) return recorded;
        return timeoutMs > 0 ? ParallelCancellationReasons.Timeout : ParallelCancellationReasons.RunCancelled;
    }

    /// <summary>
    /// 超时是调度层的失败，没有任何节点会抛异常；必须在这里补一条运行级故障，
    /// 否则工作流会把"分支被掐断"当成正常完成继续往下走。
    /// </summary>
    private static void ThrowIfBranchTimedOut(VisionWorkflowData data, string regionId, int timeoutMs, TimeSpan elapsed)
    {
        if (timeoutMs <= 0) return;
        var timedOut = data.ParallelDispositions.BranchExecutions(regionId)
            .Where(branch => branch.Status == ParallelBranchStatus.Cancelled &&
                             branch.CancellationReason == ParallelCancellationReasons.Timeout)
            .Select(branch => branch.Label)
            .ToArray();
        if (timedOut.Length == 0) return;

        // 命名沿用 NodeTimeoutException 的 "node type" 位：报告里直接能看出是哪个分支超时。
        var nodeType = $"{regionId}:branch[{string.Join('/', timedOut)}]";
        var failure = new NodeTimeoutException(nodeType, timeoutMs, elapsed);
        data.RecordFault(regionId, failure);
        ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

/// <summary>一个并行分支在编译计划里的固定成员（分支名 + 节点顺序）。</summary>
public sealed record PipelineBranchWork(string BranchName, IReadOnlyList<string> NodeIds);

/// <summary>一个流水线段内预编译好的并行分支布局；不存在的段表示按顺序执行。</summary>
public sealed record PipelineBranchPlan(string RegionId, IReadOnlyList<PipelineBranchWork> Branches);

/// <summary>
/// 编译期推导流水线段的分支布局（2026-12-01）。判定口径与旧运行期实现逐条一致：
/// 段内所有节点必须属于同一个 Parallel 区域且至少两条分支，否则该段保持顺序执行。
/// </summary>
public static class PipelineBranchPlanner
{
    public static IReadOnlyDictionary<string, PipelineBranchPlan> Build(
        IReadOnlyList<StructuredControlRegion> regions,
        IReadOnlyDictionary<string, IReadOnlyList<string>> segments)
    {
        var plans = new Dictionary<string, PipelineBranchPlan>(StringComparer.OrdinalIgnoreCase);
        if (segments.Count == 0) return plans;

        // 与 ParallelDispositionTracker.FromRegions 同口径：嵌套时内层区域覆盖外层。
        var scopes = new Dictionary<string, (string RegionId, string BranchName)>(StringComparer.OrdinalIgnoreCase);
        foreach (var region in regions
                     .Where(x => x.Kind.Equals("Parallel", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(x => x.Depth))
            foreach (var (branchName, nodeIds) in region.BranchNodeIds)
                foreach (var nodeId in nodeIds)
                    scopes[nodeId] = (region.ControlNodeId, branchName);
        if (scopes.Count == 0) return plans;

        foreach (var (segmentId, nodeIds) in segments)
            if (FromScopes(scopes, nodeIds) is { } plan)
                plans[segmentId] = plan;
        return plans;
    }

    /// <summary>计划未携带布局时，按运行期台账推导（直接构造数据执行的测试/嵌入式路径）。</summary>
    internal static PipelineBranchPlan? FromRuntime(VisionWorkflowData data, IReadOnlyList<string> nodeIds)
    {
        var scopes = new Dictionary<string, (string RegionId, string BranchName)>(StringComparer.OrdinalIgnoreCase);
        foreach (var nodeId in nodeIds)
            if (data.ParallelDispositions.TryGetBranchScope(nodeId, out var regionId, out var branchName))
                scopes[nodeId] = (regionId, branchName);
        return FromScopes(scopes, nodeIds);
    }

    private static PipelineBranchPlan? FromScopes(
        Dictionary<string, (string RegionId, string BranchName)> scopes,
        IReadOnlyList<string> nodeIds)
    {
        string? regionId = null;
        var slots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        var nodeLists = new List<List<string>>();
        foreach (var nodeId in nodeIds)
        {
            if (!scopes.TryGetValue(nodeId, out var scope)) return null;
            // 一个流水线段只承载一个并行区域；跨区域融合会让取消语义无法界定。
            if (regionId is null) regionId = scope.RegionId;
            else if (!regionId.Equals(scope.RegionId, StringComparison.OrdinalIgnoreCase)) return null;

            if (!slots.TryGetValue(scope.BranchName, out var slot))
            {
                slot = nodeLists.Count;
                slots[scope.BranchName] = slot;
                names.Add(scope.BranchName);
                nodeLists.Add([]);
            }
            nodeLists[slot].Add(nodeId);
        }
        if (nodeLists.Count <= 1) return null;

        var branches = new PipelineBranchWork[names.Count];
        for (var index = 0; index < names.Count; index++)
            branches[index] = new PipelineBranchWork(names[index], nodeLists[index]);
        return new PipelineBranchPlan(regionId!, branches);
    }
}
