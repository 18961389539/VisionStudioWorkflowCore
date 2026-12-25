using Microsoft.AspNetCore.Mvc;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine;

namespace VisionStudio.Api.Modules.Production;

public static class ProductionEndpoints
{
    public static IEndpointRouteBuilder MapProductionModuleEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapProductionEndpoints();
        app.MapProductionWorkstationEndpoints();
        app.MapJobEndpoints();
        app.MapProductRecipeEndpoints();
        app.MapRecipeParameterEndpoints();
        app.MapRecipeDeliveryEndpoints();
        app.MapTaskEndpoints();
        return app;
    }

    public static IEndpointRouteBuilder MapProductionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/production/status", (ProductionApplicationService service) =>
            Results.Ok(service.GetStatus()))
            .Produces<ProductionRuntimeStatus>()
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.StatusRead);

        app.MapGet("/api/production/config", async (ProductionApplicationService service, HttpContext http, CancellationToken ct) =>
        {
            var (config, etag) = await service.GetConfigAsync(ct);
            http.Response.Headers.ETag = etag;
            return Results.Ok(config);
        }).Produces<ProductionRuntimeConfig>();

        app.MapGet("/api/production/ptp-guard", (ProductionApplicationService service) =>
            Results.Ok(service.GetPtpGuard()))
            .Produces<ProductionPtpGuardSnapshot>()
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.StatusRead);

        app.MapGet("/api/production/synchronization-guard", (ProductionApplicationService service) =>
            Results.Ok(service.GetSynchronizationGuard()))
            .Produces<ProductionSynchronizationGuardSnapshot>()
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.StatusRead);

        app.MapPut("/api/production/config", async (
            ProductionRuntimeConfig request,
            [FromHeader(Name = "If-Match")] string? expectedRevision,
            ProductionApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(expectedRevision))
                return Results.Problem(statusCode: StatusCodes.Status428PreconditionRequired, detail: "Read the production configuration and send its ETag in If-Match.");

            var (forbidden, saved, etag) = await service.UpdateConfigAsync(
                request,
                expectedRevision,
                http.User.IsInRole(SecurityRoles.Administrator),
                ct);
            if (forbidden)
                return Results.Forbid();

            http.Response.Headers.ETag = etag;
            return Results.Ok(saved);
        }).Produces<ProductionRuntimeConfig>()
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireEngineer(ProductionAudit.ConfigUpdate);

        app.MapPost("/api/production/maturity-policy", async (
            ProductionMaturityPolicyRequest request,
            ProductionApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            var saved = await service.UpdateMaturityPolicyAsync(request, ct);
            AuditContext.SetTarget(http, $"{request.StationId ?? "default"}:allowUnapproved={saved.AllowUnapprovedNodesInProduction}");
            return Results.Ok(saved);
        }).Produces<ProductionRuntimeConfig>()
            .RequireAdministrator(ProductionAudit.MaturityPolicyUpdate)
            .WithIdempotency();

        app.MapPost("/api/production/start", async (
            ProductionStartRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.StartAsync(request, http, ct)))
            .Produces<ProductionRuntimeStatus>()
            .RequireAuthorization(ProductionAuthorization.StationControlPolicy)
            .WithAudit(ProductionAudit.Start)
            .WithIdempotency();

        app.MapGet("/api/production/frame-drops", (
            string? batchId,
            string? stationId,
            string? cameraId,
            string? productId,
            string? recipeCode,
            string? reason,
            DateTimeOffset? from,
            DateTimeOffset? to,
            int? take,
            ProductionApplicationService service) =>
            Results.Ok(service.QueryFrameDrops(new FrameDropQuery(
                BatchId: batchId,
                StationId: stationId,
                CameraId: cameraId,
                ProductId: productId,
                RecipeCode: recipeCode,
                Reason: reason,
                From: from,
                To: to,
                Take: take ?? 200))))
            .Produces<FrameDropQueryResult>()
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.FrameDropsRead);

        app.MapGet("/api/production/batches/{batchId}/frame-stats", (
            string batchId,
            string? stationId,
            string? cameraId,
            string? productId,
            ProductionApplicationService service) =>
        {
            var stats = service.GetBatchFrameStats(batchId, stationId, cameraId, productId);
            return stats is null ? Results.NotFound() : Results.Ok(stats);
        })
            .Produces<BatchFrameLifecycleStats>()
            .Produces(StatusCodes.Status404NotFound)
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.FrameStatsRead);

        app.MapPost("/api/production/stop", async (
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.StopAsync(http, ct)))
            .Produces<ProductionRuntimeStatus>()
            .RequireAuthorization(ProductionAuthorization.StationControlPolicy)
            .WithAudit(ProductionAudit.Stop)
            .WithIdempotency();

        app.MapPost("/api/production/recover", async (
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.RecoverAsync(ct)))
            .Produces<ProductionRuntimeStatus>()
            .RequireOperator(ProductionAudit.Recover)
            .WithIdempotency();

        app.MapPost("/api/production/ng-streak/reset", async (
            ResetNgStreakRequest? request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var actor = http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.ResetConsecutiveNgAsync(actor, request?.Reason, ct));
        })
            .Produces<ProductionRuntimeStatus>()
            .RequireEngineer(ProductionAudit.NgStreakReset)
            .WithAudit(ProductionAudit.NgStreakReset);

        app.MapPost("/api/production/device-actions/resolve", async (
            DeviceActionResolutionRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var (auditTarget, status) = await service.ResolveDeviceActionsAsync(request, http.User.Identity?.Name, ct);
            AuditContext.SetTarget(http, auditTarget);
            return Results.Ok(status);
        }).Produces<ProductionRuntimeStatus>()
            .RequireAdministrator(ProductionAudit.DeviceActionsResolve)
            .WithAudit(ProductionAudit.DeviceActionsResolve);

        app.MapGet("/api/production/device-actions/pending", (ProductionApplicationService service) =>
        {
            var pending = service.GetPendingDeviceActions();
            return pending is null ? Results.NoContent() : Results.Ok(pending);
        }).RequireAdministrator(ProductionAudit.DeviceActionsRead);

        app.MapGet("/api/alarms", async (
            string? stationId,
            bool? activeOnly,
            bool? pendingOnly,
            int? skip,
            int? take,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var (items, total) = await service.ListAlarmsAsync(stationId, activeOnly, pendingOnly, skip, take, ct);
            http.Response.Headers["X-Total-Count"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Ok(items);
        }).Produces<IReadOnlyList<AlarmRecord>>()
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.AlarmRead);

        app.MapGet("/api/alarms/summary", async (
            string? stationId,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetAlarmSummaryAsync(stationId, ct)))
            .Produces<AlarmSummary>()
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.AlarmRead);

        app.MapPost("/api/alarms/{id}/ack", async (
            string id,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.AcknowledgeAlarmAsync(id, ct)))
            .Produces<AlarmRecord>()
            .RequireOperator(ProductionAudit.AlarmAck);

        app.MapPost("/api/alarms/{id}/unack", async (
            string id,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.UnacknowledgeAlarmAsync(id, ct)))
            .Produces<AlarmRecord>()
            .RequireOperator(ProductionAudit.AlarmUnack);

        app.MapPost("/api/alarms/operator-call", async (
            OperatorCallRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var (auditTarget, record) = await service.RaiseOperatorCallAsync(request, ct);
            AuditContext.SetTarget(http, auditTarget);
            return Results.Ok(record);
        }).Produces<AlarmRecord>()
            .RequireOperator(ProductionAudit.AlarmOperatorCall);

        app.MapPost("/api/alarms/operator-call/resolve", async (
            OperatorCallRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var source = await service.ResolveOperatorCallAsync(request, ct);
            AuditContext.SetTarget(http, source);
            return Results.NoContent();
        }).RequireOperator(ProductionAudit.AlarmOperatorCallResolve);

        app.MapGet("/api/production/handoff-notes", async (
            string? stationId,
            int? take,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListHandoffNotesAsync(stationId, take, ct)))
            .Produces<IReadOnlyList<OperatorHandoffNoteRecord>>()
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.HandoffRead);

        app.MapPost("/api/production/handoff-notes", async (
            HandoffNoteRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.StationId);
            return Results.Ok(await service.CreateHandoffNoteAsync(request, http.User.Identity?.Name ?? string.Empty, ct));
        }).Produces<OperatorHandoffNoteRecord>()
            .RequireOperator(ProductionAudit.HandoffCreate);

        app.MapGet("/api/production/runtimes", (ProductionApplicationService service) =>
            Results.Ok(service.ListRuntimeStatuses()))
            .Produces<IReadOnlyList<ProductionStationRuntimeStatus>>()
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.StatusRead);

        app.MapGet("/api/production/runtimes/{stationId}/status", (string stationId, ProductionApplicationService service) =>
            Results.Ok(service.GetRuntimeStatus(stationId)))
            .Produces<ProductionStationRuntimeStatus>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.StatusRead);

        app.MapGet("/api/production/runtimes/{stationId}/config", async (
            string stationId,
            ProductionApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            var (config, etag) = await service.GetStationConfigAsync(stationId, ct);
            http.Response.Headers.ETag = etag;
            return Results.Ok(config);
        }).Produces<ProductionRuntimeConfig>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPut("/api/production/runtimes/{stationId}/config", async (
            string stationId,
            ProductionRuntimeConfig request,
            [FromHeader(Name = "If-Match")] string? expectedRevision,
            ProductionApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(expectedRevision))
                return Results.Problem(statusCode: StatusCodes.Status428PreconditionRequired, detail: "Read the production configuration and send its ETag in If-Match.");

            var (forbidden, saved, etag) = await service.UpdateStationConfigAsync(
                stationId,
                request,
                expectedRevision,
                http.User.IsInRole(SecurityRoles.Administrator),
                ct);
            if (forbidden)
                return Results.Forbid();

            AuditContext.SetTarget(http, stationId);
            http.Response.Headers.ETag = etag;
            return Results.Ok(saved);
        }).Produces<ProductionRuntimeConfig>()
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireEngineer(ProductionAudit.ConfigUpdate);

        app.MapPost("/api/production/runtimes/{stationId}/start", async (
            string stationId,
            ProductionStartRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, stationId);
            return Results.Ok(await service.StartStationAsync(stationId, request, http, ct));
        })
            .Produces<ProductionStationRuntimeStatus>()
            .RequireAuthorization(ProductionAuthorization.StationControlPolicy)
            .WithAudit(ProductionAudit.Start)
            .WithIdempotency();

        app.MapPost("/api/production/runtimes/{stationId}/stop", async (
            string stationId,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, stationId);
            return Results.Ok(await service.StopStationAsync(stationId, http, ct));
        })
            .Produces<ProductionStationRuntimeStatus>()
            .RequireAuthorization(ProductionAuthorization.StationControlPolicy)
            .WithAudit(ProductionAudit.Stop)
            .WithIdempotency();

        app.MapPost("/api/production/runtimes/{stationId}/recover", async (
            string stationId,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.RecoverStationAsync(stationId, ct)))
            .Produces<ProductionStationRuntimeStatus>()
            .RequireOperator(ProductionAudit.Recover)
            .WithIdempotency();

        app.MapPost("/api/production/runtimes/{stationId}/ng-streak/reset", async (
            string stationId,
            ResetNgStreakRequest? request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, stationId);
            var actor = http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.ResetStationConsecutiveNgAsync(stationId, actor, request?.Reason, ct));
        })
            .Produces<ProductionStationRuntimeStatus>()
            .RequireEngineer(ProductionAudit.NgStreakReset)
            .WithAudit(ProductionAudit.NgStreakReset);

        app.MapPost("/api/production/runtimes/{stationId}/trigger", (
            string stationId,
            [FromHeader(Name = "Idempotency-Key")] string? eventId,
            HttpContext http,
            ProductionApplicationService service) =>
        {
            AuditContext.SetTarget(http, stationId);
            var (triggerId, status) = service.TriggerStation(stationId, eventId);
            if (triggerId is not null)
                http.Response.Headers["X-Production-Trigger-Id"] = triggerId;
            return Results.Ok(status);
        })
            .Produces<ProductionStationRuntimeStatus>()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization(ProductionAuthorization.StationControlPolicy)
            .WithAudit(ProductionAudit.Trigger);

        app.MapGet("/api/production/runtimes/{stationId}/triggers", (string stationId, ProductionApplicationService service) =>
            Results.Ok(service.ListStationTriggers(stationId)))
            .Produces<IReadOnlyList<ProductionTriggerEvent>>()
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.StatusRead);

        app.MapGet("/api/production/runtimes/{stationId}/latest-result", (string stationId, ProductionApplicationService service) =>
        {
            var result = service.GetStationLatestResult(stationId);
            return result is null ? Results.NoContent() : Results.Ok(result);
        }).Produces<ProductionStationResultSnapshot>()
            .Produces(StatusCodes.Status204NoContent)
            .RequireAuthorization(ProductionAuthorization.ResultsReadPolicy)
            .WithServiceUsageAudit(ProductionAudit.TraceRead);

        app.MapDelete("/api/production/runtimes/{stationId}", async (
            string stationId,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            await service.RemoveStationAsync(stationId, ct);
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireEngineer(ProductionAudit.ConfigUpdate);

        app.MapPost("/api/production/runtimes/start-all", async (
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.StartAllStationsAsync(http, ct)))
            .Produces<IReadOnlyList<ProductionStationRuntimeStatus>>()
            .RequireAuthorization(ProductionAuthorization.StationControlPolicy)
            .WithAudit(ProductionAudit.Start)
            .WithIdempotency();

        app.MapPost("/api/production/runtimes/stop-all", async (
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.StopAllStationsAsync(http, ct)))
            .Produces<IReadOnlyList<ProductionStationRuntimeStatus>>()
            .RequireAuthorization(ProductionAuthorization.StationControlPolicy)
            .WithAudit(ProductionAudit.Stop)
            .WithIdempotency();

        app.MapGet("/api/production/runtimes/{stationId}/device-actions/pending", (string stationId, ProductionApplicationService service) =>
        {
            var state = service.GetStationPendingDeviceActions(stationId);
            return state is null ? Results.NoContent() : Results.Ok(state);
        }).Produces<ProductionDeviceActionPendingState>()
            .Produces(StatusCodes.Status204NoContent)
            .RequireAdministrator(ProductionAudit.DeviceActionsRead);

        app.MapPost("/api/production/runtimes/{stationId}/device-actions/resolve", async (
            string stationId,
            DeviceActionResolutionRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, $"{stationId}:{request.RunId}");
            return Results.Ok(await service.ResolveStationDeviceActionsAsync(stationId, request, http.User.Identity?.Name, ct));
        }).Produces<ProductionStationRuntimeStatus>()
            .RequireAdministrator(ProductionAudit.DeviceActionsResolve)
            .WithAudit(ProductionAudit.DeviceActionsResolve);

        return app;
    }

    public static IEndpointRouteBuilder MapProductionWorkstationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/production/operator-layout/{jobId}", async (
            string jobId,
            ProductionApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            var (layout, etag) = await service.GetOperatorLayoutAsync(jobId, ct);
            http.Response.Headers.ETag = etag;
            return Results.Ok(layout);
        }).Produces<OperatorLayout>()
            .RequireAuthorization(ProductionAuthorization.OperatorPolicy);

        app.MapPut("/api/production/operator-layout/{jobId}", async (
            string jobId,
            OperatorLayout request,
            [FromHeader(Name = "If-Match")] string? expectedRevision,
            ProductionApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(expectedRevision))
                return Results.Problem(statusCode: StatusCodes.Status428PreconditionRequired, detail: "Read the operator layout and send its ETag in If-Match.");
            AuditContext.SetTarget(http, jobId);
            var (layout, etag) = await service.SaveOperatorLayoutAsync(jobId, request, expectedRevision, ct);
            http.Response.Headers.ETag = etag;
            return Results.Ok(layout);
        }).Produces<OperatorLayout>()
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireEngineer(ProductionAudit.OperatorLayoutUpdate);

        app.MapGet("/api/production/stations", (ProductionApplicationService service) =>
            Results.Ok(service.GetFleetSnapshot()))
            .Produces<IReadOnlyList<ProductionStationOverview>>()
            .RequireAuthorization(ProductionAuthorization.OperatorPolicy);

        app.MapPost("/api/production/stations/control", async (
            StationProductionControlRequest request,
            ProductionApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, $"{request.Action}:{string.Join(',', request.StationIds)}");
            return Results.Ok(await service.ControlFleetAsync(request, ct));
        }).Produces<StationProductionControlBatch>()
            .RequireOperator(ProductionAudit.StationBatchControl)
            .WithIdempotency();

        app.MapGet("/api/production/stations/local", async (
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var status = await service.GetLocalStationStatusAsync(ct);
            return status is null ? Results.NotFound() : Results.Ok(status);
        }).Produces<ProductionStationStatus>()
            .Produces(StatusCodes.Status404NotFound)
            .RequireAuthorization(ProductionAuthorization.StationReadPolicy);

        app.MapGet("/api/production/operator-preview", async (
            string? stationId,
            bool? ngOnly,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var preview = await service.GetOperatorPreviewAsync(stationId, ngOnly, ct);
            return preview is null ? Results.NoContent() : Results.Ok(preview);
        }).Produces<ProductionOperatorPreview>()
            .Produces(StatusCodes.Status204NoContent)
            .RequireAuthorization(ProductionAuthorization.OperatorPolicy);

        app.MapGet("/api/production/operator-console", async (
            string? stationId,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetOperatorConsoleAsync(stationId, ct)))
            .Produces<ProductionOperatorConsoleSnapshot>()
            .RequireAuthorization(ProductionAuthorization.OperatorPolicy)
            .WithServiceUsageAudit(ProductionAudit.OperatorConsoleRead);

        app.MapPost("/api/production/recipe-preflight", async (
            ProductionRecipeSwitchRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.JobId);
            return Results.Ok(await service.CheckRecipeSwitchAsync(request, ct));
        }).Produces<ProductionRecipeSwitchCheck>()
            .RequireOperator(ProductionAudit.RecipePreflight);

        app.MapPost("/api/production/recipe-switch", async (
            ProductionRecipeSwitchRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.JobId);
            var result = await service.SwitchRecipeAsync(request, ct);
            return result.Check.Compatible
                ? Results.Ok(result)
                : Results.Json(result, statusCode: StatusCodes.Status409Conflict);
        }).Produces<ProductionRecipeSwitchResult>()
            .Produces<ProductionRecipeSwitchResult>(StatusCodes.Status409Conflict)
            .RequireOperator(ProductionAudit.RecipeSwitch)
            .WithAudit(ProductionAudit.RecipeSwitch)
            .WithCriticalAction(CriticalActionCatalog.ProductionRecipeSwitch)
            .WithIdempotency();

        return app;
    }

    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/jobs", async (ProductionApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListJobsAsync(ct)))
            .Produces<IReadOnlyList<JobDescriptor>>();

        app.MapPost("/api/jobs", async (
            CreateJobRequest request,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.CreateJobAsync(request, ct)))
            .Produces<JobDescriptor>()
            .RequireEngineer(ProductionAudit.JobCreate);

        app.MapGet("/api/jobs/{id}", async (string id, ProductionApplicationService service, CancellationToken ct) =>
        {
            var job = await service.GetJobAsync(id, ct);
            return job is null ? Results.NotFound() : Results.Ok(job);
        }).Produces<JobDescriptor>();

        app.MapPost("/api/jobs/{id}/versions", async (
            string id,
            SaveJobVersionRequest request,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.AddJobVersionAsync(id, request, ct)))
            .Produces<JobVersionSnapshot>()
            .RequireEngineer(ProductionAudit.JobVersionCreate);

        app.MapGet("/api/jobs/{id}/versions/{version:int}", async (
            string id,
            int version,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var snapshot = await service.GetJobVersionAsync(id, version, ct);
            return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
        }).Produces<JobVersionSnapshot>();

        app.MapPost("/api/jobs/{id}/versions/{version:int}/publish", async (
            string id,
            int version,
            bool? acknowledgeMaturityNodes,
            DateTimeOffset? expectedUpdatedAt,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var outcome = await service.PublishVersionAsync(id, version, acknowledgeMaturityNodes, expectedUpdatedAt, http, ct);
            return MapPublishOutcome(outcome);
        }).Produces<JobDescriptor>()
            .Produces<NodeMaturityGate.AcknowledgementRequired>(StatusCodes.Status409Conflict)
            .RequireProcessEdit(ProductionAudit.JobPublish.Action, ProductionAudit.JobPublish.Resource)
            .WithCriticalAction(CriticalActionCatalog.RecipePublish)
            .WithIdempotency();

        app.MapPost("/api/jobs/{id}/rollback/{version:int}", async (
            string id,
            int version,
            DateTimeOffset? expectedUpdatedAt,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.RollbackJobAsync(id, version, expectedUpdatedAt, ct)))
            .Produces<JobDescriptor>()
            .RequireProcessEdit(ProductionAudit.JobRollback.Action, ProductionAudit.JobRollback.Resource)
            .WithCriticalAction(CriticalActionCatalog.RecipePublish)
            .WithIdempotency();

        app.MapGet("/api/jobs/{id}/dependencies", async (string id, ProductionApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetJobDependenciesAsync(id, ct)))
            .Produces<RuntimeDependencyManifest>()
            .RequireAuthorization(ProductionAuthorization.EngineerPolicy);

        app.MapGet("/api/jobs/{id}/dependencies/validate", async (string id, ProductionApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ValidateJobDependenciesAsync(id, ct)))
            .Produces<RuntimeDependencyValidation>()
            .RequireAuthorization(ProductionAuthorization.EngineerPolicy);

        app.MapPost("/api/jobs/{id}/run", async (string id, ProductionApplicationService service, RunStore store, CancellationToken ct) =>
        {
            var result = await service.RunPublishedJobAsync(id, ct);
            return Workflow.EndpointResults.StoreAndMapRunResult(result, store);
        }).Produces<WorkflowRunResult>()
            .RequireOperator(ProductionAudit.JobRun);

        return app;
    }

    public static IEndpointRouteBuilder MapProductRecipeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/recipes", async (
            CreateRecipeRequest request,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.CreateRecipeAsync(request, ct)))
            .Produces<JobDescriptor>()
            .RequireProcessEdit(ProductionAudit.RecipeCreate.Action, ProductionAudit.RecipeCreate.Resource);

        app.MapPost("/api/jobs/{id}/clone", async (
            string id,
            CopyRecipeRequest request,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.CloneRecipeAsync(id, request, ct)))
            .Produces<JobDescriptor>()
            .RequireProcessEdit(ProductionAudit.RecipeClone.Action, ProductionAudit.RecipeClone.Resource);

        app.MapGet("/api/jobs/{id}/versions/{fromVersion:int}/diff/{toVersion:int}", async (
            string id,
            int fromVersion,
            int toVersion,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.DiffRecipeAsync(id, fromVersion, toVersion, ct)))
            .Produces<JobVersionDiff>()
            .RequireAuthorization(ProductionAuthorization.EngineerPolicy);

        app.MapGet("/api/jobs/{id}/versions/{version:int}/validation-candidates", async (
            string id,
            int version,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListValidationCandidatesAsync(id, version, ct)))
            .Produces<IReadOnlyList<ValidationCandidateInfo>>()
            .RequireAuthorization(ProductionAuthorization.EngineerPolicy);

        app.MapPost("/api/jobs/{id}/versions/{version:int}/validation", async (
            string id,
            int version,
            LinkRecipeValidationRequest request,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.LinkRecipeValidationAsync(id, version, request, ct)))
            .Produces<JobVersionValidationInfo>()
            .RequireProcessEdit(ProductionAudit.RecipeValidationLink.Action, ProductionAudit.RecipeValidationLink.Resource);

        return app;
    }

    public static IEndpointRouteBuilder MapRecipeParameterEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/jobs/{id}/parameters", async (
            string id,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetRecipeParametersAsync(id, ct)))
            .Produces<ParameterValueSet>()
            .RequireAuthorization(ProductionAuthorization.EngineerPolicy);

        app.MapPut("/api/jobs/{id}/parameters", async (
            string id,
            ReplaceParameterValuesRequest request,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ReplaceRecipeParametersAsync(id, request, ct)))
            .Produces<ParameterValueSet>()
            .RequireProcessEdit(ProductionAudit.RecipeParametersUpdate.Action, ProductionAudit.RecipeParametersUpdate.Resource)
            .WithCriticalAction(CriticalActionCatalog.JudgmentThresholds)
            .WithIdempotency();

        app.MapPost("/api/jobs/{id}/parameterization/resolve", async (
            string id,
            ResolveRecipeParametersRequest request,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ResolveRecipeParametersAsync(id, request, ct)))
            .Produces<ResolvedRecipeParameterization>()
            .RequireEngineer(ProductionAudit.RecipeParameterizationResolve);

        app.MapGet("/api/jobs/{id}/versions/{version:int}/parameterization", async (
            string id,
            int version,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetJobVersionParameterizationAsync(id, version, ct)))
            .RequireAuthorization(ProductionAuthorization.EngineerPolicy);

        return app;
    }

    public static IEndpointRouteBuilder MapRecipeDeliveryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/production/recipe-rollouts", async (
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListRecipeRolloutsAsync(ct)))
            .Produces<IReadOnlyList<RecipeRolloutBatch>>()
            .RequireAuthorization(ProductionAuthorization.EngineerPolicy);

        app.MapGet("/api/production/recipe-rollouts/latest-by-station", async (
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.LatestRecipeRolloutsByStationAsync(ct)))
            .Produces<IReadOnlyList<StationRecipeRollout>>()
            .RequireAuthorization(ProductionAuthorization.EngineerPolicy);

        app.MapPost("/api/production/recipe-rollouts", async (
            RecipeRolloutRequest request,
            ProductionApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            var id = Guid.NewGuid().ToString("N");
            AuditContext.SetTarget(http, id);
            return Results.Ok(await service.SendRecipeRolloutAsync(id, request, ct));
        }).Produces<RecipeRolloutBatch>()
            .RequireProcessEdit(ProductionAudit.RecipeRolloutSend.Action, ProductionAudit.RecipeRolloutSend.Resource)
            .WithCriticalAction(CriticalActionCatalog.ProductionRecipeSwitch)
            .WithIdempotency();

        app.MapGet("/api/production/recipe-deliveries", async (
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListRecipeDeliveriesAsync(ct)))
            .Produces<IReadOnlyList<RecipeDeliveryReceipt>>()
            .RequireAuthorization(ProductionAuthorization.EngineerPolicy);

        app.MapPost("/api/production/recipe-deliveries", async (
            StationRecipeDelivery request,
            ProductionApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, $"{request.JobId}@source-v{request.SourceVersion}");
            return Results.Ok(await service.ReceiveRecipeDeliveryAsync(request, ct));
        })
            .WithMetadata(new RequestSizeLimitAttribute(RecipeRolloutService.MaxPackageBytes))
            .Produces<RecipeDeliveryReceipt>()
            .RequireAuthorization(ProductionAuthorization.StationDeliveryPolicy)
            .WithAudit(ProductionAudit.RecipeDeliveryReceive)
            .WithIdempotency();

        app.MapPost("/api/production/recipe-deliveries/{id}/publish", async (
            string id,
            PublishRecipeDeliveryRequest request,
            HttpContext http,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var (_, outcome) = await service.PublishRecipeDeliveryAsync(id, request, http, ct);
            return MapPublishOutcome(outcome);
        }).Produces<JobDescriptor>()
            .Produces<NodeMaturityGate.AcknowledgementRequired>(StatusCodes.Status409Conflict)
            .RequireProcessEdit(ProductionAudit.RecipeDeliveryPublish.Action, ProductionAudit.RecipeDeliveryPublish.Resource)
            .WithCriticalAction(CriticalActionCatalog.RecipePublish)
            .WithIdempotency();

        return app;
    }

    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/tasks", async (
            int? offset,
            int? limit,
            string? status,
            string? type,
            string? correlationId,
            string? actor,
            ProductionApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListTasksAsync(offset, limit, status, type, correlationId, actor, ct)))
            .Produces<TaskPageDto>()
            .RequireAuthorization(ProductionAuthorization.OperatorPolicy);

        app.MapGet("/api/tasks/{taskId}", async (
            string taskId,
            ProductionApplicationService service,
            CancellationToken ct) =>
        {
            var task = await service.GetTaskAsync(taskId, ct);
            if (task is null)
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Task not found",
                    detail: $"Task '{taskId}' was not found.",
                    extensions: new Dictionary<string, object?> { ["code"] = ApiErrorCodes.TaskNotFound });
            return Results.Ok(task);
        })
            .Produces<TaskStatusDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireAuthorization(ProductionAuthorization.OperatorPolicy);

        return app;
    }

    private static IResult MapPublishOutcome(PublishVersionOutcome outcome) => outcome.Conflict is not null
        ? Results.Json(outcome.Conflict, statusCode: StatusCodes.Status409Conflict)
        : Results.Ok(outcome.Published);
}
