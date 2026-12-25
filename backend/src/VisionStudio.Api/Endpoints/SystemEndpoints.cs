using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using VisionStudio.Abstractions;
using VisionStudio.Api.Contracts;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Api.Endpoints;

public sealed record CatalogMetaResponse(int SchemaVersion, string Hash, int NodeCount, int BuiltInNodeCount, int PluginNodeCount);
public sealed record HostModeStatus(bool RuntimeOnly, string Mode);
public sealed record SystemComponentItem(string Name, string Version, string Kind, string? Sha256, string? Status);
public sealed record SystemComponentsManifestDto(
    string Product,
    string ApiVersion,
    string EngineVersion,
    string RuntimeOs,
    string FrameworkDescription,
    int TargetDbSchemaVersion,
    int CurrentDbSchemaVersion,
    bool DbSchemaUpToDate,
    bool HasReleaseManifest,
    bool HasChecksums,
    bool HasSignature,
    bool HasSbom,
    IReadOnlyList<SystemComponentItem> Components);

public static class SystemEndpoints
{
    private static string FormatMajorMinorTag(string version)
    {
        var parts = version.Split('-')[0].Split('.');
        return parts.Length >= 2 ? $"V{parts[0]}.{parts[1]}" : $"V{version}";
    }

    private sealed record CachedCatalogSnapshot(
        long Revision,
        IReadOnlyList<NodeCatalogItem> Catalog,
        string Hash,
        string ETag,
        CatalogMetaResponse Meta);

    private static readonly ConditionalWeakTable<VisionNodeRegistry, CachedCatalogSnapshot> CatalogSnapshotCache = new();
    private static readonly object CatalogCacheSync = new();

    private static CachedCatalogSnapshot GetOrBuildCatalogSnapshot(VisionNodeRegistry registry)
    {
        var revision = registry.Revision;
        if (CatalogSnapshotCache.TryGetValue(registry, out var cached) && cached.Revision == revision)
            return cached;

        lock (CatalogCacheSync)
        {
            revision = registry.Revision;
            if (CatalogSnapshotCache.TryGetValue(registry, out cached) && cached.Revision == revision)
                return cached;

            var catalog = registry.Catalog;
            var hash = VisionCatalogSnapshot.ComputeHash(catalog);
            var meta = new CatalogMetaResponse(
                VisionCatalogSnapshot.SchemaVersion,
                hash,
                catalog.Count,
                catalog.Count(x => string.Equals(x.PluginId, "builtin", StringComparison.OrdinalIgnoreCase)),
                catalog.Count(x => !string.Equals(x.PluginId, "builtin", StringComparison.OrdinalIgnoreCase)));
            var next = new CachedCatalogSnapshot(revision, catalog, hash, $"\"{hash}\"", meta);
            CatalogSnapshotCache.AddOrUpdate(registry, next);
            return next;
        }
    }

    public static IEndpointRouteBuilder MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        // N04：管理员显式释放已放弃的租约（TTL 过期且持有者从未释放）——要求设备空闲并写入审计。
        // 自动接管被移除后，这是不重启进程时的唯一受控恢复路径。
        app.MapPost("/api/leases/{kind}/{id}/release", (string kind, string id, DeviceLeaseRegistry leases, HttpContext http) =>
        {
            if (!leases.TryForceRelease(kind, id, out var reason))
                throw new ApiConflictException($"Cannot release lease {kind}:{id}: {reason}.");
            AuditContext.SetTarget(http, $"{kind}:{id}");
            return Results.Ok(new { released = true, detail = reason });
        }).RequireAdministrator("lease.release", "lease");

        // Q11/R07：status/ready/productionReady 的语义保持不变，拆成匿名探针与认证详情出口：
        //  · /health/live、/health/ready、/health/production-ready 与 /healthz 匿名，仅返回布尔/状态与脱敏摘要（不含内部路径与堆栈）；
        //  · /api/health 需要认证，保留降级原因、阻断项、审计/日志/帧池/脚本 Worker 等内部细节。
        app.MapGet("/health/live", () => Results.Ok(new { status = "ok", live = true }))
            .AllowAnonymous();

