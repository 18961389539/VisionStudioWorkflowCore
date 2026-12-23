using VisionStudio.Abstractions;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using System.Threading.RateLimiting;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Camera.Basler;
using VisionStudio.Camera.Hikrobot;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine;
using VisionStudio.Api.Security;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Media;
using VisionStudio.Api.Metrology;
using VisionStudio.Api.Provenance;
using VisionStudio.Api.Spc;
using VisionStudio.AI.Diagnostics;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.AI.Workflow;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Robot;
using VisionStudio.Engine.Runtime;
using VisionStudio.Engine.Scripting;

namespace VisionStudio.Api.Hosting;

public static class VisionStudioServiceRegistration
{
    /// <summary>
    /// R3-02（2026-10-13 R3 审查）：生产明文监听边界的**完整来源枚举**。
    ///
    /// 实测监听优先级（本机实验，2026-10-13，.NET 10 Kestrel）：
    ///   `Kestrel:Endpoints:*:Url` ＞ `urls`（--urls / ASPNETCORE_URLS / 配置 urls）＞ `HTTP_PORTS`/`HTTPS_PORTS`
    ///   · Kestrel 端点存在时 urls 与 HTTP_PORTS 均不生效；urls 存在时 HTTP_PORTS 不生效；
    ///   · HTTP_PORTS 只承载端口，**恒为 0.0.0.0 通配明文监听**（旧实现未枚举它）：
    ///     仅设 ASPNETCORE_HTTP_PORTS 即可让生产环境以明文远程监听启动（探针复现）；
    ///   · 缺 scheme 的 `--urls 0.0.0.0:5080` 会被 Kestrel 直接拒绝启动（无监听，无需本守卫）。
    ///
    /// 策略（fail-closed）：**任一来源**——包括被更高优先级来源压住、当前未生效的冲突来源——
    /// 出现未豁免的远程明文 HTTP 即拒绝。配置冲突属于必须显式清理的交付错误，本守卫不把安全性
    /// 押在"推断哪个来源生效"上（推断依赖框架版本行为，冲突配置本身也说明现场配置失控）。
    /// HTTPS 端点/端口是 TLS，始终合规；unix socket 等非 HTTP 监听跳过。
    /// </summary>
    /// <summary>来源枚举的实现体；internal 以便回归测试直接覆盖各来源组合（见 ListenBoundaryTests）。</summary>
    internal static IReadOnlyList<string> InsecurePlaintextListenSources(IConfiguration configuration)
    {
        var insecure = new List<string>();
        foreach (var endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
        {
            var url = endpoint["Url"];
            if (!string.IsNullOrWhiteSpace(url) && IsInsecurePlaintextHttp(url))
                insecure.Add($"Kestrel:Endpoints:{endpoint.Key}:Url={url}");
        }

        var urls = new List<string>();
        foreach (var key in new[] { "ASPNETCORE_URLS", "urls" })
        {
            var value = configuration[key];
            if (!string.IsNullOrWhiteSpace(value))
                urls.AddRange(value.Split(';', StringSplitOptions.RemoveEmptyEntries));
        }
        foreach (var url in urls.Select(x => x.Trim()).Where(x => x.Length > 0))
        {
            if (IsInsecurePlaintextHttp(url)) insecure.Add($"urls={url}");
        }

        // HTTP_PORTS / ASPNETCORE_HTTP_PORTS：端口列表无法表达 loopback（恒为通配明文）。
        foreach (var key in new[] { "HTTP_PORTS", "ASPNETCORE_HTTP_PORTS" })
        {
            var value = configuration[key];
            if (!string.IsNullOrWhiteSpace(value)) insecure.Add($"{key}={value} (binds 0.0.0.0 plaintext)");
        }
        // HTTPS_PORTS / ASPNETCORE_HTTPS_PORTS 是 TLS 端点，合规；不列入拒绝来源。
        return insecure;
    }

    /// <summary>
    /// 判定单个监听 URL 是否属"未豁免的远程明文"。
    /// 通配形式（* / + / 0.0.0.0 / [::] / 仅端口）无法用 Uri.TryCreate 解析，必须显式识别为
    /// "非 loopback"（此前这些形式被静默跳过，等于放过了真正的远程明文监听入口）。
    /// </summary>
    private static bool IsInsecurePlaintextHttp(string raw)
    {
        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false; // TLS 端点合规
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return false; // unix socket / 无 scheme（Kestrel 拒绝启动）
        var authority = raw["http://".Length..].TrimEnd('/');
        var host = authority.Split('/', 2)[0];
        if (host.StartsWith('['))
        {
            var bracketEnd = host.IndexOf(']');
            host = bracketEnd > 0 ? host[1..bracketEnd] : host;
        }
        else
        {
            host = host.Split(':', 2)[0];
        }
        if (host.Length == 0) host = "*"; // http://:5080 → 所有网卡
        return !IsLoopbackHost(host);
    }

    /// <summary>R08：loopback 判定（含 IPv6 字面量与 localhost 通配）。</summary>
    private static bool IsLoopbackHost(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
           host.Equals("127.0.0.1", StringComparison.Ordinal) ||
           host.Equals("::1", StringComparison.Ordinal) ||
           host.Equals("[::1]", StringComparison.Ordinal) ||
           host.Equals("*.localhost", StringComparison.OrdinalIgnoreCase);

    public static IServiceCollection AddVisionStudioHost(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        ValidateStartupSecurityBoundaries(configuration, environment);
        var dataRoot = VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration);
        services.AddVisionObservability(configuration);
        services.AddVisionInfrastructureAndSecurity(configuration, dataRoot);
        services.AddVisionStorageAndMaintenance(configuration, environment, dataRoot);
        services.AddVisionHardwareAndAdapters(configuration, dataRoot);
        services.AddVisionExecutionRuntime(configuration);
        services.AddVisionApplicationServices(configuration);
        services.AddVisionAi(configuration, dataRoot);
        services.AddVisionHostedServices();
        return services;
    }

    private static void ValidateStartupSecurityBoundaries(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var securityOptions = configuration.GetSection("Security").Get<SecurityOptions>() ?? new SecurityOptions();

        // 关闭认证是 fail-open 的最高级形态（2026-12-01）：Enabled=false 时认证处理器会给每个请求
        // 发 Administrator 票据，等于整站无认证。此前只有 AutoLoginAdmin 被拦截，形成不对称的缺口——
        // 把 Security:Enabled 改成 false 比 AutoLoginAdmin 更"安静"，却更彻底。
        if (environment.IsProduction() && !securityOptions.Enabled && !securityOptions.AllowDisabledInProduction)
        {
            throw new InvalidOperationException(
                "Refusing to start: Security:Enabled=false disables authentication entirely in the Production environment " +
                "(every request would be treated as Administrator). " +
                "Enable security, or set Security:AllowDisabledInProduction=true if this host is intentionally unauthenticated " +
                "(for example an isolated commissioning bench).");
        }

        // CSRF 同源基准（2026-12-01）：配置值必须可以直接用作比较基准。非法值（相对 URL、带路径、
        // 带用户信息）会让每一次带 Origin 的变更请求都被拒——必须在启动期暴露，而不是等现场点按钮。
        if (!string.IsNullOrWhiteSpace(securityOptions.PublicOrigin) &&
            (!Uri.TryCreate(securityOptions.PublicOrigin, UriKind.Absolute, out var publicOrigin) ||
             (publicOrigin.Scheme != Uri.UriSchemeHttp && publicOrigin.Scheme != Uri.UriSchemeHttps) ||
             publicOrigin.UserInfo.Length != 0 ||
             publicOrigin.AbsolutePath != "/" || publicOrigin.Query.Length != 0 || publicOrigin.Fragment.Length != 0))
        {
            throw new InvalidOperationException(
                $"Security:PublicOrigin='{securityOptions.PublicOrigin}' is not a valid origin. " +
                "Expected scheme://host[:port] with no path, query, user info or fragment (for example https://hmi.factory.local).");
        }

        // 生产环境禁止免密码管理员自动登录：开发便利开关（appsettings.json 默认 true）不得
        // 随配置继承进入现场。Production（含未显式设置 ASPNETCORE_ENVIRONMENT 的默认情形）
        // 下 AutoLoginAdmin=true 直接拒绝启动；本地开发请使用 Development 环境（run-dev.ps1）。
        if (environment.IsProduction() && securityOptions.Enabled && securityOptions.AutoLoginAdmin)
        {
            throw new InvalidOperationException(
                "Security:AutoLoginAdmin=true is not allowed in the Production environment. " +
                "Disable it in appsettings.Production.json, or run local development with ASPNETCORE_ENVIRONMENT=Development.");
        }

        // R08：网络交付边界。默认监听 loopback；把控制端口暴露到网络必须使用 HTTPS——
        // 明文 HTTP 会同时泄露账户口令与会话 cookie（Secure 无法在 HTTP 上生效）。
        // 隔离测试网络如需明文，可显式设置 Security:AllowInsecureRemoteTransport=true。
        // R3-02：来源枚举覆盖 urls / Kestrel 端点 / HTTP_PORTS（含冲突来源，fail-closed）。
        if (environment.IsProduction() && securityOptions.Enabled && !securityOptions.AllowInsecureRemoteTransport)
        {
            var insecure = InsecurePlaintextListenSources(configuration);
            if (insecure.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Refusing to start: plaintext HTTP is configured for a non-loopback address ({string.Join("; ", insecure)}). " +
                    "Account passwords and session cookies would travel unprotected (a Secure cookie cannot be set over HTTP). " +
                    "Bind to loopback (http://127.0.0.1:5080), terminate TLS in front of the host (HTTPS endpoint / trusted reverse proxy), " +
                    "or set Security:AllowInsecureRemoteTransport=true for an isolated test network. " +
                    "Remove conflicting sources instead of relying on which one would win.");
            }
        }
    }

