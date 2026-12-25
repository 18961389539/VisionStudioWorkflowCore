namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Executes one visual node and owns the node-level semantics shared by both the
/// Workflow Core step and the fused VisionPipelineExecutor: debug gating, reports,
/// output/resource tracking, overlays and control-result side effects.
/// </summary>
public sealed class VisionNodeRuntime(VisionNodeDispatcher dispatcher)
{
    private readonly NodeExecutionService _executionService = new(dispatcher);

    public ValueTask<VisionNodeRuntimeOutcome> ExecuteAsync(
        VisionWorkflowData data,
        string nodeId,
        CancellationToken cancellationToken,
        string? enclosingLoopId = null,
        int? loopIteration = null,
        int? loopTotal = null,
        double? loopElapsedMs = null)
        => _executionService.ExecuteAsync(
            data,
            nodeId,
            cancellationToken,
            enclosingLoopId,
            loopIteration,
            loopTotal,
            loopElapsedMs);
}
