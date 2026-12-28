using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace VisionStudio.Api;

/// <summary>
/// 有序迁移清单。与执行器分文件，避免每加一个版本就撑大 <c>SchemaMigrations.cs</c>。
/// 只允许追加版本号连续的新条目；已发布条目的 SQL / checksumSeed 不可修改，
/// 否则 <c>baseline</c> 与历史库的 checksum 校验会直接失败。
/// </summary>
public sealed partial class SqliteSchemaMigrationRunner
{
    private static readonly IReadOnlyList<Migration> Migrations =
    [
        new(1, "V0.20 base metadata schema", BaseSchemaSql),
        new(2, "V0.24 local security and audit schema", SecuritySchemaSql),
        new(3, "V0.25 runtime dependency provenance", DependencySchemaSql, ApplyDependencyColumnsAsync,
            "runtime_dependency_manifests + jobs.published_dependency_manifest_hash + job_publication_history.dependency_manifest_hash + run_traces.dependency_manifest_hash + ix_run_traces_dependency_manifest"),
        new(4, "V0.28 formal migration runner adoption", MigrationRunnerAdoptionSql),
        new(5, "V0.34 camera commissioning feature profiles", CameraFeatureProfileSchemaSql),
        new(6, "V0.35 multi-camera synchronization groups", CameraSynchronizationSchemaSql),
        new(7, "V0.37 camera synchronization run history", CameraSynchronizationRunHistorySchemaSql),
        new(8, "V0.39 camera synchronization commissioning tests", CameraSynchronizationCommissioningTestSchemaSql),
        new(9, "V0.42 camera synchronization PTP timing evidence", "", ApplyCameraSynchronizationPtpEvidenceAsync,
            "camera_sync_runs.ptp_json TEXT NOT NULL DEFAULT '[]'"),
        new(10, "V0.45 camera vendor transport telemetry evidence", "", ApplyCameraTransportTelemetryEvidenceAsync,
            "camera_sync_runs.transport_json TEXT NOT NULL DEFAULT '[]'"),
        new(11, "V0.47 offline replay artifacts", "", ApplyOfflineReplayArtifactsAsync,
            "run_traces replay artifact metadata columns"),
        new(12, "V0.48 dataset and batch validation", DatasetValidationSchemaSql),
        new(13, "V0.50 product recipe lifecycle", ProductRecipeSchemaSql, ApplyProductRecipeColumnsAsync,
            "products + job_version_validations + jobs.product_id + jobs.recipe_code"),
        new(14, "V0.51 recipe parameter binding", RecipeParameterSchemaSql, ApplyRecipeParameterColumnsAsync,
            "product_parameter_values + recipe_parameter_values + job_versions base/effective workflow parameter snapshots"),
        new(15, "V0.52 reusable workflow modules", WorkflowModuleSchemaSql),
        new(16, "V0.58 plugin performance benchmark history", PluginBenchmarkSchemaSql),
        new(17, "V0.60 run node observability history", RunObservabilitySchemaSql),
        new(18, "V0.62 investigation cases and signature evidence", InvestigationCaseSchemaSql),
        new(19, "V0.63 case verification gate and dataset regression evidence", InvestigationVerificationSchemaSql),
        new(20, "V0.64 run trace lifecycle and structured error codes", "", ApplyRunTraceLifecycleColumnsAsync,
            "run_traces.error_code"),
        new(21, "Independent recipe validation policy", "", ApplyIndependentRecipeValidationAsync,
            "jobs.requires_validation"),
        new(22, "Versioned camera intrinsic calibration assets", CameraIntrinsicAssetSchemaSql),
        new(23, "Run result records for database persistence", ResultRecordSchemaSql),
        new(24, "Versioned shape model assets (content-addressed blobs)", ShapeModelAssetSchemaSql),
        new(25, "Generic content-addressed assets (kind + metadata), shape data migrated", GenericAssetSchemaSql),
        new(26, "Versioned planar hand-eye calibration assets", HandEyeCalibrationAssetSchemaSql),
        new(27, "Versioned SE(3) hand-eye calibration assets", HandEye3DCalibrationAssetSchemaSql),
        // 2026-11-12：登录失败计数与锁定窗口。此前只有 10 次/分钟限流，没有"这个账号已经
        // 被连续试了 N 次"的状态——厂内共享账号的口令被慢速枚举时，日志里只有一串 401。
        // 用 custom apply 而不是裸 ALTER：v3 基线库（早于安全域）没有 security_users，
        // 恢复的旧快照也可能已经带列，裸 DDL 会以 "no such table" / "duplicate column" 失败。
        new(28, "Login failure counter and lockout window", "", ApplyLoginLockoutColumnsAsync,
            "security_users.failed_attempts INTEGER NOT NULL DEFAULT 0 + security_users.locked_until TEXT NULL"),
        // 2026-11-13：报警从 production/alarms.json 迁到 SQLite。旧实现每次 Raise/Recover/Ack
        // 都要读全量、改一条、重写整个文件；报警风暴时写放大与 GC 一起放大。表结构保持与
        // AlarmRecord 一一对应，旧文件由 AlarmStore 在首次使用时导入并归档。
        new(29, "Alarm history in SQLite", AlarmHistorySchemaSql,
            checksumSeed: "alarms + ix_alarms_raised_at + ux_alarms_active_code_source"),
        new(30, "Track legacy alarm import with its database transaction", LegacyAlarmImportSchemaSql),
        new(31, "Track repeated alarm occurrences", AlarmOccurrencesSchemaSql),
        // 2026-11-23（P3）：MES/上位机不再共用操作员账号。令牌按作用域授权、只存哈希、
        // 支持轮换/吊销；管理动作与令牌调用（trace.read）都进审计。
        new(32, "Service account tokens with scopes and rotation", ServiceTokenSchemaSql,
            checksumSeed: "security_service_tokens + ix_security_service_tokens_created + ix_security_service_tokens_prefix"),
        // 2026-11-23（P3）：审计行加 prev_hash/hash 链。旧行在迁移事务内按 seq 顺序回填，
        // 此后所有写入都必须经链式追加（AuditEventStore 的 BEGIN IMMEDIATE 事务）。
        new(33, "Tamper-evident audit hash chain", "", ApplyAuditChainAsync,
            "audit_events.prev_hash + audit_events.hash + backfill ordered by seq"),
        new(34, "Result records idempotent writes", "", ApplyResultRecordIdempotencyAsync,
            "result_records.idempotency_key + ux_result_records_dataset_idempotency_key"),
        new(35, "Station recipe deliveries and rollout batches", RecipeDeliverySchemaSql),
        new(36, "Durable per-workflow counter events", DurableCounterSchemaSql),
        new(37, "Latest station rollout and retained NG preview lookup", ProductionWorkstationLookupSchemaSql),
        new(38, "Searchable media library index", MediaIndexSchemaSql),
        new(39, "Media provenance and integrity evidence", MediaProvenanceSchemaSql, ApplyMediaProvenanceColumnsAsync,
            executeSql: false),
        new(40, "Durable counter operation fingerprints", "", ApplyDurableCounterOperationFingerprintAsync,
            "durable_counter_events.operation_fingerprint"),
        new(41, "Result record payload digests and key normalization version", "", ApplyResultRecordDigestAsync,
            "result_records.payload_sha256 + result_records.record_key_normalization_version"),
        // 2026-12-01：追溯查询此前写成 UPPER(disposition) = @p，列上套函数让
        // ix_run_traces_disposition_started 完全用不上——每次分页与统计都是全表扫描。
        // 写入端改为统一大写后，查询端可直接等值比较走索引；这里把历史行一次性归一，
        // 否则旧的小写行会在改造后从此查不到（比慢更糟）。
        new(42, "Normalize run trace disposition casing", NormalizeTraceDispositionSql,
            checksumSeed: "run_traces.disposition upper-cased"),
        // 2026-12-11：交接班备注从 kiosk 本地存储迁到工位级持久化，换班/换设备仍可见。
        new(43, "Operator handoff notes", OperatorHandoffNoteSchemaSql,
            checksumSeed: "operator_handoff_notes + ix_operator_handoff_notes_station_created_at"),
        // 2026-12-18：权限模型细化。security_users 的角色 CHECK 从 3 角色扩到 7 角色
        // （整表重建，见 ApplySecurityUserRoleCheckRebuildAsync 的会话保留说明）；
        // 新增关键操作审批单表（二次确认/二人审批的持久化，payload 摘要把批准绑定到具体请求）。
        new(44, "Fine-grained roles and critical action approvals", CriticalActionApprovalSchemaSql,
            ApplySecurityUserRoleCheckRebuildAsync,
            "security_users role check (7 roles) + critical_action_approvals + ix_critical_action_approvals_*"),
        // 2026-12：计量中心。一键测量能力验证（重复性/GR&R/偏倚/线性/稳定性/重新装夹）
        // 的原始样本与设备上下文全部落库，报告可从样本重算，不依赖前端缓存。
        new(45, "Metrology acceptance studies", MetrologySchemaSql,
            checksumSeed: "metrology_studies + ix_metrology_studies_created_at + ix_metrology_studies_type_created + ix_metrology_studies_grade_created"),
        // 2026-12-22（P0 质量判定一致性）：保留人工复核前的初始判定与复核历史，
        // 使一次直接通过率、人工复核通过率、最终合格率均可在追溯中准确统计与审计。
        new(46, "Trace manual review provenance and initial disposition", "", ApplyRunTraceReviewColumnsAsync,
            "run_traces.initial_disposition + reviewed_disposition + reviewed_at + reviewed_by + review_note + review_history_json"),
        // 2026-12-22（P0 AI缺陷类型覆盖率闭环）：支持多标签缺陷标注（DefectType/Severity/RegionId/Critical）。
        new(47, "Dataset item multi-label defect annotations", "", ApplyDatasetItemDefectAnnotationsAsync,
            "validation_dataset_items.defect_annotations_json"),
        // 2026-12-23（P0 影子复核）：未确认/非真值样本必须可落库为 UNLABELED，且旧标签、索引与外键
        // 在事务内重建后逐行核对；任何不一致直接抛错让 runner 回滚。
        new(48, "Dataset item UNLABELED disposition support", "", ApplyDatasetItemExpectedDispositionRebuildAsync,
            "validation_dataset_items expected_disposition check includes UNLABELED (transactional rebuild)"),
        // 2026-12-23（L02/L05 同步帧组回放）：多帧原始图像组按 manifest + frames/ 目录落盘，
        // 追溯行记录清单路径、总字节与来源节点，支持数据集导入、批量回放与过期清理。
        new(49, "Offline synchronized FrameSet replay artifacts", "", ApplyOfflineReplayFrameSetArtifactsAsync,
            "run_traces replay frameset artifact metadata columns"),
        // 2026-12-25：追溯分层存储、工位/产品维度保留与归档索引。
        new(50, "Traceability station, product, storage tier, and archive metadata", "", ApplyTraceabilityTierAndArchiveColumnsAsync,
            "run_traces.station_id + product_code + storage_tier + archived_at + archive_location + indexes"),
        // 2026-12-25：统一 API 契约——幂等键持久化、异步任务状态表与审计设备身份扩展。
        new(51, "API idempotency records, task status table, and audit device identity", ApiContractSchemaSql,
            ApplyApiContractAndAuditDeviceColumnsAsync,
            "idempotency_records + api_tasks + audit_events.device_id/device_name/service_token_id/api_version/idempotency_key/hash_version"),
        // 2026-12-25：追溯数据完整性哈希（文件哈希/记录哈希）与保留期清理删除审计表。
        new(52, "Traceability integrity hashes and deletion audit trail", "", ApplyTraceIntegrityAndDeletionAuditAsync,
            "run_traces.preview_sha256 + replay_sha256 + replay_frameset_manifest_sha256 + record_sha256 + trace_deletion_audits"),
        // 2026-12-25：商业交付——离线授权、CRL 撤销列表、授权审计日志与工程模板/快照。
        new(53, "Commercial licensing, revocation list, license audit, and engineering templates", CommercialDeliverySchemaSql,
            checksumSeed: "license_records + license_revocations + license_audit_logs + engineering_templates + engineering_template_versions + engineering_project_snapshots"),
        // 2026-12-25：追溯文件索引表，替代递归目录扫描并提供一次性重建索引能力。
        new(54, "Traceability file index table", TraceFileIndexSchemaSql,
            checksumSeed: "trace_files"),
        // 2026-12-25：算法治理持久化——缺陷阈值版本与审计、误报复核回流、OCR模板版本、ONNX模型版本与影子对比。
        new(55, "Algorithm governance tables for defect thresholds, reviews, OCR templates, ONNX versions and shadow comparisons",
            AlgorithmGovernanceSchemaSql,
            checksumSeed: "defect_threshold_versions + defect_threshold_audits + defect_review_items + ocr_template_versions + onnx_model_versions + onnx_shadow_comparisons"),
        new(56, "Defect governance v2 traceability, model comparison reports, approval audits and dataset versioning",
            DefectGovernanceV2SchemaSql,
            ApplyDefectGovernanceV2ColumnsAsync,
            checksumSeed: "defect_model_comparison_reports + defect_governance_v2_columns"),
        new(57, "Validation dataset item grouping metadata (serial, batch, capture group, content hash)",
            "",
            ApplyValidationDatasetGroupingColumnsAsync,
            checksumSeed: "validation_dataset_items.grouping_metadata",
            executeSql: false)
    ];

