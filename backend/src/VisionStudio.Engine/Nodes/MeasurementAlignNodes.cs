using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 最佳拟合对齐与固定半径拟合的算法核心（2026-10-28）。
/// 两者都是纯 managed 二维闭式解：不迭代随机初值、不依赖 SVD，同样输入必得同样输出，
/// 这是计量节点能被复现的前提。
/// </summary>

internal static class BestFitMath
{
    internal const int MaxRawPoints = 20000;

    /// <summary>2x3 仿射（A B Tx / C D Ty）。刚体时 A=D=s·cosθ、B=-s·sinθ、C=s·sinθ。</summary>
    internal readonly record struct Affine(double A, double B, double Tx, double C, double D, double Ty)
    {
        public VisionPoint2D Apply(VisionPoint2D point)
            => new(A * point.X + B * point.Y + Tx, C * point.X + D * point.Y + Ty);

        /// <summary>先应用自己，再应用 <paramref name="next"/>。</summary>
        public Affine Then(Affine next) => new(
            next.A * A + next.B * C,
            next.A * B + next.B * D,
            next.A * Tx + next.B * Ty + next.Tx,
            next.C * A + next.D * C,
            next.C * B + next.D * D,
            next.C * Tx + next.D * Ty + next.Ty);

        public double RotationDeg => Math.Atan2(C, A) * 180.0 / Math.PI;

        public double Scale => Math.Sqrt(A * A + C * C);
    }

    internal static VisionPoint2D[] Thin(IReadOnlyList<VisionPoint2D> source, int maxPoints)
    {
        if (source.Count <= maxPoints) return source.ToArray();
        var result = new VisionPoint2D[maxPoints];
        var step = (double)(source.Count - 1) / (maxPoints - 1);
        for (var index = 0; index < maxPoints; index++)
            result[index] = source[(int)Math.Round(index * step)];
        return result;
    }

    /// <summary>
    /// 按弧长抽稀：等弧长目标距离上挑选最近的原始顶点，不插值、不制造新几何。
    /// 索引抽稀会在短毛刺/局部变形处漏采样；返回的源段索引用于残差热点回溯。
    /// </summary>
    internal static (VisionPoint2D[] Points, int[] SourceIndices) ThinByArcLength(
        IReadOnlyList<VisionPoint2D> source, int maxPoints, bool closed)
    {
        if (source.Count <= maxPoints)
            return (source.ToArray(), Enumerable.Range(0, source.Count).ToArray());

        var count = source.Count;
        var segmentCount = closed ? count : count - 1;
        var cumulative = new double[segmentCount + 1];
        for (var index = 0; index < segmentCount; index++)
        {
            var a = source[index];
            var b = source[(index + 1) % count];
            cumulative[index + 1] = cumulative[index] + double.Hypot(b.X - a.X, b.Y - a.Y);
        }
        var total = cumulative[segmentCount];
        if (!(total > 1e-12))
        {
            var fallback = Thin(source, maxPoints);
            var fallbackIndices = Enumerable.Range(0, fallback.Length)
                .Select(index => (int)Math.Round(index * (double)(count - 1) / Math.Max(1, fallback.Length - 1)))
                .ToArray();
            return (fallback, fallbackIndices);
        }

        var points = new VisionPoint2D[maxPoints];
        var indices = new int[maxPoints];
        var cursor = 0;
        for (var slot = 0; slot < maxPoints; slot++)
        {
            var target = closed ? total * slot / maxPoints : total * slot / (maxPoints - 1);
            while (cursor < segmentCount - 1 && cumulative[cursor + 1] < target) cursor++;
            // 严格小于才后移：等距平局固定取前一个顶点，避免浮点抖动让两条同构轮廓抽到不同顶点。
            var pick = cumulative[cursor + 1] - target < target - cumulative[cursor] ? cursor + 1 : cursor;
            indices[slot] = pick % count;
            points[slot] = source[indices[slot]];
        }
        return (points, indices);
    }

