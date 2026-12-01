using OpenCvSharp;

namespace VisionStudio.Engine.Runtime;

public sealed partial class VisionWorkflowData
{
    /// <summary>When true, each node's image output is captured for interactive inspection.</summary>
    public bool CaptureNodeImages { get; private set; }

    private sealed record PendingNodeImage(NodeImageKey Key, Mat Image, int Width, int Height, bool Mask);
    /// <summary>按节点分组待编码图像（2026-12-01）：节点重执行时只摘除自己的条目，不再全表扫描。</summary>
    private readonly Dictionary<string, List<PendingNodeImage>> _pendingNodeImages = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>已编码图像按节点的键索引：重执行时无需遍历全部已捕获键。</summary>
    private readonly Dictionary<string, List<NodeImageKey>> _nodeImageKeys = new(StringComparer.OrdinalIgnoreCase);
    private int _pendingImageCount;

    /// <summary>
    /// Records every image-typed output of a node without encoding inline. Live Mats are owned by the
    /// run and stay alive until the result is snapshotted, so encoding can happen once after the
    /// segment/run finishes — in parallel across ports — instead of blocking the execution thread
    /// between nodes. Re-executions replace the previous captures for that node.
    /// Bounded by <see cref="MaxNodeImages"/> and, after encoding, <see cref="MaxNodeImagesTotalBytes"/>.
    /// </summary>
    public void CaptureNodeImage(string nodeId, IReadOnlyDictionary<string, VisionValue> outputs)
    {
        if (!CaptureNodeImages) return;
        List<PendingNodeImage>? captures = null;
        foreach (var (portName, value) in outputs)
        {
            if (value.Type is not (VisionDataType.Image or VisionDataType.DomainImage) || value.Value is not IVisionImage image || image.NativeImage is not Mat mat) continue;
            var maskPort = portName.Contains("mask", StringComparison.OrdinalIgnoreCase);
            (captures ??= []).Add(new PendingNodeImage(new NodeImageKey(nodeId, portName), mat, image.Width, image.Height, maskPort));
        }

        // 更新、移除旧输出以及预算记账作为一个整体串行化。若节点重执行时输出端口集合发生变化，
        // 不应让上一次执行留下的端口图像继续冒充本次结果。
        lock (_imageGate)
        {
            if (_pendingNodeImages.Remove(nodeId, out var previousPending)) _pendingImageCount -= previousPending.Count;
            if (_nodeImageKeys.Remove(nodeId, out var previousKeys))
            {
                foreach (var key in previousKeys)
                    if (_nodeImages.TryRemove(key, out var previous)) _nodeImageBytes -= previous.Bytes.Length;
            }
            if (captures is null) return;

            List<PendingNodeImage>? accepted = null;
            foreach (var capture in captures)
            {
                if (_pendingImageCount + _nodeImages.Count >= MaxNodeImages) break;
                (accepted ??= new List<PendingNodeImage>(captures.Count)).Add(capture);
                _pendingImageCount++;
            }
            if (accepted is not null) _pendingNodeImages[nodeId] = accepted;
        }
    }

