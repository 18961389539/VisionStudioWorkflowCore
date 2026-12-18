using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 生成器节点（jlvision.imageGen / regionGen / contourGen）：从万能算子节点拆出的无输入入口
/// （2026-12-18 P2，沿用 jlvision.dxf/worldPlane 的拆分先例）。
///
/// 执行逻辑委托给对应的万能算子执行器——算子表（JlImageOperations 等）不拆，
/// 生成器仍是表里的 IgnoresInput 条目，拆分的价值在目录端口（没有用不上的输入口）与
/// 工具箱入口（不用在上百个下拉项里找 gen*），不在执行语义。委托前显式校验算子确实是
/// 生成器，拒绝把 imageGen 当 imageOp 用（目录下拉不会出现，但手工 JSON/未迁移文档可能）。
/// </summary>
public sealed class JLVisionImageGenNode : IVisionNodeExecutor
{
    public string Type => "jlvision.imageGen";

    private readonly JLVisionImageOpNode inner = new();

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var key = node.GetString("operator", "genImageGrayRamp").Trim();
        if (!JlImageOperations.Resolve(key).IgnoresInput)
            throw new InvalidOperationException($"jlvision.imageGen operator '{key}' is not a generator; use jlvision.imageOp instead.");
        return inner.ExecuteAsync(context, node, cancellationToken);
    }
}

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

/// <summary>生成器节点：XLD 轮廓生成（genCircle/genEllipse/…），委托 <see cref="JLVisionContourOpNode"/> 执行。</summary>
public sealed class JLVisionContourGenNode : IVisionNodeExecutor
{
    public string Type => "jlvision.contourGen";

    private readonly JLVisionContourOpNode inner = new();

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var key = node.GetString("operator", "genCircle").Trim();
        if (!JlContourOperations.Resolve(key).IgnoresInput)
            throw new InvalidOperationException($"jlvision.contourGen operator '{key}' is not a generator; use jlvision.contourOp instead.");
        return inner.ExecuteAsync(context, node, cancellationToken);
    }
}