    private sealed class Migration
    {
        private readonly string? _legacyWindowsChecksum;

        public Migration(int version, string name, string sql, Func<SqliteConnection, SqliteTransaction, CancellationToken, Task>? customApply = null, string? checksumSeed = null, bool executeSql = true)
        {
            Version = version;
            Name = name;
            Sql = sql;
            CustomApply = customApply;
            ExecuteSql = executeSql;
            var canonicalSql = sql.Trim().ReplaceLineEndings("\n");
            var canonicalSeed = (checksumSeed ?? string.Empty).ReplaceLineEndings("\n");
            Checksum = ComputeChecksum(version, name, canonicalSql, canonicalSeed);
            // 已发布到 v30 的迁移曾按源文件换行计算校验值。
            if (version <= 30)
                _legacyWindowsChecksum = ComputeChecksum(version, name, canonicalSql.ReplaceLineEndings("\r\n"), canonicalSeed.ReplaceLineEndings("\r\n"));
        }

        private static string ComputeChecksum(int version, string name, string sql, string seed)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{version}\n{name}\n{sql}\n{seed}"))).ToLowerInvariant();

        public bool MatchesChecksum(string checksum)
            => string.Equals(checksum, Checksum, StringComparison.OrdinalIgnoreCase)
                || string.Equals(checksum, _legacyWindowsChecksum, StringComparison.OrdinalIgnoreCase);
        public int Version { get; }
        public string Name { get; }
        public string Sql { get; }
        public bool ExecuteSql { get; }
        public Func<SqliteConnection, SqliteTransaction, CancellationToken, Task>? CustomApply { get; }
        public string Checksum { get; }
    }
}
