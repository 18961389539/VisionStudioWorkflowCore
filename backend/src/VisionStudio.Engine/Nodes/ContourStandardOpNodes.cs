using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Portable OpenCV/managed implementations for cross-platform contour operations,
/// shared by the dedicated standard contour nodes and <see cref="JLVisionContourOpNode"/>'s managed fallback.
/// </summary>
internal static class PortableContourOps
{
    public const string ScopeCrossPlatform = "cross-platform";
    public const string ScopeWindowsOnly = "windows-jlvision-only";

    private static readonly HashSet<string> CrossPlatformOperators = new(StringComparer.Ordinal)
    {
        "closeContours",
        "smoothContours",
        "segmentContours",
        "genParallelContour",
        "clipContours",
        "cropContours",
        "selectShapeXld",
        "selectContoursXld",
        "sortContoursXld",
        "shapeTransXld",
        "unionClosedContours",
        "differenceClosedContours",
        "intersectionClosedContours"
    };

    public static string GetPlatformScope(string operatorKey) =>
        CrossPlatformOperators.Contains(operatorKey) ? ScopeCrossPlatform : ScopeWindowsOnly;

    public static IReadOnlyList<VisionContour> Smooth(IReadOnlyList<VisionContour> contours, int regressionPoints, CancellationToken ct)
    {
        if (regressionPoints < 1)
            throw new InvalidOperationException("regressionPoints/count must be >= 1.");
        var half = Math.Max(1, regressionPoints / 2);
        var results = new List<VisionContour>(contours.Count);
        foreach (var c in contours)
        {
            ct.ThrowIfCancellationRequested();
            if (c.Points.Count < 3 || regressionPoints <= 1)
            {
                results.Add(Rebuild(c, c.Points, c.IsClosed, results.Count, ct));
                continue;
            }
            var n = c.Points.Count;
            var smoothed = new VisionPoint2D[n];
            for (var i = 0; i < n; i++)
            {
                double sx = 0, sy = 0;
                var cnt = 0;
                for (var d = -half; d <= half; d++)
                {
                    if (!c.IsClosed && (i + d < 0 || i + d >= n)) continue;
                    var idx = (i + d + n) % n;
                    sx += c.Points[idx].X;
                    sy += c.Points[idx].Y;
                    cnt++;
                }
                smoothed[i] = new VisionPoint2D(sx / cnt, sy / cnt);
            }
            results.Add(Rebuild(c, smoothed, c.IsClosed, results.Count, ct));
        }
        return results;
    }

    public static IReadOnlyList<VisionContour> Close(IReadOnlyList<VisionContour> contours, CancellationToken ct) =>
        contours.Select((c, i) => Rebuild(c, c.Points, isClosed: true, i, ct)).ToArray();

    public static IReadOnlyList<VisionContour> SegmentLines(IReadOnlyList<VisionContour> contours, int smoothCount, double maxLineDist1, double maxLineDist2, CancellationToken ct)
    {
        if (smoothCount < 1)
            throw new InvalidOperationException("smoothCount must be >= 1.");
        if (!double.IsFinite(maxLineDist1) || maxLineDist1 < 0 || !double.IsFinite(maxLineDist2) || maxLineDist2 < 0)
            throw new InvalidOperationException("maxLineDist1 and maxLineDist2 must be finite and >= 0.");

        var preSmoothed = smoothCount > 1 ? Smooth(contours, smoothCount, ct) : contours;
        var epsilon = Math.Max(0.25, Math.Min(maxLineDist1, maxLineDist2 > 0 ? maxLineDist2 : maxLineDist1));
        var results = new List<VisionContour>();
        foreach (var c in preSmoothed)
        {
            ct.ThrowIfCancellationRequested();
            var pts = c.Points.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
            var approx = Cv2.ApproxPolyDP(pts, epsilon, c.IsClosed);
            var outPts = approx.Select(p => new VisionPoint2D(p.X, p.Y)).ToArray();
            if (outPts.Length >= 2)
                results.Add(Rebuild(c, outPts, c.IsClosed, results.Count, ct));
        }
        return results;
    }

