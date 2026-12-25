using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace VisionStudio.Api;

public sealed record SchemaMigrationStatus(
    int CurrentVersion,
    int TargetVersion,
    bool UpToDate,
    IReadOnlyList<SchemaMigrationHistoryEntry> History);

public sealed record SchemaMigrationHistoryEntry(
    int Version,
    string Name,
    string Checksum,
    DateTimeOffset AppliedAt,
    long DurationMs,
    bool Baselined);

/// <summary>
/// Explicit, ordered SQLite schema migration runner. V0.28 replaces ad-hoc startup
/// EnsureColumn calls with a deterministic migration chain and checksum history.
/// </summary>
public sealed partial class SqliteSchemaMigrationRunner
{
    public const int CurrentVersion = 56;

    public async Task<SchemaMigrationStatus> MigrateAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await EnsureInfrastructureAsync(connection, ct);
        // Serialize the version read, baseline and DDL across connections/processes. Without
        // this lock two hosts can both observe the same version and race to insert its history.
        await using var tx = connection.BeginTransaction(deferred: false);
        try
        {
            var current = await ReadCurrentVersionAsync(connection, ct);
            if (current > CurrentVersion)
                throw new InvalidOperationException($"Database schema v{current} is newer than this host supports (v{CurrentVersion}).");

            // schema_info and history are written in the same transaction for every migration.
            // Higher history rows prove those migrations committed, but a missing lower row may
            // represent a deliberately replayed repair (for example a dropped v37 table). Apply
            // only missing versions; never replay versions that still have committed history.
            var historyVersion = await ReadHistoryVersionAsync(connection, ct);
            if (historyVersion > CurrentVersion)
                throw new InvalidOperationException($"Database schema v{historyVersion} is newer than this host supports (v{CurrentVersion}).");

            // Existing V0.20-V0.27 installations predate migration_history. Baseline already-applied
            // versions without replaying DDL, then continue normally from the next version.
            if (current > 0)
                await BaselineHistoryAsync(connection, current, ct);

            foreach (var migration in Migrations.Where(x => x.Version > current && x.Version <= CurrentVersion).OrderBy(x => x.Version))
            {
                if (await HistoryContainsAsync(connection, migration.Version, ct))
                    continue;
                await ApplyAsync(connection, tx, migration, ct);
            }

            await VerifyHistoryChecksumsAsync(connection, ct);
            var finalVersion = await ReadCurrentVersionAsync(connection, ct);
            if (historyVersion > finalVersion)
            {
                await using var reconcile = connection.CreateCommand();
                reconcile.Transaction = tx;
                reconcile.CommandText = "UPDATE schema_info SET version=$version WHERE id=1;";
                reconcile.Parameters.AddWithValue("$version", historyVersion);
                await reconcile.ExecuteNonQueryAsync(ct);
                finalVersion = historyVersion;
            }
            var history = await ReadHistoryAsync(connection, ct);
            await tx.CommitAsync(ct);
            return new SchemaMigrationStatus(finalVersion, CurrentVersion, finalVersion == CurrentVersion, history);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<SchemaMigrationStatus> GetStatusAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await EnsureInfrastructureAsync(connection, ct);
        var current = await ReadCurrentVersionAsync(connection, ct);
        return new SchemaMigrationStatus(current, CurrentVersion, current == CurrentVersion, await ReadHistoryAsync(connection, ct));
    }

