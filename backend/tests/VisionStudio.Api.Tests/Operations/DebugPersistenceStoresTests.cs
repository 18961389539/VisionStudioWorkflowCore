using System.Text.Json;
using VisionStudio.Api.Workflow;

namespace VisionStudio.Api.Tests.Operations;

public sealed class DebugPersistenceStoresTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"vs-debug-stores-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void ParameterHistoryStore_PersistsAllAuditFieldsAcrossInstances()
    {
        var dir = Path.Combine(_tempDir, "history");
        var store1 = new ParameterHistoryStore(dir);

        var entry = store1.Append("wf-1", new AppendParameterHistoryRequest(
            NodeId: "n-thresh",
            ParameterKey: "threshold",
            BeforeValue: JsonSerializer.SerializeToElement(100),
            AfterValue: JsonSerializer.SerializeToElement(128),
            Operator: "alice",
            Reason: "Improve edge contrast",
            WorkflowVersion: "v3",
            Published: true),
            fallbackOperator: "engineer");

        Assert.Equal("alice", entry.Operator);
        Assert.Equal("Improve edge contrast", entry.Reason);
        Assert.Equal("v3", entry.WorkflowVersion);
        Assert.True(entry.Published);

        var store2 = new ParameterHistoryStore(dir);
        var loaded = store2.List("wf-1");
        var persisted = Assert.Single(loaded);
        Assert.Equal("n-thresh", persisted.NodeId);
        Assert.Equal("threshold", persisted.ParameterKey);
        Assert.Equal(100, persisted.BeforeValue!.Value.GetInt32());
        Assert.Equal(128, persisted.AfterValue!.Value.GetInt32());
        Assert.Equal("alice", persisted.Operator);
        Assert.Equal("Improve edge contrast", persisted.Reason);
        Assert.Equal("v3", persisted.WorkflowVersion);
        Assert.True(persisted.Published);
    }

    [Fact]
    public void ResultLockStore_PersistsLockedRunAcrossInstances()
    {
        var dir = Path.Combine(_tempDir, "locks");
        var store1 = new ResultLockStore(dir);
        var snapshot = JsonSerializer.SerializeToElement(new { runId = "run-42", success = true });

        var locked = store1.Set("wf-1", new SetResultLockRequest("run-42", "n-blob", "bob", snapshot), "engineer");
        Assert.Equal("run-42", locked.RunId);
        Assert.Equal("n-blob", locked.NodeId);
        Assert.Equal("bob", locked.LockedBy);

        var store2 = new ResultLockStore(dir);
        var loaded = store2.Get("wf-1");
        Assert.NotNull(loaded);
        Assert.Equal("run-42", loaded!.RunId);
        Assert.Equal("n-blob", loaded.NodeId);
        Assert.Equal("bob", loaded.LockedBy);
        Assert.Equal("run-42", loaded.ResultSnapshot!.Value.GetProperty("runId").GetString());

        Assert.True(store2.Clear("wf-1"));
        Assert.Null(store2.Get("wf-1"));
    }
}
