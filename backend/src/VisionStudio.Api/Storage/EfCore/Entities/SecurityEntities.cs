namespace VisionStudio.Api.Storage.EfCore.Entities;

public sealed class SecurityUserEntity
{
    public string Id { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string NormalizedUsername { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public byte[] PasswordSalt { get; set; } = [];
    public byte[] PasswordHash { get; set; } = [];
    public int PasswordIterations { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    public DateTimeOffset PasswordChangedAt { get; set; }
    public int FailedAttempts { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
}

public sealed class SecuritySessionEntity
{
    public string TokenHash { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class SecurityServiceTokenEntity
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public string Prefix { get; set; } = string.Empty;
    public string Scopes { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class AuditEventEntity
{
    public long Seq { get; set; }
    public DateTimeOffset At { get; set; }
    public string? UserId { get; set; }
    public string? Username { get; set; }
    public string? Role { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Resource { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public bool Success { get; set; }
    public string? Target { get; set; }
    public string? CorrelationId { get; set; }
    public string? ClientIp { get; set; }
    public string? PrevHash { get; set; }
    public string? Hash { get; set; }
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string? ServiceTokenId { get; set; }
    public string? ApiVersion { get; set; }
    public string? IdempotencyKey { get; set; }
    public int HashVersion { get; set; } = 1;
}

/// <summary>
/// 关键操作审批单（2026-12-18）。状态机：Pending → Approved → Consumed / Rejected / Expired。
/// PayloadSha256 把批准绑定到具体请求体（方法+路径+请求体摘要）：批准的是 A 就不能拿去执行 B。
/// </summary>
public sealed class CriticalActionApprovalEntity
{
    public string Id { get; set; } = string.Empty;
    public string ActionId { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string PayloadSha256 { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string RequestedBy { get; set; } = string.Empty;
    public string? RequestedByUserId { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public string Status { get; set; } = CriticalActionApprovalStatuses.Pending;
    public string? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? Note { get; set; }
    public string? ConsumedBy { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public static class CriticalActionApprovalStatuses
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
    public const string Consumed = "Consumed";
    public const string Expired = "Expired";

    public static readonly string[] All = [Pending, Approved, Rejected, Consumed, Expired];

    public static bool IsValid(string status) => All.Contains(status, StringComparer.OrdinalIgnoreCase);
}

public sealed class IdempotencyRecordEntity
{
    public string Scope { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? ActorId { get; set; }
    public string RequestSha256 { get; set; } = string.Empty;
    public string Status { get; set; } = "InProgress";
    public int? ResponseStatus { get; set; }
    public string? ResponseContentType { get; set; }
    public string? ResponseBody { get; set; }
    public string? CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class ApiTaskEntity
{
    public string TaskId { get; set; } = string.Empty;
    public string TaskType { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending";
    public int Progress { get; set; }
    public string? Message { get; set; }
    public string? Target { get; set; }
    public string? CorrelationId { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Actor { get; set; }
    public string? DeviceId { get; set; }
    public string? ResultJson { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorDetail { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
