namespace VisionStudio.Api.Infrastructure;

public static class ApiErrorCodes
{
    public const string ValidationError = "validation_error";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";
    public const string PreconditionRequired = "precondition_required";
    public const string RateLimited = "rate_limited";
    public const string AccountLocked = "account_locked";
    public const string DependencyUnavailable = "dependency_unavailable";
    public const string InternalError = "internal_error";
    public const string UnsupportedApiVersion = "unsupported_api_version";
    public const string IdempotencyKeyRequired = "idempotency_key_required";
    public const string IdempotencyKeyInvalid = "idempotency_key_invalid";
    public const string IdempotencyKeyConflict = "idempotency_key_conflict";
    public const string IdempotencyInProgress = "idempotency_in_progress";
    public const string CriticalActionConfirmRequired = "critical_action_confirm_required";
    public const string CriticalActionApprovalRequired = "critical_action_approval_required";
    public const string CriticalActionDenied = "critical_action_denied";
    public const string TaskNotFound = "task_not_found";

    public static string FromStatusCode(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => ValidationError,
        StatusCodes.Status401Unauthorized => Unauthorized,
        StatusCodes.Status403Forbidden => Forbidden,
        StatusCodes.Status404NotFound => NotFound,
        StatusCodes.Status409Conflict => Conflict,
        StatusCodes.Status428PreconditionRequired => PreconditionRequired,
        StatusCodes.Status429TooManyRequests => RateLimited,
        StatusCodes.Status503ServiceUnavailable => DependencyUnavailable,
        _ => InternalError
    };

    public static bool IsRetryableStatus(int statusCode) =>
        statusCode is StatusCodes.Status408RequestTimeout
            or StatusCodes.Status429TooManyRequests
            or StatusCodes.Status503ServiceUnavailable
            or StatusCodes.Status504GatewayTimeout;
}

public abstract class ApiProblemException : Exception
{
    protected ApiProblemException(int statusCode, string title, string detail, string code, Exception? inner = null)
        : base(detail, inner)
    {
        StatusCode = statusCode;
        Title = title;
        Code = code;
    }

    public int StatusCode { get; }
    public string Title { get; }
    public string Code { get; }
    public virtual bool Retryable => ApiErrorCodes.IsRetryableStatus(StatusCode);
    public virtual int? RetryAfterSeconds => StatusCode is StatusCodes.Status429TooManyRequests or StatusCodes.Status503ServiceUnavailable ? 2 : null;
}

public sealed class ApiValidationException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status400BadRequest, "Request validation failed", detail, ApiErrorCodes.ValidationError, inner);

public sealed class ApiUnauthorizedException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status401Unauthorized, "Authentication failed", detail, ApiErrorCodes.Unauthorized, inner);

public sealed class ApiNotFoundException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status404NotFound, "Resource not found", detail, ApiErrorCodes.NotFound, inner);

/// <summary>已认证但缺少能力/权限（2026-12-18 权限细化：如审批人未持有该操作的能力）。</summary>
public sealed class ApiForbiddenException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status403Forbidden, "Permission denied", detail, ApiErrorCodes.Forbidden, inner);

public sealed class ApiConflictException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status409Conflict, "Operation conflicts with current state", detail, ApiErrorCodes.Conflict, inner);

public sealed class ApiPreconditionRequiredException(string detail, string code = ApiErrorCodes.PreconditionRequired, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status428PreconditionRequired, "Precondition required", detail, code, inner);

public sealed class ApiIdempotencyConflictException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status409Conflict, "Idempotency key conflict", detail, ApiErrorCodes.IdempotencyKeyConflict, inner);

public sealed class ApiIdempotencyInProgressException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status409Conflict, "Idempotent request in progress", detail, ApiErrorCodes.IdempotencyInProgress, inner)
{
    public override bool Retryable => true;
    public override int? RetryAfterSeconds => 1;
}

public sealed class ApiUnsupportedApiVersionException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status400BadRequest, "Unsupported API version", detail, ApiErrorCodes.UnsupportedApiVersion, inner);

public sealed class ApiUnavailableException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status503ServiceUnavailable, "Dependency unavailable", detail, ApiErrorCodes.DependencyUnavailable, inner);

/// <summary>
/// 账号因连续登录失败被临时锁定（2026-11-12）。用 429 而不是 401：现场需要区分
/// "口令输错"和"别再试了，等窗口过去或找管理员解锁"，否则只会继续重试把窗口越推越长。
/// </summary>
public sealed class ApiTooManyRequestsException(string detail, Exception? inner = null)
    : ApiProblemException(StatusCodes.Status429TooManyRequests, "Too many attempts", detail, ApiErrorCodes.AccountLocked, inner);
