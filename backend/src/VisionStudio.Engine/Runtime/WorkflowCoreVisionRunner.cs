using System.Diagnostics;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowDefinition = VisionStudio.Abstractions.WorkflowDefinition;

namespace VisionStudio.Engine.Runtime;

public sealed class WorkflowCoreVisionRunner(
    WorkflowPlanCache plans,
    ISyncWorkflowRunner syncRunner,
    IVisionRunExceptionObserver? exceptionObserver = null,
    IModelAssetSource? modelAssets = null) : IVisionWorkflowRunner
{

    /// <summary>
    /// The run watchdog and the node ceiling share one absolute maximum. A node budget above the
    /// old 10-minute clamp could never produce <c>node_timeout</c>: the run watchdog always fired first.
    /// </summary>
    internal static int ResolveRunTimeoutMs(int? requestedMs) =>
        Math.Clamp(requestedMs ?? 10000, 100, NodeTimeoutPolicy.AbsoluteMaxTimeoutMs);

    public async Task<WorkflowRunResult> RunAsync(
        WorkflowDefinition workflow,
        VisionRunOptions? options = null,
        string? runId = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveRunId = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N") : runId;
        var startedAt = DateTimeOffset.UtcNow;
        var memoryBefore = ExecutionDiagnostics.SampleWorkingSet();
        WorkflowRunResult Stamp(WorkflowRunResult result) => ExecutionDiagnostics.StampRun(result, options?.Trace, memoryBefore);
        var total = Stopwatch.StartNew();
        var data = new VisionWorkflowData { Definition = workflow, RunId = effectiveRunId };
        data.Configure(options);
        // A02：捕获入口租约环境的所有权令牌——节点真实派发前在节点运行时重入。
        data.Ownership = DeviceCommandOwnership.Current;
        // 模型资产源：显式选项优先（测试/离线回放可注入），否则用宿主注册的实现。
        data.ModelAssets = options?.ModelAssets ?? modelAssets;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timeoutMs = ResolveRunTimeoutMs(options?.TimeoutMs);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
            ValidateDebugOptions(workflow, options);
            using var planLease = await plans.AcquireAsync(workflow, timeout.Token);
            var compiled = planLease.Plan;
            // PerNode plugin instances are scoped to the plan identity: same workflow content reuses its cached
            // instances, a different workflow (or edited content) never does.
            data.WorkflowScope = planLease.Key;
            data.PipelineSegments = compiled.PipelineSegments;
            data.PipelineBranchPlans = compiled.PipelineBranchPlans;
            data.ConfigureParallelDispositions(compiled.ControlRegions);
            data.ConfigureTryRetryEligibility(compiled.TryRetryEligibility);
            data.ConfigureSideEffectGuard(plans.RequiresSideEffectApproval, compiled.ControlRegions);
            EnsureDebugSideEffectsAllowed(workflow, compiled.OrderedNodeIds, compiled.ControlRegions, options, plans);

            data.BeginExecutionTimeline();
            var instance = await syncRunner.RunWorkflowSync(
                compiled.WorkflowCoreId,
                compiled.Version,
                data,
                reference: effectiveRunId,
                token: timeout.Token,
                persistSate: false);

            var deferEncoding = options?.Artifacts?.DeferEncoding == true;
            var preview = deferEncoding ? null : data.BuildPreview();
            var captureReplay = !deferEncoding && options?.CaptureReplayInput != false;
            var replayInput = captureReplay ? data.BuildReplayInput() : null;
            var replayFrameSet = captureReplay ? data.BuildReplayFrameSet() : null;
            var capturedShadowFrame = options?.CaptureShadowFrame == true ? data.CaptureFirstImageFrame() : null;
            var inputFrameHash = options?.InjectedShadowFrame?.ContentHash ?? capturedShadowFrame?.ContentHash;
            var overlays = data.SnapshotOverlays();

            var reachedTarget = options?.Mode switch
            {
                DebugRunMode.RunNode => data.HaltNodeId?.Equals(options.TargetNodeId, StringComparison.OrdinalIgnoreCase) == true,
                DebugRunMode.RunFromNode => data.ReportStartReached,
                _ => true
            };

            var fault = data.Fault;
            var workflowComplete = instance.Status == WorkflowStatus.Complete && fault is null;
            var success = workflowComplete && reachedTarget;
            // R10/F08（2026-10-12 复核）：普通节点故障被 WorkflowCore 捕获后经**结果返回路径**——
            // 在此向观察者报告原始异常（含 InnerException/堆栈）并关联准确的故障节点标识。
            // 两条路径互斥（节点异常不会再冒泡到外层 catch），每次运行至多报告一次（首个故障）。
            if (fault is not null)
                exceptionObserver?.OnRunException(
                    new VisionRunExceptionContext(effectiveRunId, fault.NodeId, workflow.Id, workflow.Name), fault.Exception);
            var error = fault?.Error;
            if (error is null && !reachedTarget)
                error = $"Debug target '{options?.TargetNodeId}' was not reached on the executed control-flow path.";
            if (error is null && !workflowComplete)
                error = $"Workflow Core status: {instance.Status}";
            // 节点把取消结果交回调度层（如 flow.delay cancelled=true）时，Workflow Core 可能以
            // “未完成但无异常”收尾；调用方主动取消仍必须是 Cancelled，而不是未知状态。
            if (!workflowComplete && cancellationToken.IsCancellationRequested)
                error = "Run was cancelled before completion.";
            // The internal watchdog cancels the run token, so node faults surface as cancellation messages.
            // Attribute the cause so the text agrees with the timeout error code below.
            if (error is not null && timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                error = $"Workflow Core execution timed out after {timeoutMs} ms ({error}).";

            var debugState = data.Halted
                ? options?.Mode == DebugRunMode.Breakpoints ? "Breakpoint" : "Stopped"
                : "Complete";

            var artifacts = deferEncoding
                ? data.CaptureArtifacts(effectiveRunId, success ? data.QualityDisposition ?? "OK" : "ERROR", options!.Artifacts!)
                : null;
            total.Stop();

            return Stamp(new WorkflowRunResult(
                effectiveRunId,
                success,
                total.Elapsed.TotalMilliseconds,
                preview is not null,
                preview?.Width ?? 0,
                preview?.Height ?? 0,
                data.SnapshotReports(),
                overlays,
                preview?.Jpeg,
                error,
                debugState,
                data.HaltNodeId,
                data.HaltReason,
                data.QualityDisposition,
                data.SnapshotControlFlowDecisions(),
                replayInput)
            {
                DeferredArtifacts = artifacts,
                ReplayFrameSet = replayFrameSet,
                CapturedShadowFrame = capturedShadowFrame,
                InputFrameHash = inputFrameHash,
                StartedAt = startedAt,
                NodeImages = data.SnapshotNodeImages(),
                CaliperDiagnostics = data.SnapshotCaliperDiagnostics(),
                CaliperEdgeDiagnostics = data.SnapshotCaliperEdgeDiagnostics(),
                // Workflow Core may surface a step fault as a suspended instance instead of an exception,
                // so the interrupted lifecycle states are re-derived here too: data.Error is set by the node
                // runtime whenever a node faults, including cancellation-induced faults.
                ErrorCode = fault is null
                    ? !workflowComplete && cancellationToken.IsCancellationRequested ? VisionRunErrorCodes.Cancelled : null
                    : cancellationToken.IsCancellationRequested ? VisionRunErrorCodes.Cancelled
                    : timeout.IsCancellationRequested ? VisionRunErrorCodes.Timeout
                    : fault.Exception is NodeTimeoutException ? VisionRunErrorCodes.NodeTimeout
                    : VisionRunErrorCodes.NodeFailure
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            total.Stop();
            return Stamp(new WorkflowRunResult(
                effectiveRunId,
                false,
                total.Elapsed.TotalMilliseconds,
                false,
                0,
                0,
                data.SnapshotReports(),
                data.SnapshotOverlays(),
                null,
                $"Workflow Core execution timed out after {ResolveRunTimeoutMs(options?.TimeoutMs)} ms.",
                "Error",
                ControlFlowDecisions: data.SnapshotControlFlowDecisions())
            {
                StartedAt = startedAt,
                NodeImages = data.SnapshotNodeImages(),
                CaliperDiagnostics = data.SnapshotCaliperDiagnostics(),
                CaliperEdgeDiagnostics = data.SnapshotCaliperEdgeDiagnostics(),
                ErrorCode = VisionRunErrorCodes.Timeout
            });
        }
        // Caller-requested cancellation (client disconnect, controlled stop) is an expected lifecycle
        // outcome, not a fault: keep it distinct from the internal timeout above and from node faults.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            total.Stop();
            return Stamp(new WorkflowRunResult(
                effectiveRunId,
                false,
                total.Elapsed.TotalMilliseconds,
                false,
                0,
                0,
                data.SnapshotReports(),
                data.SnapshotOverlays(),
                null,
                "Run was cancelled before completion.",
                "Error",
                data.HaltNodeId,
                data.HaltReason,
                ControlFlowDecisions: data.SnapshotControlFlowDecisions())
            {
                StartedAt = startedAt,
                NodeImages = data.SnapshotNodeImages(),
                CaliperDiagnostics = data.SnapshotCaliperDiagnostics(),
                CaliperEdgeDiagnostics = data.SnapshotCaliperEdgeDiagnostics(),
                ErrorCode = VisionRunErrorCodes.Cancelled
            });
        }
        catch (Exception ex)
        {
            total.Stop();
            var fault = data.Fault;
            // R10：统一运行边界的原始异常记录点——结果只承载简洁诊断（data.Error ?? ex.Message），
            // 完整异常链（堆栈/InnerException）交给宿主观察者写入日志。
            exceptionObserver?.OnRunException(
                new VisionRunExceptionContext(effectiveRunId, fault?.NodeId ?? data.HaltNodeId, workflow.Id, workflow.Name), fault?.Exception ?? ex);
            return Stamp(new WorkflowRunResult(
                effectiveRunId,
                false,
                total.Elapsed.TotalMilliseconds,
                false,
                0,
                0,
                data.SnapshotReports(),
                data.SnapshotOverlays(),
                null,
                fault?.Error ?? ex.Message,
                "Error",
                data.HaltNodeId,
                data.HaltReason,
                ControlFlowDecisions: data.SnapshotControlFlowDecisions())
            {
                StartedAt = startedAt,
                NodeImages = data.SnapshotNodeImages(),
                CaliperDiagnostics = data.SnapshotCaliperDiagnostics(),
                CaliperEdgeDiagnostics = data.SnapshotCaliperEdgeDiagnostics(),
                ErrorCode = fault is null ? VisionRunErrorCodes.RuntimeError
                    : fault.Exception is NodeTimeoutException ? VisionRunErrorCodes.NodeTimeout
                    : VisionRunErrorCodes.NodeFailure
            });
        }
        finally
        {
            data.Dispose();
        }
    }

    private static void ValidateDebugOptions(WorkflowDefinition workflow, VisionRunOptions? options)
    {
        options ??= new VisionRunOptions();
        if (options.Mode is DebugRunMode.RunNode or DebugRunMode.RunFromNode)
        {
            if (string.IsNullOrWhiteSpace(options.TargetNodeId))
                throw new InvalidOperationException($"{options.Mode} requires TargetNodeId.");
            if (!workflow.Nodes.Any(n => n.Id.Equals(options.TargetNodeId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Debug target '{options.TargetNodeId}' does not exist.");
        }

        if (options.Mode == DebugRunMode.Breakpoints
            && (options.Breakpoints is null || options.Breakpoints.Count == 0)
            && !options.BreakOnNg
            && (options.ConditionalBreakpoints is null || options.ConditionalBreakpoints.Count == 0))
            throw new InvalidOperationException("Breakpoint debug requires at least one breakpoint node.");

        if (options.Mode is DebugRunMode.RunNode or DebugRunMode.RunFromNode && workflow.Nodes.Any(n => FlowSemantics.IsParallel(n.Type)))
            throw new InvalidOperationException("RunNode and RunFromNode debugging remain disabled for workflows containing Parallel; use Breakpoints mode instead.");

        if (options.Mode != DebugRunMode.Full && VisionExecutionPolicy.HasIterativeOrRetryControl(workflow.Nodes))
            throw new InvalidOperationException("Node debugging is disabled for workflows containing flow.forEach or flow.try because cached node state cannot resume iteration or retry progress safely. Run in Full mode instead.");
    }

    private static void EnsureDebugSideEffectsAllowed(
        WorkflowDefinition workflow,
        IReadOnlyList<string> orderedNodeIds,
        IReadOnlyList<StructuredControlRegion> regions,
        VisionRunOptions? options,
        WorkflowPlanCache plans)
    {
        if (options is null || options.Mode == DebugRunMode.Full || options.AllowSideEffects) return;
        var conditional = DebugSideEffectPolicy.CollectConditionalBranchNodeIds(regions);
        var risks = DebugSideEffectPolicy.FindImplicitSideEffectNodes(
            workflow, orderedNodeIds, options.Mode, options.TargetNodeId, plans.RequiresSideEffectApproval,
            node => DebugSideEffectPolicy.IsDryRunSelected(node, options), conditional);
        if (risks.Count == 0) return;

        var list = string.Join(", ", risks.Select(x => $"{x.Id} ({x.Type})"));
        throw new InvalidOperationException(
            $"Debug mode '{options.Mode}' would implicitly execute node(s) with external side effects: {list}. " +
            "Approve with AllowSideEffects=true, or start a debug session and resume from cached outputs instead of re-running predecessors.");
    }
}
