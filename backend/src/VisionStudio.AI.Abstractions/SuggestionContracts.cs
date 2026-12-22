namespace VisionStudio.AI.Abstractions;

/// <summary>一次建议状态变更，构成不可覆盖的追溯历史。</summary>
public sealed record AiSuggestionEvent(
    string Action,
    DateTimeOffset At,
    string? Actor,
    string? Note = null);

/// <summary>
/// AI 建议记录。状态使用 PascalCase：Proposed / Applied / Undone / Rejected。
/// BeforeJson / AfterJson / EvidenceJson 保存原始快照，保证任何建议都可追溯、可撤销。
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
    IReadOnlyList<AiSuggestionEvent>? History = null);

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
    DateTimeOffset? UndoneAt);

public sealed record AiSuggestionStatusRequest(string? Note = null);