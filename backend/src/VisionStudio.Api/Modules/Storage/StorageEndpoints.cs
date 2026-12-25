using System.Globalization;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Storage;

public static class StorageEndpoints
{
    public static IEndpointRouteBuilder MapStorageRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/storage/status", async (StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetStatusAsync(ct))).Produces<TraceStorageStatus>();

        app.MapGet("/api/storage/schema", async (StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetSchemaStatusAsync(ct)))
            .RequireAuthorization(StorageAuthorization.EngineerPolicy)
            .Produces<SchemaMigrationStatus>();

        app.MapGet("/api/storage/capacity", async (StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.RefreshCapacityAsync(ct))).Produces<StorageCapacityStatus>();

        app.MapPost("/api/storage/cleanup", async (HttpContext http, TaskStatusService tasks, StorageApplicationService service, CancellationToken ct) =>
        {
            var response = await tasks.TrackAsync("storage.cleanup", http, "traces", () => service.CleanupAsync(ct), ct);
            return Results.Ok(response);
        }).RequireAdministrator(StorageAudit.Cleanup)
          .WithCriticalAction(CriticalActionCatalog.ResultsDelete)
          .WithIdempotency()
          .Produces<StorageCleanupResponse>();

        app.MapGet("/api/storage/backups", async (StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListBackupsAsync(ct)))
            .RequireAuthorization(StorageAuthorization.AdministratorPolicy)
            .Produces<IReadOnlyList<StorageBackupDescriptor>>();

        app.MapPost("/api/storage/backups", async (StorageBackupCreateRequest? request, StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CreateBackupAsync(request?.IncludeArtifacts, ct)))
            .RequireAdministrator(StorageAudit.BackupCreate)
            .Produces<StorageBackupDescriptor>();