    /// <summary>点到折线（可闭合）最近点的精确解；段数受 maxPoints 约束，无需空间索引。</summary>
    internal static (double Distance, VisionPoint2D Point) NearestOnPolyline(
        VisionPoint2D[] polyline, bool closed, VisionPoint2D point)
    {
        var count = polyline.Length;
        var segments = closed ? count : count - 1;
        var best = double.MaxValue;
        var bestX = 0d;
        var bestY = 0d;
        for (var index = 0; index < segments; index++)
        {
            var a = polyline[index];
            var b = polyline[(index + 1) % count];
            var ex = b.X - a.X;
            var ey = b.Y - a.Y;
            var length2 = ex * ex + ey * ey;
            var t = length2 > 1e-18 ? ((point.X - a.X) * ex + (point.Y - a.Y) * ey) / length2 : 0d;
            if (t < 0) t = 0; else if (t > 1) t = 1;
            var qx = a.X + t * ex;
            var qy = a.Y + t * ey;
            var dx = point.X - qx;
            var dy = point.Y - qy;
            var distance2 = dx * dx + dy * dy;
            if (distance2 < best) { best = distance2; bestX = qx; bestY = qy; }
        }
        return (Math.Sqrt(best), new VisionPoint2D(bestX, bestY));
    }

    /// <summary>
    /// 最小二乘二维刚体/相似变换（Kabsch 闭式解）。
    /// θ = atan2(Σ(px·qy − py·qx), Σ(px·qx + py·qy))，不需要 SVD。
    /// </summary>
    internal static Affine Solve(VisionPoint2D[] source, VisionPoint2D[] target, bool allowScale)
    {
        if (source.Length != target.Length)
            throw new InvalidOperationException("Best-fit correspondence arrays must have equal length.");
        double sourceX = 0, sourceY = 0, targetX = 0, targetY = 0;
        for (var index = 0; index < source.Length; index++)
        {
            sourceX += source[index].X; sourceY += source[index].Y;
            targetX += target[index].X; targetY += target[index].Y;
        }
        var n = source.Length;
        sourceX /= n; sourceY /= n; targetX /= n; targetY /= n;

        double cross = 0, dot = 0, variance = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var px = source[index].X - sourceX;
            var py = source[index].Y - sourceY;
            var qx = target[index].X - targetX;
            var qy = target[index].Y - targetY;
            cross += px * qy - py * qx;
            dot += px * qx + py * qy;
            variance += px * px + py * py;
        }
        if (variance < 1e-18)
            throw new InvalidOperationException("Best-fit source points are degenerate (all coincident).");

