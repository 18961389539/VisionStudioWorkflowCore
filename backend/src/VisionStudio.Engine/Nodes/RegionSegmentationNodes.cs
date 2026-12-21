using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>标准阈值分割：固定灰度区间 + 小区域过滤/最大区域数，ROI/domain 可选。</summary>
public sealed class RegionSegmentThresholdNode : IVisionNodeExecutor
{
    public string Type => "region.segmentThreshold";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(JLVisionSegmentationCore.Execute(context, node, Type, "threshold", advanced: false, cancellationToken));
    }
}

/// <summary>标准区域生长分割：单种子（默认图中心）或指定行列。</summary>
public sealed class RegionSegmentRegionGrowingNode : IVisionNodeExecutor
{
    public string Type => "region.segmentRegionGrowing";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(JLVisionSegmentationCore.Execute(context, node, Type, "regionGrowing", advanced: false, cancellationToken));
    }
}

/// <summary>标准边缘分割：JLVision Canny 边缘 + 闭运算/包围区域提取（OpenCV 后处理）。</summary>
public sealed class RegionSegmentEdgeNode : IVisionNodeExecutor
{
    public string Type => "region.segmentEdge";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(JLVisionSegmentationCore.Execute(context, node, Type, "edgeSegmentation", advanced: false, cancellationToken));
    }
}

/// <summary>标准分水岭分割：阈值分水岭 + 小区域过滤/最大区域数。</summary>
public sealed class RegionSegmentWatershedNode : IVisionNodeExecutor
{
    public string Type => "region.segmentWatershed";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(JLVisionSegmentationCore.Execute(context, node, Type, "watershedsThreshold", advanced: false, cancellationToken));
    }
}
