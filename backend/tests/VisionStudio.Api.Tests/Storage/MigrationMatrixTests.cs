using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Storage.EfCore;
using Xunit;

namespace VisionStudio.Api.Tests.Storage;

public sealed class MigrationMatrixTests
{
    [Fact]
    public async Task Scenario1_EmptyDatabaseCreation_CreatesAllTablesAndIndexes_IncludingAuditEvents()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var runner = new SqliteSchemaMigrationRunner();
        var status = await runner.MigrateAsync(connection);

        Assert.True(status.UpToDate);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.CurrentVersion);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.TargetVersion);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.History.Count);
        Assert.All(status.History, entry => Assert.False(entry.Baselined));

        Assert.True(await TableExistsAsync(connection, "audit_events"));
        Assert.True(await TableExistsAsync(connection, "jobs"));
        Assert.True(await TableExistsAsync(connection, "job_versions"));
        Assert.True(await TableExistsAsync(connection, "run_traces"));
        Assert.True(await TableExistsAsync(connection, "security_users"));
        Assert.True(await TableExistsAsync(connection, "defect_model_comparison_reports"));
        Assert.True(await TableExistsAsync(connection, "trace_files"));
        Assert.True(await TableExistsAsync(connection, "media_index_items"));
        Assert.True(await TableExistsAsync(connection, "license_records"));

        var auditColumns = await ReadColumnsAsync(connection, "audit_events");
        Assert.Contains("seq", auditColumns);
        Assert.Contains("prev_hash", auditColumns);
        Assert.Contains("hash", auditColumns);
        Assert.Contains("device_id", auditColumns);
        Assert.Contains("device_name", auditColumns);
        Assert.Contains("service_token_id", auditColumns);
        Assert.Contains("api_version", auditColumns);
        Assert.Contains("idempotency_key", auditColumns);
        Assert.Contains("hash_version", auditColumns);

        Assert.True(await IndexExistsAsync(connection, "ix_audit_events_at"));
        Assert.True(await IndexExistsAsync(connection, "ix_audit_events_user_at"));
        Assert.True(await IndexExistsAsync(connection, "ix_audit_events_action_at"));
    }

    [Fact]
    public async Task Scenario2_V1ToCurrentVersion_UpgradesCleanlyWithAuditEvents()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await SeedV1DatabaseAsync(connection);

        var runner = new SqliteSchemaMigrationRunner();
        var status = await runner.MigrateAsync(connection);

        Assert.True(status.UpToDate);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.CurrentVersion);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.History.Count);
        Assert.True(status.History.Single(x => x.Version == 1).Baselined);
        Assert.All(status.History.Where(x => x.Version > 1), x => Assert.False(x.Baselined));

        Assert.True(await TableExistsAsync(connection, "audit_events"));
        Assert.True(await TableExistsAsync(connection, "security_users"));
        Assert.True(await TableExistsAsync(connection, "defect_model_comparison_reports"));
    }

    [Fact]
    public async Task Scenario3_V2ToCurrentVersion_UpgradesCleanlyWithAuditEvents()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await SeedV2DatabaseAsync(connection);

        var runner = new SqliteSchemaMigrationRunner();
        var status = await runner.MigrateAsync(connection);

        Assert.True(status.UpToDate);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.CurrentVersion);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.History.Count);
        Assert.All(status.History.Where(x => x.Version <= 2), x => Assert.True(x.Baselined));
        Assert.All(status.History.Where(x => x.Version > 2), x => Assert.False(x.Baselined));

        var auditColumns = await ReadColumnsAsync(connection, "audit_events");
        Assert.Contains("prev_hash", auditColumns);
        Assert.Contains("hash", auditColumns);
        Assert.Contains("device_id", auditColumns);
        Assert.Contains("hash_version", auditColumns);

        var usersSql = await ScalarStringAsync(connection,
            "SELECT sql FROM sqlite_master WHERE type='table' AND name='security_users';");
        Assert.Contains("Auditor", usersSql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scenario4_V3ToCurrentVersion_UpgradesCleanlyWithoutPreExistingSecurityTables()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await SeedPreSecurityV3DatabaseAsync(connection);

        var runner = new SqliteSchemaMigrationRunner();
        var status = await runner.MigrateAsync(connection);

        Assert.True(status.UpToDate);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.CurrentVersion);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.History.Count);
        Assert.All(status.History.Where(x => x.Version <= 3), x => Assert.True(x.Baselined));
        Assert.All(status.History.Where(x => x.Version > 3), x => Assert.False(x.Baselined));

        Assert.True(await TableExistsAsync(connection, "audit_events"));
        var auditColumns = await ReadColumnsAsync(connection, "audit_events");
        Assert.Contains("prev_hash", auditColumns);
        Assert.Contains("hash", auditColumns);
        Assert.Contains("device_id", auditColumns);
        Assert.Contains("hash_version", auditColumns);
        Assert.True(await IndexExistsAsync(connection, "ix_audit_events_at"));
    }

    [Fact]
    public async Task Scenario5_UpgradeWithExistingData_PreservesAllRowsWithoutDataLoss()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await SeedV2DatabaseAsync(connection);

        await ExecuteAsync(connection, """
            INSERT INTO jobs(id, name, description, created_at, updated_at, latest_version, published_version)
            VALUES('job-1', 'Inspect', 'Existing job', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', 1, 1);

            INSERT INTO job_versions(job_id, version, workflow_hash, created_at, note, workflow_json)
            VALUES('job-1', 1, 'wf-hash-1', '2026-01-01T00:00:00Z', 'initial', '{"id":"wf-1"}');

            INSERT INTO run_traces(run_id, started_at, source, job_id, job_version, workflow_id, workflow_name, workflow_hash, execution_status, disposition, total_duration_ms, node_count, overlay_count, has_preview, preview_relative_path, preview_bytes, error, note, node_reports_json, workflow_json, overlays_json)
            VALUES('run-1', '2026-01-01T00:01:00Z', 'ProductionRuntime', 'job-1', 1, 'wf-1', 'WF', 'wf-hash-1', 'Complete', 'ok', 12.5, 1, 0, 0, NULL, 0, NULL, NULL, '[]', NULL, '[]');

            INSERT INTO security_users(id, username, normalized_username, display_name, role, enabled, password_salt, password_hash, password_iterations, created_at, updated_at, last_login_at, password_changed_at)
            VALUES('user-1', 'admin', 'ADMIN', 'Admin', 'Administrator', 1, X'0102', X'0304', 10000, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', NULL, '2026-01-01T00:00:00Z');

            INSERT INTO audit_events(at, user_id, username, role, action, resource, method, path, status_code, success, target, correlation_id, client_ip)
            VALUES('2026-01-01T00:00:00Z', 'user-1', 'admin', 'Administrator', 'job.create', 'jobs', 'POST', '/api/jobs', 201, 1, 'job-1', 'corr-1', '127.0.0.1');
            """);

        var runner = new SqliteSchemaMigrationRunner();
        var status = await runner.MigrateAsync(connection);

        Assert.True(status.UpToDate);
        Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM jobs WHERE id='job-1';"));
        Assert.Equal("wf-hash-1", await ScalarStringAsync(connection, "SELECT base_workflow_hash FROM job_versions WHERE job_id='job-1' AND version=1;"));
        Assert.Equal("OK", await ScalarStringAsync(connection, "SELECT disposition FROM run_traces WHERE run_id='run-1';"));
        Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM security_users WHERE id='user-1' AND failed_attempts=0;"));
        Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM audit_events WHERE target='job-1' AND hash IS NOT NULL AND prev_hash IS NOT NULL;"));
    }

    [Fact]
    public async Task Scenario6_RepeatedMigrationExecution_IsIdempotentWithNoDuplicateDdl()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var runner = new SqliteSchemaMigrationRunner();
        var first = await runner.MigrateAsync(connection);
        var tablesAfterFirst = await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='table';");
        var indexesAfterFirst = await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='index';");

        var second = await runner.MigrateAsync(connection);
        var third = await runner.MigrateAsync(connection);

        Assert.True(second.UpToDate);
        Assert.True(third.UpToDate);
        Assert.Equal(first.CurrentVersion, second.CurrentVersion);
        Assert.Equal(first.CurrentVersion, third.CurrentVersion);
        Assert.Equal(first.History.Count, second.History.Count);
        Assert.Equal(first.History.Count, third.History.Count);
        Assert.Equal(
            first.History.Select(x => (x.Version, x.Checksum, x.AppliedAt)),
            third.History.Select(x => (x.Version, x.Checksum, x.AppliedAt)));
        Assert.Equal(tablesAfterFirst, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='table';"));
        Assert.Equal(indexesAfterFirst, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='index';"));
    }

    [Fact]
    public async Task Scenario7_SimulatedMidMigrationInterruption_IsTransactionalAndRecoverable()
    {
        using var env = new TempWebHostEnvironment();
        var dataDir = Path.Combine(env.ContentRootPath, "data");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "visionstudio.db");

        await using (var seed = new SqliteConnection($"Data Source={dbPath}"))
        {
            await seed.OpenAsync();
            await SeedPreSecurityV3DatabaseAsync(seed);
            await ExecuteAsync(seed, """
                INSERT INTO jobs(id, name, description, created_at, updated_at, latest_version, published_version)
                VALUES('job-int', 'Interrupted', '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', 1, NULL);
                """);
        }

        // Simulate a mid-migration failure/interruption inside a transaction (e.g. power loss before commit).
        await using (var interrupted = new SqliteConnection($"Data Source={dbPath}"))
        {
            await interrupted.OpenAsync();
            await using var tx = interrupted.BeginTransaction(deferred: false);
            await ExecuteAsync(interrupted, "CREATE TABLE partial_interrupted_table(id TEXT PRIMARY KEY);", tx);
            await ExecuteAsync(interrupted, "UPDATE schema_info SET version=99 WHERE id=1;", tx);
            await tx.RollbackAsync();
        }

        // Verify rolled-back state did not persist and recovery via SqliteMetadataDatabase succeeds.
        await using (var verify = new SqliteConnection($"Data Source={dbPath}"))
        {
            await verify.OpenAsync();
            Assert.Equal(3L, await ScalarLongAsync(verify, "SELECT version FROM schema_info WHERE id=1;"));
            Assert.False(await TableExistsAsync(verify, "partial_interrupted_table"));
        }

        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        var status = await db.GetSchemaStatusAsync();

        Assert.True(status.UpToDate);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.CurrentVersion);
        await using var finalConn = await db.OpenConnectionAsync();
        Assert.Equal(1L, await ScalarLongAsync(finalConn, "SELECT COUNT(*) FROM jobs WHERE id='job-int';"));
        Assert.True(await TableExistsAsync(finalConn, "audit_events"));
    }

    [Fact]
    public async Task Scenario8_MigrationFailure_PreservesOriginalDatabase()
    {
        using var env = new TempWebHostEnvironment();
        var dataDir = Path.Combine(env.ContentRootPath, "data");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "visionstudio.db");

        await using (var seed = new SqliteConnection($"Data Source={dbPath}"))
        {
            await seed.OpenAsync();
            await SeedV2DatabaseAsync(seed);
            await ExecuteAsync(seed, """
                CREATE TABLE schema_migration_history (
                    version INTEGER PRIMARY KEY,
                    name TEXT NOT NULL,
                    checksum TEXT NOT NULL,
                    applied_at TEXT NOT NULL,
                    duration_ms INTEGER NOT NULL,
                    baselined INTEGER NOT NULL DEFAULT 0
                );
                INSERT INTO schema_migration_history(version, name, checksum, applied_at, duration_ms, baselined)
                VALUES(1, 'V0.20 base metadata schema', 'corrupted-checksum', '2026-01-01T00:00:00Z', 0, 1);
                INSERT INTO jobs(id, name, description, created_at, updated_at, latest_version, published_version)
                VALUES('job-preserve', 'Preserved', '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', 1, NULL);
                """);
        }

        var runner = new SqliteSchemaMigrationRunner();
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.MigrateAsync(conn));
            Assert.Contains("checksum drift", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Original version, table count, and existing rows must be completely preserved.
        await using (var verify = new SqliteConnection($"Data Source={dbPath}"))
        {
            await verify.OpenAsync();
            Assert.Equal(2L, await ScalarLongAsync(verify, "SELECT version FROM schema_info WHERE id=1;"));
            Assert.Equal(1L, await ScalarLongAsync(verify, "SELECT COUNT(*) FROM jobs WHERE id='job-preserve';"));
            Assert.False(await TableExistsAsync(verify, "defect_model_comparison_reports"));
        }
    }

    [Fact]
    public async Task Scenario9_EfCoreModelVsSqliteSchema_MaintainsParity()
    {
        await using var migrated = new SqliteConnection("Data Source=:memory:");
        await migrated.OpenAsync();
        var status = await new SqliteSchemaMigrationRunner().MigrateAsync(migrated);
        Assert.True(status.UpToDate);

        await using var generated = new SqliteConnection("Data Source=:memory:");
        await generated.OpenAsync();
        await using var db = new VisionStudioDbContext(
            new DbContextOptionsBuilder<VisionStudioDbContext>().UseSqlite(generated).Options);
        await db.Database.EnsureCreatedAsync();

        var migratedAuditColumns = await ReadColumnsAsync(migrated, "audit_events");
        var efAuditColumns = await ReadColumnsAsync(generated, "audit_events");
        Assert.Equal(migratedAuditColumns.Order(StringComparer.Ordinal), efAuditColumns.Order(StringComparer.Ordinal));
    }

    private static async Task SeedV1DatabaseAsync(SqliteConnection connection)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE schema_info(id INTEGER PRIMARY KEY CHECK(id = 1), version INTEGER NOT NULL);
            INSERT INTO schema_info(id, version) VALUES(1, 1);

            CREATE TABLE jobs (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                description TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                latest_version INTEGER NOT NULL,
                published_version INTEGER NULL
            );
            CREATE TABLE job_versions (
                job_id TEXT NOT NULL,
                version INTEGER NOT NULL,
                workflow_hash TEXT NOT NULL,
                created_at TEXT NOT NULL,
                note TEXT NOT NULL,
                workflow_json TEXT NOT NULL,
                PRIMARY KEY(job_id, version),
                FOREIGN KEY(job_id) REFERENCES jobs(id) ON DELETE CASCADE
            );
            CREATE INDEX ix_job_versions_created ON job_versions(job_id, created_at DESC);
            CREATE TABLE job_publication_history (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                job_id TEXT NOT NULL,
                version INTEGER NOT NULL,
                action TEXT NOT NULL,
                at TEXT NOT NULL,
                FOREIGN KEY(job_id) REFERENCES jobs(id) ON DELETE CASCADE
            );
            CREATE INDEX ix_job_publication_history_job ON job_publication_history(job_id, seq);

            CREATE TABLE calibration_assets (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                description TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                latest_version INTEGER NOT NULL,
                published_version INTEGER NULL
            );
            CREATE TABLE calibration_versions (
                asset_id TEXT NOT NULL,
                version INTEGER NOT NULL,
                snapshot_hash TEXT NOT NULL,
                created_at TEXT NOT NULL,
                note TEXT NOT NULL,
                workspace_json TEXT NOT NULL,
                result_json TEXT NOT NULL,
                PRIMARY KEY(asset_id, version),
                FOREIGN KEY(asset_id) REFERENCES calibration_assets(id) ON DELETE CASCADE
            );
            CREATE INDEX ix_calibration_versions_created ON calibration_versions(asset_id, created_at DESC);
            CREATE TABLE calibration_publication_history (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                asset_id TEXT NOT NULL,
                version INTEGER NOT NULL,
                action TEXT NOT NULL,
                at TEXT NOT NULL,
                FOREIGN KEY(asset_id) REFERENCES calibration_assets(id) ON DELETE CASCADE
            );
            CREATE INDEX ix_calibration_publication_history_asset ON calibration_publication_history(asset_id, seq);

            CREATE TABLE run_traces (
                run_id TEXT PRIMARY KEY,
                started_at TEXT NOT NULL,
                source TEXT NOT NULL,
                job_id TEXT NULL,
                job_version INTEGER NULL,
                workflow_id TEXT NOT NULL,
                workflow_name TEXT NOT NULL,
                workflow_hash TEXT NULL,
                execution_status TEXT NOT NULL,
                disposition TEXT NOT NULL,
                total_duration_ms REAL NOT NULL,
                node_count INTEGER NOT NULL,
                overlay_count INTEGER NOT NULL,
                has_preview INTEGER NOT NULL,
                preview_relative_path TEXT NULL,
                preview_bytes INTEGER NOT NULL DEFAULT 0,
                error TEXT NULL,
                note TEXT NULL,
                node_reports_json TEXT NOT NULL,
                workflow_json TEXT NULL,
                overlays_json TEXT NOT NULL
            );
            CREATE INDEX ix_run_traces_started ON run_traces(started_at DESC);
            CREATE INDEX ix_run_traces_job_started ON run_traces(job_id, started_at DESC);
            CREATE INDEX ix_run_traces_disposition_started ON run_traces(disposition, started_at DESC);
            CREATE INDEX ix_run_traces_preview_started ON run_traces(has_preview, started_at);

            CREATE TABLE migration_state (
                key TEXT PRIMARY KEY,
                completed_at TEXT NOT NULL,
                detail TEXT NULL
            );
            """);
    }

    private static async Task SeedV2DatabaseAsync(SqliteConnection connection)
    {
        await SeedV1DatabaseAsync(connection);
        await ExecuteAsync(connection, """
            UPDATE schema_info SET version=2 WHERE id=1;

            CREATE TABLE security_users (
                id TEXT PRIMARY KEY,
                username TEXT NOT NULL,
                normalized_username TEXT NOT NULL UNIQUE,
                display_name TEXT NOT NULL,
                role TEXT NOT NULL CHECK(role IN ('Operator','Engineer','Administrator')),
                enabled INTEGER NOT NULL,
                password_salt BLOB NOT NULL,
                password_hash BLOB NOT NULL,
                password_iterations INTEGER NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                last_login_at TEXT NULL,
                password_changed_at TEXT NOT NULL
            );
            CREATE INDEX ix_security_users_role ON security_users(role, enabled);

            CREATE TABLE security_sessions (
                token_hash TEXT PRIMARY KEY,
                user_id TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                last_seen_at TEXT NOT NULL,
                revoked_at TEXT NULL,
                FOREIGN KEY(user_id) REFERENCES security_users(id) ON DELETE CASCADE
            );
            CREATE INDEX ix_security_sessions_user ON security_sessions(user_id, expires_at DESC);
            CREATE INDEX ix_security_sessions_expiry ON security_sessions(expires_at, revoked_at);

            CREATE TABLE audit_events (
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
                client_ip TEXT NULL
            );
            CREATE INDEX ix_audit_events_at ON audit_events(at DESC);
            CREATE INDEX ix_audit_events_user_at ON audit_events(username, at DESC);
            CREATE INDEX ix_audit_events_action_at ON audit_events(action, at DESC);
            """);
    }

    private static async Task SeedPreSecurityV3DatabaseAsync(SqliteConnection connection)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE schema_info(id INTEGER PRIMARY KEY, version INTEGER NOT NULL);
            INSERT INTO schema_info(id, version) VALUES(1, 3);
            CREATE TABLE jobs(id TEXT PRIMARY KEY, name TEXT NOT NULL DEFAULT '', description TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL DEFAULT '', updated_at TEXT NOT NULL DEFAULT '', latest_version INTEGER NOT NULL DEFAULT 1, published_version INTEGER NULL, published_dependency_manifest_hash TEXT NULL);
            CREATE TABLE job_versions(job_id TEXT NOT NULL, version INTEGER NOT NULL, workflow_hash TEXT NOT NULL, created_at TEXT NOT NULL, note TEXT NOT NULL, workflow_json TEXT NOT NULL, PRIMARY KEY(job_id, version));
            CREATE TABLE run_traces(run_id TEXT PRIMARY KEY, started_at TEXT NOT NULL DEFAULT '', completed_at TEXT NOT NULL DEFAULT '', duration_ms REAL NOT NULL DEFAULT 0, success INTEGER NOT NULL DEFAULT 0, disposition TEXT NOT NULL DEFAULT '', source TEXT NOT NULL DEFAULT '', job_id TEXT NULL, job_version INTEGER NULL, workflow_hash TEXT NOT NULL DEFAULT '', workflow_json TEXT NULL, node_reports_json TEXT NOT NULL DEFAULT '[]', overlays_json TEXT NOT NULL DEFAULT '[]', has_preview INTEGER NOT NULL DEFAULT 0, preview_relative_path TEXT NULL, preview_bytes INTEGER NOT NULL DEFAULT 0, error TEXT NULL, dependency_manifest_hash TEXT NULL);
            """);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, SqliteTransaction? tx = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ScalarStringAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string table)
    {
        return await ScalarLongAsync(connection,
            $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='{table}';") == 1;
    }

    private static async Task<bool> IndexExistsAsync(SqliteConnection connection, string index)
    {
        return await ScalarLongAsync(connection,
            $"SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='{index}';") == 1;
    }

    private static async Task<List<string>> ReadColumnsAsync(SqliteConnection connection, string table)
    {
        var columns = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            columns.Add(reader.GetString(1));
        return columns;
    }
}
