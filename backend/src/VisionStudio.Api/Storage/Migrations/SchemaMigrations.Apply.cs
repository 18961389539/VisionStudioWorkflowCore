using Microsoft.Data.Sqlite;

namespace VisionStudio.Api;

public sealed partial class SqliteSchemaMigrationRunner
{
    private static async Task ApplyDependencyColumnsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, tx, "run_traces", "dependency_manifest_hash", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "jobs", "published_dependency_manifest_hash", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "job_publication_history", "dependency_manifest_hash", "TEXT NULL", ct);
        await using var index = connection.CreateCommand();
        index.Transaction = tx;
        index.CommandText = "CREATE INDEX IF NOT EXISTS ix_run_traces_dependency_manifest ON run_traces(dependency_manifest_hash, started_at DESC);";
        await index.ExecuteNonQueryAsync(ct);
    }

    private static async Task ApplyCameraSynchronizationPtpEvidenceAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, tx, "camera_sync_runs", "ptp_json", "TEXT NOT NULL DEFAULT '[]'", ct);
    }

    private static async Task ApplyCameraTransportTelemetryEvidenceAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, tx, "camera_sync_runs", "transport_json", "TEXT NOT NULL DEFAULT '[]'", ct);
    }

    private static async Task ApplyOfflineReplayArtifactsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, tx, "run_traces", "has_replay_input", "INTEGER NOT NULL DEFAULT 0", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "replay_relative_path", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "replay_bytes", "INTEGER NOT NULL DEFAULT 0", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "replay_source_node_id", "TEXT NULL", ct);
    }

    private static async Task ApplyOfflineReplayFrameSetArtifactsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, tx, "run_traces", ct)) return;
        await EnsureColumnAsync(connection, tx, "run_traces", "has_replay_frameset", "INTEGER NOT NULL DEFAULT 0", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "replay_frameset_relative_path", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "replay_frameset_bytes", "INTEGER NOT NULL DEFAULT 0", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "replay_frameset_source_node_id", "TEXT NULL", ct);
    }

    private static async Task ApplyRunTraceLifecycleColumnsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, tx, "run_traces", "error_code", "TEXT NULL", ct);
    }

    private static async Task ApplyProductRecipeColumnsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, tx, "jobs", "product_id", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "jobs", "recipe_code", "TEXT NULL", ct);
        await using var index = connection.CreateCommand();
        index.Transaction = tx;
        index.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS ux_jobs_product_recipe_code ON jobs(product_id,recipe_code) WHERE product_id IS NOT NULL AND recipe_code IS NOT NULL;";
        await index.ExecuteNonQueryAsync(ct);
    }


    private static async Task ApplyRecipeParameterColumnsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, tx, "job_versions", "base_workflow_hash", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "job_versions", "base_workflow_json", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "job_versions", "parameter_bindings_json", "TEXT NOT NULL DEFAULT '{}'", ct);
        await EnsureColumnAsync(connection, tx, "job_versions", "parameter_snapshot_json", "TEXT NOT NULL DEFAULT '{}'", ct);

        await using var backfill = connection.CreateCommand();
        backfill.Transaction = tx;
        backfill.CommandText = """
UPDATE job_versions
SET base_workflow_hash = COALESCE(base_workflow_hash, workflow_hash),
    base_workflow_json = COALESCE(base_workflow_json, workflow_json),
    parameter_bindings_json = COALESCE(parameter_bindings_json, '{}'),
    parameter_snapshot_json = COALESCE(parameter_snapshot_json, '{}');
""";
        await backfill.ExecuteNonQueryAsync(ct);
    }

    private static async Task ApplyIndependentRecipeValidationAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        // Replay-safe：恢复旧备份时会重放迁移，裸 ALTER 会在已有该列的库上抛 duplicate column
        // （其余列扩展迁移同样走 EnsureColumnAsync）。UPDATE 自身幂等，可重复执行。
        await EnsureColumnAsync(connection, tx, "jobs", "requires_validation", "INTEGER NOT NULL DEFAULT 0", ct);
        await using var backfill = connection.CreateCommand();
        backfill.Transaction = tx;
        backfill.CommandText = "UPDATE jobs SET requires_validation=1 WHERE product_id IS NOT NULL OR recipe_code IS NOT NULL;";
        await backfill.ExecuteNonQueryAsync(ct);
    }

    private static async Task ApplyLoginLockoutColumnsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, tx, "security_users", ct)) return;
        await EnsureColumnAsync(connection, tx, "security_users", "failed_attempts", "INTEGER NOT NULL DEFAULT 0", ct);
        await EnsureColumnAsync(connection, tx, "security_users", "locked_until", "TEXT NULL", ct);
    }

    private static async Task ApplyRunTraceReviewColumnsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, tx, "run_traces", ct)) return;
        await EnsureColumnAsync(connection, tx, "run_traces", "initial_disposition", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "reviewed_disposition", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "reviewed_at", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "reviewed_by", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "review_note", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "run_traces", "review_history_json", "TEXT NOT NULL DEFAULT '[]'", ct);
        await using var backfill = connection.CreateCommand();
        backfill.Transaction = tx;
        backfill.CommandText = "UPDATE run_traces SET initial_disposition = disposition WHERE initial_disposition IS NULL AND disposition != 'PENDING';";
        await backfill.ExecuteNonQueryAsync(ct);
    }

    private static async Task ApplyValidationDatasetGroupingColumnsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, tx, "validation_dataset_items", ct)) return;
        await EnsureColumnAsync(connection, tx, "validation_dataset_items", "product_serial_number", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "validation_dataset_items", "production_batch", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "validation_dataset_items", "capture_group_id", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "validation_dataset_items", "image_content_hash", "TEXT NULL", ct);
    }

    private static async Task ApplyDefectGovernanceV2ColumnsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        if (await TableExistsAsync(connection, tx, "defect_threshold_audits", ct))
        {
            await EnsureColumnAsync(connection, tx, "defect_threshold_audits", "approval_id", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "defect_threshold_audits", "approved_by", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "defect_threshold_audits", "approval_reason", "TEXT NULL", ct);
        }
        if (await TableExistsAsync(connection, tx, "defect_review_items", ct))
        {
            await EnsureColumnAsync(connection, tx, "defect_review_items", "review_result", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "defect_review_items", "sample_source", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "defect_review_items", "model_version", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "defect_review_items", "threshold_version", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "defect_review_items", "training_set_version", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "defect_review_items", "defect_type", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "defect_review_items", "hard_sample", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureColumnAsync(connection, tx, "defect_review_items", "evidence_json", "TEXT NULL", ct);
        }
        if (await TableExistsAsync(connection, tx, "onnx_model_versions", ct))
        {
            await EnsureColumnAsync(connection, tx, "onnx_model_versions", "training_set_version", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "onnx_model_versions", "sample_source", "TEXT NULL", ct);
            await EnsureColumnAsync(connection, tx, "onnx_model_versions", "promotion_status", "TEXT NOT NULL DEFAULT 'Candidate'", ct);
        }
        if (await TableExistsAsync(connection, tx, "validation_datasets", ct))
        {
            await EnsureColumnAsync(connection, tx, "validation_datasets", "dataset_version", "TEXT NOT NULL DEFAULT '1'", ct);
            await EnsureColumnAsync(connection, tx, "validation_datasets", "sample_source", "TEXT NULL", ct);
        }
    }

    private static async Task ApplyDatasetItemDefectAnnotationsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, tx, "validation_dataset_items", ct)) return;
        await EnsureColumnAsync(connection, tx, "validation_dataset_items", "defect_annotations_json", "TEXT NOT NULL DEFAULT '[]'", ct);
    }

    private static async Task ApplyDatasetItemExpectedDispositionRebuildAsync(
        SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, tx, "validation_dataset_items", ct)) return;
        await EnsureColumnAsync(connection, tx, "validation_dataset_items", "defect_annotations_json", "TEXT NOT NULL DEFAULT '[]'", ct);

        var existingSql = await ReadTableSqlAsync(connection, tx, "validation_dataset_items", ct);
        if (existingSql.Contains("'UNLABELED'", StringComparison.OrdinalIgnoreCase))
        {
            await EnsureDatasetItemSourceIndexAsync(connection, tx, ct);
            await VerifyDatasetItemForeignKeysAsync(connection, tx, ct);
            return;
        }

        const string columns = "dataset_id, item_id, source_kind, source_ref, expected_disposition, note, sort_order, added_at, defect_annotations_json";
        await ExecuteAsync(connection, tx, "DROP TABLE IF EXISTS validation_dataset_items_v48;", ct);
        await ExecuteAsync(connection, tx, """
CREATE TABLE validation_dataset_items_v48 (
    dataset_id TEXT NOT NULL,
    item_id TEXT NOT NULL,
    source_kind TEXT NOT NULL CHECK(source_kind IN ('TRACE','MEDIA')),
    source_ref TEXT NOT NULL,
    expected_disposition TEXT NOT NULL CHECK(expected_disposition IN ('OK','NG','UNLABELED')),
    note TEXT NULL,
    sort_order INTEGER NOT NULL,
    added_at TEXT NOT NULL,
    defect_annotations_json TEXT NOT NULL DEFAULT '[]',
    PRIMARY KEY(dataset_id,item_id),
    UNIQUE(dataset_id,source_kind,source_ref),
    FOREIGN KEY(dataset_id) REFERENCES validation_datasets(id) ON DELETE CASCADE
);
""", ct);
        await ExecuteAsync(connection, tx, $"""
INSERT INTO validation_dataset_items_v48 ({columns})
SELECT {columns} FROM validation_dataset_items;
""", ct);

        var oldCount = await ScalarLongAsync(connection, tx, "SELECT COUNT(*) FROM validation_dataset_items;", ct);
        var newCount = await ScalarLongAsync(connection, tx, "SELECT COUNT(*) FROM validation_dataset_items_v48;", ct);
        if (oldCount != newCount)
            throw new InvalidOperationException(
                $"validation_dataset_items v48 rebuild row count mismatch: old={oldCount}, new={newCount}.");

        var missingFromNew = await ScalarLongAsync(connection, tx,
            $"SELECT EXISTS(SELECT {columns} FROM validation_dataset_items EXCEPT SELECT {columns} FROM validation_dataset_items_v48);", ct);
        var extraInNew = await ScalarLongAsync(connection, tx,
            $"SELECT EXISTS(SELECT {columns} FROM validation_dataset_items_v48 EXCEPT SELECT {columns} FROM validation_dataset_items);", ct);
        if (missingFromNew != 0 || extraInNew != 0)
            throw new InvalidOperationException(
                $"validation_dataset_items v48 rebuild content mismatch: missingFromNew={missingFromNew}, extraInNew={extraInNew}.");

        await ExecuteAsync(connection, tx, "DROP TABLE validation_dataset_items;", ct);
        await ExecuteAsync(connection, tx, "ALTER TABLE validation_dataset_items_v48 RENAME TO validation_dataset_items;", ct);
        await EnsureDatasetItemSourceIndexAsync(connection, tx, ct);

        var indexCount = await ScalarLongAsync(connection, tx, """
SELECT COUNT(*) FROM sqlite_master
WHERE type='index' AND name='ix_validation_dataset_items_source' AND tbl_name='validation_dataset_items';
""", ct);
        if (indexCount != 1)
            throw new InvalidOperationException("validation_dataset_items v48 rebuild did not restore ix_validation_dataset_items_source.");

        await VerifyDatasetItemForeignKeysAsync(connection, tx, ct);
    }

    private static async Task ApplyTraceabilityTierAndArchiveColumnsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        const string table = "run_traces";
        if (!await TableExistsAsync(connection, tx, table, ct)) return;
        await EnsureColumnAsync(connection, tx, table, "station_id", "TEXT", ct);
        await EnsureColumnAsync(connection, tx, table, "product_code", "TEXT", ct);
        await EnsureColumnAsync(connection, tx, table, "storage_tier", "TEXT NOT NULL DEFAULT 'Hot'", ct);
        await EnsureColumnAsync(connection, tx, table, "archived_at", "TEXT", ct);
        await EnsureColumnAsync(connection, tx, table, "archive_location", "TEXT", ct);
        await ExecuteAsync(connection, tx,
            "CREATE INDEX IF NOT EXISTS ix_run_traces_station_started ON run_traces(station_id, started_at DESC);", ct);
        await ExecuteAsync(connection, tx,
            "CREATE INDEX IF NOT EXISTS ix_run_traces_product_started ON run_traces(product_code, started_at DESC);", ct);
        await ExecuteAsync(connection, tx,
            "CREATE INDEX IF NOT EXISTS ix_run_traces_tier_started ON run_traces(storage_tier, started_at DESC);", ct);
    }

    private static async Task ApplyTraceIntegrityAndDeletionAuditAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        const string table = "run_traces";
        if (await TableExistsAsync(connection, tx, table, ct))
        {
            await EnsureColumnAsync(connection, tx, table, "preview_sha256", "TEXT", ct);
            await EnsureColumnAsync(connection, tx, table, "replay_sha256", "TEXT", ct);
            await EnsureColumnAsync(connection, tx, table, "replay_frameset_manifest_sha256", "TEXT", ct);
            await EnsureColumnAsync(connection, tx, table, "record_sha256", "TEXT", ct);
        }

        await ExecuteAsync(connection, tx, """
CREATE TABLE IF NOT EXISTS trace_deletion_audits (
    id TEXT PRIMARY KEY,
    run_id TEXT NOT NULL,
    started_at TEXT NOT NULL,
    disposition TEXT NOT NULL,
    previous_tier TEXT NOT NULL,
    deleted_at TEXT NOT NULL,
    reason TEXT NOT NULL,
    deleted_by TEXT,
    record_sha256 TEXT,
    artifact_bytes_freed INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS ix_trace_deletion_audits_deleted_at ON trace_deletion_audits(deleted_at DESC);
CREATE INDEX IF NOT EXISTS ix_trace_deletion_audits_run_id ON trace_deletion_audits(run_id);
""", ct);
    }

    private static async Task<string> ReadTableSqlAsync(
        SqliteConnection connection, SqliteTransaction tx, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name=$name;";
        command.Parameters.AddWithValue("$name", table);
        return Convert.ToString(await command.ExecuteScalarAsync(ct)) ?? string.Empty;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection, SqliteTransaction tx, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> ScalarLongAsync(
        SqliteConnection connection, SqliteTransaction tx, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    private static async Task EnsureDatasetItemSourceIndexAsync(
        SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await ExecuteAsync(connection, tx,
            "CREATE INDEX IF NOT EXISTS ix_validation_dataset_items_source ON validation_dataset_items(source_kind,source_ref);", ct);
    }

    private static async Task VerifyDatasetItemForeignKeysAsync(
        SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "PRAGMA foreign_key_check(validation_dataset_items);";
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            throw new InvalidOperationException(
                $"validation_dataset_items v48 rebuild failed foreign_key_check for dataset '{reader.GetValue(0)}' / item '{reader.GetValue(1)}'.");
        }
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, SqliteTransaction tx, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name);";
        command.Parameters.AddWithValue("$name", table);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != 0;
    }

    private static async Task EnsureColumnAsync(SqliteConnection connection, SqliteTransaction tx, string table, string column, string declaration, CancellationToken ct)
    {
        await using var check = connection.CreateCommand();
        check.Transaction = tx;
        check.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await check.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return;
        await reader.DisposeAsync();

        await using var alter = connection.CreateCommand();
        alter.Transaction = tx;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {declaration};";
        await alter.ExecuteNonQueryAsync(ct);
    }
}
