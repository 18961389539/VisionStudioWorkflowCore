using VisionStudio.Engine.Algorithms;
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

public sealed class CaliperNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.caliper";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => MeasurementDefinitionValidation.SearchLine(node, catalog, connectedInputs);


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => ExecuteShared(context, node, cancellationToken, "edgeThreshold", 12, "none");

    internal static ValueTask<NodeExecutorResult> ExecuteShared(NodeExecutionContext context, NodeDefinition node,
        CancellationToken cancellationToken, string contrastParameter, double defaultContrast, string defaultRefine)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var nodeType = node.Type;
        var sourceImage = context.RequireImage("image");
        if (sourceImage.Mat.Empty())
            throw new InvalidOperationException("Caliper measurement requires a non-empty image.");

        var search = SubpixelEdgeCore.ResolveSearchLine(context, node);
        var sampleWidth = SubpixelEdgeCore.NormalizeSampleWidth(SubpixelEdgeCore.ClampedIntParameter(node, "sampleWidth", 5, 1, 99));
        var minContrast = Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, contrastParameter, defaultContrast));
        if (minContrast > 255)
            throw new InvalidOperationException($"{nodeType} {contrastParameter} must be within 0..255 in normalized 8-bit gray levels.");
        var inputBitDepth = node.GetInt("inputBitDepth", 0);
        if (inputBitDepth != 0 && inputBitDepth is < 8 or > 16)
            throw new InvalidOperationException($"{nodeType} inputBitDepth must be 0 (auto) or within 8..16.");
        var sourceDepth = sourceImage.Mat.Depth();
        var sourceBitDepth = inputBitDepth > 0 ? inputBitDepth : sourceDepth == MatType.CV_16U ? 16 : 8;
        var normalizationMode = sourceDepth == MatType.CV_8U ? "identity-8bit"
            : sourceDepth == MatType.CV_16U
                ? inputBitDepth > 0 ? $"uint16-{inputBitDepth}bit-to-8bit" : "uint16-full-range-to-8bit"
                : "numeric-saturate-to-8bit";
        var polarity = SubpixelEdgeCore.ChoiceParameter(node, "polarity", "any", "any", "rising", "falling");
        var direction = SubpixelEdgeCore.ChoiceParameter(node, "direction", "strongest", "strongest", "firstfromstart", "firstfromend");
        var refine = SubpixelEdgeCore.ChoiceParameter(node, "refine", defaultRefine, "none", "parabolic");
        var sigma = SubpixelEdgeCore.SigmaParameter(node);
        var roi = ContourNodesHelper.ResolveRoi(context, node);

        Mat? mask = null;
        try
        {
            if (roi is not null)
                mask = roi.BuildMaskForMeasurement(sourceImage.Mat.Size(), cancellationToken);
            var gray = PreprocessImageHelpers.ToGray8(sourceImage.Mat, out var autoGray, out var owned, inputBitDepth > 0 ? inputBitDepth : null);
            try
            {
                if (MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y) < 2)
                    throw new InvalidOperationException("The search line is too short (minimum 2 px).");
                var (start, end, clamped, intersects) = SubpixelEdgeCore.ClampLine(search.Start, search.End, gray.Cols, gray.Rows);
                var clippedLine = new VisionLine2D(start, end);
                var searchLine = intersects ? clippedLine : search;
                var clippedLength = MeasurementMath.Hypot(end.X - start.X, end.Y - start.Y);
                // measure.caliper 需要候选集来判定歧义，不能只在诊断捕获开启时才收集。
                var candidates = CaliperEdgeDiagnosticCapture.Enabled || nodeType == "measure.caliper" ? new List<CaliperEdgeCandidate>() : null;
                double[] profile = [];
                var spacing = 0d;
                var edge = !intersects
                    ? SubpixelEdgeCore.EdgeResult.NotFound("search-line-outside-image")
                    : clippedLength < 2
                        ? SubpixelEdgeCore.EdgeResult.NotFound("search-line-clipped-too-short")
                        : SampleAndFind();
                var filter = ProfileFilter(profile, sigma);
                SubpixelEdgeCore.EdgeResult SampleAndFind()
                {
                    profile = SubpixelEdgeCore.SampleProfile(gray, mask, start, end, sampleWidth, out _, out spacing, cancellationToken);
                    return SubpixelEdgeCore.FindEdge(profile, spacing, polarity, minContrast, direction, refine, sigma, cancellationToken, candidates);
                }
                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(sourceImage.CloneOwned()),
                    ["found"] = VisionValue.Boolean(edge.Found),
                    ["searchLine"] = VisionValue.Line(searchLine),
                    ["sampleCount"] = VisionValue.Integer(edge.SampleCount),
                    ["sourceBitDepth"] = VisionValue.Integer(sourceBitDepth),
                    ["normalizationMode"] = VisionValue.String(normalizationMode),
                    ["contrastUnit"] = VisionValue.String("normalized-8bit-gray-levels")
                };
                if (nodeType == "feature.edgeSubpixel")
                {
                    var fallbackUsed = profile.Length > 0 && profile.Length < 8;
                    outputs["searchLineSource"] = VisionValue.String(context.TryGetValue("searchLine", out _) ? "port" : "parameters");
                    outputs["effectiveSampleWidth"] = VisionValue.Integer(sampleWidth);
                    outputs["filterBackend"] = VisionValue.String(filter.Backend);
                    outputs["effectiveSigma"] = VisionValue.Double(filter.EffectiveSigma);
                    outputs["fallbackUsed"] = VisionValue.Boolean(fallbackUsed);
                    outputs["fallbackReason"] = VisionValue.String(fallbackUsed ? "short-profile-gradient" : filter.FallbackReason);
                }
                var overlays = new List<VisionOverlay>();
                if (intersects) overlays.Add(VisionGeometryHelpers.OverlayLine((nodeType == "feature.edgeSubpixel" ? "edge-search" : "caliper-search"), searchLine, "#597ef7", 1.5));
                VisionPoint2D? edgePoint = null;
                if (edge.Found)
                {
                    edgePoint = SubpixelEdgeCore.Locate(start, end, edge.Position);
                    outputs["point"] = VisionValue.Point(edgePoint.Value);
                    outputs["strength"] = VisionValue.Double(edge.Strength);
                    if (double.IsFinite(edge.FitError) && edge.FitError >= 0)
                        outputs["fitError"] = VisionValue.Double(edge.FitError);
                    overlays.Add(new VisionOverlay(nodeType == "feature.edgeSubpixel" ? "edge-subpixel" : "caliper-edge", VisionOverlayType.Point,
                        X: edgePoint.Value.X, Y: edgePoint.Value.Y, Stroke: "#f5222d", StrokeWidth: 3));
                    overlays.Add(new VisionOverlay("caliper-label", VisionOverlayType.Text,
                        Label: $"G={edge.Strength:0.0}", X: edgePoint.Value.X + 7, Y: edgePoint.Value.Y - 7,
                        Stroke: "#ff7875", StrokeWidth: 1));
                }

                var found = edge.Found;
                var reason = edge.Reason;
                if (nodeType == "measure.caliper")
                {
                    var requestedLength = MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y);
                    outputs["requestedSearchLine"] = VisionValue.Line(search);
                    outputs["effectiveSearchLine"] = VisionValue.Line(searchLine);
                    outputs["clippedLengthRatio"] = VisionValue.Double(requestedLength > 0 ? clippedLength / requestedLength : 0);
                    // 短剖面会退到忽略 sigma 的托管梯度：把实际滤波器/有效 sigma 显式化，
                    // 避免同一参数在不同图像尺寸下产生无法解释的定位差异。
                    outputs["filterBackend"] = VisionValue.String(filter.Backend);
                    outputs["effectiveSigma"] = VisionValue.Double(filter.EffectiveSigma);
                    outputs["fallbackReason"] = VisionValue.String(filter.FallbackReason);
                    outputs["reason"] = VisionValue.String(reason);
                    var ambiguityMargin = Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, "ambiguityMargin", 0));
                    var rivals = candidates is null || !edge.Found
                        ? []
                        : candidates.Where(candidate => Math.Sign(candidate.Amplitude) == Math.Sign(edge.Strength)
                                && Math.Abs(candidate.Position - edge.Position) > 1e-9)
                            .OrderByDescending(candidate => Math.Abs(candidate.Amplitude)).ToArray();
                    outputs["candidateCount"] = VisionValue.Integer(candidates?.Count ?? 0);
                    if (candidates is null || candidates.Count == 0)
                    {
                        outputs["ambiguous"] = VisionValue.Boolean(false);
                    }
                    else
                    {
                        var runnerUp = rivals.Length == 0 ? (CaliperEdgeCandidate?)null : rivals[0];
                        var margin = runnerUp is null ? double.PositiveInfinity : Math.Abs(edge.Strength) - Math.Abs(runnerUp.Amplitude);
                        var ambiguous = ambiguityMargin > 0 && runnerUp is not null && margin < ambiguityMargin;
                        outputs["ambiguous"] = VisionValue.Boolean(ambiguous);
                        if (double.IsFinite(margin)) outputs["strengthMargin"] = VisionValue.Double(margin);
                        if (runnerUp is not null) outputs["runnerUpPoint"] = VisionValue.Point(SubpixelEdgeCore.Locate(start, end, runnerUp.Position));
                        if (ambiguous)
                        {
                            // 强度余量低于门限时两个候选都可能才是真边缘：不给出唯一测量点，让下游显式处理。
                            found = false;
                            reason = "ambiguous-edge";
                            outputs["found"] = VisionValue.Boolean(false);
                            outputs["reason"] = VisionValue.String(reason);
                            outputs.Remove("point");
                            outputs.Remove("strength");
                            outputs.Remove("fitError");
                            overlays.RemoveAll(overlay => overlay.Id is "caliper-edge" or "caliper-label");
                        }
                    }
                }

                if (candidates is not null)
                {
                    int? selectedIndex = candidates.Count == 0 ? null : direction switch
                    {
                        "firstfromstart" => Enumerable.Range(0, candidates.Count).MinBy(i => candidates[i].Position),
                        "firstfromend" => Enumerable.Range(0, candidates.Count).MaxBy(i => candidates[i].Position),
                        _ => Enumerable.Range(0, candidates.Count).MaxBy(i => Math.Abs(candidates[i].Amplitude))
                    };
                    CaliperEdgeDiagnosticCapture.Publish(new(gray.Cols, gray.Rows, sourceImage.CoordinateFrame,
                        search.Start, search.End, intersects ? start : null, intersects ? end : null, clamped,
                        intersects ? MeasurementMath.Hypot(start.X - search.Start.X, start.Y - search.Start.Y) : 0,
                        spacing, minContrast, sampleWidth, polarity, direction, refine, edge.Found, edge.Reason,
                        profile, candidates, selectedIndex, edge.Found ? edge.Position : null, edgePoint,
                        edge.Found ? edge.Strength : null,
                        edge.Found && double.IsFinite(edge.FitError) && edge.FitError >= 0 ? edge.FitError : null));
                }

                var baseDiagnosticFields = new List<(string Key, object? Value)>
                {
                    ("found", found), ("reason", reason), ("sampleCount", edge.SampleCount),
                    ("polarity", polarity), ("direction", direction), ("refine", refine), ("sigma", sigma),
                    (contrastParameter, minContrast), ("sampleWidth", sampleWidth),
                    ("sourceBitDepth", sourceBitDepth), ("normalizationMode", normalizationMode),
                    ("contrastUnit", "normalized-8bit-gray-levels"),
                    ("lineClampedToImage", clamped), ("roi", roi?.Type.ToString() ?? "FullImage")
                };
                if (nodeType == "feature.edgeSubpixel")
                {
                    baseDiagnosticFields.Add(("searchLineSource", context.TryGetValue("searchLine", out _) ? "port" : "parameters"));
                    baseDiagnosticFields.Add(("effectiveSampleWidth", sampleWidth));
                    baseDiagnosticFields.Add(("fallbackUsed", profile.Length > 0 && profile.Length < 8));
                    baseDiagnosticFields.Add(("fallbackReason", profile.Length > 0 && profile.Length < 8 ? "short-profile-gradient" : filter.FallbackReason));
                    baseDiagnosticFields.Add(("filterBackend", filter.Backend));
                    baseDiagnosticFields.Add(("effectiveSigma", filter.EffectiveSigma));
                    baseDiagnosticFields.Add(("shortProfileSegments", filter.ShortSegments));
                    baseDiagnosticFields.Add(("longProfileSegments", filter.LongSegments));
                }
                else if (nodeType == "measure.caliper")
                {
                    baseDiagnosticFields.Add(("filterBackend", filter.Backend));
                    baseDiagnosticFields.Add(("effectiveSigma", filter.EffectiveSigma));
                    baseDiagnosticFields.Add(("fallbackReason", filter.FallbackReason));
                    baseDiagnosticFields.Add(("shortProfileSegments", filter.ShortSegments));
                    baseDiagnosticFields.Add(("longProfileSegments", filter.LongSegments));
                }
                // 单个可反序列化 JSON：此前 edgeSubpixel 把两段 JSON 用空格拼接，调用方无法一次解析。
                var diag = CoordinateValidation.Diagnostics(nodeType, [.. baseDiagnosticFields]);
                outputs["diagnostics"] = VisionValue.String(diag);
                return ValueTask.FromResult(new NodeExecutorResult(outputs,
                    new Dictionary<string, object?>
                    {
                        ["found"] = found,
                        ["reason"] = reason,
                        ["position"] = found ? Math.Round(edge.Position, 4) : null,
                        ["x"] = found ? Math.Round(edgePoint!.Value.X, 4) : null,
                        ["y"] = found ? Math.Round(edgePoint!.Value.Y, 4) : null,
                        ["strength"] = found ? Math.Round(edge.Strength, 3) : null,
                        ["fitError"] = found && double.IsFinite(edge.FitError) && edge.FitError >= 0 ? Math.Round(edge.FitError, 4) : null,
                        ["sampleCount"] = edge.SampleCount,
                        ["polarity"] = polarity,
                        ["direction"] = direction,
                        ["refine"] = refine,
                        ["sigma"] = sigma,
                        ["filterBackend"] = filter.Backend,
                        ["effectiveSigma"] = filter.EffectiveSigma,
                        ["fallbackReason"] = filter.FallbackReason,
                        [contrastParameter] = minContrast,
                        ["sampleWidth"] = sampleWidth,
                        ["sourceBitDepth"] = sourceBitDepth, ["normalizationMode"] = normalizationMode,
                        ["contrastUnit"] = "normalized-8bit-gray-levels",
                        ["lineClampedToImage"] = clamped,
                        ["autoGray"] = autoGray,
                        ["roi"] = roi?.Type.ToString() ?? "FullImage",
                        ["diagnostics"] = diag
                    }, overlays));
            }
            finally { owned?.Dispose(); }
        }
        finally { mask?.Dispose(); }
    }

    /// <summary>
    /// 与 JLVisionEdgeMeasurement 的 8 样本闸门保持一致：短剖面走 local-gradient（忽略 sigma），
    /// 长剖面走高斯；混合剖面两者都有。输出证据而不是让参数“看似生效”。
    /// </summary>
    private static (string Backend, double EffectiveSigma, string FallbackReason, int ShortSegments, int LongSegments) ProfileFilter(
        double[] profile, double sigma)
    {
        var shortSegments = 0;
        var longSegments = 0;
        for (var index = 0; index < profile.Length;)
        {
            while (index < profile.Length && !double.IsFinite(profile[index])) index++;
            var start = index;
            while (index < profile.Length && double.IsFinite(profile[index])) index++;
            var length = index - start;
            if (length >= 8) longSegments++;
            else if (length >= 3) shortSegments++;
        }
        var backend = longSegments > 0 && shortSegments > 0 ? "mixed"
            : longSegments > 0 ? "gaussian"
            : shortSegments > 0 ? "local-gradient"
            : "none";
        var fallbackReason = shortSegments > 0
            ? longSegments > 0 ? "mixed-short-profile" : "short-profile-gradient"
            : "none";
        return (backend, longSegments > 0 ? sigma : 0, fallbackReason, shortSegments, longSegments);
    }
}