    private static async Task EnsureInfrastructureAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
CREATE TABLE IF NOT EXISTS schema_info (
    id INTEGER PRIMARY KEY CHECK(id = 1),
    version INTEGER NOT NULL
);
INSERT OR IGNORE INTO schema_info(id, version) VALUES(1, 0);

CREATE TABLE IF NOT EXISTS schema_migration_history (
    version INTEGER PRIMARY KEY,
    name TEXT NOT NULL,
    checksum TEXT NOT NULL,
    applied_at TEXT NOT NULL,
    duration_ms INTEGER NOT NULL,
    baselined INTEGER NOT NULL DEFAULT 0
);
""";
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> ReadCurrentVersionAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM schema_info WHERE id=1;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }

    private static async Task<int> ReadHistoryVersionAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(version),0) FROM schema_migration_history;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }

    private static async Task<bool> HistoryContainsAsync(SqliteConnection connection, int version, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM schema_migration_history WHERE version=$version);";
        command.Parameters.AddWithValue("$version", version);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != 0;
    }

    private static async Task BaselineHistoryAsync(SqliteConnection connection, int current, CancellationToken ct)
    {
        foreach (var migration in Migrations.Where(x => x.Version <= current))
        {
            await using var check = connection.CreateCommand();
            check.CommandText = "SELECT checksum FROM schema_migration_history WHERE version=$version;";
            check.Parameters.AddWithValue("$version", migration.Version);
            var existing = await check.ExecuteScalarAsync(ct) as string;
            if (existing is not null)
            {
                if (!migration.MatchesChecksum(existing))
                    throw new InvalidOperationException($"Schema migration checksum drift detected for v{migration.Version} ({migration.Name}).");
                continue;
            }

            await using var insert = connection.CreateCommand();
            insert.CommandText = """
INSERT INTO schema_migration_history(version,name,checksum,applied_at,duration_ms,baselined)
VALUES($version,$name,$checksum,$at,0,1);
""";
            insert.Parameters.AddWithValue("$version", migration.Version);
            insert.Parameters.AddWithValue("$name", migration.Name);
            insert.Parameters.AddWithValue("$checksum", migration.Checksum);
            insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task ApplyAsync(SqliteConnection connection, SqliteTransaction tx, Migration migration, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (migration.ExecuteSql && !string.IsNullOrWhiteSpace(migration.Sql))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = migration.Sql;
            await command.ExecuteNonQueryAsync(ct);
        }

        if (migration.CustomApply is not null)
            await migration.CustomApply(connection, tx, ct);

        await using (var version = connection.CreateCommand())
        {
            version.Transaction = tx;
            version.CommandText = "UPDATE schema_info SET version=$version WHERE id=1;";
            version.Parameters.AddWithValue("$version", migration.Version);
            await version.ExecuteNonQueryAsync(ct);
        }

        sw.Stop();
        await using (var history = connection.CreateCommand())
        {
            history.Transaction = tx;
            history.CommandText = """
INSERT INTO schema_migration_history(version,name,checksum,applied_at,duration_ms,baselined)
VALUES($version,$name,$checksum,$at,$duration,0);
""";
            history.Parameters.AddWithValue("$version", migration.Version);
            history.Parameters.AddWithValue("$name", migration.Name);
            history.Parameters.AddWithValue("$checksum", migration.Checksum);
            history.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            history.Parameters.AddWithValue("$duration", sw.ElapsedMilliseconds);
            await history.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task VerifyHistoryChecksumsAsync(SqliteConnection connection, CancellationToken ct)
    {
        foreach (var migration in Migrations)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT checksum FROM schema_migration_history WHERE version=$version;";
            command.Parameters.AddWithValue("$version", migration.Version);
            var value = await command.ExecuteScalarAsync(ct) as string;
            if (value is null) continue;
            if (!migration.MatchesChecksum(value))
                throw new InvalidOperationException($"Schema migration checksum drift detected for v{migration.Version} ({migration.Name}).");
        }
    }

    private static async Task<IReadOnlyList<SchemaMigrationHistoryEntry>> ReadHistoryAsync(SqliteConnection connection, CancellationToken ct)
    {
        var result = new List<SchemaMigrationHistoryEntry>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT version,name,checksum,applied_at,duration_ms,baselined FROM schema_migration_history ORDER BY version;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new SchemaMigrationHistoryEntry(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3)), reader.GetInt64(4), reader.GetInt32(5) != 0));
        return result;
    }
}
