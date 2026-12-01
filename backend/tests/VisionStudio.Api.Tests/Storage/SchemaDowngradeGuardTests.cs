using Microsoft.Data.Sqlite;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 升级回滚的安全守卫（2026-12-01）。
///
/// 现场回滚的唯一路径是「恢复到升级前的数据库快照」。在那之前，旧版本宿主会先撞上新库——
/// <see cref="SqliteSchemaMigrationRunner.MigrateAsync"/> 必须**拒绝启动**，而且拒绝时
/// 一个字节都不能改：如果旧版本"顺手"把 schema_info 降级回去，新版迁移过的表就成了无主结构，
/// 再升回来时迁移会因历史行缺失而重复执行 DDL，这比启动失败严重得多。
///
/// 这两条守卫此前没有任何测试（grep "newer than this host supports" 在 tests/ 下零命中），
/// 而它们恰好是回滚场景最先执行到的代码。
/// </summary>
public sealed class SchemaDowngradeGuardTests
{
    [Fact]
    public async Task MigrateAsync_RejectsSchemaInfoNewerThanHost_AndNamesBothVersions()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();

        var newer = SqliteSchemaMigrationRunner.CurrentVersion + 1;
        await using var connection = await db.OpenConnectionAsync();
        await ExecuteAsync(connection, $"UPDATE schema_info SET version={newer} WHERE id=1;");

        var runner = new SqliteSchemaMigrationRunner();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.MigrateAsync(connection));

        // 诊断必须同时给出"库是什么版本"和"这宿主支持到哪"，否则现场只能猜。
        Assert.Contains("newer than this host supports", error.Message, StringComparison.Ordinal);
        Assert.Contains($"v{newer}", error.Message, StringComparison.Ordinal);
        Assert.Contains($"v{SqliteSchemaMigrationRunner.CurrentVersion}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrateAsync_RejectsHistoryNewerThanHost()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();

        // schema_info 被人工改回低版本、但历史行证明更高版本已提交——这是更隐蔽的一种"新库"，
        // 单看 schema_info 会误判成可以升级。
        var newer = SqliteSchemaMigrationRunner.CurrentVersion + 1;
        await using var connection = await db.OpenConnectionAsync();
        await ExecuteAsync(connection, $"UPDATE schema_info SET version=1 WHERE id=1;");
        await ExecuteAsync(connection,
            "INSERT INTO schema_migration_history (version, name, checksum, applied_at, duration_ms) " +
            $"VALUES ({newer}, 'probe', 'probe', '2026-12-01T00:00:00Z', 0);");

        var runner = new SqliteSchemaMigrationRunner();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.MigrateAsync(connection));
        Assert.Contains("newer than this host supports", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrateAsync_RejectionLeavesDatabaseByteIdentical()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();

        var newer = SqliteSchemaMigrationRunner.CurrentVersion + 1;
        await using var connection = await db.OpenConnectionAsync();
        await ExecuteAsync(connection, $"UPDATE schema_info SET version={newer} WHERE id=1;");

        var versionBefore = await ScalarAsync(connection, "SELECT version FROM schema_info WHERE id=1;");
        var historyBefore = await ScalarAsync(connection, "SELECT COUNT(*) FROM schema_migration_history;");
        var tablesBefore = await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='table';");

        var runner = new SqliteSchemaMigrationRunner();
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.MigrateAsync(connection));

        // 回滚安全的核心：拒绝是纯只读的。版本不能被降级、历史不能新增、DDL 不能有半截残留。
        Assert.Equal(versionBefore, await ScalarAsync(connection, "SELECT version FROM schema_info WHERE id=1;"));
        Assert.Equal(historyBefore, await ScalarAsync(connection, "SELECT COUNT(*) FROM schema_migration_history;"));
        Assert.Equal(tablesBefore, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='table';"));
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
