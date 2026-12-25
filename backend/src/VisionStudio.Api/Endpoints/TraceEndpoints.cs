using Microsoft.EntityFrameworkCore;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api.Endpoints;

public sealed record StorageBackupCreateRequest(bool? IncludeArtifacts = null);
public sealed record StorageCleanupResponse(int Changed, StorageCapacityStatus Capacity);

public static class TraceEndpoints
{
    public static IEndpointRouteBuilder MapTraceEndpoints(this IEndpointRouteBuilder app)
    {
        // 结果读取（P3-6）：人类 Operator 及以上，或服务令牌 results:read（MES 取结果）。
        // 服务令牌的每次读取进审计 trace.read，人类轮询不写审计。
        app.MapGet("/api/traces", async (int? take, string? jobId, string? disposition, TraceabilityStore traces, CancellationToken ct) =>
            Results.Ok(await traces.ListAsync(take ?? 100, jobId, disposition, ct)))
            .RequireResultsRead("trace.read", "trace").Produces<IReadOnlyList<RunTraceRecord>>();

        app.MapGet("/api/traces/page", async (
            int? offset, int? limit,
            string? jobId, int? jobVersion, string? disposition, string? executionStatus,
            string? source, string? runIdPrefix, string? workflow, string? errorCode,
            DateTimeOffset? from, DateTimeOffset? to, bool? includeReports,
            TraceabilityStore traces, CancellationToken ct) =>
        {
            // includeReports=false 时列表只返回元数据（逐节点报告另取详情），
            // 50 条记录 × 每条的 NodeReports 是追溯面板最大的响应体来源。
            var query = new TraceQuery(
                offset ?? 0, limit ?? 50, jobId, jobVersion, disposition,
                executionStatus, source, runIdPrefix, workflow, errorCode, from, to, includeReports ?? true);
            return Results.Ok(await traces.PageAsync(query, ct));
        }).RequireResultsRead("trace.read", "trace").Produces<TracePage>();

        // 统计与列表共用同一组过滤谓词：带上任一过滤参数即按筛选口径统计；
        // allTime 显式请求无时间限制；否则无筛选时保留旧的“近 N 天”口径。
        app.MapGet("/api/traces/stats", async (
            int? days, bool? allTime,
            string? jobId, int? jobVersion, string? disposition, string? executionStatus,
            string? source, string? runIdPrefix, string? workflow, string? errorCode,
            DateTimeOffset? from, DateTimeOffset? to,
            TraceabilityStore traces, CancellationToken ct) =>
        {
            var filtered = allTime == true || jobId is not null || jobVersion is not null || disposition is not null ||
                executionStatus is not null || source is not null || runIdPrefix is not null ||
                workflow is not null || errorCode is not null || from is not null || to is not null;
            return Results.Ok(filtered
                ? await traces.StatsAsync(new TraceQuery(0, 0, jobId, jobVersion, disposition, executionStatus, source, runIdPrefix, workflow, errorCode, from, to), ct)
                : await traces.StatsAsync(days ?? 7, ct));
        }).RequireResultsRead("trace.read", "trace").Produces<TraceStats>();

        app.MapGet("/api/traces/{runId}", async (string runId, TraceabilityStore traces, CancellationToken ct) =>
        {
            var trace = await traces.GetAsync(runId, ct);
            return trace is null ? Results.NotFound() : Results.Ok(trace);
        }).RequireResultsRead("trace.read", "trace").Produces<RunTraceRecord>();

        app.MapGet("/api/traces/{runId}/observability", async (string runId, int? days, int? history, RunObservabilityService observability, CancellationToken ct) =>
            Results.Ok(await observability.GetAsync(runId, days ?? 7, history ?? 100, ct)))
            .Produces<RunObservabilitySnapshot>();

        app.MapGet("/api/traces/{runId}/compare", async (string runId, string? baselineRunId, TraceAnalysisService analysis, CancellationToken ct) =>
            Results.Ok(await analysis.CompareAsync(runId, baselineRunId, ct)))
            .Produces<RunTraceComparison>();

        app.MapGet("/api/traces/{runId}/failure-signature", async (string runId, int? days, int? take, TraceAnalysisService analysis, CancellationToken ct) =>
            Results.Ok(await analysis.AnalyzeFailureAsync(runId, days ?? 30, take ?? 12, ct)))
            .Produces<FailureSignatureAnalysis>();

        app.MapPut("/api/traces/{runId}/disposition", async (
            string runId,
            UpdateDispositionRequest request,
            HttpContext context,
            TraceabilityStore traces,
            VisionStudio.Api.Operations.FailureAnalysisCenterService failureAnalysis,
            CancellationToken ct) =>
        {
            var existing = await traces.GetAsync(runId, ct);
            var previousDisposition = existing?.Disposition ?? "UNKNOWN";
            var updated = await traces.UpdateDispositionAsync(runId, request, ct, context.User.Identity?.Name);
            if ((string.Equals(previousDisposition, "NG", StringComparison.OrdinalIgnoreCase) && string.Equals(updated.Disposition, "OK", StringComparison.OrdinalIgnoreCase))
                || (string.Equals(previousDisposition, "OK", StringComparison.OrdinalIgnoreCase) && string.Equals(updated.Disposition, "NG", StringComparison.OrdinalIgnoreCase)))
            {
                // 判定修正已成功落库；失败分析是旁路增强，不能推翻主写结果。
                try { await failureAnalysis.AnalyzeTraceAsync(runId, previousDisposition, updated.Disposition, ct); } catch { /* best-effort: 主写成功，旁路分析失败不回滚 */ }
            }
            return Results.Ok(updated);
        })
            .RequireOperator("trace.disposition.update", "trace")
            .Produces<RunTraceRecord>();

        app.MapGet("/api/traces/{runId}/preview", (string runId, TraceabilityStore traces) =>
        {
            var path = traces.FindPreviewPath(runId);
            return path is null ? Results.NotFound() : Results.File(path, "image/jpeg");
        });

        app.MapGet("/api/traces/{runId}/workflow", async (string runId, TraceabilityStore traces, CancellationToken ct) =>
        {
            var workflow = await traces.GetWorkflowSnapshotAsync(runId, ct);
            return workflow is null ? Results.NotFound() : Results.Ok(workflow);
        }).Produces<WorkflowDefinition>();

        app.MapGet("/api/traces/{runId}/dependencies", async (string runId, TraceabilityStore traces, CancellationToken ct) =>
        {
            var manifest = await traces.GetDependencyManifestAsync(runId, ct);
            return manifest is null ? Results.NotFound() : Results.Ok(manifest);
        }).RequireAuthorization(SecurityPolicies.Engineer).Produces<RuntimeDependencyManifest>();

        app.MapGet("/api/traces/{runId}/overlays", async (string runId, TraceabilityStore traces, CancellationToken ct) =>
        {
            var overlays = await traces.GetOverlaysAsync(runId, ct);
            return overlays is null ? Results.NotFound() : Results.Ok(overlays);
        }).Produces<IReadOnlyList<VisionOverlay>>();

        app.MapGet("/api/storage/status", async (TraceabilityStore traces, CancellationToken ct) =>
            Results.Ok(await traces.StorageStatusAsync(ct))).Produces<TraceStorageStatus>();

        app.MapGet("/api/storage/schema", async (SqliteMetadataDatabase database, CancellationToken ct) =>
            Results.Ok(await database.GetSchemaStatusAsync(ct))).RequireAuthorization(SecurityPolicies.Engineer)
            .Produces<SchemaMigrationStatus>();

        app.MapGet("/api/storage/capacity", async (StorageCapacityService capacity, CancellationToken ct) =>
            Results.Ok(await capacity.RefreshAsync(ct))).Produces<StorageCapacityStatus>();

        app.MapPost("/api/storage/cleanup", async (HttpContext http, TaskStatusService tasks, TraceabilityStore traces, StorageCapacityService capacity, CancellationToken ct) =>
        {
            var response = await tasks.TrackAsync("storage.cleanup", http, "traces", async () =>
            {
                var changed = await traces.CleanupAsync(ct);
                return new StorageCleanupResponse(changed, await capacity.RefreshAsync(ct));
            }, ct);
            return Results.Ok(response);
        }).RequireAdministrator("storage.cleanup", "storage")
          .WithCriticalAction(CriticalActionCatalog.ResultsDelete)
          .WithIdempotency()
          .Produces<StorageCleanupResponse>();

        app.MapGet("/api/storage/backups", async (StorageBackupService backups, CancellationToken ct) =>
            Results.Ok(await backups.ListAsync(ct))).RequireAuthorization(SecurityPolicies.Administrator)
            .Produces<IReadOnlyList<StorageBackupDescriptor>>();

        app.MapPost("/api/storage/backups", async (StorageBackupCreateRequest? request, StorageBackupService backups, CancellationToken ct) =>
            Results.Ok(await backups.CreateAsync(request?.IncludeArtifacts, ct)))
            .RequireAdministrator("storage.backup.create", "storage").Produces<StorageBackupDescriptor>();

        app.MapDelete("/api/storage/backups/{backupId}", async (string backupId, HttpContext http, StorageBackupService backups, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, backupId);
            await backups.DeleteAsync(backupId, ct);
            return Results.NoContent();
        }).RequireAdministrator("storage.backup.delete", "storage").WithCriticalAction(CriticalActionCatalog.ResultsDelete).WithIdempotency();

