using VisionStudio.Abstractions;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Hosting;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Modules.Diagnostics;

public static class DiagnosticsEndpoints
{
    public static IEndpointRouteBuilder MapDiagnosticsRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/diagnostics/summary", (DiagnosticsApplicationService service) =>
            Results.Ok(service.GetSummary()))
            .RequireOperator(DiagnosticsAudit.Summary).Produces<DiagnosticsSummary>();

        app.MapGet("/api/diagnostics/vision-health", (DiagnosticsApplicationService service) =>
            Results.Ok(service.EvaluateVisionHealth()))
            .RequireOperator(DiagnosticsAudit.VisionHealth).Produces<VisionSystemHealthDashboard>();

        app.MapPost("/api/diagnostics/vision-health/evaluate", (VisionHealthEvaluationRequest request, DiagnosticsApplicationService service) =>
            Results.Ok(service.EvaluateVisionHealth(request)))
            .RequireOperator(DiagnosticsAudit.VisionHealthEvaluate).Produces<VisionSystemHealthDashboard>();

        app.MapGet("/api/diagnostics/assets", (DiagnosticsApplicationService service) =>
            Results.Ok(service.GetAssets()))
            .RequireOperator(DiagnosticsAudit.Assets).Produces<IReadOnlyList<AssetHealthSnapshot>>();

        app.MapGet("/api/diagnostics/events", (int? take, AssetKind? kind, string? assetId, DiagnosticsApplicationService service) =>
            Results.Ok(service.GetEvents(take, kind, assetId)))
            .RequireOperator(DiagnosticsAudit.Events).Produces<IReadOnlyList<AssetEventEnvelope>>();

        app.MapGet("/api/diagnostics/run-counters", (DiagnosticsApplicationService service) =>
            Results.Ok(service.GetRunCounters()))
            .Produces<RunCounterPersistenceStatus>().RequireOperator(DiagnosticsAudit.RunCounters);

        app.MapGet("/api/diagnostics/node-durations", (DiagnosticsApplicationService service) =>
            Results.Ok(service.GetNodeDurations()))
            .Produces<IReadOnlyList<NodeDurationStatistic>>().RequireOperator(DiagnosticsAudit.NodeDurations);

        app.MapGet("/api/diagnostics/node-spans", (int? recent, DiagnosticsApplicationService service) =>
            Results.Ok(service.GetNodeSpans(recent)))
            .Produces<NodeSpanSnapshot>().RequireOperator(DiagnosticsAudit.NodeSpans);

        app.MapGet("/api/diagnostics/deployment-preflight", (bool? probeBrowserVersion, string? ntpServer, DiagnosticsApplicationService service) =>
            Results.Ok(service.RunPreflight(probeBrowserVersion, ntpServer)))
            .Produces<DeploymentPreflightReport>().RequireOperator(DiagnosticsAudit.DeploymentPreflight);

        app.MapGet("/api/diagnostics/bundle", async (DiagnosticsApplicationService service, CancellationToken ct) =>
        {
            var bytes = await service.CreateBundleAsync(ct);
            return Results.File(bytes, "application/zip", $"visionstudio-diagnostics-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");
        }).RequireAdministrator(DiagnosticsAudit.Bundle);

        app.MapPost("/api/diagnostics/field-package", async (FieldDiagnosticPackageRequest? request, DiagnosticsApplicationService service, CancellationToken ct) =>
        {
            var (bytes, _) = await service.CreateFieldPackageAsync(request, ct);
            return Results.File(bytes, "application/zip", $"VisionStudio-Diagnostic-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");
        }).RequireAdministrator(DiagnosticsAudit.FieldPackage).Produces<byte[]>();

        app.MapPost("/api/diagnostics/repro-package", async (FieldReproPackageRequest? request, DiagnosticsApplicationService service, CancellationToken ct) =>
        {
            var (bytes, runId) = await service.CreateReproPackageAsync(request, ct);
            return Results.File(bytes, "application/zip", $"VisionStudio-Repro-{runId}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");
        }).RequireAdministrator(DiagnosticsAudit.ReproPackage)
          .WithAudit(DiagnosticsAudit.ReproPackage)
          .Produces<byte[]>();

        app.MapGet("/api/diagnostics/log-level", (DiagnosticsApplicationService service) =>
            Results.Ok(service.GetLogLevel()))
            .Produces<LogLevelConfiguration>().RequireOperator(DiagnosticsAudit.LogLevelRead);

        app.MapPut("/api/diagnostics/log-level", (UpdateLogLevelRequest request, DiagnosticsApplicationService service) =>
            Results.Ok(service.UpdateLogLevel(request)))
            .Produces<LogLevelConfiguration>()
            .RequireAdministrator(DiagnosticsAudit.LogLevelUpdate)
            .WithAudit(DiagnosticsAudit.LogLevelUpdate);

        return app;
    }

    public static IEndpointRouteBuilder MapObservabilityRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/observability/field", async (int? take, DiagnosticsApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetFieldObservabilityAsync(take, ct)))
            .Produces<FieldObservabilityReport>()
            .RequireOperator(DiagnosticsAudit.ObservabilityField);

        app.MapGet("/api/observability/traces/{runId}", async (string runId, DiagnosticsApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetObservabilityTraceAsync(runId, ct)))
            .Produces<ResultTraceChain>()
            .RequireOperator(DiagnosticsAudit.ObservabilityTrace);

        return app;
    }

    public static IEndpointRouteBuilder MapNotificationRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/notifications/credentials", async (DiagnosticsApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListNotificationCredentialsAsync(ct)))
            .Produces<IReadOnlyList<NotificationCredentialSummary>>()
            .RequireEngineer(DiagnosticsAudit.NotificationRead);

        app.MapPost("/api/notifications/credentials", async (NotificationCredentialRequest request, DiagnosticsApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.UpsertNotificationCredentialAsync(request, ct)))
            .Produces<NotificationCredentialSummary>()
            .RequireAdministrator(DiagnosticsAudit.NotificationWrite);

        app.MapDelete("/api/notifications/credentials/{name}", async (string name, DiagnosticsApplicationService service, CancellationToken ct) =>
            await service.DeleteNotificationCredentialAsync(name, ct) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound)
            .RequireAdministrator(DiagnosticsAudit.NotificationDelete);

        return app;
    }
}