    public static IReadOnlyList<VisionContour> Parallel(IReadOnlyList<VisionContour> contours, double distance, CancellationToken ct)
    {
        if (!double.IsFinite(distance))
            throw new InvalidOperationException("Parallel contour distance must be finite.");
        var results = new List<VisionContour>(contours.Count);
        foreach (var c in contours)
        {
            ct.ThrowIfCancellationRequested();
            var n = c.Points.Count;
            if (n < 2) continue;
            var offsetPts = new VisionPoint2D[n];
            for (var i = 0; i < n; i++)
            {
                var prev = c.Points[(i - 1 + n) % n];
                var next = c.Points[(i + 1) % n];
                if (!c.IsClosed && i == 0) prev = c.Points[0];
                if (!c.IsClosed && i == n - 1) next = c.Points[^1];
                var tx = next.X - prev.X;
                var ty = next.Y - prev.Y;
                var len = Math.Sqrt(tx * tx + ty * ty);
                if (len <= 1e-9)
                {
                    offsetPts[i] = c.Points[i];
                    continue;
                }
                var nx = -ty / len;
                var ny = tx / len;
                offsetPts[i] = new VisionPoint2D(c.Points[i].X + distance * nx, c.Points[i].Y + distance * ny);
            }
            results.Add(Rebuild(c, offsetPts, c.IsClosed, results.Count, ct));
        }
        return results;
    }

