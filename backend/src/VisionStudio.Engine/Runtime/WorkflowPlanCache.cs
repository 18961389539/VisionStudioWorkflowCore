using WorkflowCore.Interface;
using WorkflowCore.Services.DefinitionStorage;

namespace VisionStudio.Engine.Runtime;

/// <summary>Bounded LRU of compiled and registered plans. Leases pin definitions for the entire execution.</summary>
public sealed class WorkflowPlanCache(
    VisionWorkflowCompiler compiler,
    IDefinitionLoader loader,
    IWorkflowRegistry registry,
    VisionNodeRegistry nodes,
    int capacity = 128)
{
    private sealed class Entry(CompiledWorkflow plan, long lastUsed)
    {
        public CompiledWorkflow Plan { get; } = plan;
        public long LastUsed = lastUsed;
        public int References;
    }

    private readonly int _capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    /// <summary>
    /// 正在编译的 key（2026-12-01）：同一份计划只允许一个调用方编译，其余等待它的结果。
    /// 有了它，编译才能从 <see cref="_sync"/> 的临界区里搬出去而不会重复编译。
    /// </summary>
    private readonly Dictionary<string, TaskCompletionSource<Entry>> _pending = new(StringComparer.Ordinal);
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _clock;
    private long _compilations;
    public int Count { get { lock (_sync) return _entries.Count; } }
    /// <summary>当前正在编译的 key 数（诊断/测试用）。</summary>
    public int PendingCount { get { lock (_sync) return _pending.Count; } }
    public long CompilationCount { get { lock (_sync) return _compilations; } }

    /// <summary>
    /// True when the node must not be executed implicitly by a debug warmup (external side effects
    /// such as PLC writes, robot commands or an actively triggering camera).
    /// 扩展契约：显式动作声明（Actions）优先，且按**节点参数**求值（声明条件只在满足时计）；
    /// 未声明目录回退到旧能力标记。
    /// </summary>
    public bool RequiresSideEffectApproval(NodeDefinition node)
    {
        if (!nodes.IsRegistered(node.Type)) return false;
        var catalog = nodes.Require(node.Type).Catalog;
        return catalog.DeclaresActions
            ? NodeActionContract.NodeHasAction(node, catalog)
            : catalog.Capabilities?.SupportsRunNode == false;
    }

    /// <summary>
    /// 类型级审批判定（保守口径：看不到节点参数时，声明了任何动作即要求审批）。
    /// 调试执行路径请使用节点级重载，避免"仅部分参数才成立的动作"被误判为恒有副作用。
    /// </summary>
    public bool RequiresSideEffectApproval(string nodeType)
    {
        if (!nodes.IsRegistered(nodeType)) return false;
        var catalog = nodes.Require(nodeType).Catalog;
        return catalog.DeclaresActions
            ? catalog.Actions!.Count > 0
            : catalog.Capabilities?.SupportsRunNode == false;
    }

    public async Task<Lease> AcquireAsync(WorkflowDefinition workflow, CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // 计划键包含 SHA-256 与整图指纹，本身不便宜；放在锁外算，避免它和缓存操作互相拖慢。
            var key = compiler.GetPlanCacheKey(workflow);
            Task? waitFor = null;
            TaskCompletionSource<Entry>? buildSlot = null;

            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var cached))
                {
                    cached.References++;
                    cached.LastUsed = ++_clock;
                    return new Lease(this, cached.Plan, key);
                }

                if (_pending.TryGetValue(key, out var inFlight))
                {
                    // 别人正在编译同一份计划：等它的结果，不要重复编译。
                    waitFor = inFlight.Task;
                }
                else if (TryReserveCapacity())
                {
                    buildSlot = new TaskCompletionSource<Entry>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pending[key] = buildSlot;
                }
                else
                {
                    // 缓存与在编译条目已占满容量且没有任何可驱逐的条目：等一次释放再重试。
                    waitFor = _released.Task;
                }
            }

            if (waitFor is not null)
            {
                await waitFor.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            if (buildSlot is null) continue;

            // 编译与 DSL 装载是本类最重的操作（图分析 + JSON 序列化 + 反射装载）。
            // 旧实现把它们放在 _sync 临界区里：任意一个工作流首次编译都会让其他所有工作流的
            // Acquire 排队等锁，多工位并发时表现为可测量的启动尖刺。
            var revision = nodes.Revision;
            try
            {
                var plan = compiler.Compile(workflow);
                loader.LoadDefinition(plan.DslJson, Deserializers.Json);

                lock (_sync)
                {
                    _pending.Remove(key);
                    _compilations++;
                    // 目录在编译期间变了：这份计划的 identity 已过期，不能进缓存。
                    // （旧实现在这里 `continue` 却仍去 await 一个不会有人置位的 _released，
                    //  没有并发运行时会一直挂住——现在改为直接让本次调用重来。）
                    if (revision == nodes.Revision)
                    {
                        var fresh = new Entry(plan, ++_clock) { References = 1 };
                        _entries[key] = fresh;
                        buildSlot.TrySetResult(fresh);
                        return new Lease(this, plan, key);
                    }
                }
                buildSlot.TrySetResult(null!);
            }
            catch (Exception ex)
            {
                lock (_sync) _pending.Remove(key);
                // 把失败传播给所有等待同一 key 的调用方，否则它们会一直等一个已放弃的槽位。
                buildSlot.TrySetException(ex);
                throw;
            }
        }
    }

    /// <summary>
    /// 为一次即将发生的编译预留槽位。调用方必须持有 <see cref="_sync"/>。
    /// 容量按"已缓存 + 正在编译"计算，否则并发的不同 key 可以一起越过上限。
    /// </summary>
    private bool TryReserveCapacity()
    {
        if (_entries.Count + _pending.Count < _capacity) return true;

        var oldest = _entries.Where(x => x.Value.References == 0).OrderBy(x => x.Value.LastUsed).FirstOrDefault();
        if (oldest.Value is null) return false;

        registry.DeregisterWorkflow(oldest.Value.Plan.WorkflowCoreId, oldest.Value.Plan.Version);
        _entries.Remove(oldest.Key);
        // PerNode plugin instances are scoped to the plan identity: releasing them together with the
        // evicted entry keeps stateful plugin caches bounded by the plan cache capacity.
        nodes.ReleaseScope(oldest.Key);
        return true;
    }

    private void Release(string key)
    {
        lock (_sync)
        {
            // 条目可能已被驱逐（容量压力下只驱逐 References==0 的条目，正常不会命中这里），
            // 旧实现用 _entries[key] 会抛 KeyNotFoundException，把 Dispose 变成崩溃点。
            if (!_entries.TryGetValue(key, out var entry)) return;
            entry.References--;
            var signal = _released;
            _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            signal.TrySetResult();
        }
    }

    public sealed class Lease : IDisposable
    {
        private WorkflowPlanCache? _owner;
        private readonly string _key;
        public CompiledWorkflow Plan { get; }
        internal Lease(WorkflowPlanCache owner, CompiledWorkflow plan, string key)
            => (_owner, Plan, _key) = (owner, plan, key);

        /// <summary>
        /// Plan identity (workflow id + content fingerprint + catalog revision). Used as the workflow scope for
        /// per-node plugin instance caches so instances are isolated per workflow and released with this entry.
        /// </summary>
        public string Key => _key;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_key);
    }
}
