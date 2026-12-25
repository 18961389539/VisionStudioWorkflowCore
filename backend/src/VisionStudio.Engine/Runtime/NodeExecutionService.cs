using System.Diagnostics;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Orchestrates single-node execution: debug gating, shadow/side-effect checks, dispatch,
/// flow.try/flow semantics, artifact recording, and failure reporting.
/// </summary>
public sealed class NodeExecutionService(
    VisionNodeDispatcher dispatcher,
    NodeArtifactWriter? artifactWriter = null)
{
    private readonly NodeArtifactWriter _artifactWriter = artifactWriter ?? new NodeArtifactWriter();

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

        NodeReplayService.GuardLoopBodyEntry(data, node.Id, enclosingLoopId, loopIteration);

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
        IReadOnlyDictionary<string, VisionValue> inputs = NodeDiagnosticReporter.EmptyNodeInputs;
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
            var canUseCache = data.IntermediateCache is not null
                && data.DebugMode != DebugRunMode.Full
                && enclosingLoopId is null
                && !data.RequiresSideEffectApproval(node)
                && !FlowSemantics.IsTry(node.Type);
            string? cacheKey = null;
            if (canUseCache)
            {
                cacheKey = NodeExecutionCacheKey.Compute(node, inputs, data.GetUpstreamCacheKeys(node.Id), data.CacheContext);
                data.RecordNodeCacheKey(node.Id, cacheKey);
                if (data.IntermediateCache!.TryGet(node.Id, cacheKey, out var cached) && cached is not null)
                {
                    var cachedSummary = new Dictionary<string, object?>(cached.Report.Summary, StringComparer.OrdinalIgnoreCase)
                    {
                        ["__cached"] = true
                    };
                    var cachedResult = new NodeExecutorResult(cached.Outputs, cachedSummary, cached.Overlays);
                    var cachedReportSummary = _artifactWriter.RecordExecutionArtifacts(
                        data, node, observation, cachedResult, null, null);
                    NodeDiagnosticReporter.RecordSuccessReport(
                        data, node, observation, phase, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                        cachedReportSummary, inputs, cachedResult.Outputs, Sample());
                    if (data.DebugMode == DebugRunMode.Breakpoints)
                    {
                        data.HaltOnNgSummary(node.Id, cachedReportSummary);
                        data.HaltOnConditionalSummary(node, cachedReportSummary);
                    }
                    data.AfterNode(node.Id);
                    return VisionNodeRuntimeOutcome.Executed;
                }
            }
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
            {
                result = await NodeReplayService.ExecuteTryBodyAsync(
                    data,
                    node,
                    result,
                    cancellationToken,
                    (bodyNodeId, ct) => ExecuteAsync(data, bodyNodeId, ct, enclosingLoopId, loopIteration, loopTotal, loopElapsedMs));
            }
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            var reportSummary = _artifactWriter.RecordExecutionArtifacts(
                data, node, observation, result, caliperDiagnostic, caliperEdgeDiagnostic);

            var semantics = NodeReplayService.ApplyFlowSemantics(new NodeReplayService.FlowSemanticContext(
                data, node, result, reportSummary, elapsedMs,
                enclosingLoopId, loopIteration, loopTotal));
            result = semantics.Result;
            reportSummary = semantics.Summary;

            NodeDiagnosticReporter.RecordSuccessReport(
                data, node, observation, phase, elapsedMs, reportSummary, inputs, result.Outputs, Sample());

            if (canUseCache && cacheKey is not null)
            {
                var latestReport = data.SnapshotReports().LastOrDefault(r => string.Equals(r.NodeId, node.Id, StringComparison.OrdinalIgnoreCase));
                if (latestReport is not null)
                {
                    data.IntermediateCache!.Set(node.Id, cacheKey, node.Type, result.Outputs, latestReport, result.Overlays ?? []);
                }
            }

            if (data.DebugMode == DebugRunMode.Breakpoints)
            {
                data.HaltOnNgSummary(node.Id, reportSummary);
                data.HaltOnConditionalSummary(node, reportSummary);
            }
            data.AfterNode(node.Id);
            return VisionNodeRuntimeOutcome.Executed;
        }
        catch (Exception ex)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            var forEachLoopId = ex is OperationCanceledException or IntentionalWorkflowFailureException
                ? null
                : data.ForEachLoopForNode(node.Id);
            if (forEachLoopId is not null &&
                (FlowSemantics.IsLoopEnd(node.Type) || FlowSemantics.IsMerge(node.Type) || FlowSemantics.IsJoin(node.Type)))
                forEachLoopId = null;
            var forEachItem = forEachLoopId is null ? null : data.CurrentForEachItem(forEachLoopId);
            if (forEachLoopId is not null && data.RequireNode(forEachLoopId).GetBool("continueOnError", false))
            {
                var index = forEachItem?.Index ?? -1;
                var sourceIndex = forEachItem?.SourceIndex;
                var continuedError = NodeDiagnosticReporter.ForEachFailureText(forEachLoopId, index, sourceIndex, node.Id, ex);
                data.RecordForEachFailure(forEachLoopId, index, sourceIndex, node.Id, ex);
                NodeDiagnosticReporter.RecordForEachContinuedReport(
                    data, node, observation, phase, elapsedMs, forEachLoopId, index, sourceIndex, continuedError, inputs, Sample());
                data.AfterNode(node.Id);
                return VisionNodeRuntimeOutcome.Skipped;
            }

            var schedulerCancellation = ex is OperationCanceledException ? data.CancellationReasonForNode(node.Id) : null;
            if (schedulerCancellation is null && ex is not OperationCanceledException)
                data.CancelSiblingBranches(node.Id, ParallelCancellationReasons.SiblingFailed);
            var effectiveException = ex;
            if (forEachLoopId is not null && ex is not NodeTimeoutException and not IntentionalWorkflowFailureException)
                effectiveException = new InvalidOperationException(
                    NodeDiagnosticReporter.ForEachFailureText(forEachLoopId, forEachItem?.Index ?? -1, forEachItem?.SourceIndex, node.Id, ex), ex);
            if (schedulerCancellation is null) data.RecordFault(node.Id, effectiveException);
            var failureSummary = NodeDiagnosticReporter.FailureSummary(data, effectiveException, cancellationToken);
            if (schedulerCancellation is not null)
                failureSummary = new Dictionary<string, object?>(failureSummary)
                {
                    [NodeSummaryKeys.SchedulerCancelled] = true,
                    [NodeSummaryKeys.CancellationReason] = schedulerCancellation
                };
            NodeDiagnosticReporter.RecordFailureReport(
                data,
                node,
                observation,
                phase,
                elapsedMs,
                failureSummary,
                schedulerCancellation is null ? effectiveException.Message : $"cancelled by {schedulerCancellation}",
                inputs,
                Sample());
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
}
