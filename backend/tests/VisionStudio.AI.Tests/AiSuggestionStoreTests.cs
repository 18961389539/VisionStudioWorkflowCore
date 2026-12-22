using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;

namespace VisionStudio.AI.Tests;

public sealed class AiSuggestionStoreTests
{
    [Fact]
    public async Task RecordApplyUndo_KeepsImmutableHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-ai-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AiSuggestionStore(Path.Combine(root, "suggestions.json"), maxRecords: 50);
            var record = new AiSuggestionRecord(
                "ai-test-1", "Diagnostic", "title", "summary", "node-1", null, "local-rules", true,
                DateTimeOffset.UtcNow, "Proposed", "{}", "{}", "[]", "tester");

            await store.RecordAsync(record);
            Assert.Equal(1, await store.CountAsync());
            var applied = await store.ApplyAsync("ai-test-1", "engineer");
            Assert.Equal("Applied", applied.Status);
            Assert.Equal("engineer", applied.AppliedBy);
            var undone = await store.UndoAsync("ai-test-1", "engineer");
            Assert.Equal("Undone", undone.Status);
            Assert.NotNull(undone.UndoneAt);
            Assert.NotNull(undone.History);
            Assert.Equal(new[] { "Proposed", "Applied", "Undone" }, undone.History!.Select(item => item.Action));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidTransition_IsRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-ai-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AiSuggestionStore(Path.Combine(root, "suggestions.json"));
            await store.RecordAsync(new AiSuggestionRecord(
                "ai-test-2", "Diagnostic", "title", "summary", "node-1", null, "local-rules", true,
                DateTimeOffset.UtcNow, "Proposed", "{}", "{}", "[]", "tester"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => store.UndoAsync("ai-test-2", "engineer"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}