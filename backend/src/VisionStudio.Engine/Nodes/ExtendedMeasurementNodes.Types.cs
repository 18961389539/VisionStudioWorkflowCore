using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class MultiPointFit
{
    public static (int SourceIndex, VisionPoint2D Point)[] ReadEntries(
        NodeExecutionContext context,
        CancellationToken cancellationToken,
        int minimumCount = 2)
    {
        var inputs = new SortedDictionary<int, VisionPoint2D>();
        foreach (var (name, value) in context.Inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!name.StartsWith("point", StringComparison.OrdinalIgnoreCase)) continue;
            if (!int.TryParse(name.AsSpan(5), out var index) || index is < 1 or > 12
                || !name.Equals($"point{index}", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Fit point inputs must be named point1 through point12.");
            var point = value.Require<VisionPoint2D>(name);
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidOperationException("Fit points must have finite coordinates.");
            if (!inputs.TryAdd(index, point)) throw new InvalidOperationException($"Fit input point{index} was supplied more than once.");
        }
        if (inputs.Count < minimumCount)
            throw new InvalidOperationException($"Connect at least {minimumCount} point inputs (point1 through point12).");
        return inputs.Select(pair => (pair.Key, pair.Value)).ToArray();
    }

    public static VisionPoint2D[] Read(NodeExecutionContext context, CancellationToken cancellationToken, int minimumCount = 2)
        => ReadEntries(context, cancellationToken, minimumCount).Select(entry => entry.Point).ToArray();

    // Production path: JLVision FitLineContourXld / FitCircleContourXld, then MAD residual
    // metrics (inlier count / RMS / max) in managed code. GeometryFitting remains available
    // for pure-managed unit tests; nodes must not invent a second fitting algorithm.
    public sealed record LineFitDetail(
        VisionLine2D Line, double RmsError, double MaxError, int InlierCount, int PointCount,
        bool[] InlierMask, double InlierLimit, int Iterations);

    public static GeometryFitting.LineFit LineFit(VisionPoint2D[] p, CancellationToken cancellationToken = default,
        double seedTolerancePx = SeedTolerancePx)
    {
        var detail = LineFitDetailed(p, cancellationToken, seedTolerancePx);
        return new(detail.Line, detail.RmsError, detail.MaxError, detail.InlierCount, detail.PointCount, detail.Line.AngleDeg);
    }

    public static LineFitDetail LineFitDetailed(VisionPoint2D[] p, CancellationToken cancellationToken = default,
        double seedTolerancePx = SeedTolerancePx)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Gross-outlier prefilter (pair consensus) before JLVision so a single leverage point
        // cannot warp FitLineContourXld; the geometric fit itself stays JLVision.
        var (seed, seedIterations) = LineInlierSeed(p, seedTolerancePx, cancellationToken);
        var line = JLVisionPointFitting.Line(seed);
        cancellationToken.ThrowIfCancellationRequested();
        var dx = line.End.X - line.Start.X;
        var dy = line.End.Y - line.Start.Y;
        var length = double.Hypot(dx, dy);
        if (!double.IsFinite(length) || length < 1e-12) throw new InvalidOperationException("JLVision line fit is degenerate.");
        dx /= length; dy /= length;
        var residuals = Residuals(p, pt => LineResidual(pt, line.Start, dx, dy), cancellationToken);
        var (limit, rms, maxErr, count) = MadInliers(residuals, 2, cancellationToken);
        var mask = new bool[p.Length];
        for (var i = 0; i < p.Length; i++) mask[i] = residuals[i] <= limit;
        if (count < p.Length && count >= 2)
        {
            var keep = Inliers(p, residuals, limit, cancellationToken);
            line = JLVisionPointFitting.Line(keep);
            cancellationToken.ThrowIfCancellationRequested();
            dx = line.End.X - line.Start.X; dy = line.End.Y - line.Start.Y;
            length = double.Hypot(dx, dy);
            if (!double.IsFinite(length) || length < 1e-12) throw new InvalidOperationException("JLVision line fit is degenerate after inlier refine.");
            dx /= length; dy /= length;
            var refined = Residuals(keep, pt => LineResidual(pt, line.Start, dx, dy), cancellationToken);
            rms = Rms(refined, cancellationToken);
            maxErr = refined.Max();
            count = keep.Length;
        }
        return new(line, rms, maxErr, count, p.Length, mask, limit, seedIterations);
    }

    private static (VisionPoint2D[] Inliers, int Iterations) LineInlierSeed(VisionPoint2D[] pts, double tolerancePx, CancellationToken cancellationToken)
    {
        if (pts.Length < 3) return (pts, 0);
        var candidates = pts.Length <= 120 ? pts : Enumerable.Range(0, 120).Select(i => pts[i * pts.Length / 120]).ToArray();
        var bestCount = 0;
        var bestScore = double.MaxValue;
        var bestOrigin = pts[0]; var bestX = 0d; var bestY = 0d;
        var iterations = 0;
        for (var i = 0; i < candidates.Length; i++)
        for (var j = i + 1; j < candidates.Length; j++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations++;
            var pairDx = candidates[j].X - candidates[i].X; var pairDy = candidates[j].Y - candidates[i].Y;
            var len = double.Hypot(pairDx, pairDy);
            if (!double.IsFinite(len) || len < 1e-9) continue;
            pairDx /= len; pairDy /= len;
            var count = 0; var score = 0d;
            for (var k = 0; k < pts.Length; k++)
            {
                if ((k & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var residual = LineResidual(pts[k], candidates[i], pairDx, pairDy);
                if (residual <= tolerancePx) count++;
                var capped = Math.Min(residual, tolerancePx);
                score += capped * capped;
            }
            if (count > bestCount || count == bestCount && score < bestScore)
            {
                bestCount = count; bestScore = score;
                bestOrigin = candidates[i]; bestX = pairDx; bestY = pairDy;
            }
        }
        if (bestCount < 2) return (pts, iterations);
        var inliers = new List<VisionPoint2D>(bestCount);
        for (var i = 0; i < pts.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (LineResidual(pts[i], bestOrigin, bestX, bestY) <= tolerancePx) inliers.Add(pts[i]);
        }
        return (inliers.ToArray(), iterations);
    }

    public static GeometryFitting.CircleFit CircleFit(VisionPoint2D[] p, CancellationToken cancellationToken = default,
        double seedTolerancePx = SeedTolerancePx, int seedAttempts = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (p.Length < 3) throw new InvalidOperationException("A circle fit requires at least three points.");
        // 最小二乘会被离群点整体拉偏，一旦圆本身偏了，MAD 就再也分不出内外点。
        // 先用确定性 3 点采样挑“支撑最多”的种子圆，再做 MAD 精修。
        var circle = p.Length > 3 ? RobustCircleSeed(p, cancellationToken, seedTolerancePx, seedAttempts) : JLVisionPointFitting.Circle(p);
        cancellationToken.ThrowIfCancellationRequested();
        var residuals = Residuals(p, pt => Math.Abs(double.Hypot(pt.X - circle.X, pt.Y - circle.Y) - circle.Radius), cancellationToken);
        var (limit, rms, maxErr, count) = MadInliers(residuals, 3, cancellationToken);
        if (count < p.Length && count >= 3)
        {
            var keep = Inliers(p, residuals, limit, cancellationToken);
            circle = JLVisionPointFitting.Circle(keep);
            cancellationToken.ThrowIfCancellationRequested();
            var refined = Residuals(keep, pt => Math.Abs(double.Hypot(pt.X - circle.X, pt.Y - circle.Y) - circle.Radius), cancellationToken);
            rms = Rms(refined, cancellationToken);
            maxErr = refined.Max();
            count = keep.Length;
        }
        return new(circle, rms, maxErr, count, p.Length);
    }

    /// <summary>支撑集固定的 2px 容差：只用于种子评估，不参与最终质量判定。</summary>
    private const double SeedTolerancePx = 2;

    private static VisionCircle RobustCircleSeed(VisionPoint2D[] p, CancellationToken cancellationToken,
        double seedTolerancePx = SeedTolerancePx, int requestedAttempts = 0)
    {
        // 种子采样依赖数组下标；先按坐标排序，保证同一点集重排后仍采样到相同三元组。
        var ordered = p.OrderBy(point => point.X).ThenBy(point => point.Y).ToArray();
        var best = JLVisionPointFitting.Circle(ordered);
        var bestCount = CountWithin(best, ordered, cancellationToken, seedTolerancePx);
        if (bestCount == ordered.Length) return best;
        var bestScore = double.MaxValue;
        uint state = 0x9E3779B9u;
        int Next(int bound) { state = unchecked(state * 1664525u + 1013904223u); return (int)(state % (uint)bound); }
        // 点数越多，单次采样成本越高；大轮廓降低采样次数，保持节拍稳定。
        var attempts = requestedAttempts > 0 ? requestedAttempts : ordered.Length > 200 ? 80 : 400;
        for (var attempt = 0; attempt < attempts && bestCount < ordered.Length; attempt++)
        {
            if ((attempt & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var i = Next(ordered.Length); var j = Next(ordered.Length); var k = Next(ordered.Length);
            if (i == j || j == k || i == k) continue;
            VisionCircle candidate;
            try { candidate = JLVisionPointFitting.Circle([ordered[i], ordered[j], ordered[k]]); }
            catch { continue; }
            if (!double.IsFinite(candidate.Radius) || candidate.Radius <= 0 || !double.IsFinite(candidate.X) || !double.IsFinite(candidate.Y)) continue;
            var count = CountWithin(candidate, ordered, cancellationToken, seedTolerancePx);
            var score = 0d;
            foreach (var point in ordered)
            {
                var residual = Math.Abs(double.Hypot(point.X - candidate.X, point.Y - candidate.Y) - candidate.Radius);
                score += Math.Min(residual, seedTolerancePx) * Math.Min(residual, seedTolerancePx);
            }
            if (count > bestCount || count == bestCount && score < bestScore)
            {
                bestCount = count; bestScore = score; best = candidate;
            }
        }
        return best;
    }

    private static int CountWithin(VisionCircle circle, VisionPoint2D[] points, CancellationToken cancellationToken,
        double tolerancePx = SeedTolerancePx)
    {
        var count = 0;
        for (var index = 0; index < points.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (Math.Abs(double.Hypot(points[index].X - circle.X, points[index].Y - circle.Y) - circle.Radius) <= tolerancePx) count++;
        }
        return count;
    }

    private static (double Limit, double Rms, double MaxError, int Count) MadInliers(double[] residuals, int minimumCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sorted = residuals.OrderBy(r => r).ToArray();
        var med = SortedMedian(sorted);
        var deviations = new double[residuals.Length];
        for (var i = 0; i < residuals.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            deviations[i] = Math.Abs(residuals[i] - med);
        }
        Array.Sort(deviations);
        cancellationToken.ThrowIfCancellationRequested();
        var mad = 1.4826 * SortedMedian(deviations);
        var limit = Math.Min(double.MaxValue, Math.Max(3 * mad, 0.75));
        // Keep the reported threshold and the actual support set consistent.
        // Circle refinement needs three points; line refinement needs two.
        limit = Math.Max(limit, sorted[minimumCount - 1]);
        var inlierResiduals = sorted.TakeWhile(r => r <= limit).ToArray();
        return (limit, Rms(inlierResiduals, cancellationToken), inlierResiduals[^1], inlierResiduals.Length);
    }

    private static double SortedMedian(double[] sorted)
        => sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
            : sorted[sorted.Length / 2 - 1] + (sorted[sorted.Length / 2] - sorted[sorted.Length / 2 - 1]) / 2;

    private static double LineResidual(VisionPoint2D point, VisionPoint2D origin, double ux, double uy)
        => Math.Abs(Math.FusedMultiplyAdd(point.Y - origin.Y, ux, -(point.X - origin.X) * uy));

    private static double[] Residuals(VisionPoint2D[] points, Func<VisionPoint2D, double> measure, CancellationToken cancellationToken)
    {
        var residuals = new double[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var residual = measure(points[i]);
            if (!double.IsFinite(residual) || residual < 0)
                throw new InvalidOperationException("Fit residuals exceed the finite numeric range; adjust coordinates or units.");
            residuals[i] = residual;
        }
        return residuals;
    }

    private static VisionPoint2D[] Inliers(VisionPoint2D[] points, double[] residuals, double limit, CancellationToken cancellationToken)
    {
        var selected = new List<VisionPoint2D>();
        for (var i = 0; i < points.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (residuals[i] <= limit) selected.Add(points[i]);
        }
        return selected.ToArray();
    }

    private static double Rms(double[] residuals, CancellationToken cancellationToken)
    {
        var maximum = residuals.Max();
        if (maximum == 0) return 0;
        var squares = 0d;
        for (var i = 0; i < residuals.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var scaled = residuals[i] / maximum;
            squares += scaled * scaled;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return maximum * Math.Sqrt(squares / residuals.Length);
    }

    public static VisionLine2D Line(VisionPoint2D[] p, CancellationToken cancellationToken = default) => LineFit(p, cancellationToken).Line;
    public static VisionCircle Circle(VisionPoint2D[] p, CancellationToken cancellationToken = default) => CircleFit(p, cancellationToken).Circle;

    /// <summary>全点 RMS：不剔除离群点，用来暴露“少数点撑起高置信结果”。</summary>
    public static double AllPointRms(VisionPoint2D[] points, VisionCircle circle, CancellationToken cancellationToken = default)
        => Rms(Residuals(points, pt => Math.Abs(double.Hypot(pt.X - circle.X, pt.Y - circle.Y) - circle.Radius), cancellationToken), cancellationToken);

    public static double AllPointRms(VisionPoint2D[] points, VisionLine2D line, CancellationToken cancellationToken = default)
    {
        var dx = line.End.X - line.Start.X; var dy = line.End.Y - line.Start.Y;
        var length = double.Hypot(dx, dy);
        if (!double.IsFinite(length) || length < 1e-12) throw new InvalidOperationException("JLVision line fit is degenerate.");
        return Rms(Residuals(points, pt => LineResidual(pt, line.Start, dx / length, dy / length), cancellationToken), cancellationToken);
    }

    /// <summary>
    /// 质量门：内点 RMS + 支撑数量 + 支撑比例三者同时约束。门限全关时返回 not-evaluated，避免“未设置即合格”。
    /// </summary>
    public static (bool Found, string Reason, bool GatesEnabled) EvaluateGates(
        double rms, int inlierCount, int pointCount, double maxRms, int minInlierCount, double minInlierRatio)
    {
        var enabled = maxRms > 0 || minInlierCount > 0 || minInlierRatio > 0;
        if (!enabled) return (true, "ok", false);
        if (inlierCount < minInlierCount) return (false, "insufficient-inliers", true);
        var ratio = pointCount == 0 ? 0 : (double)inlierCount / pointCount;
        if (minInlierRatio > 0 && ratio < minInlierRatio - 1e-12) return (false, "insufficient-inlier-ratio", true);
        if (maxRms > 0 && rms > maxRms) return (false, "rms-exceeded", true);
        return (true, "ok", true);
    }

}
