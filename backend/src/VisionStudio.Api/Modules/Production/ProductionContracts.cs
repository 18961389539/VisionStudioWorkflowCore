using VisionStudio.Engine;

namespace VisionStudio.Api.Modules.Production;

/// <summary>操作员呼叫工程师 / 交接班备注的请求体。</summary>
public sealed record OperatorCallRequest(string? Message = null, string? StationId = null);

/// <summary>新增一条工位交接班备注；写入人由服务端从登录身份取得。</summary>
public sealed record HandoffNoteRequest(string? StationId = null, string? Note = null, string? Shift = null);

/// <summary>管理员显式开启或关闭生产工程使用未批准节点的策略。</summary>
public sealed record ProductionMaturityPolicyRequest(bool AllowUnapprovedNodesInProduction, string? StationId = null);

public sealed record ResetNgStreakRequest(string? Reason = null);

public sealed record CreateRecipeRequest(
    string Name,
    WorkflowDefinition Workflow,
    string? Description = null,
    string? Id = null,
    string? ChangeNote = null,
    Dictionary<string, string>? ParameterBindings = null);

public sealed record CopyRecipeRequest(
    string Name,
    string? NewId = null,
    string? Description = null,
    int? SourceVersion = null);

public sealed record PublishVersionOutcome(
    JobDescriptor? Published = null,
    NodeMaturityGate.AcknowledgementRequired? Conflict = null);
