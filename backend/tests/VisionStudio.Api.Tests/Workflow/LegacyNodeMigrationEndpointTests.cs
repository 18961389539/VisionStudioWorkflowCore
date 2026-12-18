using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionStudio.Api.Tests;

public sealed class LegacyNodeMigrationEndpointTests
{
    [Fact]
    public async Task Migrate_RewritesStoredLegacyNodes_AndLeavesTheReportEmpty()
    {
        using var factory = new StorageVisionStudioApiFactory();
        using var client = factory.CreateClient();

        var created = await client.PutAsJsonAsync("/api/workflows/legacy-doc?expectedRevision=", new
        {
            id = "legacy-doc",
            name = "Legacy",
            nodes = new[]
            {
                new { id = "blur", type = "image.blur.gaussian", parameters = new { kernelSize = 5 } }
            },
            edges = Array.Empty<object>()
        });
        Assert.Equal(HttpStatusCode.NoContent, created.StatusCode);

        var before = await client.GetFromJsonAsync<JsonElement>("/api/workflows/legacy-nodes");
        Assert.Contains(before.GetProperty("workflowReferences").EnumerateArray(), reference =>
            reference.GetProperty("legacyType").GetString() == "image.blur.gaussian"
            && reference.GetProperty("canonicalType").GetString() == "image.filter"
            && reference.GetProperty("nodeId").GetString() == "blur");

        var migrated = await client.PostAsJsonAsync("/api/workflows/legacy-nodes/migrate", new { write = true });
        Assert.Equal(HttpStatusCode.OK, migrated.StatusCode);
        var report = await migrated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, report.GetProperty("nodesRewritten").GetInt32());
        Assert.Empty(report.GetProperty("workflowReferences").EnumerateArray());

        var document = await client.GetFromJsonAsync<JsonElement>("/api/workflows/legacy-doc");
        var node = Assert.Single(document.GetProperty("nodes").EnumerateArray());
        Assert.Equal("image.filter", node.GetProperty("type").GetString());
        Assert.Equal("gaussian", node.GetProperty("parameters").GetProperty("method").GetString());
        Assert.Equal(5, node.GetProperty("parameters").GetProperty("kernelSize").GetInt32());
    }
}
