using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Executes one visual node and owns the node-level semantics shared by both the
/// Workflow Core step and the fused VisionPipelineExecutor: debug gating, reports,
/// output/resource tracking, overlays and control-result side effects.
/// </summary>
public sealed partial class VisionNodeRuntime(VisionNodeDispatcher dispatcher)
{
    public async ValueTask<VisionNodeRuntimeOutcome> ExecuteAsync(
        VisionWorkflowData data,
        string nodeId,
        CancellationToken cancellationToken,
        string? enclosingLoopId = null,
        int? loopIteration = null,
        int? loopTotal = null,
        double? loopElapsedMs = null)
    {
        var node = data.RequireNode(nodeId);

        // 循环体首节点在产生任何副作用前消费本轮 token：重放的迭代在这里就被拒绝，
        // 而不是先执行设备/写文件等副作用再在 loopEnd 报重复。
        if (enclosingLoopId is not null && loopIteration is { } bodyIteration &&
            data.IsLoopBodyEntry(node.Id, enclosingLoopId))
            data.EnterLoopBodyIteration(enclosingLoopId, bodyIteration);

        // continueOnError 的当前项已经失败：跳过本轮剩余节点，等待 Foreach 原语进入下一项。
        if (enclosingLoopId is not null &&
            data.ForEachLoopForNode(node.Id) is { } failedLoop &&
            failedLoop.Equals(enclosingLoopId, StringComparison.OrdinalIgnoreCase) &&
            data.IsForEachIterationFailed(failedLoop))
            return VisionNodeRuntimeOutcome.Skipped;

        var debugDecision = data.BeforeNode(node.Id);
        if (debugDecision == StepDebugDecision.Skip)
            return VisionNodeRuntimeOutcome.Skipped;
        if (debugDecision == StepDebugDecision.HaltBefore)
            return VisionNodeRuntimeOutcome.HaltedBefore;

        var phase = data.CurrentPhase;
        var observation = data.BeginNodeObservation(node.Id);
        var started = Stopwatch.GetTimestamp();
        long memoryBefore = 0;
        var hostTimestamp = DateTimeOffset.UtcNow;
        ExecutionSample Sample() => new(memoryBefore, ExecutionDiagnostics.SampleWorkingSet(), hostTimestamp);
        IReadOnlyDictionary<string, VisionValue> inputs = EmptyNodeInputs;
        CaliperCircleDiagnostic? caliperDiagnostic = null;
        CaliperEdgeDiagnostic? caliperEdgeDiagnostic = null;
        var captureCaliperDiagnostic = data.CaptureNodeImages && node.Type.Equals("measure.caliperCircle", StringComparison.OrdinalIgnoreCase)
            && (data.DebugMode != DebugRunMode.RunNode || node.Id.Equals(data.TargetNodeId, StringComparison.OrdinalIgnoreCase));
        var captureCaliperEdgeDiagnostic = data.CaptureNodeImages && (node.Type.Equals("measure.caliper", StringComparison.OrdinalIgnoreCase)
            || node.Type.Equals("feature.edgeSubpixel", StringComparison.OrdinalIgnoreCase))
            && (data.DebugMode != DebugRunMode.RunNode || node.Id.Equals(data.TargetNodeId, StringComparison.OrdinalIgnoreCase));
        if (captureCaliperDiagnostic || captureCaliperEdgeDiagnostic) data.ClearCaliperDiagnostic(node.Id);
        try
        {
            memoryBefore = ExecutionDiagnostics.SampleWorkingSet();
            hostTimestamp = DateTimeOffset.UtcNow;
            // A02：节点执行前重入所有权环境——真实派发（写设备/机器人指令/相机触发）据此校验租约代次。
            // Shadow Mode（ForbidSideEffects=true）强制剥夺设备写入租约并拦截一切外部设备写节点。
            using var ownership = DeviceCommandOwnership.Enter(data.ForbidSideEffects ? null : data.Ownership);
            if (data.ForbidSideEffects && IsShadowForbiddenNode(node.Type))
                throw new InvalidOperationException(
                    $"Shadow Mode 禁止执行外部设备写入或控制节点 '{node.Id}' ({node.Type})。");
            if (data.ShouldBlockConditionalSideEffect(node))
                throw new InvalidOperationException(
                    $"Debug run would execute conditional branch node '{node.Id}' ({node.Type}) with external side effects. " +
                    "Approve with AllowSideEffects=true, or enable DryRunSideEffects / __dryRun to mock side effects.");
            var dryRun = !data.ForbidSideEffects && data.IsDryRunNode(node) && data.RequiresSideEffectApproval(node);
            inputs = dispatcher.ResolveInputs(data, node);
            var injectedFrameFactory = data.InjectedShadowFrame is { } injectedFrame
                ? (Func<IVisionImage>)(() => injectedFrame.AcquireVisionImage())
                : null;
            NodeExecutorResult result;
            using (captureCaliperDiagnostic ? CaliperCircleDiagnosticCapture.Begin(diagnostic => caliperDiagnostic = diagnostic) : null)
            using (captureCaliperEdgeDiagnostic ? CaliperEdgeDiagnosticCapture.Begin(diagnostic => caliperEdgeDiagnostic = diagnostic) : null)
                result = await dispatcher.ExecuteAsync(node, inputs, data.WorkflowScope, cancellationToken, data.RunId, data.ModelAssets,
                    data.Definition.Id, data.DebugMode != DebugRunMode.Full, enclosingLoopId, loopIteration, loopTotal, loopElapsedMs, dryRun,
                    data.Realtime?.DefaultNodeTimeoutMs ?? 0, injectedFrameFactory: injectedFrameFactory);
            if (FlowSemantics.IsTry(node.Type))
                result = await ExecuteTryBodyAsync(data, node, result, cancellationToken,
                    enclosingLoopId, loopIteration, loopTotal, loopElapsedMs);
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            data.OutputsByNode[node.Id] = result.Outputs;
            data.RecordNodeExecution(node.Id);
            data.TrackOutputs(node.Id, result.Outputs);
            data.AddOverlays(node.Id, result.Overlays);
            if (data.CaptureNodeImages) data.CaptureNodeImage(node.Id, result.Outputs);

            // Prefer the executor's own algorithmBackend (e.g. managed chamfer, opencv fisheye, hybrid).
            // Only fill from BackendFor when the node left it unset. Also stamp domain backend keys when missing.
            var reportSummary = result.Summary;
            if (!reportSummary.ContainsKey(NodeSummaryKeys.AlgorithmBackend) &&
                Algorithms.VisionAlgorithmRuntime.BackendFor(node.Type) is { } algorithmBackend)
            {
                reportSummary = new Dictionary<string, object?>(reportSummary) { [NodeSummaryKeys.AlgorithmBackend] = algorithmBackend };
            }
            reportSummary = Algorithms.VisionAlgorithmRuntime.EnsureDomainBackendLabels(node.Type, reportSummary);
            if (caliperDiagnostic is not null)
                reportSummary = new Dictionary<string, object?>(reportSummary)
                {
                    [NodeSummaryKeys.CaliperDiagnosticsAvailable] = data.CaptureCaliperDiagnostic(node.Id, observation.Sequence, caliperDiagnostic)
                };
            if (caliperEdgeDiagnostic is not null)
                reportSummary = new Dictionary<string, object?>(reportSummary)
                {
                    [NodeSummaryKeys.CaliperEdgeDiagnosticsAvailable] = data.CaptureCaliperEdgeDiagnostic(node.Id, observation.Sequence, caliperEdgeDiagnostic)
                };

            // flow 语义分支（2026-12-01 拆分）：条件/开关/并行/循环起止/结果/合并各自独立，
            // 主流程只保留"执行 → 记账 → 分发语义"三段。每个分支的行为与原内联实现逐行等价。
            var semantics = ApplyFlowSemantics(new FlowSemanticContext(
                data, node, result, reportSummary, elapsedMs,
                enclosingLoopId, loopIteration, loopTotal));
            result = semantics.Result;
            reportSummary = semantics.Summary;

            data.AddReport(new NodeRunReport(
                node.Id,
                node.Type,
                true,
                elapsedMs,
                reportSummary,
                Phase: phase,
                Inputs: SnapshotValues(inputs),
                Outputs: SnapshotValues(result.Outputs),
                ExecutionSequence: observation.Sequence,
                StartOffsetMs: observation.StartOffsetMs,
                EndOffsetMs: observation.StartOffsetMs + elapsedMs), Sample());

            if (data.DebugMode == DebugRunMode.Breakpoints) data.HaltOnNgSummary(node.Id, reportSummary); data.AfterNode(node.Id);
            return VisionNodeRuntimeOutcome.Executed;
        }
        catch (Exception ex)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            // flow.forEach continueOnError：当前项失败只记录并跳过本轮剩余节点，不把整个运行置为失败。
            // 失败项必须带索引/检测标识，后续项由 Foreach 原语继续调度。
            // 取消与主动失败（flow.fail）必须终止整次运行，不能被“继续下一项”吞掉。
            var forEachLoopId = ex is OperationCanceledException or IntentionalWorkflowFailureException
                ? null
                : data.ForEachLoopForNode(node.Id);
            // 循环基础设施（loopEnd / merge / join）的错误是重放或图结构问题，不能被“继续下一项”掩盖。
            if (forEachLoopId is not null &&
                (FlowSemantics.IsLoopEnd(node.Type) || FlowSemantics.IsMerge(node.Type) || FlowSemantics.IsJoin(node.Type)))
                forEachLoopId = null;
            var forEachItem = forEachLoopId is null ? null : data.CurrentForEachItem(forEachLoopId);
            if (forEachLoopId is not null && data.RequireNode(forEachLoopId).GetBool("continueOnError", false))
            {
                var index = forEachItem?.Index ?? -1;
                var sourceIndex = forEachItem?.SourceIndex;
                var continuedError = ForEachFailureText(forEachLoopId, index, sourceIndex, node.Id, ex);
                data.RecordForEachFailure(forEachLoopId, index, sourceIndex, node.Id, ex);
                data.AddReport(new NodeRunReport(
                    node.Id,
                    node.Type,
                    false,
                    elapsedMs,
                    new Dictionary<string, object?>
                    {
                        ["loopId"] = forEachLoopId,
                        ["index"] = index,
                        ["sourceIndex"] = sourceIndex,
                        ["continuedOnError"] = true,
                        ["diagnostics"] = continuedError
                    },
                    continuedError,
                    phase,
                    SnapshotValues(inputs),
                    EmptySnapshotValues,
                    observation.Sequence,
                    observation.StartOffsetMs,
                    observation.StartOffsetMs + elapsedMs), Sample());
                data.AfterNode(node.Id);
                return VisionNodeRuntimeOutcome.Skipped;
            }

            // 并行调度层主动取消（兄弟分支失败/本分支超时）不是程序缺陷：根因已由抛出方记录，
            // 这里再记一次会抢走错误码（超时分支会退化成 node_failure）。
            var schedulerCancellation = ex is OperationCanceledException ? data.CancellationReasonForNode(node.Id) : null;
            // 先停兄弟分支，再对外报故障：否则观察者一收到失败回调，兄弟分支可能已经
            // 抢在取消之前又发出一条设备命令。
            if (schedulerCancellation is null && ex is not OperationCanceledException)
                data.CancelSiblingBranches(node.Id, ParallelCancellationReasons.SiblingFailed);
            // forEach 未开启 continueOnError 时仍快速失败，但错误文本必须带当前索引与检测标识。
            var effectiveException = ex;
            if (forEachLoopId is not null && ex is not NodeTimeoutException and not IntentionalWorkflowFailureException)
                effectiveException = new InvalidOperationException(
                    ForEachFailureText(forEachLoopId, forEachItem?.Index ?? -1, forEachItem?.SourceIndex, node.Id, ex), ex);
            if (schedulerCancellation is null) data.RecordFault(node.Id, effectiveException);
            var failureSummary = FailureSummary(data, effectiveException, cancellationToken);
            if (schedulerCancellation is not null)
                failureSummary = new Dictionary<string, object?>(failureSummary)
                {
                    [NodeSummaryKeys.SchedulerCancelled] = true,
                    [NodeSummaryKeys.CancellationReason] = schedulerCancellation
                };
            // R10/F08：保留原始异常供统一结束阶段向观察者报告——本异常会被 WorkflowCore 捕获
            // 并转为结果返回，运行器的 catch 边界不会经过，不能只依赖那里记录异常链。
            data.AddReport(new NodeRunReport(
                node.Id,
                node.Type,
                false,
                elapsedMs,
                failureSummary,
                schedulerCancellation is null ? effectiveException.Message : $"cancelled by {schedulerCancellation}",
                phase,
                SnapshotValues(inputs),
                EmptySnapshotValues,
                observation.Sequence,
                observation.StartOffsetMs,
                observation.StartOffsetMs + elapsedMs), Sample());
            if (ReferenceEquals(effectiveException, ex)) throw;
            throw effectiveException;
        }
    }

    private static bool IsShadowForbiddenNode(string? nodeType)
    {
        var type = (nodeType ?? string.Empty).Trim().ToLowerInvariant();
        if (type.StartsWith("device.", StringComparison.Ordinal)) return true;
        if (type.StartsWith("plc.", StringComparison.Ordinal)) return true;
        if (type.StartsWith("robot.", StringComparison.Ordinal)) return true;
        return type is "camera.trigger" or "camera.setexposure" or "camera.setgain" or "io.write";
    }

    private static string ForEachFailureText(string loopId, int index, int? sourceIndex, string nodeId, Exception exception)
        => $"[flow.forEach {loopId} index={index} sourceIndex={(sourceIndex?.ToString() ?? "unknown")} node={nodeId}] {exception.Message}";

    /// <summary>
    /// 执行 flow.try 的 body。
    ///
    /// 循环上下文必须由调用方透传（2026-12-01）：body 节点不经编译期绑定，而是这里手工遍历执行，
    /// 若丢掉 <paramref name="enclosingLoopId"/> / <paramref name="loopIteration"/>，body 内的
    /// flow.iteration、flow.loopEnd 等节点会读到 "不在循环内"（iteration=-1、loopBound=false），
    /// 与同一循环体里的其他节点行为不一致。
    ///
    /// 注意：flow.break / flow.loopEnd 已由编译器在 <c>ValidateTryBody</c> 中拒绝——它们依赖
    /// CompileBreak 生成的"置位步"，而 body 不经过该编译路径，放在这里只会静默失效。
    /// </summary>
    private async ValueTask<NodeExecutorResult> ExecuteTryBodyAsync(
        VisionWorkflowData data,
        NodeDefinition node,
        NodeExecutorResult marker,
        CancellationToken cancellationToken,
        string? enclosingLoopId = null,
        int? loopIteration = null,
        int? loopTotal = null,
        double? loopElapsedMs = null)
    {
        var started = Stopwatch.GetTimestamp();
        var failurePolicy = Nodes.ResultFileWriter.Choice(node, "failurePolicy", "route", "route", "rethrow");
        var captureStack = node.GetBool("captureStack", false);
        var body = data.GetTryBodyNodeIds(node.Id);
        if (body.Count == 0) throw new InvalidOperationException($"Try '{node.Id}' body must not be empty.");
        var retryEligibility = data.RetryEligibilityFor(node.Id);
        var requestedRetries = node.GetInt("maxRetries", 0);
        // 非确定性/带动作 body 只执行一次：资格仍要可观察（retryable=false），但不能重复产生副作用。
        var maxRetries = retryEligibility.Retryable ? requestedRetries : 0;
        var retryDelayMs = node.GetInt("retryDelayMs", 100);
        var maxRetryDelayMs = node.GetInt("maxRetryDelayMs", 60000);
        var backoff = Nodes.ResultFileWriter.Choice(node, "backoff", "fixed", "fixed", "exponential");
        var retryOnExceptions = (node.GetString("retryOnExceptions", string.Empty) ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToArray();
        if (requestedRetries is < 0 or > 3 || retryDelayMs is < 0 or > 5000 || maxRetryDelayMs is < 0 or > 60000)
            throw new InvalidOperationException($"Try '{node.Id}' retry settings exceed supported bounds (maxRetries 0-3, retryDelayMs 0-5000, maxRetryDelayMs 0-60000).");
        if (retryOnExceptions.Length > 16 || retryOnExceptions.Any(name => name.Length > 128))
            throw new InvalidOperationException("flow.try retryOnExceptions accepts at most 16 exception names, each up to 128 characters.");

        Exception? lastError = null;
        var attempts = 0;
        var succeeded = false;
        var hadHandledFailures = false;
        var attemptTimings = new List<object>();
        for (var attempt = 1; attempt <= maxRetries + 1; attempt++)
        {
            attempts = attempt;
            var attemptStarted = Stopwatch.GetTimestamp();
            data.BeginTryAttempt(node.Id, attempt, body);
            var attemptedNodeId = node.Id;
            try
            {
                var skippedNodeId = (string?)null;
                foreach (var bodyNodeId in body)
                {
                    attemptedNodeId = bodyNodeId;
                    cancellationToken.ThrowIfCancellationRequested();
                    var outcome = await ExecuteAsync(data, bodyNodeId, cancellationToken,
                        enclosingLoopId, loopIteration, loopTotal, loopElapsedMs).ConfigureAwait(false);
                    if (outcome != VisionNodeRuntimeOutcome.Executed)
                    {
                        skippedNodeId = bodyNodeId;
                        break;
                    }
                    if (data.Halted) break;
                    if (node.GetBool("failOnWarning", false) && data.OutputsByNode.TryGetValue(bodyNodeId, out var bodyOutputs)
                        && bodyOutputs.TryGetValue("warningCount", out var warning) && Convert.ToDouble(warning.Value) > 0)
                        throw new InvalidOperationException($"Try body node '{bodyNodeId}' produced warnings.");
                }
                if (skippedNodeId is not null)
                    throw new InvalidOperationException(
                        $"flow.try.body-skipped: body node '{skippedNodeId}' did not execute (skipped or halted); a Try body only succeeds when every node executed. Partial outputs are discarded.");
                succeeded = !data.Halted;
                lastError = null;
                attemptTimings.Add(new
                {
                    attempt,
                    elapsedMs = Math.Round(Stopwatch.GetElapsedTime(attemptStarted).TotalMilliseconds, 3),
                    success = true, failureCode = (string?)null
                });
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                data.ClearTryBodyOutputs(body);
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                hadHandledFailures = true;
                data.ClearHandledTryError(attemptedNodeId, ex);
                var failureCode = ex.GetType().Name;
                attemptTimings.Add(new
                {
                    attempt,
                    elapsedMs = Math.Round(Stopwatch.GetElapsedTime(attemptStarted).TotalMilliseconds, 3),
                    success = false, failureCode
                });
                if (ex is OperationCanceledException || attempt > maxRetries) break;
                if (retryOnExceptions.Length > 0 && !retryOnExceptions.Any(name =>
                        failureCode.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                        ex.GetType().FullName?.Equals(name, StringComparison.OrdinalIgnoreCase) == true ||
                        ex.GetType().FullName?.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) == true))
                    break;
                var delayMs = backoff == "exponential"
                    ? Math.Min(maxRetryDelayMs <= 0 ? 60000 : maxRetryDelayMs, retryDelayMs * Math.Pow(2, attempt - 1))
                    : retryDelayMs;
                if (delayMs > 0)
                    await Task.Delay((int)Math.Round(delayMs), cancellationToken).ConfigureAwait(false);
            }
            finally { data.EndTryAttempt(); }
        }

        if (!succeeded) data.ClearTryBodyOutputs(body);
        var errorText = lastError?.Message ?? string.Empty;
        data.SetTryOutcome(node.Id, succeeded, errorText, attempts);
        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var stackTrace = captureStack && lastError is not null ? lastError.ToString() : null;
        if (stackTrace?.Length > 65536) stackTrace = stackTrace[..65536];
        var attemptTimingsJson = JsonSerializer.Serialize(attemptTimings);
        var diagnostics = CoordinateValidation.Diagnostics(node.Type, ("succeeded", succeeded), ("error", errorText),
            ("attempts", attempts), ("retried", attempts > 1), ("elapsedMs", elapsedMs), ("failurePolicy", failurePolicy),
            ("retryable", retryEligibility.Retryable), ("retryableReason", retryEligibility.Reason),
            ("retriesRequested", requestedRetries), ("retriesEffective", maxRetries), ("backoff", backoff),
            ("maxRetryDelayMs", maxRetryDelayMs), ("retryOnExceptions", retryOnExceptions),
            ("attemptTimingsJson", attemptTimingsJson), ("stackTrace", stackTrace));
        if (!succeeded && failurePolicy == "rethrow" && lastError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastError).Throw();
        var outputs = new Dictionary<string, VisionValue>(marker.Outputs)
        {
            ["succeeded"] = VisionValue.Boolean(succeeded),
            ["errorMessage"] = VisionValue.String(errorText),
            ["attempts"] = VisionValue.Integer(attempts), ["retried"] = VisionValue.Boolean(attempts > 1),
            ["retryable"] = VisionValue.Boolean(retryEligibility.Retryable),
            ["retryableReason"] = VisionValue.String(retryEligibility.Reason),
            ["backoff"] = VisionValue.String(backoff),
            ["attemptTimingsJson"] = VisionValue.String(attemptTimingsJson),
            ["elapsedMs"] = VisionValue.Double(elapsedMs), ["diagnostics"] = VisionValue.String(diagnostics)
        };
        return new NodeExecutorResult(outputs, new Dictionary<string, object?>(marker.Summary)
        {
            ["succeeded"] = succeeded,
            ["error"] = errorText,
            ["attempts"] = attempts,
            ["handled"] = hadHandledFailures, ["elapsedMs"] = elapsedMs, ["retried"] = attempts > 1,
            ["retryable"] = retryEligibility.Retryable, ["retryableReason"] = retryEligibility.Reason,
            ["retriesRequested"] = requestedRetries, ["retriesEffective"] = maxRetries,
            ["backoff"] = backoff, ["attemptTimingsJson"] = attemptTimingsJson, ["diagnostics"] = diagnostics
        });
    }

    /// <summary>
    /// 单个节点的 flow 语义上下文。用 readonly record struct：按值传递、零额外分配，
    /// 且 handler 之间用 <c>with</c> 传递"哪一项被改动了"比一长串 ref 参数更清楚。
    /// </summary>
    private readonly record struct FlowSemanticContext(
        VisionWorkflowData Data,
        NodeDefinition Node,
        NodeExecutorResult Result,
        IReadOnlyDictionary<string, object?> Summary,
        double ElapsedMs,
        string? EnclosingLoopId,
        int? LoopIteration,
        int? LoopTotal);

    /// <summary>
    /// 按节点类型分派 flow 语义。每个 handler 自带类型判定，不是自己那一种就原样返回，
    /// 因此调用顺序不影响结果（各类型互斥，见 <see cref="FlowSemantics"/>）。
    /// </summary>
    private static FlowSemanticContext ApplyFlowSemantics(FlowSemanticContext context)
    {
        context = ApplyConditional(context);
        context = ApplySwitch(context);
        context = ApplyParallel(context);
        context = ApplyLoopStart(context);
        context = ApplyLoopEnd(context);
        context = ApplyResult(context);
        context = ApplyJoin(context);
        context = ApplyMerge(context);
        return context;
    }

    private static FlowSemanticContext ApplyConditional(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        if (!FlowSemantics.IsConditional(node.Type) ||
            !context.Result.Outputs.TryGetValue("condition", out var condition) ||
            condition.Type != VisionDataType.Boolean || condition.Value is not bool branchCondition)
            return context;

        data.SetBranchCondition(node.Id, branchCondition, node.Type);
        // 条件来源节点必须可追溯：断线/陈旧值排查不能只看最终分支。
        if (data.IncomingDataEdges(node.Id).FirstOrDefault(edge =>
                edge.TargetPort.Equals("condition", StringComparison.OrdinalIgnoreCase)) is not { } conditionEdge)
            return context;
        return context with
        {
            Summary = new Dictionary<string, object?>(context.Summary) { ["conditionSource"] = conditionEdge.SourceNodeId }
        };
    }

    private static FlowSemanticContext ApplySwitch(FlowSemanticContext context)
    {
        if (!FlowSemantics.IsSwitch(context.Node.Type) ||
            !context.Result.Outputs.TryGetValue("selected", out var selected) ||
            selected.Type != VisionDataType.String || selected.Value is not string selectedBranch)
            return context;

        context.Data.SetSwitchSelection(context.Node.Id, selectedBranch);
        return context;
    }

    private static FlowSemanticContext ApplyParallel(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        if (FlowSemantics.IsParallel(node.Type))
        {
            var (branchLabels, branchTimeoutMs) = ParallelMarkerNode.ReadConfiguration(node);
            data.ConfigureParallelBranches(node.Id, branchLabels, branchTimeoutMs);
            data.MarkParallelBranches(node.Id);
        }
        else if (data.IsParallelRegionEntry(node.Id))
        {
            // 隐式并行没有 flow.parallel 标记节点：扇出节点自己开启新一轮区域运行。
            data.BeginParallelRegion(node.Id);
        }
        return context;
    }

    /// <summary>
    /// 循环入口：循环节点自身作为标记执行一次，在这里初始化跨迭代状态。
    /// while 的预算是参数；repeat 的总次数由执行器解析（端口优先）后随 total 输出回传。
    /// </summary>
    private static FlowSemanticContext ApplyLoopStart(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        var result = context.Result;
        if (FlowSemantics.IsWhile(node.Type))
        {
            data.BeginLoop(node.Id, "while", node.GetInt("maxIterations", 100));
        }
        else if (FlowSemantics.IsRepeat(node.Type))
        {
            if (!result.Outputs.TryGetValue("total", out var totalValue) || totalValue.Value is not long total || total is < 1)
                throw new InvalidOperationException($"flow.repeat '{node.Id}' did not publish a positive iteration total.");
            data.BeginLoop(node.Id, "repeat", (int)total);
        }
        else if (FlowSemantics.IsForEach(node.Type))
        {
            var count = result.Outputs.TryGetValue("detections", out var detections) &&
                        detections.Value is IReadOnlyList<VisionDetection> list ? list.Count : 0;
            data.BeginLoop(node.Id, "forEach", count);
        }
        return context;
    }

    /// <summary>loopEnd 的迭代 token 由运行时登记：同一 loop 代数 + 迭代号只能出现一次。</summary>
    private static FlowSemanticContext ApplyLoopEnd(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        if (!FlowSemantics.IsLoopEnd(node.Type)) return context;

        var enclosingLoopId = context.EnclosingLoopId;
        if (string.IsNullOrWhiteSpace(enclosingLoopId))
            throw new InvalidOperationException($"flow.loopEnd '{node.Id}' must execute inside a loop body.");

        var iteration = context.LoopIteration ?? data.GetLoopCounter(enclosingLoopId);
        var total = context.LoopTotal ?? data.GetLoopTotal(enclosingLoopId);
        var token = data.RegisterLoopEndToken(enclosingLoopId, iteration);
        var loopOutputs = new Dictionary<string, VisionValue>(context.Result.Outputs, StringComparer.OrdinalIgnoreCase)
        {
            ["loopId"] = VisionValue.String(enclosingLoopId),
            ["loopIteration"] = VisionValue.Integer(iteration),
            ["loopTotal"] = VisionValue.Integer(total),
            ["loopElapsedMs"] = VisionValue.Double(Math.Round(data.LoopElapsedMs(enclosingLoopId), 3)),
            ["loopToken"] = VisionValue.String(token)
        };
        data.OutputsByNode[node.Id] = loopOutputs;
        return context with { Result = context.Result with { Outputs = loopOutputs } };
    }

    private static FlowSemanticContext ApplyResult(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        var result = context.Result;
        if (!FlowSemantics.IsResult(node.Type)) return context;

        var resetRequested = result.Outputs.TryGetValue("resetScope", out var resetValue) && resetValue.Value is true;
        if (resetRequested) data.ResetDisposition(node.Id);
        if (!result.Outputs.TryGetValue("disposition", out var disposition) ||
            disposition.Type != VisionDataType.String || disposition.Value is not string qualityDisposition)
            return context;

        // Inside a Parallel branch the disposition is scoped to that branch and merged at the
        // paired Join (any-NG), so branch completion order can never mask an NG with a later OK.
        var sticky = result.Outputs.TryGetValue("sticky", out var stickyValue) && stickyValue.Value is true;
        var pass = result.Outputs.TryGetValue("pass", out var passValue) && passValue.Value is true;
        var review = result.Outputs.TryGetValue("review", out var reviewValue) && reviewValue.Value is true;
        var kind = review ? ParallelDispositionKind.Review
            : pass ? ParallelDispositionKind.Pass
            : ParallelDispositionKind.Fail;
        var contribution = data.RecordDisposition(node.Id, qualityDisposition, sticky, kind);
        var audit = new Dictionary<string, object?>(context.Summary)
        {
            [NodeSummaryKeys.DispositionScope] = contribution.ScopeId ?? "run",
            [NodeSummaryKeys.DispositionSetBy] = node.Id,
            [NodeSummaryKeys.DispositionPrevious] = contribution.PreviousDisposition
        };
        if (contribution.ScopedToBranch) audit[NodeSummaryKeys.BranchDisposition] = contribution.BranchDisposition;
        if (resetRequested) audit[NodeSummaryKeys.DispositionReset] = true;
        return context with { Summary = audit };
    }

    private static FlowSemanticContext ApplyJoin(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        var result = context.Result;
        if (!FlowSemantics.IsJoin(node.Type)) return context;

        var mergePolicy = ResultFileWriter.Choice(node, "mergePolicy", ParallelMergePolicies.AnyNg, ParallelMergePolicies.All);
        var quorum = node.GetInt("quorum", 0);
        if (quorum is < 0 or > 64)
            throw new InvalidOperationException($"flow.join '{node.Id}' quorum must be within 0..64 (0 = all branches).");
        var aggregation = data.ApplyParallelJoin(node.Id, mergePolicy, quorum);
        if (aggregation is null) return context;

        var completed = aggregation.BranchNames(ParallelBranchStatus.Completed);
        var failed = aggregation.BranchNames(ParallelBranchStatus.Failed);
        var cancelled = aggregation.BranchNames(ParallelBranchStatus.Cancelled);
        var missing = aggregation.BranchNames(ParallelBranchStatus.Missing);
        var branchElapsed = aggregation.BranchExecutions.Values.Select(x => x.ElapsedMs).DefaultIfEmpty(0).Max();

        // 分支状态必须能被下游看到（不只是报告）：合并策略与缺失分支会改变流程走向。
        var merged = new Dictionary<string, VisionValue>(result.Outputs, StringComparer.OrdinalIgnoreCase)
        {
            ["branchCount"] = VisionValue.Integer(aggregation.BranchExecutions.Count),
            ["completedBranches"] = VisionValue.StringList(completed),
            ["failedBranches"] = VisionValue.StringList(failed),
            ["cancelledBranches"] = VisionValue.StringList(cancelled),
            ["missingBranches"] = VisionValue.StringList(missing),
            ["completedCount"] = VisionValue.Integer(completed.Count),
            ["failedCount"] = VisionValue.Integer(failed.Count),
            ["cancelledCount"] = VisionValue.Integer(cancelled.Count),
            ["missingCount"] = VisionValue.Integer(missing.Count),
            ["mergePolicy"] = VisionValue.String(aggregation.Policy),
            ["policySatisfied"] = VisionValue.Boolean(aggregation.PolicySatisfied),
            ["duplicateToken"] = VisionValue.Boolean(aggregation.Duplicate),
            ["branchDispositionsJson"] = VisionValue.String(JsonSerializer.Serialize(aggregation.BranchDispositions)),
            ["branchStatesJson"] = VisionValue.String(JsonSerializer.Serialize(
                aggregation.BranchExecutions.Values
                    .OrderBy(x => x.BranchName, StringComparer.OrdinalIgnoreCase)
                    .Select(x => new
                    {
                        branch = x.BranchName, x.Label, x.ExecutionId, status = x.Status.ToString().ToLowerInvariant(),
                        x.ElapsedMs, x.Error, cancellationReason = x.CancellationReason
                    }))),
            ["parallelElapsedMs"] = VisionValue.Double(branchElapsed)
        };
        if (aggregation.Aggregate is { } parallelDisposition)
            merged["parallelDisposition"] = VisionValue.String(parallelDisposition);
        data.OutputsByNode[node.Id] = merged;

        var joinSummary = new Dictionary<string, object?>(context.Summary)
        {
            [NodeSummaryKeys.BranchDispositions] = aggregation.BranchDispositions,
            [NodeSummaryKeys.BranchCompleted] = completed,
            [NodeSummaryKeys.BranchFailed] = failed,
            [NodeSummaryKeys.BranchCancelled] = cancelled,
            [NodeSummaryKeys.BranchMissing] = missing,
            [NodeSummaryKeys.MergePolicy] = aggregation.Policy,
            [NodeSummaryKeys.MergeSatisfied] = aggregation.PolicySatisfied,
            [NodeSummaryKeys.ParallelElapsedMs] = branchElapsed,
            [NodeSummaryKeys.JoinDuplicate] = aggregation.Duplicate
        };
        // 无分支处置时不要写 parallelDisposition：null 键与"没有处置"是两件事。
        if (aggregation.Aggregate is { } aggregate) joinSummary[NodeSummaryKeys.ParallelDisposition] = aggregate;
        return context with { Result = result with { Outputs = merged }, Summary = joinSummary };
    }

    private static FlowSemanticContext ApplyMerge(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        if (!FlowSemantics.IsMerge(node.Type)) return context;

        var enclosingLoopId = context.EnclosingLoopId;
        var mergeScope = enclosingLoopId is null
            ? node.Id
            : $"{node.Id}:{enclosingLoopId}:{data.LoopGeneration(enclosingLoopId)}:{context.LoopIteration}";
        var mergeArrival = data.DescribeMergeArrival(node.Id, mergeScope);
        // 编译期守卫读取这个标志；本次不是结构化到达（旧版线性图）时也必须覆盖，
        // 否则上一轮的 duplicate=true 会误跳过本轮正常路径。
        data.SetMergeDuplicate(node.Id, mergeArrival?.Duplicate ?? false);
        if (mergeArrival is null) return context;

        var mergeOutputs = new Dictionary<string, VisionValue>(context.Result.Outputs, StringComparer.OrdinalIgnoreCase)
        {
            ["arrivedCases"] = VisionValue.StringList(mergeArrival.ArrivedCases),
            ["missingCases"] = VisionValue.StringList(mergeArrival.MissingCases),
            ["mergePolicy"] = VisionValue.String(mergeArrival.Policy),
            ["policySatisfied"] = VisionValue.Boolean(mergeArrival.PolicySatisfied),
            ["duplicateToken"] = VisionValue.Boolean(mergeArrival.Duplicate),
            ["arrivalOrder"] = VisionValue.StringList(mergeArrival.ArrivedCases),
            ["arrivalOrderJson"] = VisionValue.String(JsonSerializer.Serialize(
                mergeArrival.ArrivedCases.Select(caseName => new { caseName, elapsedMs = Math.Round(context.ElapsedMs, 3) }))),
            ["mergeElapsedMs"] = VisionValue.Double(context.ElapsedMs)
        };
        data.OutputsByNode[node.Id] = mergeOutputs;
        var mergeSummary = new Dictionary<string, object?>(context.Summary)
        {
            [NodeSummaryKeys.MergePolicy] = mergeArrival.Policy,
            [NodeSummaryKeys.MergeSatisfied] = mergeArrival.PolicySatisfied,
            ["policySatisfied"] = mergeArrival.PolicySatisfied,
            [NodeSummaryKeys.JoinDuplicate] = mergeArrival.Duplicate,
            ["duplicateToken"] = mergeArrival.Duplicate,
            ["arrivedCases"] = mergeArrival.ArrivedCases,
            ["missingCases"] = mergeArrival.MissingCases,
            ["arrivalOrder"] = mergeArrival.ArrivedCases,
            ["mergeElapsedMs"] = context.ElapsedMs
        };
        return context with { Result = context.Result with { Outputs = mergeOutputs }, Summary = mergeSummary };
    }

    private static IReadOnlyDictionary<string, object?> FailureSummary(VisionWorkflowData data, Exception exception, CancellationToken cancellationToken)
    {
        var summary = new Dictionary<string, object?>();
        // 主动失败必须与运行时异常可区分：监控按 intentional/failureCode 分组，不会把计划内停机当缺陷。
        if (FindIntentionalFailure(exception) is { } intentional)
        {
            summary["intentional"] = true;
            summary["failureCode"] = intentional.Code;
            if (intentional.DetailsJson is { } details) summary["details"] = details;
        }
        // Device write recovery evidence must survive flow.try routing: the workflow can succeed
        // while the failed node report is the only durable proof that a physical write needs review.
        string[] recoveryKeys = ["writeOutcome", "retryAllowed", "reconciliationRequired", "recoveryAction", "commandId"];
        for (var walked = exception; walked is not null; walked = walked.InnerException)
        {
            foreach (var key in recoveryKeys)
            {
                if (!summary.ContainsKey(key) && walked.Data.Contains(key))
                    summary[key] = walked.Data[key];
            }
        }
        if (data.CurrentTryAttempt is { } current)
        {
            summary["handledByTry"] = !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);
            summary["tryNodeId"] = current.NodeId;
            summary["tryAttempt"] = current.Attempt;
        }
        return summary;
    }

    private static IntentionalWorkflowFailureException? FindIntentionalFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is IntentionalWorkflowFailureException intentional) return intentional;
        if (exception is AggregateException aggregate)
            foreach (var inner in aggregate.Flatten().InnerExceptions)
                if (inner is IntentionalWorkflowFailureException intentional) return intentional;
        return null;
    }

    private static readonly IReadOnlyDictionary<string, VisionValue> EmptyNodeInputs =
        new Dictionary<string, VisionValue>(0, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, VisionValueSnapshot> EmptySnapshotValues =
        new Dictionary<string, VisionValueSnapshot>(0, StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, VisionValueSnapshot> SnapshotValues(IReadOnlyDictionary<string, VisionValue> values)
    {
        if (values.Count == 0) return EmptySnapshotValues;
        var snapshots = new Dictionary<string, VisionValueSnapshot>(values.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in values) snapshots[pair.Key] = SnapshotValue(pair.Value);
        return snapshots;
    }

    private static VisionValueSnapshot SnapshotValue(VisionValue value)
    {
        if (value.Value is null) return new VisionValueSnapshot(value.Type.ToString(), "null");
        if (value.Type == VisionDataType.Roi && value.Value is VisionRoi roi)
            return SnapshotRoi(roi);
        if (value.Value is IVisionDomainImage scoped)
            return new VisionValueSnapshot(value.Type.ToString(), $"DomainImage {scoped.Width}x{scoped.Height}", new { scoped.Width, scoped.Height, scoped.Domain });
        if (value.Value is IVisionImage image)
            return new VisionValueSnapshot(value.Type.ToString(), $"Image {image.Width}x{image.Height}", new { image.Width, image.Height });
        if (value.Value is IReadOnlyList<VisionContour> contours)
            return new VisionValueSnapshot(value.Type.ToString(), $"Contours {contours.Count}", new LazyContourSnapshot(contours));
        if (value.Value is IVisionFrameSet frameSet)
            return new VisionValueSnapshot(value.Type.ToString(), $"FrameSet {frameSet.GroupId} · {frameSet.Images.Count} cameras · {frameSet.TriggerSkewUs:0.###} us", new
            {
                frameSet.GroupId,
                frameSet.TimestampBasis,
                frameSet.TriggerSkewUs,
                frameSet.WithinTolerance,
                cameraCount = frameSet.Images.Count,
                cameras = frameSet.Frames.Values.Select(x => new { x.CameraId, x.Sequence, x.DeviceTimestampNs, x.TriggerId }).ToArray()
            });

        object? payload = value.Type switch
        {
            VisionDataType.Double or VisionDataType.Integer or VisionDataType.Boolean or VisionDataType.String or
            VisionDataType.Point2D or VisionDataType.Line2D or VisionDataType.Pose2D or VisionDataType.Rectangle2D or
            VisionDataType.Circle or VisionDataType.Transform2D or VisionDataType.CoordinatePoint2D or
            VisionDataType.CoordinateLine2D or VisionDataType.CoordinateLine3D or VisionDataType.CoordinatePose2D or VisionDataType.CoordinatePose3D or VisionDataType.RobotTarget2D or
            VisionDataType.DeviceTagValue or VisionDataType.Measurement or VisionDataType.DetectionList or
            VisionDataType.Contour or VisionDataType.ContourProperties or VisionDataType.Region or VisionDataType.MetrologyResults or
            VisionDataType.StringList or VisionDataType.Table or VisionDataType.Json => value.Value,
            _ => value.Value.ToString()
        };
        return new VisionValueSnapshot(value.Type.ToString(), value.Value.ToString() ?? value.Type.ToString(), payload);
    }

    /// <summary>
    /// 轮廓快照的延迟视图（2026-12-01）：旧实现每个节点每帧都为每条轮廓执行一次
    /// <c>with { NativeSnapshot = null }</c> 复制；这里只建一个包装对象，逐条复制推迟到
    /// 报告被序列化或读取时（生产 OK 周期的 trace 只保留前 100 条，多数复制因此完全省掉）。
    /// 轮廓列表在节点产出后不再变更，且复制只清空托管快照引用、不解引用原生句柄，
    /// 因此运行资源释放后再枚举同样安全。
    /// </summary>
    private sealed class LazyContourSnapshot(IReadOnlyList<VisionContour> source) : IReadOnlyList<VisionContour>
    {
        private VisionContour[]? _materialized;

        public int Count => source.Count;
        public VisionContour this[int index] => Materialize()[index];

        public IEnumerator<VisionContour> GetEnumerator() => ((IEnumerable<VisionContour>)Materialize()).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private VisionContour[] Materialize()
        {
            var existing = Volatile.Read(ref _materialized);
            if (existing is not null) return existing;
            var copy = new VisionContour[source.Count];
            for (var index = 0; index < copy.Length; index++)
                copy[index] = source[index] with { NativeSnapshot = null };
            return Interlocked.CompareExchange(ref _materialized, copy, null) ?? copy;
        }
    }

    private static VisionValueSnapshot SnapshotRoi(VisionRoi roi)
    {
        const int maxPolygonSamples = 32;
        const int maxFullPolygonPoints = 256;
        const int maxBrushStrokeSamples = 16;
        const int maxBrushPointsPerStroke = 8;
        const int maxFullBrushPoints = 256;
        var type = roi.Type.ToString();
        object? payload;
        string display;
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
            {
                var x = roi.X ?? 0;
                var y = roi.Y ?? 0;
                var width = roi.Width ?? 0;
                var height = roi.Height ?? 0;
                payload = roi;
                display = FormattableString.Invariant($"ROI Rectangle · x={x:0.##}, y={y:0.##}, {width:0.##}×{height:0.##}");
                break;
            }
            case VisionRoiType.Circle:
            {
                var x = roi.X ?? 0;
                var y = roi.Y ?? 0;
                var radius = roi.Radius ?? 0;
                payload = roi;
                display = FormattableString.Invariant($"ROI Circle · center=({x:0.##}, {y:0.##}), r={radius:0.##}");
                break;
            }
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                var bounds = GetRoiBounds(points);
                payload = points.Count <= maxFullPolygonPoints
                    ? roi
                    : new { type, vertexCount = points.Count, bounds, samplePoints = SampleRoiPoints(points, maxPolygonSamples) };
                display = $"ROI Polygon · {points.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} vertices"
                    + (bounds is { } box ? FormattableString.Invariant($" · bounds=({box.MinX:0.##}, {box.MinY:0.##})–({box.MaxX:0.##}, {box.MaxY:0.##})") : string.Empty);
                break;
            }
            case VisionRoiType.Brush:
            {
                var strokes = roi.Strokes ?? [];
                long pointCount = 0;
                foreach (var stroke in strokes) pointCount += stroke?.Points?.Count ?? 0;
                var addStrokeCount = strokes.Count(stroke => stroke?.Mode == VisionRoiStrokeMode.Add);
                var eraseStrokeCount = strokes.Count(stroke => stroke?.Mode == VisionRoiStrokeMode.Erase);
                var bounds = GetRoiBounds(strokes.Where(stroke => stroke is not null).SelectMany(stroke => stroke.Points ?? []));
                var strokeSamples = strokes.Take(maxBrushStrokeSamples).Select(stroke => stroke is null ? null : new
                {
                    mode = stroke.Mode.ToString(),
                    stroke.Width,
                    pointCount = stroke.Points?.Count ?? 0,
                    samplePoints = SampleRoiPoints(stroke.Points ?? [], maxBrushPointsPerStroke)
                }).ToArray();
                payload = pointCount <= maxFullBrushPoints && strokes.Count <= maxBrushStrokeSamples
                    ? roi
                    : new { type, strokeCount = strokes.Count, addStrokeCount, eraseStrokeCount, pointCount, bounds, sampleStrokes = strokeSamples };
                display = $"ROI Brush · {strokes.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} strokes"
                    + FormattableString.Invariant($" ({addStrokeCount:N0} add, {eraseStrokeCount:N0} erase) · {pointCount:N0} points");
                break;
            }
            default:
                payload = new { type };
                display = $"ROI {type}";
                break;
        }
        return new VisionValueSnapshot(VisionDataType.Roi.ToString(), display, payload);
    }

    private readonly record struct RoiBoundsSnapshot(double MinX, double MinY, double MaxX, double MaxY);

    private static RoiBoundsSnapshot? GetRoiBounds(IEnumerable<VisionRoiPoint?> points)
    {
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        foreach (var point in points)
        {
            if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)) continue;
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }
        return double.IsFinite(minX) ? new RoiBoundsSnapshot(minX, minY, maxX, maxY) : null;
    }
}
