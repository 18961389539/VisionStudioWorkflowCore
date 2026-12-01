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
/// </summary>
internal sealed class RunResourceOwner
{
    private readonly object _gate = new();
    private readonly List<IDisposable> _owned = [];
    /// <summary><see cref="_owned"/> 的引用相等索引：判重从 O(n) 降到 O(1)。</summary>
    private readonly HashSet<IDisposable> _index = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, List<IDisposable>> _byNode = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IDisposable, int> _refCounts = new(ReferenceEqualityComparer.Instance);

    /// <summary>登记一批输出资源。<paramref name="nodeId"/> 为空表示无归属（随运行结束统一释放）。</summary>
    public void Track(string nodeId, IEnumerable<IDisposable> resources)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                foreach (var resource in resources)
                    if (_index.Add(resource)) _owned.Add(resource);
                return;
            }

            if (!_byNode.TryGetValue(nodeId, out var owned))
                _byNode[nodeId] = owned = [];
            foreach (var resource in resources)
            {
                // 同一节点重复跟踪同一对象（多端口引用同一张图）不应重复计数。
                if (owned.Any(x => ReferenceEquals(x, resource))) continue;
                owned.Add(resource);
                _refCounts[resource] = _refCounts.TryGetValue(resource, out var count) ? count + 1 : 1;
                if (_index.Add(resource)) _owned.Add(resource);
            }
        }
    }

    /// <summary>释放一个节点持有的资源；返回实际处置的资源数。</summary>
    public int ReleaseNode(string nodeId)
    {
        lock (_gate)
        {
            if (!_byNode.Remove(nodeId, out var resources)) return 0;
            var released = 0;
            foreach (var resource in resources)
            {
                // 仍被其他节点/分支引用：只递减计数，留给最后一个持有者释放。
                if (_refCounts.TryGetValue(resource, out var count) && count > 1)
                {
                    _refCounts[resource] = count - 1;
                    continue;
                }
                _refCounts.Remove(resource);
                if (_index.Remove(resource))
                    _owned.RemoveAll(candidate => ReferenceEquals(candidate, resource));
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
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                try { _owned[i].Dispose(); }
                catch { /* best-effort cleanup in MVP */ }
            }
            _owned.Clear();
            // 索引与归属表必须同步清空：否则它们会继续强引用已释放对象，
            // 并在同一实例被复用时把"已释放的资源"当成仍被持有。
            _index.Clear();
            _byNode.Clear();
            _refCounts.Clear();
        }
    }
}
