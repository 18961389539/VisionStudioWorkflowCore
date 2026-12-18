using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VisionStudio.Abstractions;
using VisionStudio.Api.Hosting;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Tests;

/// <summary>
/// value.counter 写前日志（WAL）的宿主实现与启动重放：
/// 追加刷盘、残行容忍与修复、快照后压缩、重启恢复、损坏快照兜底及保留期回收联动。
/// </summary>
public sealed class RunCounterWalTests
{
    [Fact]
    public void AppendPersistsSequenceAndReloadsAcrossInstances()
    {
        var root = NewRoot();
        try
        {
            var path = Path.Combine(root, "runtime", "counters.wal");
            var now = DateTimeOffset.UtcNow;
            long firstSequence;
            long secondSequence;
            using (var first = new RunCounterWal(path))
            {
                var firstResult = first.Append(new RunCounterWalRecord("wf-1", "yield", 1, 1, 1, 0, now));
                var secondResult = first.Append(new RunCounterWalRecord("wf-1", "yield", 2, 2, 1, 1, now));
                Assert.True(firstResult.Persisted);
                Assert.True(secondResult.Persisted);
                firstSequence = firstResult.Sequence;
                secondSequence = secondResult.Sequence;
            }
            Assert.Equal((1L, 2L), (firstSequence, secondSequence));

            using var reloaded = new RunCounterWal(path);
            var load = reloaded.LoadEntries();
            Assert.False(load.TornTail);
            Assert.Equal(new[] { 1L, 2L }, load.Entries.Select(entry => entry.Sequence).ToArray());
            Assert.Equal(2L, load.Entries[1].Record.Count);

            // 快照的 LastWalSequence 播种后，下一个序号必须严格大于它。
            reloaded.EnsureSequenceAtLeast(10);
            Assert.Equal(11L, reloaded.Append(new RunCounterWalRecord("wf-1", "yield", 3, 3, 2, 1, now)).Sequence);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void TornTailIsIgnoredAndRepairedBeforeNextAppend()
    {
        var root = NewRoot();
        try
        {
            var path = Path.Combine(root, "runtime", "counters.wal");
            var now = DateTimeOffset.UtcNow;
            using (var first = new RunCounterWal(path))
            {
                first.Append(new RunCounterWalRecord("wf-1", "yield", 1, 1, 1, 0, now));
                first.Append(new RunCounterWalRecord("wf-1", "yield", 2, 2, 1, 1, now));
            }
            // 模拟断电写了一半的尾部行。
            File.AppendAllText(path, "{\"sequence\":3,\"record\":{\"scope\":\"wf-1\",\"coun");

            using var second = new RunCounterWal(path);
            var torn = second.LoadEntries();
            Assert.True(torn.TornTail);
            Assert.Equal(2, torn.Entries.Count);

            var repaired = second.Append(new RunCounterWalRecord("wf-1", "yield", 3, 3, 2, 1, now));
            Assert.True(repaired.Persisted);
            Assert.Equal(3L, repaired.Sequence);

            using var third = new RunCounterWal(path);
            var afterRepair = third.LoadEntries();
            Assert.False(afterRepair.TornTail);
            Assert.Equal(new[] { 1L, 2L, 3L }, afterRepair.Entries.Select(entry => entry.Sequence).ToArray());
            Assert.Equal(3L, afterRepair.Entries[2].Record.Count);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void CompactDropsCoveredEntriesAndKeepsNewerOnes()
    {
        var root = NewRoot();
        try
        {
            var path = Path.Combine(root, "runtime", "counters.wal");
            var now = DateTimeOffset.UtcNow;
            using var wal = new RunCounterWal(path);
            wal.Append(new RunCounterWalRecord("wf-a", "yield", 1, 1, 1, 0, now)); // seq 1
            wal.Append(new RunCounterWalRecord("wf-a", "yield", 2, 2, 2, 0, now)); // seq 2
            wal.Append(new RunCounterWalRecord("wf-b", "total", 5, 5, 5, 0, now)); // seq 3

            // 快照包含 wf-a 到 seq1；wf-b 在快照采集之后才创建（基线里没有它）必须保留。
            Assert.Null(wal.Compact([new RunCounterSnapshot("wf-a", "yield", 1, 1, 1, 0, now, 1)]));
            using var reader = new RunCounterWal(path);
            var kept = reader.LoadEntries().Entries;
            Assert.Equal(new[] { 2L, 3L }, kept.Select(entry => entry.Sequence).ToArray());

            // 覆盖全部记录后文件被清空，但已分配的最大序号不回退。
            Assert.Null(wal.Compact(
            [
                new RunCounterSnapshot("wf-a", "yield", 2, 2, 2, 0, now, 2),
                new RunCounterSnapshot("wf-b", "total", 5, 5, 5, 0, now, 3)
            ]));
            Assert.Empty(wal.LoadEntries().Entries);
            Assert.False(File.Exists(path));
            Assert.Equal(4L, wal.Append(new RunCounterWalRecord("wf-a", "yield", 3, 3, 3, 0, now)).Sequence);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void PersistenceLoadReplaysWalOverSnapshotCompactsAndContinuesSequenceAcrossRestart()
    {
        var root = NewRoot();
        try
        {
            var snapshotPath = Path.Combine(root, "runtime", "counters.json");
            var walPath = Path.Combine(root, "runtime", "counters.wal");
            var now = DateTimeOffset.UtcNow;
            Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);
            RunCounterSnapshotFile.Save(snapshotPath, [new RunCounterSnapshot("wf-1", "yield", 5, 5, 5, 0, now, 1)]);
            using var wal = new RunCounterWal(walPath);
            wal.EnsureSequenceAtLeast(1);
            Assert.True(wal.Append(new RunCounterWalRecord("wf-1", "yield", 7, 7, 6, 1, now)).Persisted); // seq 2

            var store = new InMemoryRunCounterStore();
            var persistence = NewPersistence(store, snapshotPath, wal);
            persistence.Load();

            Assert.Equal(7L, store.GetOrAdd("wf-1", "yield").Count);
            Assert.Equal(2L, store.GetOrAdd("wf-1", "yield").LastWalSequence);
            var onDisk = Assert.Single(RunCounterSnapshotFile.Load(snapshotPath));
            Assert.Equal((7L, 2L), (onDisk.Count, onDisk.LastWalSequence));
            Assert.Empty(wal.LoadEntries().Entries); // 已被快照覆盖的 WAL 记录压缩掉

            // 压缩清空后新追加序号继续递增（不会从 1 重新开始而被重放逻辑误判为旧记录）。
            var third = wal.Append(new RunCounterWalRecord("wf-1", "yield", 8, 8, 7, 1, now));
            Assert.True(third.Persisted);
            Assert.Equal(3L, third.Sequence);

            // 模拟再次重启：快照 7 + WAL seq3 count8 -> 恢复到 8。
            var restartedStore = new InMemoryRunCounterStore();
            using var restartedWal = new RunCounterWal(walPath);
            var restarted = NewPersistence(restartedStore, snapshotPath, restartedWal);
            restarted.Load();
            Assert.Equal(8L, restartedStore.GetOrAdd("wf-1", "yield").Count);
            Assert.Equal(3L, restartedStore.GetOrAdd("wf-1", "yield").LastWalSequence);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void PersistenceLoadReplaysWalEvenWhenSnapshotIsCorrupt()
    {
        var root = NewRoot();
        try
        {
            var snapshotPath = Path.Combine(root, "runtime", "counters.json");
            var walPath = Path.Combine(root, "runtime", "counters.wal");
            Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);
            File.WriteAllText(snapshotPath, "{ not json");
            using var wal = new RunCounterWal(walPath);
            wal.Append(new RunCounterWalRecord("wf-1", "yield", 9, 9, 9, 0, DateTimeOffset.UtcNow));

            var store = new InMemoryRunCounterStore();
            NewPersistence(store, snapshotPath, wal).Load();

            Assert.Equal(9L, store.GetOrAdd("wf-1", "yield").Count);
            var recovered = Assert.Single(RunCounterSnapshotFile.Load(snapshotPath));
            Assert.Equal(9L, recovered.Count);
            Assert.Equal(1L, recovered.LastWalSequence);
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void PersistenceLoadDoesNotResurrectWalEntriesForExpiredCounters()
    {
        var root = NewRoot();
        try
        {
            var snapshotPath = Path.Combine(root, "runtime", "counters.json");
            var walPath = Path.Combine(root, "runtime", "counters.wal");
            var old = DateTimeOffset.UtcNow.AddDays(-60);
            var now = DateTimeOffset.UtcNow;
            Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);
            RunCounterSnapshotFile.Save(snapshotPath,
            [
                new RunCounterSnapshot("wf-old", "yield", 50, 50, 50, 0, old, 0),
                new RunCounterSnapshot("wf-fresh", "yield", 1, 1, 1, 0, now, 0)
            ]);
            using var wal = new RunCounterWal(walPath);
            wal.Append(new RunCounterWalRecord("wf-old", "yield", 51, 51, 51, 0, old)); // seq 1 -> 重放后被保留期回收
            wal.Append(new RunCounterWalRecord("wf-fresh", "yield", 2, 2, 2, 0, now)); // seq 2

            var store = new InMemoryRunCounterStore();
            var options = new RunCounterPersistenceOptions(TimeSpan.FromSeconds(5), TimeSpan.FromDays(30));
            NewPersistence(store, snapshotPath, wal, options).Load();

            var snapshot = Assert.Single(store.Snapshot());
            Assert.Equal(("wf-fresh", 2L), (snapshot.Scope, snapshot.Count));
            Assert.Empty(wal.LoadEntries().Entries);

            var restarted = new InMemoryRunCounterStore();
            using var restartedWal = new RunCounterWal(walPath);
            NewPersistence(restarted, snapshotPath, restartedWal, options).Load();
            Assert.Equal(("wf-fresh", 2L), (Assert.Single(restarted.Snapshot()).Scope, restarted.GetOrAdd("wf-fresh", "yield").Count));
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public async Task ValueCounterWalWithFlushOnRunEndEndToEndSurvivesRestart()
    {
        var root = NewRoot();
        try
        {
            var snapshotPath = Path.Combine(root, "runtime", "counters.json");
            var walPath = Path.Combine(root, "runtime", "counters.wal");
            var store = new InMemoryRunCounterStore();
            using var wal = new RunCounterWal(walPath);
            var persistence = NewPersistence(store, snapshotPath, wal);
            var flusher = new RunCounterSnapshotFlusher(persistence, store);
            var node = new ValueCounterNode(store, snapshotFlusher: flusher, wal: wal);

            var result = await RunWalCounter(node);
            Assert.Equal(1L, result.Outputs["count"].Require<long>("count"));
            Assert.True(result.Outputs["walPersisted"].Require<bool>("walPersisted"));
            Assert.True(result.Outputs["snapshotPersisted"].Require<bool>("snapshotPersisted"));
            Assert.Equal(1L, result.Outputs["lastSnapshotCount"].Require<long>("lastSnapshotCount"));
            Assert.Empty(wal.LoadEntries().Entries);

            var restartedStore = new InMemoryRunCounterStore();
            using var restartedWal = new RunCounterWal(walPath);
            var restartedPersistence = NewPersistence(restartedStore, snapshotPath, restartedWal);
            restartedPersistence.Load();
            Assert.Equal(1L, restartedStore.GetOrAdd("plan-1", "yield").Count);
            var restartedNode = new ValueCounterNode(restartedStore,
                snapshotFlusher: new RunCounterSnapshotFlusher(restartedPersistence, restartedStore), wal: restartedWal);
            var second = await RunWalCounter(restartedNode);
            Assert.Equal(2L, second.Outputs["count"].Require<long>("count"));
            Assert.Equal(2L, second.Outputs["walSequence"].Require<long>("walSequence"));
        }
        finally
        {
            Delete(root);
        }
    }

    private static Task<NodeExecutorResult> RunWalCounter(ValueCounterNode node)
    {
        var context = new NodeExecutionContext(
            new Dictionary<string, VisionValue> { ["pass"] = VisionValue.Boolean(true) },
            workflowScope: "plan-1", runId: "run-1") { WorkflowId = "wf-1" };
        var definition = new NodeDefinition("counter", "value.counter", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"counterId":"yield","durability":"wal","flushOnRunEnd":true}"""));
        return node.ExecuteAsync(context, definition, CancellationToken.None).AsTask();
    }

    private static RunCounterPersistence NewPersistence(
        InMemoryRunCounterStore store, string snapshotPath, RunCounterWal wal, RunCounterPersistenceOptions? options = null)
        => new(store, snapshotPath, NullLogger<RunCounterPersistence>.Instance, alarms: null, options: options, wal: wal);

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "vs-counter-wal-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Delete(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
