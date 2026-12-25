using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace VisionStudio.Engine.Runtime;

public sealed partial class VisionWorkflowData
{
    public void BeginExecutionTimeline()
    {
        Interlocked.Exchange(ref _executionSequence, 0);
        Interlocked.Exchange(ref _completedNodeCount, 0);
        Volatile.Write(ref _timelineOrigin, Stopwatch.GetTimestamp());
    }

    public (long Sequence, double StartOffsetMs) BeginNodeObservation(string? nodeId = null)
    {
        var sequence = Interlocked.Increment(ref _executionSequence);
        if (!string.IsNullOrEmpty(nodeId))
        {
            TryEmitProgress(new NodeRunProgressEvent(
                RunId ?? string.Empty,
                Definition.Id,
                nodeId,
                "running",
                Volatile.Read(ref _completedNodeCount),
                Definition.Nodes.Count));
        }
        return (sequence, CurrentExecutionOffsetMs());
    }

    public double CurrentExecutionOffsetMs()
    {
        var origin = Volatile.Read(ref _timelineOrigin);
        return origin == 0 ? 0 : Stopwatch.GetElapsedTime(origin).TotalMilliseconds;
    }

    public void AddReport(NodeRunReport report, ExecutionSample? sample = null)
    {
        report = ExecutionDiagnostics.StampNode(report, RunId, Trace, sample);
        if (ParallelDispositions.TryGetBranchScope(report.NodeId, out var regionId, out var branchName))
            report = report with
            {
                Summary = new Dictionary<string, object?>(report.Summary)
                {
                    [NodeSummaryKeys.ParallelRegionId] = regionId,
                    [NodeSummaryKeys.ParallelBranch] = branchName
                }
            };
        _nodeReports.Enqueue(report);
        if (report.Success) _executedNodes[report.NodeId] = true;
        var completed = Interlocked.Increment(ref _completedNodeCount);
        // 生产执行通常没有进度观察者（它只服务于调试 UI），此前仍对每个节点每帧构造一次
        // NodeRunProgressEvent（含读 Definition.Nodes.Count），纯属可消除的短命垃圾。
        if (_progressObserver is not null)
            TryEmitProgress(new NodeRunProgressEvent(
                RunId ?? string.Empty,
                Definition.Id,
                report.NodeId,
                report.Success ? "ok" : "error",
                completed,
                Definition.Nodes.Count,
                report.Success,
                report.DurationMs));
    }

    private void TryEmitProgress(NodeRunProgressEvent evt)
    {
        if (_progressObserver is not { } observer) return;
        try { observer(evt); }
        catch { /* 实时进度推送失败不得影响工作流执行 */ }
    }
    public IReadOnlyList<NodeRunReport> SnapshotReports() => _nodeReports.ToArray();

    public void AddOverlays(string nodeId, IReadOnlyList<VisionOverlay>? overlays)
    {
        if (overlays is null) return;
        foreach (var overlay in overlays)
            _overlays.Enqueue(overlay.ForNode(nodeId));
    }

    public IReadOnlyList<VisionOverlay> SnapshotOverlays() => _overlays.ToArray();

    public void TrackOutputs(IReadOnlyDictionary<string, VisionValue> outputs) => TrackOutputs(string.Empty, outputs);

    /// <summary>
    /// 记录节点输出持有的可释放资源。保存节点归属与引用计数，使并行分支被取消/失败时可以
    /// 只释放该分支的资源；仍被其他分支引用的对象保留到运行结束。
    /// 所有权判定与释放语义见 <see cref="RunResourceOwner"/>。
    /// </summary>
    public void TrackOutputs(string nodeId, IReadOnlyDictionary<string, VisionValue> outputs)
    {
        // 无 disposable 输出的节点（控制/值流）不产生任何分配；有图像输出时才建一个列表。
        List<IDisposable>? resources = null;
        foreach (var value in outputs.Values)
        {
            if (value.Value is not IDisposable disposable) continue;
            (resources ??= new List<IDisposable>(outputs.Count)).Add(disposable);
        }
        if (resources is not null) _resources.Track(nodeId, resources);
    }

    /// <summary>释放一个节点持有的资源与输出；返回实际处置的资源数。</summary>
    public int ReleaseNodeResources(string nodeId)
    {
        var released = _resources.ReleaseNode(nodeId);
        // 无归属可释放时也要清掉输出：下游不应再读到已被取消分支的图像引用。
        OutputsByNode.TryRemove(nodeId, out _);
        return released;
    }

    /// <summary>并行分支被取消/失败时释放该分支已产出的图像等资源；设备/连接仍由运行级租约收尾。</summary>
    public int ReleaseBranchResources(string regionId, string branchName)
    {
        var region = _controlRegions.FirstOrDefault(candidate =>
            candidate.ControlNodeId.Equals(regionId, StringComparison.OrdinalIgnoreCase) &&
            candidate.BranchNodeIds.ContainsKey(branchName));
        if (region is null || !region.BranchNodeIds.TryGetValue(branchName, out var nodeIds)) return 0;
        var released = 0;
        foreach (var nodeId in nodeIds) released += ReleaseNodeResources(nodeId);
        return released;
    }

    public SharedImageFrame? CaptureFirstImageFrame()
    {
        var reports = SnapshotReports();
        foreach (var report in reports)
        {
            if (!OutputsByNode.TryGetValue(report.NodeId, out var outputs)) continue;
            if (!outputs.TryGetValue("image", out var value) || value.Type != VisionDataType.Image || value.Value is not IVisionImage image) continue;
            if (image.NativeImage is not Mat mat || mat.Empty()) continue;
            return SharedImageFrame.FromMat(mat);
        }
        return null;
    }

