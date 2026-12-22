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

    private static async Task ApplyDatasetItemDefectAnnotationsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, tx, "validation_dataset_items", ct)) return;
        await EnsureColumnAsync(connection, tx, "validation_dataset_items", "defect_annotations_json", "TEXT NOT NULL DEFAULT '[]'", ct);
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