    public static IReadOnlyList<VisionContour> ClipRect(IReadOnlyList<VisionContour> contours, double x, double y, double width, double height, bool closeClipped, CancellationToken ct)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(width) || width <= 0 || !double.IsFinite(height) || height <= 0)
            throw new InvalidOperationException("Clip rectangle requires finite coordinates and positive width/height.");

        var xMax = x + width;
        var yMax = y + height;
        var results = new List<VisionContour>();

        foreach (var c in contours)
        {
            ct.ThrowIfCancellationRequested();
            if (c.IsClosed)
            {
                var clipped = SutherlandHodgmanClip(c.Points, x, y, xMax, yMax);
                if (clipped.Count >= 3)
                    results.Add(Rebuild(c, clipped.ToArray(), isClosed: true, results.Count, ct));
            }
            else
            {
                var clipped = c.Points.Where(p => p.X >= x && p.X <= xMax && p.Y >= y && p.Y <= yMax).ToArray();
                if (clipped.Length >= 2)
                    results.Add(Rebuild(c, clipped, isClosed: closeClipped && clipped.Length >= 3, results.Count, ct));
            }
        }
        return results;
    }

    public static IReadOnlyList<VisionContour> BooleanOp(
        IReadOnlyList<VisionContour> first,
        IReadOnlyList<VisionContour> second,
        string operation,
        CancellationToken ct)
    {
        if (first.Count == 0 || second.Count == 0)
            throw new InvalidOperationException("contour.boolean requires non-empty contour1 and contour2.");
        if (operation is not ("union" or "difference" or "intersection"))
            throw new InvalidOperationException("contour.boolean operation must be union, difference or intersection.");

        var allPts = first.SelectMany(c => c.Points).Concat(second.SelectMany(c => c.Points)).ToArray();
        var minX = Math.Floor(allPts.Min(p => p.X)) - 4;
        var minY = Math.Floor(allPts.Min(p => p.Y)) - 4;
        var maxX = Math.Ceiling(allPts.Max(p => p.X)) + 4;
        var maxY = Math.Ceiling(allPts.Max(p => p.Y)) + 4;
        var w = Math.Clamp((int)(maxX - minX) + 1, 8, 4096);
        var h = Math.Clamp((int)(maxY - minY) + 1, 8, 4096);
        var ox = (int)minX;
        var oy = (int)minY;

        using var m1 = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        using var m2 = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        using var dst = new Mat();

        foreach (var c in first)
        {
            var poly = c.Points.Select(p => new Point((int)Math.Round(p.X) - ox, (int)Math.Round(p.Y) - oy)).ToArray();
            if (poly.Length >= 3) Cv2.FillPoly(m1, [poly], Scalar.All(255));
        }
        foreach (var c in second)
        {
            var poly = c.Points.Select(p => new Point((int)Math.Round(p.X) - ox, (int)Math.Round(p.Y) - oy)).ToArray();
            if (poly.Length >= 3) Cv2.FillPoly(m2, [poly], Scalar.All(255));
        }

        switch (operation)
        {
            case "union": Cv2.BitwiseOr(m1, m2, dst); break;
            case "intersection": Cv2.BitwiseAnd(m1, m2, dst); break;
            case "difference": Cv2.Subtract(m1, m2, dst); break;
        }

        Cv2.FindContours(dst, out var rawContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var results = new List<VisionContour>(rawContours.Length);
        foreach (var pts in rawContours)
        {
            ct.ThrowIfCancellationRequested();
            if (pts.Length < 3) continue;
            var shifted = pts.Select(p => new VisionPoint2D(p.X + ox, p.Y + oy)).ToArray();
            results.Add(Rebuild(first[0], shifted, isClosed: true, results.Count, ct));
        }
        return results;
    }

    public static IReadOnlyList<VisionContour> ShapeTrans(IReadOnlyList<VisionContour> contours, string mode, CancellationToken ct)
    {
        var results = new List<VisionContour>(contours.Count);
        foreach (var c in contours)
        {
            ct.ThrowIfCancellationRequested();
            if (c.Points.Count < 3) continue;
            var pts = c.Points.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
            VisionPoint2D[] outPts;
            if (mode.Contains("rectangle", StringComparison.OrdinalIgnoreCase))
            {
                var r = Cv2.MinAreaRect(pts);
                outPts = r.Points().Select(p => new VisionPoint2D(p.X, p.Y)).ToArray();
            }
            else
            {
                var hull = Cv2.ConvexHull(pts);
                outPts = hull.Select(p => new VisionPoint2D(p.X, p.Y)).ToArray();
            }
            results.Add(Rebuild(c, outPts, isClosed: true, results.Count, ct));
        }
        return results;
    }

    public static IReadOnlyList<VisionContour> SelectByBound(IReadOnlyList<VisionContour> contours, string feature, double min, double max, CancellationToken ct)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || min > max)
            throw new InvalidOperationException("Selection bounds must be finite with min <= max.");
        var feat = string.IsNullOrWhiteSpace(feature) ? "contlength" : feature.Trim().ToLowerInvariant();
        var kept = new List<VisionContour>();
        foreach (var c in contours)
        {
            ct.ThrowIfCancellationRequested();
            var val = feat switch
            {
                "area" => c.Area,
                "circularity" => c.Circularity,
                "closed" => c.IsClosed ? 1d : 0d,
                _ => c.Perimeter
            };
            if (val >= min && val <= max)
                kept.Add(c with { Index = kept.Count });
        }
        return kept;
    }

    public static IReadOnlyList<VisionContour> Sort(IReadOnlyList<VisionContour> contours, string mode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var desc = mode.Contains("desc", StringComparison.OrdinalIgnoreCase);
        var ordered = desc
            ? contours.OrderByDescending(c => c.BoundingBox.Y).ThenByDescending(c => c.BoundingBox.X)
            : contours.OrderBy(c => c.BoundingBox.Y).ThenBy(c => c.BoundingBox.X);
        return ordered.Select((c, i) => c with { Index = i }).ToArray();
    }

    public static VisionContour Rebuild(VisionContour template, IReadOnlyList<VisionPoint2D> points, bool isClosed, int index, CancellationToken ct)
    {
        var perimeter = 0d;
        for (var i = 1; i < points.Count; i++)
            perimeter += Math.Sqrt((points[i].X - points[i - 1].X) * (points[i].X - points[i - 1].X) + (points[i].Y - points[i - 1].Y) * (points[i].Y - points[i - 1].Y));
        if (isClosed && points.Count > 2)
            perimeter += Math.Sqrt((points[0].X - points[^1].X) * (points[0].X - points[^1].X) + (points[0].Y - points[^1].Y) * (points[0].Y - points[^1].Y));
        var area = isClosed && points.Count >= 3 ? Math.Abs(ContourCanonicalizer.ComputeSignedArea(points)) : 0d;
        var minX = points.Min(p => p.X);
        var minY = points.Min(p => p.Y);
        var maxX = points.Max(p => p.X);
        var maxY = points.Max(p => p.Y);
        var raw = new VisionContour(
            index,
            points,
            template.ParentIndex,
            isClosed && template.IsHole,
            area,
            perimeter,
            perimeter > 1e-9 ? Math.Min(1d, 4d * Math.PI * area / (perimeter * perimeter)) : 0d,
            new VisionRectangle2D(minX, minY, maxX - minX, maxY - minY),
            new VisionCircle((minX + maxX) / 2d, (minY + maxY) / 2d, Math.Max(maxX - minX, maxY - minY) / 2d))
        {
            ContourId = $"{template.ContourId}:op-{index}",
            SourceId = template.SourceId,
            Closed = isClosed,
            IsClosed = isClosed,
            CoordinateFrame = template.CoordinateFrame,
            Unit = template.Unit,
            PixelOrSubpixel = template.PixelOrSubpixel
        };
        return ContourCanonicalizer.Canonicalize(raw, template.SourceId, template.PixelOrSubpixel, template.SourceImageSize, ct);
    }

    private static List<VisionPoint2D> SutherlandHodgmanClip(IReadOnlyList<VisionPoint2D> poly, double xMin, double yMin, double xMax, double yMax)
    {
        var output = poly.ToList();
        output = ClipEdge(output, p => p.X >= xMin, (a, b) => IntersectVertical(a, b, xMin));
        output = ClipEdge(output, p => p.X <= xMax, (a, b) => IntersectVertical(a, b, xMax));
        output = ClipEdge(output, p => p.Y >= yMin, (a, b) => IntersectHorizontal(a, b, yMin));
        output = ClipEdge(output, p => p.Y <= yMax, (a, b) => IntersectHorizontal(a, b, yMax));
        return output;
    }

    private static List<VisionPoint2D> ClipEdge(List<VisionPoint2D> input, Func<VisionPoint2D, bool> inside, Func<VisionPoint2D, VisionPoint2D, VisionPoint2D> intersect)
    {
        if (input.Count == 0) return input;
        var output = new List<VisionPoint2D>(input.Count);
        var prev = input[^1];
        foreach (var cur in input)
        {
            if (inside(cur))
            {
                if (!inside(prev)) output.Add(intersect(prev, cur));
                output.Add(cur);
            }
            else if (inside(prev))
            {
                output.Add(intersect(prev, cur));
            }
            prev = cur;
        }
        return output;
    }

    private static VisionPoint2D IntersectVertical(VisionPoint2D a, VisionPoint2D b, double x)
    {
        var t = Math.Abs(b.X - a.X) > 1e-12 ? (x - a.X) / (b.X - a.X) : 0d;
        return new VisionPoint2D(x, a.Y + t * (b.Y - a.Y));
    }

    private static VisionPoint2D IntersectHorizontal(VisionPoint2D a, VisionPoint2D b, double y)
    {
        var t = Math.Abs(b.Y - a.Y) > 1e-12 ? (y - a.Y) / (b.Y - a.Y) : 0d;
        return new VisionPoint2D(a.X + t * (b.X - a.X), y);
    }

    public static NodeExecutorResult BuildStandardResult(
        string nodeType,
        IReadOnlyList<VisionContour> output,
        int inputCount,
        string backendUsed,
        string platformScope,
        params (string Key, object? Value)[] extraDiag)
    {
        var pointCount = output.Sum(c => c.Points.Count);
        var diagPairs = new List<(string Key, object? Value)>
        {
            ("inputCount", inputCount),
            ("count", output.Count),
            ("pointCount", pointCount),
            ("algorithmBackend", backendUsed),
            ("platformScope", platformScope)
        };
        diagPairs.AddRange(extraDiag);
        var diag = CoordinateValidation.Diagnostics(nodeType, diagPairs.ToArray());
        var overlays = output.Select((c, i) => new VisionOverlay(
            $"{nodeType}-{i}",
            VisionOverlayType.Contour,
            Points: (c.IsClosed ? c.Points.Append(c.Points[0]) : c.Points).Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray())).ToArray();

        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["contours"] = VisionValue.Contours(output),
                ["count"] = VisionValue.Integer(output.Count),
                ["pointCount"] = VisionValue.Integer(pointCount),
                ["algorithmBackend"] = VisionValue.String(backendUsed),
                ["platformScope"] = VisionValue.String(platformScope),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["inputCount"] = inputCount,
                ["count"] = output.Count,
                ["pointCount"] = pointCount,
                ["algorithmBackend"] = backendUsed,
                ["platformScope"] = platformScope,
                ["diagnostics"] = diag
            },
            overlays);
    }
}

