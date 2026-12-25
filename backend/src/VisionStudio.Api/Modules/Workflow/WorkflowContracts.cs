using VisionStudio.Engine;

namespace VisionStudio.Api.Modules.Workflow;

/// <summary>Q05：管理员强制覆盖请求体——文档 + 必填原因（原因进入审计目标）。</summary>
public sealed record WorkflowForceOverwriteRequest(WorkflowDefinition Workflow, string Reason);

/// <summary>write=true 时改写已保存的流程文档；省略或 false 只返回报告。</summary>
public sealed record LegacyNodeMigrateRequest(bool Write);

/// <summary>
/// Stateful debug sessions: run to the first breakpoint, keep the live scene, then continue
/// (skipping completed nodes) or run single nodes from cached inputs.
/// </summary>
public sealed record DebugSessionRunResponse(
    string SessionId,
    string Operation,
    string RunId,
    bool Success,
    double TotalDurationMs,
    bool PreviewAvailable,
    int PreviewWidth,
    int PreviewHeight,
    IReadOnlyList<VisionOverlay> Overlays,
    IReadOnlyList<NodeRunReport> NodeReports,
    string? Error,
    string DebugState,
    string? HaltNodeId,
    string? HaltReason,
    string? QualityDisposition,
    IReadOnlyList<ControlFlowDecision>? ControlFlowDecisions,
    string Engine);

public sealed record DebugSessionSnapshotResponse(
    string SessionId,
    string State,
    string? HaltNodeId,
    string? HaltReason,
    string? QualityDisposition,
    string? Error,
    int ReportCount,
    IReadOnlyList<NodeRunReport> Reports,
    IReadOnlyList<VisionOverlay> Overlays,
    int PreviewWidth,
    int PreviewHeight,
    IReadOnlyList<string> ExecutedNodeIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastActivityAt);

public sealed record ScriptApprovalRequest(string SourceSha256, string? Role, string? Note);

public sealed record ScriptValidateRequest(string Source);

public sealed record ScriptCompletionRequest(string Source, int Offset, IReadOnlyList<string>? Ports);

public sealed record ScriptFormatRequest(string Source);

public static class EndpointResults
{
    public static IResult StoreAndMapRunResult(WorkflowRunResult result, RunStore store)
    {
        store.Put(result);
        var response = new
        {
            result.RunId,
            result.Success,
            result.TotalDurationMs,
            result.PreviewAvailable,
            result.PreviewWidth,
            result.PreviewHeight,
            result.Overlays,
            result.NodeReports,
            result.Error,
            result.DebugState,
            result.HaltNodeId,
            result.HaltReason,
            result.QualityDisposition,
            result.ControlFlowDecisions,
            result.ErrorCode,
            engine = "Workflow Core + Recursive Structured IR + VisionPipelineExecutor"
        };
        return result.Success ? Results.Ok(response) : Results.BadRequest(response);
    }
}