        app.MapDelete("/api/storage/backups/{backupId}", async (string backupId, HttpContext http, StorageApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, backupId);
            await service.DeleteBackupAsync(backupId, ct);
            return Results.NoContent();
        }).RequireAdministrator(StorageAudit.BackupDelete)
          .WithCriticalAction(CriticalActionCatalog.ResultsDelete)
          .WithIdempotency();

        app.MapPost("/api/storage/restore", async (StorageRestoreRequest request, HttpContext http, TaskStatusService tasks, StorageApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.BackupId);
            return Results.Ok(await tasks.TrackAsync("storage.restore", http, request.BackupId, () => service.RestoreBackupAsync(request, ct), ct));
        }).RequireAdministrator(StorageAudit.Restore)
          .WithCriticalAction(CriticalActionCatalog.BackupRestore)
          .WithIdempotency()
          .Produces<StorageRestoreResult>();

        app.MapPost("/api/storage/backups/{backupId}/drill", async (string backupId, HttpContext http, StorageApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, backupId);
            return Results.Ok(await service.RunBackupDrillAsync(backupId, ct));
        }).RequireAdministrator(StorageAudit.BackupDrill)
          .WithIdempotency()
          .Produces<BackupRestoreDrillReport>();

        app.MapGet("/api/storage/retention/policies", (StorageApplicationService service, string? jobId, string? stationId, string? productCode) =>
            Results.Ok(service.GetRetentionPolicies(jobId, stationId, productCode)))
            .RequireAuthorization(StorageAuthorization.EngineerPolicy);

        app.MapPost("/api/storage/tiering/run", async (StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.RunTieringAsync(ct)))
            .RequireAdministrator(StorageAudit.TieringRun)
            .WithIdempotency()
            .Produces<TieringMigrationSummary>();

        app.MapGet("/api/storage/deletion-audits", async (int? take, StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListDeletionAuditsAsync(take, ct)))
            .RequireAuthorization(StorageAuthorization.EngineerPolicy)
            .Produces<IReadOnlyList<TraceDeletionAuditRecord>>();

        app.MapPost("/api/storage/maintenance/recover", async (StorageApplicationService service, HttpContext http, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, "storage-failure-lock");
            return Results.Ok(await service.VerifyRecoveryAsync(ct));
        }).RequireAdministrator(StorageAudit.MaintenanceRecover);

        return app;
    }

    public static IEndpointRouteBuilder MapMediaRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/media/status", (StorageApplicationService service) => Results.Ok(service.GetMediaStatus()))
            .Produces<MediaLibraryStatus>();
        app.MapGet("/api/media/collections", (StorageApplicationService service) => Results.Ok(service.ListMediaCollections()))
            .Produces<IReadOnlyList<MediaCollectionDescriptor>>();
        app.MapGet("/api/media/sources", (StorageApplicationService service) => Results.Ok(service.ListMediaSources()))
            .Produces<IReadOnlyList<MediaSourceDescriptor>>()
            .RequireEngineer(StorageAudit.MediaSourceRead);
        app.MapGet("/api/media/linked-sources", (StorageApplicationService service) => Results.Ok(service.ListMediaLinkedSources()))
            .Produces<IReadOnlyList<MediaLinkedSourceDescriptor>>()
            .RequireEngineer(StorageAudit.MediaLinkRead);
        app.MapGet("/api/media/linked-sources/items", (string name, string? search, int? skip, int? take, HttpContext http, StorageApplicationService service) =>
        {
            var page = service.ListLinkedSourceItems(name, search, skip, take);
            http.Response.Headers["X-Total-Count"] = page.Total.ToString(CultureInfo.InvariantCulture);
            return Results.Ok(page.Items);
        }).Produces<IReadOnlyList<MediaItemDescriptor>>().RequireEngineer(StorageAudit.MediaLinkRead);

        app.MapGet("/api/media/linked-sources/preview", (string name, string path, StorageApplicationService service) =>
        {
            var physical = service.ResolveLinkedSourceItemPath(name, path);
            return Results.File(physical, ResolveImageContentType(physical), enableRangeProcessing: false);
        }).RequireEngineer(StorageAudit.MediaLinkRead);

        app.MapGet("/api/media/linked-sources/thumbnail", async (string name, string path, StorageApplicationService service, CancellationToken ct) =>
        {
            var physical = await service.ResolveLinkedSourceThumbnailPathAsync(name, path, ct);
            return Results.File(physical, "image/jpeg", enableRangeProcessing: false);
        }).Produces(StatusCodes.Status200OK).RequireEngineer(StorageAudit.MediaLinkRead);

        app.MapGet("/api/media/items", (
            string? collection, string? label, string? search, int? minWidth, int? maxWidth,
            DateTimeOffset? modifiedAfter, DateTimeOffset? modifiedBefore, int? skip, int? take,
            HttpContext http, StorageApplicationService service) =>
        {
            var page = service.ListMediaItems(collection, label, search, minWidth, maxWidth, modifiedAfter, modifiedBefore, skip, take);
            http.Response.Headers["X-Total-Count"] = page.Total.ToString(CultureInfo.InvariantCulture);
            return Results.Ok(page.Items);
        }).Produces<IReadOnlyList<MediaItemDescriptor>>();

        app.MapGet("/api/media/preview", (string path, StorageApplicationService service) =>
        {
            var physical = service.ResolveMediaItemPath(path);
            return Results.File(physical, ResolveImageContentType(physical), enableRangeProcessing: false);
        });

        app.MapGet("/api/media/thumbnail", async (string path, StorageApplicationService service, CancellationToken ct) =>
        {
            var physical = await service.ResolveMediaThumbnailPathAsync(path, ct);
            return Results.File(physical, "image/jpeg", enableRangeProcessing: false);
        }).Produces(StatusCodes.Status200OK);

        app.MapPost("/api/media/collections", async (MediaCollectionCreateRequest request, StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CreateMediaCollectionAsync(request.Name, ct)))
            .Produces<MediaCollectionDescriptor>().RequireEngineer(StorageAudit.MediaCollectionCreate);

        app.MapPost("/api/media/linked-sources", async (MediaLinkedSourceCreateRequest request, StorageApplicationService service, HttpContext http, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.Name);
            return Results.Ok(await service.LinkMediaDirectoryAsync(request, http.User.Identity?.Name, ct));
        }).Produces<MediaLinkedSourceDescriptor>().RequireEngineer(StorageAudit.MediaLinkCreate);

        app.MapPost("/api/media/import", async (HttpRequest request, HttpContext http, StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ImportMediaAsync(request, http, ct)))
            .Produces<IReadOnlyList<MediaItemDescriptor>>()
            .RequireEngineer(StorageAudit.MediaImport)
            .RequireRateLimiting("media-import");

        app.MapDelete("/api/media/linked-sources", async (string name, StorageApplicationService service, CancellationToken ct) =>
            await service.UnlinkMediaDirectoryAsync(name, ct) ? Results.NoContent() : Results.NotFound())
            .RequireEngineer(StorageAudit.MediaLinkDelete);

        app.MapDelete("/api/media/items", async (string path, StorageApplicationService service, CancellationToken ct) =>
        {
            await service.DeleteMediaItemAsync(path, ct);
            return Results.NoContent();
        }).RequireEngineer(StorageAudit.MediaItemDelete);

        app.MapPost("/api/media/bulk", async (MediaBulkRequest request, StorageApplicationService service, HttpContext http, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, $"{request.Action}:{request.Paths.Length}");
            return Results.Ok(await service.BulkUpdateMediaAsync(request, ct));
        }).Produces<MediaBulkResult>().RequireEngineer(StorageAudit.MediaBulk);

        app.MapGet("/api/media/manifest", async (string collection, StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CreateMediaManifestAsync(collection, ct)))
            .Produces<MediaManifest>().RequireEngineer(StorageAudit.MediaManifestRead);

        app.MapPost("/api/media/manifest/verify", async (string collection, MediaManifest manifest, StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.VerifyMediaManifestAsync(collection, manifest, ct)))
            .Produces<MediaManifestVerification>().RequireEngineer(StorageAudit.MediaManifestVerify);

        app.MapGet("/api/media/integrity", async (StorageApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.AuditMediaIntegrityAsync(ct)))
            .Produces<MediaIntegrityReport>().RequireEngineer(StorageAudit.MediaIntegrityRead);

        app.MapPost("/api/media/maintenance", async (HttpContext http, StorageApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, "media-index+thumbnails");
            return Results.Ok(await service.RepairMediaIndexAsync(ct));
        }).Produces<MediaMaintenanceResult>().RequireAdministrator(StorageAudit.MediaMaintenance);

        return app;
    }

    private static string ResolveImageContentType(string physical)
        => Path.GetExtension(physical).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".bmp" => "image/bmp",
            ".tif" or ".tiff" => "image/tiff",
            _ => "image/jpeg"
        };
}
