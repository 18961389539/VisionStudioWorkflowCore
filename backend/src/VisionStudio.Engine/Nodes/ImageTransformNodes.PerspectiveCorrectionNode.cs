using System.Globalization;
using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using JLVisionLib;

namespace VisionStudio.Engine.Nodes;

public sealed class PerspectiveCorrectionNode : IVisionNodeExecutor
{
    public string Type => "image.perspective";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var image = ctx.Source;
        if (image.Width < 1 || image.Height < 1) throw new InvalidOperationException("image.perspective requires a non-empty image.");
        var source = image.Mat;
        double[] cornerDefaults = [0, 0, 100, 0, 100, 100, 0, 100];
        var points = Enumerable.Range(1, 4).Select(i => new Point2f(
            (float)node.GetDouble($"x{i}", cornerDefaults[(i - 1) * 2]),
            (float)node.GetDouble($"y{i}", cornerDefaults[(i - 1) * 2 + 1]))).ToArray();
        if (points.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y))) throw new InvalidOperationException("Four finite source corner points (x1,y1 through x4,y4) are required in top-left, top-right, bottom-right, bottom-left order.");

        var cornerOrderMode = node.GetString("cornerOrderMode", "strict").Trim().ToLowerInvariant();
        if (cornerOrderMode is not ("strict" or "autoorder"))
            throw new InvalidOperationException("image.perspective cornerOrderMode must be strict or autoOrder.");
        if (cornerOrderMode == "autoorder")
            points = OrderQuadrilateralCorners(points);

        for (var edge = 0; edge < 4; edge++)
        {
            var a = points[edge]; var b = points[(edge + 1) % 4];
            if (Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) < 1e-6)
                throw new InvalidOperationException($"Perspective source edge {edge + 1} is degenerate; corners {edge + 1} and {(edge + 1) % 4 + 1} coincide.");
        }
        if (HasCollinearTriplet(points))
            throw new InvalidOperationException("Perspective source corners are collinear or near-collinear; three corners lie on a line.");
        if (SegmentsIntersect(points[0], points[1], points[2], points[3]) || SegmentsIntersect(points[1], points[2], points[3], points[0]))
            throw new InvalidOperationException("Perspective source corners self-intersect; reorder them around the perimeter as top-left, top-right, bottom-right, bottom-left.");
        var area = Math.Abs(JLVisionOperators.ContourArea(points, oriented: false));
        if (area < 1) throw new InvalidOperationException("Perspective source corners must enclose a non-degenerate quadrilateral; three corners are collinear or the area is too small.");
        if (!JLVisionOperators.IsContourConvex(points)) throw new InvalidOperationException("Perspective source corners must form a convex quadrilateral in perimeter order.");

        static double EdgeLength(Point2f a, Point2f b)
        {
            var dx = (double)a.X - b.X; var dy = (double)a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        double[] edgeLengths =
        [
            EdgeLength(points[0], points[1]),
            EdgeLength(points[1], points[2]),
            EdgeLength(points[2], points[3]),
            EdgeLength(points[3], points[0])
        ];
        var minEdge = edgeLengths.Min();
        var maxEdge = edgeLengths.Max();
        var perspectiveSkewRatio = minEdge > 1e-9 ? maxEdge / minEdge : double.PositiveInfinity;
        var maxPerspectiveRatio = node.GetDouble("maxPerspectiveRatio", 0);
        if (!double.IsFinite(maxPerspectiveRatio) || maxPerspectiveRatio < 0)
            throw new InvalidOperationException("image.perspective maxPerspectiveRatio must be finite and >= 0.");
        if (maxPerspectiveRatio > 0 && perspectiveSkewRatio > maxPerspectiveRatio)
            throw new InvalidOperationException(
                $"image.perspective.excessiveDistortion: edge ratio {perspectiveSkewRatio:0.##} exceeds maxPerspectiveRatio={maxPerspectiveRatio:0.##}.");

        var outsideCorners = points.Count(point => point.X < 0 || point.Y < 0 || point.X > image.Width - 1 || point.Y > image.Height - 1);
        var maxOutside = points.Max(point => Math.Max(0, Math.Max(-point.X, Math.Max(-point.Y, Math.Max(point.X - (image.Width - 1), point.Y - (image.Height - 1))))));
        var width = node.GetInt("width", 0); var height = node.GetInt("height", 0);
        var autoWidth = width == 0; var autoHeight = height == 0;
        var method = node.GetString("interpolation", "linear").Trim().ToLowerInvariant();
        var interpolation = method switch
        {
            "nearest" => InterpolationFlags.Nearest,
            "linear" => InterpolationFlags.Linear,
            "cubic" => InterpolationFlags.Cubic,
            _ => throw new InvalidOperationException("Perspective interpolation must be nearest, linear, or cubic.")
        };
        if (autoWidth) width = (int)Math.Round((EdgeLength(points[0], points[1]) + EdgeLength(points[3], points[2])) / 2) + 1;
        if (autoHeight) height = (int)Math.Round((EdgeLength(points[0], points[3]) + EdgeLength(points[1], points[2])) / 2) + 1;
        if (width < 2 || height < 2 || width > 16384 || height > 16384) throw new InvalidOperationException("Perspective output width and height must be between 2 and 16384; a one-pixel axis makes the target quadrilateral degenerate. Automatic size derives from the quadrilateral edges; set width/height explicitly if the edges exceed 16383 px.");

        var maxOutputPixels = ProtocolFraming.RequireRange(node.GetInt("maxOutputPixels", 64_000_000), 1000, 500_000_000, "image.perspective maxOutputPixels");
        var outputPixels = (long)width * height;
        if (outputPixels > maxOutputPixels)
            throw new InvalidOperationException(
                $"image.perspective.pixelBudgetExceeded: {width}x{height} needs {outputPixels} pixels, above maxOutputPixels={maxOutputPixels}.");

        Point2f[] target = [new(0, 0), new(width - 1, 0), new(width - 1, height - 1), new(0, height - 1)];
        using var matrix = JLVisionOperators.GetPerspectiveTransform(points, target);
        var homography = new[]
        {
            matrix.At<double>(0, 0), matrix.At<double>(0, 1), matrix.At<double>(0, 2),
            matrix.At<double>(1, 0), matrix.At<double>(1, 1), matrix.At<double>(1, 2),
            matrix.At<double>(2, 0), matrix.At<double>(2, 1), matrix.At<double>(2, 2)
        };
        var homographyJson = System.Text.Json.JsonSerializer.Serialize(homography);
        var reprojectionErrorPx = ComputeHomographyReprojectionError(homography, points, target);

        var calibrationAssetId = node.GetString("calibrationAssetId", "").Trim();
        if (calibrationAssetId.Length == 0 && image.Metadata.TryGetValue("calibrationAssetId", out var metaAsset))
            calibrationAssetId = metaAsset;
        var calibrationVersion = node.GetString("calibrationVersion", "").Trim();
        if (calibrationVersion.Length == 0 && image.Metadata.TryGetValue("calibrationVersion", out var metaVer))
            calibrationVersion = metaVer;
        if (calibrationVersion.Length == 0) calibrationVersion = "unversioned";

        // 源图有效区域的像 ∩ 输出画布：源角点在图外时，输出里由画布外像素填充的部分不能标为有效。
        var validRegion = BuildPerspectiveValidRegion(homography, image.Width, image.Height, width, height, outsideCorners, cancellationToken);
        var validMaskMat = RasterizeValidRegion(validRegion, width, height);
        var validMaskImg = VisionImage.Own(validMaskMat);
        var output = ImageTransformOutput.Create(mat => JLVisionOperators.WarpPerspective(source, mat, matrix, new Size(width, height), interpolation, BorderTypes.Constant, Scalar.All(0)));
        try
        {
            JLVisionOperators.MinMax(output, out double minIntensity, out double maxIntensity);
            var meanIntensity = JLVisionOperators.Mean(output);
            cancellationToken.ThrowIfCancellationRequested();
            var outImg = VisionImage.Own(output);
            outImg.InheritMetadataFrom(image);
            var meta = new Dictionary<string, string>(outImg.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["calibrationVersion"] = calibrationVersion
            };
            if (calibrationAssetId.Length > 0) meta["calibrationAssetId"] = calibrationAssetId;
            outImg.SetMetadata(meta);

            var warnings = outsideCorners > 0 ? new[] { "source-corners-outside-image" } : Array.Empty<string>();
            var diag = CoordinateValidation.Diagnostics(Type,
                ("inputWidth", image.Width), ("inputHeight", image.Height), ("width", width), ("height", height), ("autoWidth", autoWidth), ("autoHeight", autoHeight),
                ("cornerOrderMode", cornerOrderMode), ("sourceArea", area), ("convex", true), ("outsideCorners", outsideCorners), ("maxOutsidePixels", maxOutside),
                ("perspectiveSkewRatio", perspectiveSkewRatio), ("maxPerspectiveRatio", maxPerspectiveRatio),
                ("reprojectionErrorPx", reprojectionErrorPx),
                ("calibrationAssetId", calibrationAssetId), ("calibrationVersion", calibrationVersion),
                ("roundingRule", "auto size = round(mean opposite edge length)+1; explicit size used as-is"),
                ("mappingDirection", "source image -> rectified output"), ("homographyRowMajor", homography),
                ("validRegionRule", outsideCorners == 0
                    ? "source image corners all inside; the valid region is the full output"
                    : "projected source-image rectangle intersected with the output canvas"),
                ("meanIntensity", meanIntensity), ("minIntensity", minIntensity), ("maxIntensity", maxIntensity), ("interpolation", method));
            return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(outImg),
                    ["meanIntensity"] = VisionValue.Double(meanIntensity),
                    ["minIntensity"] = VisionValue.Double(minIntensity),
                    ["maxIntensity"] = VisionValue.Double(maxIntensity),
                    ["homographyJson"] = VisionValue.String(homographyJson),
                    ["reprojectionErrorPx"] = VisionValue.Double(reprojectionErrorPx),
                    ["calibrationVersion"] = VisionValue.String(calibrationVersion),
                    ["validRegion"] = VisionValue.Region(validRegion),
                    ["warningCount"] = VisionValue.Integer(warnings.Length),
                    ["diagnostics"] = VisionValue.String(diag)
                },
                new Dictionary<string, object?>
                {
                    ["width"] = width, ["height"] = height, ["autoWidth"] = autoWidth, ["autoHeight"] = autoHeight,
                    ["cornerOrderMode"] = cornerOrderMode, ["sourceArea"] = area, ["outsideCorners"] = outsideCorners,
                    ["perspectiveSkewRatio"] = perspectiveSkewRatio, ["reprojectionErrorPx"] = reprojectionErrorPx,
                    ["calibrationAssetId"] = calibrationAssetId, ["calibrationVersion"] = calibrationVersion,
                    ["homographyJson"] = homographyJson, ["interpolation"] = method, ["diagnostics"] = diag
                }),
                outputImage: outImg, validMaskImage: validMaskImg, algorithmBackend: "opencv", warnings: warnings));
        }
        catch { output.Dispose(); validMaskImg.Dispose(); throw; }
    }

    private static Point2f[] OrderQuadrilateralCorners(Point2f[] pts)
    {
        var ordered = new Point2f[4];
        var sums = pts.Select(p => p.X + p.Y).ToArray();
        var diffs = pts.Select(p => p.Y - p.X).ToArray();
        ordered[0] = pts[Array.IndexOf(sums, sums.Min())];   // Top-Left: min(x+y)
        ordered[2] = pts[Array.IndexOf(sums, sums.Max())];   // Bottom-Right: max(x+y)
        ordered[1] = pts[Array.IndexOf(diffs, diffs.Min())]; // Top-Right: min(y-x)
        ordered[3] = pts[Array.IndexOf(diffs, diffs.Max())]; // Bottom-Left: max(y-x)
        return ordered;
    }

    private static bool HasCollinearTriplet(Point2f[] pts)
    {
        for (var i = 0; i < 4; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % 4];
            var c = pts[(i + 2) % 4];
            var triArea = 0.5 * Math.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X));
            if (triArea < 0.5) return true;
        }
        return false;
    }

    private static double ComputeHomographyReprojectionError(double[] h, Point2f[] src, Point2f[] dst)
    {
        double sumSq = 0;
        for (var i = 0; i < 4; i++)
        {
            var x = src[i].X; var y = src[i].Y;
            var w = h[6] * x + h[7] * y + h[8];
            if (Math.Abs(w) < 1e-12) return 0d;
            var px = (h[0] * x + h[1] * y + h[2]) / w;
            var py = (h[3] * x + h[4] * y + h[5]) / w;
            var dx = px - dst[i].X;
            var dy = py - dst[i].Y;
            sumSq += dx * dx + dy * dy;
        }
        return Math.Sqrt(sumSq / 4.0);
    }

    private static Mat RasterizeValidRegion(VisionRegion region, int width, int height)
    {
        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        var rows = mask.AsRows<byte>();
        foreach (var comp in region.Components)
            foreach (var run in comp.Runs)
            {
                if (run.Row < 0 || run.Row >= height) continue;
                var c0 = Math.Max(0, run.StartColumn);
                var c1 = Math.Min(width - 1, run.EndColumn);
                var span = rows[run.Row];
                for (var c = c0; c <= c1; c++) span[c] = 255;
            }
        return mask;
    }

    private static bool SegmentsIntersect(Point2f a, Point2f b, Point2f c, Point2f d)
    {
        static double Cross(Point2f p, Point2f q, Point2f r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        var abC = Cross(a, b, c); var abD = Cross(a, b, d);
        var cdA = Cross(c, d, a); var cdB = Cross(c, d, b);
        return ((abC > 0 && abD < 0) || (abC < 0 && abD > 0)) && ((cdA > 0 && cdB < 0) || (cdA < 0 && cdB > 0));
    }

    private static VisionRegion BuildPerspectiveValidRegion(
        double[] homography, int sourceWidth, int sourceHeight, int width, int height,
        int outsideCorners, CancellationToken cancellationToken)
    {
        using var canvas = new JlRegion();
        canvas.GenRectangle1(0, 0, height - 1d, width - 1d);
        if (outsideCorners == 0)
            return JLVisionRegions.FromNative(canvas, width, height, cancellationToken);
        var sourceCorners = new (double X, double Y)[]
        {
            (0, 0), (sourceWidth - 1, 0), (sourceWidth - 1, sourceHeight - 1), (0, sourceHeight - 1)
        };
        var projected = new List<(double X, double Y)>(4);
        foreach (var (x, y) in sourceCorners)
        {
            var w = homography[6] * x + homography[7] * y + homography[8];
            if (!double.IsFinite(w) || Math.Abs(w) < 1e-12) continue;
            var px = (homography[0] * x + homography[1] * y + homography[2]) / w;
            var py = (homography[3] * x + homography[4] * y + homography[5]) / w;
            if (!double.IsFinite(px) || !double.IsFinite(py)) continue;
            projected.Add((Math.Clamp(px, 0, width - 1), Math.Clamp(py, 0, height - 1)));
        }
        if (projected.Count < 3)
            return JLVisionRegions.FromNative(canvas, width, height, cancellationToken);
        using var polygon = new JlRegion();
        using var rows = new JlTuple(projected.Select(point => point.Y).ToArray());
        using var columns = new JlTuple(projected.Select(point => point.X).ToArray());
        polygon.GenRegionPolygonFilled(rows, columns);
        using var clipped = polygon.Intersection(canvas);
        return JLVisionRegions.FromNative(clipped, width, height, cancellationToken);
    }
}
