using System.Collections.Concurrent;

namespace VisionStudio.Engine.Runtime;

public sealed record CachedNodeExecution(
    string CacheKey,
    string NodeId,
    string NodeType,
    IReadOnlyDictionary<string, VisionValue> Outputs,
    NodeRunReport Report,
    IReadOnlyList<VisionOverlay> Overlays,
    DateTimeOffset CachedAt);

/// <summary>
/// 节点中间结果与诊断缓存：按 (nodeId, input+param hash) 缓存输出、报告与覆盖层。
/// 图像输出通过 Clone() 隔离所有权，避免缓存与单次运行互相释放底层 Mat。
/// </summary>
public sealed class NodeIntermediateCache(int maxEntries = 128) : IDisposable
{
    private readonly int _maxEntries = Math.Max(8, maxEntries);
    private readonly object _sync = new();
    private readonly Dictionary<string, CachedNodeExecution> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lru = new();

    public int Count
    {
        get { lock (_sync) return _entries.Count; }
    }

    public bool TryGet(string nodeId, string cacheKey, out CachedNodeExecution? cached)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(nodeId, out var entry) &&
                string.Equals(entry.CacheKey, cacheKey, StringComparison.Ordinal))
            {
                _lru.Remove(nodeId);
                _lru.AddFirst(nodeId);
                cached = entry with { Outputs = CloneOutputs(entry.Outputs) };
                return true;
            }
            cached = null;
            return false;
        }
    }

    public void Set(
        string nodeId,
        string cacheKey,
        string nodeType,
        IReadOnlyDictionary<string, VisionValue> outputs,
        NodeRunReport report,
        IReadOnlyList<VisionOverlay> overlays)
    {
        var clonedOutputs = CloneOutputs(outputs);
        var clonedReport = report with
        {
            Summary = new Dictionary<string, object?>(report.Summary, StringComparer.OrdinalIgnoreCase)
        };
        var entry = new CachedNodeExecution(
            cacheKey,
            nodeId,
            nodeType,
            clonedOutputs,
            clonedReport,
            overlays.ToArray(),
            DateTimeOffset.UtcNow);

        lock (_sync)
        {
            if (_entries.TryGetValue(nodeId, out var old))
            {
                DisposeOutputs(old.Outputs);
                _lru.Remove(nodeId);
            }
            else if (_entries.Count >= _maxEntries && _lru.Last is { } oldest)
            {
                var oldestKey = oldest.Value;
                _lru.RemoveLast();
                if (_entries.Remove(oldestKey, out var evicted))
                    DisposeOutputs(evicted.Outputs);
            }

            _entries[nodeId] = entry;
            _lru.AddFirst(nodeId);
        }
    }

    public void Invalidate(string nodeId)
    {
        lock (_sync)
        {
            if (_entries.Remove(nodeId, out var removed))
            {
                _lru.Remove(nodeId);
                DisposeOutputs(removed.Outputs);
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            foreach (var entry in _entries.Values)
                DisposeOutputs(entry.Outputs);
            _entries.Clear();
            _lru.Clear();
        }
    }

    public void Dispose() => Clear();

    private static Dictionary<string, VisionValue> CloneOutputs(IReadOnlyDictionary<string, VisionValue> outputs)
    {
        var clone = new Dictionary<string, VisionValue>(outputs.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, val) in outputs)
        {
            if (val.Value is VisionImage img)
            {
                clone[key] = VisionValue.Image(VisionImage.Own(img.Mat.Clone()));
            }
            else
            {
                clone[key] = val;
            }
        }
        return clone;
    }

    private static void DisposeOutputs(IReadOnlyDictionary<string, VisionValue> outputs)
    {
        foreach (var val in outputs.Values)
        {
            if (val.Value is VisionImage img)
                img.Dispose();
        }
    }
}
