using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore.Entities;
using VisionStudio.Engine.Maintenance;

namespace VisionStudio.Api.Modules.Defect;

public static class DefectEndpoints
{
    public static IEndpointRouteBuilder MapDefectEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/defect/thresholds", async (
            string? recipeId,
            string? nodeId,
            bool? activeOnly,
            DefectApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListThresholdsAsync(recipeId, nodeId, activeOnly, ct)))
            .Produces<IReadOnlyList<DefectThresholdVersionEntity>>()
            .RequireAuthorization(DefectAuthorization.ReadPolicy);

        app.MapPost("/api/defect/thresholds", async (
            CreateDefectThresholdRequest request,
            HttpContext http,
            DefectApplicationService service,
            CancellationToken ct) =>
        {
            var entity = await service.CreateThresholdAsync(
                request,
                http.User.Identity?.Name,
                http.Request.Headers[CriticalActionMiddleware.ApprovalHeader].FirstOrDefault(),
                ct);
            return Results.Created($"/api/defect/thresholds/{entity.Id}", entity);
        }).Produces<DefectThresholdVersionEntity>(StatusCodes.Status201Created)
          .RequireEngineer(DefectAudit.CreateThreshold);

        app.MapPost("/api/defect/thresholds/{id}/activate", async (
            string id,
            ActivateDefectThresholdRequest? request,
            HttpContext http,
            DefectApplicationService service,
            CancellationToken ct) =>
        {
            var target = await service.ActivateThresholdAsync(
                id,
                request,
                http.User.Identity?.Name,
                http.Request.Headers[CriticalActionMiddleware.ApprovalHeader].FirstOrDefault(),
                ct);
            return target is null ? Results.NotFound() : Results.Ok(target);
        }).Produces<DefectThresholdVersionEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer(DefectAudit.ActivateThreshold)
          .WithCriticalAction(CriticalActionCatalog.JudgmentThresholds);

        app.MapGet("/api/defect/thresholds/audits", async (
            string? versionId,
            int? limit,
            DefectApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListThresholdAuditsAsync(versionId, limit, ct)))
            .Produces<IReadOnlyList<DefectThresholdAuditEntity>>()
            .RequireAuthorization(DefectAuthorization.ReadPolicy);

        app.MapGet("/api/defect/reviews", async (
            string? status,
            string? datasetName,
            int? limit,
            DefectApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListReviewsAsync(status, datasetName, limit, ct)))
            .Produces<IReadOnlyList<DefectReviewItemEntity>>()
            .RequireAuthorization(DefectAuthorization.ReadPolicy);

        app.MapPost("/api/defect/reviews", async (
            CreateDefectReviewItemRequest request,
            DefectApplicationService service,
            CancellationToken ct) =>
        {
            var entity = await service.CreateReviewAsync(request, ct);
            return Results.Created($"/api/defect/reviews/{entity.Id}", entity);
        }).Produces<DefectReviewItemEntity>(StatusCodes.Status201Created)
          .RequireEngineer(DefectAudit.CreateReview);

        app.MapPost("/api/defect/reviews/{id}/decide", async (
            string id,
            DecideDefectReviewRequest request,
            HttpContext http,
            DefectApplicationService service,
            CancellationToken ct) =>
        {
            var updated = await service.DecideReviewAsync(id, request, http.User.Identity?.Name, ct);
            return updated is null ? Results.NotFound() : Results.Ok(updated);
        }).Produces<DefectReviewItemEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer(DefectAudit.DecideReview);

        app.MapGet("/api/defect/metrics/error-rates", async (
            string? modelVersion,
            string? datasetName,
            double? maxFalsePositiveRate,
            double? maxFalseNegativeRate,
            DefectApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetErrorRatesAsync(modelVersion, datasetName, maxFalsePositiveRate, maxFalseNegativeRate, ct)))
            .Produces<DefectErrorRateSummary>()
            .RequireAuthorization(DefectAuthorization.ReadPolicy);

        app.MapGet("/api/defect/drift", async (
            string? modelId,
            string? modelVersion,
            int? windowSize,
            DefectApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.AnalyzeDriftAsync(modelId, modelVersion, windowSize, ct)))
            .Produces<ModelDriftReport>()
            .RequireAuthorization(DefectAuthorization.ReadPolicy);

        return app;
    }
}
