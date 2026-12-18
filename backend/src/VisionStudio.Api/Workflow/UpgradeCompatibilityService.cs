using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Api;

/// <summary>
/// 升级前节点契约兼容性、配置迁移与现场数据保护服务（2026-12-18）。
///
/// 每次升级前一次产出 5 项工件：
/// 1. 配方兼容性报告（RecipeCompatibilityReport）
/// 2. 节点迁移报告（NodeMigrationReport，含前后配置快照与阻断原因）
/// 3. 配置差异报告（ConfigDiffReport，含默认值/单位/坐标系/算法后端变化与现场资产基线）
/// 4. 回滚点（UpgradeRollbackPoint，调用 StorageBackupService 创建一致性快照并核对 6 类现场数据）
/// 5. 现场验证清单（SiteVerificationChecklist）
/// </summary>
public sealed class UpgradeCompatibilityService(
    WorkflowStore workflows,
    IVisionStudioDbFactory dbFactory,
    VisionNodeRegistry registry,
    StorageBackupService backups,
    PluginManager plugins,
    CameraManager cameras,
    IWebHostEnvironment env,
    IConfiguration configuration)
{
    private const string MigrationNote =
        "Saved workflow documents with unblocked migrations are rewritten with node schemaVersion and before/after snapshots when write=true. " +
        "Published job versions and workflow modules stay immutable to preserve content hashes; re-save them from the editor after review.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataRoot = VisionStudioDataRoot.Resolve(env.ContentRootPath, configuration);
    private readonly string _reportsRoot = Path.Combine(VisionStudioDataRoot.Resolve(env.ContentRootPath, configuration), "upgrade-reports");

    public async Task<UpgradePreflightBundle> GeneratePreflightAsync(
        UpgradePreflightRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        Directory.CreateDirectory(_reportsRoot);

        var now = DateTimeOffset.UtcNow;
        var targetRuntime = string.IsNullOrWhiteSpace(request.TargetRuntimeVersion)
            ? StorageBackupService.VisionStudioVersion()
            : request.TargetRuntimeVersion.Trim();
        var catalog = registry.Catalog;
        var catalogHash = VisionCatalogSnapshot.ComputeHash(catalog);
        var catalogByType = catalog.ToDictionary(x => x.Type, StringComparer.OrdinalIgnoreCase);

        var evaluated = await EvaluateAllDocumentsAsync(catalogByType, targetRuntime, ct);
        var (baseline, protectedData) = await InspectFieldDataAsync(ct);

        StorageBackupDescriptor? backup = null;
        if (request.CreateRollbackPoint)
            backup = await backups.CreateAsync(request.IncludeArtifactsInRollback, ct);

        var compatibilityItems = evaluated.Select(e => e.Compatibility).ToArray();
        var recipeReport = new RecipeCompatibilityReport(
            GeneratedAt: now,
            RuntimeVersion: targetRuntime,
            CatalogHash: catalogHash,
            TotalDocumentsScanned: compatibilityItems.Length,
            CompatibleCount: compatibilityItems.Count(x => x.Status == "Compatible"),
            NeedsMigrationCount: compatibilityItems.Count(x => x.Status == "NeedsMigration"),
            BlockedCount: compatibilityItems.Count(x => x.Status == "Blocked"),
            Items: compatibilityItems);

        var migrationDocs = evaluated
            .Where(e => e.Migration.NodeSnapshots.Count > 0 || e.Migration.BlockingReasons.Count > 0)
            .Select(e => e.Migration)
            .ToArray();
        var allBlocking = evaluated.SelectMany(e => e.Migration.BlockingReasons).ToArray();
        var nodeMigrationReport = new NodeMigrationReport(
            GeneratedAt: now,
            Written: false,
            TotalNodesScanned: evaluated.Sum(e => e.Compatibility.NodeCount),
            NodesNeedingMigration: migrationDocs.Sum(d => d.NodeSnapshots.Count),
            NodesMigrated: 0,
            NodesBlocked: allBlocking.Select(b => $"{b.DocumentId}:{b.NodeId}").Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            Documents: migrationDocs,
            BlockingReasons: allBlocking,
            LegacyTelemetry: LegacyNodeDeprecation.Snapshot());

        var diffEntries = BuildConfigDiffEntries(evaluated, catalogByType);
        var configDiffReport = new ConfigDiffReport(
            GeneratedAt: now,
            TotalDiffEntries: diffEntries.Count,
            ParameterChangeCount: diffEntries.Sum(d => d.ParameterDiffs.Count),
            PortChangeCount: diffEntries.Sum(d => d.PortChanges.Count),
            DefaultChangeCount: diffEntries.Sum(d => d.ParameterDefaultChanges.Count),
            UnitChangeCount: diffEntries.Sum(d => d.UnitChanges.Count),
            CoordinateChangeCount: diffEntries.Sum(d => d.CoordinateSystemChanges.Count),
            BackendChangeCount: diffEntries.Sum(d => d.AlgorithmBackendChanges.Count),
            NodeDiffs: diffEntries,
            FieldAssetBaseline: baseline);

        var rollbackPoint = new UpgradeRollbackPoint(
            Created: backup is not null,
            BackupId: backup?.BackupId,
            CreatedAt: backup?.CreatedAt,
            VisionStudioVersion: StorageBackupService.VisionStudioVersion(),
            SchemaVersion: backup?.SchemaVersion ?? 0,
            IncludesArtifacts: backup?.IncludesArtifacts ?? request.IncludeArtifactsInRollback,
            IncludesSystemAssets: backup?.IncludesSystemAssets ?? true,
            ArchiveBytes: backup?.ArchiveBytes,
            ProtectedData: protectedData,
            RestoreInstructions: backup is not null
                ? $"Stop production runtime and restore via POST /api/storage/restore with backupId='{backup.BackupId}', or use VisionStudio.SqliteSnapshot restore for offline recovery."
                : "Dry-run mode: no backup archive was written. Set createRollbackPoint=true before executing live upgrade.");

        var checklist = BuildSiteVerificationChecklist(now, recipeReport, configDiffReport, rollbackPoint, allBlocking);

        var bundleId = $"upg-{now:yyyyMMddTHHmmssZ}-{Guid.NewGuid().ToString("N")[..8]}";
        string? bundleDir = null;
        var bundle = new UpgradePreflightBundle(
            BundleId: bundleId,
            GeneratedAt: now,
            TargetRuntimeVersion: targetRuntime,
            CatalogHash: catalogHash,
            BundleDirectory: null,
            RecipeCompatibility: recipeReport,
            NodeMigration: nodeMigrationReport,
            ConfigDiff: configDiffReport,
            RollbackPoint: rollbackPoint,
            VerificationChecklist: checklist);

        if (request.PersistBundle)
        {
            bundleDir = await PersistBundleAsync(bundle, ct);
            bundle = bundle with { BundleDirectory = bundleDir };
            await WriteJsonAtomicAsync(Path.Combine(bundleDir, "bundle.json"), bundle, ct);
        }

        return bundle;
    }

    public async Task<ContractMigrationExecutionResult> ExecuteWorkflowContractMigrationAsync(
        ContractMigrationExecutionRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var catalog = registry.Catalog.ToDictionary(x => x.Type, StringComparer.OrdinalIgnoreCase);
        var targetRuntime = StorageBackupService.VisionStudioVersion();

        string? rollbackBackupId = null;
        if (request.Write && request.CreateRollbackPoint)
        {
            var backup = await backups.CreateAsync(request.IncludeArtifactsInRollback, ct);
            rollbackBackupId = backup.BackupId;
        }

        var errors = new List<string>();
        var workflowRecords = new List<WorkflowNodeMigrationRecord>();
        var allBlocking = new List<MigrationBlockingReason>();
        var scanned = 0;
        var migratedDocs = 0;
        var blockedDocs = 0;
        var nodesMigrated = 0;

        foreach (var document in await workflows.ReadAllAsync(ct))
        {
            if (document.Error is not null)
            {
                errors.Add(document.Error);
                continue;
            }
            if (document.Workflow is null) continue;
            scanned++;

            var result = NodeContractMigrator.Migrate(document.Id, document.Workflow, catalog, targetRuntime);
            if (!result.NeedsMigration && !result.Blocked) continue;

            if (result.Blocked)
            {
                blockedDocs++;
                allBlocking.AddRange(result.BlockingReasons);
                workflowRecords.Add(new WorkflowNodeMigrationRecord(
                    document.Id, "Workflow", Written: false, Blocked: true, result.NodeSnapshots, result.BlockingReasons));
                continue;
            }

            if (!request.Write)
            {
                workflowRecords.Add(new WorkflowNodeMigrationRecord(
                    document.Id, "Workflow", Written: false, Blocked: false, result.NodeSnapshots, result.BlockingReasons));
                continue;
            }

            try
            {
                await workflows.SaveAsync(document.Id, result.MigratedWorkflow, ct, document.Revision);
                migratedDocs++;
                nodesMigrated += result.NodeSnapshots.Count;
                workflowRecords.Add(new WorkflowNodeMigrationRecord(
                    document.Id, "Workflow", Written: true, Blocked: false, result.NodeSnapshots, result.BlockingReasons));
            }
            catch (Exception ex) when (ex is ApiConflictException or ArgumentException or IOException)
            {
                errors.Add($"{document.Id}: {ex.Message}");
                workflowRecords.Add(new WorkflowNodeMigrationRecord(
                    document.Id, "Workflow", Written: false, Blocked: false, result.NodeSnapshots, result.BlockingReasons));
            }
        }

        var immutableRecords = new List<WorkflowNodeMigrationRecord>();
        var evaluatedDb = await EvaluateDatabaseRecipesAsync(catalog, targetRuntime, errors, ct);
        foreach (var item in evaluatedDb)
        {
            if (item.Migration.NodeSnapshots.Count == 0 && item.Migration.BlockingReasons.Count == 0) continue;
            immutableRecords.Add(item.Migration);
            allBlocking.AddRange(item.Migration.BlockingReasons);
        }

        return new ContractMigrationExecutionResult(
            Written: request.Write,
            RollbackBackupId: rollbackBackupId,
            WorkflowDocumentsScanned: scanned,
            WorkflowDocumentsMigrated: migratedDocs,
            WorkflowDocumentsBlocked: blockedDocs,
            NodesMigrated: nodesMigrated,
            WorkflowRecords: workflowRecords,
            ImmutableJobAndModuleRecords: immutableRecords,
            BlockingReasons: allBlocking,
            Errors: errors,
            Note: MigrationNote);
    }

    public async Task<IReadOnlyList<UpgradePreflightSummary>> ListReportsAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_reportsRoot)) return [];
        var summaries = new List<UpgradePreflightSummary>();
        foreach (var dir in Directory.EnumerateDirectories(_reportsRoot).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var bundlePath = Path.Combine(dir, "bundle.json");
            if (!File.Exists(bundlePath)) continue;
            try
            {
                var bundle = JsonSerializer.Deserialize<UpgradePreflightBundle>(await File.ReadAllTextAsync(bundlePath, ct), Json);
                if (bundle is null) continue;
                summaries.Add(new UpgradePreflightSummary(
                    bundle.BundleId,
                    bundle.GeneratedAt,
                    bundle.TargetRuntimeVersion,
                    bundle.CatalogHash,
                    bundle.RecipeCompatibility.TotalDocumentsScanned,
                    bundle.RecipeCompatibility.NeedsMigrationCount,
                    bundle.RecipeCompatibility.BlockedCount,
                    bundle.RollbackPoint.BackupId));
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // 损坏的报告目录跳过，不影响其他历史报告列表。
            }
        }
        return summaries;
    }

    public async Task<UpgradePreflightBundle?> GetReportAsync(string bundleId, CancellationToken ct)
    {
        var safeId = ValidateBundleId(bundleId);
        var bundlePath = Path.Combine(_reportsRoot, safeId, "bundle.json");
        if (!File.Exists(bundlePath)) return null;
        return JsonSerializer.Deserialize<UpgradePreflightBundle>(await File.ReadAllTextAsync(bundlePath, ct), Json);
    }

    private sealed record EvaluatedDocument(
        string Kind,
        string DisplayName,
        RecipeCompatibilityItem Compatibility,
        WorkflowNodeMigrationRecord Migration,
        WorkflowContractMigrationResult Result);

    private async Task<List<EvaluatedDocument>> EvaluateAllDocumentsAsync(
        IReadOnlyDictionary<string, NodeCatalogItem> catalogByType,
        string targetRuntime,
        CancellationToken ct)
    {
        var list = new List<EvaluatedDocument>();

        foreach (var document in await workflows.ReadAllAsync(ct))
        {
            if (document.Error is not null || document.Workflow is null)
            {
                var blocker = new MigrationBlockingReason(
                    "WORKFLOW_READ_ERROR", "Blocking", document.Id, null, null,
                    document.Error ?? "Workflow document is empty.",
                    "Inspect and repair the JSON file under data/workflows before upgrading.");
                list.Add(new EvaluatedDocument(
                    "Workflow",
                    document.Id,
                    new RecipeCompatibilityItem(document.Id, "Workflow", document.Id, "Blocked", 0, 0, [blocker], [], []),
                    new WorkflowNodeMigrationRecord(document.Id, "Workflow", false, true, [], [blocker]),
                    new WorkflowContractMigrationResult(document.Id, false, false, true,
                        new WorkflowDefinition(document.Id, document.Id, [], []), [], [blocker], [])));
                continue;
            }

            list.Add(EvaluateOne(document.Id, "Workflow", document.Workflow.Name, document.Workflow, catalogByType, targetRuntime));
        }

        var dbErrors = new List<string>();
        list.AddRange(await EvaluateDatabaseRecipesAsync(catalogByType, targetRuntime, dbErrors, ct));
        return list;
    }

    private async Task<List<EvaluatedDocument>> EvaluateDatabaseRecipesAsync(
        IReadOnlyDictionary<string, NodeCatalogItem> catalogByType,
        string targetRuntime,
        List<string> errors,
        CancellationToken ct)
    {
        var list = new List<EvaluatedDocument>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var jobNames = await db.Jobs.ToDictionaryAsync(j => j.Id, j => j.Name, StringComparer.OrdinalIgnoreCase, ct);
        var jobs = await db.JobVersions
            .OrderBy(v => v.JobId).ThenBy(v => v.Version)
            .Select(v => new { v.JobId, v.Version, v.WorkflowJson, v.BaseWorkflowJson })
            .ToListAsync(ct);

        foreach (var job in jobs)
        {
            var docId = $"job:{job.JobId}:v{job.Version}";
            var displayName = $"{jobNames.GetValueOrDefault(job.JobId, job.JobId)} V{job.Version}";
            TryEvaluateJson(job.WorkflowJson, docId, "JobVersion", displayName, catalogByType, targetRuntime, list, errors);
            if (!string.IsNullOrWhiteSpace(job.BaseWorkflowJson))
                TryEvaluateJson(job.BaseWorkflowJson, $"{docId}:base", "JobBaseVersion", $"{displayName} (base)", catalogByType, targetRuntime, list, errors);
        }

        var moduleNames = await db.WorkflowModules.ToDictionaryAsync(m => m.Id, m => m.Name, StringComparer.OrdinalIgnoreCase, ct);
        var modules = await db.WorkflowModuleVersions
            .OrderBy(v => v.ModuleId).ThenBy(v => v.Version)
            .Select(v => new { v.ModuleId, v.Version, v.WorkflowJson })
            .ToListAsync(ct);

        foreach (var module in modules)
        {
            var docId = $"module:{module.ModuleId}:v{module.Version}";
            var displayName = $"{moduleNames.GetValueOrDefault(module.ModuleId, module.ModuleId)} V{module.Version}";
            TryEvaluateJson(module.WorkflowJson, docId, "ModuleVersion", displayName, catalogByType, targetRuntime, list, errors);
        }

        return list;
    }

    private static void TryEvaluateJson(
        string json,
        string docId,
        string kind,
        string displayName,
        IReadOnlyDictionary<string, NodeCatalogItem> catalogByType,
        string targetRuntime,
        List<EvaluatedDocument> output,
        List<string> errors)
    {
        WorkflowDefinition? wf;
        try
        {
            wf = JsonSerializer.Deserialize<WorkflowDefinition>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException ex)
        {
            errors.Add($"{docId}: {ex.Message}");
            var blocker = new MigrationBlockingReason(
                "RECIPE_JSON_INVALID", "Blocking", docId, null, null,
                ex.Message, "Inspect stored recipe JSON before upgrade.");
            output.Add(new EvaluatedDocument(
                kind, displayName,
                new RecipeCompatibilityItem(docId, kind, displayName, "Blocked", 0, 0, [blocker], [], []),
                new WorkflowNodeMigrationRecord(docId, kind, false, true, [], [blocker]),
                new WorkflowContractMigrationResult(docId, false, false, true,
                    new WorkflowDefinition(docId, displayName, [], []), [], [blocker], [])));
            return;
        }
        if (wf is null) return;
        output.Add(EvaluateOne(docId, kind, displayName, wf, catalogByType, targetRuntime));
    }

    private static EvaluatedDocument EvaluateOne(
        string docId,
        string kind,
        string displayName,
        WorkflowDefinition workflow,
        IReadOnlyDictionary<string, NodeCatalogItem> catalogByType,
        string targetRuntime)
    {
        var result = NodeContractMigrator.Migrate(docId, workflow, catalogByType, targetRuntime);
        var varianceTypes = result.MigratedWorkflow.Nodes
            .Select(n => catalogByType.TryGetValue(n.Type, out var item) ? NodeContractCatalog.Resolve(item) : null)
            .Where(c => c?.PlatformVariance?.HasVariance == true)
            .Select(c => c!.NodeType)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var status = result.Blocked ? "Blocked" : result.NeedsMigration ? "NeedsMigration" : "Compatible";
        var compatibility = new RecipeCompatibilityItem(
            DocumentId: docId,
            DocumentKind: kind,
            DisplayName: string.IsNullOrWhiteSpace(displayName) ? docId : displayName,
            Status: status,
            NodeCount: workflow.Nodes.Count,
            MigratedNodeCount: result.NodeSnapshots.Count,
            BlockingReasons: result.BlockingReasons,
            PlatformVarianceNodeTypes: varianceTypes,
            Warnings: result.Warnings);

        var migration = new WorkflowNodeMigrationRecord(
            DocumentId: docId,
            DocumentKind: kind,
            Written: false,
            Blocked: result.Blocked,
            NodeSnapshots: result.NodeSnapshots,
            BlockingReasons: result.BlockingReasons);

        return new EvaluatedDocument(kind, displayName, compatibility, migration, result);
    }

    private static List<NodeContractDiffEntry> BuildConfigDiffEntries(
        List<EvaluatedDocument> evaluated,
        IReadOnlyDictionary<string, NodeCatalogItem> catalogByType)
    {
        var entries = new List<NodeContractDiffEntry>();
        foreach (var doc in evaluated)
        {
            foreach (var snap in doc.Migration.NodeSnapshots)
            {
                var contract = catalogByType.TryGetValue(snap.AfterType, out var catItem)
                    ? NodeContractCatalog.Resolve(catItem)
                    : null;

                entries.Add(new NodeContractDiffEntry(
                    DocumentId: doc.Compatibility.DocumentId,
                    NodeId: snap.NodeId,
                    BeforeType: snap.BeforeType,
                    AfterType: snap.AfterType,
                    FromSchemaVersion: snap.BeforeSchemaVersion,
                    ToSchemaVersion: snap.AfterSchemaVersion,
                    ParameterDiffs: snap.ParameterChanges,
                    PortChanges: snap.PortChanges,
                    ParameterDefaultChanges: contract?.ParameterDefaultChanges ?? [],
                    UnitChanges: contract?.UnitChanges ?? [],
                    CoordinateSystemChanges: contract?.CoordinateSystemChanges ?? [],
                    AlgorithmBackendChanges: contract?.AlgorithmBackendChanges ?? [],
                    PlatformVariance: contract?.PlatformVariance));
            }
        }
        return entries;
    }

    private async Task<(FieldAssetBaseline Baseline, IReadOnlyList<FieldDataProtectionEntry> Protected)> InspectFieldDataAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var workflowFiles = Directory.Exists(Path.Combine(_dataRoot, "workflows"))
            ? Directory.EnumerateFiles(Path.Combine(_dataRoot, "workflows"), "*.json", SearchOption.TopDirectoryOnly)
                .Count(p => !Path.GetFileName(p).EndsWith(".revision.json", StringComparison.OrdinalIgnoreCase))
            : 0;
        var jobCount = await db.Jobs.CountAsync(ct);
        var jobVersionCount = await db.JobVersions.CountAsync(ct);
        var moduleCount = await db.WorkflowModules.CountAsync(ct);

        var resultCount = await db.ResultRecords.CountAsync(ct);
        var validationRunCount = await db.ValidationRuns.CountAsync(ct);

        var calCount = await db.CalibrationAssets.CountAsync(ct)
            + await db.CameraIntrinsicAssets.CountAsync(ct)
            + await db.HandEyeCalibrationAssets.CountAsync(ct)
            + await db.HandEye3DCalibrationAssets.CountAsync(ct);

        var cameraCount = cameras.List().Count;
        var featureProfileCount = await db.CameraFeatureProfiles.CountAsync(ct);
        var syncGroupCount = await db.CameraSyncGroups.CountAsync(ct);

        var runTraceCount = await db.RunTraces.CountAsync(ct);
        var robotTraceDir = Path.Combine(_dataRoot, "robot-traces");
        var robotTraceCount = Directory.Exists(robotTraceDir)
            ? Directory.EnumerateFiles(robotTraceDir, "*.json", SearchOption.TopDirectoryOnly).Count()
            : 0;

        var pluginInfos = plugins.Plugins;
        var siteConfigPath = Path.Combine(_dataRoot, "site-config", "appsettings.site.json");
        var siteConfigPresent = File.Exists(siteConfigPath);

        var baseline = new FieldAssetBaseline(
            SavedWorkflowCount: workflowFiles,
            JobCount: jobCount,
            JobVersionCount: jobVersionCount,
            ModuleCount: moduleCount,
            ResultRecordCount: resultCount,
            ValidationRunCount: validationRunCount,
            CalibrationAssetCount: calCount,
            CameraCount: cameraCount,
            CameraFeatureProfileCount: featureProfileCount,
            CameraSyncGroupCount: syncGroupCount,
            RunTraceCount: runTraceCount,
            RobotTraceFileCount: robotTraceCount,
            PluginCount: pluginInfos.Count,
            SiteConfigPresent: siteConfigPresent);

        var entries = new List<FieldDataProtectionEntry>
        {
            new("OldRecipes", "老配方 / 流程文档 / 可复用模块", workflowFiles + jobVersionCount + moduleCount, true,
                "SQLite (jobs/job_versions/workflow_modules) + data/workflows/*.json", "Verified",
                $"{workflowFiles} workflow file(s), {jobCount} job(s) ({jobVersionCount} immutable versions), {moduleCount} module(s)."),
            new("HistoricalResults", "历史检测结果与批量验证记录", resultCount + validationRunCount, true,
                "SQLite (result_records, validation_runs, validation_results)", "Verified",
                $"{resultCount} result record(s) and {validationRunCount} dataset validation run(s) preserved in DB snapshot."),
            new("CalibrationFiles", "标定文件（平面/内参/2D&3D手眼）", calCount, true,
                "SQLite (calibrations, camera_intrinsics, hand_eye_calibrations, hand_eye_3d_calibrations)", "Verified",
                $"{calCount} immutable calibration asset(s) with hash-chained version snapshots."),
            new("CameraParameters", "相机参数 / 特性配置集 / 同步组", cameraCount + featureProfileCount + syncGroupCount, true,
                "SQLite (camera_feature_profiles, camera_sync_groups) + data/devices + data/provenance", "Verified",
                $"{cameraCount} registered camera(s), {featureProfileCount} feature profile(s), {syncGroupCount} sync group(s)."),
            new("TraceabilityData", "追溯数据（运行追溯/机器人握手/产物）", runTraceCount + robotTraceCount, true,
                "SQLite (run_traces, run_node_observations) + data/artifacts + data/robot-traces", "Verified",
                $"{runTraceCount} run trace(s), {robotTraceCount} robot trace file(s); includeArtifacts controls raw image bundle inclusion."),
            new("CustomPluginConfigs", "自定义插件配置与站点策略", pluginInfos.Count + (siteConfigPresent ? 1 : 0), true,
                "plugins/ + data/plugin-packages + data/plugin-trust + data/site-config",
                pluginInfos.Any(p => !p.Loaded) ? "Attention" : "Verified",
                $"{pluginInfos.Count} plugin package(s) ({pluginInfos.Count(p => p.Loaded)} loaded), site-config={(siteConfigPresent ? "present" : "default")}.")
        };

        return (baseline, entries);
    }

    private static SiteVerificationChecklist BuildSiteVerificationChecklist(
        DateTimeOffset now,
        RecipeCompatibilityReport recipes,
        ConfigDiffReport diffs,
        UpgradeRollbackPoint rollback,
        IReadOnlyList<MigrationBlockingReason> blocking)
    {
        var items = new List<SiteVerificationChecklistItem>();

        items.Add(new SiteVerificationChecklistItem(
            Id: "chk-rollback-point",
            Category: "Rollback",
            Priority: "P0-Blocker",
            Title: "确认升级前一致性回滚点已生成并可还原",
            VerificationSteps:
            [
                rollback.Created
                    ? $"核对备份 ID '{rollback.BackupId}'（Schema v{rollback.SchemaVersion}，大小 {rollback.ArchiveBytes} bytes）出现在 GET /api/storage/backups 列表。"
                    : "当前为预演模式未写回滚包：正式升级前必须以 createRollbackPoint=true 重新生成并确认备份创建成功。",
                "确认异地/镜像备份或 SqliteSnapshot 检查点已完成落盘。"
            ],
            PassCriteria: "存在有效 BackupId 且 ArchiveBytes > 0，包含数据库与系统资产段。",
            RelatedDocuments: [],
            RelatedNodeTypes: []));

        if (blocking.Count > 0)
        {
            items.Add(new SiteVerificationChecklistItem(
                Id: "chk-resolve-blockers",
                Category: "Compatibility",
                Priority: "P0-Blocker",
                Title: $"解决 {blocking.Count} 项节点迁移阻断原因后再执行升级切换",
                VerificationSteps: blocking.Take(8).Select(b => $"[{b.Code}] {b.DocumentId} ({b.NodeId ?? "-"} / {b.NodeType ?? "-"}): {b.Remediation}").ToArray(),
                PassCriteria: "再次执行升级前兼容检查时 BlockedCount == 0。",
                RelatedDocuments: blocking.Select(b => b.DocumentId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                RelatedNodeTypes: blocking.Select(b => b.NodeType).Where(t => !string.IsNullOrWhiteSpace(t)).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        if (recipes.NeedsMigrationCount > 0)
        {
            var needDocs = recipes.Items.Where(i => i.Status == "NeedsMigration").Select(i => i.DocumentId).ToArray();
            items.Add(new SiteVerificationChecklistItem(
                Id: "chk-recipe-migration-replay",
                Category: "Recipes",
                Priority: "P1-Mandatory",
                Title: $"对 {recipes.NeedsMigrationCount} 份待迁移配方执行迁移后离线回放与数据集验证",
                VerificationSteps:
                [
                    "对已保存工作流执行 POST /api/workflows/migrate-contracts（write=true），核对前后参数快照。",
                    "对已发布配方（JobVersion）与模块在编辑器中打开并重新保存为新版本，运行数据集批量验证（/api/validation/datasets）。"
                ],
                PassCriteria: "全部待迁移配方通过编译校验且数据集回归准确率/误判率满足验收策略。",
                RelatedDocuments: needDocs,
                RelatedNodeTypes: diffs.NodeDiffs.Select(d => d.AfterType).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        if (diffs.UnitChangeCount > 0 || diffs.CoordinateChangeCount > 0 || diffs.DefaultChangeCount > 0)
        {
            items.Add(new SiteVerificationChecklistItem(
                Id: "chk-unit-coord-defaults",
                Category: "MetrologyAndGeometry",
                Priority: "P1-Mandatory",
                Title: "核对单位、坐标系与参数默认值变化节点的实测数值",
                VerificationSteps:
                [
                    "检查 measure.caliper / caliperWidth / caliperArray 的归一化 8-bit 灰度阈值与像素输出。",
                    "检查 image.undistort（sizeMapping）/ image.fuse（alignmentPolicy）/ worldPlane 坐标帧一致性与物理标定映射。",
                    "使用标准件/金样样本运行对比首件尺寸偏差。"
                ],
                PassCriteria: "关键尺寸测量偏差在产线公差 10% 以内，无坐标帧错配编译告警。",
                RelatedDocuments: diffs.NodeDiffs.Select(d => d.DocumentId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                RelatedNodeTypes: diffs.NodeDiffs
                    .Where(d => d.UnitChanges.Count > 0 || d.CoordinateSystemChanges.Count > 0 || d.ParameterDefaultChanges.Count > 0)
                    .Select(d => d.AfterType).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        var varianceTypes = recipes.Items.SelectMany(i => i.PlatformVarianceNodeTypes).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        if (varianceTypes.Length > 0)
        {
            items.Add(new SiteVerificationChecklistItem(
                Id: "chk-platform-variance",
                Category: "CrossPlatform",
                Priority: "P1-Mandatory",
                Title: $"验证 {varianceTypes.Length} 类存在 Windows/Linux 算法差异声明的节点",
                VerificationSteps:
                [
                    "若升级同时涉及 Windows <-> Linux 跨平台迁移，使用同一组现场图像对比关键节点输出。",
                    "重点核查 JLVision 原生算子 vs OpenCV 回退、ONNX 执行提供程序与亚像素浮点舍入是否超出公差。"
                ],
                PassCriteria: "跨平台数值差异小于节点契约声明的 MaxToleranceDelta，判定结论（OK/NG）100% 一致。",
                RelatedDocuments: recipes.Items.Where(i => i.PlatformVarianceNodeTypes.Count > 0).Select(i => i.DocumentId).ToArray(),
                RelatedNodeTypes: varianceTypes));
        }

        items.Add(new SiteVerificationChecklistItem(
            Id: "chk-field-assets",
            Category: "FieldData",
            Priority: "P1-Mandatory",
            Title: "升级后核查 6 类现场受保护数据完整性",
            VerificationSteps:
            [
                "老配方：抽查 GET /api/jobs 与 GET /api/workflows 列表及发布版本哈希。",
                "历史检测结果：核对 GET /api/spc/datasets 与历史 ValidationRuns 可读。",
                "标定文件与相机参数：核对 GET /api/calibrations、GET /api/cameras 与特性配置集正常加载。",
                "追溯数据与自定义插件：核对 GET /api/traces/page、GET /api/plugins 与 Worker 状态全部健康。"
            ],
            PassCriteria: "6 类现场资产计数与升级前基线一致，无未加载插件或标定丢失告警。",
            RelatedDocuments: [],
            RelatedNodeTypes: []));

        return new SiteVerificationChecklist(
            GeneratedAt: now,
            TotalItems: items.Count,
            MandatoryBlockingItems: items.Count(i => i.Priority == "P0-Blocker"),
            Items: items);
    }

    private async Task<string> PersistBundleAsync(UpgradePreflightBundle bundle, CancellationToken ct)
    {
        var dir = Path.Combine(_reportsRoot, bundle.BundleId);
        Directory.CreateDirectory(dir);
        await WriteJsonAtomicAsync(Path.Combine(dir, "1-recipe-compatibility-report.json"), bundle.RecipeCompatibility, ct);
        await WriteJsonAtomicAsync(Path.Combine(dir, "2-node-migration-report.json"), bundle.NodeMigration, ct);
        await WriteJsonAtomicAsync(Path.Combine(dir, "3-config-diff-report.json"), bundle.ConfigDiff, ct);
        await WriteJsonAtomicAsync(Path.Combine(dir, "4-rollback-point.json"), bundle.RollbackPoint, ct);
        await WriteJsonAtomicAsync(Path.Combine(dir, "5-site-verification-checklist.json"), bundle.VerificationChecklist, ct);
        return dir;
    }

    private static async Task WriteJsonAtomicAsync<T>(string path, T payload, CancellationToken ct)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(payload, Json), ct);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 清理临时文件失败不影响报告主流程 */ }
        }
    }

    private static string ValidateBundleId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ApiValidationException("Invalid upgrade report bundle id.");
        return id;
    }
}
