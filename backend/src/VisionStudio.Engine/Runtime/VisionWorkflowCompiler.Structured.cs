using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VisionStudio.Engine.Runtime;

public sealed partial class VisionWorkflowCompiler
{
    private CompileResult CompileStructured(
        WorkflowDefinition workflow,
        IReadOnlyList<EdgeDefinition> controlEdges,
        CompileContext context)
    {
        var ir = new StructuredWorkflowIrBuilder(workflow, controlEdges).Build();
        var steps = CompileSequence(ir.Root, continuationStepId: null, context);
        // flow.merge 只用于互斥分支汇合：policy=all 永远等不到另一条分支，必须显式披露。
        foreach (var region in ir.Regions.Where(region => region.Kind is "If" or "IfBoolean" or "Switch" or "Try"))
        {
            var merge = workflow.Nodes.FirstOrDefault(node => node.Id.Equals(region.JoinNodeId, StringComparison.OrdinalIgnoreCase));
            if (merge is null || !FlowSemantics.IsMerge(merge.Type) ||
                !merge.GetString("policy", "any").Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
                continue;
            context.AddWarning(new CompileWarning(
                "flow.merge.all-unreachable",
                $"flow.merge '{merge.Id}' policy=all can never be satisfied by exclusive {region.Kind} branches; "
                + "policySatisfied will be false and missingCases lists the branches that did not run. Use flow.join for all-branch parallel collection.",
                merge.Id));
        }
        return new CompileResult(steps, ir.VisualOrder, ir.Regions)
        {
            TryRetryEligibility = context.SnapshotTryRetryEligibility()
        };
    }

    private IReadOnlyList<WorkflowDslStep> CompileSequence(
        StructuredSequenceIr sequence,
        string? continuationStepId,
        CompileContext context,
        string? loopNodeId = null)
    {
        var steps = new List<WorkflowDslStep>();
        var items = sequence.Items;

        for (var i = 0; i < items.Count;)
        {
            if (loopNodeId is null && items[i] is StructuredNodeIr firstNode && IsPipelineEligible(firstNode.Node))
            {
                var segment = new List<NodeDefinition>();
                var j = i;
                while (j < items.Count && items[j] is StructuredNodeIr pipelineNode && IsPipelineEligible(pipelineNode.Node))
                {
                    segment.Add(pipelineNode.Node);
                    j++;
                }

                var next = j < items.Count ? FirstStepId(items[j]) : continuationStepId;
                steps.Add(CreatePipelineStep(segment, next, context));
                i = j;
                continue;
            }

            var item = items[i];
            var nextStepId = i + 1 < items.Count ? FirstStepId(items[i + 1], allowPipeline: loopNodeId is null) : continuationStepId;
            switch (item)
            {
                case StructuredNodeIr merge when FlowSemantics.IsMerge(merge.Node.Type):
                {
                    // 防重放：merge 之后的本序列路径包进 `MergeDuplicateFlags == false` 守卫。
                    // 第二次到达同一 merge 时 duplicateToken=true 并幂等完成，不再执行业务副作用。
                    var guardId = $"{merge.Node.Id}.__merge_guard";
                    steps.Add(CreateVisionStep(merge.Node.Id, guardId, loopNodeId));
                    steps.Add(WorkflowStepDsl.If(
                        guardId,
                        $"data.Halted == false && data.MergeDuplicateFlags[{JsonSerializer.Serialize(merge.Node.Id)}] == false",
                        CompileSequence(
                            new StructuredSequenceIr(items.Skip(i + 1).ToArray()),
                            continuationStepId,
                            context,
                            loopNodeId),
                        nextStepId: continuationStepId));
                    return steps;
                }

                case StructuredNodeIr node:
                    steps.Add(CreateVisionStep(node.Node.Id, nextStepId, loopNodeId));
                    break;

                case StructuredIfIr conditional:
                    steps.AddRange(CompileIf(conditional, nextStepId, context, loopNodeId));
                    break;

                case StructuredSwitchIr branch:
                    steps.AddRange(CompileSwitch(branch, nextStepId, context, loopNodeId));
                    break;

                case StructuredTryIr attempt:
                {
                    var eligibility = ValidateTryBody(attempt, context.Edges);
                    context.RegisterTryRetryEligibility(attempt.Node.Id, eligibility);
                    if (attempt.Node.GetInt("maxRetries", 0) > 0 && !eligibility.Retryable)
                        context.AddWarning(new CompileWarning(
                            "flow.try.non-retryable",
                            $"flow.try '{attempt.Node.Id}' requests retries but its body is not retryable ({eligibility.Reason}); it will run once and report retryable=false. "
                            + "Automatic retry requires a deterministic built-in Pipeline node with an explicit empty Actions declaration.",
                            attempt.Node.Id));
                    steps.AddRange(CompileTry(attempt, nextStepId, context, loopNodeId));
                    break;
                }

                case StructuredForEachIr loop:
                    steps.AddRange(CompileForEach(loop, nextStepId, context, loopNodeId));
                    break;

                case StructuredLoopIr loop:
                    steps.AddRange(CompileLoop(loop, nextStepId, context, loopNodeId));
                    break;

                case StructuredBreakIr breakItem:
                    steps.AddRange(CompileBreak(breakItem, nextStepId, context, loopNodeId));
                    break;

                case StructuredParallelIr parallel:
                    steps.AddRange(CompileParallel(parallel, nextStepId, context, loopNodeId));
                    break;

                default:
                    throw new InvalidOperationException($"Unsupported structured IR item '{item.GetType().Name}'.");
            }
            i++;
        }

        return steps;
    }

    private IReadOnlyList<WorkflowDslStep> CompileIf(
        StructuredIfIr conditional,
        string? continuationStepId,
        CompileContext context,
        string? loopNodeId = null)
    {
        var node = conditional.Node;
        var truePrimitiveId = $"{node.Id}.__if_true";
        var falsePrimitiveId = $"{node.Id}.__if_false";
        var conditionExpression = $"data.BranchConditions[{JsonSerializer.Serialize(node.Id)}]";

        var marker = CreateVisionStep(node.Id, truePrimitiveId, loopNodeId);
        var truePrimitive = WorkflowStepDsl.If(
            truePrimitiveId,
            $"data.Halted == false && {conditionExpression}",
            CompileSequence(conditional.TrueBranch, continuationStepId: null, context, loopNodeId),
            nextStepId: falsePrimitiveId);
        var falsePrimitive = WorkflowStepDsl.If(
            falsePrimitiveId,
            $"data.Halted == false && {conditionExpression} == false",
            CompileSequence(conditional.FalseBranch, continuationStepId: null, context, loopNodeId),
            nextStepId: continuationStepId);

        return [marker, truePrimitive, falsePrimitive];
    }

    private IReadOnlyList<WorkflowDslStep> CompileSwitch(
        StructuredSwitchIr branch,
        string? continuationStepId,
        CompileContext context,
        string? loopNodeId = null)
    {
        var steps = new List<WorkflowDslStep>();
        var firstPrimitiveId = branch.Branches.Count == 0 ? continuationStepId : $"{branch.Node.Id}.__switch_{branch.Branches[0].Port}";
        steps.Add(CreateVisionStep(branch.Node.Id, firstPrimitiveId, loopNodeId));
        for (var index = 0; index < branch.Branches.Count; index++)
        {
            var item = branch.Branches[index];
            var primitiveId = $"{branch.Node.Id}.__switch_{item.Port}";
            var condition = $"data.Halted == false && data.SwitchSelections[{JsonSerializer.Serialize(branch.Node.Id)}] == {JsonSerializer.Serialize(item.Port)}";
            var next = index == branch.Branches.Count - 1
                ? continuationStepId
                : $"{branch.Node.Id}.__switch_{branch.Branches[index + 1].Port}";
            steps.Add(WorkflowStepDsl.If(
                primitiveId,
                condition,
                CompileSequence(item.Sequence, continuationStepId: null, context, loopNodeId),
                nextStepId: next));
        }
        return steps;
    }

    private IReadOnlyList<WorkflowDslStep> CompileTry(
        StructuredTryIr attempt,
        string? continuationStepId,
        CompileContext context,
        string? loopNodeId = null)
    {
        var successId = $"{attempt.Node.Id}.__try_success";
        var errorId = $"{attempt.Node.Id}.__try_error";
        var successCondition = $"data.TrySucceeded[{JsonSerializer.Serialize(attempt.Node.Id)}]";
        var marker = CreateVisionStep(attempt.Node.Id, successId, loopNodeId);
        var success = WorkflowStepDsl.If(
            successId,
            successCondition,
            CompileSequence(attempt.Success, continuationStepId: null, context, loopNodeId),
            nextStepId: errorId);
        var error = WorkflowStepDsl.If(
            errorId,
            $"{successCondition} == false",
            CompileSequence(attempt.Error, continuationStepId: null, context, loopNodeId),
            nextStepId: continuationStepId);
        return [marker, success, error];
    }

    private IReadOnlyList<WorkflowDslStep> CompileForEach(
        StructuredForEachIr loop,
        string? continuationStepId,
        CompileContext context,
        string? enclosingLoopNodeId)
    {
        var primitiveId = $"{loop.Node.Id}.__foreach";
        var marker = CreateVisionStep(loop.Node.Id, primitiveId, enclosingLoopNodeId);
        var completion = WorkflowStepDsl.ForEachCompletionStep(_forEachCompletionStepType, loop.Node.Id, continuationStepId);
        var foreachPrimitive = WorkflowStepDsl.Foreach(
            primitiveId,
            $"data.ForEachCollections[{JsonSerializer.Serialize(loop.Node.Id)}]",
            CompileSequence(loop.Body, continuationStepId: null, context, loop.Node.Id),
            nextStepId: completion.Id);
        return [marker, foreachPrimitive, completion];
    }

    /// <summary>
    /// 通用循环编译：marker（循环节点自身执行一次，初始化循环状态）→ While 原语
    /// （Do = [begin, 循环体..., end]）。条件表达式只用到 &amp;&amp; / == 与字典索引器，
    /// 与既有 BranchConditions 表达式同一形态，不依赖求值器对比较运算符或方法调用的支持。
    /// </summary>
    private IReadOnlyList<WorkflowDslStep> CompileLoop(
        StructuredLoopIr loop,
        string? continuationStepId,
        CompileContext context,
        string? enclosingLoopNodeId)
    {
        var loopId = loop.Node.Id;
        if (loop.Kind.Equals("while", StringComparison.OrdinalIgnoreCase) &&
            loop.ConditionSource is { } conditionSource &&
            !loop.Body.NodeIds.Contains(conditionSource.NodeId, StringComparer.OrdinalIgnoreCase))
            context.AddWarning(new CompileWarning(
                "flow.while.condition-outside-body",
                $"flow.while '{loopId}' samples condition '{conditionSource.NodeId}.{conditionSource.Port}' outside the loop body; it is constant across iterations and only the iteration budget can end the loop. "
                + "Wire a Boolean produced inside the body (for example flow.result.pass) or enable requireFreshCondition to fail when the source is not refreshed.",
                loopId));
        else if (loop.Kind.Equals("while", StringComparison.OrdinalIgnoreCase) &&
                 loop.ConditionSource is { } branchSource &&
                 IsInsideConditionalBranch(loop.Body, branchSource.NodeId))
            context.AddWarning(new CompileWarning(
                "flow.while.condition-in-branch",
                $"flow.while '{loopId}' samples condition '{branchSource.NodeId}.{branchSource.Port}' inside a conditional branch; "
                + "iterations that skip that branch reuse the previous value. Enable requireFreshCondition to fail instead, "
                + "and inspect lastConditionSampleIteration/conditionSamplesJson to find the last executed sample.",
                loopId));

        var whileId = $"{loopId}.__while";
        var beginId = $"{loopId}.__loop_begin";
        var endId = $"{loopId}.__loop_end";

        var marker = CreateVisionStep(loopId, whileId, enclosingLoopNodeId);
        // 循环体统一以 end 步收尾：break 守卫即使被跳过也要走到 end，
        // 才能刷新条件并读到中断标志，从而在下一轮条件求值时退出。
        var bodySteps = CompileSequence(loop.Body, continuationStepId: endId, context, loopId).ToList();
        // begin 必须显式指向循环体第一步：Workflow Core 的容器从 Do 的第一个步骤开始，
        // 之后只沿 NextStepId 前进，缺少链路的步骤会被直接跳过（body 永不执行）。
        var firstBodyStepId = bodySteps.Count > 0 ? bodySteps[0].Id : null;
        bodySteps.Insert(0, CreateLoopStep(beginId, loopId, "begin", loop.Kind, loop.ConditionSource, nextStepId: firstBodyStepId ?? endId));
        bodySteps.Add(CreateLoopStep(endId, loopId, "end", loop.Kind, loop.ConditionSource));

        var whilePrimitive = WorkflowStepDsl.While(
            whileId,
            $"data.LoopConditions[{JsonSerializer.Serialize(loopId)}] && data.LoopBreaks[{JsonSerializer.Serialize(loopId)}] == false",
            bodySteps,
            nextStepId: continuationStepId);
        return [marker, whilePrimitive];
    }

    /// <summary>
    /// break 编译：节点本身先执行（记录原因）→ 置位中断标志 → 用 If 守卫本轮剩余步骤。
    /// 守卫被跳过时直接接 continuation（循环末尾的 end 步），所以仍会刷新条件并正常退出。
    /// </summary>
    private IReadOnlyList<WorkflowDslStep> CompileBreak(
        StructuredBreakIr breakItem,
        string? continuationStepId,
        CompileContext context,
        string? loopNodeId)
    {
        if (loopNodeId is null)
            throw new InvalidOperationException($"flow.break '{breakItem.Node.Id}' must be compiled inside a flow.while or flow.repeat body.");
        var setBreakId = $"{breakItem.Node.Id}.__break";
        var marker = CreateVisionStep(breakItem.Node.Id, setBreakId, loopNodeId);
        var guardId = $"{breakItem.Node.Id}.__break_guard";
        var setBreak = CreateLoopStep(setBreakId, loopNodeId, "break", "while",
            source: new LoopConditionSource(breakItem.Node.Id, "reasonCode"), nextStepId: guardId);
        var guard = WorkflowStepDsl.If(
            guardId,
            $"data.LoopBreaks[{JsonSerializer.Serialize(loopNodeId)}] == false",
            CompileSequence(breakItem.Remaining, continuationStepId, context, loopNodeId),
            nextStepId: continuationStepId);
        return [marker, setBreak, guard];
    }

    private WorkflowDslStep CreateLoopStep(string stepId, string loopNodeId, string action, string kind, LoopConditionSource? source, string? nextStepId = null)
        => WorkflowStepDsl.LoopControlStep(_loopStepType, stepId, loopNodeId, action, kind, source, nextStepId);

    /// <summary>
    /// Try body 的结构约束仍然编译期失败；但“是否可重试”改为可观察契约：
    /// 非确定性/带动作节点允许执行一次并通过 retryable=false 报告，不再把无重试需求的 try 一并拒绝。
    /// </summary>
    private TryRetryEligibility ValidateTryBody(StructuredTryIr attempt, IReadOnlyList<EdgeDefinition> edges)
    {
        if (attempt.Body.Items.Any(item => item is not StructuredNodeIr))
            throw new InvalidOperationException($"Try '{attempt.Node.Id}' body must be a linear sequence of pure compute nodes; nested control regions are not supported.");
        // Try body 由运行时手工遍历执行（不经 CompileSequence），因此拿不到循环上下文，
        // 也不会生成 flow.break 的置位步。这两个节点放在 body 里只会静默失效，必须在编译期拒绝，
        // 而不是等到现场运行才表现为"break 不生效"或"loopEnd 报不在循环内"。
        foreach (var bodyNode in attempt.Body.Items.Cast<StructuredNodeIr>().Select(x => x.Node))
        {
            if (FlowSemantics.IsLoopEnd(bodyNode.Type) || FlowSemantics.IsBreak(bodyNode.Type))
                throw new InvalidOperationException(
                    $"Try '{attempt.Node.Id}' body node '{bodyNode.Id}' ({bodyNode.Type}) is not allowed: " +
                    "flow.loopEnd and flow.break bind to the enclosing loop at compile time and are executed outside the try body's " +
                    "runtime sequence. Place them in the surrounding loop body instead.");
        }
        var bodyIds = attempt.Body.NodeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var validConsumers = bodyIds.Concat(attempt.Success.NodeIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var invalidEdge = edges.FirstOrDefault(edge => !WorkflowGraph.IsControlEdge(edge) &&
            bodyIds.Contains(edge.SourceNodeId) && !validConsumers.Contains(edge.TargetNodeId));
        if (invalidEdge is not null)
            throw new InvalidOperationException($"Try '{attempt.Node.Id}' body output '{invalidEdge.SourceNodeId}.{invalidEdge.SourcePort}' cannot flow to '{invalidEdge.TargetNodeId}.{invalidEdge.TargetPort}'; body values may only be consumed inside the body or success route, never error/outside routes.");
        foreach (var bodyNode in attempt.Body.Items.Cast<StructuredNodeIr>().Select(x => x.Node))
        {
            var catalog = registry.Require(bodyNode.Type).Catalog;
            if (!string.Equals(catalog.PluginId, "builtin", StringComparison.OrdinalIgnoreCase) ||
                VisionExecutionPolicy.Resolve(catalog) != VisionExecutionMode.Pipeline ||
                catalog.Capabilities?.Deterministic == false || catalog.Actions is not { Count: 0 })
                return new TryRetryEligibility(false, $"body-not-eligible:{bodyNode.Id}({bodyNode.Type})");
        }
        return TryRetryEligibility.Pipeline;
    }

    /// <summary>
    /// True when the node lives in a branch that may be skipped (If/Switch/Try route, after-break remainder)
    /// at any nesting depth. Direct body nodes and always-executed nested sequences are not conditional.
    /// </summary>
    private static bool IsInsideConditionalBranch(StructuredSequenceIr sequence, string nodeId)
    {
        foreach (var item in sequence.Items)
        {
            switch (item)
            {
                case StructuredIfIr conditional:
                    if (conditional.TrueBranch.NodeIds.Contains(nodeId, StringComparer.OrdinalIgnoreCase) ||
                        conditional.FalseBranch.NodeIds.Contains(nodeId, StringComparer.OrdinalIgnoreCase))
                        return true;
                    break;
                case StructuredSwitchIr branch:
                    if (branch.Branches.Any(candidate => candidate.Sequence.NodeIds.Contains(nodeId, StringComparer.OrdinalIgnoreCase)))
                        return true;
                    break;
                case StructuredTryIr attempt:
                    if (attempt.Success.NodeIds.Contains(nodeId, StringComparer.OrdinalIgnoreCase) ||
                        attempt.Error.NodeIds.Contains(nodeId, StringComparer.OrdinalIgnoreCase))
                        return true;
                    if (IsInsideConditionalBranch(attempt.Body, nodeId)) return true;
                    break;
                case StructuredBreakIr breakItem:
                    if (breakItem.Remaining.NodeIds.Contains(nodeId, StringComparer.OrdinalIgnoreCase))
                        return true;
                    break;
                case StructuredForEachIr forEach:
                    if (IsInsideConditionalBranch(forEach.Body, nodeId)) return true;
                    break;
                case StructuredLoopIr nested:
                    if (IsInsideConditionalBranch(nested.Body, nodeId)) return true;
                    break;
                case StructuredParallelIr parallel:
                    if (IsInsideConditionalBranch(parallel.Branch1, nodeId) ||
                        IsInsideConditionalBranch(parallel.Branch2, nodeId))
                        return true;
                    break;
            }
        }
        return false;
    }

    private IReadOnlyList<WorkflowDslStep> CompileParallel(
        StructuredParallelIr parallel,
        string? continuationStepId,
        CompileContext context,
        string? loopNodeId = null)
    {
        var label = parallel.Implicit ? "Implicit parallel fanout" : "Parallel node";
        ValidateParallelCapabilities(parallel.Branch1, parallel.Node.Id, "branch1");
        ValidateParallelCapabilities(parallel.Branch2, parallel.Node.Id, "branch2");

        var sequenceId = $"{parallel.Node.Id}.__parallel";
        // V0.64: 非循环体（loopNodeId is null）内，两条分支若全部由可融合节点组成，则合并为一个流水线段，
        // 由 VisionPipelineExecutor 按分支分组并发执行（此前用 Sequence 顺序执行两条分支，时间线上永远不会重叠）。
        // 含非融合节点（flow.result、设备节点等）的分支仍回退为顺序 Sequence；while/repeat 体内的 Parallel 因
        // loopNodeId 非空而不融合，保持串行语义。
        if (loopNodeId is null && TryCollectFusedBranchNodes(parallel.Branch1, out var branch1Nodes, out _) &&
            TryCollectFusedBranchNodes(parallel.Branch2, out var branch2Nodes, out _))
        {
            var fusedNodes = branch1Nodes.Concat(branch2Nodes).ToArray();
            var pipelineNext = parallel.VirtualJoin ? parallel.JoinNodeId : continuationStepId;
            var pipeline = CreatePipelineStep(fusedNodes, pipelineNext, context, stepIdOverride: sequenceId);
            var compiled = parallel.Implicit
                ? new[] { pipeline }
                : [CreateVisionStep(parallel.Node.Id, sequenceId, loopNodeId), pipeline];
            return parallel.VirtualJoin
                ? [.. compiled, CreateImplicitJoinStep(parallel.JoinNodeId, continuationStepId)]
                : compiled;
        }

        // 顺序退化没有分支级取消句柄，branchTimeoutMs 无法生效；与其静默忽略预算，不如在编译期失败。
        if (parallel.Node.GetInt("branchTimeoutMs", 0) > 0)
            throw new InvalidOperationException(
                $"flow.parallel.timeout-requires-concurrency: '{parallel.Node.Id}' sets branchTimeoutMs but its branches must run sequentially (loop body or non-fusible nodes). Remove the timeout or make both branches fusible so the parallel scheduler can enforce it.");
        // 退化不能静默：画布上写的并行与产物（Sequence）不一致，必须让调用方看到原因。
        string sequentialReason;
        if (loopNodeId is not null)
            sequentialReason = "the Parallel node is inside a loop body, where branch fusion is disabled";
        else if (!TryCollectFusedBranchNodes(parallel.Branch1, out _, out var branch1Blocker))
            sequentialReason = $"branch1 contains {branch1Blocker}";
        else if (!TryCollectFusedBranchNodes(parallel.Branch2, out _, out var branch2Blocker))
            sequentialReason = $"branch2 contains {branch2Blocker}";
        else
            sequentialReason = "the branches could not be fused";
        context.AddWarning(new CompileWarning(
            "flow.parallel.sequential",
            $"{label} '{parallel.Node.Id}' runs both branches sequentially: {sequentialReason}. " +
            "Branch outputs and disposition are unchanged; only concurrency (cycle time) is affected.",
            parallel.Node.Id));

        var sequenceNext = parallel.VirtualJoin ? parallel.JoinNodeId : continuationStepId;
        var sequence = WorkflowStepDsl.Sequence(
            sequenceId,
            CompileSequence(parallel.Branch1, continuationStepId: null, context, loopNodeId),
            CompileSequence(parallel.Branch2, continuationStepId: null, context, loopNodeId),
            nextStepId: sequenceNext);

        var fallback = parallel.Implicit
            ? new[] { sequence }
            : [CreateVisionStep(parallel.Node.Id, sequenceId, loopNodeId), sequence];
        return parallel.VirtualJoin
            ? [.. fallback, CreateImplicitJoinStep(parallel.JoinNodeId, continuationStepId)]
            : fallback;
    }

    private WorkflowDslStep CreateImplicitJoinStep(string joinId, string? nextStepId)
        => WorkflowStepDsl.ImplicitJoinStep(_implicitJoinStepType, joinId, nextStepId);

    /// <summary>
    /// 分支可整体融合为一个流水线段的条件：全部为可融合普通节点（无嵌套控制结构）。
    /// blocker 说明第一条不满足条件的项，供“退化顺序执行”的编译提示使用。
    /// </summary>
    private bool TryCollectFusedBranchNodes(StructuredSequenceIr branch, out List<NodeDefinition> nodes, out string? blocker)
    {
        nodes = [];
        blocker = null;
        if (branch.Items.Count == 0)
        {
            blocker = "an empty branch";
            return false;
        }
        foreach (var item in branch.Items)
        {
            if (item is not StructuredNodeIr node)
            {
                blocker = "a nested control structure";
                nodes = [];
                return false;
            }
            if (!IsPipelineEligible(node.Node))
            {
                blocker = $"node '{node.Node.Id}' ({node.Node.Type}), whose execution mode or actions forbid pipeline fusion";
                nodes = [];
                return false;
            }
            nodes.Add(node.Node);
        }
        return true;
    }

    private void ValidateParallelCapabilities(StructuredSequenceIr sequence, string parallelId, string branchName)
    {
        foreach (var node in EnumerateNodes(sequence))
        {
            var catalog = registry.Require(node.Type).Catalog;
            if (catalog.Capabilities?.SupportsParallel == false)
                throw new InvalidOperationException(
                    $"Node '{node.Id}' ({node.Type}) declares SupportsParallel=false and cannot execute inside Parallel '{parallelId}' {branchName}.");
        }
    }

    private static IEnumerable<NodeDefinition> EnumerateNodes(StructuredSequenceIr sequence)
    {
        foreach (var item in sequence.Items)
        {
            switch (item)
            {
                case StructuredNodeIr node:
                    yield return node.Node;
                    break;
                case StructuredIfIr conditional:
                    yield return conditional.Node;
                    foreach (var child in EnumerateNodes(conditional.TrueBranch)) yield return child;
                    foreach (var child in EnumerateNodes(conditional.FalseBranch)) yield return child;
                    break;
                case StructuredSwitchIr branch:
                    yield return branch.Node;
                    foreach (var child in branch.Branches)
                        foreach (var node in EnumerateNodes(child.Sequence)) yield return node;
                    break;
                case StructuredTryIr attempt:
                    yield return attempt.Node;
                    foreach (var child in EnumerateNodes(attempt.Body)) yield return child;
                    foreach (var child in EnumerateNodes(attempt.Success)) yield return child;
                    foreach (var child in EnumerateNodes(attempt.Error)) yield return child;
                    break;
                case StructuredForEachIr loop:
                    yield return loop.Node;
                    foreach (var child in EnumerateNodes(loop.Body)) yield return child;
                    break;
                case StructuredLoopIr loop:
                    yield return loop.Node;
                    foreach (var child in EnumerateNodes(loop.Body)) yield return child;
                    break;
                case StructuredBreakIr breakItem:
                    yield return breakItem.Node;
                    foreach (var child in EnumerateNodes(breakItem.Remaining)) yield return child;
                    break;
                case StructuredParallelIr parallel:
                    if (!parallel.Implicit) yield return parallel.Node;
                    foreach (var child in EnumerateNodes(parallel.Branch1)) yield return child;
                    foreach (var child in EnumerateNodes(parallel.Branch2)) yield return child;
                    break;
            }
        }
    }

    private string FirstStepId(StructuredIrItem item, bool allowPipeline = true) => item switch
    {
        StructuredNodeIr node => allowPipeline && IsPipelineEligible(node.Node) ? PipelineStepId(node.Node.Id) : node.Node.Id,
        StructuredIfIr conditional => conditional.Node.Id,
        StructuredSwitchIr branch => branch.Node.Id,
        StructuredTryIr attempt => attempt.Node.Id,
        StructuredForEachIr loop => loop.Node.Id,
        StructuredLoopIr loop => loop.Node.Id,
        StructuredBreakIr breakItem => breakItem.Node.Id,
        StructuredParallelIr parallel => parallel.Implicit ? $"{parallel.Node.Id}.__parallel" : parallel.Node.Id,
        _ => throw new InvalidOperationException($"Unsupported structured IR item '{item.GetType().Name}'.")
    };
}