public sealed class ContourSmoothNode : IVisionNodeExecutor
{
    public string Type => "contour.smooth";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var regressionPoints = node.GetInt("regressionPoints", 5);
        if (regressionPoints is < 1 or > 1001)
            throw new InvalidOperationException("contour.smooth regressionPoints must be within 1..1001.");
        var output = PortableContourOps.Smooth(contours, regressionPoints, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "managed", PortableContourOps.ScopeCrossPlatform,
            ("regressionPoints", regressionPoints)));
    }
}

public sealed class ContourCloseNode : IVisionNodeExecutor
{
    public string Type => "contour.close";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var output = PortableContourOps.Close(contours, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "managed", PortableContourOps.ScopeCrossPlatform));
    }
}

public sealed class ContourSegmentNode : IVisionNodeExecutor
{
    public string Type => "contour.segment";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var smoothCount = node.GetInt("smoothCount", 3);
        var maxLineDist1 = node.GetDouble("maxLineDist1", 4d);
        var maxLineDist2 = node.GetDouble("maxLineDist2", 2d);
        var output = PortableContourOps.SegmentLines(contours, smoothCount, maxLineDist1, maxLineDist2, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "opencv", PortableContourOps.ScopeCrossPlatform,
            ("smoothCount", smoothCount), ("maxLineDist1", maxLineDist1), ("maxLineDist2", maxLineDist2)));
    }
}

