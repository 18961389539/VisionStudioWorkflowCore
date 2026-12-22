using System.Text.Json;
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

    [Fact]
    public async Task TransactionApply_RejectsStatusOnlyUndo_AndTracksUndoStateAndHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-ai-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(root, "suggestions.json");
            var store = new AiSuggestionStore(path, maxRecords: 50);
            await store.RecordAsync(new AiSuggestionRecord(
                "ai-tx-1", "NodeDiagnostic", "title", "summary", null, null, "local-rules", true,
                DateTimeOffset.UtcNow, "Proposed", "{}", "{}", "[]", "tester"));

            var before = JsonSerializer.SerializeToElement(new { threshold = 10, minContrast = 8 });
            var after = JsonSerializer.SerializeToElement(new { threshold = 12, minContrast = 8 });
            var transaction = new AiSuggestionChangeTransaction(
                "wf-1", "node-1", before, after, "version-before", "version-after");
            var applied = await store.ApplyTransactionAsync("ai-tx-1", "engineer", transaction, "applied");
            Assert.Equal("Applied", applied.Status);
            Assert.Equal("wf-1", applied.WorkflowId);
            Assert.Equal("node-1", applied.NodeId);
            Assert.True(applied.HasChangeTransaction);
            Assert.Equal(SuggestionUndoStatuses.Available, applied.UndoStatus);
            Assert.Equal("version-before", applied.BeforeVersion);
            Assert.Equal("version-after", applied.AfterVersion);
            Assert.NotNull(applied.AppliedAt);
            Assert.Equal("engineer", applied.AppliedBy);

            var statusOnly = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.UndoAsync("ai-tx-1", "engineer"));
            Assert.Contains("参数", statusOnly.Message, StringComparison.Ordinal);

            var blocked = await store.RecordUndoBlockedAsync(
                "ai-tx-1", SuggestionUndoStatuses.Conflict, "应用后被人工修改", "engineer", "confirm needed");
            Assert.Equal("Applied", blocked.Status);
            Assert.Equal(SuggestionUndoStatuses.Conflict, blocked.UndoStatus);
            Assert.Contains("人工修改", blocked.UndoMessage!, StringComparison.Ordinal);
            Assert.Contains(blocked.History!, item => item.Action == "UndoBlocked");

            var undone = await store.CompleteUndoAsync(
                "ai-tx-1", "engineer", "undo", "已恢复原始参数并重新编译通过");
            Assert.Equal("Undone", undone.Status);
            Assert.Equal(SuggestionUndoStatuses.Undone, undone.UndoStatus);
            Assert.NotNull(undone.UndoneAt);
            Assert.Equal("engineer", undone.UndoneBy);
            Assert.Equal(new[] { "Proposed", "Applied", "UndoBlocked", "Undone" },
                undone.History!.Select(item => item.Action).ToArray());

            // 重新从磁盘加载，确认事务字段与撤销状态已持久化。
            var reopened = new AiSuggestionStore(path);
            var persisted = await reopened.GetAsync("ai-tx-1");
            Assert.NotNull(persisted);
            Assert.True(persisted!.HasChangeTransaction);
            Assert.Equal(SuggestionUndoStatuses.Undone, persisted.UndoStatus);
            Assert.Equal("version-before", persisted.BeforeVersion);
            Assert.Equal("version-after", persisted.AfterVersion);
            Assert.Equal(10, persisted.BeforeParameters!.Value.GetProperty("threshold").GetInt32());
            Assert.Equal(12, persisted.AfterParameters!.Value.GetProperty("threshold").GetInt32());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyStatusOnlyApply_ClearsPreviousTransactionBeforeLaterUndo()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-ai-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AiSuggestionStore(Path.Combine(root, "suggestions.json"));
            await store.RecordAsync(new AiSuggestionRecord(
                "ai-tx-2", "Diagnostic", "title", "summary", "node-1", "wf-1", "local-rules", true,
                DateTimeOffset.UtcNow, "Proposed", "{}", "{}", "[]", "tester"));
            var before = JsonSerializer.SerializeToElement(new { threshold = 10 });
            var after = JsonSerializer.SerializeToElement(new { threshold = 12 });
            await store.ApplyTransactionAsync(
                "ai-tx-2", "engineer", new AiSuggestionChangeTransaction("wf-1", "node-1", before, after, "v1", "v2"));
            await store.CompleteUndoAsync("ai-tx-2", "engineer", "undo");

            // 再次“标记已应用”只记录处置状态，必须清掉旧事务，不能之后用旧参数再做恢复。
            var reapplied = await store.ApplyAsync("ai-tx-2", "engineer", "manual disposition");
            Assert.Equal("Applied", reapplied.Status);
            Assert.False(reapplied.HasChangeTransaction);
            Assert.Null(reapplied.BeforeParameters);
            Assert.Null(reapplied.AfterParameters);
            Assert.Equal(SuggestionUndoStatuses.None, reapplied.UndoStatus);

            var marked = await store.UndoAsync("ai-tx-2", "engineer", "mark undone");
            Assert.Equal("Undone", marked.Status);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}