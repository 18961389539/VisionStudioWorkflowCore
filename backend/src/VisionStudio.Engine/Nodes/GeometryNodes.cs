using VisionStudio.Algorithms;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal static class VisionGeometryHelpers
{
    public static Mat ToGray(Mat source)
    {
        if (source.Channels() == 1)
            return source.Clone();

        var gray = new Mat();
        JLVisionOperators.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    public static Mat ApplyRoi(Mat source, VisionRoi? roi)
    {
        if (roi is null)
            return source.Clone();

        using var mask = roi.BuildMask(source.Size());
        var masked = new Mat(source.Rows, source.Cols, source.Type(), Scalar.All(0));
        source.CopyTo(masked, mask);
        return masked;
    }

    public static VisionOverlay OverlayLine(string id, VisionLine2D line, string stroke = "#13c2c2", double width = 2) =>
        new(id, VisionOverlayType.Line, X: line.Start.X, Y: line.Start.Y, X2: line.End.X, Y2: line.End.Y, Stroke: stroke, StrokeWidth: width);

    public static double NormalizeAngleDifference(double a, double b)
    {
        var diff = Math.Abs(a - b) % 180.0;
        return diff > 90.0 ? 180.0 - diff : diff;
    }
}

public sealed class EdgeNode : IVisionNodeExecutor
{
    public string Type => "feature.edge";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var sourceImage = context.RequireImage("image");
        if (sourceImage.Mat.Empty() || sourceImage.Width < 1 || sourceImage.Height < 1)
            throw new InvalidOperationException("feature.edge requires a non-empty image.");
        var maxPixels = node.GetInt("maxPixels", 50_000_000);
        if (maxPixels is < 1 or > 500_000_000)
            throw new InvalidOperationException("feature.edge maxPixels must be within 1..500000000.");
        if ((long)sourceImage.Width * sourceImage.Height > maxPixels)
            throw new InvalidOperationException(
                $"feature.edge.pixelBudgetExceeded: image is {sourceImage.Width}x{sourceImage.Height} ({(long)sourceImage.Width * sourceImage.Height} pixels), above maxPixels={maxPixels}.");
        var low = node.GetDouble("lowThreshold", 50);
        var high = node.GetDouble("highThreshold", 150);
        if (!double.IsFinite(low) || !double.IsFinite(high) || low < 0 || high > 255 || low > high)
            throw new InvalidOperationException("Edge thresholds must satisfy 0 <= lowThreshold <= highThreshold <= 255.");
        var blurSize = node.GetInt("blurSize", 0);
        if (blurSize is not (0 or 3 or 5 or 7)) throw new InvalidOperationException("blurSize must be 0, 3, 5, or 7.");
        var subpixel = node.GetBool("subpixel", false);
        var roi = node.GetRoi();

        using var gray = VisionGeometryHelpers.ToGray(sourceImage.Mat);
        if (gray.Depth() != MatType.CV_8U)
            throw new InvalidOperationException(
                $"feature.edge.unsupportedDepth: Canny requires 8-bit pixels, got {gray.Depth()}. Convert the image to 8-bit first.");
        using var roiApplied = VisionGeometryHelpers.ApplyRoi(gray, roi);
        using var analysis = new Mat();
        if (blurSize > 0) JLVisionOperators.GaussianBlur(roiApplied, analysis, new Size(blurSize, blurSize), 0);
        else roiApplied.CopyTo(analysis);
        var edges = new Mat();
        JLVisionOperators.Canny(analysis, edges, low, high);
        var edgePixels = JLVisionOperators.CountNonZero(edges);
        // Chain analysis: HALCON edges_sub_pix / VisionPro edge tools expose individual
        // chains, not only a pixel count. Contours over the binary edge image give
        // deterministic chain lengths and bounding boxes for debugging.
        JLVisionOperators.FindContours(edges, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxNone);
        // Optional XLD-like subpixel chains: refine contour points along the local
        // gradient (parabolic peak interpolation). Points are stride-sampled and capped
        // per chain so JSON stays bounded on dense edge maps.
        byte[]? grayBytes = null;
        if (subpixel) analysis.GetArray(out grayBytes);
        var chains = contours.Select(c =>
        {
            object? points = null;
            if (subpixel && grayBytes is not null && c.Length > 0)
            {
                var stride = Math.Max(1, (int)Math.Ceiling(c.Length / 200d));
                points = c.Where((_, i) => i % stride == 0)
                    .Select(pt => { var refined = SubpixelEdgeRefinement.Refine(grayBytes, analysis.Width, analysis.Height, pt.X, pt.Y); return new { x = Math.Round(refined.X, 3), y = Math.Round(refined.Y, 3) }; })
                    .ToArray();
            }
            return new
            {
                length = c.Length,
                x = c.Length == 0 ? 0 : c.Min(p => p.X), y = c.Length == 0 ? 0 : c.Min(p => p.Y),
                width = c.Length == 0 ? 0 : c.Max(p => p.X) - c.Min(p => p.X) + 1,
                height = c.Length == 0 ? 0 : c.Max(p => p.Y) - c.Min(p => p.Y) + 1,
                sampled = subpixel && c.Length > 0,
                truncated = subpixel && c.Length > 200,
                originalPointCount = c.Length,
                stride = subpixel && c.Length > 0 ? Math.Max(1, (int)Math.Ceiling(c.Length / 200d)) : 1,
                points
            };
        }).OrderByDescending(c => c.length).ToArray();
        var longest = chains.Length == 0 ? 0 : chains[0].length;
        var chainLimit = 100;
        var emittedChains = chains.Take(chainLimit).ToArray();
        var chainsTruncated = chains.Length > emittedChains.Length;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(VisionImage.Own(edges)),
                ["edgeCount"] = VisionValue.Integer(edgePixels),
                ["found"] = VisionValue.Boolean(edgePixels > 0),
                ["chainCount"] = VisionValue.Integer(chains.Length),
                ["emittedChainCount"] = VisionValue.Integer(emittedChains.Length),
                ["truncated"] = VisionValue.Boolean(chainsTruncated),
                ["longestChain"] = VisionValue.Integer(longest),
                ["chains"] = VisionValue.String(JsonSerializer.Serialize(emittedChains)),
                ["diagnostics"] = VisionValue.String(CoordinateValidation.Diagnostics(Type, ("edgeCount", edgePixels), ("chainCount", chains.Length), ("emittedChainCount", emittedChains.Length), ("truncated", chainsTruncated), ("longestChain", longest), ("lowThreshold", low), ("highThreshold", high), ("subpixel", subpixel), ("blurSize", blurSize), ("maxPixels", maxPixels)))
            },
            new Dictionary<string, object?>
            {
                ["lowThreshold"] = low, ["highThreshold"] = high, ["blurSize"] = blurSize,
                ["edgePixels"] = edgePixels, ["chainCount"] = chains.Length, ["emittedChainCount"] = emittedChains.Length,
                ["truncated"] = chainsTruncated, ["longestChain"] = longest, ["subpixel"] = subpixel,
                ["roi"] = roi?.Type.ToString() ?? "FullImage"
            }));
    }
}

