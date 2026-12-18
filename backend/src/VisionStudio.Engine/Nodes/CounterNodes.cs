using VisionStudio.Abstractions;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 跨轮计数（value.counter，2026-10-27 · 缺口分析 P1-9 的核心痛点）。
///
/// 现场缺口：`value.statistics` 只统计**本轮**的列表，没有跨轮记忆。于是
/// "连续 3 件 NG 停机""本班次良率 98.2%""第 N 件产品"这三类最常见的判定全部做不出来，
/// 工程师只能在上位机另写一段统计代码。
///
/// 语义（顺序很关键，写在代码里也写在文档里）：
/// 1. `reset` 端口为真 → 先清零（人工复位/换班）；
/// 2. 判定为通过且 `resetOnPass` → 先清零（"连续 NG" 计数器的复位点）；
/// 3. 判定为失败且 `resetOnFail` → 先清零（"连续 OK" 计数器）；
/// 4. `count += step`；接入了 `pass` 时 `total/pass/fail` 同步累加。
///
/// 先复位再计数，是为了让"复位后这一件"算作第 1 件，而不是第 0 件——这一步搞反会让
/// 连续 NG 门限整体偏移一件，是最容易差一件的地方。
///
/// 持久化模式：
/// - snapshot：宿主周期快照，存在未写盘窗口（可配 flushOnRunEnd 每次同步刷快照）；
/// - wal：写前日志——先追加本次计数状态到 WAL 并刷盘，再更新内存，掉电窗口压到单次事件；
/// - durable：逐事件 SQLite 事务，支持相同 eventId 去重与冲突检测（依赖稳定事件 ID）。
/// </summary>
public sealed class ValueCounterNode(IRunCounterStore? store = null, IDurableRunCounterStore? durableStore = null,
    IRunCounterSnapshotFlusher? snapshotFlusher = null, IRunCounterWal? wal = null)
    : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "value.counter";

    /// <summary>
    /// 状态存储必须由宿主注入（2026-10-29 修复）。此前这里有一个 <c>static Default</c> 兜底：
    /// 忘注册时节点照样能跑，但计数器落在进程级静态实例里——不同工作流互相串号、重启后静默清零，
    /// 现场只表现为"良率/连续 NG 数对不上"，没有任何报错可查。现在改为显式失败：
    /// 没有存储就说明宿主装配不完整，宁可停机也不产生"看起来对"的假数据。
    /// </summary>
    private IRunCounterStore Store => store ?? throw new InvalidOperationException(
        "value.counter requires an IRunCounterStore: register it in DI " +
        "(services.AddSingleton<IRunCounterStore, InMemoryRunCounterStore>()) or construct the node with a store. " +
        "Running without one would reset counters on every restart and share them across workflows.");

    public void ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => _ = ReadDurability(node);

    private static string ReadDurability(NodeDefinition node)
    {
        var durability = node.GetString("durability", "snapshot").Trim().ToLowerInvariant();
        if (durability is not ("snapshot" or "durable" or "wal"))
            throw new InvalidOperationException("value.counter durability must be snapshot, durable or wal.");
        if (durability == "durable" && !node.GetString("scope", "workflow").Trim().Equals("workflow", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("value.counter durable mode requires workflow scope.");
        return durability;
    }

    public async ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var durability = ReadDurability(node);

        var counterId = node.GetString("counterId", "counter").Trim();
        if (counterId.Length is < 1 or > 64)
            throw new InvalidOperationException("value.counter counterId must be 1..64 characters.");
        var scopeMode = node.GetString("scope", "workflow").Trim().ToLowerInvariant();
        if (scopeMode is not ("workflow" or "run"))
            throw new InvalidOperationException("value.counter scope must be workflow or run.");
        var step = node.GetDouble("step", 1);
        if (!double.IsFinite(step) || Math.Abs(step) > 1_000_000)
            throw new InvalidOperationException("value.counter step must be finite within +/-1000000.");
        var resetOnPass = node.GetBool("resetOnPass", false);
        var resetOnFail = node.GetBool("resetOnFail", false);
        // Missing resetScope identifies a legacy P0 definition: reset all statistics before counting.
        // New definitions carry the P1 streak-only catalog default and may set resetScope=all explicitly.
        var resetScope = node.Parameters?.ContainsKey("resetScope") == true
            ? node.GetString("resetScope", "streak").Trim().ToLowerInvariant()
            : "all";
        if (resetScope is not ("streak" or "all"))
            throw new InvalidOperationException("value.counter resetScope must be streak or all.");
        var flushOnRunEnd = node.GetBool("flushOnRunEnd", false);

        var hasPass = context.TryGetValue("pass", out var passInput);
        var pass = hasPass && passInput.Require<bool>("pass");
        var manualReset = context.TryGetValue("reset", out var resetInput) && resetInput.Require<bool>("reset");

        var reset = manualReset || (pass && resetOnPass) || (!pass && hasPass && resetOnFail);
        var resetReason = manualReset ? "manual" : pass && resetOnPass ? "pass" : !pass && hasPass && resetOnFail ? "fail" : "none";
        var increment = (long)Math.Round(step, MidpointRounding.AwayFromZero);
        bool? passResult = hasPass ? pass : null;
        RunCounterReading reading;
        RunCounterReading? before = null;
        var reused = false;
        long lastSnapshotCount = 0;
        var walPersisted = true;
        var walSequence = 0L;
        string? walError = null;
        if (durability == "durable")
        {
            var eventId = context.Require<string>("eventId").Trim();
            if (eventId.Length is < 1 or > 256)
                throw new InvalidOperationException("value.counter eventId must be 1..256 characters in durable mode.");
            if (string.IsNullOrWhiteSpace(context.WorkflowId))
                throw new InvalidOperationException("value.counter durable mode requires a stable workflow ID.");
            var target = durableStore ?? throw new InvalidOperationException("value.counter durable mode requires an IDurableRunCounterStore.");
            (reading, reused) = await target.ApplyAsync(
                new DurableCounterEvent(context.WorkflowId, counterId, eventId, increment, passResult, reset, resetOnPass, resetOnFail, step, resetScope),
                context.IsDebugRun, cancellationToken).ConfigureAwait(false);
        }
        else if (durability == "wal")
        {
            var scopeKey = scopeMode == "run" ? context.RunId ?? context.WorkflowScope : context.WorkflowScope;
            if (string.IsNullOrWhiteSpace(scopeKey))
                throw new InvalidOperationException(
                    $"value.counter.scopeIdentityRequired: scope={scopeMode} needs a stable {(scopeMode == "run" ? "run or workflow" : "workflow")} identity from the host; refusing to share a process-local counter across workflows.");
            var state = Store.GetOrAdd(scopeKey, counterId);
            var target = wal;
            lock (state)
            {
                before = new RunCounterReading(state.Count, state.Total, state.Pass, state.Fail);
                lastSnapshotCount = state.LastSnapshotCount;
                var candidate = before.Value.Apply(increment, passResult, reset, resetScope == "all");
                if (context.IsDebugRun)
                {
                    // 调试运行只预览：不追加 WAL、不改内存状态，后续真实运行从原值继续。
                    reading = candidate;
                    walPersisted = false;
                    walError = "debug-preview";
                }
                else
                {
                    if (target is null)
                        throw new InvalidOperationException("value.counter durability=wal requires an IRunCounterWal host writer.");
                    var append = target.Append(new RunCounterWalRecord(
                        scopeKey, counterId, candidate.Count, candidate.Total, candidate.Pass, candidate.Fail, state.LastTouchedAt));
                    if (append.Persisted)
                    {
                        walSequence = append.Sequence;
                        state.LastWalSequence = append.Sequence;
                    }
                    else
                    {
                        walPersisted = false;
                        walError = append.Error ?? "wal-append-failed";
                        walSequence = state.LastWalSequence;
                    }
                    // 即使 WAL 追加失败也更新内存（计数是辅助信息，不能让产线停机），
                    // 但通过 walPersisted=false/walError 显式暴露降级，而不是假装已持久化。
                    (state.Count, state.Total, state.Pass, state.Fail) = candidate;
                    reading = candidate;
                }
            }
        }
        else
        {
            // A missing scope identity must fail: falling back to a process-local "local" bucket
            // would silently share counters between unrelated workflows.
            var scopeKey = scopeMode == "run"
                ? context.RunId ?? context.WorkflowScope
                : context.WorkflowScope;
            if (string.IsNullOrWhiteSpace(scopeKey))
                throw new InvalidOperationException(
                    $"value.counter.scopeIdentityRequired: scope={scopeMode} needs a stable {(scopeMode == "run" ? "run or workflow" : "workflow")} identity from the host; refusing to share a process-local counter across workflows.");
            var state = Store.GetOrAdd(scopeKey, counterId);
            lock (state)
            {
                before = new RunCounterReading(state.Count, state.Total, state.Pass, state.Fail);
                lastSnapshotCount = state.LastSnapshotCount;
                reading = before.Value.Apply(increment, passResult, reset, resetScope == "all");
                (state.Count, state.Total, state.Pass, state.Fail) = reading;
            }
        }

        var snapshotPersisted = true;
        string? snapshotFlushError = null;
        if (durability is "snapshot" or "wal" && flushOnRunEnd && !context.IsDebugRun)
        {
            if (snapshotFlusher is null)
                throw new InvalidOperationException("value.counter flushOnRunEnd requires an IRunCounterSnapshotFlusher.");
            var scopeKey = scopeMode == "run" ? context.RunId ?? context.WorkflowScope : context.WorkflowScope;
            if (string.IsNullOrWhiteSpace(scopeKey))
                throw new InvalidOperationException("value.counter.scopeIdentityRequired: flushOnRunEnd requires a stable host scope identity.");
            var flush = await snapshotFlusher.FlushAsync(scopeKey, counterId, cancellationToken).ConfigureAwait(false);
            snapshotPersisted = flush.Persisted;
            snapshotFlushError = flush.Error;
            if (flush.Persisted)
            {
                lastSnapshotCount = flush.LastWrittenCount;
                var state = Store.GetOrAdd(scopeKey, counterId);
                lock (state) state.LastSnapshotCount = lastSnapshotCount;
            }
        }

        var (count, total, passCount, failCount) = reading;
        var rate = total == 0 ? 0d : passCount / (double)total;
        var preview = (durability is "durable" or "wal") && context.IsDebugRun;
        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("counterId", counterId), ("scope", scopeMode), ("count", count), ("total", total),
            ("passCount", passCount), ("failCount", failCount), ("rate", rate),
            ("reset", manualReset), ("resetReason", resetReason), ("resetScope", resetScope),
            ("beforeReset", before), ("step", step), ("durability", durability), ("reused", reused),
            ("flushOnRunEnd", flushOnRunEnd), ("lastSnapshotCount", lastSnapshotCount),
            ("snapshotPersisted", snapshotPersisted), ("snapshotFlushError", snapshotFlushError),
            ("walPersisted", walPersisted), ("walSequence", walSequence), ("walError", walError),
            ("preview", preview));

        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["count"] = VisionValue.Integer(count),
                ["total"] = VisionValue.Integer(total),
                ["passCount"] = VisionValue.Integer(passCount),
                ["failCount"] = VisionValue.Integer(failCount),
                ["rate"] = VisionValue.Double(rate),
                ["reused"] = VisionValue.Boolean(reused),
                ["lastSnapshotCount"] = VisionValue.Integer(lastSnapshotCount),
                ["snapshotPersisted"] = VisionValue.Boolean(snapshotPersisted),
                ["walPersisted"] = VisionValue.Boolean(walPersisted),
                ["walSequence"] = VisionValue.Integer(walSequence),
                ["walError"] = VisionValue.String(walError ?? string.Empty),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["counterId"] = counterId, ["scope"] = scopeMode, ["count"] = count, ["total"] = total,
                ["passCount"] = passCount, ["failCount"] = failCount, ["rate"] = rate,
                ["reset"] = manualReset, ["resetReason"] = resetReason, ["resetScope"] = resetScope, ["beforeReset"] = before,
                ["step"] = step, ["durability"] = durability, ["reused"] = reused,
                ["flushOnRunEnd"] = flushOnRunEnd, ["lastSnapshotCount"] = lastSnapshotCount,
                ["snapshotPersisted"] = snapshotPersisted, ["snapshotFlushError"] = snapshotFlushError,
                ["walPersisted"] = walPersisted, ["walSequence"] = walSequence, ["walError"] = walError,
                ["preview"] = preview, ["diagnostics"] = diagnostics
            });
    }
}
