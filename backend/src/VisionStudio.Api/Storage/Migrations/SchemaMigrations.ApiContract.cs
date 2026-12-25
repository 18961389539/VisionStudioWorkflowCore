using Microsoft.Data.Sqlite;

namespace VisionStudio.Api;

public sealed partial class SqliteSchemaMigrationRunner
{
    private const string ApiContractSchemaSql = """
        CREATE TABLE IF NOT EXISTS idempotency_records (
            scope TEXT NOT NULL,
            idempotency_key TEXT NOT NULL,
            actor_id TEXT NULL,
            request_sha256 TEXT NOT NULL,
            status TEXT NOT NULL,
            response_status INTEGER NULL,
            response_content_type TEXT NULL,
            response_body TEXT NULL,
            correlation_id TEXT NULL,
            created_at TEXT NOT NULL,
            expires_at TEXT NOT NULL,
            PRIMARY KEY (scope, idempotency_key)
        );
        CREATE INDEX IF NOT EXISTS ix_idempotency_records_expires_at
            ON idempotency_records(expires_at);

        CREATE TABLE IF NOT EXISTS api_tasks (
            task_id TEXT NOT NULL PRIMARY KEY,
            task_type TEXT NOT NULL,
            status TEXT NOT NULL,
            progress INTEGER NOT NULL,
            message TEXT NULL,
            target TEXT NULL,
            correlation_id TEXT NULL,
            idempotency_key TEXT NULL,
            actor TEXT NULL,
            device_id TEXT NULL,
            result_json TEXT NULL,
            error_code TEXT NULL,
            error_detail TEXT NULL,
            created_at TEXT NOT NULL,
            started_at TEXT NULL,
            completed_at TEXT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_api_tasks_created_at
            ON api_tasks(created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_api_tasks_status_created
            ON api_tasks(status, created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_api_tasks_correlation
            ON api_tasks(correlation_id);
        """;

    private static async Task ApplyApiContractAndAuditDeviceColumnsAsync(
        SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, tx, "audit_events", "device_id", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "device_name", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "service_token_id", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "api_version", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "idempotency_key", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "hash_version", "INTEGER NOT NULL DEFAULT 1", ct);
    }
}