public sealed class LineNode : IVisionNodeExecutor
{
    public string Type => "feature.line";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var sourceImage = context.RequireImage("image");
        var houghThreshold = node.GetInt("houghThreshold", 45);
        var minLength = node.GetDouble("minLength", 60);
        var maxGap = node.GetDouble("maxGap", 12);
        var cannyLow = node.GetDouble("cannyLow", 50);
        var cannyHigh = node.GetDouble("cannyHigh", 150);
        var maxLines = node.GetInt("maxLines", 10);
        var angleTolerance = node.GetDouble("angleToleranceDeg", 5);
        var distanceTolerance = node.GetDouble("distanceTolerance", 6);
        if (houghThreshold < 1) throw new InvalidOperationException("houghThreshold must be at least 1.");
        if (!double.IsFinite(minLength) || minLength < 0) throw new InvalidOperationException("minLength must be finite and non-negative.");
        if (!double.IsFinite(maxGap) || maxGap < 0) throw new InvalidOperationException("maxGap must be finite and non-negative.");
        if (!double.IsFinite(cannyLow) || !double.IsFinite(cannyHigh) || cannyLow < 0 || cannyHigh > 255 || cannyLow > cannyHigh)
            throw new InvalidOperationException("Canny thresholds must satisfy 0 <= cannyLow <= cannyHigh <= 255.");
        if (maxLines is < 1 or > 100) throw new InvalidOperationException("maxLines must be between 1 and 100.");
        if (!double.IsFinite(angleTolerance) || angleTolerance is < 0.5 or > 45) throw new InvalidOperationException("angleToleranceDeg must be between 0.5 and 45.");
        if (!double.IsFinite(distanceTolerance) || distanceTolerance is < 0 or > 1000) throw new InvalidOperationException("distanceTolerance must be between 0 and 1000.");
        var roi = node.GetRoi();

        using var gray = VisionGeometryHelpers.ToGray(sourceImage.Mat);
        using var analysis = VisionGeometryHelpers.ApplyRoi(gray, roi);
        using var edges = new Mat();
        JLVisionOperators.Canny(analysis, edges, cannyLow, cannyHigh);
        var edgePixels = JLVisionOperators.CountNonZero(edges);
        var segments = JLVisionOperators.HoughLinesP(edges, 1, Math.PI / 180.0, houghThreshold, minLength, maxGap);
        cancellationToken.ThrowIfCancellationRequested();

