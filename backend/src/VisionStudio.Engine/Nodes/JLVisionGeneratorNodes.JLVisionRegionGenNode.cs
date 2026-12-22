using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>生成器节点：区域生成（genRectangle2/genEllipse/…），委托 <see cref="JLVisionRegionOpNode"/> 执行。</summary>
public sealed class JLVisionRegionGenNode : IVisionNodeExecutor
{
    public string Type => "jlvision.regionGen";

    private readonly JLVisionRegionOpNode inner = new();

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var key = node.GetString("operator", "genRectangle2").Trim();
        if (!JlRegionOperations.Resolve(key).IgnoresInput)
            throw new InvalidOperationException($"jlvision.regionGen operator '{key}' is not a generator; use jlvision.regionOp instead.");
        return inner.ExecuteAsync(context, node, cancellationToken);
    }
}
