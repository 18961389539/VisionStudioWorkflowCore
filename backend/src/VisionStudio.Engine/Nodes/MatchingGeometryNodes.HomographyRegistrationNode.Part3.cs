using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed partial class HomographyRegistrationNode
{
    private sealed record SpatialCoverageMetrics(
        double SourceInlierHullCoverage,
        double TargetInlierHullCoverage,
        double OccupiedGridRatio,
        double MaxEmptyGridRatio,
        double ExtrapolationDistance);

    private sealed record BidirectionalErrorMetrics(
        double ForwardReprojRms,
        double ForwardMaxError,
        double BackwardReprojRms,
        double BackwardMaxError,
        double SymmetricTransferRms,
        double SymmetricTransferMaxError,
        double MaxLocalError);

    private sealed record RiskMapCell(
        int Row,
        int Col,
        double X,
        double Y,
        double Width,
        double Height,
        string Zone,
        int InlierCount,
        double LocalErrorPx,
        double UncertaintyPx,
        double HullDistancePx);

    private sealed record RiskMapMetrics(
        string RiskMapJson,
        double VerifiedRegionRatio,
        double InterpolationRegionRatio,
        double ExtrapolationRegionRatio,
        double HighRiskRegionRatio,
        IReadOnlyList<RiskMapCell> Cells,
        int GridCols,
        int GridRows,
        double DomainX,
        double DomainY,
        double DomainWidth,
        double DomainHeight);

    private sealed record QueryPointRisk(
        int Index,
        double X,
        double Y,
        string Zone,
        bool InVerifiedRegion,
        double UncertaintyPx,
        double HullDistancePx);

    private static (double MinX, double MinY, double Width, double Height) ResolveReferenceDomain(
        IReadOnlyList<VisionPoint2D> points, int? canvasWidth, int? canvasHeight)
    {
        if (canvasWidth is > 0 && canvasHeight is > 0)
            return (0d, 0d, canvasWidth.Value, canvasHeight.Value);
        var minX = points.Min(p => p.X);
        var maxX = points.Max(p => p.X);
        var minY = points.Min(p => p.Y);
        var maxY = points.Max(p => p.Y);
        return (minX, minY, Math.Max(1e-6, maxX - minX), Math.Max(1e-6, maxY - minY));
    }

    private static SpatialCoverageMetrics ComputeSpatialCoverage(
        IReadOnlyList<VisionPoint2D> sourcePoints,
        IReadOnlyList<VisionPoint2D> targetPoints,
        byte[] inlierMask,
        int? canvasWidth,
        int? canvasHeight,
        int gridCols,
        int gridRows)
    {
        var inlierSources = new List<VisionPoint2D>();
        var inlierTargets = new List<VisionPoint2D>();
        for (var i = 0; i < sourcePoints.Count; i++)
        {
            if (inlierMask[i] != 0)
            {
                inlierSources.Add(sourcePoints[i]);
                inlierTargets.Add(targetPoints[i]);
            }
        }

        if (inlierSources.Count == 0)
            return new SpatialCoverageMetrics(0, 0, 0, 1, 0);

        var (srcX, srcY, srcW, srcH) = ResolveReferenceDomain(sourcePoints, canvasWidth, canvasHeight);
        var (dstX, dstY, dstW, dstH) = ResolveReferenceDomain(targetPoints, canvasWidth, canvasHeight);
        var srcDomainArea = Math.Max(1e-9, srcW * srcH);
        var dstDomainArea = Math.Max(1e-9, dstW * dstH);

        var srcHull = ConvexHull(inlierSources);
        var dstHull = ConvexHull(inlierTargets);
        var srcHullArea = PolygonArea(srcHull);
        var dstHullArea = PolygonArea(dstHull);
        var sourceInlierHullCoverage = Math.Clamp(srcHullArea / srcDomainArea, 0d, 1d);
        var targetInlierHullCoverage = Math.Clamp(dstHullArea / dstDomainArea, 0d, 1d);

        var occupied = new bool[gridRows, gridCols];
        var cellW = srcW / gridCols;
        var cellH = srcH / gridRows;
        var occupiedCount = 0;
        foreach (var pt in inlierSources)
        {
            var col = Math.Clamp((int)Math.Floor((pt.X - srcX) / cellW), 0, gridCols - 1);
            var row = Math.Clamp((int)Math.Floor((pt.Y - srcY) / cellH), 0, gridRows - 1);
            if (!occupied[row, col])
            {
                occupied[row, col] = true;
                occupiedCount++;
            }
        }

        var totalCells = gridRows * gridCols;
        var occupiedGridRatio = (double)occupiedCount / totalCells;
        var maxEmptyComponent = LargestEmptyGridComponent(occupied, gridRows, gridCols);
        var maxEmptyGridRatio = (double)maxEmptyComponent / totalCells;

        var domainCorners = new[]
        {
            new VisionPoint2D(srcX, srcY),
            new VisionPoint2D(srcX + srcW, srcY),
            new VisionPoint2D(srcX + srcW, srcY + srcH),
            new VisionPoint2D(srcX, srcY + srcH)
        };
        var extrapolationDistance = 0d;
        foreach (var corner in domainCorners)
        {
            var d = DistanceToConvexHull(corner, srcHull);
            if (d > extrapolationDistance) extrapolationDistance = d;
        }

        return new SpatialCoverageMetrics(
            sourceInlierHullCoverage,
            targetInlierHullCoverage,
            occupiedGridRatio,
            maxEmptyGridRatio,
            extrapolationDistance);
    }

    private static int LargestEmptyGridComponent(bool[,] occupied, int rows, int cols)
    {
        var visited = new bool[rows, cols];
        var queue = new Queue<(int R, int C)>();
        var largest = 0;
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                if (occupied[r, c] || visited[r, c]) continue;
                var size = 0;
                visited[r, c] = true;
                queue.Enqueue((r, c));
                while (queue.Count > 0)
                {
                    var (cr, cc) = queue.Dequeue();
                    size++;
                    if (cr > 0 && !occupied[cr - 1, cc] && !visited[cr - 1, cc]) { visited[cr - 1, cc] = true; queue.Enqueue((cr - 1, cc)); }
                    if (cr + 1 < rows && !occupied[cr + 1, cc] && !visited[cr + 1, cc]) { visited[cr + 1, cc] = true; queue.Enqueue((cr + 1, cc)); }
                    if (cc > 0 && !occupied[cr, cc - 1] && !visited[cr, cc - 1]) { visited[cr, cc - 1] = true; queue.Enqueue((cr, cc - 1)); }
                    if (cc + 1 < cols && !occupied[cr, cc + 1] && !visited[cr, cc + 1]) { visited[cr, cc + 1] = true; queue.Enqueue((cr, cc + 1)); }
                }
                if (size > largest) largest = size;
            }
        }
        return largest;
    }

    private static BidirectionalErrorMetrics ComputeBidirectionalErrors(
        double[] h,
        IReadOnlyList<VisionPoint2D> sourcePoints,
        IReadOnlyList<VisionPoint2D> targetPoints,
        byte[] inlierMask,
        out double[] perPointMaxLocalError)
    {
        perPointMaxLocalError = new double[sourcePoints.Count];
        var hInv = Invert3x3(h);
        var inlierCount = 0;
        double fwdSq = 0, bwdSq = 0, symSq = 0;
        double fwdMax = 0, bwdMax = 0, symMax = 0, maxLocal = 0;

        for (var i = 0; i < sourcePoints.Count; i++)
        {
            if (inlierMask[i] == 0) continue;
            inlierCount++;
            var s = sourcePoints[i];
            var t = targetPoints[i];

            var fwdErr = ProjectError(h, s, t);
            var bwdErr = hInv is not null ? ProjectError(hInv, t, s) : fwdErr;
            var symErr = Math.Sqrt(0.5 * (fwdErr * fwdErr + bwdErr * bwdErr));
            var localMax = Math.Max(fwdErr, bwdErr);
            perPointMaxLocalError[i] = localMax;

            fwdSq += fwdErr * fwdErr;
            bwdSq += bwdErr * bwdErr;
            symSq += symErr * symErr;
            if (fwdErr > fwdMax) fwdMax = fwdErr;
            if (bwdErr > bwdMax) bwdMax = bwdErr;
            if (symErr > symMax) symMax = symErr;
            if (localMax > maxLocal) maxLocal = localMax;
        }

        if (inlierCount == 0)
            return new BidirectionalErrorMetrics(0, 0, 0, 0, 0, 0, 0);

        return new BidirectionalErrorMetrics(
            Math.Sqrt(fwdSq / inlierCount),
            fwdMax,
            Math.Sqrt(bwdSq / inlierCount),
            bwdMax,
            Math.Sqrt(symSq / inlierCount),
            symMax,
            maxLocal);
    }

    private static double ProjectError(double[] h, VisionPoint2D from, VisionPoint2D to)
    {
        var w = h[6] * from.X + h[7] * from.Y + h[8];
        if (!double.IsFinite(w) || Math.Abs(w) < 1e-12) return 1e6;
        var u = (h[0] * from.X + h[1] * from.Y + h[2]) / w;
        var v = (h[3] * from.X + h[4] * from.Y + h[5]) / w;
        if (!double.IsFinite(u) || !double.IsFinite(v)) return 1e6;
        return Math.Sqrt((u - to.X) * (u - to.X) + (v - to.Y) * (v - to.Y));
    }

    private static double[]? Invert3x3(double[] m)
    {
        var a = m[0]; var b = m[1]; var c = m[2];
        var d = m[3]; var e = m[4]; var f = m[5];
        var g = m[6]; var h = m[7]; var i = m[8];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-15) return null;
        return
        [
            (e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det,
            (f * g - d * i) / det, (a * i - c * g) / det, (c * d - a * f) / det,
            (d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det
        ];
    }

    private static RiskMapMetrics BuildRiskMap(
        double[] h,
        IReadOnlyList<VisionPoint2D> sourcePoints,
        IReadOnlyList<VisionPoint2D> targetPoints,
        byte[] inlierMask,
        double[] perPointLocalErrors,
        double thresholdPx,
        int? canvasWidth,
        int? canvasHeight,
        int gridCols,
        int gridRows)
    {
        var (domX, domY, domW, domH) = ResolveReferenceDomain(sourcePoints, canvasWidth, canvasHeight);
        var inlierSources = new List<VisionPoint2D>();
        var inlierIndices = new List<int>();
        for (var i = 0; i < sourcePoints.Count; i++)
        {
            if (inlierMask[i] != 0)
            {
                inlierSources.Add(sourcePoints[i]);
                inlierIndices.Add(i);
            }
        }

        var hull = ConvexHull(inlierSources);
        var (sigma2, invNormal) = BuildJacobianCovariance(h, sourcePoints, targetPoints, inlierIndices);
        var hullDiag = hull.Count >= 2
            ? Math.Sqrt(Math.Pow(hull.Max(p => p.X) - hull.Min(p => p.X), 2) + Math.Pow(hull.Max(p => p.Y) - hull.Min(p => p.Y), 2))
            : Math.Sqrt(domW * domW + domH * domH);
        var highRiskDist = Math.Max(20d, hullDiag * 0.25);
        var uncertaintyLimit = Math.Max(thresholdPx * 2.0, 2.0);

        var cellCounts = new int[gridRows, gridCols];
        var cellErrors = new double[gridRows, gridCols];
        var cellW = domW / gridCols;
        var cellH = domH / gridRows;
        foreach (var idx in inlierIndices)
        {
            var pt = sourcePoints[idx];
            var col = Math.Clamp((int)Math.Floor((pt.X - domX) / cellW), 0, gridCols - 1);
            var row = Math.Clamp((int)Math.Floor((pt.Y - domY) / cellH), 0, gridRows - 1);
            cellCounts[row, col]++;
            if (perPointLocalErrors[idx] > cellErrors[row, col])
                cellErrors[row, col] = perPointLocalErrors[idx];
        }

        var cells = new List<RiskMapCell>(gridRows * gridCols);
        int verifiedCount = 0, interpCount = 0, extrapCount = 0, highRiskCount = 0;
        for (var r = 0; r < gridRows; r++)
        {
            for (var c = 0; c < gridCols; c++)
            {
                var cx = domX + (c + 0.5) * cellW;
                var cy = domY + (r + 0.5) * cellH;
                var center = new VisionPoint2D(cx, cy);
                var count = cellCounts[r, c];
                var localErr = cellErrors[r, c];
                var hullDist = DistanceToConvexHull(center, hull);
                var uncertainty = EvaluatePointUncertainty(h, sigma2, invNormal, cx, cy);
                var w = h[6] * cx + h[7] * cy + h[8];

                string zone;
                if (!double.IsFinite(w) || Math.Abs(w) < 1e-9 || w <= 0)
                {
                    zone = "high-risk";
                }
                else if (count > 0)
                {
                    zone = (localErr > thresholdPx * 1.5 || uncertainty > uncertaintyLimit) ? "high-risk" : "verified";
                }
                else if (hullDist <= 1e-6)
                {
                    zone = uncertainty > uncertaintyLimit ? "high-risk" : "interpolation";
                }
                else
                {
                    zone = (hullDist > highRiskDist || uncertainty > uncertaintyLimit) ? "high-risk" : "extrapolation";
                }

                switch (zone)
                {
                    case "verified": verifiedCount++; break;
                    case "interpolation": interpCount++; break;
                    case "extrapolation": extrapCount++; break;
                    default: highRiskCount++; break;
                }

                cells.Add(new RiskMapCell(
                    r, c,
                    Math.Round(domX + c * cellW, 2),
                    Math.Round(domY + r * cellH, 2),
                    Math.Round(cellW, 2),
                    Math.Round(cellH, 2),
                    zone,
                    count,
                    Math.Round(localErr, 4),
                    Math.Round(uncertainty, 4),
                    Math.Round(hullDist, 2)));
            }
        }

        var total = Math.Max(1, gridRows * gridCols);
        var verifiedRatio = (double)verifiedCount / total;
        var interpRatio = (double)interpCount / total;
        var extrapRatio = (double)extrapCount / total;
        var highRiskRatio = (double)highRiskCount / total;

        var json = JsonSerializer.Serialize(new
        {
            gridCols,
            gridRows,
            domain = new { x = Math.Round(domX, 2), y = Math.Round(domY, 2), width = Math.Round(domW, 2), height = Math.Round(domH, 2) },
            counts = new { verified = verifiedCount, interpolation = interpCount, extrapolation = extrapCount, highRisk = highRiskCount },
            verifiedRatio = Math.Round(verifiedRatio, 6),
            interpolationRatio = Math.Round(interpRatio, 6),
            extrapolationRatio = Math.Round(extrapRatio, 6),
            highRiskRatio = Math.Round(highRiskRatio, 6),
            cells = cells.Select(cell => new
            {
                row = cell.Row, col = cell.Col,
                x = cell.X, y = cell.Y, width = cell.Width, height = cell.Height,
                zone = cell.Zone, inlierCount = cell.InlierCount,
                localErrorPx = cell.LocalErrorPx, uncertaintyPx = cell.UncertaintyPx,
                hullDistancePx = cell.HullDistancePx
            })
        });

        return new RiskMapMetrics(
            json, verifiedRatio, interpRatio, extrapRatio, highRiskRatio,
            cells, gridCols, gridRows, domX, domY, domW, domH);
    }

    private static (bool AllVerified, IReadOnlyList<QueryPointRisk> Results, string Json) EvaluateQueryPoints(
        IReadOnlyList<VisionPoint2D> queryPoints,
        RiskMapMetrics riskMap,
        double[] h,
        IReadOnlyList<VisionPoint2D> sourcePoints,
        IReadOnlyList<VisionPoint2D> targetPoints,
        byte[] inlierMask,
        bool allowInterpolation)
    {
        var inlierSources = new List<VisionPoint2D>();
        var inlierIndices = new List<int>();
        for (var i = 0; i < sourcePoints.Count; i++)
        {
            if (inlierMask[i] != 0)
            {
                inlierSources.Add(sourcePoints[i]);
                inlierIndices.Add(i);
            }
        }
        var hull = ConvexHull(inlierSources);
        var (sigma2, invNormal) = BuildJacobianCovariance(h, sourcePoints, targetPoints, inlierIndices);
        var cellW = riskMap.DomainWidth / riskMap.GridCols;
        var cellH = riskMap.DomainHeight / riskMap.GridRows;
        var results = new List<QueryPointRisk>(queryPoints.Count);
        var allOk = true;

        for (var i = 0; i < queryPoints.Count; i++)
        {
            var pt = queryPoints[i];
            var inBounds = pt.X >= riskMap.DomainX - 1e-6 && pt.X <= riskMap.DomainX + riskMap.DomainWidth + 1e-6
                        && pt.Y >= riskMap.DomainY - 1e-6 && pt.Y <= riskMap.DomainY + riskMap.DomainHeight + 1e-6;
            string zone;
            if (!inBounds)
            {
                zone = "high-risk";
            }
            else
            {
                var col = Math.Clamp((int)Math.Floor((pt.X - riskMap.DomainX) / cellW), 0, riskMap.GridCols - 1);
                var row = Math.Clamp((int)Math.Floor((pt.Y - riskMap.DomainY) / cellH), 0, riskMap.GridRows - 1);
                zone = riskMap.Cells[row * riskMap.GridCols + col].Zone;
            }
            var ok = zone == "verified" || (allowInterpolation && zone == "interpolation");
            if (!ok) allOk = false;
            var hullDist = DistanceToConvexHull(pt, hull);
            var uncertainty = EvaluatePointUncertainty(h, sigma2, invNormal, pt.X, pt.Y);
            results.Add(new QueryPointRisk(i, pt.X, pt.Y, zone, ok, Math.Round(uncertainty, 4), Math.Round(hullDist, 2)));
        }

        var json = JsonSerializer.Serialize(results.Select(r => new
        {
            index = r.Index, x = r.X, y = r.Y, zone = r.Zone,
            inVerifiedRegion = r.InVerifiedRegion, uncertaintyPx = r.UncertaintyPx, hullDistancePx = r.HullDistancePx
        }));
        return (allOk, results, json);
    }

    private static (double Sigma2, double[,]? InvNormal) BuildJacobianCovariance(
        double[] h, IReadOnlyList<VisionPoint2D> sourcePoints, IReadOnlyList<VisionPoint2D> targetPoints, List<int> inlierIndices)
    {
        var dof = Math.Max(0, 2 * inlierIndices.Count - 8);
        if (inlierIndices.Count < 5 || dof <= 0) return (0d, null);
        var normal = new double[8, 8];
        var ssr = 0d;
        foreach (var index in inlierIndices)
        {
            var source = sourcePoints[index];
            var w = h[6] * source.X + h[7] * source.Y + h[8];
            if (!double.IsFinite(w) || Math.Abs(w) < 1e-12) continue;
            var u = (h[0] * source.X + h[1] * source.Y + h[2]) / w;
            var v = (h[3] * source.X + h[4] * source.Y + h[5]) / w;
            var dx = u - targetPoints[index].X;
            var dy = v - targetPoints[index].Y;
            ssr += dx * dx + dy * dy;
            AccumulateJacobian(normal, source.X, source.Y, u, v, w);
        }
        return (ssr / dof, Invert8(normal));
    }

    private static double EvaluatePointUncertainty(double[] h, double sigma2, double[,]? invNormal, double x, double y)
    {
        if (invNormal is null || sigma2 <= 0) return 0d;
        var w = h[6] * x + h[7] * y + h[8];
        if (!double.IsFinite(w) || Math.Abs(w) < 1e-12) return 1e6;
        var u = (h[0] * x + h[1] * y + h[2]) / w;
        var v = (h[3] * x + h[4] * y + h[5]) / w;
        var invW = 1.0 / w;
        var du = new[] { x * invW, y * invW, invW, 0, 0, 0, -u * x * invW, -u * y * invW };
        var dv = new[] { 0, 0, 0, x * invW, y * invW, invW, -v * x * invW, -v * y * invW };
        return SafeStd(sigma2 * (Quadratic(du, invNormal) + Quadratic(dv, invNormal)));
    }

    private static List<VisionPoint2D> ConvexHull(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count <= 2) return points.ToList();
        var sorted = points.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        var lower = new List<VisionPoint2D>();
        foreach (var p in sorted)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0)
                lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }
        var upper = new List<VisionPoint2D>();
        for (var i = sorted.Count - 1; i >= 0; i--)
        {
            var p = sorted[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0)
                upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }
        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    private static double Cross(VisionPoint2D o, VisionPoint2D a, VisionPoint2D b)
        => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    private static double PolygonArea(IReadOnlyList<VisionPoint2D> poly)
    {
        if (poly.Count < 3) return 0d;
        var sum = 0d;
        for (var i = 0; i < poly.Count; i++)
        {
            var next = poly[(i + 1) % poly.Count];
            sum += poly[i].X * next.Y - next.X * poly[i].Y;
        }
        return Math.Abs(sum) * 0.5;
    }

    private static double DistanceToConvexHull(VisionPoint2D p, IReadOnlyList<VisionPoint2D> hull)
    {
        if (hull.Count == 0) return 0d;
        if (hull.Count == 1) return Distance(p, hull[0]);
        if (hull.Count == 2) return DistanceToSegment(p, hull[0], hull[1]);
        if (IsPointInConvexPolygon(p, hull)) return 0d;
        var best = double.PositiveInfinity;
        for (var i = 0; i < hull.Count; i++)
        {
            var d = DistanceToSegment(p, hull[i], hull[(i + 1) % hull.Count]);
            if (d < best) best = d;
        }
        return best;
    }

    private static bool IsPointInConvexPolygon(VisionPoint2D p, IReadOnlyList<VisionPoint2D> poly)
    {
        for (var i = 0; i < poly.Count; i++)
        {
            if (Cross(poly[i], poly[(i + 1) % poly.Count], p) < -1e-9)
                return false;
        }
        return true;
    }

    private static double DistanceToSegment(VisionPoint2D p, VisionPoint2D a, VisionPoint2D b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        if (len2 <= 1e-18) return Distance(p, a);
        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0d, 1d);
        var px = a.X + t * dx;
        var py = a.Y + t * dy;
        return Math.Sqrt((p.X - px) * (p.X - px) + (p.Y - py) * (p.Y - py));
    }

    private static double Distance(VisionPoint2D a, VisionPoint2D b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