        // Cluster collinear Hough segments (HALCON-style line merging), then refit each
        // cluster with JLVision FitLineContourXld (+ MAD residual metrics) over sampled points.
        var clusters = new List<List<(VisionPoint2D A, VisionPoint2D B)>>();
        var clusterRho = new List<double>();
        foreach (var segment in segments.OrderByDescending(s => Math.Sqrt(Math.Pow(s.P2.X - s.P1.X, 2) + Math.Pow(s.P2.Y - s.P1.Y, 2))))
        {
            var a = new VisionPoint2D(segment.P1.X, segment.P1.Y);
            var b = new VisionPoint2D(segment.P2.X, segment.P2.Y);
            var angle = Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI;
            if (angle < 0) angle += 180;
            var length = Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
            var nx = -(b.Y - a.Y) / Math.Max(length, 1e-9); var ny = (b.X - a.X) / Math.Max(length, 1e-9);
            var rho = nx * a.X + ny * a.Y;
            var assigned = -1;
            for (var i = 0; i < clusters.Count; i++)
            {
                var first = clusters[i][0];
                var firstAngle = Math.Atan2(first.B.Y - first.A.Y, first.B.X - first.A.X) * 180 / Math.PI;
                if (firstAngle < 0) firstAngle += 180;
                var diff = Math.Abs(angle - firstAngle); if (diff > 90) diff = 180 - diff;
                if (diff <= angleTolerance && Math.Abs(rho - clusterRho[i]) <= distanceTolerance) { assigned = i; break; }
            }
            if (assigned < 0) { clusters.Add([(a, b)]); clusterRho.Add(rho); }
            else clusters[assigned].Add((a, b));
        }

        var fits = new List<(GeometryFitting.LineFit Fit, int Segments)>();
        foreach (var cluster in clusters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var points = new List<VisionPoint2D>();
            foreach (var (a, b) in cluster)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var steps = Math.Max(1, (int)Math.Ceiling(Distance(new Point((int)a.X, (int)a.Y), new Point((int)b.X, (int)b.Y)) / 4));
                for (var s = 0; s <= steps; s++) points.Add(new(a.X + (b.X - a.X) * s / steps, a.Y + (b.Y - a.Y) * s / steps));
            }
            if (points.Count < 2) continue;
            try { var fit = MultiPointFit.LineFit(points.ToArray(), cancellationToken); if (fit.Line.Length >= minLength * 0.5) fits.Add((fit, cluster.Count)); }
            catch (InvalidOperationException) { /* degenerate cluster: no usable line */ }
        }
        var survivors = fits.OrderByDescending(f => f.Fit.Line.Length).ThenBy(f => f.Fit.RmsError)
            .ThenBy(f => f.Fit.Line.Start.X).ThenBy(f => f.Fit.Line.Start.Y)
            .ThenBy(f => f.Fit.Line.End.X).ThenBy(f => f.Fit.Line.End.Y)
            .ToArray();
        var ordered = survivors.Take(maxLines).ToArray();
        var truncated = survivors.Length > ordered.Length;
        var touchTolerance = 1.0;
        var touching = ordered.Select((fit, index) => new
        {
            index,
            touches = new[] { fit.Fit.Line.Start, fit.Fit.Line.End }.Any(point =>
                point.X <= touchTolerance || point.Y <= touchTolerance ||
                point.X >= analysis.Width - 1 - touchTolerance || point.Y >= analysis.Height - 1 - touchTolerance)
        }).Where(item => item.touches).ToArray();
        var roiTouchLinesJson = JsonSerializer.Serialize(touching.Select(item => item.index).ToArray());
        var reasonCode = ordered.Length > 0 ? "none" : edgePixels == 0 ? "noEdges" : segments.Length == 0 ? "noCandidates" : fits.Count == 0 ? "allFilteredByLength" : "emptyAfterMerge";
        var outputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(sourceImage),
            ["found"] = VisionValue.Boolean(ordered.Length > 0),
            ["count"] = VisionValue.Integer(ordered.Length),
            ["candidateCount"] = VisionValue.Integer(segments.Length),
            ["mergedCount"] = VisionValue.Integer(survivors.Length),
            ["truncated"] = VisionValue.Boolean(truncated),
            ["roiTouchCount"] = VisionValue.Integer(touching.Length),
            ["roiTouchLinesJson"] = VisionValue.String(roiTouchLinesJson),
            ["diagnostics"] = VisionValue.String(CoordinateValidation.Diagnostics(Type, ("reasonCode", reasonCode), ("candidateCount", segments.Length), ("mergedCount", survivors.Length), ("truncated", truncated), ("roiTouchCount", touching.Length), ("roiTouchHint", touching.Length > 0 ? "line endpoints touch the ROI border; enlarge the ROI to avoid clipped fits" : null))),
            ["lines"] = VisionValue.String(JsonSerializer.Serialize(ordered.Select(f => new
            {
                x1 = f.Fit.Line.Start.X, y1 = f.Fit.Line.Start.Y, x2 = f.Fit.Line.End.X, y2 = f.Fit.Line.End.Y,
                length = f.Fit.Line.Length, angleDeg = f.Fit.AngleDeg, rmsError = f.Fit.RmsError,
                maxError = f.Fit.MaxError, inlierPoints = f.Fit.InlierCount, segments = f.Segments,
                confidence = LineConfidence(f.Fit)
            })))
        };
        var overlays = new List<VisionOverlay>();
        if (ordered.Length > 0)
        {
            var best = ordered[0].Fit;
            outputs["line"] = VisionValue.Line(best.Line);
            outputs["length"] = VisionValue.Double(best.Line.Length);
            outputs["angle"] = VisionValue.Double(best.AngleDeg);
            outputs["rmsError"] = VisionValue.Double(best.RmsError);
            outputs["confidence"] = VisionValue.Double(LineConfidence(best));
            for (var i = 0; i < ordered.Length; i++)
            {
                overlays.Add(VisionGeometryHelpers.OverlayLine($"line-result-{i}", ordered[i].Fit.Line, i == 0 ? "#13c2c2" : "#597ef7", i == 0 ? 2.5 : 1.5));
            }
            overlays.Add(new VisionOverlay("line-label", VisionOverlayType.Text, Label: $"L={best.Line.Length:0.0} A={best.AngleDeg:0.0}° RMS={best.RmsError:0.00}", X: best.Line.Start.X + 6, Y: best.Line.Start.Y - 8, Stroke: "#36cfc9", StrokeWidth: 1));
        }
        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["found"] = ordered.Length > 0, ["count"] = ordered.Length,
                ["length"] = ordered.Length > 0 ? Math.Round(ordered[0].Fit.Line.Length, 3) : null,
                ["angleDeg"] = ordered.Length > 0 ? Math.Round(ordered[0].Fit.AngleDeg, 3) : null,
                ["rmsError"] = ordered.Length > 0 ? Math.Round(ordered[0].Fit.RmsError, 4) : null,
                ["candidates"] = segments.Length, ["clusters"] = clusters.Count, ["roiTouchCount"] = touching.Length,
                ["roi"] = roi?.Type.ToString() ?? "FullImage"
            }, overlays));
    }

    private static double Distance(Point a, Point b) => Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));

    /// <summary>Fit quality in [0,1]: inlier support discounted by RMS error.</summary>
    internal static double LineConfidence(GeometryFitting.LineFit fit)
        => Math.Clamp((double)fit.InlierCount / Math.Max(1, fit.PointCount) * Math.Exp(-fit.RmsError / 3d), 0, 1);
}

