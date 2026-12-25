using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Hosting;

/// <summary>
/// Program.cs 的启动可观测性与宿主路由扩展（2026-12-01）：入口文件保持精简，
/// 同时把"数据根 / 代理配置 / CSRF 基准 / API 404"这些现场排障面集中在一处。
/// </summary>
public static class HostStartupExtensions
{
    public static void LogVisionStudioStartup(this WebApplication app)
    {
        // Startup banner: make the actual content root, data directory, environment and version visible,
        // so a wrong working directory (which would silently create another database) is immediately obvious.
        app.Logger.LogInformation(
            "VisionStudio starting: env={Environment} contentRoot={ContentRoot} dataDir={DataDir} version={Version}",
            app.Environment.EnvironmentName,
            app.Environment.ContentRootPath,
            VisionStudioDataRoot.Resolve(app.Environment.ContentRootPath, app.Configuration),
            typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown");

        // 反向代理策略进启动横幅：部署在代理后面却没开 X-Forwarded-*，表现是"全厂共享登录配额"
        // 和"审计 IP 全是代理地址"，从日志必须一眼看出来。
        app.Logger.LogInformation("Reverse proxy forwarded headers: {ForwardedHeaders}",
            ReverseProxyRegistration.Describe(app.Configuration));

        // CSRF 同源基准的可观测性：未配置 Security:PublicOrigin 时，同源校验的基准取自
        // 请求自身的 Host，而 AllowedHosts 默认 "*"——等于让请求者同时决定被测值与期望值。
        // 不拒绝启动（现场可能已由反向代理收紧），但必须在日志里说清楚这个前提。
        if (string.IsNullOrWhiteSpace(app.Configuration["Security:PublicOrigin"]))
        {
            app.Logger.LogWarning(
                "Security:PublicOrigin is not configured. CSRF origin checks fall back to the request Host header, " +
                "which a client controls when AllowedHosts is wildcarded. Configure it (for example https://hmi.factory.local) " +
                "and restrict AllowedHosts before exposing this host to a network.");
        }
    }

    public static void UseApiStatusCodeProblemDetails(this WebApplication app)
    {
        // 统一状态码错误结构：对 /api 路径下未写入正文的 4xx/5xx（如 bare Results.NotFound() / 401 / 403）补齐规范 ProblemDetails。
        app.UseStatusCodePages(async statusCodeContext =>
        {
            var httpContext = statusCodeContext.HttpContext;
            if (!httpContext.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
                return;
            if (httpContext.Response.HasStarted || httpContext.Response.ContentLength > 0)
                return;

            var problemDetailsService = httpContext.RequestServices.GetService<IProblemDetailsService>();
            if (problemDetailsService is null)
                return;

            var status = httpContext.Response.StatusCode;
            await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails = new Microsoft.AspNetCore.Mvc.ProblemDetails
                {
                    Status = status,
                    Title = Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status),
                    Instance = httpContext.Request.Path
                }
            });
        });
    }

    public static void MapApiNotFoundFallback(this WebApplication app)
    {
        // 未知的 API 路径必须返回 404 JSON，而不是落到 SPA 的 index.html（2026-12-01）：
        // 200 + HTML 会让"路由拼错"与"后端异常"在前端和监控里表现成同一件事，排查时无法区分。
        // 该 fallback 比 MapFallbackToFile 更具体，因此优先匹配 /api/**。
        app.MapFallback("/api/{**slug}", (HttpContext context) => Results.Problem(
            title: "Endpoint not found",
            detail: $"No API endpoint matches {context.Request.Method} {context.Request.Path}.",
            statusCode: StatusCodes.Status404NotFound,
            extensions: new Dictionary<string, object?> { ["code"] = "endpoint_not_found" }));
    }
}
