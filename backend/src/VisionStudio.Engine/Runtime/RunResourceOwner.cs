namespace VisionStudio.Engine.Runtime;

/// <summary>
/// 单次运行的资源所有权表（2026-12-01 从 <see cref="VisionWorkflowData"/> 拆出）。
///
/// 职责很窄但很关键：谁持有哪个 <see cref="IDisposable"/>、被几个节点共享、什么时候真正释放。
/// 拆出来的理由不是"原类太大"，而是这段代码的失败模式（重复释放、提前释放仍被其他分支引用的
/// 图像、异常路径下的泄漏）与运行态其余状态完全无关——混在千行类里既难审查，也无法单独测试。
///
/// 语义保持与拆分前逐条一致：
/// <list type="bullet">
/// <item>同一对象被多个节点产出时只登记一次，引用计数决定真正 Dispose 的时机；</item>
/// <item>释放按登记的逆序进行（后创建先释放）；</item>
/// <item>单个对象 Dispose 抛异常不得中断其余对象的释放，也不得掩盖调用方的原始错误。</item>
/// </list>
///
/// 2026-12-01：逐个释放不再对登记表做 <c>RemoveAll</c>（旧实现每释放一个资源就全表扫描，
/// 取消整条并行分支时是二次方）。登记表保留槽位、释放时置空，逆序 DisposeAll 跳过空槽，
/// 从而在保持"逆序释放"语义的同时把单个资源的摘除降为 O(1)。
/// </summary>
internal sealed class RunResourceOwner
{
    private readonly object _gate = new();
    /// <summary>按登记顺序保存的资源；null 表示已被某个节点提前释放，DisposeAll 跳过。</summary>
    private readonly List<IDisposable?> _owned = [];
    /// <summary>资源 → 登记表下标（引用相等），使摘除与判重都是 O(1)。</summary>
    private readonly Dictionary<IDisposable, int> _positions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, NodeResources> _byNode = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IDisposable, int> _refCounts = new(ReferenceEqualityComparer.Instance);

    /// <summary>登记一批输出资源。<paramref name="nodeId"/> 为空表示无归属（随运行结束统一释放）。</summary>
    public void Track(string nodeId, IEnumerable<IDisposable> resources)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                foreach (var resource in resources) Add(resource);
                return;
            }

            if (!_byNode.TryGetValue(nodeId, out var owned))
                _byNode[nodeId] = owned = new NodeResources();
            foreach (var resource in resources)
            {
                // 同一节点重复跟踪同一对象（多端口引用同一张图）不应重复计数。
                if (!owned.Set.Add(resource)) continue;
                owned.Ordered.Add(resource);
                _refCounts[resource] = _refCounts.TryGetValue(resource, out var count) ? count + 1 : 1;
                Add(resource);
            }
        }
    }

    /// <summary>释放一个节点持有的资源；返回实际处置的资源数。</summary>
    public int ReleaseNode(string nodeId)
    {
        lock (_gate)
        {
            if (!_byNode.Remove(nodeId, out var owned)) return 0;
            var released = 0;
            foreach (var resource in owned.Ordered)
            {
                // 仍被其他节点/分支引用：只递减计数，留给最后一个持有者释放。
                if (_refCounts.TryGetValue(resource, out var count) && count > 1)
                {
                    _refCounts[resource] = count - 1;
                    continue;
                }
                _refCounts.Remove(resource);
                if (_positions.Remove(resource, out var position)) _owned[position] = null;
                try { resource.Dispose(); released++; } catch { /* 释放失败不得掩盖原始分支错误 */ }
            }
            return released;
        }
    }

    /// <summary>运行结束：逆序释放全部剩余资源。可重复调用。</summary>
    public void DisposeAll()
    {
        lock (_gate)
        {
            for (var index = _owned.Count - 1; index >= 0; index--)
            {
                var resource = _owned[index];
                if (resource is null) continue;
                _owned[index] = null;
                try { resource.Dispose(); }
                catch { /* best-effort cleanup in MVP */ }
            }
            _owned.Clear();
            // 索引与归属表必须同步清空：否则它们会继续强引用已释放对象，
            // 并在同一实例被复用时把"已释放的资源"当成仍被持有。
            _positions.Clear();
            _byNode.Clear();
            _refCounts.Clear();
        }
    }

    private void Add(IDisposable resource)
    {
        if (_positions.ContainsKey(resource)) return;
        _positions[resource] = _owned.Count;
        _owned.Add(resource);
    }

    private sealed class NodeResources
    {
        public List<IDisposable> Ordered { get; } = [];
        public HashSet<IDisposable> Set { get; } = new(ReferenceEqualityComparer.Instance);
    }
}
