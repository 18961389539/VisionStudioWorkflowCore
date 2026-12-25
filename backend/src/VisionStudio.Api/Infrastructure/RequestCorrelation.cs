using System.Diagnostics;

namespace VisionStudio.Api.Infrastructure;

/// <summary>
/// 请求级关联 ID 的唯一来源：首次读取时计算一次（优先入站 X-Correlation-ID / X-Request-ID，
/// 其次 W3C trace id，最后回退 <see cref="HttpContext.TraceIdentifier"/>）并缓存到 <see cref="HttpContext.Items"/>。
/// 审计记录、异常响应与日志、维护/运行时限制响应、认证挑战因此永远使用同一个标识——
/// 响应里的 correlationId 一定能匹配到审计记录。
/// </summary>
public static class RequestCorrelation
{
    public const string HeaderName = "X-Correlation-ID";
    public const string RequestIdHeaderName = "X-Request-ID";
    private const string ItemKey = "VisionStudio.CorrelationId";

    public static string Get(HttpContext context)
    {
        if (context.Items.TryGetValue(ItemKey, out var cached) && cached is string cachedValue)
            return cachedValue;

        var incoming = TryReadIncomingHeader(context.Request.Headers);
        var id = incoming ?? Activity.Current?.Id ?? context.TraceIdentifier;
        context.Items[ItemKey] = id;
        return id;
    }

    private static string? TryReadIncomingHeader(IHeaderDictionary headers)
    {
        var candidate = headers.TryGetValue(HeaderName, out var correlationValues)
            ? correlationValues.FirstOrDefault()
            : headers.TryGetValue(RequestIdHeaderName, out var requestIdValues)
                ? requestIdValues.FirstOrDefault()
                : null;

        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        var trimmed = candidate.Trim();
        if (trimmed.Length is < 1 or > 128)
            return null;

        foreach (var ch in trimmed)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':' or '/')
                continue;
            return null;
        }

        return trimmed;
    }
}

/// <summary>
/// 统一关联 ID 中间件：在请求入口解析并固定关联 ID，确保所有 2xx/3xx/4xx/5xx 响应均携带
/// <c>X-Correlation-ID</c> 响应头，同时同步到当前 <see cref="Activity"/> baggage/tag。
/// </summary>
public sealed class CorrelationMiddleware(RequestDelegate next, ILogger<CorrelationMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = RequestCorrelation.Get(context);
        Activity.Current?.SetTag("correlation.id", correlationId);
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[RequestCorrelation.HeaderName] = correlationId;
            return Task.CompletedTask;
        });
        using var scope = logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = correlationId });
        await next(context);
    }
}
