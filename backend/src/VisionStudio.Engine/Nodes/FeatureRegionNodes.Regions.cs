using System.Text.Json;
using System.Runtime.InteropServices;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionConvexHullNode : IVisionNodeExecutor
{
    public string Type => "region.convexHull";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1)
            throw new InvalidOperationException("region.convexHull requires positive canvas dimensions.");
        if (region.Components is null)
            throw new InvalidOperationException("region.convexHull region.Components must be non-null.");
        var result = RegionShapeProcessing.Execute(Type, context, node, "hull", cancellationToken);
        if (!result.Outputs.ContainsKey("diagnostics"))
            throw new InvalidOperationException("region.convexHull diagnostics missing.");
        return ValueTask.FromResult(result);
    }
}
public sealed class RegionBoundaryNode : IVisionNodeExecutor
{
    public string Type => "region.boundary";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1)
            throw new InvalidOperationException("region.boundary requires positive canvas dimensions.");
        if (region.Components is null)
            throw new InvalidOperationException("region.boundary region.Components must be non-null.");
        var result = RegionShapeProcessing.Execute(Type, context, node, "boundary", cancellationToken);
        if (!result.Outputs.ContainsKey("diagnostics"))
            throw new InvalidOperationException("region.boundary diagnostics missing.");
        return ValueTask.FromResult(result);
    }
}
public sealed class RegionSkeletonNode : IVisionNodeExecutor
{
    public string Type => "region.skeleton";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1)
            throw new InvalidOperationException("region.skeleton requires positive canvas dimensions.");
        if (region.Components is null)
            throw new InvalidOperationException("region.skeleton region.Components must be non-null.");
        var result = RegionShapeProcessing.Execute(Type, context, node, "skeleton", cancellationToken);
        if (!result.Outputs.ContainsKey("diagnostics"))
            throw new InvalidOperationException("region.skeleton diagnostics missing.");
        return ValueTask.FromResult(result);
    }
}
