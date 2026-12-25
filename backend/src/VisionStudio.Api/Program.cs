using Microsoft.AspNetCore.ResponseCompression;
using VisionStudio.Api; using VisionStudio.Api.Endpoints;
using VisionStudio.Api.Hosting;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Diagnostics;

var builder = WebApplication.CreateBuilder(args);
if (OperatingSystem.IsWindows()) builder.Host.UseWindowsService();

// 首屏与目录接口的传输体积（2026-11-13）：/api/catalog 冷启动约 1.65 MB JSON，
// 前端 index/vendor chunk 合计约 2.9 MB；这里统一开 Brotli/Gzip（默认 MIME 已含
// application/json、JS、CSS、SVG）。部署在 TLS 终止代理后时，宿主看到的是 HTTP；
// 代理若已压缩，ResponseCompression 会识别已有 Content-Encoding 并跳过。
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
        ["application/json", "application/problem+json", "image/svg+xml"]);
});

// F06：站点配置源（数据根 site-config/appsettings.site.json）——现场策略覆盖内容根 appsettings、
// 被环境变量/命令行覆盖；该文件随系统备份往返，恢复数据根即恢复"实际生效的配置"。
var dataRoot = VisionStudioDataRoot.Resolve(builder.Environment.ContentRootPath, builder.Configuration);
VisionStudioSiteConfig.AddSource(builder.Configuration, builder.Environment.ContentRootPath);
builder.Configuration[VisionStudioDataRoot.ConfigurationKey] = dataRoot;

builder.Services.AddVisionStudioHost(builder.Configuration, builder.Environment);

var app = builder.Build();

// 启动横幅、代理策略与 CSRF 基准告警统一由 HostStartupExtensions 输出，入口只留调用。
app.LogVisionStudioStartup();

// 必须是管线里第一个中间件：限流分区、Secure Cookie 判定、审计来源 IP 都依赖它改写后的
// RemoteIpAddress / Scheme。放在后面等于没配。
app.UseForwardedHeaders();
// 安全响应头（CSP/HSTS/XFO 等）必须覆盖静态文件、API 与错误响应：放在压缩与静态文件之前。
app.UseMiddleware<SecurityHeadersMiddleware>();
// 统一关联 ID：尽早固定 X-Correlation-ID，确保所有响应与异常均携带同一标识。
app.UseMiddleware<CorrelationMiddleware>();

// 压缩必须早于静态文件与端点：越晚包住响应，能压到的正文越少。
app.UseResponseCompression();
// 异常处理只覆盖注册在它之后的中间件（2026-12-01）：此前位于 AuditMiddleware 之后，
// 前面几层（CORS/审计/限流）抛出的异常会漏成裸 500——没有 problem+json、没有 correlation id。
app.UseExceptionHandler();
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
// API 版本协商与兼容响应头（必须在 UseExceptionHandler 之后、AuditMiddleware 之前）。
app.UseMiddleware<ApiVersionMiddleware>();
// 静态资源：.webmanifest / .svg 要显式 MIME（默认表缺 .webmanifest，会按 octet-stream 发出，
// 浏览器 DevTools 的 Manifest 面板因此报解析失败），映射表见 Hosting/StaticAssets.cs。
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = StaticAssets.ContentTypes() });
app.UseRouting();
app.UseCors();
// Audit 必须早于 UseAuthentication：它在 finally 里读已完成认证的 User（见 AuditMiddleware 注释），
// 进入时只需要 endpoint metadata，因此必须位于 UseRouting 之后。
app.UseMiddleware<AuditMiddleware>();
app.UseRateLimiter();
app.UseMiddleware<StorageMaintenanceMiddleware>();
app.UseAuthentication();
app.UseMiddleware<CookieCsrfMiddleware>();
app.UseMiddleware<RuntimeOnlyMiddleware>();
app.UseAuthorization();
// 关键操作闸门（2026-12-18）：认证/授权之后、端点之前——二次确认/审批要读用户身份与端点元数据。
app.UseMiddleware<CriticalActionMiddleware>();

// OpenAPI 是完整攻击面清单：Development 保留匿名（导出/契约对账依赖），生产要求管理员。
var openApi = app.MapOpenApi();
if (app.Environment.IsDevelopment()) openApi.AllowAnonymous(); else openApi.RequireAuthorization(SecurityPolicies.Administrator);

app.MapVisionStudioApi();
app.MapHub<DiagnosticsHub>("/hubs/diagnostics").RequireAuthorization();
app.MapHub<RunsHub>("/hubs/runs").RequireAuthorization();
// 设备监视推送（2026-11-12）：替代各面板的高频轮询，内容变化时才广播。
app.MapHub<MonitorHub>("/hubs/monitor").RequireAuthorization();
app.MapApiNotFoundFallback();
app.MapFallbackToFile("index.html").AllowAnonymous();
app.Run();
public partial class Program { }
