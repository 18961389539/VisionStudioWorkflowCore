using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionRegionAnalysisNode : IVisionNodeExecutor
{
    public string Type => "jlvision.regionAnalysis";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "distanceTransform", "distanceTransform", "closestPointTransform", "spatialRelation", "selectRegionSpatial", "findNeighbors", "splitSkeletonLines");
        var source = context.Require<VisionRegion>("region"); using var region = JLVisionRegions.ToNative(source);
        using var outputs = new AdvancedJl.OwnedOutputs(); object details = new { };
        var contours = (IReadOnlyList<VisionContour>)Array.Empty<VisionContour>(); var count = 0;
        var metric = node.GetString("metric", "euclidean"); var foreground = node.GetString("foreground", "true");
        var maxDistance = AdvancedJl.Integer(node, "maxDistance", 2, 0);
        var percent = AdvancedJl.Integer(node, "percent", 50, 0, 100);
        var imagePixelType = "not-applicable";
        int[] indexRange = [];
        if (operation is "distanceTransform" or "closestPointTransform")
        {
            if (operation == "distanceTransform")
            {
                using var distance = region.DistanceTransform(metric, foreground, source.Width, source.Height); outputs["image"] = AdvancedJl.Image(distance);
            }
            else
            {
                using var distance = region.ClosestPointTransform(out var closest, metric, foreground, "absolute", source.Width, source.Height);
                using (closest) using (var rows = closest.VectorFieldToReal(out var columns)) using (columns)
                {
                    outputs["image"] = AdvancedJl.Image(distance); outputs["closestRows"] = AdvancedJl.Image(rows); outputs["closestColumns"] = AdvancedJl.Image(columns);
                }
            }
            imagePixelType = outputs["image"].Require<VisionImage>("image").Mat.Depth() switch
            {
                MatType.CV_32F => "float32", MatType.CV_64F => "float64", MatType.CV_32S => "int32", MatType.CV_8U => "byte", _ => "native-real"
            };
            count = source.Components.Count;
        }
        else if (operation == "splitSkeletonLines")
        {
            region.SplitSkeletonLines(maxDistance, out var br, out var bc, out var er, out var ec);
            using (br) using (bc) using (er) using (ec)
            {
                var begin = AdvancedJl.Points(br, bc); var end = AdvancedJl.Points(er, ec);
                if (begin.Length != end.Length) throw new InvalidOperationException("骨架线段端点数量不一致。");
                contours = begin.Select((p, i) => JlContourCodec.Segment(i, p, end[i])).ToArray();
                count = contours.Count;
            }
            outputs["contours"] = VisionValue.Contours(contours);
        }
        else
        {
            var other = context.Require<VisionRegion>("region2");
            RegionNodeHelpers.ValidateCompatible(source, other, "jlvision.regionAnalysis");
            using var second = JLVisionRegions.ToNative(other);
            JlTuple? indices = null; JlTuple? indices2 = null; JlTuple? relation1 = null; JlTuple? relation2 = null;
            try
            {
                switch (operation)
                {
                    case "findNeighbors": indices = region.FindNeighbors(second, maxDistance, out indices2); break;
                    case "selectRegionSpatial": indices = region.SelectRegionSpatial(second, node.GetString("direction", "left"), out indices2); break;
                    case "spatialRelation": indices = region.SpatialRelation(second, percent, out indices2, out relation1, out relation2); break;
                }
                count = indices!.Length;
                var indexA = AdvancedJl.TupleNumbers(indices).Select(v => (int)v - 1).ToArray();
                var indexB = AdvancedJl.TupleNumbers(indices2!).Select(v => (int)v - 1).ToArray();
                // 原生返回 1 基索引；转成 0 基后必须落在对应区域的真实对象范围内。
                foreach (var index in indexA)
                    if (index < 0 || index >= source.Components.Count)
                        throw new InvalidOperationException(
                            $"jlvision.regionAnalysis.indexOutOfRange: relation references region A object {index}, but A has {source.Components.Count} object(s) (0-based).");
                foreach (var index in indexB)
                    if (index < 0 || index >= other.Components.Count)
                        throw new InvalidOperationException(
                            $"jlvision.regionAnalysis.indexOutOfRange: relation references region B object {index}, but B has {other.Components.Count} object(s) (0-based).");
                details = new
                {
                    schemaVersion = 1, indexBase = 0,
                    indexA,
                    indexB,
                    relationA = relation1 is null ? [] : Enumerable.Range(0, relation1.Length).Select(i => relation1[i].ToString()).ToArray(),
                    relationB = relation2 is null ? [] : Enumerable.Range(0, relation2.Length).Select(i => relation2[i].ToString()).ToArray()
                };
                var referenced = indexA.Concat(indexB).ToArray();
                indexRange = referenced.Length == 0 ? [] : [referenced.Min(), referenced.Max()];
            }
            finally { indices?.Dispose(); indices2?.Dispose(); relation1?.Dispose(); relation2?.Dispose(); }
            outputs["relations"] = VisionValue.String(AdvancedJl.Json(details));
        }
        outputs["count"] = VisionValue.Integer(count); outputs["found"] = VisionValue.Boolean(count > 0);
        var outputContract = operation is "distanceTransform" or "closestPointTransform"
            ? "image" + (operation == "closestPointTransform" ? "+closestRows+closestColumns" : "") + "; relations/contours omitted"
            : operation == "splitSkeletonLines" ? "contours in native segment order; image/relations omitted" : "relations with zero-based indices; image/contours omitted";
        var diagnostics = JsonSerializer.Serialize(new
        {
            node = Type, operation, backend = "jlvision", outputContract,
            coordinateSystem = source.CoordinateSystem, width = source.Width, height = source.Height,
            metric = operation is "distanceTransform" or "closestPointTransform" ? metric : null,
            distanceUnit = operation is "distanceTransform" or "closestPointTransform" ? "px" : null,
            imagePixelType = operation is "distanceTransform" or "closestPointTransform" ? imagePixelType : null,
            invalidValue = operation is "distanceTransform" or "closestPointTransform" ? 0 : (int?)null,
            zeroDistance = operation is "distanceTransform" or "closestPointTransform" ? "selected-domain boundary" : null,
            percent = operation == "spatialRelation" ? percent : (int?)null,
            percentDenominator = operation == "spatialRelation" ? "area of the region A object" : null,
            maxDistance = operation is "findNeighbors" or "splitSkeletonLines" ? maxDistance : (int?)null,
            maxDistanceUnit = operation is "findNeighbors" or "splitSkeletonLines" ? "px" : null,
            indexRange
        });
        outputs["diagnostics"] = VisionValue.String(diagnostics);
        var result = new NodeExecutorResult(outputs, new Dictionary<string, object?>
        {
            ["algorithmBackend"] = "jlvision", ["operator"] = operation, ["outputContract"] = outputContract, ["diagnostics"] = diagnostics
        });
        if (outputs is AdvancedJl.OwnedOutputs owned) owned.Transferred = true;
        return ValueTask.FromResult(result);
    }
}
