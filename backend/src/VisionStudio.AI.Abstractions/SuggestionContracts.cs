using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.AI.Abstractions;

/// <summary>一次建议状态变更，构成不可覆盖的追溯历史。</summary>
public sealed record AiSuggestionEvent(
    string Action,
    DateTimeOffset At,
    string? Actor,
    string? Note = null);

/// <summary>建议撤销状态（持久化在建议记录中，用于审计与前端按钮语义）。</summary>
public static class SuggestionUndoStatuses
{
    /// <summary>尚未建立节点参数变更事务（例如仅记录处置状态、流程草案载入等）。</summary>
    public const string None = "None";

    /// <summary>已记录参数变更事务，可根据当前工作流校验并恢复原始参数。</summary>
    public const string Available = "Available";

    /// <summary>撤销被阻止：节点缺失、工作流不匹配或应用后被人工修改且未确认覆盖。</summary>
    public const string Conflict = "Conflict";

    /// <summary>撤销被阻止：恢复原始参数后工作流重新编译失败。</summary>
    public const string Failed = "Failed";

    /// <summary>原始参数已恢复、重新编译通过并更新审计记录。</summary>
    public const string Undone = "Undone";
}

/// <summary>撤销接口返回的稳定结果码，便于前端区分预览/阻止/成功路径。</summary>
public static class SuggestionUndoCodes
{
    public const string PreviewReady = "preview-ready";
    public const string ParameterRestored = "parameter-restored";
    public const string StatusOnly = "status-only";
    public const string NodeMissing = "node-missing";
    public const string WorkflowMissing = "workflow-missing";
    public const string WorkflowMismatch = "workflow-mismatch";
    public const string ManualEdits = "manual-edits";
    public const string CompileFailed = "compile-failed";
}

/// <summary>撤销差异条目的变更类型：覆盖恢复、补回原始参数或移除人工新增参数。</summary>
public static class SuggestionParameterChanges
{
    public const string Restore = "Restore";
    public const string Add = "Add";
    public const string Remove = "Remove";
}

/// <summary>
/// AI 建议记录。状态使用 PascalCase：Proposed / Applied / Undone / Rejected。
/// BeforeJson / AfterJson / EvidenceJson 保存原始快照，保证任何建议都可追溯、可撤销。
/// 当建议真实修改了节点参数时，另存完整的变更事务（WorkflowId / NodeId / BeforeParameters /
/// AfterParameters / BeforeVersion / AfterVersion / AppliedAt / AppliedBy / UndoStatus），
/// 撤销必须恢复原始参数并重新编译，不能只改状态。
/// </summary>
public sealed record AiSuggestionRecord(
    string SuggestionId,
    string Kind,
    string Title,
    string Summary,
    string? NodeId,
    string? WorkflowId,
    string ProviderId,
    bool IsLocalProvider,
    DateTimeOffset CreatedAt,
    string Status,
    string BeforeJson,
    string AfterJson,
    string EvidenceJson,
    string? Actor,
    DateTimeOffset? AppliedAt = null,
    string? AppliedBy = null,
    DateTimeOffset? UndoneAt = null,
    string? UndoneBy = null,
    IReadOnlyList<AiSuggestionEvent>? History = null,
    JsonElement? BeforeParameters = null,
    JsonElement? AfterParameters = null,
    string? BeforeVersion = null,
    string? AfterVersion = null,
    string UndoStatus = SuggestionUndoStatuses.None,
    string? UndoMessage = null)
{
    /// <summary>是否记录了可恢复的节点参数变更事务（区别于仅改状态的旧记录/流程级建议）。</summary>
    public bool HasChangeTransaction =>
        BeforeParameters is not null
        && AfterParameters is not null
        && !string.IsNullOrWhiteSpace(NodeId);
}

/// <summary>列表投影：省略大段 JSON，避免建议中心首屏过重。</summary>
public sealed record AiSuggestionSummary(
    string SuggestionId,
    string Kind,
    string Title,
    string Summary,
    string? NodeId,
    string? WorkflowId,
    string ProviderId,
    bool IsLocalProvider,
    DateTimeOffset CreatedAt,
    string Status,
    DateTimeOffset? AppliedAt,
    DateTimeOffset? UndoneAt,
    string? BeforeVersion = null,
    string? AfterVersion = null,
    string UndoStatus = SuggestionUndoStatuses.None,
    bool HasChangeTransaction = false,
    string? AppliedBy = null);

public sealed record AiSuggestionStatusRequest(string? Note = null);

/// <summary>一次真实的节点参数变更事务：后端在应用时校验并落库，撤销时据此校验与恢复。</summary>
public sealed record AiSuggestionChangeTransaction(
    string WorkflowId,
    string NodeId,
    JsonElement BeforeParameters,
    JsonElement AfterParameters,
    string BeforeVersion,
    string AfterVersion);

/// <summary>
/// 应用建议请求。兼容旧客户端只传 <see cref="Note"/>（仅标记已应用）；
/// 提供应用前后工作流时建立可撤销的参数变更事务。
/// </summary>
public sealed record AiSuggestionApplyRequest(
    string? Note = null,
    string? WorkflowId = null,
    string? NodeId = null,
    WorkflowDefinition? BeforeWorkflow = null,
    WorkflowDefinition? AfterWorkflow = null);

/// <summary>
/// 撤销建议请求。旧客户端只传 <see cref="Note"/> 时对无事务建议执行“标记已撤销”；
/// 有参数事务的建议必须提供当前工作流（或从工作流存储读取）并通过 <see cref="Preview"/> 先预览差异。
/// </summary>
public sealed record AiSuggestionUndoRequest(
    string? Note = null,
    WorkflowDefinition? Workflow = null,
    bool Preview = false,
    bool ConfirmManualEdits = false);

/// <summary>撤销恢复前后单个参数的差异。</summary>
public sealed record AiSuggestionParameterDifference(
    string Parameter,
    JsonElement? CurrentValue,
    JsonElement? RestoreValue,
    bool ManuallyModified,
    string Change);

/// <summary>
/// 撤销预览/执行结果。Status：Preview（已生成差异并通过编译校验）、Blocked（被检查阻止）、Undone（已恢复）。
/// History 保留根级字段以兼容旧客户端读取 status/history 的响应形状。
/// </summary>
public sealed record AiSuggestionUndoResult(
    string SuggestionId,
    bool Preview,
    string Status,
    string Code,
    string Message,
    bool NodeExists,
    bool HasManualEdits,
    IReadOnlyList<AiSuggestionParameterDifference> Differences,
    IReadOnlyList<string> CompileErrors,
    IReadOnlyList<string> CompileWarnings,
    string? RestoredVersion,
    WorkflowDefinition? RestoredWorkflow,
    AiSuggestionRecord? Suggestion,
    IReadOnlyList<AiSuggestionEvent>? History = null);
