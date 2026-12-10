using VisionStudio.Api.Infrastructure;
using Microsoft.Data.Sqlite;

namespace VisionStudio.Api;

/// <summary>
/// Shared SQLite metadata database. Large binary artifacts stay on the filesystem;
/// transactional/searchable metadata and immutable JSON snapshots live here.
/// Schema lifecycle is owned by <see cref="SqliteSchemaMigrationRunner"/>.
/// </summary>
public sealed class SqliteMetadataDatabase
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);
    private readonly SqliteSchemaMigrationRunner _migrations = new();
    private volatile bool _initialized;
    private int _restoring;

    public SqliteMetadataDatabase(IWebHostEnvironment env, IConfiguration? configuration = null)
    {
        DataRoot = VisionStudioDataRoot.Resolve(env.ContentRootPath, configuration);
        Directory.CreateDirectory(DataRoot);
        _databasePath = Path.Combine(DataRoot, "visionstudio.db");
        _connectionString = BuildConnectionString(_databasePath, SqliteOpenMode.ReadWriteCreate, pooling: true);
    }

    public string DataRoot { get; }
    public string DatabasePath => _databasePath;
    public int CurrentSchemaVersion => SqliteSchemaMigrationRunner.CurrentVersion;

    public void ReleaseIdleConnections()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    /// <summary>
    /// 同步打开连接：仅供 <see cref="IModelAssetSource"/> 这类必须同步返回的读路径使用。
    /// 若尚未初始化，在线程池执行迁移以免阻塞或死锁于调用方 SynchronizationContext。
    /// </summary>
    public SqliteConnection OpenConnection()
    {
        EnsureNotRestoring();
        if (!_initialized)
            Task.Run(() => EnsureInitializedAsync()).GetAwaiter().GetResult();
        EnsureNotRestoring();
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        // foreign_keys 已由连接串（Foreign Keys=True）在每个物理连接上应用，这里只保留必须的会话级设置。
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default, bool strongDurability = false)
    {
        EnsureNotRestoring();
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        EnsureNotRestoring();
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await ConfigureConnectionAsync(connection, ct, strongDurability).ConfigureAwait(false);
        return connection;
    }

    public async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await _initializeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await ConfigureConnectionAsync(connection, ct).ConfigureAwait(false);
            await ConfigureWalAsync(connection, ct).ConfigureAwait(false);
            await _migrations.MigrateAsync(connection, ct).ConfigureAwait(false);
            _initialized = true;
        }
        finally { _initializeGate.Release(); }
    }

    private void EnsureNotRestoring()
    {
        if (Volatile.Read(ref _restoring) != 0)
            throw new InvalidOperationException("Database restore is in progress; retry after maintenance completes.");
    }

    public async Task<SchemaMigrationStatus> GetSchemaStatusAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await ConfigureConnectionAsync(connection, ct);
        return await _migrations.GetStatusAsync(connection, ct);
    }

    /// <summary>Create a transactionally consistent SQLite snapshot using the Online Backup API.</summary>
    public async Task CreateSnapshotAsync(string destinationPath, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _snapshotGate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
            if (File.Exists(destinationPath)) File.Delete(destinationPath);

            await using var source = new SqliteConnection(_connectionString);
            await source.OpenAsync(ct);
            await ConfigureConnectionAsync(source, ct);
            await using (var checkpoint = source.CreateCommand())
            {
                checkpoint.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
                await checkpoint.ExecuteNonQueryAsync(ct);
            }

            await using var destination = new SqliteConnection(BuildConnectionString(destinationPath, SqliteOpenMode.ReadWriteCreate, pooling: false));
            await destination.OpenAsync(ct);
            source.BackupDatabase(destination);
        }
        finally { _snapshotGate.Release(); }
    }

    /// <summary>
    /// Restore a verified SQLite snapshot into the live database using the Online Backup API,
    /// then migrate it forward to the current schema. Callers must establish maintenance mode first.
    /// </summary>
    public async Task RestoreSnapshotAsync(string snapshotPath, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        await _snapshotGate.WaitAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _restoring, 1);
        try
        {
            SqliteConnection.ClearAllPools();
            await using var source = new SqliteConnection(BuildConnectionString(snapshotPath, SqliteOpenMode.ReadOnly, pooling: false));
            await source.OpenAsync(ct).ConfigureAwait(false);
            await using var destination = new SqliteConnection(_connectionString);
            await destination.OpenAsync(ct).ConfigureAwait(false);
            await ConfigureConnectionAsync(destination, ct).ConfigureAwait(false);
            source.BackupDatabase(destination);
            await ConfigureWalAsync(destination, ct).ConfigureAwait(false);
            await _migrations.MigrateAsync(destination, ct).ConfigureAwait(false);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Volatile.Write(ref _restoring, 0);
            _snapshotGate.Release();
        }
    }

    /// <summary>Migrate an extracted backup in isolation before hashing or touching the live database.</summary>
    public async Task<(bool Ok, string Result, int SchemaVersion)> PrepareSnapshotForRestoreAsync(string snapshotPath, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(BuildConnectionString(snapshotPath, SqliteOpenMode.ReadWrite, pooling: false));
        await connection.OpenAsync(ct);
        await ConfigureConnectionAsync(connection, ct);
        await _migrations.MigrateAsync(connection, ct);
        await using var integrity = connection.CreateCommand();
        integrity.CommandText = "PRAGMA integrity_check;";
        var result = Convert.ToString(await integrity.ExecuteScalarAsync(ct)) ?? "unknown";
        await using var schema = connection.CreateCommand();
        schema.CommandText = "SELECT version FROM schema_info WHERE id=1;";
        var version = Convert.ToInt32(await schema.ExecuteScalarAsync(ct));
        return (string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase), result, version);
    }

    public static async Task<(bool Ok, string Result, int SchemaVersion)> ValidateSnapshotAsync(string snapshotPath, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(BuildConnectionString(snapshotPath, SqliteOpenMode.ReadOnly, pooling: false));
        await connection.OpenAsync(ct);
        await using var integrity = connection.CreateCommand();
        integrity.CommandText = "PRAGMA integrity_check;";
        var result = Convert.ToString(await integrity.ExecuteScalarAsync(ct)) ?? "unknown";
        var schemaVersion = 0;
        await using var schema = connection.CreateCommand();
        schema.CommandText = "SELECT CASE WHEN EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='schema_info') THEN (SELECT version FROM schema_info WHERE id=1) ELSE 0 END;";
        schemaVersion = Convert.ToInt32(await schema.ExecuteScalarAsync(ct));
        return (string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase), result, schemaVersion);
    }

    private static async Task ConfigureConnectionAsync(SqliteConnection connection, CancellationToken ct, bool strongDurability = false)
    {
        await using var pragma = connection.CreateCommand();
        // R03（2026-10-12 复审）：WAL+NORMAL 下**已提交事务仍可能在断电后回退**。关键提交
        // （生产追溯的起始登记与最终结果、Job 发布）显式升级到 FULL——每次提交 fsync WAL，
        // 保证"追溯已提交 ⇒ 断电后仍存在"这一前置条件，使设备动作意图的闭合与可恢复证据绑定。
        // 其余路径保持 NORMAL（WAL 下一致性不受影响，仅耐久性弱化，换取现场节拍）。
        pragma.CommandText = strongDurability
            ? "PRAGMA busy_timeout=5000; PRAGMA synchronous=FULL;"
            : "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        await pragma.ExecuteNonQueryAsync(ct);
    }

    private static async Task ConfigureWalAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var wal = connection.CreateCommand();
        wal.CommandText = "PRAGMA journal_mode=WAL;";
        await wal.ExecuteScalarAsync(ct);
        wal.CommandText = "PRAGMA journal_size_limit=67108864;";
        await wal.ExecuteNonQueryAsync(ct);
    }

    private static string BuildConnectionString(string path, SqliteOpenMode mode, bool pooling)
        => new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = pooling,
            DefaultTimeout = 5,
            // 外键开关交给连接串：每次 Open（含池化复用）由提供程序统一应用，无需再手写 PRAGMA。
            ForeignKeys = true
        }.ToString();
}
