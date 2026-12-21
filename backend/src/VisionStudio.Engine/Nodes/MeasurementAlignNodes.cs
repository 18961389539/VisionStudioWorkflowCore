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

    /// <summary>2x3 仿射（A B Tx / C D Ty）。刚体/相似时 A=D=s·cosθ、B=-s·sinθ、C=s·sinθ。</summary>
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

        /// <summary>线性部分行列式；负值表示含镜像（反射）分量。</summary>
        public double Determinant => A * D - B * C;

        /// <summary>第一列长度（X 轴方向尺度）。相似/刚体等于均匀 scale。</summary>
        public double ScaleX => Math.Sqrt(A * A + C * C);

        /// <summary>在旋转后坐标系中沿第二列的带符号尺度；镜像时为负。</summary>
        public double SignedScaleY
        {
            get
            {
                var sx = ScaleX;
                if (sx <= 1e-15) return 0;
                var cos = A / sx;
                var sin = C / sx;
                return D * cos - B * sin;
            }
        }

        /// <summary>第二列尺度绝对值。</summary>
        public double ScaleY => Math.Abs(SignedScaleY);

        /// <summary>剪切因子：第二列在旋转后 X 方向分量除以 X 尺度。刚体/相似为 0。</summary>
        public double Shear
        {
            get
            {
                var sx = ScaleX;
                if (sx <= 1e-15) return 0;
                var cos = A / sx;
                var sin = C / sx;
                return (B * cos + D * sin) / sx;
            }
        }

        /// <summary>均匀等面积尺度 sqrt(|det|)；刚体为 1，相似为 scale。</summary>
        public double Scale => Math.Sqrt(Math.Abs(Determinant));

        public bool IsMirror => Determinant < 0;
    }

    internal enum BestFitMatchMode
    {
        ContourIcp,
        PointSetIcp,
        Procrustes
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
        var weights = new double[source.Length];
        Array.Fill(weights, 1d);
        return SolveWeighted(source, target, weights, allowScale ? "similarity" : "rigid", allowMirror: false);
    }

    /// <summary>
    /// 加权二维最小二乘：rigid（4 自由度）、similarity（5 自由度）、affine（6 自由度）。
    /// allowMirror=false 时刚体/相似只解保向变换；为 true 时同时评估反射候选并取残差更小者。
    /// 仿射直接解无约束正规方程，由调用方根据 allowMirror 检查 det&lt;0 的镜像结果。
    /// </summary>
    internal static Affine SolveWeighted(
        VisionPoint2D[] source, VisionPoint2D[] target, double[] weights, string fitMode, bool allowMirror)
    {
        if (source.Length != target.Length || weights.Length != source.Length)
            throw new InvalidOperationException("Best-fit correspondence arrays must have equal length.");
        if (source.Length == 0)
            throw new InvalidOperationException("Best-fit correspondence set is empty.");
        var mode = fitMode.Trim().ToLowerInvariant();
        if (mode == "affine") return SolveAffine(source, target, weights);

        var baseTransform = SolveSimilarityCore(source, target, weights, allowScale: mode == "similarity", reflectSource: false);
        if (!allowMirror) return baseTransform;

        var mirroredBase = SolveSimilarityCore(source, target, weights, allowScale: mode == "similarity", reflectSource: true);
        var reflection = new Affine(1, 0, 0, 0, -1, 0);
        var mirroredTransform = reflection.Then(mirroredBase);
        var baseError = WeightedSse(baseTransform, source, target, weights);
        var mirrorError = WeightedSse(mirroredTransform, source, target, weights);
        return mirrorError < baseError - 1e-12 ? mirroredTransform : baseTransform;
    }

    private static Affine SolveSimilarityCore(
        VisionPoint2D[] source, VisionPoint2D[] target, double[] weights, bool allowScale, bool reflectSource)
    {
        double sumWeight = 0, sourceX = 0, sourceY = 0, targetX = 0, targetY = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var weight = weights[index];
            if (weight <= 0 || double.IsNaN(weight)) continue;
            sumWeight += weight;
            sourceX += source[index].X * weight; sourceY += source[index].Y * weight;
            targetX += target[index].X * weight; targetY += target[index].Y * weight;
        }
        if (!(sumWeight > 1e-18))
            throw new InvalidOperationException("Best-fit source points have zero total weight.");
        sourceX /= sumWeight; sourceY /= sumWeight;
        targetX /= sumWeight; targetY /= sumWeight;
        var transformedSourceY = reflectSource ? -sourceY : sourceY;

        double cross = 0, dot = 0, variance = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var weight = weights[index];
            if (weight <= 0) continue;
            var px = source[index].X - sourceX;
            var originalPy = source[index].Y - sourceY;
            var py = reflectSource ? -originalPy : originalPy;
            var qx = target[index].X - targetX;
            var qy = target[index].Y - targetY;
            cross += weight * (px * qy - py * qx);
            dot += weight * (px * qx + py * qy);
            variance += weight * (px * px + py * py);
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
        return new Affine(a, b, targetX - (a * sourceX + b * transformedSourceY),
                          c, d, targetY - (c * sourceX + d * transformedSourceY));
    }

    private static Affine SolveAffine(VisionPoint2D[] source, VisionPoint2D[] target, double[] weights)
    {
        double sumWeight = 0, sourceX = 0, sourceY = 0, targetX = 0, targetY = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var weight = weights[index];
            if (weight <= 0 || double.IsNaN(weight)) continue;
            sumWeight += weight;
            sourceX += source[index].X * weight; sourceY += source[index].Y * weight;
            targetX += target[index].X * weight; targetY += target[index].Y * weight;
        }
        if (!(sumWeight > 1e-18))
            throw new InvalidOperationException("Best-fit affine points have zero total weight.");
        sourceX /= sumWeight; sourceY /= sumWeight;
        targetX /= sumWeight; targetY /= sumWeight;

        double sxx = 0, sxy = 0, syy = 0, sxqx = 0, syqx = 0, sxqy = 0, syqy = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var weight = weights[index];
            if (weight <= 0) continue;
            var px = source[index].X - sourceX;
            var py = source[index].Y - sourceY;
            var qx = target[index].X - targetX;
            var qy = target[index].Y - targetY;
            sxx += weight * px * px; sxy += weight * px * py; syy += weight * py * py;
            sxqx += weight * px * qx; syqx += weight * py * qx;
            sxqy += weight * px * qy; syqy += weight * py * qy;
        }
        var det = sxx * syy - sxy * sxy;
        if (sxx <= 1e-18 || syy <= 1e-18 || det <= 1e-12 * sxx * syy)
            throw new InvalidOperationException("Best-fit affine source points are degenerate (collinear or coincident).");
        var a = (sxqx * syy - syqx * sxy) / det;
        var b = (sxx * syqx - sxy * sxqx) / det;
        var c = (sxqy * syy - syqy * sxy) / det;
        var d = (sxx * syqy - sxy * sxqy) / det;
        return new Affine(a, b, targetX - (a * sourceX + b * sourceY),
                          c, d, targetY - (c * sourceX + d * sourceY));
    }

    private static double WeightedSse(
        Affine transform, VisionPoint2D[] source, VisionPoint2D[] target, double[] weights)
    {
        var sum = 0d;
        for (var index = 0; index < source.Length; index++)
        {
            var weight = weights[index];
            if (weight <= 0) continue;
            var mapped = transform.Apply(source[index]);
            var dx = mapped.X - target[index].X;
            var dy = mapped.Y - target[index].Y;
            sum += weight * (dx * dx + dy * dy);
        }
        return sum;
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

    internal static (VisionPoint2D[] Points, int[] SourceIndices) ThinByIndex(
        IReadOnlyList<VisionPoint2D> source, int maxPoints)
    {
        if (source.Count <= maxPoints)
            return (source.ToArray(), Enumerable.Range(0, source.Count).ToArray());
        var result = new VisionPoint2D[maxPoints];
        var indices = new int[maxPoints];
        var step = (double)(source.Count - 1) / (maxPoints - 1);
        for (var index = 0; index < maxPoints; index++)
        {
            var pick = (int)Math.Round(index * step);
            if (pick >= source.Count) pick = source.Count - 1;
            indices[index] = pick;
            result[index] = source[pick];
        }
        return (result, indices);
    }

    /// <summary>按相同索引对两组有序点抽稀，保持 procrustes 的逐点对应关系。</summary>
    internal static (VisionPoint2D[] Source, VisionPoint2D[] Target, int[] SourceIndices) ThinPaired(
        IReadOnlyList<VisionPoint2D> source, IReadOnlyList<VisionPoint2D> target, int maxPoints)
    {
        if (source.Count != target.Count)
            throw new InvalidOperationException("Best-fit paired thinning requires equal point counts.");
        if (source.Count <= maxPoints)
            return (source.ToArray(), target.ToArray(), Enumerable.Range(0, source.Count).ToArray());
        var sourceThinned = new VisionPoint2D[maxPoints];
        var targetThinned = new VisionPoint2D[maxPoints];
        var indices = new int[maxPoints];
        var step = (double)(source.Count - 1) / (maxPoints - 1);
        for (var slot = 0; slot < maxPoints; slot++)
        {
            var pick = (int)Math.Round(slot * step);
            if (pick >= source.Count) pick = source.Count - 1;
            indices[slot] = pick;
            sourceThinned[slot] = source[pick];
            targetThinned[slot] = target[pick];
        }
        return (sourceThinned, targetThinned, indices);
    }

    /// <summary>最近参考顶点（非线段），用于无序点集 ICP。</summary>
    internal static (double Distance, VisionPoint2D Point) NearestPoint(
        VisionPoint2D[] points, VisionPoint2D point)
    {
        var best = double.MaxValue;
        var bestPoint = new VisionPoint2D(0, 0);
        for (var index = 0; index < points.Length; index++)
        {
            var candidate = points[index];
            var dx = point.X - candidate.X;
            var dy = point.Y - candidate.Y;
            var distance2 = dx * dx + dy * dy;
            if (distance2 < best) { best = distance2; bestPoint = candidate; }
        }
        return (Math.Sqrt(best), bestPoint);
    }

    internal static VisionPoint2D Centroid(IReadOnlyList<VisionPoint2D> points)
    {
        double x = 0, y = 0;
        foreach (var point in points) { x += point.X; y += point.Y; }
        return new VisionPoint2D(x / points.Count, y / points.Count);
    }

    internal static VisionPoint2D Centroid(IReadOnlyList<VisionPoint2D> points, IReadOnlyList<double> weights)
    {
        double x = 0, y = 0, sum = 0;
        for (var index = 0; index < points.Count; index++)
        {
            var weight = weights[index];
            if (weight <= 0) continue;
            x += points[index].X * weight;
            y += points[index].Y * weight;
            sum += weight;
        }
        return sum > 0 ? new VisionPoint2D(x / sum, y / sum) : Centroid(points);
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
        VisionPoint2D[] measured, VisionPoint2D[] reference, bool closed, Affine transform, int sampleBudget,
        BestFitMatchMode matchMode = BestFitMatchMode.ContourIcp)
    {
        var stride = Math.Max(1, measured.Length / Math.Max(1, sampleBudget));
        var sum = 0d;
        var count = 0;
        for (var index = 0; index < measured.Length; index += stride)
        {
            var mapped = transform.Apply(measured[index]);
            var distance = matchMode == BestFitMatchMode.PointSetIcp
                ? NearestPoint(reference, mapped).Distance
                : NearestOnPolyline(reference, closed, mapped).Distance;
            sum += distance * distance;
            count++;
        }
        return count > 0 ? Math.Sqrt(sum / count) : 0d;
    }

    /// <summary>以源质心为中心做镜像后再旋转到目标质心，供 allowMirror 的起始候选评估。</summary>
    internal static Affine MirrorStart(VisionPoint2D source, VisionPoint2D target, double rotationDeg)
    {
        var radians = rotationDeg * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var a = cos; var b = sin; var c = sin; var d = -cos;
        return new Affine(a, b, target.X - (a * source.X + b * source.Y),
                          c, d, target.Y - (c * source.X + d * source.Y));
    }

    /// <summary>
    /// 整圈粗搜（30° 步长）挑最优起始角。ICP 只收敛到最近的局部极小，
    /// 不给初值时 25° 的旋转会被配到完全错误的弧段上——这是 best-fit 最常见的现场失败。
    /// allowMirror 时同时对反射候选做粗搜，避免镜像件被硬配成错误的保向姿态。
    /// </summary>
    internal static Affine BestStart(
        VisionPoint2D[] measured, VisionPoint2D[] reference, bool closed,
        VisionPoint2D sourceCentre, VisionPoint2D targetCentre, Affine fallback,
        bool allowMirror = false, BestFitMatchMode matchMode = BestFitMatchMode.ContourIcp)
    {
        var best = fallback;
        var bestResidual = QuickResidual(measured, reference, closed, fallback, 200, matchMode);
        var bestDegrees = double.NaN;
        var bestIsMirror = false;

        for (var degrees = -180; degrees < 180; degrees += 30)
        {
            var candidate = StartTransform(sourceCentre, targetCentre, degrees);
            var residual = QuickResidual(measured, reference, closed, candidate, 200, matchMode);
            if (residual < bestResidual - 1e-12)
            {
                bestResidual = residual; best = candidate; bestDegrees = degrees; bestIsMirror = false;
            }
            if (allowMirror)
            {
                var mirroredCandidate = MirrorStart(sourceCentre, targetCentre, degrees);
                var mirroredResidual = QuickResidual(measured, reference, closed, mirroredCandidate, 200, matchMode);
                if (mirroredResidual < bestResidual - 1e-12)
                {
                    bestResidual = mirroredResidual; best = mirroredCandidate; bestDegrees = degrees; bestIsMirror = true;
                }
            }
        }

        // 二级细搜：光滑圆弧上点到点 ICP 的旋转梯度很弱，5° 步长的起点才能保证精修落到正确极小。
        if (!double.IsNaN(bestDegrees))
        {
            for (var offset = -30.0; offset <= 30.0; offset += 5.0)
            {
                var candidate = bestIsMirror
                    ? MirrorStart(sourceCentre, targetCentre, bestDegrees + offset)
                    : StartTransform(sourceCentre, targetCentre, bestDegrees + offset);
                var residual = QuickResidual(measured, reference, closed, candidate, 200, matchMode);
                if (residual < bestResidual - 1e-12)
                {
                    bestResidual = residual; best = candidate;
                }
            }
        }
        return best;
    }

    private static double Median(double[] sorted)
    {
        if (sorted.Length == 0) return 0;
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    /// <summary>按残差与权重重选参与下一轮求解的索引；离群点不参与解算但保留在最终评价里。</summary>
    internal static List<int> SelectInliers(
        int[] active, double[] distances, string outlierMethod, double trim, double madScale, int minKeep)
    {
        if (active.Length == 0) return new List<int>();
        if (outlierMethod == "none") return active.ToList();
        if (outlierMethod == "trim")
        {
            var keepCount = trim <= 0
                ? active.Length
                : Math.Min(active.Length, Math.Max(minKeep, (int)Math.Ceiling(active.Length * (1 - trim))));
            return active.OrderBy(index => distances[index]).ThenBy(index => index).Take(keepCount).ToList();
        }
        var sortedDistances = active.Select(index => distances[index]).OrderBy(value => value).ToArray();
        var median = Median(sortedDistances);
        var deviations = sortedDistances.Select(value => Math.Abs(value - median)).OrderBy(value => value).ToArray();
        var mad = Median(deviations);
        var threshold = mad <= 1e-15 ? median + 1e-12 : median + madScale * 1.4826 * mad;
        var selected = active.Where(index => distances[index] <= threshold + 1e-12)
            .OrderBy(index => distances[index]).ThenBy(index => index).ToList();
        if (selected.Count < Math.Min(minKeep, active.Length))
            selected = active.OrderBy(index => distances[index]).ThenBy(index => index)
                .Take(Math.Min(minKeep, active.Length)).ToList();
        return selected;
    }

    /// <summary>最终残差评价使用的离群阈值；none 返回最大残差（全部视为内点）。</summary>
    internal static double ComputeOutlierCutoff(
        double[] distances, string outlierMethod, double trim, double madScale)
    {
        if (distances.Length == 0) return 0;
        if (outlierMethod == "none") return distances.Max();
        var sortedDistances = distances.OrderBy(value => value).ToArray();
        if (outlierMethod == "trim")
        {
            if (trim <= 0) return sortedDistances[^1];
            var keepCount = Math.Min(distances.Length,
                Math.Max(3, (int)Math.Ceiling(distances.Length * (1 - trim))));
            return sortedDistances[keepCount - 1];
        }
        var median = Median(sortedDistances);
        var deviations = sortedDistances.Select(value => Math.Abs(value - median)).OrderBy(value => value).ToArray();
        var mad = Median(deviations);
        return mad <= 1e-15 ? median + 1e-12 : median + madScale * 1.4826 * mad;
    }

    internal static (Affine Transform, int Iterations, bool Converged) Refine(
        VisionPoint2D[] measured, double[] weights, VisionPoint2D[] reference, bool closed,
        VisionPoint2D[] datumMeasured, VisionPoint2D[] datumReference, double datumWeight,
        Affine start, int maxIterations, double trim, double tolerance,
        string fitMode, bool allowMirror, string outlierMethod, double outlierMadScale,
        BestFitMatchMode matchMode, CancellationToken token)
    {
        var current = start;
        var moved = new VisionPoint2D[measured.Length];
        var matched = new VisionPoint2D[measured.Length];
        var distances = new double[measured.Length];
        var activeIndices = Enumerable.Range(0, measured.Length).Where(index => weights[index] > 0).ToArray();
        var iterations = 0;
        var converged = false;
        var datumCount = datumMeasured.Length;

        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            token.ThrowIfCancellationRequested();
            iterations = iteration;
            for (var index = 0; index < measured.Length; index++)
            {
                moved[index] = current.Apply(measured[index]);
                var (distance, nearest) = matchMode == BestFitMatchMode.PointSetIcp
                    ? NearestPoint(reference, moved[index])
                    : NearestOnPolyline(reference, closed, moved[index]);
                matched[index] = nearest;
                distances[index] = distance;
            }

            var kept = SelectInliers(activeIndices, distances, outlierMethod, trim, outlierMadScale, 3);
            var total = kept.Count + datumCount;
            var sourceKeep = new VisionPoint2D[total];
            var targetKeep = new VisionPoint2D[total];
            var weightKeep = new double[total];
            for (var slot = 0; slot < kept.Count; slot++)
            {
                var index = kept[slot];
                sourceKeep[slot] = moved[index];
                targetKeep[slot] = matched[index];
                weightKeep[slot] = weights[index];
            }
            for (var datum = 0; datum < datumCount; datum++)
            {
                sourceKeep[kept.Count + datum] = current.Apply(datumMeasured[datum]);
                targetKeep[kept.Count + datum] = datumReference[datum];
                weightKeep[kept.Count + datum] = datumWeight;
            }

            var delta = SolveWeighted(sourceKeep, targetKeep, weightKeep, fitMode, allowMirror);
            current = current.Then(delta);
            var move = Math.Abs(delta.Tx) + Math.Abs(delta.Ty);
            var turn = Math.Abs(delta.RotationDeg);
            var matrixChange = Math.Max(Math.Max(Math.Abs(delta.A - 1), Math.Abs(delta.B)),
                Math.Max(Math.Abs(delta.C), Math.Abs(delta.D - 1)));
            if (move < tolerance && turn < 1e-7 && (fitMode != "affine" || matrixChange < 1e-8))
            {
                converged = true;
                break;
            }
        }

        return (current, iterations, converged);
    }
}

/// <summary>
/// 最佳拟合对齐（measure.bestFitAlign）：实测轮廓 → 理论轮廓的刚体对齐，GD&T 节点的共同前置。
/// 用 trimmed ICP 求对应点、Kabsch 闭式解求变换，全流程确定性。
/// </summary>
