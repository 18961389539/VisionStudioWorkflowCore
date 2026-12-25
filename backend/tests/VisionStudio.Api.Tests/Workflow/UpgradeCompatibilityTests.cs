using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionStudio.Api.Tests;

public sealed class UpgradeCompatibilityTests
{
    [Fact]
    public async Task CatalogContracts_ExposesMeasureCaliperContractMetadata()
    {
        using var factory = new StorageVisionStudioApiFactory();
        using var client = factory.CreateClient();

        var all = await client.GetFromJsonAsync<JsonElement>("/api/catalog/contracts");
        Assert.Equal(JsonValueKind.Array, all.ValueKind);
        Assert.True(all.GetArrayLength() >= 250);

        var caliper = await client.GetFromJsonAsync<JsonElement>("/api/catalog/contracts/measure.caliper");
        Assert.Equal("measure.caliper", caliper.GetProperty("nodeType").GetString());
        Assert.Equal(4, caliper.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(1, caliper.GetProperty("inputPortVersion").GetInt32());
        Assert.Equal(2, caliper.GetProperty("outputPortVersion").GetInt32());
        Assert.Equal("0.63.0", caliper.GetProperty("minRuntimeVersion").GetString());
        Assert.Equal("opencv", caliper.GetProperty("algorithmBackend").GetString());
        Assert.Equal("measure.caliper.v3-to-v4", caliper.GetProperty("parameterMigration").GetString());
        Assert.True(caliper.GetProperty("platformVariance").GetProperty("hasVariance").GetBoolean());
    }

    [Fact]
    public async Task Preflight_GeneratesFiveReports_RollbackPoint_AndProtectsFieldData()
    {
        using var factory = new StorageVisionStudioApiFactory();
        using var client = factory.CreateClient();

        var saveLegacy = await client.PutAsJsonAsync("/api/workflows/wf-legacy-upgrade?expectedRevision=", new
        {
            id = "wf-legacy-upgrade",
            name = "Legacy Upgrade Probe",
            nodes = new object[]
            {
                new { id = "blur", type = "image.blur.gaussian", parameters = new { kernelSize = 5 } },
                new { id = "caliper", type = "measure.caliper", parameters = new { edgeThreshold = 15 } }
            },
            edges = Array.Empty<object>()
        });
        Assert.Equal(HttpStatusCode.NoContent, saveLegacy.StatusCode);

        var saveBlocked = await client.PutAsJsonAsync("/api/workflows/wf-blocked-upgrade?expectedRevision=", new
        {
            id = "wf-blocked-upgrade",
            name = "Blocked Upgrade Probe",
            nodes = new object[]
            {
                new { id = "bad", type = "unknown.custom.plugin", parameters = new { } }
            },
            edges = Array.Empty<object>()
        });
        Assert.Equal(HttpStatusCode.NoContent, saveBlocked.StatusCode);

        var preflightResponse = await client.PostAsJsonAsync("/api/upgrade/preflight", new
        {
            createRollbackPoint = true,
            includeArtifactsInRollback = false,
            persistBundle = true
        });
        Assert.Equal(HttpStatusCode.OK, preflightResponse.StatusCode);
        var bundle = await preflightResponse.Content.ReadFromJsonAsync<JsonElement>();
        var bundleId = bundle.GetProperty("bundleId").GetString()!;

        // 1. Recipe compatibility report
        var recipe = bundle.GetProperty("recipeCompatibility");
        Assert.True(recipe.GetProperty("totalDocumentsScanned").GetInt32() >= 2);
        Assert.Equal(1, recipe.GetProperty("needsMigrationCount").GetInt32());
        Assert.Equal(1, recipe.GetProperty("blockedCount").GetInt32());

        // 2. Node migration report with before/after snapshots & blockers
        var migration = bundle.GetProperty("nodeMigration");
        Assert.True(migration.GetProperty("nodesNeedingMigration").GetInt32() >= 2);
        Assert.Contains(migration.GetProperty("blockingReasons").EnumerateArray(),
            b => b.GetProperty("code").GetString() == "UNKNOWN_NODE_TYPE"
                 && b.GetProperty("documentId").GetString() == "wf-blocked-upgrade");

        // 3. Config diff report
        var diff = bundle.GetProperty("configDiff");
        Assert.True(diff.GetProperty("totalDiffEntries").GetInt32() >= 2);
        Assert.True(diff.GetProperty("unitChangeCount").GetInt32() >= 1);

        // 4. Rollback point & 6 protected field data categories
        var rollback = bundle.GetProperty("rollbackPoint");
        Assert.True(rollback.GetProperty("created").GetBoolean());
        var backupId = rollback.GetProperty("backupId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(backupId));
        var protectedCategories = rollback.GetProperty("protectedData").EnumerateArray()
            .Select(x => x.GetProperty("category").GetString()!)
            .ToArray();
        Assert.Equal(
            ["OldRecipes", "HistoricalResults", "CalibrationFiles", "CameraParameters", "TraceabilityData", "CustomPluginConfigs"],
            protectedCategories);

        // 5. Site verification checklist
        var checklist = bundle.GetProperty("verificationChecklist");
        Assert.True(checklist.GetProperty("totalItems").GetInt32() >= 4);
        Assert.True(checklist.GetProperty("mandatoryBlockingItems").GetInt32() >= 2);

        // Persisted reports list and fetch by bundleId
        var reports = await client.GetFromJsonAsync<JsonElement>("/api/upgrade/reports");
        Assert.Contains(reports.EnumerateArray(), r => r.GetProperty("bundleId").GetString() == bundleId);

        var fetched = await client.GetFromJsonAsync<JsonElement>($"/api/upgrade/reports/{bundleId}");
        Assert.Equal(bundleId, fetched.GetProperty("bundleId").GetString());

        // Contract migration rewrites unblocked workflow and leaves blocked workflow intact
        var migrateResponse = await client.PostAsJsonAsync("/api/workflows/migrate-contracts", new
        {
            write = true,
            createRollbackPoint = true,
            includeArtifactsInRollback = false
        });
        Assert.Equal(HttpStatusCode.OK, migrateResponse.StatusCode);
        var migrationExec = await migrateResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(migrationExec.GetProperty("written").GetBoolean());
        Assert.Equal(1, migrationExec.GetProperty("workflowDocumentsMigrated").GetInt32());
        Assert.Equal(1, migrationExec.GetProperty("workflowDocumentsBlocked").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(migrationExec.GetProperty("rollbackBackupId").GetString()));

        var migratedDoc = await client.GetFromJsonAsync<JsonElement>("/api/workflows/wf-legacy-upgrade");
        var nodes = migratedDoc.GetProperty("nodes").EnumerateArray().ToArray();
        var blurNode = nodes.Single(n => n.GetProperty("id").GetString() == "blur");
        Assert.Equal("image.filter", blurNode.GetProperty("type").GetString());
        Assert.Equal(2, blurNode.GetProperty("schemaVersion").GetInt32());
        var caliperNode = nodes.Single(n => n.GetProperty("id").GetString() == "caliper");
        Assert.Equal(4, caliperNode.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("none", caliperNode.GetProperty("parameters").GetProperty("refine").GetString());

        // Blocked workflow remains untouched
        var blockedDoc = await client.GetFromJsonAsync<JsonElement>("/api/workflows/wf-blocked-upgrade");
        Assert.Equal("unknown.custom.plugin", blockedDoc.GetProperty("nodes")[0].GetProperty("type").GetString());
    }
}
