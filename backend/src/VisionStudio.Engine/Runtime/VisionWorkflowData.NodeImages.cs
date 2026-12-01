using OpenCvSharp;

namespace VisionStudio.Engine.Runtime;

public sealed partial class VisionWorkflowData
{
    /// <summary>When true, each node's image output is captured for interactive inspection.</summary>
    public bool CaptureNodeImages { get; private set; }

    private sealed record PendingNodeImage(NodeImageKey Key, Mat Image, int Width, int Height, bool Mask);
    private readonly List<PendingNodeImage> _pendingNodeImages = [];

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
        var captures = new List<PendingNodeImage>();
        foreach (var (portName, value) in outputs)
        {
            if (value.Type is not (VisionDataType.Image or VisionDataType.DomainImage) || value.Value is not IVisionImage image || image.NativeImage is not Mat mat) continue;
            var maskPort = portName.Contains("mask", StringComparison.OrdinalIgnoreCase);
            captures.Add(new PendingNodeImage(new NodeImageKey(nodeId, portName), mat, image.Width, image.Height, maskPort));
        }

        // 更新、移除旧输出以及预算记账作为一个整体串行化。若节点重执行时输出端口集合发生变化，
        // 不应让上一次执行留下的端口图像继续冒充本次结果。
        lock (_imageGate)
        {
            _pendingNodeImages.RemoveAll(pending => StringComparer.OrdinalIgnoreCase.Equals(pending.Key.NodeId, nodeId));
            foreach (var key in _nodeImages.Keys.Where(key => StringComparer.OrdinalIgnoreCase.Equals(key.NodeId, nodeId)).ToArray())
            {
                if (_nodeImages.TryRemove(key, out var previous)) _nodeImageBytes -= previous.Bytes.Length;
            }

            foreach (var capture in captures)
            {
                if (_pendingNodeImages.Count + _nodeImages.Count >= MaxNodeImages) break;
                _pendingNodeImages.Add(capture);
            }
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
            if (_pendingNodeImages.Count == 0) return;
            var pending = _pendingNodeImages.ToArray();
            _pendingNodeImages.Clear();

            var encoded = new RunNodeImage?[pending.Length];
            Parallel.For(0, pending.Length, index =>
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
                _nodeImages[new NodeImageKey(image.NodeId, image.PortName)] = image;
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
