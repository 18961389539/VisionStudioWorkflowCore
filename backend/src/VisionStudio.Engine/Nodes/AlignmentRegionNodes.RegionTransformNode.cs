using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionTransformNode : IVisionNodeExecutor
{
    public string Type => "region.transform";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var source = context.Require<VisionRegion>("region");
        if (source.Width < 1 || source.Height < 1) throw new InvalidOperationException("region.transform requires a non-empty region canvas.");
        if (source.Components.Count > 100_000) throw new InvalidOperationException("region.transform refuses more than 100000 region objects.");
        var transform = PixelAffine.Read(context);
        var (width, height) = PixelAffine.Size(node, source.Width, source.Height);
        var det = transform.H00 * transform.H11 - transform.H01 * transform.H10;
        var transformed = PixelAffine.TransformWithStats(source, transform, width, height, cancellationToken);
        var result = RegionNodeHelpers.Result(transformed.Region, cancellationToken);
        var area = result.Outputs.TryGetValue("area", out var a) ? a.Value : null;
        var count = result.Outputs.TryGetValue("count", out var c) ? c.Value : null;
        var clippedPixels = Math.Max(0, transformed.AreaBeforeClip - JLVisionRegions.PixelArea(transformed.Region));
        var matrix = new[] { transform.H00, transform.H01, transform.H02, transform.H10, transform.H11, transform.H12, transform.H20, transform.H21, transform.H22 };
        var diag = CoordinateValidation.Diagnostics(Type,
            ("sourceWidth", source.Width), ("sourceHeight", source.Height), ("width", width), ("height", height),
            ("determinant", det), ("sourceObjects", source.Components.Count), ("objectsBeforeClip", transformed.ObjectsBeforeClip),
            ("areaBeforeClip", transformed.AreaBeforeClip), ("area", area), ("count", count),
            ("clippedPixels", clippedPixels),
            ("objectsLostAfterClip", transformed.RemovedEmptyObjects),
            ("objectsLostDefinition", "beforeClipObjectCount - outputObjectCount; includes objects fully outside the canvas and objects merged by nearest-neighbour rasterization"),
            ("coordinateSystem", source.CoordinateSystem), ("schemaVersion", source.SchemaVersion), ("sourceRegionId", source.SourceRegionId),
            ("coordinateContract", "source-to-target pixel-centre affine; origin top-left; homogeneous normalized; JLVision row/column corner conversion +0.5"),
            ("matrix", matrix));
        var outputs = new Dictionary<string, VisionValue>(result.Outputs) { ["diagnostics"] = VisionValue.String(diag) };
        var summary = new Dictionary<string, object?>(result.Summary)
        {
            ["determinant"] = det, ["clippedPixels"] = clippedPixels, ["objectsLostAfterClip"] = transformed.RemovedEmptyObjects,
            ["coordinateContract"] = "image-pixel-center-affine-v1", ["matrix"] = matrix,
            ["coordinateSystem"] = source.CoordinateSystem, ["schemaVersion"] = source.SchemaVersion, ["sourceRegionId"] = source.SourceRegionId,
            ["diagnostics"] = diag
        };
        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }
}
