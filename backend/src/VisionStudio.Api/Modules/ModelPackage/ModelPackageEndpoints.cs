using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore.Entities;
using VisionStudio.Engine.ExternalTrain;

namespace VisionStudio.Api.Modules.ModelPackage;

public static class ModelPackageEndpoints
{
    public static IEndpointRouteBuilder MapModelPackageEndpoints(this IEndpointRouteBuilder app)
    {
        MapPackageAndGovernanceEndpoints(app);
        MapModelAssetEndpoints(app);
        MapTemplateAssetEndpoints(app);
        return app;
    }

    public static void MapPackageAndGovernanceEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/model-packages", (ModelPackageApplicationService service) =>
            Results.Ok(service.ListPackages()))
            .Produces<IReadOnlyList<ModelPackageSummary>>()
            .RequireAuthorization(ModelPackageAuthorization.ReadPolicy);

        app.MapGet("/api/model-packages/{id}", (string id, ModelPackageApplicationService service) =>
            Results.Ok(service.GetPackage(id)))
            .Produces<ModelPackageDetail>()
            .RequireAuthorization(ModelPackageAuthorization.ReadPolicy);

        app.MapPost("/api/model-packages/preflight", (ModelPackageImportRequest request, ModelPackageApplicationService service) =>
            Results.Ok(service.PreflightPackage(request)))
            .Produces<ExternalTrainManifest>()
            .RequireEngineer(ModelPackageAudit.Preflight);

        app.MapPost("/api/model-packages/import", (ModelPackageImportRequest request, ModelPackageApplicationService service) =>
            Results.Ok(service.ImportPackage(request)))
            .Produces<ModelPackageDetail>()
            .RequireEngineer(ModelPackageAudit.Import)
            .WithIdempotency();

        app.MapPost("/api/model-packages/{id}/smoke", (string id, ModelPackageSmokeRequest? request, ModelPackageApplicationService service) =>
            Results.Ok(service.SmokePackage(id, request?.OpenOnnxSession ?? false)))
            .Produces<ExternalTrainSmokeResult>()
            .RequireEngineer(ModelPackageAudit.Smoke);

        app.MapDelete("/api/model-packages/{id}", (string id, ModelPackageApplicationService service) =>
        {
            service.DeletePackage(id);
            return Results.NoContent();
        }).RequireEngineer(ModelPackageAudit.Delete)
          .WithIdempotency();

        app.MapGet("/api/model-packages/versions", async (
            string? packageId,
            string? modelName,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListOnnxModelVersionsAsync(packageId, modelName, ct)))
            .Produces<IReadOnlyList<OnnxModelVersionEntity>>()
            .RequireAuthorization(ModelPackageAuthorization.ReadPolicy);

        app.MapPost("/api/model-packages/versions", async (
            RegisterOnnxModelVersionRequest request,
            HttpContext http,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
        {
            var entity = await service.RegisterOnnxModelVersionAsync(request, http.User.Identity?.Name, ct);
            return Results.Created($"/api/model-packages/versions/{entity.Id}", entity);
        }).Produces<OnnxModelVersionEntity>(StatusCodes.Status201Created)
          .RequireEngineer(ModelPackageAudit.CreateVersion);

        app.MapPost("/api/model-packages/{id}/rollback", async (
            string id,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
        {
            var target = await service.RollbackOnnxModelAsync(id, ct);
            return target is null ? Results.NotFound() : Results.Ok(target);
        }).Produces<OnnxModelVersionEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer(ModelPackageAudit.Rollback);

        app.MapGet("/api/model-packages/{id}/verify-sha256", async (
            string id,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
        {
            var result = await service.VerifyOnnxModelSha256Async(id, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).Produces<ModelSha256VerificationResult>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireAuthorization(ModelPackageAuthorization.ReadPolicy);

        app.MapGet("/api/onnx/shadow-comparisons", async (
            string? primaryModelId,
            string? shadowModelId,
            bool? disagreementsOnly,
            int? limit,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListShadowComparisonsAsync(primaryModelId, shadowModelId, disagreementsOnly, limit, ct)))
            .Produces<IReadOnlyList<OnnxShadowComparisonEntity>>()
            .RequireAuthorization(ModelPackageAuthorization.ReadPolicy);

        app.MapPost("/api/onnx/shadow-comparisons", async (
            CreateOnnxShadowComparisonRequest request,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
        {
            var entity = await service.RecordShadowComparisonAsync(request, ct);
            return Results.Created($"/api/onnx/shadow-comparisons/{entity.Id}", entity);
        }).Produces<OnnxShadowComparisonEntity>(StatusCodes.Status201Created)
          .RequireEngineer(ModelPackageAudit.RecordShadowComparison);

        app.MapPost("/api/model-packages/{id}/compare", async (
            string id,
            CompareOnnxModelRequest? request,
            HttpContext http,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
        {
            var (candidateId, report) = await service.CompareOnnxModelAsync(id, request, http.User.Identity?.Name, ct);
            if (report is null || candidateId is null) return Results.NotFound();
            return Results.Created($"/api/model-packages/{candidateId}/comparisons/{report.Id}", report);
        }).Produces<DefectModelComparisonReportEntity>(StatusCodes.Status201Created)
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer(ModelPackageAudit.Compare);

        app.MapGet("/api/model-packages/{id}/comparisons", async (
            string id,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
        {
            var reports = await service.ListModelComparisonsAsync(id, ct);
            return reports is null ? Results.NotFound() : Results.Ok(reports);
        }).Produces<IReadOnlyList<DefectModelComparisonReportEntity>>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireAuthorization(ModelPackageAuthorization.ReadPolicy);

        app.MapPost("/api/model-packages/{id}/promote", async (
            string id,
            HttpContext http,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
        {
            var target = await service.PromoteOnnxModelAsync(id, http.User.Identity?.Name, ct);
            return target is null ? Results.NotFound() : Results.Ok(target);
        }).Produces<OnnxModelVersionEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer(ModelPackageAudit.Promote)
          .WithCriticalAction(CriticalActionCatalog.RecipePublish);
    }

    public static void MapModelAssetEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/model-assets", async (ModelPackageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListShapeModelAssetsAsync(ct)))
            .Produces<IReadOnlyList<ShapeModelAssetDescriptor>>();

        app.MapPost("/api/model-assets", async (CreateShapeModelAssetRequest request, ModelPackageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CreateShapeModelAssetAsync(request, ct)))
            .RequireEngineer(ModelPackageAudit.ModelAssetCreate)
            .Produces<ShapeModelAssetDescriptor>();

        app.MapGet("/api/model-assets/{id}", async (string id, ModelPackageApplicationService service, CancellationToken ct) =>
        {
            var asset = await service.GetShapeModelAssetAsync(id, ct);
            return asset is null ? Results.NotFound() : Results.Ok(asset);
        }).Produces<ShapeModelAssetDescriptor>();

        app.MapPost("/api/model-assets/{id}/versions", async (string id, AppendShapeModelVersionRequest request, ModelPackageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.AppendShapeModelVersionAsync(id, request, ct)))
            .RequireEngineer(ModelPackageAudit.ModelAssetCreateVersion)
            .Produces<ShapeModelVersionInfo>();

        app.MapGet("/api/model-assets/{id}/versions/{version:int}", async (string id, int version, ModelPackageApplicationService service, CancellationToken ct) =>
        {
            var info = await service.GetShapeModelVersionAsync(id, version, ct);
            return info is null ? Results.NotFound() : Results.Ok(info);
        }).Produces<ShapeModelVersionInfo>();

        app.MapGet("/api/model-assets/{id}/versions/{version:int}/blob", async (string id, int version, ModelPackageApplicationService service, CancellationToken ct) =>
        {
            var bytes = await service.ReadShapeModelBytesAsync(id, version, ct);
            return bytes is null
                ? Results.NotFound()
                : Results.File(bytes, "application/octet-stream", $"{id}-v{version}.model");
        });

        app.MapGet("/api/model-assets/{id}/versions/{version:int}/export", async (
            string id, int version, ModelPackageApplicationService service, CancellationToken ct) =>
        {
            var (package, bytes) = await service.ExportShapeModelAsync(id, version, ct);
            return Results.File(bytes, "application/json", $"{package.SourceAssetId}-v{package.Version}.vsasset");
        });

        app.MapPost("/api/model-assets/import", async (
            ShapeModelAssetPackage package, ModelPackageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ImportShapeModelAsync(package, ct)))
            .RequireEngineer(ModelPackageAudit.ModelAssetImport)
            .Produces<ShapeModelAssetDescriptor>();

        app.MapGet("/api/model-assets/gc/preview", async (ModelPackageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.PreviewShapeModelGcAsync(ct)))
            .Produces<ShapeModelAssetGcPlan>();

        app.MapPost("/api/model-assets/gc", async (GcApplyRequest request, ModelPackageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ApplyShapeModelGcAsync(request, ct)))
            .RequireEngineer(ModelPackageAudit.ModelAssetGc)
            .Produces<ShapeModelAssetGcPlan>();

        app.MapPatch("/api/model-assets/{id}", async (string id, UpdateShapeModelAssetRequest request, ModelPackageApplicationService service, CancellationToken ct) =>
        {
            var updated = await service.UpdateShapeModelAssetAsync(id, request, ct);
            return updated is null ? Results.NotFound() : Results.Ok(updated);
        }).RequireEngineer(ModelPackageAudit.ModelAssetUpdate)
          .Produces<ShapeModelAssetDescriptor>();

        app.MapGet("/api/model-assets/{id}/references", async (string id, ModelPackageApplicationService service, CancellationToken ct) =>
        {
            var references = await service.GetShapeModelReferencesAsync(id, ct);
            return references is null ? Results.NotFound() : Results.Ok(references);
        }).Produces<IReadOnlyList<ShapeModelAssetReference>>();

        app.MapDelete("/api/model-assets/{id}", async (string id, ModelPackageApplicationService service, CancellationToken ct) =>
            await service.DeleteShapeModelAssetAsync(id, ct) ? Results.NoContent() : Results.NotFound())
            .RequireEngineer(ModelPackageAudit.ModelAssetDelete);

        app.MapPost("/api/model-assets/extract", async (
            ExtractShapeModelAssetRequest request,
            ModelPackageApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ExtractShapeModelAssetAsync(request, ct)))
            .RequireEngineer(ModelPackageAudit.ModelAssetExtract)
            .Produces<ExtractShapeModelAssetResponse>();
    }

    public static void MapTemplateAssetEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/template-assets", async (ModelPackageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListTemplateAssetsAsync(ct)))
            .Produces<IReadOnlyList<TemplateAssetDescriptor>>();

        app.MapPost("/api/template-assets", async (CreateTemplateAssetRequest request, ModelPackageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CreateTemplateAssetAsync(request, ct)))
            .RequireEngineer(ModelPackageAudit.TemplateAssetCreate)
            .Produces<TemplateAssetDescriptor>();

        app.MapGet("/api/template-assets/{id}", async (string id, ModelPackageApplicationService service, CancellationToken ct) =>
        {
            var asset = await service.GetTemplateAssetAsync(id, ct);
            return asset is null ? Results.NotFound() : Results.Ok(asset);
        }).Produces<TemplateAssetDescriptor>();

        app.MapPost("/api/template-assets/{id}/versions", async (string id, AppendTemplateAssetVersionRequest request, ModelPackageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.AppendTemplateAssetVersionAsync(id, request, ct)))
            .RequireEngineer(ModelPackageAudit.TemplateAssetCreateVersion)
            .Produces<TemplateAssetVersionInfo>();

        app.MapGet("/api/template-assets/{id}/versions/{version:int}/blob", async (string id, int version, ModelPackageApplicationService service, CancellationToken ct) =>
        {
            var bytes = await service.ReadTemplateAssetImageAsync(id, version, ct);
            return bytes is null
                ? Results.NotFound()
                : Results.File(bytes, "image/png", $"{id}-v{version}.png");
        });

        app.MapDelete("/api/template-assets/{id}", async (string id, ModelPackageApplicationService service, CancellationToken ct) =>
            await service.DeleteTemplateAssetAsync(id, ct) ? Results.NoContent() : Results.NotFound())
            .RequireEngineer(ModelPackageAudit.TemplateAssetDelete);
    }
}
