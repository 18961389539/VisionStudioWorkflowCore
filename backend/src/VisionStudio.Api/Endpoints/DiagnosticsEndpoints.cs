using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Hosting;
using VisionStudio.Api.Security;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Endpoints;

public static class DiagnosticsEndpoints
{
    /// <summary>
    /// 诊断读接口。
    ///
    /// 2026-10-29：这四个端点此前完全没有授权要求。认证处理器在 <c>Security:Enabled=true</c> 时
    /// 对无 token 请求返回 <c>NoResult</c>，所以"没要求授权"等于"匿名可读"——资产状态、事件流、
    /// 快照文件路径和错误原文都会泄露给任何能访问端口的人。同域的 SignalR 通道
    /// （/hubs/diagnostics）却要求授权，camera-sync 的两个 *-diagnostics 端点也都是 Operator 级，
    /// 这里是同一功能域里唯一的缺口。现统一到 Operator，与通道保持一致。
    /// </summary>
    public static IEndpointRouteBuilder MapDiagnosticsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/diagnostics/summary", (DiagnosticsCenterService diagnostics) => Results.Ok(diagnostics.Summary()))
            .RequireOperator("diagnostics.summary", "diagnostics").Produces<DiagnosticsSummary>();

        app.MapGet("/api/diagnostics/vision-health", (VisionSystemHealthMonitor health) =>
            Results.Ok(health.Evaluate()))
            .RequireOperator("diagnostics.vision_health", "diagnostics")
            .Produces<VisionSystemHealthDashboard>();

        app.MapPost("/api/diagnostics/vision-health/evaluate", (VisionHealthEvaluationRequest request, VisionSystemHealthMonitor health) =>
            Results.Ok(health.Evaluate(request)))
            .RequireOperator("diagnostics.vision_health.evaluate", "diagnostics")
            .Produces<VisionSystemHealthDashboard>();

        app.MapGet("/api/diagnostics/assets", (DiagnosticsCenterService diagnostics) => Results.Ok(diagnostics.Assets()))
            .RequireOperator("diagnostics.assets", "diagnostics").Produces<IReadOnlyList<AssetHealthSnapshot>>();

        app.MapGet("/api/diagnostics/events", (int? take, AssetKind? kind, string? assetId, DiagnosticsCenterService diagnostics) =>
            Results.Ok(diagnostics.Events(take ?? 200, kind, assetId)))
            .RequireOperator("diagnostics.events", "diagnostics").Produces<IReadOnlyList<AssetEventEnvelope>>();

        // 跨轮计数器落盘状态：计数在内存里累加、磁盘副本可能落后。Degraded=true 时
        // 界面应提示"班次统计未落盘"，否则现场只会在重启后看到数字倒退。
        // Produces<T> 是必要的：Minimal API 的 Results.Ok(obj) 推导不出 schema，
        // 缺了它 openapi.json 里这个端点只有 "200 OK"，前端生成不出返回类型。
        app.MapGet("/api/diagnostics/run-counters", (RunCounterPersistence persistence) =>
            Results.Ok(persistence.Status()))
            .Produces<RunCounterPersistenceStatus>()
            .RequireOperator("diagnostics.run-counters", "diagnostics");

        // 每节点耗时分位数。存在的唯一理由是回答"__timeoutMs 该填多少"——
        // 没有这组数据，工程师只能凭感觉填：填小了两周后偶发停机，填大了等于没有保护。
        app.MapGet("/api/diagnostics/node-durations", (NodeDurationStatistics statistics) =>
            Results.Ok(statistics.Snapshot()))
            .Produces<IReadOnlyList<NodeDurationStatistic>>()
            .RequireOperator("diagnostics.node-durations", "diagnostics");

        // 单次执行事实（2026-11-12）：分位数回答"这个节点平时多慢"，回答不了"刚才那一次为什么慢"。
        // 数据来自 NodeSpanBuffer（EngineTelemetry 的进程内消费者），重启清零，Overwritten>0 表示
        // Recent 只是环形缓冲里剩下的部分，不是全量。
        app.MapGet("/api/diagnostics/node-spans", (int? recent, NodeSpanBuffer spans) =>
            Results.Ok(spans.Snapshot(Math.Clamp(recent ?? 64, 0, 512))))
            .Produces<NodeSpanSnapshot>()
            .RequireOperator("diagnostics.node-spans", "diagnostics");

        app.MapGet("/api/diagnostics/deployment-preflight", (bool? probeBrowserVersion, string? ntpServer, DeploymentPreflightService preflight) =>
            Results.Ok(preflight.Run(probeBrowserVersion ?? false, ntpServer)))
            .Produces<VisionStudio.Abstractions.DeploymentPreflightReport>()
            .RequireOperator("diagnostics.deployment_preflight", "diagnostics");

        // 一键诊断包（2026-11-12）：现场排障不再要求"把整个数据根拷回来"。管理员专属——
        // 包含审计尾部与日志尾部，里面会出现用户名、路径和设备地址。
        app.MapGet("/api/diagnostics/bundle", async (DiagnosticBundleService bundle, CancellationToken ct) =>
        {
            var bytes = await bundle.CreateAsync(ct);
            return Results.File(bytes, "application/zip", $"visionstudio-diagnostics-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");
        }).RequireAdministrator("diagnostics.bundle", "diagnostics");

        // 一键现场诊断包（任务 16）：按用户指定结构导出判定/图片/测量/报警的同周期证据。
        // 管理员专属——即使脱敏开启，包里仍含节点参数与健康计数；关闭脱敏后还会含设备标识与路径。
        app.MapPost("/api/diagnostics/field-package", async (
            FieldDiagnosticPackageRequest? request, FieldDiagnosticPackageService package, CancellationToken ct) =>
        {
            var (bytes, _) = await package.CreateAsync(request, ct);
            return Results.File(bytes, "application/zip", $"VisionStudio-Diagnostic-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");
        }).RequireAdministrator("diagnostics.field-package", "diagnostics").Produces<byte[]>();

        app.MapPost("/api/diagnostics/repro-package", async (
            FieldReproPackageRequest? request, FieldReproPackageService repro, CancellationToken ct) =>
        {
            var (bytes, runId) = await repro.CreateAsync(request, ct);
            return Results.File(bytes, "application/zip", $"VisionStudio-Repro-{runId}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");
        }).RequireAdministrator("diagnostics.repro_package", "diagnostics")
            .WithAudit("diagnostics.repro_package", "diagnostics")
            .Produces<byte[]>();

        app.MapGet("/api/diagnostics/log-level", (VisionStudio.Api.Infrastructure.RollingFileLoggerProvider logs) =>
            Results.Ok(logs.GetConfiguration()))
            .Produces<VisionStudio.Api.Infrastructure.LogLevelConfiguration>()
            .RequireOperator("diagnostics.log_level.read", "diagnostics");

        app.MapPut("/api/diagnostics/log-level", (
            VisionStudio.Api.Infrastructure.UpdateLogLevelRequest request,
            VisionStudio.Api.Infrastructure.RollingFileLoggerProvider logs) =>
            Results.Ok(logs.UpdateConfiguration(request)))
            .Produces<VisionStudio.Api.Infrastructure.LogLevelConfiguration>()
            .RequireAdministrator("diagnostics.log_level.update", "diagnostics")
            .WithAudit("diagnostics.log_level.update", "diagnostics");

        return app;
    }
}