        app.MapGet("/health/ready", async (
            SqliteMetadataDatabase db,
            StorageMaintenanceCoordinator maintenance,
            DeviceProfileStore deviceProfiles,
            ScriptWorkerSupervisor scriptWorkers,
            PluginManager plugins,
            ModelPackageService modelPackages,
            ShapeModelAssetStore shapeModels,
            AuditEventStore audits,
            RollingFileLoggerProvider logs,
            VisionNodeRegistry registry,
            CancellationToken ct) =>
        {
            var checks = new Dictionary<string, object>(StringComparer.Ordinal);

            bool dbOk;
            int currentSchemaVersion = 0;
            int targetSchemaVersion = db.CurrentSchemaVersion;
            bool schemaUpToDate = false;
            try
            {
                var schemaStatus = await db.GetSchemaStatusAsync(ct);
                currentSchemaVersion = schemaStatus.CurrentVersion;
                targetSchemaVersion = schemaStatus.TargetVersion;
                schemaUpToDate = schemaStatus.UpToDate;
                dbOk = schemaStatus.UpToDate && schemaStatus.CurrentVersion > 0;
            }
            catch
            {
                dbOk = false;
            }
            checks["database"] = new
            {
                ok = dbOk,
                status = dbOk ? "ok" : "unavailable",
                schemaUpToDate,
                currentVersion = currentSchemaVersion,
                targetVersion = targetSchemaVersion
            };

            var storageOk = !maintenance.IsFailureLocked && !maintenance.IsRestartPending && !maintenance.IsMaintenanceActive;
            checks["storage"] = new
            {
                ok = storageOk,
                status = storageOk ? "ok" : "degraded",
                failureLocked = maintenance.IsFailureLocked,
                restartPending = maintenance.IsRestartPending,
                maintenanceActive = maintenance.IsMaintenanceActive
            };

            var profileProblemCount = deviceProfiles.Problems.Count;
            var configOk = profileProblemCount == 0;
            checks["configuration"] = new
            {
                ok = configOk,
                status = configOk ? "ok" : "degraded",
                problemCount = profileProblemCount
            };

            var scriptStatus = scriptWorkers.Status;
            var pluginList = plugins.Plugins;
            var pluginsOk = !scriptStatus.CircuitOpen;
            checks["plugins"] = new
            {
                ok = pluginsOk,
                status = pluginsOk ? "ok" : "degraded",
                scriptWorkerState = scriptStatus.State,
                circuitOpen = scriptStatus.CircuitOpen,
                loadedPlugins = pluginList.Count(p => p.Enabled),
                totalPlugins = pluginList.Count
            };

            bool modelsOk;
            int packageCount = 0;
            int shapeAssetCount = 0;
            try
            {
                packageCount = modelPackages.List().Count;
                shapeAssetCount = (await shapeModels.ListAsync(ct)).Count;
                modelsOk = true;
            }
            catch
            {
                modelsOk = false;
            }
            checks["models"] = new
            {
                ok = modelsOk,
                status = modelsOk ? "ok" : "unavailable",
                packageCount,
                shapeAssetCount
            };

            var catalogReady = registry.Catalog.Count > 0;
            var auditHealthy = audits.PersistFailures == 0 && audits.ShutdownFailures == 0;
            var loggingHealthy = logs.DroppedEntries == 0 && logs.WriteFailures == 0 && logs.FlushFailures == 0;
            var apiDepsOk = catalogReady && auditHealthy && loggingHealthy;
            checks["apiDependencies"] = new
            {
                ok = apiDepsOk,
                status = apiDepsOk ? "ok" : "degraded",
                catalogReady,
                auditHealthy,
                loggingHealthy
            };

            var ready = dbOk && storageOk && configOk && pluginsOk && modelsOk && apiDepsOk;
            return ready
                ? Results.Ok(new { status = "ok", ready = true, checks })
                : Results.Json(new { status = "not_ready", ready = false, checks }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        app.MapGet("/health/production-ready", async (
            CameraManager cameras,
            DeviceManager devices,
            RobotManager robots,
            StationHandshakeService handshakes,
            ProductionRuntimeService production,
            DeviceActionAuthorizationService authorization,
            DeviceProfileStore deviceProfiles,
            CalibrationAssetStore calibrations,
            VisionNodeRegistry registry,
            StorageCapacityService storageCapacity,
            StorageMaintenanceCoordinator maintenance,
            ModelPackageService modelPackages,
            ShapeModelAssetStore shapeModels,
            CommercialLicenseService licenseService,
            AuditEventStore audits,
            RollingFileLoggerProvider logs,
            CancellationToken ct) =>
        {
            var checks = new Dictionary<string, object>(StringComparer.Ordinal);
            var blockers = new List<string>();

            var cameraList = cameras.List();
            var faultedCameras = cameraList.Count(c =>
                c.State == CameraState.Faulted);
            var streamingCameras = cameraList.Count(c => c.State == CameraState.Streaming);
            var cameraOk = faultedCameras == 0;
            if (!cameraOk) blockers.Add("camera_faulted");
            checks["camera"] = new
            {
                ok = cameraOk,
                status = cameraOk ? "ok" : "blocked",
                total = cameraList.Count,
                streaming = streamingCameras,
                faulted = faultedCameras
            };

            var deviceList = devices.List();
            var robotList = robots.List();
            var faultedDevices = deviceList.Count(d => d.ConnectionState == DeviceConnectionState.Faulted);
            var faultedRobots = robotList.Count(r => r.ConnectionState == RobotConnectionState.Faulted);
            var plcRobotOk = faultedDevices == 0 && faultedRobots == 0;
            if (faultedDevices > 0) blockers.Add("device_faulted");
            if (faultedRobots > 0) blockers.Add("robot_faulted");
            checks["plcRobot"] = new
            {
                ok = plcRobotOk,
                status = plcRobotOk ? "ok" : "blocked",
                deviceCount = deviceList.Count,
                connectedDevices = deviceList.Count(d => d.ConnectionState == DeviceConnectionState.Connected),
                faultedDevices,
                robotCount = robotList.Count,
                connectedRobots = robotList.Count(r => r.ConnectionState == RobotConnectionState.Connected),
                faultedRobots
            };

            var handshakeList = handshakes.List();
            var faultedHandshakes = handshakeList.Count(h => h.State == VisionStationHandshakeState.Faulted);
            var stationStatuses = production.ListStatuses();
            var faultedStations = stationStatuses.Count(s => s.State == ProductionRuntimeState.Faulted);
            var lockedStations = stationStatuses.Count(s => s.ProductionLocked);
            var unresolvedAction = authorization.UnresolvedProductionState() is not null;
            bool unresolvedManual;
            try
            {
                unresolvedManual = authorization.UnresolvedManualIntents().Count > 0;
            }
            catch
            {
                unresolvedManual = true;
                blockers.Add("manual_action_intent_unreadable");
            }
            var actionFailureLock = authorization.StateTransitionFailures.Count > 0;
            if (faultedHandshakes > 0) blockers.Add("station_handshake_faulted");
            if (faultedStations > 0) blockers.Add("production_station_faulted");
            if (lockedStations > 0) blockers.Add("production_station_locked");
            if (unresolvedAction) blockers.Add("unresolved_device_action_intent");
            if (unresolvedManual) blockers.Add("unresolved_manual_device_action");
            if (actionFailureLock) blockers.Add("device_action_failure_lock");
            var handshakeOk = faultedHandshakes == 0 && faultedStations == 0 && lockedStations == 0
                && !unresolvedAction && !unresolvedManual && !actionFailureLock;
            checks["stationHandshake"] = new
            {
                ok = handshakeOk,
                status = handshakeOk ? "ok" : "blocked",
                handshakeCount = handshakeList.Count,
                faultedHandshakes,
                stationCount = stationStatuses.Count,
                faultedStations,
                lockedStations
            };

            bool calibrationOk;
            int calibrationCount = 0;
            int publishedCalibrationCount = 0;
            try
            {
                var calList = await calibrations.ListAsync(ct);
                calibrationCount = calList.Count;
                publishedCalibrationCount = calList.Count(c => c.PublishedVersion is not null);
                calibrationOk = true;
            }
            catch
            {
                calibrationOk = false;
                blockers.Add("calibration_store_unavailable");
            }
            checks["calibration"] = new
            {
                ok = calibrationOk,
                status = calibrationOk ? "ok" : "blocked",
                assetCount = calibrationCount,
                publishedCount = publishedCalibrationCount
            };

            var configuredStations = stationStatuses.Count(s => !string.IsNullOrWhiteSpace(s.JobId));
            var runningStations = stationStatuses.Count(s => s.State == ProductionRuntimeState.Running);
            var recipeJobOk = faultedStations == 0;
            checks["currentRecipeJob"] = new
            {
                ok = recipeJobOk,
                status = recipeJobOk ? "ok" : "blocked",
                configuredStations,
                runningStations
            };

            var catalogNodes = registry.Catalog;
            var experimentalNodes = catalogNodes.Count(n => n.Maturity == NodeMaturity.Experimental);
            var previewNodes = catalogNodes.Count(n => n.Maturity == NodeMaturity.Preview);
            var nodeMaturityOk = catalogNodes.Count > 0;
            if (!nodeMaturityOk) blockers.Add("node_catalog_empty");
            checks["nodeMaturity"] = new
            {
                ok = nodeMaturityOk,
                status = nodeMaturityOk ? "ok" : "blocked",
                totalNodes = catalogNodes.Count,
                experimentalNodes,
                previewNodes
            };

            var managedMemoryMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1);
            var workingSetMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);
            var framePoolBytes = FrameMatPool.PooledBytes;
            checks["resourceBudget"] = new
            {
                ok = true,
                status = "ok",
                managedMemoryMb,
                workingSetMb,
                framePoolBytes,
                framePoolMaxBytes = FrameMatPool.MaxPooledBytes
            };

            bool diskOk;
            string diskLevel = "Unknown";
            bool diskProductionAllowed = false;
            double? freeGb = null;
            try
            {
                var capacity = storageCapacity.LastStatus ?? await storageCapacity.RefreshAsync(ct);
                diskLevel = capacity.Level.ToString();
                diskProductionAllowed = capacity.ProductionStartAllowed;
                freeGb = Math.Round(capacity.AvailableFreeBytes / (1024.0 * 1024.0 * 1024.0), 2);
                diskOk = capacity.ProductionStartAllowed && !maintenance.IsFailureLocked && !maintenance.IsRestartPending && !maintenance.IsMaintenanceActive;
                if (!capacity.ProductionStartAllowed) blockers.Add("disk_space_critical");
            }
            catch
            {
                diskOk = false;
                blockers.Add("disk_space_unavailable");
            }
            if (maintenance.IsFailureLocked) blockers.Add("storage_failure_locked");
            if (maintenance.IsRestartPending) blockers.Add("storage_restart_pending");
            if (maintenance.IsMaintenanceActive) blockers.Add("storage_maintenance_active");
            checks["diskSpace"] = new
            {
                ok = diskOk,
                status = diskOk ? "ok" : "blocked",
                level = diskLevel,
                productionAllowed = diskProductionAllowed,
                freeGb
            };

            bool modelsOk;
            int packageCount = 0;
            int shapeAssetCount = 0;
            try
            {
                packageCount = modelPackages.List().Count;
                shapeAssetCount = (await shapeModels.ListAsync(ct)).Count;
                modelsOk = true;
            }
            catch
            {
                modelsOk = false;
                blockers.Add("model_verification_failed");
            }
            checks["modelVerification"] = new
            {
                ok = modelsOk,
                status = modelsOk ? "ok" : "blocked",
                packageCount,
                shapeAssetCount
            };

            var license = await licenseService.GetCurrentStatusAsync(ct);
            var licenseBlocked = license.EffectiveMode == LicenseEnforcementMode.Strict && !license.Valid;
            if (licenseBlocked) blockers.Add("license_invalid_or_missing");
            checks["license"] = new
            {
                ok = !licenseBlocked,
                status = licenseBlocked ? "blocked" : "ok",
                mode = license.EffectiveMode.ToString(),
                valid = license.Valid,
                expired = license.Expired,
                revoked = license.Revoked
            };

            var totalQueued = 0;
            foreach (var station in stationStatuses)
            {
                try { totalQueued += production.ListTriggers(station.StationId).Count; }
                catch { /* station may have been removed concurrently */ }
            }
            var queueOk = !production.AnyStationProductionLocked && !production.AnyStationFaulted;
            checks["productionQueue"] = new
            {
                ok = queueOk,
                status = queueOk ? "ok" : "blocked",
                stationCount = stationStatuses.Count,
                queuedCount = totalQueued
            };

            var auditOk = audits.PersistFailures == 0 && audits.ShutdownFailures == 0;
            if (!auditOk) blockers.Add("audit_write_failures");
            checks["auditWrite"] = new
            {
                ok = auditOk,
                status = auditOk ? "ok" : "blocked",
                healthy = auditOk
            };

            if (deviceProfiles.Problems.Count > 0) blockers.Add("device_profile_integrity_degraded");
            if (logs.DroppedEntries > 0 || logs.WriteFailures > 0 || logs.FlushFailures > 0) blockers.Add("logging_degraded");

            var distinctBlockers = blockers.Distinct(StringComparer.Ordinal).ToArray();
            var productionReady = distinctBlockers.Length == 0;
            return productionReady
                ? Results.Ok(new { status = "ok", productionReady = true, checks, blockers = distinctBlockers })
                : Results.Json(
                    new { status = "blocked", productionReady = false, checks, blockers = distinctBlockers },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        app.MapGet("/healthz", (AuditEventStore audits, RollingFileLoggerProvider logs, StorageMaintenanceCoordinator maintenance,
            ProductionRuntimeService production, DeviceManager devices, RobotManager robots, DeviceActionAuthorizationService authorization,
            DeviceProfileStore deviceProfiles, ScriptWorkerSupervisor scriptWorkers) =>
        {
            var health = EvaluateHealth(audits, logs, maintenance, production, devices, robots, authorization, deviceProfiles, scriptWorkers);
            return Results.Ok(new { status = health.Status, ready = health.Ready, productionReady = health.ProductionReady });
        }).AllowAnonymous();

        app.MapGet("/api/health", async (AuditEventStore audits, RollingFileLoggerProvider logs, StorageMaintenanceCoordinator maintenance,
            ProductionRuntimeService production, DeviceManager devices, RobotManager robots, DeviceActionAuthorizationService authorization,
            DeviceProfileStore deviceProfiles, ScriptWorkerSupervisor scriptWorkers, AutoBackupService autoBackups, CancellationToken ct) =>
        {
            var health = EvaluateHealth(audits, logs, maintenance, production, devices, robots, authorization, deviceProfiles, scriptWorkers);
            // P1：备份新鲜度只做信息披露，不进入 degradedReasons/ProductionBlockers——
            // "今天还没备份"是可操作告警，但不该把健康主机判为不可接单。
            var backup = await autoBackups.GetStatusAsync(ct);
            var backupNow = DateTimeOffset.UtcNow;
            return Results.Ok(new
            {
                status = health.Status,
                ready = health.Ready,
                degradedReasons = health.DegradedReasons,
                productionReady = health.ProductionReady,
                productionBlockers = health.ProductionBlockers,
                offlineDependencies = health.OfflineDependencies,
                service = "VisionStudio.Api",
                // 程序版本单一来源（程序集版本）：安装包 / API / UI / 备份清单显示同一版本号
                version = StorageBackupService.VisionStudioVersion(),
                workflowEngine = "Workflow Core 3.21.0",
                pluginLoader = "McMaster.NETCore.Plugins 2.0.0",
                mvp = $"{FormatMajorMinorTag(StorageBackupService.VisionStudioVersion())} case verification gate + dataset regression evidence",
                // P1：自动备份调度状态与最近一次备份（含手工备份）的新鲜度。
                backup = new
                {
                    autoEnabled = autoBackups.Enabled,
                    intervalHours = autoBackups.IntervalHours,
                    staleAfterHours = autoBackups.StaleAfterHours,
                    lastBackupId = backup.LatestBackupId,
                    lastBackupAt = backup.LatestBackupAt,
                    lastBackupAgeHours = backup.LatestBackupAt is { } at
                        ? Math.Round((backupNow - at).TotalHours, 1)
                        : (double?)null,
                    lastBackupIncludesArtifacts = backup.LatestBackupIncludesArtifacts,
                    secondaryDestinationConfigured = autoBackups.SecondaryBackupConfigured,
                    latestSecondaryBackupId = backup.LatestSecondaryBackupId,
                    latestSecondaryBackupAt = backup.LatestSecondaryBackupAt,
                    secondaryListError = backup.SecondaryListError,
                    stale = AutoBackupService.IsStale(backupNow, backup.LatestBackupAt, TimeSpan.FromHours(autoBackups.StaleAfterHours)),
                    lastAttemptAt = backup.LastAttemptAt,
                    nextCheckAt = backup.NextCheckAt,
                    lastError = backup.LastError,
                    listError = backup.ListError
                },
                // 审计链健康：持久化失败会让审计记录静默丢失，失败计数/最近错误在此可见
                audit = new
                {
                    persistFailures = audits.PersistFailures,
                    lastFailureAt = audits.LastPersistFailureAt,
                    lastFailure = audits.LastPersistFailure,
                    pendingEvents = audits.PendingCount,
                    committedBatches = audits.CommittedBatches,
                    persistedEvents = audits.PersistedEvents,
                    shutdownFailures = audits.ShutdownFailures
                },
                // F10：日志可靠性计数——满队列丢弃、写入/刷盘失败、关闭排空超时不再静默（现场排障可见）。
                logging = new
                {
                    droppedEntries = logs.DroppedEntries,
                    writeFailures = logs.WriteFailures,
                    flushFailures = logs.FlushFailures,
                    drainTimeouts = logs.DrainTimeouts
                },
                // 相机帧池（2026-11-12）：复用率与驻留字节。没有这组数字，池只是"看不见的第二套内存账本"。
                framePool = FrameMatPool.Snapshot(),
                // 相机厂商 SDK 静默失败台账（2026-11-13）：清理/能力探测失败不再只留在 catch 里。
                cameraSdk = CameraSdkDiagnostics.Snapshot(),
                // 脚本 Worker（Phase 2）：只暴露现场需要的状态位，不把进程号/程序集路径放到健康接口。
                scriptWorker = new
                {
                    state = health.ScriptWorkerStatus.State,
                    poolSize = health.ScriptWorkerStatus.PoolSize,
                    busyWorkers = health.ScriptWorkerStatus.BusyWorkers,
                    restartCount = health.ScriptWorkerStatus.RestartCount,
                    circuitOpen = health.ScriptWorkerStatus.CircuitOpen
                },
                algorithmPackages = VisionStudio.Algorithms.Contracts.AlgorithmPackageRegistry.Default.ListStatuses()
                    .Select(p => new
                    {
                        id = p.Id,
                        tier = p.Tier.ToString(),
                        state = p.State.ToString(),
                        licensed = p.Licensed,
                        requiresCommercialLicense = p.RequiresCommercialLicense,
                        nativeVersion = p.NativeVersion
                    })
            });
        }).RequireOperator("diagnostics.health", "diagnostics");

        app.MapGet("/api/host-mode", (IConfiguration configuration) =>
        {
            var runtimeOnly = configuration.GetValue("VisionStudio:RuntimeOnly", false);
            return Results.Ok(new HostModeStatus(runtimeOnly, runtimeOnly ? "Runtime" : "Designer"));
        }).Produces<HostModeStatus>();

        app.MapGet("/api/catalog", (HttpContext http, VisionNodeRegistry registry) =>
        {
            var snapshot = GetOrBuildCatalogSnapshot(registry);
            http.Response.Headers["ETag"] = snapshot.ETag;
            http.Response.Headers["X-VisionStudio-Catalog-Schema"] = VisionCatalogSnapshot.SchemaVersion.ToString();
            http.Response.Headers["X-VisionStudio-Catalog-Hash"] = snapshot.Hash;
            var ifNoneMatch = http.Request.Headers.IfNoneMatch.ToString();
            if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
                (string.Equals(ifNoneMatch.Trim(), snapshot.ETag, StringComparison.Ordinal) ||
                 string.Equals(ifNoneMatch.Trim(), snapshot.Hash, StringComparison.Ordinal)))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }
            return Results.Ok(snapshot.Catalog);
        // 契约单一真相源：声明响应类型后 NodeCatalogItem 及其嵌套类型进入 OpenAPI spec，
        // 前端 types.ts 才能由生成替换手写镜像（见 docs/improvement-backlog-2026-10-23.md P1-4）。
        }).Produces<IReadOnlyList<NodeCatalogItem>>();

        app.MapGet("/api/catalog/meta", (VisionNodeRegistry registry) =>
        {
            var snapshot = GetOrBuildCatalogSnapshot(registry);
            return Results.Ok(snapshot.Meta);
        }).Produces<CatalogMetaResponse>();
        app.MapPost("/api/frames/resolve", (FrameResolveRequest request) =>
        {
            try
            {
                var transforms = request.Transforms
                    .Select(x => VisionTransform2DMath.Rigid(x.SourceFrame, x.TargetFrame, x.Unit, x.X, x.Y, x.AngleDeg))
                    .ToArray();
                var resolved = new VisionFrameTree2D(transforms).Resolve(request.SourceFrame, request.TargetFrame);
                return Results.Ok(new { resolved.Transform, resolved.Path });
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            {
                throw new ApiValidationException(ex.Message, ex);
            }
        }).RequireAuthorization(SecurityPolicies.Engineer);

        app.MapGet("/api/system/components", async (
            IWebHostEnvironment env,
            IConfiguration configuration,
            SqliteMetadataDatabase db,
            PluginManager plugins,
            CancellationToken ct) =>
        {
            var schemaStatus = await db.GetSchemaStatusAsync(ct);
            var apiAsm = typeof(SystemEndpoints).Assembly;
            var engineAsm = typeof(VisionNodeRegistry).Assembly;
            var apiVer = apiAsm.GetName().Version?.ToString() ?? "0.0.0";
            var engineVer = engineAsm.GetName().Version?.ToString() ?? "0.0.0";

            var items = new List<SystemComponentItem>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()
                         .Where(a => !a.IsDynamic && (a.GetName().Name?.StartsWith("VisionStudio.", StringComparison.Ordinal) ?? false))
                         .OrderBy(a => a.GetName().Name, StringComparer.Ordinal))
            {
                var name = asm.GetName().Name ?? "unknown";
                var ver = asm.GetName().Version?.ToString() ?? "0.0.0";
                string? sha = null;
                try
                {
                    if (!string.IsNullOrEmpty(asm.Location) && File.Exists(asm.Location))
                    {
                        using var fs = File.OpenRead(asm.Location);
                        sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                    }
                }
                catch { /* ignore single-file / dynamic location */ }
                items.Add(new SystemComponentItem(name, ver, "Assembly", sha, "Loaded"));
            }

            foreach (var p in plugins.Plugins)
            {
                items.Add(new SystemComponentItem(p.Id, p.Version, "Plugin", null, p.Enabled ? "Enabled" : "Disabled"));
            }

            var root = env.ContentRootPath;
            return Results.Ok(new SystemComponentsManifestDto(
                Product: "VisionStudio",
                ApiVersion: apiVer,
                EngineVersion: engineVer,
                RuntimeOs: RuntimeInformation.OSDescription,
                FrameworkDescription: RuntimeInformation.FrameworkDescription,
                TargetDbSchemaVersion: schemaStatus.TargetVersion,
                CurrentDbSchemaVersion: schemaStatus.CurrentVersion,
                DbSchemaUpToDate: schemaStatus.UpToDate,
                HasReleaseManifest: File.Exists(Path.Combine(root, "manifest.json")),
                HasChecksums: File.Exists(Path.Combine(root, "SHA256SUMS")),
                HasSignature: File.Exists(Path.Combine(root, "signature.json")),
                HasSbom: File.Exists(Path.Combine(root, "sbom.cdx.json")),
                Components: items));
        }).RequireAuthorization(SecurityPolicies.Operator).Produces<SystemComponentsManifestDto>();

        return app;
    }

    private sealed record HealthEvaluation(
        string Status,
        bool Ready,
        bool ProductionReady,
        IReadOnlyList<string> DegradedReasons,
        IReadOnlyList<string> ProductionBlockers,
        IReadOnlyList<string> OfflineDependencies,
        PluginWorkerStatus ScriptWorkerStatus);

    /// <summary>
    /// 健康判定单一来源（2026-11-13）：匿名 /healthz 与认证后的 /api/health 共用同一组判定，
    /// 避免两个出口对"就绪"给出不同答案。
    /// </summary>
    private static HealthEvaluation EvaluateHealth(
        AuditEventStore audits,
        RollingFileLoggerProvider logs,
        StorageMaintenanceCoordinator maintenance,
        ProductionRuntimeService production,
        DeviceManager devices,
        RobotManager robots,
        DeviceActionAuthorizationService authorization,
        DeviceProfileStore deviceProfiles,
        ScriptWorkerSupervisor scriptWorkers)
    {
        var reasons = new List<string>();
        if (audits.PersistFailures > 0) reasons.Add("audit persistence failures");
        if (audits.ShutdownFailures > 0) reasons.Add("audit queue shutdown failures");
        if (logs.DroppedEntries > 0) reasons.Add("log entries dropped");
        if (logs.WriteFailures > 0) reasons.Add("log write failures");
        if (logs.FlushFailures > 0) reasons.Add("log flush failures");
        // Q01（2026-10-13 审查）：维护门的原因必须进入健康正文——现场据此判断"为什么被阻断、
        // 核对什么才能放行"，而不是只看到一句"storage failure lock engaged"。
        if (maintenance.IsFailureLocked)
            reasons.Add($"storage failure lock engaged: {maintenance.Reason ?? "unspecified"}");
        if (maintenance.IsRestartPending)
            reasons.Add($"restart pending after storage restore: {maintenance.Reason ?? "unspecified"}");
        // R3-04（2026-10-13 R3 审查）：损坏的设备配置让设备从运行时列表消失——必须表达为
        // **配置完整性降级**（现场可查询"为什么缺设备"），而不是与"设备被删除"混同后仍报 ok。
        var profileProblems = deviceProfiles.Problems;
        if (profileProblems.Count > 0)
        {
            var details = string.Join("; ", profileProblems.Take(3).Select(p => $"{p.FileName}: {p.Error}"));
            if (profileProblems.Count > 3) details += $"; +{profileProblems.Count - 3} more";
            reasons.Add($"device profile integrity: {profileProblems.Count} unreadable file(s) ({details})");
        }
        var degraded = reasons.Count > 0;

        // R07：生产动作就绪——阻断原因必须可直接操作（现场据此决定能否下发设备动作）。
        var productionBlockers = new List<string>();
        if (authorization.UnresolvedProductionState() is { } pending)
            productionBlockers.Add($"unresolved device-action intent ({pending.Phase}): {pending.Reason}");
        // F03：手动/临时/调试/作业运行的未闭合意图同样必须表达为"生产动作未就绪"，
        // 否则会出现"动作被拒但 productionReady=true"的不一致（探针已确认该反例）。
        try
        {
            foreach (var intent in authorization.UnresolvedManualIntents())
                productionBlockers.Add($"unresolved manual device action ({intent.Action}): {intent.ClosedReason ?? "awaiting reconciliation"}");
        }
        catch (Exception ex)
        {
            productionBlockers.Add($"manual action intent file could not be read: {ex.Message}");
        }
        // Fix1/A01：意图台账落盘失败会置同进程故障锁（逐意图独立登记）——
        // 每个故障都必须表达为"生产动作未就绪"（只报第一个会掩盖其余故障）。
        foreach (var processFailure in authorization.StateTransitionFailures)
            productionBlockers.Add($"in-process device-action failure lock engaged: {processFailure}");
        if (maintenance.IsMaintenanceActive) productionBlockers.Add($"storage maintenance is active: {maintenance.Reason ?? "unspecified"}");
        if (maintenance.IsRestartPending) productionBlockers.Add("restart required after storage restore");
        foreach (var station in production.ListStatuses().Where(x => x.State == ProductionRuntimeState.Faulted))
            productionBlockers.Add($"production runtime station '{station.StationId}' is Faulted: {station.LastError ?? "unspecified"}");

        // 依赖可见性（信息性，不计入 blocker）：未连接的设备/机器人是标称待机状态，
        // 不应把"设备未接线"笼统算作服务故障；真正影响动作就绪的是上面的阻断项。
        var offlineDependencies = devices.List()
            .Where(x => x.ConnectionState != DeviceConnectionState.Connected).Select(x => $"device:{x.Id}={x.ConnectionState}")
            .Concat(robots.List().Where(x => x.ConnectionState != RobotConnectionState.Connected).Select(x => $"robot:{x.Id}={x.ConnectionState}"))
            .ToArray();

        return new HealthEvaluation(
            degraded ? "degraded" : "ok",
            !degraded && !maintenance.IsMaintenanceActive,
            productionBlockers.Count == 0 && !degraded,
            reasons,
            productionBlockers,
            offlineDependencies,
            scriptWorkers.Status);
    }
}