    public ReplayInputArtifact? BuildReplayInput()
    {
        var reports = SnapshotReports();
        foreach (var report in reports)
        {
            if (!OutputsByNode.TryGetValue(report.NodeId, out var outputs)) continue;
            if (!outputs.TryGetValue("image", out var value) || value.Type != VisionDataType.Image || value.Value is not IVisionImage image) continue;
            if (image.NativeImage is not Mat mat) continue;
            Cv2.ImEncode(".png", mat, out var png);
            return new ReplayInputArtifact(png, report.NodeId, image.Width, image.Height);
        }
        return null;
    }

    public ReplayFrameSetArtifact? BuildReplayFrameSet()
    {
        var reports = SnapshotReports();
        foreach (var report in reports)
        {
            if (!OutputsByNode.TryGetValue(report.NodeId, out var outputs)) continue;
            if (!outputs.TryGetValue("frameSet", out var value) || value.Value is not IVisionFrameSet frameSet) continue;
            var frames = new List<ReplayFrameSetFrameArtifact>(frameSet.Frames.Count);
            var cameraOrder = new List<string>(frameSet.Frames.Count);
            foreach (var (cameraId, info) in frameSet.Frames)
            {
                if (!frameSet.Images.TryGetValue(cameraId, out var image)) continue;
                if (image.NativeImage is not Mat mat) continue;
                Cv2.ImEncode(".png", mat, out var png);
                cameraOrder.Add(cameraId);
                frames.Add(new ReplayFrameSetFrameArtifact(
                    png, info.CameraId, info.Sequence, info.HostTimestamp, info.DeviceTimestampNs,
                    info.TriggerId, info.PixelFormat, mat.Cols, mat.Rows));
            }
            if (frames.Count == 0) continue;
            return new ReplayFrameSetArtifact(
                report.NodeId, frameSet.GroupId, frameSet.TimestampBasis, frameSet.TriggerSkewUs,
                frameSet.WithinTolerance, cameraOrder, frames);
        }
        return null;
    }

    public RunImageArtifacts CaptureArtifacts(string runId, string disposition, RunArtifactOptions options)
    {
        var reports = SnapshotReports();
        Mat? preview = null;
        Mat? replay = null;
        string? source = null;
        RunFrameSetSource? frameSet = null;
        if (RunArtifactSampling.Include(runId, disposition, options.PreviewSampleEvery))
        {
            foreach (var report in reports.Reverse())
            {
                preview = ImageForNode(report.NodeId);
                if (preview is not null) break;
            }
        }
        if (RunArtifactSampling.Include(runId, disposition, options.ReplaySampleEvery, replay: true))
        {
            foreach (var report in reports)
            {
                replay = ImageForNode(report.NodeId);
                if (replay is not null) { source = report.NodeId; break; }
            }
            foreach (var report in reports)
            {
                frameSet = FrameSetForNode(report.NodeId);
                if (frameSet is not null) break;
            }
        }
        return RunImageArtifacts.Capture(preview, replay, source, options.MaxRawBytes, frameSet, options.MaxFrameSetRawBytes);
    }

    private Mat? ImageForNode(string id)
        => OutputsByNode.TryGetValue(id, out var outputs) && outputs.TryGetValue("image", out var value)
            && value.Type == VisionDataType.Image && value.Value is IVisionImage image
                ? image.NativeImage as Mat : null;

    private RunFrameSetSource? FrameSetForNode(string id)
    {
        if (!OutputsByNode.TryGetValue(id, out var outputs)) return null;
        if (!outputs.TryGetValue("frameSet", out var value) || value.Value is not IVisionFrameSet frameSet) return null;
        var cameraOrder = new List<string>(frameSet.Frames.Count);
        var frames = new List<RunFrameSetFrameSource>(frameSet.Frames.Count);
        foreach (var (cameraId, info) in frameSet.Frames)
        {
            if (!frameSet.Images.TryGetValue(cameraId, out var image)) return null;
            if (image.NativeImage is not Mat mat) return null;
            cameraOrder.Add(cameraId);
            frames.Add(new RunFrameSetFrameSource(
                info.CameraId, info.Sequence, info.HostTimestamp, info.DeviceTimestampNs,
                info.TriggerId, info.PixelFormat, mat));
        }
        if (frames.Count == 0) return null;
        return new RunFrameSetSource(
            id, frameSet.GroupId, frameSet.TimestampBasis, frameSet.TriggerSkewUs,
            frameSet.WithinTolerance, cameraOrder, frames);
    }

    public VisionPreview? BuildPreview()
    {
        var reports = SnapshotReports();
        for (var i = reports.Count - 1; i >= 0; i--)
        {
            var nodeId = reports[i].NodeId;
            if (!OutputsByNode.TryGetValue(nodeId, out var outputs)) continue;
            if (!outputs.TryGetValue("image", out var value) || value.Type != VisionDataType.Image || value.Value is not IVisionImage image) continue;
            if (image.NativeImage is not Mat mat) continue;
            Cv2.ImEncode(".jpg", mat, out var jpeg);
            return new VisionPreview(jpeg, image.Width, image.Height);
        }
        return null;
    }

    public void Dispose() => _resources.DisposeAll();
}