        app.MapPost("/api/storage/restore", async (StorageRestoreRequest request, HttpContext http, TaskStatusService tasks, StorageBackupService backups, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.BackupId);
            return Results.Ok(await tasks.TrackAsync("storage.restore", http, request.BackupId, () => backups.RestoreAsync(request, ct), ct));
        }).RequireAdministrator("storage.restore", "storage").WithCriticalAction(CriticalActionCatalog.BackupRestore).WithIdempotency().Produces<StorageRestoreResult>();

        app.MapPost("/api/storage/backups/{backupId}/drill", async (string backupId, HttpContext http, StorageBackupService backups, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, backupId);
            return Results.Ok(await backups.RunRestoreDrillAsync(backupId, ct));
        }).RequireAdministrator("storage.backup.drill", "storage").WithIdempotency().Produces<BackupRestoreDrillReport>();

        app.MapGet("/api/storage/retention/policies", (Microsoft.Extensions.Options.IOptionsMonitor<TraceRetentionOptions> retention, string? jobId, string? stationId, string? productCode) =>
        {
            var opts = retention.CurrentValue;
            return Results.Ok(new
            {
                global = opts,
                effective = opts.Resolve(jobId, stationId, productCode)
            });
        }).RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/storage/tiering/run", async (ArtifactTieringService tiering, CancellationToken ct) =>
            Results.Ok(await tiering.MigrateAsync(ct)))
            .RequireAdministrator("storage.tiering.run", "storage").WithIdempotency().Produces<TieringMigrationSummary>();

        app.MapGet("/api/storage/deletion-audits", async (int? take, IVisionStudioDbFactory dbFactory, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var limit = Math.Clamp(take ?? 100, 1, 500);
            var rows = await db.TraceDeletionAudits
                .OrderByDescending(x => x.DeletedAt)
                .Take(limit)
                .Select(x => new TraceDeletionAuditRecord(
                    x.Id, x.RunId, x.StartedAt, x.Disposition, x.PreviousTier,
                    x.DeletedAt, x.Reason, x.DeletedBy, x.RecordSha256, x.ArtifactBytesFreed))
                .ToListAsync(ct);
            return Results.Ok(rows);
        }).RequireAuthorization(SecurityPolicies.Engineer).Produces<IReadOnlyList<TraceDeletionAuditRecord>>();

        app.MapPost("/api/traces/export", async (TraceExportRequest request, TraceArchiveService archives, CancellationToken ct) =>
            Results.Ok(await archives.ExportOrArchiveAsync(request with { MarkAsArchived = false, PurgeLocalArtifactsAfterArchive = false }, ct)))
            .RequireAuthorization(SecurityPolicies.Engineer).Produces<TraceArchiveDescriptor>();

        app.MapPost("/api/traces/{runId}/export", async (string runId, TraceSingleRunExportRequest? request, TraceArchiveService archives, CancellationToken ct) =>
            Results.Ok(await archives.ExportSingleRunAsync(runId, request, ct)))
            .RequireAuthorization(SecurityPolicies.Engineer).Produces<TraceArchiveDescriptor>();

        app.MapPost("/api/traces/{runId}/debug-package", async (string runId, TraceDebugPackageRequest? request, TraceDebugPackageService debugPkg, CancellationToken ct) =>
        {
            var (bytes, fileName) = await debugPkg.CreateAsync(runId, request, ct);
            return Results.File(bytes, "application/zip", fileName);
        }).RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/traces/archive", async (TraceExportRequest request, HttpContext http, TraceArchiveService archives, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, "trace-archive");
            return Results.Ok(await archives.ExportOrArchiveAsync(request with { MarkAsArchived = true }, ct));
        }).RequireAdministrator("trace.archive", "trace").WithIdempotency().Produces<TraceArchiveDescriptor>();

        app.MapPost("/api/traces/index/rebuild", async (HttpContext http, TraceFileIndexService indexService, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, "trace-file-index-rebuild");
            return Results.Ok(await indexService.RebuildIndexAsync(ct));
        }).RequireAdministrator("trace.index.rebuild", "trace").WithIdempotency().Produces<TraceFileIndexRebuildResult>();

        app.MapGet("/api/traces/archives", async (TraceArchiveService archives, CancellationToken ct) =>
            Results.Ok(await archives.ListArchivesAsync(ct)))
            .RequireAuthorization(SecurityPolicies.Engineer).Produces<IReadOnlyList<TraceArchiveDescriptor>>();

        app.MapGet("/api/traces/archives/{archiveId}/download", (string archiveId, TraceArchiveService archives) =>
        {
            var path = archives.FindArchivePath(archiveId);
            return path is null ? Results.NotFound() : Results.File(path, "application/zip", $"{archiveId}.vsarchive");
        }).RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/traces/archives/{archiveId}/verify", async (string archiveId, TraceArchiveService archives, CancellationToken ct) =>
            Results.Ok(await archives.VerifyArchiveAsync(archiveId, ct)))
            .RequireAuthorization(SecurityPolicies.Engineer).Produces<TraceArchiveVerificationReport>();

        app.MapGet("/api/traces/{runId}/integrity", async (string runId, TraceIntegrityService integrity, CancellationToken ct) =>
            Results.Ok(await integrity.VerifyRunAsync(runId, ct)))
            .RequireResultsRead("trace.read", "trace").Produces<RunIntegrityReport>();

        app.MapPost("/api/traces/integrity/verify", async (TraceIntegrityVerifyRequest? request, TraceIntegrityService integrity, CancellationToken ct) =>
            Results.Ok(await integrity.VerifyBatchAsync(request, ct)))
            .RequireAuthorization(SecurityPolicies.Engineer).Produces<TraceIntegrityBatchReport>();

        // F03：受控恢复入口——失败锁激活时唯一仍可达的维护端点（中间件豁免使其在维护激活时
        // 仍可登录并核对）。Q07：本端点**只做核验与诊断，永不直接清除失败锁**：没有哈希校验的
        // 恢复事务证据时，"数据库可打开、资产齐全"无法证明 DB 与磁盘资产是同一代，盲目解锁会把
        // 混合状态当成已验证恢复。解锁的唯一路径是管理员完整恢复端点——StorageBackupService
        // 在校验并安装哈希匹配的备份后调用 ClearFailureLock。
        app.MapPost("/api/storage/maintenance/recover", async (StorageMaintenanceCoordinator coordinator, SqliteMetadataDatabase database,
            IVisionStudioDbFactory dbFactory, HttpContext http, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, "storage-failure-lock");
            if (!coordinator.IsFailureLocked)
                return Results.Ok(new { recovered = false, maintenanceActive = coordinator.IsMaintenanceActive, reason = coordinator.Reason });

            var dataRoot = database.DataRoot;
            var artifactsRoot = Path.Combine(dataRoot, "artifacts");
            var problems = new List<string>();
            var databaseReadable = false;

            try
            {
                await using var connection = await database.OpenConnectionAsync(ct);
                databaseReadable = true;

                // 1) schema 版本必须存在且有效（旧实现丢弃了查询返回值——空表/异常值同样算"可读"）。
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT version FROM schema_info WHERE id=1;";
                    var value = await command.ExecuteScalarAsync(ct);
                    var text = value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
                    if (text is null || !long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var version) || version < 1 || version > database.CurrentSchemaVersion)
                        problems.Add($"schema_info.version is missing or invalid ('{text ?? "null"}'); the database is not a usable metadata database");
                }

                // 2) SQLite 页级完整性（quick_check；"ok" 之外的任何结果都不放行）。
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA quick_check;";
                    var result = Convert.ToString(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
                    if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                        problems.Add($"SQLite quick_check reported '{result}'");
                }

                // 3) 关键表必须存在（空库/被截断的恢复不是"可解锁"状态）。
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('schema_info','run_traces');";
                    var tables = Convert.ToInt64(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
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
                // 4) 附件引用一致性抽样：恢复后的追溯记录若指向缺失文件，说明 DB 与资产不是同一份
                //    恢复版本（典型混合状态），绝不解锁。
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
                // Presence/readability cannot prove which generation was installed. An unresolved
                // transaction can only be retired by a new full restore from a hash-verified backup;
                // this endpoint must never turn an operator click into evidence.
                throw new ApiConflictException("An unresolved restore transaction is present " +
                    $"(backup '{transaction.BackupId}', stage '{transaction.Stage}'). Use the administrator full-restore endpoint " +
                    "to restore a hash-verified backup; this verification endpoint will not discard transaction evidence.");
            }
            // With no durable restore intent there is no trusted generation manifest to compare the
            // system assets against. Readability and a populated artifact tree cannot prove rollback.
            throw new ApiConflictException("Storage checks passed, but there is no hash-verified restore manifest proving a complete database and system-asset generation. " +
                "Use the administrator full-restore endpoint; this endpoint never clears a failure lock without transaction evidence.");
        }).RequireAdministrator("storage.maintenance.recover", "storage");

        return app;
    }
}
