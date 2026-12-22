using Microsoft.Data.Sqlite;

namespace VisionStudio.Api;

/// <summary>
/// v44：细粒度角色 + 关键操作审批单（2026-12-18）。
/// </summary>
public sealed partial class SqliteSchemaMigrationRunner
{
    private const string CriticalActionApprovalSchemaSql = """
CREATE TABLE IF NOT EXISTS critical_action_approvals (
    id TEXT NOT NULL PRIMARY KEY,
    action_id TEXT NOT NULL,
    target TEXT NOT NULL,
    payload_sha256 TEXT NOT NULL,
    summary TEXT NOT NULL,
    requested_by TEXT NOT NULL,
    requested_by_user_id TEXT NULL,
    requested_at TEXT NOT NULL,
    status TEXT NOT NULL CHECK(status IN ('Pending','Approved','Rejected','Consumed','Expired')),
    decided_by TEXT NULL,
    decided_at TEXT NULL,
    note TEXT NULL,
    consumed_by TEXT NULL,
    consumed_at TEXT NULL
);
CREATE INDEX IF NOT EXISTS ix_critical_action_approvals_status_requested_at ON critical_action_approvals(status, requested_at);
CREATE INDEX IF NOT EXISTS ix_critical_action_approvals_action_id ON critical_action_approvals(action_id);
CREATE UNIQUE INDEX IF NOT EXISTS ux_critical_action_approvals_pending ON critical_action_approvals(action_id, target, payload_sha256, requested_by) WHERE status = 'Pending';
""";

    /// <summary>
    /// security_users 的角色 CHECK 只能整表重建（SQLite 不支持修改 CHECK）：把 v2 的
    /// 3 角色约束扩成 7 角色（Operator / ProcessEngineer / VisionEngineer / DeviceEngineer /
    /// Engineer / Administrator / Auditor）。
    ///
    /// security_sessions 是唯一引用 security_users 的外键（ON DELETE CASCADE）：DROP 父表
    /// 会执行隐式 DELETE FROM 并级联清空会话行。先把会话行挪到无约束的暂存表并清空，
    /// 级联就没有子行可删；重建完成后原样放回——升级只换表结构，不踢掉在线登录。
    /// 列定义（含 id TEXT PRIMARY KEY 的可空怪癖与 failed_attempts 的 DEFAULT 0）必须与
    /// v2 + v28 的累计结果一致，否则 EfCoreSchemaParityTests 的差异清单会变化。
    /// </summary>
    private static async Task ApplySecurityUserRoleCheckRebuildAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        // v3 基线库早于安全域（v2 已 baselined 却没有 security_* 表）：与 v28 的处理一致，
        // 没有旧表时跳过整表重建；后续首次启用安全功能时由 SecurityStore 自建当前结构。
        if (!await TableExistsAsync(connection, tx, "security_users", ct)) return;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                CREATE TABLE security_users_v44 (
                    id TEXT PRIMARY KEY,
                    username TEXT NOT NULL,
                    normalized_username TEXT NOT NULL UNIQUE,
                    display_name TEXT NOT NULL,
                    role TEXT NOT NULL CHECK(role IN ('Operator','ProcessEngineer','VisionEngineer','DeviceEngineer','Engineer','Administrator','Auditor')),
                    enabled INTEGER NOT NULL,
                    password_salt BLOB NOT NULL,
                    password_hash BLOB NOT NULL,
                    password_iterations INTEGER NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    last_login_at TEXT NULL,
                    password_changed_at TEXT NOT NULL,
                    failed_attempts INTEGER NOT NULL DEFAULT 0,
                    locked_until TEXT NULL
                );
                INSERT INTO security_users_v44 (id, username, normalized_username, display_name, role, enabled,
                    password_salt, password_hash, password_iterations, created_at, updated_at, last_login_at,
                    password_changed_at, failed_attempts, locked_until)
                SELECT id, username, normalized_username, display_name, role, enabled,
                    password_salt, password_hash, password_iterations, created_at, updated_at, last_login_at,
                    password_changed_at, failed_attempts, locked_until
                FROM security_users;

                CREATE TABLE security_sessions_v44_keep AS SELECT * FROM security_sessions;
                DELETE FROM security_sessions;
                DROP TABLE security_users;
                ALTER TABLE security_users_v44 RENAME TO security_users;
                INSERT INTO security_sessions SELECT * FROM security_sessions_v44_keep;
                DROP TABLE security_sessions_v44_keep;
                """;
            await command.ExecuteNonQueryAsync(ct);
        }

        // 旧表的显式索引随 DROP 消失，按 v2 / v28 的名字与列序重建
        // （normalized_username 的 UNIQUE 内联在新表 DDL 里，自动索引随 RENAME 保留）。
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_security_users_role ON security_users(role, enabled);
                CREATE INDEX IF NOT EXISTS ix_security_sessions_user ON security_sessions(user_id, expires_at DESC);
                CREATE INDEX IF NOT EXISTS ix_security_sessions_expiry ON security_sessions(expires_at, revoked_at);
                """;
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
