using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// value.counter durability=wal 契约：写前日志在内存更新前追加绝对计数状态；
/// WAL 写入失败显式降级但不阻断计数；调试运行只预览；快照携带 LastWalSequence 供重放去重。
/// </summary>
public sealed class ValueCounterWalTests
{
    [Fact]
    public async Task WalModeAppendsAbsoluteStateBeforeUpdatingMemory()
    {
        var store = new InMemoryRunCounterStore();
        var wal = new CapturingWal();
        var node = new ValueCounterNode(store, wal: wal);

        var first = await Run(node, pass: true);
        Assert.Equal(1L, first.Outputs["count"].Require<long>("count"));
        Assert.True(first.Outputs["walPersisted"].Require<bool>("walPersisted"));
        Assert.Equal(1L, first.Outputs["walSequence"].Require<long>("walSequence"));
        Assert.Equal(string.Empty, first.Outputs["walError"].Require<string>("walError"));
        var entry = Assert.Single(wal.Records);
        Assert.Equal(("plan-1", "yield", 1L, 1L, 1L, 0L),
            (entry.Scope, entry.CounterId, entry.Count, entry.Total, entry.Pass, entry.Fail));

        var second = await Run(node, pass: false);
        Assert.Equal(2L, second.Outputs["count"].Require<long>("count"));
        Assert.Equal(2L, second.Outputs["total"].Require<long>("total"));
        Assert.Equal(1L, second.Outputs["failCount"].Require<long>("failCount"));
        Assert.Equal(2L, wal.LastSequence);
        Assert.Equal(2L, second.Outputs["walSequence"].Require<long>("walSequence"));

        // 快照带上 LastWalSequence，重启后才能跳过日志中已被快照覆盖的旧记录。
        var snapshot = Assert.Single(store.Snapshot());
        Assert.Equal(2L, snapshot.LastWalSequence);
        Assert.Equal(2L, snapshot.Count);

        var restored = new InMemoryRunCounterStore();
        restored.Restore([snapshot]);
        Assert.Equal(2L, restored.GetOrAdd("plan-1", "yield").LastWalSequence);
    }

    [Fact]
    public async Task WalFailureReportsDegradedStateWithoutBlockingCount()
    {
        var store = new InMemoryRunCounterStore();
        var wal = new CapturingWal { FailWith = "disk-full" };
        var node = new ValueCounterNode(store, wal: wal);

        var first = await Run(node, pass: true);
        Assert.Equal(1L, first.Outputs["count"].Require<long>("count"));
        Assert.False(first.Outputs["walPersisted"].Require<bool>("walPersisted"));
        Assert.Equal("disk-full", first.Outputs["walError"].Require<string>("walError"));
        Assert.Equal(0L, first.Outputs["walSequence"].Require<long>("walSequence"));
        Assert.Contains("disk-full", first.Outputs["diagnostics"].Require<string>("diagnostics"));
        // 计数仍在内存累加，但状态不声称已写 WAL。
        Assert.Equal(1L, store.GetOrAdd("plan-1", "yield").Count);
        Assert.Equal(0L, store.GetOrAdd("plan-1", "yield").LastWalSequence);

        wal.FailWith = null;
        var second = await Run(node, pass: true);
        Assert.Equal(2L, second.Outputs["count"].Require<long>("count"));
        Assert.True(second.Outputs["walPersisted"].Require<bool>("walPersisted"));
        Assert.Equal(1L, second.Outputs["walSequence"].Require<long>("walSequence"));
    }

    [Fact]
    public async Task WalDebugRunPreviewsWithoutAppendingOrChangingMemory()
    {
        var store = new InMemoryRunCounterStore();
        var wal = new CapturingWal();
        var node = new ValueCounterNode(store, wal: wal);

        var preview = await Run(node, pass: true, debug: true);
        Assert.Equal(1L, preview.Outputs["count"].Require<long>("count"));
        Assert.False(preview.Outputs["walPersisted"].Require<bool>("walPersisted"));
        Assert.Equal("debug-preview", preview.Outputs["walError"].Require<string>("walError"));
        Assert.Contains("\"preview\":true", preview.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Empty(wal.Records);
        Assert.Equal(0L, store.GetOrAdd("plan-1", "yield").Count);

        var real = await Run(node, pass: true);
        Assert.Equal(1L, real.Outputs["count"].Require<long>("count"));
        Assert.Single(wal.Records);
    }

    [Fact]
    public async Task WalModeRequiresHostWriterAndScopeIdentity()
    {
        var node = new ValueCounterNode(new InMemoryRunCounterStore());
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(node, pass: true));
        Assert.Contains("IRunCounterWal", missing.Message);

        var scoped = new ValueCounterNode(new InMemoryRunCounterStore(), wal: new CapturingWal());
        var noScope = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scoped.ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue> { ["pass"] = VisionValue.Boolean(true) }),
                Definition(), CancellationToken.None).AsTask());
        Assert.Contains("scopeIdentityRequired", noScope.Message);
    }

    private static Task<NodeExecutorResult> Run(ValueCounterNode node, bool pass, bool debug = false)
    {
        var context = new NodeExecutionContext(
            new Dictionary<string, VisionValue> { ["pass"] = VisionValue.Boolean(pass) },
            workflowScope: "plan-1", runId: "run-1")
        {
            WorkflowId = "wf-1",
            IsDebugRun = debug
        };
        return node.ExecuteAsync(context, Definition(), CancellationToken.None).AsTask();
    }

    private static NodeDefinition Definition() => new("counter", "value.counter", null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"counterId":"yield","durability":"wal"}"""));

    private sealed class CapturingWal : IRunCounterWal
    {
        private long _sequence;
        public List<RunCounterWalRecord> Records { get; } = [];
        public string? FailWith { get; set; }
        public long LastSequence => _sequence;

        public RunCounterWalAppendResult Append(RunCounterWalRecord record)
        {
            if (FailWith is not null) return new RunCounterWalAppendResult(false, _sequence, FailWith);
            _sequence++;
            Records.Add(record);
            return new RunCounterWalAppendResult(true, _sequence, null);
        }
    }
}