public sealed class CircleNode : IVisionNodeExecutor
{
    public string Type => "feature.circle";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var sourceImage = context.RequireImage("image");
        var minRadius = node.GetInt("minRadius", 15);
        var maxRadius = node.GetInt("maxRadius", 180);
        var minDist = node.GetDouble("minDist", 40);
        var param1 = node.GetDouble("edgeThreshold", 100);
        var param2 = node.GetDouble("centerThreshold", 24);
        var blurSize = node.GetInt("blurSize", 9);
        var refineBand = node.GetDouble("refineBand", 3);
        var maxCircles = node.GetInt("maxCircles", 10);
        if (minRadius < 1 || maxRadius < minRadius) throw new InvalidOperationException("Circle radii must satisfy 1 <= minRadius <= maxRadius.");
        if (!double.IsFinite(minDist) || minDist < 1) throw new InvalidOperationException("minDist must be finite and at least 1.");
        if (blurSize is not (3 or 5 or 7 or 9 or 11 or 15)) throw new InvalidOperationException("blurSize must be one of 3, 5, 7, 9, 11, 15.");
        if (!double.IsFinite(refineBand) || refineBand is < 0.5 or > 25) throw new InvalidOperationException("refineBand must be between 0.5 and 25.");
        if (maxCircles is < 1 or > 100) throw new InvalidOperationException("maxCircles must be between 1 and 100.");
        var minInliers = node.GetInt("minInliers", 0);
        var maxRmsError = node.GetDouble("maxRmsError", 0);
        var minCoverageDeg = node.GetDouble("minCoverageDeg", 0);
        if (minInliers is < 0 or > 10000000) throw new InvalidOperationException("minInliers must be non-negative.");
        if (!double.IsFinite(maxRmsError) || maxRmsError < 0 || !double.IsFinite(minCoverageDeg) || minCoverageDeg is < 0 or > 360)
            throw new InvalidOperationException("Circle quality gates must be finite with maxRmsError >= 0 and 0 <= minCoverageDeg <= 360.");
        var roi = node.GetRoi();

        using var gray = VisionGeometryHelpers.ToGray(sourceImage.Mat);
        using var analysis = VisionGeometryHelpers.ApplyRoi(gray, roi);
        using var blurred = new Mat();
        JLVisionOperators.GaussianBlur(analysis, blurred, new Size(blurSize, blurSize), 2);
        var circles = JLVisionOperators.HoughCircles(blurred, HoughModes.Gradient, 1, minDist, param1, param2, minRadius, maxRadius);
        cancellationToken.ThrowIfCancellationRequested();

