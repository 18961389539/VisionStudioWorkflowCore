using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Infrastructure;

public sealed class ApiExceptionHandler(
    IProblemDetailsService problemDetailsService,
    IHostEnvironment environment,
    ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested)
            return false;

        var classification = Classify(exception);
        // 与审计记录/其它中间件共用同一请求级关联 ID（X-Correlation-ID，首次计算后缓存），响应与审计永远可互相匹配
        var correlationId = RequestCorrelation.Get(httpContext);

        if (classification.Status >= 500)
            logger.LogError(exception, "Unhandled API exception. CorrelationId={CorrelationId}", correlationId);
        else
            logger.LogWarning(exception, "API request failed with {Status}. CorrelationId={CorrelationId}", classification.Status, correlationId);

        httpContext.Response.StatusCode = classification.Status;
        httpContext.Response.Headers[RequestCorrelation.HeaderName] = correlationId;
        if (classification.RetryAfterSeconds is { } retryAfter && !httpContext.Response.Headers.ContainsKey("Retry-After"))
            httpContext.Response.Headers["Retry-After"] = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var isDevelopment = environment.IsDevelopment();
        var details = new ProblemDetails
        {
            Status = classification.Status,
            Title = classification.Title,
            Type = ProblemTypeFor(classification.Status, classification.Code),
            Detail = (classification.ExposeDetail || isDevelopment) ? exception.Message : "An unexpected server error occurred.",
            Instance = httpContext.Request.Path
        };
        details.Extensions["code"] = classification.Code;
        details.Extensions["correlationId"] = correlationId;
        details.Extensions["retryable"] = classification.Retryable;
        details.Extensions["timestamp"] = DateTimeOffset.UtcNow;
        if (isDevelopment)
        {
            details.Extensions["diagnostics"] = new
            {
                exceptionType = exception.GetType().FullName,
                stackTrace = exception.StackTrace
            };
        }
        // InvalidOperationException 在本系统同时承载两类语义（2026-12-01 复核）：
        //   1) 业务冲突——配方发布门禁、资产被引用、工位硬件租约，前端确实按 409 分支处理；
        //   2) 接线/状态缺陷——"Required input is not connected" 这类本应是 5xx 的编程错误。
        // 直接把 (2) 改成 500 会破坏 (1) 的前后端契约，所以契约不动，只加一个可聚合的标记，
        // 让日志与指标能把 (2) 从 409 流量里单独切出来看。
        if (exception is InvalidOperationException or NullReferenceException or InvalidCastException)
            details.Extensions["serverStateError"] = true;

        return await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = details
        });
    }

    public static void CustomizeProblemDetails(ProblemDetailsContext context)
    {
        var httpContext = context.HttpContext;
        var details = context.ProblemDetails;
        var status = details.Status ?? httpContext.Response.StatusCode;
        details.Status = status;
        details.Instance ??= httpContext.Request.Path;

        var correlationId = RequestCorrelation.Get(httpContext);
        httpContext.Response.Headers[RequestCorrelation.HeaderName] = correlationId;
        if (!details.Extensions.ContainsKey("code"))
            details.Extensions["code"] = ApiErrorCodes.FromStatusCode(status);
        var code = details.Extensions["code"] as string;
        if (string.IsNullOrWhiteSpace(details.Type) || details.Type.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase))
            details.Type = ProblemTypeFor(status, code);
        if (!details.Extensions.ContainsKey("correlationId"))
            details.Extensions["correlationId"] = correlationId;
        if (!details.Extensions.ContainsKey("retryable"))
            details.Extensions["retryable"] = ApiErrorCodes.IsRetryableStatus(status);
        if (!details.Extensions.ContainsKey("timestamp"))
            details.Extensions["timestamp"] = DateTimeOffset.UtcNow;
    }

    public static string ProblemTypeFor(int status, string? code)
    {
        var normalized = code?.Trim().ToLowerInvariant();
        if (normalized is "timeout") return "https://visionstudio/errors/timeout";
        if (normalized is "validation_error" or "invalid_argument" or "invalid_format" or "invalid_json")
            return "https://visionstudio/errors/validation";
        return status switch
        {
            StatusCodes.Status400BadRequest => "https://visionstudio/errors/validation",
            StatusCodes.Status401Unauthorized => "https://visionstudio/errors/unauthorized",
            StatusCodes.Status403Forbidden => "https://visionstudio/errors/forbidden",
            StatusCodes.Status404NotFound => "https://visionstudio/errors/not-found",
            StatusCodes.Status408RequestTimeout => "https://visionstudio/errors/timeout",
            StatusCodes.Status409Conflict => "https://visionstudio/errors/conflict",
            StatusCodes.Status503ServiceUnavailable => "https://visionstudio/errors/unavailable",
            StatusCodes.Status504GatewayTimeout => "https://visionstudio/errors/timeout",
            >= 500 => "https://visionstudio/errors/internal",
            _ => $"https://visionstudio/errors/http-{status}"
        };
    }

    private static ApiProblemClassification Classify(Exception exception)
    {
        if (exception is ApiProblemException api)
            return new(api.StatusCode, api.Title, api.Code, true, api.Retryable, api.RetryAfterSeconds);

        return exception switch
        {
            UnauthorizedAccessException => new(StatusCodes.Status403Forbidden, "Forbidden", ApiErrorCodes.Forbidden, false, false, null),
            KeyNotFoundException => new(StatusCodes.Status404NotFound, "Resource not found", ApiErrorCodes.NotFound, true, false, null),
            DeviceDisconnectedException => new(StatusCodes.Status503ServiceUnavailable, "Device unavailable", "device_unavailable", true, true, 2),
            TimeoutException => new(StatusCodes.Status503ServiceUnavailable, "Operation timed out", "timeout", true, true, 2),
            SocketException => new(StatusCodes.Status503ServiceUnavailable, "Network dependency unavailable", "network_unavailable", true, true, 2),
            HttpRequestException => new(StatusCodes.Status503ServiceUnavailable, "External dependency unavailable", ApiErrorCodes.DependencyUnavailable, true, true, 2),
            SqliteException { SqliteErrorCode: 5 or 6 } => new(StatusCodes.Status503ServiceUnavailable, "Metadata store busy", "storage_busy", true, true, 1),
            SqliteException { SqliteErrorCode: 19 } => new(StatusCodes.Status409Conflict, "Metadata conflict", "storage_conflict", true, false, null),
            ArgumentException => new(StatusCodes.Status400BadRequest, "Invalid request", "invalid_argument", true, false, null),
            FormatException => new(StatusCodes.Status400BadRequest, "Invalid request format", "invalid_format", true, false, null),
            JsonException => new(StatusCodes.Status400BadRequest, "Invalid JSON payload", "invalid_json", true, false, null),
            InvalidOperationException => new(StatusCodes.Status409Conflict, "Operation conflicts with current state", "invalid_state", true, false, null),
            _ => new(StatusCodes.Status500InternalServerError, "Internal server error", ApiErrorCodes.InternalError, false, false, null)
        };
    }

    private sealed record ApiProblemClassification(int Status, string Title, string Code, bool ExposeDetail, bool Retryable, int? RetryAfterSeconds);
}