public sealed class ContourParallelNode : IVisionNodeExecutor
{
    public string Type => "contour.parallel";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var distance = node.GetDouble("distance", 5d);
        var output = PortableContourOps.Parallel(contours, distance, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "managed", PortableContourOps.ScopeCrossPlatform,
            ("distance", distance)));
    }
}

public sealed class ContourClipNode : IVisionNodeExecutor
{
    public string Type => "contour.clip";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var x = node.GetDouble("x", 0d);
        var y = node.GetDouble("y", 0d);
        var width = node.GetDouble("width", 100d);
        var height = node.GetDouble("height", 100d);
        var closeClipped = node.GetBool("closeClipped", true);
        var output = PortableContourOps.ClipRect(contours, x, y, width, height, closeClipped, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "managed", PortableContourOps.ScopeCrossPlatform,
            ("x", x), ("y", y), ("width", width), ("height", height), ("closeClipped", closeClipped)));
    }
}

public sealed class ContourBooleanNode : IVisionNodeExecutor
{
    public string Type => "contour.boolean";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var first = context.Require<IReadOnlyList<VisionContour>>("contour1");
        var second = context.Require<IReadOnlyList<VisionContour>>("contour2");
        var operation = node.GetString("operation", "union").Trim().ToLowerInvariant();
        if (first.Count == 0 || second.Count == 0)
            throw new InvalidOperationException("contour.boolean requires non-empty contour1 and contour2.");
        if (!string.Equals(first[0].CoordinateFrame, second[0].CoordinateFrame, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(first[0].Unit, second[0].Unit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("contour.boolean contour1 and contour2 must share coordinateFrame and unit.");

        var output = PortableContourOps.BooleanOp(first, second, operation, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, first.Count, "opencv", PortableContourOps.ScopeCrossPlatform,
            ("operation", operation), ("contour2Count", second.Count)));
    }
}