        // Refine each Hough candidate against real Canny edge points with a geometric
        // circle fit (the catalog previously claimed subpixel contour fitting while only
        // returning raw Hough output). Ranking uses inlier support, not largest radius.
        using var edges = new Mat();
        JLVisionOperators.Canny(analysis, edges, 50, 150);
        edges.GetArray(out byte[] edgePixels);
        var refined = new List<(VisionCircle Circle, double? Rms, int Inliers, double CoverageDeg, double Confidence, string Quality)>();
        var fitFailedCount = 0; var insufficientPointsCount = 0; var fallbackCount = 0;
        foreach (var candidate in circles.Take(25))
        {
            var points = new List<VisionPoint2D>();
            var cx = candidate.Center.X; var cy = candidate.Center.Y;
            var rows = edges.Rows; var cols = edges.Cols;
            for (var y = 0; y < rows; y++)
            for (var x = 0; x < cols; x++)
            {
                if (edgePixels[y * cols + x] == 0) continue;
                var distance = Math.Sqrt(Math.Pow(x - cx, 2) + Math.Pow(y - cy, 2));
                if (Math.Abs(distance - candidate.Radius) <= refineBand) points.Add(new(x, y));
            }
            if (points.Count >= 12)
            {
                try
                {
                    var fit = GeometryFitting.FitCircle(points);
                    if (fit.Circle.Radius >= minRadius * 0.5 && fit.Circle.Radius <= maxRadius * 1.5 && fit.InlierCount >= 8)
                    {
                        var coverage = SubpixelEdgeRefinement.AngularCoverageDeg(points, fit.Circle.X, fit.Circle.Y);
                        var confidence = Math.Clamp((double)fit.InlierCount / Math.Max(1, points.Count) * Math.Exp(-fit.RmsError / 3d), 0, 1);
                        refined.Add((fit.Circle, fit.RmsError, fit.InlierCount, coverage, confidence, "refined"));
                        continue;
                    }
                }
                catch (InvalidOperationException) { fitFailedCount++; /* fall back to the Hough candidate below */ }
            }
            else insufficientPointsCount++;
            fallbackCount++;
            refined.Add((new VisionCircle(cx, cy, candidate.Radius), null, 0, 0, 0, "houghFallback"));
        }
        var qualified = refined.Where(c => c.Inliers >= minInliers &&
            (maxRmsError <= 0 || c.Rms is { } rms && rms <= maxRmsError) && c.CoverageDeg >= minCoverageDeg).ToArray();
        var qualityRejectedCount = refined.Count - qualified.Length;
        var ordered = qualified.OrderByDescending(c => c.Inliers).ThenBy(c => c.Rms ?? double.MaxValue).Take(maxCircles).ToArray();
        var candidateCount = qualified.Length;
        var truncated = candidateCount > ordered.Length;
        var reasonCode = circles.Length == 0 ? "noCandidates"
            : qualified.Length > 0 ? "ok"
            : fallbackCount == circles.Take(25).Count() ? "fitRejected"
            : "qualityGateRejected";
        var diagnostics = CoordinateValidation.Diagnostics("feature.circle",
            ("rawHoughCandidates", circles.Length), ("refinedCount", refined.Count - fallbackCount),
            ("houghFallbackCount", fallbackCount), ("insufficientPointsCount", insufficientPointsCount),
            ("fitFailedCount", fitFailedCount), ("qualityRejectedCount", qualityRejectedCount),
            ("qualifiedCount", qualified.Length), ("emittedCount", ordered.Length),
            ("truncated", truncated), ("reasonCode", reasonCode), ("roi", roi?.Type.ToString() ?? "FullImage"));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(sourceImage),
            ["found"] = VisionValue.Boolean(ordered.Length > 0),
            ["count"] = VisionValue.Integer(ordered.Length),
            ["candidateCount"] = VisionValue.Integer(candidateCount),
            ["refinedCount"] = VisionValue.Integer(refined.Count - fallbackCount),
            ["houghFallbackCount"] = VisionValue.Integer(fallbackCount),
            ["qualityRejectedCount"] = VisionValue.Integer(qualityRejectedCount),
            ["reasonCode"] = VisionValue.String(reasonCode),
            ["truncated"] = VisionValue.Boolean(truncated),
            ["diagnostics"] = VisionValue.String(diagnostics),
            ["circles"] = VisionValue.String(JsonSerializer.Serialize(ordered.Select(c => new { x = c.Circle.X, y = c.Circle.Y, radius = c.Circle.Radius, rmsError = c.Rms, inliers = c.Inliers, coverageDeg = c.CoverageDeg, confidence = c.Confidence, quality = c.Quality })))
        };
        var overlays = new List<VisionOverlay>();
        if (ordered.Length > 0)
        {
            var best = ordered[0];
            outputs["circle"] = VisionValue.Circle(best.Circle);
            outputs["center"] = VisionValue.Point(new VisionPoint2D(best.Circle.X, best.Circle.Y));
            outputs["radius"] = VisionValue.Double(best.Circle.Radius);
            if (best.Rms is not null) outputs["rmsError"] = VisionValue.Double(best.Rms.Value);
            outputs["coverageDeg"] = VisionValue.Double(best.CoverageDeg);
            outputs["confidence"] = VisionValue.Double(best.Confidence);
            for (var i = 0; i < ordered.Length; i++)
            {
                overlays.Add(new VisionOverlay($"circle-result-{i}", VisionOverlayType.Circle, X: ordered[i].Circle.X, Y: ordered[i].Circle.Y, Radius: ordered[i].Circle.Radius, Stroke: i == 0 ? "#52c41a" : "#597ef7", StrokeWidth: i == 0 ? 2.5 : 1.5));
            }
            overlays.Add(new VisionOverlay("circle-center", VisionOverlayType.Point, X: best.Circle.X, Y: best.Circle.Y, Stroke: "#ff4d4f", StrokeWidth: 2));
            overlays.Add(new VisionOverlay("circle-label", VisionOverlayType.Text, Label: $"R={best.Circle.Radius:0.0}" + (best.Rms is null ? "" : $" RMS={best.Rms:0.00}"), X: best.Circle.X + 8, Y: best.Circle.Y - 8, Stroke: "#95de64", StrokeWidth: 1));
        }
        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["found"] = ordered.Length > 0, ["count"] = ordered.Length,
                ["x"] = ordered.Length > 0 ? Math.Round(ordered[0].Circle.X, 3) : null,
                ["y"] = ordered.Length > 0 ? Math.Round(ordered[0].Circle.Y, 3) : null,
                ["radius"] = ordered.Length > 0 ? Math.Round(ordered[0].Circle.Radius, 3) : null,
                ["rmsError"] = ordered.Length > 0 ? ordered[0].Rms : null,
                ["candidates"] = circles.Length, ["candidateCount"] = candidateCount, ["truncated"] = truncated,
                ["houghFallbackCount"] = fallbackCount, ["qualityRejectedCount"] = qualityRejectedCount, ["reasonCode"] = reasonCode,
                ["minInliers"] = minInliers, ["maxRmsError"] = maxRmsError, ["minCoverageDeg"] = minCoverageDeg,
                ["roi"] = roi?.Type.ToString() ?? "FullImage", ["diagnostics"] = diagnostics
            }, overlays));
    }
}