    public IReadOnlyList<RunNodeImage> SnapshotNodeImages()
    {
        EncodePendingNodeImages();
        return _nodeImages.Values
            .OrderBy(image => image.NodeId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(image => image.PortName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Encodes pending captures once per snapshot, in parallel. Runs before the run data is disposed,
    /// so the Mats are still valid; a port whose image was released early (cancelled branch) is skipped
    /// rather than failing the run. Debug sessions call this per segment, so pending work only covers
    /// the nodes executed since the previous snapshot.
    /// </summary>
    private void EncodePendingNodeImages()
    {
        if (!CaptureNodeImages) return;
        lock (_imageGate)
        {
            if (_pendingImageCount == 0 || _pendingNodeImages.Count == 0) return;
            var pending = new List<PendingNodeImage>(_pendingImageCount);
            foreach (var nodeCaptures in _pendingNodeImages.Values) pending.AddRange(nodeCaptures);
            _pendingNodeImages.Clear();
            _pendingImageCount = 0;

            var encoded = new RunNodeImage?[pending.Count];
            Parallel.For(0, pending.Count, index =>
            {
                var item = pending[index];
                try
                {
                    if (!Cv2.ImEncode(item.Mask ? ".png" : ".jpg", item.Image, out var bytes)) return;
                    encoded[index] = new RunNodeImage(item.Key.NodeId, item.Key.PortName, bytes, item.Width, item.Height,
                        item.Mask ? "image/png" : "image/jpeg");
                }
                catch { /* 图像捕获失败不应影响运行（并行分支取消时 Mat 可能已释放） */ }
            });

            foreach (var image in encoded)
            {
                if (image is null || _nodeImages.Count >= MaxNodeImages) continue;
                var nextBytes = _nodeImageBytes + image.Bytes.LongLength;
                if (nextBytes > MaxNodeImagesTotalBytes) continue;
                var key = new NodeImageKey(image.NodeId, image.PortName);
                _nodeImages[key] = image;
                if (!_nodeImageKeys.TryGetValue(image.NodeId, out var keys))
                    _nodeImageKeys[image.NodeId] = keys = [];
                keys.Add(key);
                _nodeImageBytes = nextBytes;
            }
        }
    }

    public void ClearCaliperDiagnostic(string nodeId)
    {
        lock (_imageGate)
        {
            if (_caliperDiagnostics.Remove(nodeId, out var previous)) _caliperDiagnosticBytes -= previous.Data.EstimatedBytes;
            if (_caliperEdgeDiagnostics.Remove(nodeId, out var previousEdge)) _caliperDiagnosticBytes -= previousEdge.Data.EstimatedBytes;
        }
    }

    public bool CaptureCaliperDiagnostic(string nodeId, long sequence, CaliperCircleDiagnostic diagnostic)
    {
        if (!CaptureNodeImages) return false;
        lock (_imageGate)
        {
            if (_caliperDiagnostics.Remove(nodeId, out var previous)) _caliperDiagnosticBytes -= previous.Data.EstimatedBytes;
            if (_caliperDiagnosticBytes + diagnostic.EstimatedBytes > MaxCaliperDiagnosticBytes) return false;
            _caliperDiagnostics[nodeId] = new(nodeId, sequence, diagnostic);
            _caliperDiagnosticBytes += diagnostic.EstimatedBytes;
            return true;
        }
    }

    public IReadOnlyList<RunCaliperCircleDiagnostic> SnapshotCaliperDiagnostics()
    {
        lock (_imageGate) return _caliperDiagnostics.Values.ToArray();
    }

    public bool CaptureCaliperEdgeDiagnostic(string nodeId, long sequence, CaliperEdgeDiagnostic diagnostic)
    {
        if (!CaptureNodeImages) return false;
        lock (_imageGate)
        {
            if (_caliperEdgeDiagnostics.Remove(nodeId, out var previous)) _caliperDiagnosticBytes -= previous.Data.EstimatedBytes;
            if (_caliperDiagnosticBytes + diagnostic.EstimatedBytes > MaxCaliperDiagnosticBytes) return false;
            _caliperEdgeDiagnostics[nodeId] = new(nodeId, sequence, diagnostic);
            _caliperDiagnosticBytes += diagnostic.EstimatedBytes;
            return true;
        }
    }

    public IReadOnlyList<RunCaliperEdgeDiagnostic> SnapshotCaliperEdgeDiagnostics()
    {
        lock (_imageGate) return _caliperEdgeDiagnostics.Values.ToArray();
    }

    private readonly record struct NodeImageKey(string NodeId, string PortName);

    private sealed class NodeImageKeyComparer : IEqualityComparer<NodeImageKey>
    {
        public static NodeImageKeyComparer Instance { get; } = new();

        public bool Equals(NodeImageKey left, NodeImageKey right)
            => StringComparer.OrdinalIgnoreCase.Equals(left.NodeId, right.NodeId)
                && StringComparer.OrdinalIgnoreCase.Equals(left.PortName, right.PortName);

        public int GetHashCode(NodeImageKey key)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.NodeId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(key.PortName));
    }
}
