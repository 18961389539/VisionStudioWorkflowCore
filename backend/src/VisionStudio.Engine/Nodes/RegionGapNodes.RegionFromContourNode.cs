using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionFromContourNode : IVisionNodeExecutor
{
    public string Type => "region.fromContour";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var contours = context.Require<IReadOnlyList<VisionContour>>("contours");
        var index = node.GetInt("index", 0);
        if (index < 0 || index > 100000) throw new InvalidOperationException("region.fromContour index must be 0..100000.");
        var all = node.GetBool("allContours", false);
        var preserveHierarchy = node.GetBool("preserveHierarchy", false);
        var expand = node.GetInt("expand", 0);
        if (expand is < 0 or > 50) throw new InvalidOperationException("region.fromContour expand must be within 0..50 px.");
        var invert = node.GetBool("invert", false);
        var maxPointsPerContour = node.GetInt("maxPointsPerContour", 100_000);
        if (maxPointsPerContour is < 3 or > 200_000)
            throw new InvalidOperationException("region.fromContour maxPointsPerContour must be within 3..200000.");
        if (contours.Count == 0)
            throw new InvalidOperationException("region.fromContour received an empty contour list; there is no contour to rasterize.");
        if (!all && index >= contours.Count)
            throw new InvalidOperationException($"region.fromContour index {index} is out of range for {contours.Count} contours.");
        const long maxTotalPoints = 200_000;
        long totalPoints = 0;
        for (var i = 0; i < contours.Count; i++)
        {
            var contour = contours[i];
            if (!all && i != index) continue;
            if (contour is null || contour.Points is null || contour.Points.Count < 3)
                throw new InvalidOperationException($"region.fromContour contour {i} must contain at least three points.");
            totalPoints += contour.Points.Count;
            if (totalPoints > maxTotalPoints)
                throw new InvalidOperationException(
                    $"region.fromContour.pointBudgetExceeded: selected contours contain more than {maxTotalPoints} points; simplify the contour set before rasterizing.");
            // 单轮廓预算独立于总量预算：单条超限在光栅化、自交扫描前稳定拒绝，避免一条超大轮廓拖垮后续阶段。
            if (contour.Points.Count > maxPointsPerContour)
                throw new InvalidOperationException(
                    $"region.fromContour.contourPointBudgetExceeded: contour {i} has {contour.Points.Count} points, above maxPointsPerContour={maxPointsPerContour}; simplify the contour before rasterizing.");
            for (var p = 0; p < contour.Points.Count; p++)
            {
                var point = contour.Points[p];
                if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                    throw new InvalidOperationException($"region.fromContour contour {i} point {p} is not finite.");
            }
            ValidateNoSelfIntersection(contour.Points, i, cancellationToken);
        }

        var selected = new List<(int SourceIndex, VisionContour Contour)>();
        if (all)
        {
            for (var i = 0; i < contours.Count; i++)
            {
                // Hierarchy mode fills only exteriors; holes stay background. Flat mode fills every contour.
                if (preserveHierarchy && contours[i].IsHole) continue;
                selected.Add((i, contours[i]));
            }
        }
        else selected.Add((index, contours[index]));
        if (selected.Count == 0)
            throw new InvalidOperationException("region.fromContour selected no fillable outer contours.");

        // 画布：优先用接入的图像尺寸（保证区域坐标与图像对齐），否则按轮廓包围盒外扩
        int width; int height;
        var canvasSource = "contour-bounds";
        if (context.TryGetValue("image", out var imageValue) && imageValue.Type == VisionDataType.Image)
        {
            var image = imageValue.Require<IVisionImage>("image");
            width = image.Width; height = image.Height; canvasSource = "image";
        }
        else
        {
            var maxX = selected.Max(c => c.Contour.Points.Max(p => p.X));
            var maxY = selected.Max(c => c.Contour.Points.Max(p => p.Y));
            if (!double.IsFinite(maxX) || !double.IsFinite(maxY) || maxX < 0 || maxY < 0 || maxX > 32000 || maxY > 32000)
                throw new InvalidOperationException("region.fromContour needs an image port for contours that are negative or larger than 32000 px.");
            width = Math.Max(1, (int)Math.Ceiling(maxX) + 1);
            height = Math.Max(1, (int)Math.Ceiling(maxY) + 1);
        }

        var mask = RegionRasterAlgorithms.FromContours(selected.Select(item => item.Contour).ToArray(), width, height, expand, invert, cancellationToken);
        try
        {
            var region = RegionGapMath.RegionFromMask(mask, cancellationToken);
            var area = RegionGapMath.RegionArea(region);
            var image = VisionImage.Own(mask.Clone());
            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", region.Components.Count > 0),
                    ("count", region.Components.Count), ("area", area), ("width", width), ("height", height),
                    ("canvasSource", canvasSource), ("selectedContourCount", selected.Count),
                    ("selectedContourIndices", selected.Select(item => item.SourceIndex).ToArray()),
                    ("allContours", all), ("allContoursOverridesIndex", all), ("preserveHierarchy", preserveHierarchy),
                    ("expand", expand), ("invert", invert));
                var sourceMappings = JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    contours = selected.Select(item => new { sourceIndex = item.SourceIndex, isHole = item.Contour.IsHole, parentIndex = item.Contour.ParentIndex }).ToArray()
                });
                return new NodeExecutorResult(
                    new Dictionary<string, VisionValue>
                    {
                        ["region"] = VisionValue.Region(region), ["image"] = VisionValue.Image(image),
                        ["found"] = VisionValue.Boolean(region.Components.Count > 0),
                        ["count"] = VisionValue.Integer(region.Components.Count), ["area"] = VisionValue.Integer(area),
                        ["sourceMappings"] = VisionValue.String(sourceMappings),
                        ["diagnostics"] = VisionValue.String(diagnostics)
                    },
                    new Dictionary<string, object?>
                    {
                        ["found"] = region.Components.Count > 0, ["count"] = region.Components.Count, ["area"] = area,
                        ["width"] = width, ["height"] = height, ["canvasSource"] = canvasSource,
                        ["selectedContourCount"] = selected.Count, ["allContours"] = all,
                        ["preserveHierarchy"] = preserveHierarchy, ["expand"] = expand,
                        ["invert"] = invert, ["sourceMappings"] = sourceMappings,
                        ["unit"] = "px", ["algorithmBackend"] = "managed",
                        ["diagnostics"] = diagnostics
                    });
            }, cancellationToken));
        }
        finally
        {
            mask.Dispose();
        }
    }

    private static void ValidateNoSelfIntersection(IReadOnlyList<VisionPoint2D> points, int contourIndex, CancellationToken cancellationToken)
    {
        // 相邻边共享端点属于正常拓扑。按边包围盒的 minX 排序做扫描线，
        // 只比较 X 区间重叠的边，避免对大轮廓做无条件 O(n²) 两两比较。
        if (RegionGapMath.FindSelfIntersection(points, cancellationToken) is { } pair)
            throw new InvalidOperationException($"region.fromContour contour {contourIndex} self-intersects at edges {pair.First} and {pair.Second}.");
    }
}
