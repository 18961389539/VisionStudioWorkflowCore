using System.Text.Json;
using System.Runtime.InteropServices;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal static class RegionShapeProcessing
{
    public static NodeExecutorResult Result(VisionRegion region, int width, int height, CancellationToken token)
    {
        var result = RegionNodeHelpers.Result(region, token);
        return result with { Summary = new Dictionary<string, object?>(result.Summary) { ["algorithmBackend"] = "jlvision" } };
    }

    public static NodeExecutorResult Result(JlRegion native, int width, int height, CancellationToken token)
    {
        var result = RegionNodeHelpers.Result(JLVisionRegions.FromNative(native, width, height, token), token);
        return result with { Summary = new Dictionary<string, object?>(result.Summary) { ["algorithmBackend"] = "jlvision" } };
    }
    public static NodeExecutorResult Execute(string nodeType, NodeExecutionContext context, NodeDefinition node, string operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (operation is not ("hull" or "boundary" or "skeleton"))
            throw new InvalidOperationException($"{nodeType} unsupported region-shape operation '{operation}'.");
        var mode = operation == "boundary" ? node.GetString("boundaryMode", "inner").Trim().ToLowerInvariant() : null;
        if (operation == "boundary" && mode is not ("inner" or "outer"))
            throw new InvalidOperationException($"{nodeType} boundaryMode must be inner or outer.");
        var source = context.Require<VisionRegion>("region");
        if (source.Width < 1 || source.Height < 1)
            throw new InvalidOperationException($"{nodeType} requires a non-empty region canvas.");
        if (source.Width > 16384 || source.Height > 16384 || (long)source.Width * source.Height > 64_000_000)
            throw new InvalidOperationException($"{nodeType} region canvas must be at most 16384 per axis and 64000000 pixels.");
        if (source.Components.Count > 100_000)
            throw new InvalidOperationException($"{nodeType} refuses more than 100000 region objects.");
        // Reject runs that escape the canvas — corrupted upstream regions.
        foreach (var component in source.Components)
        {
            token.ThrowIfCancellationRequested();
            var runIndex = 0;
            foreach (var run in component.Runs)
            {
                if ((runIndex++ & 1023) == 0) token.ThrowIfCancellationRequested();
                if (run.Row < 0 || run.Row >= source.Height || run.StartColumn < 0 || run.EndColumn >= source.Width || run.StartColumn > run.EndColumn)
                    throw new InvalidOperationException($"{nodeType} region runs must lie inside the canvas with startColumn <= endColumn.");
            }
        }
        var unionFirst = node.GetBool("unionFirst", false);
        var inputObjectCount = source.Components.Count;
        var inputPixelArea = JLVisionRegions.PixelArea(source);
        var maxHullPoints = node.GetInt("maxHullPoints", 2_000_000);
        if (maxHullPoints is < 1000 or > 100_000_000)
            throw new InvalidOperationException("region.convexHull maxHullPoints must be within 1000..100000000.");
        if (operation == "hull" && inputPixelArea > maxHullPoints)
            throw new InvalidOperationException(
                $"region.convexHull.pointBudgetExceeded: stage=hull candidateBound={inputPixelArea:0} inputPixels, above maxHullPoints={maxHullPoints}. Simplify the region before computing its hull.");
        var skeletonObjectsBefore = operation == "skeleton" ? source.Components.Count : 0;
        using var native = JLVisionRegions.ToNative(source);
        using var input = unionFirst ? native.Union1() : native.CopyObj(1, -1);
        using var inputFilled = operation == "hull" ? input.FillUp() : null;
        var inputFilledArea = inputFilled is null ? 0d : inputFilled.AreaCenter(out double _, out double _);
        using var processed = operation switch { "hull" => input.ShapeTrans("convex"), "boundary" => input.Boundary(mode!), _ => input.Skeleton() };
        using var bounds = new JlRegion(0d, 0d, (double)source.Height - 1, (double)source.Width - 1);
        using var clipped = processed.Intersection(bounds);
        var shapeRegion = JLVisionRegions.FromNative(clipped, source.Width, source.Height, token)
            .WithMetadata(source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
        var beforeMetrics = RegionShapeMetrics.Compute(shapeRegion, operation, token);
        var pruneLength = operation == "skeleton" ? node.GetInt("pruneLength", 0) : 0;
        if (pruneLength is < 0 or > 255) throw new InvalidOperationException("region.skeleton pruneLength must be within 0..255 pixels.");
        var prunedPixels = 0L;
        if (operation == "skeleton" && pruneLength > 0)
        {
            var pruned = RegionSkeletonPruner.Apply(shapeRegion, pruneLength, token);
            prunedPixels = Math.Max(0, (long)beforeMetrics.Length - (long)RegionShapeMetrics.Compute(pruned, operation, token).Length);
            shapeRegion = pruned;
        }
        var result = Result(shapeRegion, source.Width, source.Height, token);
        return RegionNodeHelpers.Complete(result, token, () =>
        {
            var region = result.Outputs["region"].Require<VisionRegion>("region");
            var metrics = RegionShapeMetrics.Compute(region, operation, token);
            var outputPixelArea = JLVisionRegions.PixelArea(region);
            var areaRatio = inputPixelArea > 0 ? (double)outputPixelArea / inputPixelArea : 0d;
            var area = result.Outputs.TryGetValue("area", out var areaValue) ? areaValue.Value : null;
            var count = result.Outputs.TryGetValue("count", out var countValue) ? countValue.Value : null;
            var found = result.Outputs.TryGetValue("found", out var foundValue) && foundValue.Value is true;
            var mappings = RegionNodeHelpers.SourceMappings(region, source, null, operation, token);
            var bridgedPairs = RegionNodeHelpers.BridgedPairs(mappings);
            var warningCount = bridgedPairs.Count > 0 ? 1 : 0;
            var addedArea = operation == "hull" ? Math.Max(0d, outputPixelArea - inputPixelArea) : 0d;
            var holeFilledArea = operation == "hull" ? Math.Max(0d, inputFilledArea - inputPixelArea) : 0d;
            var concavityFilledArea = operation == "hull" ? Math.Max(0d, addedArea - holeFilledArea) : 0d;
            var geometricLength = operation == "boundary" ? RegionShapeMetrics.Compute(region, "hull", token).Length : 0d;
            var touchedSides = operation == "boundary" && mode == "outer" ? RegionShapeMetrics.CanvasTouch(source) : Array.Empty<string>();
            var missingOutsidePixels = operation == "boundary" && mode == "outer" ? RegionShapeMetrics.MissingOutsidePixels(source, touchedSides) : 0;
            var boundaryWarnings = new List<object>();
            if (touchedSides.Length > 0) boundaryWarnings.Add(new { code = "outer-boundary-clipped", sides = touchedSides, missingOutsidePixels });
            if (operation == "boundary" && mode == "outer" && inputPixelArea >= (double)source.Width * source.Height)
                boundaryWarnings.Add(new { code = "full-canvas-boundary-incomplete", message = "No background pixels exist outside a full-canvas region." });
            warningCount += boundaryWarnings.Count;
            var skeletonObjectsAfter = operation == "skeleton" ? region.Components.Count : 0;
            // “被完全删掉的对象数”：剪枝后净减少的对象数（下界口径）。剪枝把细支路整条吃掉时
            // 对象会消失，但也可能把一条对象劈成两条，因此这里报净值并在 diagnostics 里注明口径。
            var skeletonObjectsRemoved = operation == "skeleton" ? Math.Max(0, skeletonObjectsBefore - skeletonObjectsAfter) : 0;
            var prunedToEmpty = operation == "skeleton" && skeletonObjectsBefore > 0 && region.Components.Count == 0;
            if (prunedToEmpty)
            {
                warningCount++;
                boundaryWarnings.Add(new { code = "skeleton-pruned-to-empty", message = $"pruneLength={pruneLength} removed every skeleton object ({skeletonObjectsBefore} before pruning)." });
            }
            var diag = CoordinateValidation.Diagnostics(nodeType, new (string Key, object? Value)[]
            {
                ("operation", operation), ("boundaryMode", mode), ("unionFirst", unionFirst),
                ("width", source.Width), ("height", source.Height),
                ("inputObjectCount", inputObjectCount), ("inputPixelArea", inputPixelArea),
                ("outputPixelArea", outputPixelArea), ("areaRatio", areaRatio),
                ("area", area), ("count", count), ("found", found),
                ("length", metrics.Length), ("endpoints", metrics.Endpoints), ("junctions", metrics.Junctions),
                ("vertexCount", metrics.VertexCount), ("emptyInput", inputPixelArea <= 0),
                ("pruneLength", pruneLength), ("prunedPixels", prunedPixels),
                ("skeletonObjectsBefore", skeletonObjectsBefore), ("skeletonObjectsAfter", skeletonObjectsAfter),
                ("skeletonObjectsRemoved", skeletonObjectsRemoved),
                ("skeletonObjectsRemovedDefinition", operation == "skeleton" ? "net object count decrease after pruning; objects split by pruning are not counted as removed" : null),
                ("prunedToEmpty", prunedToEmpty),
                ("skeletonPixelsBeforePrune", beforeMetrics.Length), ("skeletonPixelsAfterPrune", metrics.Length),
                ("endpointsBeforePrune", beforeMetrics.Endpoints), ("endpointsAfterPrune", metrics.Endpoints),
                ("junctionsBeforePrune", beforeMetrics.Junctions), ("junctionsAfterPrune", metrics.Junctions),
                ("hullPointBudget", operation == "hull" ? maxHullPoints : null),
                ("hullCandidateBound", operation == "hull" ? inputPixelArea : null),
                ("boundaryNeighborhood", operation == "boundary" ? "4-connected edge pixels of the raster; canvas edge counts as boundary" : null),
                ("bridgedObjectPairs", bridgedPairs), ("warningCount", warningCount),
                ("addedArea", addedArea), ("holeFilledArea", holeFilledArea), ("concavityFilledArea", concavityFilledArea),
                ("geometricLength", geometricLength), ("touchedCanvasSides", touchedSides),
                ("missingOutsidePixels", missingOutsidePixels), ("boundaryWarnings", boundaryWarnings)
            });
            var outputs = new Dictionary<string, VisionValue>(result.Outputs)
            {
                ["length"] = VisionValue.Double(metrics.Length),
                ["endpoints"] = VisionValue.Integer(metrics.Endpoints),
                ["junctions"] = VisionValue.Integer(metrics.Junctions),
                ["vertexCount"] = VisionValue.Integer(metrics.VertexCount),
                ["sourceMappings"] = VisionValue.String(mappings),
                ["addedArea"] = VisionValue.Double(addedArea),
                ["holeFilledArea"] = VisionValue.Double(holeFilledArea),
                ["concavityFilledArea"] = VisionValue.Double(concavityFilledArea),
                ["geometricLength"] = VisionValue.Double(geometricLength),
                ["warningCount"] = VisionValue.Integer(warningCount),
                ["diagnostics"] = VisionValue.String(diag)
            };
            var summary = new Dictionary<string, object?>(result.Summary)
            {
                ["operation"] = operation, ["boundaryMode"] = mode, ["unionFirst"] = unionFirst,
                ["inputObjectCount"] = inputObjectCount, ["inputPixelArea"] = inputPixelArea,
                ["outputPixelArea"] = outputPixelArea, ["areaRatio"] = areaRatio,
                ["length"] = metrics.Length, ["endpoints"] = metrics.Endpoints,
                ["junctions"] = metrics.Junctions, ["vertexCount"] = metrics.VertexCount,
                ["emptyInput"] = inputPixelArea <= 0, ["pruneLength"] = pruneLength, ["prunedPixels"] = prunedPixels,
                ["skeletonObjectsBefore"] = skeletonObjectsBefore, ["skeletonObjectsAfter"] = skeletonObjectsAfter,
                ["skeletonObjectsRemoved"] = skeletonObjectsRemoved,
                ["skeletonPixelsBeforePrune"] = beforeMetrics.Length, ["skeletonPixelsAfterPrune"] = metrics.Length,
                ["endpointsBeforePrune"] = beforeMetrics.Endpoints, ["endpointsAfterPrune"] = metrics.Endpoints,
                ["junctionsBeforePrune"] = beforeMetrics.Junctions, ["junctionsAfterPrune"] = metrics.Junctions,
                ["bridgedObjectPairs"] = bridgedPairs, ["sourceMappings"] = mappings,
                ["addedArea"] = addedArea, ["holeFilledArea"] = holeFilledArea, ["concavityFilledArea"] = concavityFilledArea,
                ["geometricLength"] = geometricLength, ["touchedCanvasSides"] = touchedSides,
                ["missingOutsidePixels"] = missingOutsidePixels, ["boundaryWarnings"] = boundaryWarnings,
                ["warningCount"] = warningCount, ["diagnostics"] = diag
            };
            return result with { Outputs = outputs, Summary = summary };
        });
    }
}

internal static class RegionSkeletonPruner
{
    public static VisionRegion Apply(VisionRegion source, int maxLength, CancellationToken token)
    {
        using var mask = JLVisionRegions.Mask(source);
        var height = mask.Height;
        var width = mask.Width;
        for (var iteration = 0; iteration < maxLength; iteration++)
        {
            token.ThrowIfCancellationRequested();
            var endpoints = new List<Point>();
            for (var y = 0; y < height; y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                for (var x = 0; x < width; x++)
                {
                    if (mask.At<byte>(y, x) == 0) continue;
                    var neighbours = 0;
                    for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        var nx = x + dx; var ny = y + dy;
                        if ((uint)nx < (uint)width && (uint)ny < (uint)height && mask.At<byte>(ny, nx) != 0) neighbours++;
                    }
                    if (neighbours == 1) endpoints.Add(new Point(x, y));
                }
            }
            if (endpoints.Count == 0) break;
            foreach (var point in endpoints) mask.Set<byte>(point.Y, point.X, 0);
        }
        var (components, _) = RegionFromMaskNode.BuildComponents(mask, token);
        return new VisionRegion(source.Width, source.Height, components, source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
    }
}

internal static class RegionShapeMetrics
{
    internal static string[] CanvasTouch(VisionRegion region)
    {
        var sides = new List<string>();
        if (region.Components.Any(c => c.Runs.Any(r => r.Row == 0))) sides.Add("top");
        if (region.Components.Any(c => c.Runs.Any(r => r.Row == region.Height - 1))) sides.Add("bottom");
        if (region.Components.Any(c => c.Runs.Any(r => r.StartColumn == 0))) sides.Add("left");
        if (region.Components.Any(c => c.Runs.Any(r => r.EndColumn == region.Width - 1))) sides.Add("right");
        return sides.ToArray();
    }

    internal static int MissingOutsidePixels(VisionRegion region, string[] sides)
    {
        // 只统计"贴边区域像素缺失的画布外邻居"，不是整条画布边长：
        // 顶/底边按行程长度累加，左/右边每行最多一个边界像素。
        var top = sides.Contains("top"); var bottom = sides.Contains("bottom");
        var left = sides.Contains("left"); var right = sides.Contains("right");
        long count = 0;
        foreach (var component in region.Components)
        foreach (var run in component.Runs)
        {
            var length = run.EndColumn - run.StartColumn + 1;
            if (top && run.Row == 0) count += length;
            if (bottom && run.Row == region.Height - 1) count += length;
            if (left && run.StartColumn == 0) count++;
            if (right && run.EndColumn == region.Width - 1) count++;
        }
        return (int)Math.Min(int.MaxValue, count);
    }

    public readonly record struct Metrics(double Length, long Endpoints, long Junctions, long VertexCount);

    public static Metrics Compute(VisionRegion region, string operation, CancellationToken token)
    {
        var pixelArea = JLVisionRegions.PixelArea(region);
        if (region.Components.Count == 0 || pixelArea <= 0)
            return new Metrics(0, 0, 0, 0);

        if (operation == "boundary")
            return new Metrics(pixelArea, 0, 0, 0);

        using var mask = JLVisionRegions.Mask(region);
        if (operation == "skeleton")
        {
            CountTopology(mask, out var endpoints, out var junctions, token);
            return new Metrics(pixelArea, endpoints, junctions, 0);
        }

        // convex hull: JLVision contour extraction, then plain polygon metrics.
        JLVisionOperators.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        long vertices = 0;
        double perimeter = 0;
        foreach (var contour in contours)
        {
            token.ThrowIfCancellationRequested();
            if (contour.Length < 1) continue;
            vertices += contour.Length;
            for (var i = 0; i < contour.Length; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                var next = contour[(i + 1) % contour.Length];
                perimeter += MeasurementMath.Hypot(next.X - contour[i].X, next.Y - contour[i].Y);
            }
        }
        return new Metrics(perimeter, 0, 0, vertices);
    }

    static void CountTopology(Mat mask, out long endpoints, out long junctions, CancellationToken token)
    {
        endpoints = 0; junctions = 0;
        if (mask.Empty() || mask.Type() != MatType.CV_8UC1) return;
        var w = mask.Width; var h = mask.Height;
        byte At(int y, int x)
        {
            if ((uint)x >= (uint)w || (uint)y >= (uint)h) return 0;
            return mask.At<byte>(y, x);
        }
        for (var y = 0; y < h; y++)
        {
            if ((y & 31) == 0) token.ThrowIfCancellationRequested();
            for (var x = 0; x < w; x++)
            {
                if (At(y, x) == 0) continue;
                var n = 0;
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    if (At(y + dy, x + dx) != 0) n++;
                }
                if (n == 1) endpoints++;
                else if (n >= 3) junctions++;
            }
        }
    }
}
