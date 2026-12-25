using System.Security.Claims;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Plugin;

public static class PluginEndpoints
{
    public static IEndpointRouteBuilder MapPluginEndpoints(this IEndpointRouteBuilder app)
    {
        MapPluginRegistryEndpoints(app);
        MapPluginPackageEndpoints(app);
        MapPluginBenchmarkEndpoints(app);
        MapPluginWorkerEndpoints(app);
        MapScriptWorkerEndpoints(app);
        return app;
    }

    public static void MapPluginRegistryEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/plugins", (PluginApplicationService service) =>
            Results.Ok(service.ListPlugins()))
            .Produces<IReadOnlyList<PluginLoadInfo>>();

        app.MapGet("/api/plugins/sdk", (PluginApplicationService service) =>
            Results.Ok(service.GetSdkInfo()))
            .Produces<PluginSdkInfo>();

        app.MapPost("/api/plugins/rescan", (PluginApplicationService service) =>
            Results.Ok(service.RescanPlugins()))
            .RequireEngineer(PluginAudit.Rescan)
            .Produces<PluginRescanResult>();
    }

    public static void MapPluginPackageEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/plugin-packages", (PluginApplicationService service) =>
            Results.Ok(service.ListPackages()))
            .Produces<IReadOnlyList<PluginPackageVersionInfo>>();

        app.MapGet("/api/plugin-publishers", (PluginApplicationService service) =>
            Results.Ok(service.ListTrustedPublishers()))
            .Produces<IReadOnlyList<TrustedPluginPublisher>>();

        app.MapPost("/api/plugin-packages/preflight", async (
            HttpRequest request,
            PluginApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.PreflightPackageAsync(request, ct)))
            .Produces<PluginPackagePreflightResult>()
            .RequireEngineer(PluginAudit.PackagePreflight);

        app.MapPost("/api/plugin-packages/install", async (
            HttpRequest request,
            HttpContext http,
            ClaimsPrincipal user,
            PluginApplicationService service,
            CancellationToken ct) =>
        {
            var installer = user.Identity?.Name;
            if (string.IsNullOrWhiteSpace(installer))
                return Results.Problem("Installer identity is required.", statusCode: StatusCodes.Status401Unauthorized);
            return Results.Ok(await service.InstallPackageAsync(request, http, installer, ct));
        }).Produces<PluginPackageInstallResult>()
          .RequireAdministrator(PluginAudit.PackageInstall)
          .WithCriticalAction(CriticalActionCatalog.PluginInstall)
          .WithIdempotency();

        app.MapPost("/api/plugin-packages/{id}/versions/{version}/select", (
            string id,
            string version,
            PluginApplicationService service) =>
            Results.Ok(service.SelectPackageVersion(id, version)))
            .Produces<PluginPackageSelectionResult>()
            .RequireAdministrator(PluginAudit.PackageSelectVersion)
            .WithCriticalAction(CriticalActionCatalog.PluginInstall)
            .WithIdempotency();

        app.MapPost("/api/plugin-packages/{id}/rollback", (
            string id,
            PluginRollbackRequest request,
            PluginApplicationService service) =>
            Results.Ok(service.RollbackPackage(id, request.TargetVersion)))
            .Produces<PluginPackageSelectionResult>()
            .RequireAdministrator(PluginAudit.PackageRollback)
            .WithCriticalAction(CriticalActionCatalog.PluginInstall)
            .WithIdempotency();

        app.MapDelete("/api/plugin-packages/{id}/versions/{version}", (
            string id,
            string version,
            PluginApplicationService service) =>
        {
            service.RemovePackageVersion(id, version);
            return Results.NoContent();
        }).RequireAdministrator(PluginAudit.PackageRemoveVersion)
          .WithCriticalAction(CriticalActionCatalog.PluginInstall);

        app.MapPost("/api/plugin-publishers/trust", async (
            HttpRequest request,
            PluginApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.TrustPublisherAsync(request, ct)))
            .Produces<TrustedPluginPublisher>()
            .RequireAdministrator(PluginAudit.PublisherTrust)
            .WithCriticalAction(CriticalActionCatalog.SecurityConfig);

        app.MapDelete("/api/plugin-publishers/{thumbprint}", (
            string thumbprint,
            PluginApplicationService service) =>
        {
            service.RemoveTrustedPublisher(thumbprint);
            return Results.NoContent();
        }).RequireAdministrator(PluginAudit.PublisherUntrust)
          .WithCriticalAction(CriticalActionCatalog.SecurityConfig);

        app.MapGet("/api/plugin-assembly-allowlist", (PluginApplicationService service) =>
            Results.Ok(service.ListAllowlist()))
            .Produces<IReadOnlyList<PluginAssemblyAllowEntry>>()
            .RequireAdministrator(PluginAudit.AllowlistRead);

        app.MapPost("/api/plugin-assembly-allowlist", (
            PluginAssemblyAllowRequest request,
            ClaimsPrincipal user,
            PluginApplicationService service) =>
        {
            var actor = user.Identity?.Name;
            if (string.IsNullOrWhiteSpace(actor))
                return Results.Problem("Operator identity is required.", statusCode: StatusCodes.Status401Unauthorized);
            try { return Results.Ok(service.AllowAssembly(request, actor)); }
            catch (InvalidOperationException ex) { return Results.BadRequest(ex.Message); }
        }).Produces<PluginAssemblyAllowEntry>()
          .Produces(StatusCodes.Status400BadRequest)
          .RequireAdministrator(PluginAudit.AllowlistAllow)
          .WithCriticalAction(CriticalActionCatalog.SecurityConfig);

        app.MapDelete("/api/plugin-assembly-allowlist/{pluginId}/{assemblySha256}", (
            string pluginId,
            string assemblySha256,
            string? version,
            PluginApplicationService service) =>
            service.RevokeAllowlistEntry(pluginId, version, assemblySha256) ? Results.NoContent() : Results.NotFound())
            .RequireAdministrator(PluginAudit.AllowlistRevoke)
            .WithCriticalAction(CriticalActionCatalog.SecurityConfig);
    }

    public static void MapPluginBenchmarkEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/plugin-benchmarks", async (
            string? pluginId,
            PluginApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListBenchmarksAsync(pluginId, ct)))
            .Produces<IReadOnlyList<PluginBenchmarkRun>>()
            .RequireAuthorization(PluginAuthorization.BenchmarkReadPolicy);

        app.MapPost("/api/plugin-benchmarks", async (
            StartPluginBenchmarkRequest request,
            PluginApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.StartBenchmarkAsync(request, ct)))
            .Produces<PluginBenchmarkRun>()
            .RequireEngineer(PluginAudit.BenchmarkStart);

        app.MapGet("/api/plugin-benchmarks/{runId}", async (
            string runId,
            PluginApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetBenchmarkAsync(runId, ct)))
            .Produces<PluginBenchmarkRun>()
            .RequireAuthorization(PluginAuthorization.BenchmarkReadPolicy);

        app.MapGet("/api/plugin-benchmarks/{runId}/ci-spec", async (
            string runId,
            PluginApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetBenchmarkCiSpecAsync(runId, ct)))
            .Produces<PluginBenchmarkCiSpec>()
            .RequireAuthorization(PluginAuthorization.BenchmarkReadPolicy);

        app.MapPost("/api/plugin-benchmarks/{runId}/cancel", async (
            string runId,
            PluginApplicationService service,
            CancellationToken ct) =>
        {
            await service.CancelBenchmarkAsync(runId, ct);
            return Results.Accepted();
        }).RequireEngineer(PluginAudit.BenchmarkCancel);
    }

    public static void MapPluginWorkerEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/plugin-workers", (PluginApplicationService service) =>
            Results.Ok(service.ListPluginWorkers()))
            .Produces<IReadOnlyList<PluginWorkerStatus>>();

        app.MapGet("/api/plugin-workers/performance", (PluginApplicationService service) =>
            Results.Ok(service.ListPluginWorkerPerformance()))
            .Produces<IReadOnlyList<PluginWorkerPerformanceProfile>>();

        app.MapPost("/api/plugin-workers/{pluginId}/restart", async (
            string pluginId,
            PluginApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.RestartPluginWorkerAsync(pluginId, ct)))
            .Produces<PluginWorkerStatus>()
            .RequireEngineer(PluginAudit.WorkerRestart);

        app.MapPost("/api/plugin-workers/{pluginId}/performance/reset", (
            string pluginId,
            PluginApplicationService service) =>
            Results.Ok(service.ResetPluginWorkerPerformance(pluginId)))
            .Produces<PluginWorkerPerformanceProfile>()
            .RequireEngineer(PluginAudit.WorkerPerformanceReset);
    }

    public static void MapScriptWorkerEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/script-workers", (PluginApplicationService service) =>
            Results.Ok(service.GetScriptWorkerStatus()))
            .Produces<PluginWorkerStatus>()
            .RequireEngineer(PluginAudit.ScriptWorkerStatus);

        app.MapPost("/api/script-workers/restart", async (
            PluginApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.RestartScriptWorkerAsync(ct)))
            .Produces<PluginWorkerStatus>()
            .RequireEngineer(PluginAudit.ScriptWorkerRestart);
    }
}