    private static IServiceCollection AddVisionInfrastructureAndSecurity(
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
        var fileLogger = new RollingFileLoggerProvider(Path.Combine(dataRoot, "logs"));
        services.AddLogging(builder => builder.AddProvider(fileLogger));
        services.AddSingleton(fileLogger);

        services.AddProblemDetails();
        services.AddExceptionHandler<ApiExceptionHandler>();
        // 反向代理边界（2026-11-12）：解析 X-Forwarded-For/Proto，使限流分区与 Secure Cookie
        // 拿到真实客户端 IP / scheme。默认关闭，见 ReverseProxyRegistration 的说明。
        services.AddVisionStudioForwardedHeaders(configuration);
        services.Configure<SecurityOptions>(configuration.GetSection("Security"));
        services.Configure<SecurityHeadersOptions>(configuration.GetSection("SecurityHeaders"));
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
            .AddDocumentTransformer<StructSchemaRequiredDocumentTransformer>());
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

    private static IServiceCollection AddVisionStorageAndMaintenance(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.Configure<TraceRetentionOptions>(configuration.GetSection("TraceRetention"));
        services.AddOptions<ProductionTraceOptions>().Bind(configuration.GetSection("ProductionTrace"))
            .Validate(o => o.QueueCapacity is >= 1 and <= 1024 && o.MaxRawArtifactBytesPerRun > 0, "Invalid production trace queue limits.")
            .ValidateOnStart();
        services.Configure<StorageMaintenanceOptions>(configuration.GetSection("Storage"));
        services.Configure<AutoBackupOptions>(configuration.GetSection("Storage:AutoBackup"));
        services.Configure<VendorProvenanceOptions>(configuration.GetSection("VendorProvenance"));
        services.Configure<CameraAdapterOptions>(configuration.GetSection("CameraAdapters"));
        services.Configure<PluginPackageOptions>(configuration.GetSection("PluginPackages"));
        // 插件 DLL SHA-256 白名单与信任发布者共用同一数据根；安装与运行时加载读取同一份判定。
        services.AddSingleton(sp =>
        {
            var host = sp.GetRequiredService<IWebHostEnvironment>();
            var config = sp.GetRequiredService<IConfiguration>();
            var path = Path.Combine(VisionStudioDataRoot.Resolve(host.ContentRootPath, config), "plugin-trust", "allowed-assemblies.json");
            var strict = sp.GetRequiredService<IOptions<PluginPackageOptions>>().Value.RequireAssemblyAllowlist;
            return new PluginAssemblyAllowlist(path, strict);
        });

        services.AddSingleton<SqliteMetadataDatabase>();
        // 启动即完成建库/迁移，运行期连接只走已初始化的快路径。
        services.AddHostedService<SqliteMetadataDatabaseBootstrapService>();
        services.AddSingleton<VisionStudio.Api.Storage.EfCore.IVisionStudioDbFactory, VisionStudio.Api.Storage.EfCore.VisionStudioDbFactory>();
        // 结果落库：output.database 节点通过 IResultRecordStore 写 result_records 表（migration 23）。
        services.AddSingleton<IResultRecordStore>(sp => new SqliteResultRecordStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        // SPC 看板读同一张表：数据集汇总 + 数值序列，不引入第二套存储（2026-11-23）。
        services.AddSingleton<SpcSeriesReader>(sp => new SpcSeriesReader(sp.GetRequiredService<IVisionStudioDbFactory>()));
        // 计量中心（2026-12）：试验记录落 SQLite，报告从原始样本重算，不接受前端缓存作为验收证据。
        services.AddSingleton<MetrologyStudyStore>(sp => new MetrologyStudyStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<MetrologyStudyService>();

        // 跨轮计数：value.counter 通过 IRunCounterStore 记住 total/pass/fail。
        // 单例是硬要求，否则每次解析执行器都会得到一份新状态，"连续 NG"永远停在 1。
        // 2026-10-29：进程内状态由 RunCounterPersistence 每 5s 落盘到 data/runtime/counters.json，
        // 并在启动时恢复；节点侧不再有 static 兜底（没注册就显式报错）。
        services.AddSingleton<InMemoryRunCounterStore>();
        services.AddSingleton<IRunCounterStore>(provider => provider.GetRequiredService<InMemoryRunCounterStore>());
        services.AddSingleton<IDurableRunCounterStore>(sp => new SqliteDurableRunCounterStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<IRunCounterSnapshotFlusher, RunCounterSnapshotFlusher>();
        var counterWalPath = Path.Combine(dataRoot, "runtime", "counters.wal");
        services.AddSingleton(sp => new RunCounterWal(counterWalPath));
        services.AddSingleton<IRunCounterWal>(sp => sp.GetRequiredService<RunCounterWal>());
        services.AddSingleton<LegacyStorageMigrationService>(sp => new LegacyStorageMigrationService(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<IWebHostEnvironment>(),
            sp.GetRequiredService<ILogger<LegacyStorageMigrationService>>()));
        // F03：失败锁持久化到数据根——重启后仍保留，直到受控恢复入口（或人工）完成核对后解除；
        // 纯内存的旧实现重启即丢锁，半恢复的主机会在多实例资产不一致的状态下放行写入。
        // Q08：同一目录下另存两个标记——restore-transaction.json（恢复中途被终止 → 启动即锁）；
        // 与 restart-pending.json（恢复成功但未重启 → 业务 503 直到重启）。
        // Q01（2026-10-13 审查）：同时识别旧版离线 CLI 的 .visionstudio-restore-intent.json
        // （现场可能残留；与 restore-transaction.json 同一判定语义），并登记跨进程维护活跃标记
        // maintenance-active.json（Q04：与离线 CLI 的维护互斥）。
        var maintenanceDir = Path.Combine(dataRoot, ".storage-maintenance");
        services.AddSingleton(sp => new StorageMaintenanceCoordinator(
            Path.Combine(maintenanceDir, "failure-lock.json"),
            sp.GetRequiredService<ILogger<StorageMaintenanceCoordinator>>(),
            Path.Combine(maintenanceDir, "restart-pending.json"),
            Path.Combine(maintenanceDir, "restore-transaction.json"),
            Path.Combine(dataRoot, ".visionstudio-restore-intent.json"),
            Path.Combine(maintenanceDir, "maintenance-active.json")));
        services.AddSingleton<StorageCapacityService>();
        services.AddSingleton<StorageBackupService>();
        services.AddSingleton<AutoBackupService>();
        return services;
    }

    private static IServiceCollection AddVisionHardwareAndAdapters(
        this IServiceCollection services,
        IConfiguration configuration,
        string dataRoot)
    {
        services.AddSingleton<CameraManager>();
        services.AddSingleton(_ =>
        {
            var manager = new LightControllerManager();
            manager.Register(new SimulatedLightController("light-sim-1", "Simulated 4-CH LED Controller", channelCount: 4));
            return manager;
        });
        services.AddSingleton(_ =>
        {
            var registry = new OpticalActuatorRegistry();
            registry.RegisterFocus(new SimulatedFocusActuatorDevice("focus-sim-1", "Simulated Motorized Focus Lens"));
            registry.RegisterPolarizer(new SimulatedPolarizerDevice("polarizer-sim-1", "Simulated Motorized Polarizer"));
            return registry;
        });
        services.AddSingleton<VisionStudio.Api.Optical.OpticalDebugSessionService>();
        services.AddSingleton<VisionStudio.Api.Optical.OpticalTuningOptimizer>();
        services.AddSingleton<VisionStudio.Api.Operations.FailureAnalysisCenterService>();
        services.AddSingleton<VisionStudio.Api.Operations.AcceptanceReportService>();
        services.AddSingleton<CameraFeatureProfileStore>(sp => new CameraFeatureProfileStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        var cameraAdapters = configuration.GetSection("CameraAdapters").Get<CameraAdapterOptions>() ?? new CameraAdapterOptions();
        services.AddSingleton(_ => new BaslerPylonCameraAdapterProvider(cameraAdapters.BaslerAssemblyPath));
        services.AddSingleton(_ => new HikrobotMvsCameraAdapterProvider(cameraAdapters.HikrobotAssemblyPath));
        services.AddSingleton<ICameraAdapterProvider>(sp => sp.GetRequiredService<BaslerPylonCameraAdapterProvider>());
        services.AddSingleton<ICameraAdapterProvider>(sp => sp.GetRequiredService<HikrobotMvsCameraAdapterProvider>());
        services.AddSingleton<ICameraActionCommandProvider>(sp => sp.GetRequiredService<BaslerPylonCameraAdapterProvider>());
        services.AddSingleton<ICameraActionCommandProvider>(sp => sp.GetRequiredService<HikrobotMvsCameraAdapterProvider>());
        services.AddSingleton<CameraSynchronizationGroupStore>(sp => new CameraSynchronizationGroupStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<CameraSynchronizationRunStore>(sp => new CameraSynchronizationRunStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<CameraSynchronizationCommissioningStore>(sp => new CameraSynchronizationCommissioningStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<CameraSynchronizationService>();
        services.AddSingleton<CameraSynchronizationCommissioningService>();
        services.AddSingleton<GigENetworkDiagnosticsService>();
        services.AddSingleton<ISynchronizedFrameSetService>(sp => sp.GetRequiredService<CameraSynchronizationService>());
        services.AddSingleton<MediaLibraryService>();
        services.AddSingleton(_ => new HardwareProvenanceStore(Path.Combine(dataRoot, "provenance")));
        services.AddSingleton<VendorProvenanceProbeRegistry>();
        services.AddSingleton<HardwareProvenanceService>();
        services.Configure<RobotTraceRetentionOptions>(configuration.GetSection("RobotTraceRetention"));
        services.AddSingleton<RobotCommandTraceStore>();
        services.AddSingleton<IRobotCommandObserver>(sp => sp.GetRequiredService<RobotCommandTraceStore>());
        services.AddSingleton<RobotManager>();
        services.AddSingleton<DeviceManager>();
        services.AddSingleton<FileDeviceResultSequenceStore>();
        services.AddSingleton<IDeviceResultSequenceStore>(sp => sp.GetRequiredService<FileDeviceResultSequenceStore>());
        services.AddSingleton<StationHandshakeService>();

        services.AddSingleton<IAssetHealthProvider, CameraAssetHealthProvider>();
        services.AddSingleton<IAssetHealthProvider, DeviceAssetHealthProvider>();
        services.AddSingleton<IAssetHealthProvider, RobotAssetHealthProvider>();
        services.AddSingleton<DiagnosticsCenterService>();
        services.AddSingleton<DiagnosticBundleService>();
        services.AddSingleton<FieldDiagnosticPackageService>();
        services.AddSingleton(_ => new DeviceProfileStore(Path.Combine(dataRoot, "devices")));

        var tcpSimulatorPort = configuration.GetValue("RobotTcpSimulator:Port", 40501);
        services.AddSingleton(_ => new TcpRobotSimulatorServer(tcpSimulatorPort));

        // 离线回放读盘授权：默认可读数据根与媒体库根，现场如需额外根目录用 VisionStudio:ReplayInputRoots 显式放开。
        services.AddSingleton<IReplayInputResolver>(provider =>
            new ConfiguredReplayInputResolver(configuration, provider.GetRequiredService<IWebHostEnvironment>()));

        // R02：租约接管必须由设备层活动状态判定（TTL 到期不是"设备可用"的证据）。
        services.AddSingleton<IDeviceActivityProbe, DeviceActivityProbe>();
        services.AddSingleton(sp => new DeviceLeaseRegistry(
            timeProvider: null,
            probe: sp.GetRequiredService<IDeviceActivityProbe>()));
        // A02：设备/机器人/相机的真实命令派发边界共用租约注册表作为所有权闸门——
        // 失去所有权（换代/撤销）的旧执行在派发前被拒绝。惰性解析打破
        // "管理器 → 闸门 → 注册表 → 活动探针 → 管理器" 的构造环。
        services.AddSingleton<IDeviceCommandOwnershipGate>(sp =>
            new LazyDeviceCommandOwnershipGate(() => sp.GetRequiredService<DeviceLeaseRegistry>()));
        // device.tcpRequest 的长连接池按 endpoint 复用连接；跨节点实例共享同一端点连接。
        services.AddSingleton<ITcpRequestConnectionPool, TcpRequestConnectionPool>();
        return services;
    }

    private static IServiceCollection AddVisionExecutionRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddWorkflow();
        services.AddWorkflowDSL();
        services.AddSingleton<VisionNodeRegistry>();
        services.AddBuiltInNodeExecutors();
        services.Configure<PluginWorkerOptions>(configuration.GetSection("PluginWorkers"));
        services.AddSingleton<PluginWorkerSupervisor>();
        services.Configure<ScriptWorkerOptions>(configuration.GetSection("ScriptWorkers"));
        services.AddSingleton<ScriptWorkerSupervisor>();
        services.AddSingleton<FileScriptApprovalStore>();
        services.AddSingleton<IScriptApprovalStore>(provider => provider.GetRequiredService<FileScriptApprovalStore>());
        services.AddSingleton<FileNotificationCredentialStore>();
        services.AddSingleton<INotificationCredentialStore>(provider => provider.GetRequiredService<FileNotificationCredentialStore>());
        services.AddSingleton<InProcessScriptExecutionBackend>();
        services.AddSingleton<IScriptExecutionBackend>(provider =>
        {
            var mode = provider.GetRequiredService<IOptions<ScriptWorkerOptions>>().Value.IsolationMode;
            return mode == ScriptIsolationMode.WorkerProcess
                ? provider.GetRequiredService<ScriptWorkerSupervisor>()
                : provider.GetRequiredService<InProcessScriptExecutionBackend>();
        });
        services.AddSingleton<PluginBenchmarkStore>(sp => new PluginBenchmarkStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<RuntimeWorkloadGate>();
        services.AddSingleton<PluginPerformanceBenchmarkService>();
        services.AddSingleton<PluginManager>();
        services.AddSingleton<PluginPackageService>();

        // 节点超时上限（Pipeline:NodeTimeoutMaxMs）。缺省沿用 600s；显式配置但越界时**启动即失败**：
        // 静默回落会让现场以为"已经调大了"，实际节点照样被 600s 砍掉；而放任调到天文数字
        // 又等于关掉看门狗（卡住的节点永不报错，节拍慢慢烂掉）。两种误解都比一条启动错误昂贵。
        if (configuration.GetValue<int?>("Pipeline:NodeTimeoutMaxMs") is { } nodeTimeoutCeiling
            && !NodeTimeoutPolicy.TryConfigureCeiling(nodeTimeoutCeiling, out var ceilingError))
        {
            throw new InvalidOperationException(
                $"Configuration 'Pipeline:NodeTimeoutMaxMs' is invalid. {ceilingError}");
        }

        // 每节点耗时统计：给 __timeoutMs 选值提供数据，由 dispatcher 自动注入。
        services.AddSingleton<NodeDurationStatistics>();
        // 节点级 span 的进程内消费者（2026-11-12）：EngineTelemetry 只产生 Activity，
        // 没有监听者时 StartActivity 返回 null，等于整层在产线上恒为空。单例在这里注册监听，
        // 容器释放时摘除；诊断端点与诊断包都从它取"单次执行"事实（分位数仍在 NodeDurationStatistics）。
        // 显式工厂而不是 AddSingleton<NodeSpanBuffer>()：容器里有一个内置的 ActivitySource
        // （名字是 Microsoft.AspNetCore），构造函数推断会把它注入进来，导致只监听 HTTP span。
        // NodeSpanSource 包装让这种注入在类型上不可能，这里再钉一次注册方式。
        services.AddSingleton(_ => new NodeSpanBuffer());
        // 必须由宿主启动时解析一次：单例是惰性的，只 AddSingleton 不 AddHostedService 的话，
        // 监听器要等到第一个诊断请求才注册，之前的 span 全部丢失（真后端冒烟抓到的坑）。
        services.AddHostedService<NodeSpanTelemetryHostedService>();
        services.AddSingleton<ObservabilityRuntime>();
        services.AddSingleton<FieldObservabilityService>();

        // 设备监视推送（2026-11-12）：单例保存订阅数，后台每秒采集一次描述符，
        // 内容变化才广播。没有订阅者时不做序列化。
        services.AddSingleton<MonitorSubscriptions>();
        services.AddSingleton<MonitorSnapshotReader>();
        services.AddHostedService<MonitorBroadcastService>();
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddSingleton(sp => new WorkflowPlanCache(
            sp.GetRequiredService<VisionWorkflowCompiler>(),
            sp.GetRequiredService<WorkflowCore.Interface.IDefinitionLoader>(),
            sp.GetRequiredService<WorkflowCore.Interface.IWorkflowRegistry>(),
            sp.GetRequiredService<VisionNodeRegistry>(),
            configuration.GetValue("WorkflowPlanCache:Capacity", 128)));
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();
        // 通用循环（flow.while / flow.repeat / flow.break）的迭代步：由编译器生成，需可被 DI 解析。
        services.AddTransient<VisionLoopStep>();
        services.AddTransient<VisionForEachCompletionStep>();
        // R10：统一运行边界的原始异常日志观察者——用户侧结果只保留简洁诊断，日志保留完整异常链。
        services.AddSingleton<IVisionRunExceptionObserver, VisionRunExceptionLogObserver>();
        services.AddTransient<WorkflowCoreVisionRunner>();
        services.AddTransient<ModuleAwareVisionWorkflowRunner>();
        services.AddTransient<IVisionWorkflowRunner>(sp => sp.GetRequiredService<ModuleAwareVisionWorkflowRunner>());
        services.AddSingleton<WorkflowDebugSessionService>();
        services.AddSingleton<DebugSessionService>();
        return services;
    }

    private static IServiceCollection AddVisionApplicationServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddSingleton<RunStore>();
        services.AddSingleton<WorkflowStore>();
        services.AddSingleton<UpgradeCompatibilityService>();
        services.AddSingleton<RecipeParameterStore>(sp => new RecipeParameterStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<JobStore>(sp => new JobStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<RecipeParameterStore>()));
        services.AddSingleton<ProductRecipeStore>(sp => new ProductRecipeStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<JobStore>()));
        services.AddSingleton<WorkflowModuleStore>(sp => new WorkflowModuleStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<WorkflowModuleExpander>();
        services.AddSingleton<WorkflowModuleAuthoringService>();
        services.AddSingleton<RuntimeDependencyManifestService>();
        services.AddSingleton<TraceabilityStore>(sp => new TraceabilityStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<IWebHostEnvironment>(),
            sp.GetRequiredService<IOptionsMonitor<TraceRetentionOptions>>(),
            sp.GetRequiredService<StorageCapacityService>(),
            sp.GetRequiredService<StorageMaintenanceCoordinator>()));
        services.AddSingleton<RunTraceRecorder>();
        services.AddSingleton<RunObservabilityService>(sp => new RunObservabilityService(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<TraceabilityStore>()));
        services.AddSingleton<TraceAnalysisService>(sp => new TraceAnalysisService(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<TraceabilityStore>(),
            sp.GetRequiredService<RunObservabilityService>()));
        services.AddSingleton<InvestigationCaseService>(sp => new InvestigationCaseService(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<TraceabilityStore>(),
            sp.GetRequiredService<TraceAnalysisService>()));
        services.AddSingleton<OfflineReplayService>();
        services.AddSingleton<DatasetValidationStore>(sp => new DatasetValidationStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<TraceabilityStore>(),
            sp.GetRequiredService<MediaLibraryService>()));
        services.AddSingleton<DatasetValidationService>();
        services.AddSingleton<ModelPackageService>();
        services.AddSingleton<ParameterTuningService>();
        services.AddSingleton<AlarmStore>(sp => new AlarmStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<IWebHostEnvironment>(),
            sp.GetRequiredService<ILogger<AlarmStore>>()));
        services.AddSingleton<ProductionRuntimeConfigStore>();
        services.AddSingleton<OperatorLayoutStore>();
        services.AddSingleton<OperatorHandoffNoteStore>(sp =>
            new OperatorHandoffNoteStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<RecipeRolloutService>(sp => new RecipeRolloutService(
            sp.GetRequiredService<IOptions<ProductionFleetOptions>>(),
            sp.GetRequiredService<JobStore>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddOptions<ProductionFleetOptions>().Bind(configuration.GetSection("ProductionFleet"))
            .Validate(options => options.IsValid(), "ProductionFleet requires unique station IDs, valid station URLs, read tokens and complete version targets.")
            .ValidateOnStart();
        services.AddSingleton(TimeProvider.System);
        services.AddHttpClient(ProductionFleet.HttpClientName, client => client.MaxResponseContentBufferSize = 16 * 1024)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
        services.AddSingleton<ProductionFleet>();
        services.AddHostedService(sp => sp.GetRequiredService<ProductionFleet>());
        services.AddSingleton<ProductionPtpDriftGuardService>();
        services.AddSingleton<ProductionSynchronizationHealthGuardService>();
        // F01/F02：设备动作安全状态的持久化（副作用故障标记 + 锁定清单跨重启保留）。
        services.AddSingleton<DeviceActionSafetyStore>();
        // R01：手动/临时运行的动作意图（独立文件）与统一动作授权闸门。
        services.AddSingleton<ManualActionIntentStore>();
        services.AddSingleton<DeviceActionAuthorizationService>();
        services.AddSingleton<ProductionRuntimeService>();
        services.AddSingleton<ProductionOperatorConsoleService>();
        services.AddSingleton<CalibrationWorkspaceService>();
        services.AddSingleton<CameraIntrinsicAssetStore>(sp => new CameraIntrinsicAssetStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<HandEyeCalibrationAssetStore>(sp => new HandEyeCalibrationAssetStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<HandEye3DCalibrationAssetStore>(sp => new HandEye3DCalibrationAssetStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<AssetStore>(sp => new AssetStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<ShapeModelAssetStore>();
        services.AddSingleton<TemplateAssetStore>();
        services.AddSingleton<ShapeModelAssetExtraction>();
        services.AddSingleton<ShapeModelAssetGc>(sp => new ShapeModelAssetGc(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<WorkflowStore>()));
        services.AddSingleton<ShapeModelAssetPackageService>();
        services.AddSingleton<VisionStudio.Abstractions.IModelAssetSource, ShapeModelAssetSource>();
        services.AddSingleton<CalibrationWizardSolvers>();
        services.AddSingleton<CalibrationWizardAssetStores>();
        services.AddSingleton<CalibrationWizardService>();
        services.AddSingleton<CalibrationAssetStore>(sp => new CalibrationAssetStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<CalibrationWorkspaceService>()));
        services.AddSingleton<ICalibrationPointProvider, VirtualCalibrationPointProvider>();
        return services;
    }

    /// <summary>
    /// AI 视觉调试助手（第 6 项）：默认本地规则引擎 + 可选本地/云端 OpenAI 兼容模型。
    /// AI 模块全部按需解析，离线不影响原有生产功能。
    /// </summary>
    private static IServiceCollection AddVisionAi(
        this IServiceCollection services,
        IConfiguration configuration,
        string dataRoot)
    {
        services.AddHttpClient("ai", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton(sp =>
        {
            var options = configuration.GetSection("Ai").Get<AiProviderOptions>() ?? new AiProviderOptions();
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("ai");
            return new AiProviderRegistry(options, httpClient);
        });
        var maxRecords = configuration.GetValue("Ai:Knowledge:MaxSuggestionRecords", 500);
        services.AddSingleton(_ => new AiSuggestionStore(
            Path.Combine(dataRoot, "ai", "suggestions.json"), maxRecords));
        services.AddSingleton<DiagnosticNarrator>();
        services.AddSingleton(_ => new NodeTuningAdvisorRegistry());
        services.AddSingleton<NaturalLanguageWorkflowBuilder>();
        services.AddSingleton<VisionStudio.Api.AI.AiAssistantService>();
        services.AddSingleton(_ => new VisionStudio.Api.AI.SolutionProposalStore(
            Path.Combine(dataRoot, "ai", "solutions")));
        services.AddSingleton<VisionStudio.Api.AI.SolutionProposalSessionService>();
        services.AddSingleton(_ => new VisionStudio.Optimization.OptimizationHistoryStore(
            Path.Combine(dataRoot, "optimization"),
            configuration.GetValue("Ai:Optimization:MaxSessionRecords", 200)));
        services.AddSingleton<OptimizationSessionService>();
        services.AddSingleton<VisionStudio.AI.RootCause.RootCauseAnalysisService>();
        services.AddSingleton<VisionStudio.Api.Diagnostics.VisionSystemHealthMonitor>();
        services.AddSingleton<VisionStudio.Api.Shadow.ShadowDisagreementStore>();
        services.AddSingleton<VisionStudio.Api.Shadow.ShadowRunService>();
        return services;
    }

    private static IServiceCollection AddVisionHostedServices(this IServiceCollection services)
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
