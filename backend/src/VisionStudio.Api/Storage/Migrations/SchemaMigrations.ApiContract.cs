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
        if (!await TableExistsAsync(connection, tx, "audit_events", ct))
        {
            await ExecuteAsync(connection, tx, """
                CREATE TABLE IF NOT EXISTS audit_events (
                    seq INTEGER PRIMARY KEY AUTOINCREMENT,
                    at TEXT NOT NULL,
                    user_id TEXT NULL,
                    username TEXT NULL,
                    role TEXT NULL,
                    action TEXT NOT NULL,
                    resource TEXT NOT NULL,
                    method TEXT NOT NULL,
                    path TEXT NOT NULL,
                    status_code INTEGER NOT NULL,
                    success INTEGER NOT NULL,
                    target TEXT NULL,
                    correlation_id TEXT NULL,
                    client_ip TEXT NULL,
                    prev_hash TEXT NULL,
                    hash TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_audit_events_at ON audit_events(at DESC);
                CREATE INDEX IF NOT EXISTS ix_audit_events_user_at ON audit_events(username, at DESC);
                CREATE INDEX IF NOT EXISTS ix_audit_events_action_at ON audit_events(action, at DESC);
                """, ct);
        }

        await EnsureColumnAsync(connection, tx, "audit_events", "prev_hash", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "hash", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "device_id", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "device_name", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "service_token_id", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "api_version", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "idempotency_key", "TEXT NULL", ct);
        await EnsureColumnAsync(connection, tx, "audit_events", "hash_version", "INTEGER NOT NULL DEFAULT 1", ct);
    }
}