public sealed class IntersectionNode : IVisionNodeExecutor
{
    public string Type => "geometry.intersection";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var a = context.Require<VisionLine2D>("lineA"); var b = context.Require<VisionLine2D>("lineB");
        var lenA = CoordinateValidation.RequireLine(a, "lineA"); var lenB = CoordinateValidation.RequireLine(b, "lineB");
        var tolerance = node.GetDouble("parallelTolerance", 0.000001);
        if (!double.IsFinite(tolerance) || tolerance < 0 || tolerance > 0.1) throw new InvalidOperationException("geometry.intersection parallelTolerance must be a finite angle in degrees within [0, 0.1].");
        var endpointTolerance = node.GetDouble("endpointTolerance", 1e-6);
        if (!double.IsFinite(endpointTolerance) || endpointTolerance < 0 || endpointTolerance > 1e6)
            throw new InvalidOperationException("geometry.intersection endpointTolerance must be finite and non-negative.");
        var requireWithin = node.GetBool("requireWithinSegments", false);
        var ux = (a.End.X - a.Start.X) / lenA; var uy = (a.End.Y - a.Start.Y) / lenA;
        var vx = (b.End.X - b.Start.X) / lenB; var vy = (b.End.Y - b.Start.Y) / lenB;
        var denominator = ux * vy - uy * vx;
        // parallelTolerance is an angular tolerance. Comparing sin(angle) keeps the decision
        // invariant when either segment is scaled, unlike a raw determinant threshold.
        var parallelThreshold = Math.Sin(tolerance * Math.PI / 180d);
        var offsetX = CoordinateValidation.RequireFinite(b.Start.X - a.Start.X, "intersection.offsetX");
        var offsetY = CoordinateValidation.RequireFinite(b.Start.Y - a.Start.Y, "intersection.offsetY");
        if (Math.Abs(denominator) <= parallelThreshold)
        {
            var perpendicularDistance = Math.Abs(offsetX * -uy + offsetY * ux);
            if (perpendicularDistance <= endpointTolerance)
                throw new InvalidOperationException("geometry.intersection.coincident: lines are coincident; no unique intersection point exists.");
            throw new InvalidOperationException($"geometry.intersection.parallel: lines are parallel (angleDeg={Math.Abs(denominator) * 180 / Math.PI:0.######}, toleranceDeg={tolerance:0.######}).");
        }
        var alongA = CoordinateValidation.RequireFinite((offsetX * vy - offsetY * vx) / denominator, "intersection.alongA");
        var alongB = CoordinateValidation.RequireFinite((offsetX * uy - offsetY * ux) / denominator, "intersection.alongB");
        var x = CoordinateValidation.RequireFinite(double.FusedMultiplyAdd(alongA, ux, a.Start.X), "intersection.x");
        var y = CoordinateValidation.RequireFinite(double.FusedMultiplyAdd(alongA, uy, a.Start.Y), "intersection.y");
        var tA = CoordinateValidation.RequireFinite(alongA / lenA, "intersection.tA");
        var tB = CoordinateValidation.RequireFinite(alongB / lenB, "intersection.tB");
        var endpointDistanceA = Math.Min(
            double.Hypot(x - a.Start.X, y - a.Start.Y), double.Hypot(x - a.End.X, y - a.End.Y));
        var endpointDistanceB = Math.Min(
            double.Hypot(x - b.Start.X, y - b.Start.Y), double.Hypot(x - b.End.X, y - b.End.Y));
        var endpointDistance = Math.Min(endpointDistanceA, endpointDistanceB);
        var withinA = tA >= -endpointTolerance / lenA && tA <= 1 + endpointTolerance / lenA;
        var withinB = tB >= -endpointTolerance / lenB && tB <= 1 + endpointTolerance / lenB;
        var within = withinA && withinB;
        if (requireWithin && !within) throw new InvalidOperationException($"geometry.intersection.outsideSegments: intersection lies outside the finite segments (tA={tA:0.###}, tB={tB:0.###}, endpointTolerance={endpointTolerance:0.######}); disable requireWithinSegments for infinite lines.");
        var angle = VisionGeometryHelpers.NormalizeAngleDifference(a.AngleDeg, b.AngleDeg);
        var point=new VisionPoint2D(x,y);
        var intersectionType = endpointDistance <= endpointTolerance ? "endpoint" : within ? "withinSegments" : "infiniteLines";
        var diag=CoordinateValidation.Diagnostics(Type,("x",x),("y",y),("tA",tA),("tB",tB),("withinSegments",within),("intersectionType",intersectionType),("endpointDistanceA",endpointDistanceA),("endpointDistanceB",endpointDistanceB),("endpointDistance",endpointDistance),("endpointTolerance",endpointTolerance),("parallelToleranceDeg",tolerance),("angleDeg",angle),("lineALength",lenA),("lineBLength",lenB));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>
        {
            {"point",VisionValue.Point(point)}, {"x",VisionValue.Double(x)}, {"y",VisionValue.Double(y)},
            {"tA",VisionValue.Double(tA)}, {"tB",VisionValue.Double(tB)},
            {"withinSegments",VisionValue.Boolean(within)}, {"intersectionType",VisionValue.String(intersectionType)},
            {"endpointDistanceA",VisionValue.Double(endpointDistanceA)}, {"endpointDistanceB",VisionValue.Double(endpointDistanceB)},
            {"endpointDistance",VisionValue.Double(endpointDistance)}, {"angleDeg",VisionValue.Double(angle)},
            {"diagnostics",VisionValue.String(diag)}
        }, new Dictionary<string,object?>
        {
            ["x"] = Math.Round(x,3), ["y"] = Math.Round(y,3), ["tA"] = tA, ["tB"] = tB,
            ["withinSegments"] = within, ["intersectionType"] = intersectionType,
            ["endpointDistanceA"] = endpointDistanceA, ["endpointDistanceB"] = endpointDistanceB,
            ["endpointDistance"] = endpointDistance, ["diagnostics"] = diag
        }, [new VisionOverlay("intersection",VisionOverlayType.Point,X:x,Y:y,Stroke:"#eb2f96",StrokeWidth:3)]));
    }
}
public sealed class DistanceNode : IVisionNodeExecutor
{
    public string Type => "geometry.distance";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var a=CoordinateValidation.RequireFinitePoint(context.Require<VisionPoint2D>("pointA"),"pointA"); var b=CoordinateValidation.RequireFinitePoint(context.Require<VisionPoint2D>("pointB"),"pointB");
        var dx=CoordinateValidation.RequireFinite(b.X-a.X,"distance.dx"); var dy=CoordinateValidation.RequireFinite(b.Y-a.Y,"distance.dy");
        var metric=node.GetString("metric","euclidean").Trim().ToLowerInvariant();
        var sourceFrame=node.GetString("sourceFrame","Image").Trim();
        var sourceUnit=node.GetString("sourceUnit","px").Trim().ToLowerInvariant();
        if (sourceFrame.Length == 0) throw new InvalidOperationException("geometry.distance sourceFrame must not be empty.");
        if (sourceUnit.Length == 0) throw new InvalidOperationException("geometry.distance sourceUnit must not be empty.");
        if (sourceUnit != "px")
            throw new InvalidOperationException("geometry.distance.physicalUnitRequiresProvenance: Point2D carries no frame/unit provenance, so sourceUnit cannot promote pixel coordinates to a physical unit. Use coordinate.distance with traced VisionCoordinatePoint2D values produced by a calibration transform.");
        if (!sourceFrame.Equals("Image", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("geometry.distance.calibratedFrameRequiresPhysicalUnit: pixel coordinates in a calibrated frame cannot be reported as a physical distance; convert points explicitly or use coordinate.distance.");
        var distance=metric switch { "euclidean" => double.Hypot(dx, dy), "manhattan" => Math.Abs(dx)+Math.Abs(dy), _ => throw new InvalidOperationException("geometry.distance metric must be euclidean or manhattan.") };
        if (!double.IsFinite(distance)) throw new InvalidOperationException("geometry.distance produced a non-finite distance.");
        var midX = CoordinateValidation.RequireFinite(a.X + dx / 2, "distance.midX");
        var midY = CoordinateValidation.RequireFinite(a.Y + dy / 2, "distance.midY");
        var coincident = distance == 0;
        var angle=coincident ? 0 : Math.Atan2(dy,dx)*180/Math.PI; CoordinateValidation.RequireFinite(angle,"distance.angleDeg");
        var line=new VisionLine2D(a,b);
        var diag=CoordinateValidation.Diagnostics(Type,("distance",distance),("dx",dx),("dy",dy),("metric",metric),("midX",midX),("midY",midY),("angleDeg",angle),("coincident",coincident),("coordinateFrame",sourceFrame),("unit",sourceUnit));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["distance"] = VisionValue.Double(distance), ["dx"] = VisionValue.Double(dx), ["dy"] = VisionValue.Double(dy),
                ["midX"] = VisionValue.Double(midX), ["midY"] = VisionValue.Double(midY), ["angleDeg"] = VisionValue.Double(angle),
                ["coincident"] = VisionValue.Boolean(coincident), ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["distance"] = Math.Round(distance, 3), ["coincident"] = coincident,
                ["coordinateFrame"] = sourceFrame, ["unit"] = sourceUnit, ["diagnostics"] = diag
            },
            [VisionGeometryHelpers.OverlayLine("distance-line", line, "#722ed1", 1.5),
             new VisionOverlay("distance-label", VisionOverlayType.Text, Label: $"D={distance:0.00}{sourceUnit}", X: midX + 5, Y: midY - 5, Stroke: "#b37feb", StrokeWidth: 1)]));
    }
}
public sealed class AngleNode : IVisionNodeExecutor
{
    public string Type => "geometry.angle";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var a=context.Require<VisionLine2D>("lineA"); var b=context.Require<VisionLine2D>("lineB");
        var lenA=RequireAngleLine(a,"lineA"); var lenB=RequireAngleLine(b,"lineB");
        var tolerance = node.GetDouble("angleToleranceDeg", 0.01);
        if (!double.IsFinite(tolerance) || tolerance is < 0 or > 5)
            throw new InvalidOperationException("geometry.angle angleToleranceDeg must be finite and within 0..5 degrees.");
        var angle=VisionGeometryHelpers.NormalizeAngleDifference(a.AngleDeg,b.AngleDeg); CoordinateValidation.RequireFinite(angle,"angle");
        var signed=(b.AngleDeg-a.AngleDeg)%360d;
        if (signed >= 180d) signed -= 360d;
        if (signed < -180d) signed += 360d;
        CoordinateValidation.RequireFinite(signed,"signedAngleDeg");
        var parallel = angle <= tolerance || angle >= 180 - tolerance;
        var perpendicular = Math.Abs(angle - 90) <= tolerance;
        var diag=CoordinateValidation.Diagnostics(Type,("angleDeg",angle),("signedAngleDeg",signed),("signedAngleConvention","[-180,180); +180 maps to -180"),("acuteAngleConvention","min(|delta| mod 180, 180-|delta| mod 180)"),("lineAAngleDeg",a.AngleDeg),("lineBAngleDeg",b.AngleDeg),("lineALength",lenA),("lineBLength",lenB),("angleToleranceDeg",tolerance),("parallel",parallel),("perpendicular",perpendicular),("lineADirection",new[]{Math.Round((a.End.X-a.Start.X)/lenA,9),Math.Round((a.End.Y-a.Start.Y)/lenA,9)}),("lineBDirection",new[]{Math.Round((b.End.X-b.Start.X)/lenB,9),Math.Round((b.End.Y-b.Start.Y)/lenB,9)}));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["angle"] = VisionValue.Double(angle), ["signedAngleDeg"] = VisionValue.Double(signed),
                ["lineALength"] = VisionValue.Double(lenA), ["lineBLength"] = VisionValue.Double(lenB),
                ["parallel"] = VisionValue.Boolean(parallel), ["perpendicular"] = VisionValue.Boolean(perpendicular),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["angleDeg"] = Math.Round(angle, 3), ["signedAngleDeg"] = Math.Round(signed, 3),
                ["lineA"] = Math.Round(a.AngleDeg, 3), ["lineB"] = Math.Round(b.AngleDeg, 3),
                ["parallel"] = parallel, ["perpendicular"] = perpendicular, ["diagnostics"] = diag
            },
            [VisionGeometryHelpers.OverlayLine("angle-a", a, "#1677ff", 1.5),
             VisionGeometryHelpers.OverlayLine("angle-b", b, "#fa541c", 1.5)]));
    }

    private static double RequireAngleLine(VisionLine2D line, string name)
    {
        if (!double.IsFinite(line.Start.X) || !double.IsFinite(line.Start.Y) ||
            !double.IsFinite(line.End.X) || !double.IsFinite(line.End.Y))
            throw new InvalidOperationException($"geometry.angle.nonFiniteEndpoint:{name}: line endpoints must be finite.");
        var length = double.Hypot(line.End.X - line.Start.X, line.End.Y - line.Start.Y);
        if (!double.IsFinite(length) || length <= 0)
            throw new InvalidOperationException($"geometry.angle.degenerateLine:{name}: line length must be greater than zero.");
        return length;
    }
}
