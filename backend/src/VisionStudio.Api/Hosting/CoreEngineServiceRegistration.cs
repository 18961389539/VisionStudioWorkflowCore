using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Hosting;

internal static class CoreEngineServiceRegistration
{
    internal static IServiceCollection AddVisionInfrastructureAndSecurity(
        this IServiceCollection services,
        IConfiguration configuration,
        string dataRoot)
    {
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        // 持久滚动文件日志（data/logs，按天、保留 14 天）：现场故障后可直接取日志导出，
        // 不依赖控制台留存。写入失败绝不影响主流程，但丢弃/失败计数经 /api/health 暴露（F10）。
        var defaultLogLevel = Enum.TryParse<LogLevel>(configuration["Logging:LogLevel:Default"], true, out var parsedLevel)
            ? parsedLevel
            : LogLevel.Information;
        var logFormat = Enum.TryParse<RollingLogFormat>(configuration["Logging:Format"], true, out var parsedFormat)
            ? parsedFormat
            : RollingLogFormat.Text;
        var fileLogger = new RollingFileLoggerProvider(
            Path.Combine(dataRoot, "logs"),
            defaultLevel: defaultLogLevel,
            format: logFormat);
        services.AddLogging(builder =>
        {
            builder.AddProvider(fileLogger);
            builder.AddFilter<RollingFileLoggerProvider>((category, level) =>
                level != LogLevel.None && level >= fileLogger.ResolveMinimumLevel(category ?? string.Empty));
            if (logFormat == RollingLogFormat.Json)
                builder.AddJsonConsole();
        });
        services.AddSingleton(fileLogger);

        // 首屏与目录接口的传输体积（2026-11-13）：/api/catalog 冷启动约 1.65 MB JSON，
        // 前端 index/vendor chunk 合计约 2.9 MB；这里统一开 Brotli/Gzip（默认 MIME 已含
        // application/json、JS、CSS、SVG）。部署在 TLS 终止代理后时，宿主看到的是 HTTP；
        // 代理若已压缩，ResponseCompression 会识别已有 Content-Encoding 并跳过。
        services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
                ["application/json", "application/problem+json", "image/svg+xml"]);
        });

        services.AddProblemDetails();
        services.Configure<ProblemDetailsOptions>(options =>
            options.CustomizeProblemDetails = ApiExceptionHandler.CustomizeProblemDetails);
        services.AddExceptionHandler<ApiExceptionHandler>();
        // 反向代理边界（2026-11-12）：解析 X-Forwarded-For/Proto，使限流分区与 Secure Cookie
        // 拿到真实客户端 IP / scheme。默认关闭，见 ReverseProxyRegistration 的说明。
        services.AddVisionStudioForwardedHeaders(configuration);
        services.Configure<SecurityOptions>(configuration.GetSection("Security"));
        services.Configure<SecurityHeadersOptions>(configuration.GetSection("SecurityHeaders"));
        services.Configure<ApiContractOptions>(configuration.GetSection("ApiContract"));
        services.AddSingleton<IdempotencyStore>();
        services.AddSingleton<TaskStatusService>();
        services.AddSingleton<FrameDropTelemetryService>();
        services.AddSingleton<SecurityStore>(sp => new SecurityStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<IOptions<SecurityOptions>>()));
        services.AddSingleton<ServiceTokenStore>(sp => new ServiceTokenStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<CriticalActionApprovalStore>(sp => new CriticalActionApprovalStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.Configure<AuditQueueOptions>(configuration.GetSection("Security:AuditQueue"));
        services.AddSingleton<AuditEventStore>(sp => new AuditEventStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<IOptions<AuditQueueOptions>>().Value,
            sp.GetRequiredService<ILogger<AuditEventStore>>(),
            sp.GetRequiredService<StorageMaintenanceCoordinator>()));
        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = VisionStudioAuthenticationHandler.Scheme;
            options.DefaultChallengeScheme = VisionStudioAuthenticationHandler.Scheme;
            options.DefaultForbidScheme = VisionStudioAuthenticationHandler.Scheme;
        }).AddScheme<AuthenticationSchemeOptions, VisionStudioAuthenticationHandler>(VisionStudioAuthenticationHandler.Scheme, _ => { });
        services.AddAuthorizationBuilder()
            // 服务令牌必须显式授权（P3-6）：兜底策略的 "已登录即可" 不能落到服务主体上，
            // 否则一个只读 MES 令牌能调用所有未标注角色的读接口（诊断、资产、配置）。
            .SetFallbackPolicy(new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .RequireAssertion(context => !context.User.HasClaim(claim => claim.Type == SecurityClaims.ServiceTokenId))
                .Build())
            // 2026-12-18 权限细化：角色清单不再逐条写在策略里，统一由 SecurityCapabilities
            // （角色→能力唯一映射表）推导。旧 "Engineer" 账号持有全部工程域能力，行为不变。
            .AddPolicy(SecurityPolicies.Operator, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.RunControl)))
            .AddPolicy(SecurityPolicies.Engineer, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.ProcessEdit) ||
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.VisionEdit) ||
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.DeviceEdit)))
            .AddPolicy(SecurityPolicies.Administrator, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.Administration)))
            .AddPolicy(SecurityPolicies.ProcessEdit, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.ProcessEdit)))
            .AddPolicy(SecurityPolicies.VisionEdit, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.VisionEdit)))
            .AddPolicy(SecurityPolicies.DeviceEdit, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.DeviceEdit)))
            .AddPolicy(SecurityPolicies.AuditRead, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.AuditRead)))
            // 人类角色或服务作用域二选一；服务令牌的 role=Service 不在上述角色列表里。
            // 审计员可读追溯（只读查看追溯是其职责），但不能触发运行。
            .AddPolicy(SecurityPolicies.ResultsRead, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.RunControl) ||
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.AuditRead) ||
                context.User.HasClaim(SecurityClaims.Scope, ServiceScopes.ResultsRead)))
            .AddPolicy(SecurityPolicies.StationRead, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.RunControl) ||
                context.User.HasClaim(SecurityClaims.Scope, ServiceScopes.StationRead)))
            .AddPolicy(SecurityPolicies.StationDelivery, policy => policy.RequireRole(SecurityRoles.Service)
                .RequireClaim(SecurityClaims.Scope, ServiceScopes.StationDelivery))
            .AddPolicy(SecurityPolicies.StationControl, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.RunControl) ||
                context.User.HasClaim(SecurityClaims.Scope, ServiceScopes.StationControl)))
            // 2026-12-18：运行配方是操作员职责（角色矩阵），RunTrigger 从"工程师及以上"扩到 run-control 能力。
            .AddPolicy(SecurityPolicies.RunTrigger, policy => policy.RequireAssertion(context =>
                SecurityCapabilities.Satisfies(context.User.FindFirstValue(ClaimTypes.Role), SecurityCapabilities.RunControl) ||
                context.User.HasClaim(SecurityClaims.Scope, ServiceScopes.RunsRun)));
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("auth", httpContext => RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));
            options.AddPolicy("media-import", _ => RateLimitPartition.GetConcurrencyLimiter(
                partitionKey: "global-media-import",
                factory: _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = 1,
                    QueueLimit = 0
                }));
        });
        var mediaMaxBatchBytes = Math.Max(
            configuration.GetValue<long?>("MediaLibrary:MaxBatchBytes") ?? 512L * 1024 * 1024,
            configuration.GetValue<long?>("MediaLibrary:MaxImportBytes") ?? 100L * 1024 * 1024);
        services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = mediaMaxBatchBytes + 1024 * 1024);
        services.Configure<KestrelServerOptions>(options => options.Limits.MaxRequestBodySize = mediaMaxBatchBytes + 1024 * 1024);
        services.AddOpenApi(options => options
            .AddSchemaTransformer<JsonElementSchemaTransformer>()
            .AddSchemaTransformer<RequiredPropertiesSchemaTransformer>()
            .AddDocumentTransformer<StructSchemaRequiredDocumentTransformer>()
            .AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Version = VisionStudio.Abstractions.VisionStudioVersionInfo.ProductVersion;
                return Task.CompletedTask;
            }));
        services.AddSignalR();
        services.AddCors(options =>
        {
            var origins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
                ?? ["http://localhost:5173"];
            options.AddDefaultPolicy(policy => policy
                .WithOrigins(origins)
                .AllowAnyHeader()
                .AllowAnyMethod());
        });
        return services;
    }

    internal static IServiceCollection AddVisionHostedServices(this IServiceCollection services)
    {
        // Start order matters: migrate persisted metadata first, then retire runs left by a previous
        // process, then register runtime assets/plugins, start Diagnostics observation, then allow
        // Production AutoStart. Trace retention starts after the runtime is initialized.
        services.AddSingleton<InterruptedRunRecovery>(sp => new InterruptedRunRecovery(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<ILogger<InterruptedRunRecovery>>()));
        services.AddHostedService<DataRootOwnership>();
        services.AddHostedService<StorageMigrationHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<AuditEventStore>());
        services.AddHostedService<InterruptedRunRecoveryHostedService>();
        services.AddHostedService<RuntimeBootstrapHostedService>();
        services.AddHostedService<VendorProvenanceBootstrapHostedService>();
        services.AddHostedService<DiagnosticsCenterService>(sp => sp.GetRequiredService<DiagnosticsCenterService>());
        services.AddHostedService(sp => sp.GetRequiredService<ObservabilityRuntime>());
        services.AddHostedService<ProductionRuntimeHostedService>();
        services.AddHostedService<TraceRetentionHostedService>();
        services.AddHostedService<RobotTraceRetentionHostedService>();
        services.AddHostedService<StorageCapacityHostedService>();
        // P1：每日自动备份。与手工备份共用 StorageBackupService 与保留策略，启动延迟后按间隔检查。
        services.AddHostedService(provider => provider.GetRequiredService<AutoBackupService>());
        // 跨轮计数落盘：启动即恢复，之后每 5s 有变化才写（停机补写一次）。
        // 先注册具体类型再转发到 IHostedService，诊断端点才能注入它读取落盘状态。
        services.AddSingleton<RunCounterPersistence>();
        services.AddHostedService(provider => provider.GetRequiredService<RunCounterPersistence>());
        return services;
    }
}

/// <summary>
/// R10（2026-10-12 复审）：宿主侧的运行异常日志观察者。节点异常在结果路径上只保留简短消息，
/// 这里以结构化日志记录**原始异常**（完整堆栈 / InnerException）——同一失败只在此记录一次。
/// </summary>
internal sealed class VisionRunExceptionLogObserver(ILogger<VisionRunExceptionLogObserver> logger) : IVisionRunExceptionObserver
{
    public void OnRunException(VisionRunExceptionContext context, Exception exception)
        => logger.LogError(exception,
            "Workflow run {RunId} (workflow {WorkflowId} '{WorkflowName}', node {NodeId}) failed with an unhandled exception; the user-facing result carries only the concise message, the full chain is preserved here.",
            context.RunId, context.WorkflowId, context.WorkflowName, context.NodeId);
}
