using OpenCvSharp;

namespace VisionStudio.Engine.Runtime;

public sealed partial class VisionWorkflowData
{
    /// <summary>When true, each node's image output is captured for interactive inspection.</summary>
    public bool CaptureNodeImages { get; private set; }

    /// <summary>
    /// Captures every image-typed output of a node. Mask ports use lossless PNG; other images use JPEG.
    /// Live Mats are disposed with the run data, so re-executions replace the previous captures for that node.
    /// Bounded by <see cref="MaxNodeImages"/> and a total encoded-byte budget
    /// (<see cref="MaxNodeImagesTotalBytes"/>) and never allowed to fail the run.
    /// </summary>
    public void CaptureNodeImage(string nodeId, IReadOnlyDictionary<string, VisionValue> outputs)
    {
        if (!CaptureNodeImages) return;
        var captures = new List<RunNodeImage>();
        foreach (var (portName, value) in outputs)
        {
            if (value.Type is not (VisionDataType.Image or VisionDataType.DomainImage) || value.Value is not IVisionImage image || image.NativeImage is not Mat mat) continue;
            try
            {
                var maskPort = portName.Contains("mask", StringComparison.OrdinalIgnoreCase);
                var extension = maskPort ? ".png" : ".jpg";
                if (!Cv2.ImEncode(extension, mat, out var bytes)) continue;
                captures.Add(new RunNodeImage(nodeId, portName, bytes, image.Width, image.Height,
                    maskPort ? "image/png" : "image/jpeg"));
            }
            catch { /* 图像捕获失败不应影响运行 */ }
        }

        // 更新、移除旧输出以及预算记账作为一个整体串行化。若节点重执行时输出端口集合发生变化，
        // 不应让上一次执行留下的端口图像继续冒充本次结果。
        lock (_imageGate)
        {
            foreach (var key in _nodeImages.Keys.Where(key => StringComparer.OrdinalIgnoreCase.Equals(key.NodeId, nodeId)).ToArray())
            {
                if (_nodeImages.TryRemove(key, out var previous)) _nodeImageBytes -= previous.Bytes.Length;
            }

            foreach (var capture in captures)
            {
                if (_nodeImages.Count >= MaxNodeImages) continue;
                var nextBytes = _nodeImageBytes + capture.Bytes.LongLength;
                if (nextBytes > MaxNodeImagesTotalBytes) continue;
                _nodeImages[new NodeImageKey(nodeId, capture.PortName)] = capture;
                _nodeImageBytes = nextBytes;
            }
        }
    }

    public IReadOnlyList<RunNodeImage> SnapshotNodeImages() => _nodeImages.Values
        .OrderBy(image => image.NodeId, StringComparer.OrdinalIgnoreCase)
        .ThenBy(image => image.PortName, StringComparer.OrdinalIgnoreCase)
        .ToArray();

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
