using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal static class PixelAffine
{
    public static VisionTransform2D Read(NodeExecutionContext context)
    {
        var t = context.Require<VisionTransform2D>("transform");
        var determinant = t.H00 * t.H11 - t.H01 * t.H10;
        if (t.SourceUnit != "px" || t.TargetUnit != "px" || t.Matrix.Any(v => !double.IsFinite(v)) ||
            Math.Abs(t.H20) > 1e-12 || Math.Abs(t.H21) > 1e-12 || Math.Abs(t.H22 - 1) > 1e-12 ||
            !double.IsFinite(determinant) || Math.Abs(determinant) < 1e-12)
            throw new InvalidOperationException("A finite nonsingular affine transform from px to px is required.");
        return t;
    }

    public static (int Width, int Height) Size(NodeDefinition node, int width, int height)
    {
        var w = node.GetInt("width", 0); var h = node.GetInt("height", 0);
        if (w == 0) w = width;
        if (h == 0) h = height;
        if (w is < 1 or > 16384 || h is < 1 or > 16384 || (long)w * h > 64_000_000)
            throw new InvalidOperationException("Output size must be 1..16384 per axis and at most 64000000 pixels.");
        return (w, h);
    }

    public static JlHomMat2D Native(VisionTransform2D t)
    {
        // Public matrices use x/y pixel centres. JLVision uses row/column pixel corners.
        using var values = new JlTuple(new[] { t.H11, t.H10, t.H12 + .5 * (1 - t.H11 - t.H10),
            t.H01, t.H00, t.H02 + .5 * (1 - t.H01 - t.H00) });
        return new(values);
    }

    public static VisionRegion Transform(VisionRegion source, VisionTransform2D t, int width, int height, CancellationToken token)
        => TransformWithStats(source, t, width, height, token).Region;

    public static (VisionRegion Region, int ObjectsBeforeClip, long AreaBeforeClip, int RemovedEmptyObjects) TransformWithStats(
        VisionRegion source, VisionTransform2D t, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Components.Count == 0) return (new(width, height, []), 0, 0, 0);
        using var native = JLVisionRegions.ToNative(source);
        var matrix = Native(t);
        using var matrixData = matrix.RawData;
        using var transformed = native.AffineTransRegion(matrix, "nearest_neighbor");
        var beforeCount = transformed.CountObj();
        var beforeArea = (long)Math.Round((double)transformed.AreaCenter(out double _, out double _));
        using var bounds = new JlRegion(0d, 0d, (double)height - 1, (double)width - 1);
        using var clipped = transformed.Intersection(bounds);
        var region = JLVisionRegions.FromNative(clipped, width, height, token)
            .WithMetadata(source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
        return (region, beforeCount, beforeArea, Math.Max(0, beforeCount - region.Components.Count));
    }
}
internal sealed record RegionObjectProperties(int Index, double Area, VisionPoint2D Center, double Orientation,
    double Perimeter, double Circularity, double Rectangularity, VisionRectangle2D Rectangle, VisionCircle Circle,
    string? SourceRegionId, bool GeometryValid = true, string? InvalidFields = null);
internal static class RegionMeasurements
{
    public static IReadOnlyList<RegionObjectProperties> Read(VisionRegion source, CancellationToken token)
    {
        var result = new List<RegionObjectProperties>();
        using var native = JLVisionRegions.ToNative(source);
        for (var i = 0; i < source.Components.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            using var item = native.SelectObj(i + 1);
            var area = item.AreaCenter(out double row, out double col);
            item.SmallestRectangle1(out int top, out int left, out int bottom, out int right);
            // DetectionList consumers use Circle's centre for flow.forEach.center/x/y.
            // Centre the enclosing circle at the pixel centroid rather than at the
            // smallest-circle centre, which differs for asymmetric regions.
            var radius = Math.Sqrt(source.Components[i].Runs.Max(run =>
                Math.Max(Math.Pow(run.StartColumn - col, 2), Math.Pow(run.EndColumn - col, 2)) + Math.Pow(run.Row - row, 2)));
            using var orientation = item.OrientationRegion(); using var perimeter = item.Contlength();
            using var circularity = item.Circularity(); using var rectangularity = item.Rectangularity();
            var orientationDeg = -orientation.D * 180 / Math.PI;
            // 单个退化对象不能让整个 propertiesJson 变成 NaN（System.Text.Json 会直接抛错）。
            // 保留面积与索引，逐对象标记哪些几何量无效，并把无效值归零。
            var invalid = new List<string>(6);
            if (!double.IsFinite(area) || area < 0) invalid.Add("area");
            if (!double.IsFinite(row) || !double.IsFinite(col)) invalid.Add("center");
            if (!double.IsFinite(orientationDeg)) invalid.Add("orientation");
            if (!double.IsFinite(perimeter.D) || perimeter.D < 0) invalid.Add("perimeter");
            if (!double.IsFinite(circularity.D)) invalid.Add("circularity");
            if (!double.IsFinite(rectangularity.D)) invalid.Add("rectangularity");
            if (!double.IsFinite(radius) || radius < 0) invalid.Add("circle");
            static double FiniteOrZero(double value) => double.IsFinite(value) ? value : 0;
            result.Add(new(i, double.IsFinite(area) && area >= 0 ? area : 0,
                new(FiniteOrZero(col), FiniteOrZero(row)), FiniteOrZero(orientationDeg),
                FiniteOrZero(perimeter.D), FiniteOrZero(circularity.D), FiniteOrZero(rectangularity.D),
                new(left, top, right - left + 1, bottom - top + 1),
                new(FiniteOrZero(col), FiniteOrZero(row), FiniteOrZero(radius)), source.SourceRegionId,
                invalid.Count == 0, invalid.Count == 0 ? null : string.Join(",", invalid)));
        }
        return result;
    }
}
