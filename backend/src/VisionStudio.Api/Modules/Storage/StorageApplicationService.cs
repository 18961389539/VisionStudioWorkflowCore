using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api.Modules.Storage;

public sealed class StorageApplicationService(
    TraceabilityStore traces,
    SqliteMetadataDatabase database,
    IVisionStudioDbFactory dbFactory,
    StorageCapacityService capacity,
    StorageBackupService backups,
    ArtifactTieringService tiering,
    StorageMaintenanceCoordinator coordinator,
    IOptionsMonitor<TraceRetentionOptions> retention,
    MediaLibraryService media,
    ProductionRuntimeService production,
    StorageValidator validator)
{
    public Task<TraceStorageStatus> GetStatusAsync(CancellationToken ct)
        => traces.StorageStatusAsync(ct);

    public Task<SchemaMigrationStatus> GetSchemaStatusAsync(CancellationToken ct)
        => database.GetSchemaStatusAsync(ct);

    public Task<StorageCapacityStatus> RefreshCapacityAsync(CancellationToken ct)
        => capacity.RefreshAsync(ct);

    public async Task<StorageCleanupResponse> CleanupAsync(CancellationToken ct)
    {
        var changed = await traces.CleanupAsync(ct);
        return new StorageCleanupResponse(changed, await capacity.RefreshAsync(ct));
    }

    public Task<IReadOnlyList<StorageBackupDescriptor>> ListBackupsAsync(CancellationToken ct)
        => backups.ListAsync(ct);

    public Task<StorageBackupDescriptor> CreateBackupAsync(bool? includeArtifacts, CancellationToken ct)
        => backups.CreateAsync(includeArtifacts, ct);

    public Task DeleteBackupAsync(string backupId, CancellationToken ct)
        => backups.DeleteAsync(backupId, ct);

    public Task<StorageRestoreResult> RestoreBackupAsync(StorageRestoreRequest request, CancellationToken ct)
        => backups.RestoreAsync(request, ct);

    public Task<BackupRestoreDrillReport> RunBackupDrillAsync(string backupId, CancellationToken ct)
        => backups.RunRestoreDrillAsync(backupId, ct);

    public object GetRetentionPolicies(string? jobId, string? stationId, string? productCode)
    {
        var opts = retention.CurrentValue;
        return new
        {
            global = opts,
            effective = opts.Resolve(jobId, stationId, productCode)
        };
    }

    public Task<TieringMigrationSummary> RunTieringAsync(CancellationToken ct)
        => tiering.MigrateAsync(ct);

    public async Task<IReadOnlyList<TraceDeletionAuditRecord>> ListDeletionAuditsAsync(int? take, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var limit = Math.Clamp(take ?? 100, 1, 500);
        return await db.TraceDeletionAudits
            .OrderByDescending(x => x.DeletedAt)
            .Take(limit)
            .Select(x => new TraceDeletionAuditRecord(
                x.Id, x.RunId, x.StartedAt, x.Disposition, x.PreviousTier,
                x.DeletedAt, x.Reason, x.DeletedBy, x.RecordSha256, x.ArtifactBytesFreed))
            .ToListAsync(ct);
    }

    public async Task<StorageRecoveryCheckResult> VerifyRecoveryAsync(CancellationToken ct)
    {
        if (!coordinator.IsFailureLocked)
            return new StorageRecoveryCheckResult(false, coordinator.IsMaintenanceActive, coordinator.Reason);

        var dataRoot = database.DataRoot;
        var artifactsRoot = Path.Combine(dataRoot, "artifacts");
        var problems = new List<string>();
        var databaseReadable = false;

        try
        {
            await using var connection = await database.OpenConnectionAsync(ct);
            databaseReadable = true;

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT version FROM schema_info WHERE id=1;";
                var value = await command.ExecuteScalarAsync(ct);
                var text = value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
                if (text is null || !long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) || version < 1 || version > database.CurrentSchemaVersion)
                    problems.Add($"schema_info.version is missing or invalid ('{text ?? "null"}'); the database is not a usable metadata database");
            }

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA quick_check;";
                var result = Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                    problems.Add($"SQLite quick_check reported '{result}'");
            }

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('schema_info','run_traces');";
                var tables = Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                if (tables < 2) problems.Add("required metadata tables (schema_info, run_traces) are missing");
            }
        }
        catch (Exception ex)
        {
            problems.Add($"database is not readable: {ex.Message}");
        }

        if (!Directory.Exists(artifactsRoot))
        {
            problems.Add($"artifacts root '{artifactsRoot}' is missing; restore it from the preserved copies before clearing the lock");
        }
        else if (databaseReadable && problems.Count == 0)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var previewPaths = await db.RunTraces
                    .Where(x => x.HasPreview && x.PreviewRelativePath != null)
                    .Select(x => x.PreviewRelativePath!)
                    .ToListAsync(ct);
                var replayPaths = await db.RunTraces
                    .Where(x => x.HasReplayInput && x.ReplayRelativePath != null)
                    .Select(x => x.ReplayRelativePath!)
                    .ToListAsync(ct);
                var framesetPaths = await db.RunTraces
                    .Where(x => x.HasReplayFrameSet && x.ReplayFrameSetRelativePath != null)
                    .Select(x => x.ReplayFrameSetRelativePath!)
                    .ToListAsync(ct);
                var allPaths = previewPaths.Concat(replayPaths).Concat(framesetPaths).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var checkedCount = 0;
                var missing = new List<string>();
                foreach (var relative in allPaths)
                {
                    checkedCount++;
                    var normalized = relative.Replace('\\', '/');
                    if (Path.IsPathRooted(normalized) || normalized.Split('/').Any(part => part is ".." or "."))
                    {
                        missing.Add(relative);
                        continue;
                    }
                    var candidate = Path.GetFullPath(Path.Combine(artifactsRoot,
                        normalized.Replace('/', Path.DirectorySeparatorChar)));
                    if (!candidate.StartsWith(Path.GetFullPath(artifactsRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        missing.Add(relative);
                        continue;
                    }
                    if (!File.Exists(candidate)) missing.Add(relative);
                }
                if (missing.Count > 0)
                    problems.Add($"{missing.Count} of {checkedCount} artifact references point to files that do not exist " +
                                 $"(e.g. '{missing[0]}'); the database and on-disk assets are not the same restored generation");

                var artifactsPrefix = Path.GetFullPath(artifactsRoot) + Path.DirectorySeparatorChar;
                foreach (var relative in framesetPaths)
                {
                    var normalized = relative.Replace('\\', '/');
                    if (Path.IsPathRooted(normalized) || normalized.Split('/').Any(part => part is ".." or ".")) continue;
                    var candidate = Path.GetFullPath(Path.Combine(artifactsRoot,
                        normalized.Replace('/', Path.DirectorySeparatorChar)));
                    if (!candidate.StartsWith(artifactsPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate)) continue;
                    try
                    {
                        await ReplayFrameSetManifest.ValidateStoredAsync(candidate, artifactsRoot, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        problems.Add($"FrameSet evidence '{relative}' failed integrity verification: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                problems.Add($"artifact reference verification failed: {ex.Message}");
            }
        }

        if (problems.Count > 0)
            throw new ApiConflictException(
                "Storage recovery checks failed; the failure lock stays engaged: " + string.Join("; ", problems) + ".");

        var transaction = coordinator.ReadTransaction();
        if (coordinator.HasRestoreTransactionMarker && transaction is null)
            throw new ApiConflictException("The restore transaction marker exists but cannot be read; preserve it and use the full administrator restore path to recover from a verified backup.");
        if (transaction is not null)
        {
            throw new ApiConflictException("An unresolved restore transaction is present " +
                $"(backup '{transaction.BackupId}', stage '{transaction.Stage}'). Use the administrator full-restore endpoint " +
                "to restore a hash-verified backup; this verification endpoint will not discard transaction evidence.");
        }
        throw new ApiConflictException("Storage checks passed, but there is no hash-verified restore manifest proving a complete database and system-asset generation. " +
            "Use the administrator full-restore endpoint; this endpoint never clears a failure lock without transaction evidence.");
    }

    public MediaLibraryStatus GetMediaStatus() => media.Status();
    public IReadOnlyList<MediaCollectionDescriptor> ListMediaCollections() => media.ListCollections();
    public IReadOnlyList<MediaSourceDescriptor> ListMediaSources() => media.ListSources();
    public IReadOnlyList<MediaLinkedSourceDescriptor> ListMediaLinkedSources() => media.ListLinkedSources();
    public MediaItemPage ListLinkedSourceItems(string name, string? search, int? skip, int? take)
        => media.ListLinkedSourceItems(name, search, skip ?? 0, take ?? 50);
    public string ResolveLinkedSourceItemPath(string name, string path)
        => media.ResolveLinkedSourceItemPath(name, path);
    public Task<string> ResolveLinkedSourceThumbnailPathAsync(string name, string path, CancellationToken ct)
        => media.ResolveLinkedSourceThumbnailPathAsync(name, path, ct);
    public MediaItemPage ListMediaItems(string? collection, string? label, string? search, int? minWidth, int? maxWidth, DateTimeOffset? modifiedAfter, DateTimeOffset? modifiedBefore, int? skip, int? take)
        => media.ListItems(collection, label, skip ?? 0, take ?? 200, search, minWidth, maxWidth, modifiedAfter, modifiedBefore);
    public string ResolveMediaItemPath(string path) => media.ResolveItemPath(path);
    public Task<string> ResolveMediaThumbnailPathAsync(string path, CancellationToken ct)
        => media.ResolveThumbnailPathAsync(path, ct);
    public Task<MediaCollectionDescriptor> CreateMediaCollectionAsync(string name, CancellationToken ct)
        => media.CreateCollectionAsync(name, ct);

    public Task<MediaLinkedSourceDescriptor> LinkMediaDirectoryAsync(MediaLinkedSourceCreateRequest request, string? actor, CancellationToken ct)
    {
        production.EnsureMediaMutationAllowed(request.Path);
        return media.LinkDirectoryAsync(request.Name, request.Path, ct, actor);
    }

    public async Task<IReadOnlyList<MediaItemDescriptor>> ImportMediaAsync(HttpRequest request, HttpContext http, CancellationToken ct)
    {
        validator.ValidateMediaImportRequest(request, media);
        var form = await request.ReadFormAsync(ct);
        var (collection, label) = validator.ValidateMediaImportForm(form, media);
        production.EnsureMediaMutationAllowed(media.ToMediaUri(collection));
        AuditContext.SetTarget(http, $"{collection}:{form.Files.Count}");

        var imported = new List<MediaItemDescriptor>();
        var relativePaths = form["relativePaths"].ToArray();
        if (relativePaths.Length != 0 && relativePaths.Length != form.Files.Count)
            throw new ApiValidationException("relativePaths count must match uploaded file count.");
        for (var index = 0; index < form.Files.Count; index++)
        {
            var file = form.Files[index];
            await using var stream = file.OpenReadStream();
            var relativePath = relativePaths.Length == 0
                ? file.FileName
                : relativePaths[index]?.ToString() ?? file.FileName;
            imported.Add(await media.ImportAsync(
                collection,
                label,
                relativePath,
                stream,
                file.Length,
                ct,
                idempotentRelativePath: true,
                importedBy: http.User.Identity?.Name));
        }
        return imported;
    }

    public Task<bool> UnlinkMediaDirectoryAsync(string name, CancellationToken ct)
    {
        production.EnsureMediaMutationAllowed($"media://linked/{name}");
        return media.UnlinkDirectoryAsync(name, ct);
    }

    public Task DeleteMediaItemAsync(string path, CancellationToken ct)
    {
        production.EnsureMediaMutationAllowed(media.ToMediaUri(path));
        return media.DeleteItemAsync(path, ct);
    }

    public Task<MediaBulkResult> BulkUpdateMediaAsync(MediaBulkRequest request, CancellationToken ct)
    {
        foreach (var path in request.Paths)
            production.EnsureMediaMutationAllowed(media.ToMediaUri(path));
        return media.BulkUpdateAsync(request, ct);
    }

    public Task<MediaManifest> CreateMediaManifestAsync(string collection, CancellationToken ct)
        => media.CreateManifestAsync(collection, ct);

    public Task<MediaManifestVerification> VerifyMediaManifestAsync(string collection, MediaManifest manifest, CancellationToken ct)
        => media.VerifyManifestAsync(collection, manifest, ct);

    public Task<MediaIntegrityReport> AuditMediaIntegrityAsync(CancellationToken ct)
        => media.AuditIntegrityAsync(ct);

    public Task<MediaMaintenanceResult> RepairMediaIndexAsync(CancellationToken ct)
        => media.RepairIndexAsync(ct);
}
