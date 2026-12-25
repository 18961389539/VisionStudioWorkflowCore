using Microsoft.Data.Sqlite;

namespace VisionStudio.Api.Tests;

public sealed class DatasetItemUnlabeledMigrationTests
{
    [Fact]
    public async Task FreshDatabase_AllowsUnlabeled_AndStillRejectsUnknownDisposition()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var status = await new SqliteSchemaMigrationRunner().MigrateAsync(connection);
        Assert.Equal(SqliteSchemaMigrationRunner.CurrentVersion, status.CurrentVersion);

        await InsertDatasetAsync(connection);
        await InsertItemAsync(connection, "i-1", "UNLABELED");
        Assert.Equal(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM validation_dataset_items WHERE expected_disposition='UNLABELED';"));

        var ex = await Assert.ThrowsAsync<SqliteException>(() => InsertItemAsync(connection, "i-2", "BAD"));
        Assert.Contains("CHECK", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task V47ToV48_PreservesRowsIndexAndForeignKeys_AndEnablesUnlabeled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await ExecuteAsync(connection, "PRAGMA foreign_keys=ON;");
        var runner = new SqliteSchemaMigrationRunner();
        await runner.MigrateAsync(connection);

        await InsertDatasetAsync(connection);
        await InsertItemAsync(connection, "item-ok", "OK", "note-ok", 2, """[{"defectType":"scratch"}]""");
        await InsertItemAsync(connection, "item-ng", "NG", "note-ng", 1, "[]");
        await RewindToV47Async(connection);
        await Assert.ThrowsAsync<SqliteException>(() => InsertItemAsync(connection, "item-blocked", "UNLABELED"));

        var status = await runner.MigrateAsync(connection);

        Assert.True(status.UpToDate);
        Assert.True(status.CurrentVersion >= 48);
        Assert.Equal(2L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM validation_dataset_items;"));
        Assert.Equal(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM validation_dataset_items WHERE item_id='item-ok' AND expected_disposition='OK' AND note='note-ok' AND defect_annotations_json='[{\"defectType\":\"scratch\"}]';"));
        Assert.Equal(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM validation_dataset_items WHERE item_id='item-ng' AND expected_disposition='NG';"));
        Assert.Equal(1L, await ScalarLongAsync(connection, """
SELECT COUNT(*) FROM sqlite_master
WHERE type='index' AND name='ix_validation_dataset_items_source' AND tbl_name='validation_dataset_items';
"""));
        Assert.Equal(0L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM pragma_foreign_key_check('validation_dataset_items');"));

        await InsertItemAsync(connection, "item-unlabeled", "UNLABELED");
        Assert.Equal(3L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM validation_dataset_items;"));
        var invalid = await Assert.ThrowsAsync<SqliteException>(() => InsertItemAsync(connection, "item-invalid", "BAD"));
        Assert.Contains("CHECK", invalid.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task V48Rebuild_FailsAndRollsBack_WhenOrphanForeignKeyEvidenceExists()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await ExecuteAsync(connection, "PRAGMA foreign_keys=ON;");
        var runner = new SqliteSchemaMigrationRunner();
        await runner.MigrateAsync(connection);

        await InsertDatasetAsync(connection);
        await InsertItemAsync(connection, "item-valid", "OK");
        await RewindToV47Async(connection);

        await ExecuteAsync(connection, "PRAGMA foreign_keys=OFF;");
        await InsertItemAsync(connection, "item-orphan", "NG", datasetId: "missing-dataset");
        Assert.Equal(2L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM validation_dataset_items;"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.MigrateAsync(connection));

        Assert.Contains("foreign_key_check", error.Message, StringComparison.Ordinal);
        Assert.Equal(47L, await ScalarLongAsync(connection, "SELECT version FROM schema_info WHERE id=1;"));
        Assert.Equal(0L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM schema_migration_history WHERE version=48;"));
        Assert.Equal(2L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM validation_dataset_items;"));
        Assert.Equal(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM validation_dataset_items WHERE item_id='item-valid';"));
        Assert.Equal(1L, await ScalarLongAsync(connection,
            "SELECT COUNT(*) FROM validation_dataset_items WHERE item_id='item-orphan';"));
        var oldSql = await ScalarStringAsync(connection,
            "SELECT sql FROM sqlite_master WHERE type='table' AND name='validation_dataset_items';");
        Assert.Contains("expected_disposition IN ('OK','NG')", oldSql, StringComparison.Ordinal);
        Assert.DoesNotContain("'UNLABELED'", oldSql, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task RewindToV47Async(SqliteConnection connection)
    {
        await ExecuteAsync(connection, """
DROP INDEX IF EXISTS ix_validation_dataset_items_source;
CREATE TABLE validation_dataset_items_v47 (
    dataset_id TEXT NOT NULL,
    item_id TEXT NOT NULL,
    source_kind TEXT NOT NULL CHECK(source_kind IN ('TRACE','MEDIA')),
    source_ref TEXT NOT NULL,
    expected_disposition TEXT NOT NULL CHECK(expected_disposition IN ('OK','NG')),
    note TEXT NULL,
    sort_order INTEGER NOT NULL,
    added_at TEXT NOT NULL,
    defect_annotations_json TEXT NOT NULL DEFAULT '[]',
    PRIMARY KEY(dataset_id,item_id),
    UNIQUE(dataset_id,source_kind,source_ref),
    FOREIGN KEY(dataset_id) REFERENCES validation_datasets(id) ON DELETE CASCADE
);
INSERT INTO validation_dataset_items_v47
    (dataset_id,item_id,source_kind,source_ref,expected_disposition,note,sort_order,added_at,defect_annotations_json)
SELECT dataset_id,item_id,source_kind,source_ref,expected_disposition,note,sort_order,added_at,defect_annotations_json
FROM validation_dataset_items;
DROP TABLE validation_dataset_items;
ALTER TABLE validation_dataset_items_v47 RENAME TO validation_dataset_items;
CREATE INDEX ix_validation_dataset_items_source
    ON validation_dataset_items(source_kind,source_ref);
UPDATE schema_info SET version=47 WHERE id=1;
DELETE FROM schema_migration_history WHERE version=48;
""");
    }

    private static Task InsertDatasetAsync(SqliteConnection connection)
        => ExecuteAsync(connection, """
INSERT INTO validation_datasets(id,name,description,topology_hash,created_at,updated_at)
VALUES('dataset-1','Migration dataset','test',NULL,'2026-12-23T00:00:00Z','2026-12-23T00:00:00Z');
""");

    private static Task InsertItemAsync(
        SqliteConnection connection,
        string itemId,
        string disposition,
        string? note = null,
        int sortOrder = 0,
        string annotations = "[]",
        string datasetId = "dataset-1")
    {
        return ExecuteAsync(connection, """
INSERT INTO validation_dataset_items
    (dataset_id,item_id,source_kind,source_ref,expected_disposition,note,sort_order,added_at,defect_annotations_json)
VALUES
    ($datasetId,$itemId,'TRACE',$sourceRef,$disposition,$note,$sortOrder,'2026-12-23T00:00:00Z',$annotations);
""", command =>
        {
            command.Parameters.AddWithValue("$datasetId", datasetId);
            command.Parameters.AddWithValue("$itemId", itemId);
            command.Parameters.AddWithValue("$sourceRef", $"trace-{itemId}");
            command.Parameters.AddWithValue("$disposition", disposition);
            command.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            command.Parameters.AddWithValue("$sortOrder", sortOrder);
            command.Parameters.AddWithValue("$annotations", annotations);
        });
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand>? configure = null)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        configure?.Invoke(command);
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
}
