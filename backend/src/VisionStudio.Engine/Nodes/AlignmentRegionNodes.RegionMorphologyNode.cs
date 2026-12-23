using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionMorphologyNode : IVisionNodeExecutor
{
    public string Type => "region.morphology";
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
        if (source.Width < 1 || source.Height < 1) throw new InvalidOperationException("region.morphology requires positive canvas dimensions.");
        if (source.Components is null) throw new InvalidOperationException("region.morphology region.Components must be non-null.");
        if (source.Width > 16384 || source.Height > 16384)
            throw new InvalidOperationException("region.morphology canvas must be at most 16384 per axis.");
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("region.morphology maxPixels must be within 1000..500000000.");
        if ((long)source.Width * source.Height > maxPixels)
            throw new InvalidOperationException(
                $"region.morphology.pixelBudgetExceeded: canvas is {source.Width}x{source.Height} ({(long)source.Width * source.Height} px), above maxPixels={maxPixels}.");
        var width = node.GetInt("kernelWidth", 3); var height = node.GetInt("kernelHeight", 3);
        if (width is < 1 or > 255 || height is < 1 or > 255 || width % 2 == 0 || height % 2 == 0)
            throw new InvalidOperationException("Region kernel width and height must be odd integers in 1..255.");
        var op = CoordinateValidation.RequireNonEmpty(node.GetString("operation", "open"), "operation").ToLowerInvariant();
        if (op is not ("erode" or "dilate" or "open" or "close"))
            throw new InvalidOperationException("Unsupported region morphology operation.");
        var unionFirst = node.GetBool("unionFirst", false);
        var emptyPolicy = CoordinateValidation.RequireNonEmpty(node.GetString("emptyPolicy", "empty"), "emptyPolicy").ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail")) throw new InvalidOperationException("region.morphology emptyPolicy must be empty or fail.");
        using var native = JLVisionRegions.ToNative(source);
        using var input = unionFirst ? native.Union1() : native.CopyObj(1, -1);
        using var processed = op switch
        {
            "erode" => input.ErosionRectangle1(width, height), "dilate" => input.DilationRectangle1(width, height),
            "open" => input.OpeningRectangle1(width, height), "close" => input.ClosingRectangle1(width, height),
            _ => throw new InvalidOperationException("Unsupported region morphology operation.")
        };
        using var bounds = new JlRegion(0d, 0d, (double)source.Height - 1, (double)source.Width - 1);
        using var clipped = processed.Intersection(bounds);
        var outputRegion = JLVisionRegions.FromNative(clipped, source.Width, source.Height, cancellationToken)
            .WithMetadata(source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
        var baseResult = RegionNodeHelpers.Result(outputRegion, cancellationToken);
        return ValueTask.FromResult(RegionNodeHelpers.Complete(baseResult, cancellationToken, () =>
        {
            var outCount = baseResult.Summary.TryGetValue("count", out var cs) ? Convert.ToInt32(cs) : 0;
            if (outCount == 0 && emptyPolicy == "fail")
                throw new InvalidOperationException("region.morphology produced an empty region and emptyPolicy=fail.");
            var inputArea = JLVisionRegions.PixelArea(source);
            var outputArea = JLVisionRegions.PixelArea(outputRegion);
            var mappings = RegionNodeHelpers.SourceMappings(outputRegion, source, null, "morphology", cancellationToken);
            var bridgedPairs = RegionNodeHelpers.BridgedPairs(mappings);
            var warnings = bridgedPairs.Count > 0 ? new[] { new { code = "objects-bridged", pairs = bridgedPairs } } : Array.Empty<object>();
            var diag = CoordinateValidation.Diagnostics(Type, ("operation", op), ("kernelWidth", width), ("kernelHeight", height),
                ("unionFirst", unionFirst), ("emptyPolicy", emptyPolicy), ("outputCount", outCount), ("inputObjects", source.Components.Count),
                ("inputArea", inputArea), ("outputArea", outputArea), ("addedPixels", outputArea - inputArea), ("maxPixels", maxPixels),
                ("coordinateSystem", source.CoordinateSystem), ("schemaVersion", source.SchemaVersion), ("sourceRegionId", source.SourceRegionId),
                ("bridgedObjectPairs", bridgedPairs), ("warningCount", warnings.Length));
            var outputs = new Dictionary<string, VisionValue>(baseResult.Outputs)
            {
                ["diagnostics"] = VisionValue.String(diag), ["sourceMappings"] = VisionValue.String(mappings),
                ["warningCount"] = VisionValue.Integer(warnings.Length)
            };
            var summary = new Dictionary<string, object?>(baseResult.Summary)
            {
                ["operation"] = op, ["kernelWidth"] = width, ["kernelHeight"] = height, ["unionFirst"] = unionFirst,
                ["inputArea"] = inputArea, ["outputArea"] = outputArea, ["addedPixels"] = outputArea - inputArea,
                ["bridgedObjectPairs"] = bridgedPairs, ["sourceMappings"] = mappings,
                ["warningCount"] = warnings.Length, ["diagnostics"] = diag
            };
            return baseResult with { Outputs = outputs, Summary = summary };
        }));
    }
}
