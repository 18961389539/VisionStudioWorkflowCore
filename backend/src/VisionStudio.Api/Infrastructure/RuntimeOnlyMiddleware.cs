using Microsoft.AspNetCore.Mvc;

namespace VisionStudio.Api.Infrastructure;

public sealed class RuntimeOnlyMiddleware(RequestDelegate next, IConfiguration configuration)
{
    private readonly bool _runtimeOnly = configuration.GetValue("VisionStudio:RuntimeOnly", false);

    public async Task InvokeAsync(HttpContext context, IProblemDetailsService problemDetailsService)
    {
        var path = context.Request.Path;
        var safeRead = HttpMethods.IsGet(context.Request.Method) ||
                       HttpMethods.IsHead(context.Request.Method) ||
                       HttpMethods.IsOptions(context.Request.Method);

        if (_runtimeOnly && path.StartsWithSegments("/api") && !safeRead && !RuntimeOnlyPolicy.IsMutationAllowed(path, context.Request.Method))
        {
            var correlationId = RequestCorrelation.Get(context);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.Headers["X-Correlation-ID"] = correlationId;

            var details = new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "Runtime-only host",
                Detail = "This mutation is disabled. Runtime-only hosts allow production operations, alarm acknowledgement and security/session administration only.",
                Type = ApiExceptionHandler.ProblemTypeFor(StatusCodes.Status403Forbidden, "runtime_only"),
                Instance = path
            };
            details.Extensions["code"] = "runtime_only";
            details.Extensions["correlationId"] = correlationId;

            await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = context,
                ProblemDetails = details
            });
            return;
        }

        await next(context);
    }
}

public static class RuntimeOnlyPolicy
{
    public static bool IsMutationAllowed(PathString path, string method)
    {
        var value = path.Value ?? string.Empty;
        // C04：待核对清单是只读诊断（受管理员认证），运行模式下保持可达。
        if (value.Equals("/api/production/device-actions/pending", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsGet(method)) return true;
        if (value.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsPost(method);
        if (value.StartsWith("/api/security/", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method);
        if (value.StartsWith("/api/storage/", StringComparison.OrdinalIgnoreCase))
        {
            if (value.Equals("/api/storage/cleanup", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(method)) return true;
            if (value.Equals("/api/storage/backups", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(method)) return true;
            if (value.StartsWith("/api/storage/backups/", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsDelete(method)) return true;
            if (value.Equals("/api/storage/restore", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(method)) return true;
            // F03：受控恢复入口（失败锁核验后解锁）在运行模式下同样必须可达。
            if (value.Equals("/api/storage/maintenance/recover", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(method)) return true;
        }
        if (value.Equals("/api/upgrade/preflight", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(method)) return true;
        if (!HttpMethods.IsPost(method)) return false;
        if (value.Equals("/api/production/start", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("/api/production/stop", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("/api/production/recover", StringComparison.OrdinalIgnoreCase)) return true;
        // 独立生产操作台：换型预检与执行属于操作员日常生产职责（服务端仍有依赖校验 + 二次确认）。
        if (value.Equals("/api/production/recipe-preflight", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("/api/production/recipe-switch", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("/api/production/stations/control", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("/api/production/runtimes/start-all", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("/api/production/runtimes/stop-all", StringComparison.OrdinalIgnoreCase)) return true;
        if (IsRuntimeStationActionPath(value)) return true;
        if (value.Equals("/api/production/recipe-deliveries", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.StartsWith("/api/production/recipe-deliveries/", StringComparison.OrdinalIgnoreCase) &&
            value.EndsWith("/publish", StringComparison.OrdinalIgnoreCase)) return true;
        // C04：受管理员认证 + 审计的设备动作核对在正式运行模式下必须可达——否则 Unknown 只能先
        // resolve、而 resolve 被 RuntimeOnly 拒绝，故障恢复形成死路。
        if (value.Equals("/api/production/device-actions/resolve", StringComparison.OrdinalIgnoreCase)) return true;
        // N04：受管理员认证的租约释放同样属于运行期运维操作。
        if (value.StartsWith("/api/leases/", StringComparison.OrdinalIgnoreCase) &&
            value.EndsWith("/release", StringComparison.OrdinalIgnoreCase)) return true;
        return value.StartsWith("/api/alarms/", StringComparison.OrdinalIgnoreCase) &&
               value.EndsWith("/ack", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRuntimeStationActionPath(string value)
    {
        const string prefix = "/api/production/runtimes/";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var remainder = value[prefix.Length..];
        var slash = remainder.IndexOf('/');
        if (slash <= 0) return false;
        var action = remainder[slash..];
        return action.Equals("/start", StringComparison.OrdinalIgnoreCase)
            || action.Equals("/stop", StringComparison.OrdinalIgnoreCase)
            || action.Equals("/recover", StringComparison.OrdinalIgnoreCase)
            || action.Equals("/trigger", StringComparison.OrdinalIgnoreCase)
            || action.Equals("/device-actions/resolve", StringComparison.OrdinalIgnoreCase);
    }
}