public sealed class RotatedRectangleNode : IVisionNodeExecutor
{
    public string Type => "measure.rotatedRect";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var sourceImage = context.RequireImage("image");
        var minArea = node.GetDouble("minArea", 500);
        if (!double.IsFinite(minArea) || minArea <= 0) throw new InvalidOperationException("measure.rotatedRect minArea must be finite and > 0.");
        var unit = (node.GetString("unit", "px") ?? "px").Trim();
        if (unit.Length is < 1 or > 16) throw new InvalidOperationException("measure.rotatedRect unit must be 1..16 characters.");
        // 像素量不能直接当物理尺寸放行；本节点没有标定来源，手填物理单位也不能证明尺度。
        var dimensionalUseAllowed = false;
        var dimensionalUseBlockedReason = string.Equals(unit, "px", StringComparison.OrdinalIgnoreCase)
            ? "pixel-unit"
            : "no-calibration-evidence";
        var roi = node.GetRoi();

        using var gray = VisionGeometryHelpers.ToGray(sourceImage.Mat);
        using var analysis = VisionGeometryHelpers.ApplyRoi(gray, roi);
        JLVisionOperators.FindContours(analysis, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var areas = contours.Select(contour => JLVisionOperators.ContourArea(contour)).ToArray();
        var candidates = contours.Select((contour, index) => (Contour: contour, Area: areas[index], Index: index))
            .Where(x => x.Area >= minArea)
            .OrderByDescending(x => x.Area)
            .ToArray();
        var selectedIndex = candidates.Length > 0 ? candidates[0].Index : -1;
        var filteredCount = contours.Length - candidates.Length;

        if (candidates.Length == 0)
        {
            if (contours.Length == 0)
                throw new InvalidOperationException("measure.rotatedRect.noContours: no external contour was found in the analysis region.");
            var largest = areas.Length > 0 ? areas.Max() : 0;
            throw new InvalidOperationException(
                $"measure.rotatedRect.allContoursBelowMinArea: {contours.Length} contour(s) found, all below minArea={minArea:0.##} (largest={largest:0.##}, filtered={filteredCount}). Lower minArea or check the threshold.");
        }

        var best = candidates[0];

        // ROI 触边检测：轮廓贴到 ROI 边界时，最小矩形仍可能“正常返回”，但工件已被裁掉一部分。
        var roiBounds = RoiAxisAlignedBounds(roi);
        var touchesRoiBoundary = false;
        var roiBoundaryDistance = double.PositiveInfinity;
        foreach (var point in best.Contour)
        {
            var distance = RoiBoundaryDistance(roi, new VisionPoint2D(point.X, point.Y), roiBounds);
            if (distance is not { } value) continue;
            roiBoundaryDistance = Math.Min(roiBoundaryDistance, value);
            if (value <= 1.0) touchesRoiBoundary = true;
        }
        var roiBoundaryBasis = roi?.Type switch
        {
            null => "none",
            VisionRoiType.Rectangle => "axis-aligned-roi-bounds",
            VisionRoiType.Circle => "true-circle-boundary",
            VisionRoiType.Polygon => "true-polygon-boundary",
            VisionRoiType.Brush => "true-brush-stroke-boundary",
            _ => "axis-aligned-roi-bounds"
        };

        var rr = JLVisionOperators.MinAreaRect(best.Contour);
        var rectangle = new VisionRectangle2D(rr.Center.X, rr.Center.Y, rr.Size.Width, rr.Size.Height, rr.Angle);
        var points = rr.Points().Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray();
        var overlays = new[]
        {
            new VisionOverlay("rotated-rect", VisionOverlayType.Polygon, Points: points, Stroke: "#fa8c16", StrokeWidth: 2.5),
            new VisionOverlay("rotated-rect-center", VisionOverlayType.Point, X: rectangle.X, Y: rectangle.Y, Stroke: "#ff4d4f", StrokeWidth: 2),
            new VisionOverlay("rotated-rect-label", VisionOverlayType.Text, Label: $"{rectangle.Width:0.0}×{rectangle.Height:0.0} @{rectangle.AngleDeg:0.0}°", X: rectangle.X + 8, Y: rectangle.Y - 8, Stroke: "#ffc069", StrokeWidth: 1)
        };

        var rotatedRectOutputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(sourceImage),
                ["rectangle"] = VisionValue.Rectangle(rectangle),
                ["center"] = VisionValue.Point(new VisionPoint2D(rectangle.X, rectangle.Y)),
                ["pose"] = VisionValue.Pose(new VisionPose2D(rectangle.X, rectangle.Y, rectangle.AngleDeg)),
                ["angle"] = VisionValue.Double(rectangle.AngleDeg),
                ["width"] = VisionValue.Double(rectangle.Width),
                ["height"] = VisionValue.Double(rectangle.Height),
                ["area"] = VisionValue.Double(best.Area),
                ["aspectRatio"] = VisionValue.Double(Math.Max(rectangle.Width, rectangle.Height) / Math.Max(1e-9, Math.Min(rectangle.Width, rectangle.Height))),
                ["candidateCount"] = VisionValue.Integer(contours.Length),
                ["filteredCount"] = VisionValue.Integer(filteredCount),
                ["selectedIndex"] = VisionValue.Integer(selectedIndex),
                ["selectionRule"] = VisionValue.String("largestArea"),
                ["unit"] = VisionValue.String(unit),
                ["dimensionalUseAllowed"] = VisionValue.Boolean(dimensionalUseAllowed),
                ["dimensionalUseBlockedReason"] = VisionValue.String(dimensionalUseBlockedReason),
                ["roiApplied"] = VisionValue.Boolean(roiBounds is not null),
                ["touchesRoiBoundary"] = VisionValue.Boolean(touchesRoiBoundary),
                ["roiBoundaryBasis"] = VisionValue.String(roiBoundaryBasis),
                ["roiTouchReason"] = VisionValue.String(!touchesRoiBoundary ? "none" : "contour-touches-roi-boundary"),
                ["diagnostics"] = VisionValue.String(CoordinateValidation.Diagnostics(Type, ("width", rectangle.Width), ("height", rectangle.Height), ("angleDeg", rectangle.AngleDeg), ("contourArea", best.Area), ("minArea", minArea), ("candidateContours", contours.Length), ("filteredContours", filteredCount), ("selectedIndex", selectedIndex), ("unit", unit), ("dimensionalUseAllowed", dimensionalUseAllowed), ("dimensionalUseBlockedReason", dimensionalUseBlockedReason), ("roiApplied", roiBounds is not null), ("touchesRoiBoundary", touchesRoiBoundary), ("roiBoundaryDistancePx", double.IsFinite(roiBoundaryDistance) ? roiBoundaryDistance : null)))
            };
        if (double.IsFinite(roiBoundaryDistance))
            rotatedRectOutputs["roiBoundaryDistancePx"] = VisionValue.Double(roiBoundaryDistance);
        return ValueTask.FromResult(new NodeExecutorResult(
            rotatedRectOutputs,
            new Dictionary<string, object?>
            {
                ["center"] = $"({rectangle.X:0.0},{rectangle.Y:0.0})",
                ["width"] = Math.Round(rectangle.Width, 2),
                ["height"] = Math.Round(rectangle.Height, 2),
                ["angleDeg"] = Math.Round(rectangle.AngleDeg, 2),
                ["contourArea"] = Math.Round(best.Area, 2),
                ["candidateCount"] = contours.Length, ["filteredCount"] = filteredCount,
                ["selectedIndex"] = selectedIndex, ["selectionRule"] = "largestArea",
                ["unit"] = unit, ["dimensionalUseAllowed"] = dimensionalUseAllowed,
                ["dimensionalUseBlockedReason"] = dimensionalUseBlockedReason,
                ["roiApplied"] = roiBounds is not null, ["touchesRoiBoundary"] = touchesRoiBoundary,
                ["roiBoundaryDistancePx"] = double.IsFinite(roiBoundaryDistance) ? roiBoundaryDistance : null
            },
            overlays));
    }

    /// <summary>轮廓点到 ROI 真实边界的距离；圆形/多边形/笔刷不再用轴对齐包络误判触边。</summary>
    private static double? RoiBoundaryDistance(VisionRoi? roi, VisionPoint2D point,
        (double Left, double Top, double Right, double Bottom)? bounds)
    {
        if (roi is null) return null;
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle when bounds is { } rectangle:
                return Math.Min(Math.Min(point.X - rectangle.Left, rectangle.Right - point.X),
                    Math.Min(point.Y - rectangle.Top, rectangle.Bottom - point.Y));
            case VisionRoiType.Circle:
            {
                var centerX = roi.X ?? 0; var centerY = roi.Y ?? 0; var radius = roi.Radius ?? 0;
                return Math.Abs(MeasurementMath.Hypot(point.X - centerX, point.Y - centerY) - radius);
            }
            case VisionRoiType.Polygon when roi.Points is { Count: > 0 } points:
                return DistanceToPolyline(point, points.Select(p => new VisionPoint2D(p.X, p.Y)).ToArray(), closed: true);
            case VisionRoiType.Brush when roi.Strokes is { Count: > 0 } strokes:
            {
                var best = double.PositiveInfinity;
                foreach (var stroke in strokes)
                {
                    if (stroke.Points.Count == 0) continue;
                    var half = Math.Max(0, stroke.Width) / 2;
                    best = Math.Min(best, Math.Max(0,
                        DistanceToPolyline(point, stroke.Points.Select(p => new VisionPoint2D(p.X, p.Y)).ToArray(), closed: false) - half));
                }
                return double.IsFinite(best) ? best : null;
            }
            default:
                return bounds is { } fallback
                    ? Math.Min(Math.Min(point.X - fallback.Left, fallback.Right - point.X),
                        Math.Min(point.Y - fallback.Top, fallback.Bottom - point.Y))
                    : null;
        }
    }

    private static double DistanceToPolyline(VisionPoint2D point, IReadOnlyList<VisionPoint2D> points, bool closed)
    {
        var best = double.PositiveInfinity;
        var segments = closed ? points.Count : points.Count - 1;
        for (var index = 0; index < segments; index++)
        {
            var a = points[index]; var b = points[(index + 1) % points.Count];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var lengthSquared = dx * dx + dy * dy;
            var t = lengthSquared > 1e-18
                ? Math.Clamp(((point.X - a.X) * dx + (point.Y - a.Y) * dy) / lengthSquared, 0, 1)
                : 0;
            best = Math.Min(best, MeasurementMath.Hypot(point.X - (a.X + t * dx), point.Y - (a.Y + t * dy)));
        }
        return best;
    }

    /// <summary>ROI 的轴对齐包络：矩形/圆/多边形/笔刷都用同一包络判断“轮廓是否贴边”。</summary>
    private static (double Left, double Top, double Right, double Bottom)? RoiAxisAlignedBounds(VisionRoi? roi)
    {
        if (roi is null) return null;
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
            {
                var left = roi.X ?? 0;
                var top = roi.Y ?? 0;
                return (left, top, left + (roi.Width ?? 0), top + (roi.Height ?? 0));
            }
            case VisionRoiType.Circle:
            {
                var centerX = roi.X ?? 0;
                var centerY = roi.Y ?? 0;
                var radius = roi.Radius ?? 0;
                return (centerX - radius, centerY - radius, centerX + radius, centerY + radius);
            }
            case VisionRoiType.Polygon when roi.Points is { Count: > 0 } points:
                return (points.Min(point => point.X), points.Min(point => point.Y),
                    points.Max(point => point.X), points.Max(point => point.Y));
            case VisionRoiType.Brush when roi.Strokes is { Count: > 0 } strokes:
            {
                var half = strokes.Max(stroke => Math.Max(0, stroke.Width) / 2);
                var all = strokes.SelectMany(stroke => stroke.Points).ToArray();
                if (all.Length == 0) return null;
                return (all.Min(point => point.X) - half, all.Min(point => point.Y) - half,
                    all.Max(point => point.X) + half, all.Max(point => point.Y) + half);
            }
            default:
                return null;
        }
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
