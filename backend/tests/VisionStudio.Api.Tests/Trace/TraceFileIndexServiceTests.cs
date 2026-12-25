using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Tests;

public sealed class TraceFileIndexServiceTests
{
    [Fact]
    public async Task UpsertQueryArchiveDelete_AndRebuildIndex_WorkThroughDatabaseIndex()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.InitializeAsync();
        var dbFactory = new TestVisionStudioDbFactory(db);
        var indexService = new TraceFileIndexService(dbFactory);

        // 1. Direct upsert and database-first queries
        await indexService.UpsertAsync("run-1", "2026/12/25/run-1-preview.png", "image/preview", 2048, "sha-prev-1", "Hot");
        var byRun = await indexService.QueryByRunIdAsync("run-1");
        var entry = Assert.Single(byRun);
        Assert.Equal("2026/12/25/run-1-preview.png", entry.RelativePath);
        Assert.Equal("Hot", entry.RetentionTier);
        Assert.Equal("sha-prev-1", entry.ContentHash);

        // 2. Archive and delete state transitions
        var archivedAt = DateTimeOffset.UtcNow;
        await indexService.MarkArchivedAsync("run-1", archivedAt);
        var archived = await indexService.QueryByTierAsync("Archive");
        Assert.Single(archived);
        Assert.NotNull(archived[0].ArchivedAt);

        await indexService.MarkDeletedAsync("run-1", DateTimeOffset.UtcNow);
        Assert.Empty(await indexService.QueryByRunIdAsync("run-1"));

        // 3. One-time index rebuild from legacy run_traces rows
        await using (var ctx = await dbFactory.CreateDbContextAsync())
        {
            ctx.RunTraces.Add(new RunTraceEntity
            {
                RunId = "run-legacy",
                StartedAt = DateTimeOffset.UtcNow,
                Source = "ProductionRuntime",
                WorkflowId = "wf-1",
                WorkflowName = "WF",
                ExecutionStatus = "Completed",
                Disposition = "OK",
                HasPreview = true,
                PreviewRelativePath = "2026/12/20/run-legacy.png",
                PreviewBytes = 4096,
                PreviewSha256 = "sha-legacy",
                StorageTier = "Warm"
            });
            await ctx.SaveChangesAsync();
        }

        var rebuild = await indexService.RebuildIndexAsync();
        Assert.True(rebuild.IndexedRuns >= 1);
        Assert.True(rebuild.UpsertedFiles >= 1);
        var rebuilt = await indexService.QueryByRunIdAsync("run-legacy");
        var legacyEntry = Assert.Single(rebuilt);
        Assert.Equal("Warm", legacyEntry.RetentionTier);
        Assert.Equal("2026/12/20/run-legacy.png", legacyEntry.RelativePath);
    }
}
