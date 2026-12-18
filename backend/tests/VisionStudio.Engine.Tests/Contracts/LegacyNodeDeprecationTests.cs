using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;

namespace VisionStudio.Engine.Tests;

public sealed class LegacyNodeDeprecationTests
{
    [Fact]
    public void Normalize_CountsCompileHits_AndApplyDoesNot()
    {
        var compiledId = "legacy-compile-" + Guid.NewGuid().ToString("N");
        var appliedId = "legacy-apply-" + Guid.NewGuid().ToString("N");

        var compileBefore = Count("image.blur.gaussian", item => item.CompileCount);
        var normalized = NodeTypeMigration.Normalize(Workflow(compiledId, "image.blur.gaussian", """{"kernelSize":5}"""));
        var node = Assert.Single(normalized.Nodes);
        Assert.Equal("image.filter", node.Type);
        Assert.Equal("gaussian", node.Parameters!["method"].GetString());
        Assert.True(Count("image.blur.gaussian", item => item.CompileCount) >= compileBefore + 1);
        Assert.Equal("image.filter", Canonical("image.blur.gaussian"));

        var applied = LegacyNodeBatchMigrator.Apply(Workflow(appliedId, "region.fromThreshold", """{"minGray":10}"""));
        Assert.Equal("region.fromRange", Assert.Single(applied.Nodes).Type);
        Assert.DoesNotContain(LegacyNodeDeprecation.Snapshot().SelectMany(item => item.RecentDocuments), id => id == appliedId);
    }

    [Fact]
    public void Observe_CountsLoadHitsSeparatelyFromCompile()
    {
        var id = "legacy-load-" + Guid.NewGuid().ToString("N");
        var before = Count("image.grayscale", item => item.LoadCount);
        LegacyNodeDeprecation.Observe(Workflow(id, "image.grayscale", """{"mode":"average"}"""), LegacyNodeStage.Load);
        Assert.True(Count("image.grayscale", item => item.LoadCount) >= before + 1);
        Assert.Equal("image.channel", Canonical("image.grayscale"));
    }

    [Fact]
    public void MigrateDirectory_RewritesLegacyFilesAndLeavesOtherJsonAlone()
    {
        var directory = Path.Combine(Path.GetTempPath(), "visionstudio-legacy-migrate", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var legacyPath = Path.Combine(directory, "old.json");
            var cleanPath = Path.Combine(directory, "clean.json");
            var notePath = Path.Combine(directory, "note.json");
            File.WriteAllText(legacyPath, """
                {"id":"old","name":"Old","nodes":[{"id":"blur","type":"image.blur.median","parameters":{"kernelSize":3}}],"edges":[]}
                """);
            var clean = """{"id":"clean","name":"Clean","nodes":[{"id":"n","type":"image.filter","parameters":{"method":"median"}}],"edges":[]}""";
            File.WriteAllText(cleanPath, clean);
            File.WriteAllText(notePath, """{"not":"a workflow"}""");

            var preview = LegacyNodeBatchMigrator.MigrateDirectory(directory, write: false);
            Assert.Equal(2, preview.DocumentsScanned);
            Assert.Equal(0, preview.DocumentsChanged);
            Assert.Contains(preview.References, reference => reference.LegacyType == "image.blur.median" && reference.CanonicalType == "image.filter");
            Assert.Contains("median", File.ReadAllText(legacyPath));

            var written = LegacyNodeBatchMigrator.MigrateDirectory(directory, write: true);
            Assert.Equal(1, written.DocumentsChanged);
            Assert.Equal(1, written.NodesRewritten);
            Assert.Equal(clean, File.ReadAllText(cleanPath));

            var migrated = JsonSerializer.Deserialize<WorkflowDefinition>(File.ReadAllText(legacyPath), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var node = Assert.Single(migrated!.Nodes);
            Assert.Equal("image.filter", node.Type);
            Assert.Equal("median", node.Parameters!["method"].GetString());
            Assert.Equal(3, node.Parameters["kernelSize"].GetInt32());

            var second = LegacyNodeBatchMigrator.MigrateDirectory(directory, write: true);
            Assert.Empty(second.References);
            Assert.Equal(0, second.DocumentsChanged);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static long Count(string type, Func<LegacyNodeUsage, long> select)
    {
        var usage = LegacyNodeDeprecation.Snapshot().FirstOrDefault(item => item.LegacyType.Equals(type, StringComparison.OrdinalIgnoreCase));
        return usage is null ? 0 : select(usage);
    }

    private static string? Canonical(string type) =>
        LegacyNodeDeprecation.Snapshot().FirstOrDefault(item => item.LegacyType.Equals(type, StringComparison.OrdinalIgnoreCase))?.CanonicalType;

    private static WorkflowDefinition Workflow(string id, string type, string parameters) =>
        new(id, id,
            [new NodeDefinition("n", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parameters))],
            []);
}
