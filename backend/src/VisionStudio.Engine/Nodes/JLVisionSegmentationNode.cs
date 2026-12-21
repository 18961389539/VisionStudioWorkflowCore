using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 高级区域分割节点（保留分水岭/标记分水岭/阈值分水岭/MSER 兼容模式，
/// 新增 threshold、regionGrowing、edgeSegmentation 三个显式模式）。
/// </summary>
public sealed class JLVisionSegmentationNode : IVisionNodeExecutor
{
    public string Type => "jlvision.segmentation";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = AdvancedJl.Choice(node, "operator", "watersheds",
            "threshold", "regionGrowing", "edgeSegmentation", "watersheds", "watershedsMarker", "watershedsThreshold", "mser");
        return ValueTask.FromResult(JLVisionSegmentationCore.Execute(context, node, Type, mode, advanced: true, cancellationToken));
    }
}