        var theta = Math.Atan2(cross, dot);
        var scale = allowScale ? Math.Sqrt(cross * cross + dot * dot) / variance : 1d;
        if (!double.IsFinite(scale) || scale <= 0)
            throw new InvalidOperationException("Best-fit solved a non-positive scale; the point sets are degenerate.");
        var a = Math.Cos(theta) * scale;
        var b = -Math.Sin(theta) * scale;
        var c = Math.Sin(theta) * scale;
        var d = Math.Cos(theta) * scale;
        return new Affine(a, b, targetX - (a * sourceX + b * sourceY),
                          c, d, targetY - (c * sourceX + d * sourceY));
    }

    internal static void ValidatePoints(IReadOnlyList<VisionPoint2D> points, string nodeType, string port)
    {
        if (points.Count > MaxRawPoints)
            throw new InvalidOperationException(
                $"{nodeType} {port} budget exceeded (max {MaxRawPoints} points; thin the contour first).");
        foreach (var point in points)
        {
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)
                || Math.Abs(point.X) > 100_000_000 || Math.Abs(point.Y) > 100_000_000)
                throw new InvalidOperationException($"{nodeType} {port} contains a non-finite or out-of-range coordinate.");
        }
    }

    internal static VisionPoint2D Centroid(IReadOnlyList<VisionPoint2D> points)
    {
        double x = 0, y = 0;
        foreach (var point in points) { x += point.X; y += point.Y; }
        return new VisionPoint2D(x / points.Count, y / points.Count);
    }

    /// <summary>把源质心旋到目标质心的起始变换（旋转绕原点，随后平移重合）。</summary>
    internal static Affine StartTransform(VisionPoint2D source, VisionPoint2D target, double rotationDeg)
    {
        var radians = rotationDeg * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        return new Affine(cos, -sin, target.X - (cos * source.X - sin * source.Y),
                          sin, cos, target.Y - (sin * source.X + cos * source.Y));
    }

    internal static double QuickResidual(
        VisionPoint2D[] measured, VisionPoint2D[] reference, bool closed, Affine transform, int sampleBudget)
    {
        var stride = Math.Max(1, measured.Length / Math.Max(1, sampleBudget));
        var sum = 0d;
        var count = 0;
        for (var index = 0; index < measured.Length; index += stride)
        {
            var (distance, _) = NearestOnPolyline(reference, closed, transform.Apply(measured[index]));
            sum += distance * distance;
            count++;
        }
        return count > 0 ? Math.Sqrt(sum / count) : 0d;
    }

    /// <summary>
    /// 整圈粗搜（30° 步长）挑最优起始角。ICP 只收敛到最近的局部极小，
    /// 不给初值时 25° 的旋转会被配到完全错误的弧段上——这是 best-fit 最常见的现场失败。
    /// </summary>
    internal static Affine BestStart(
        VisionPoint2D[] measured, VisionPoint2D[] reference, bool closed,
        VisionPoint2D sourceCentre, VisionPoint2D targetCentre, Affine fallback)
    {
        var best = fallback;
        var bestResidual = QuickResidual(measured, reference, closed, fallback, 200);
        var bestDegrees = double.NaN;

        for (var degrees = -180; degrees < 180; degrees += 30)
        {
            var candidate = StartTransform(sourceCentre, targetCentre, degrees);
            var residual = QuickResidual(measured, reference, closed, candidate, 200);
            if (residual < bestResidual - 1e-12) { bestResidual = residual; best = candidate; bestDegrees = degrees; }
        }

        // 二级细搜：光滑圆弧上点到点 ICP 的旋转梯度很弱，5° 步长的起点才能保证精修落到正确极小。
        if (!double.IsNaN(bestDegrees))
        {
            for (var offset = -30.0; offset <= 30.0; offset += 5.0)
            {
                var candidate = StartTransform(sourceCentre, targetCentre, bestDegrees + offset);
                var residual = QuickResidual(measured, reference, closed, candidate, 200);
                if (residual < bestResidual - 1e-12) { bestResidual = residual; best = candidate; }
            }
        }
        return best;
    }

    internal static (Affine Transform, int Iterations, bool Converged) Refine(
        VisionPoint2D[] measured, VisionPoint2D[] reference, bool closed, Affine start,
        int maxIterations, double trim, double tolerance, bool allowScale, CancellationToken token)
    {
        var current = start;
        var moved = new VisionPoint2D[measured.Length];
        var matched = new VisionPoint2D[measured.Length];
        var distances = new double[measured.Length];
        var keep = Math.Max(3, (int)Math.Ceiling(measured.Length * (1 - trim)));
        var iterations = 0;
        var converged = false;

        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            token.ThrowIfCancellationRequested();
            iterations = iteration;
            for (var index = 0; index < measured.Length; index++)
            {
                moved[index] = current.Apply(measured[index]);
                var (distance, nearest) = NearestOnPolyline(reference, closed, moved[index]);
                matched[index] = nearest;
                distances[index] = distance;
            }

            // trimmed ICP：按距离取前 keep 个对应点，剪掉毛刺与遮挡段。
            var order = Enumerable.Range(0, measured.Length).ToArray();
            Array.Sort(distances, order);
            var sourceKeep = new VisionPoint2D[keep];
            var targetKeep = new VisionPoint2D[keep];
            for (var slot = 0; slot < keep; slot++)
            {
                sourceKeep[slot] = moved[order[slot]];
                targetKeep[slot] = matched[order[slot]];
            }

            var delta = Solve(sourceKeep, targetKeep, allowScale);
            current = current.Then(delta);
            var move = Math.Abs(delta.Tx) + Math.Abs(delta.Ty);
            var turn = Math.Abs(delta.RotationDeg);
            if (move < tolerance && turn < 1e-7) { converged = true; break; }
        }

        return (current, iterations, converged);
    }
}

/// <summary>
/// 最佳拟合对齐（measure.bestFitAlign）：实测轮廓 → 理论轮廓的刚体对齐，GD&T 节点的共同前置。
/// 用 trimmed ICP 求对应点、Kabsch 闭式解求变换，全流程确定性。
/// </summary>
