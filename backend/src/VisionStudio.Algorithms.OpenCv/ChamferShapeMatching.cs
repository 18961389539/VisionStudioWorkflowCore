namespace VisionStudio.Algorithms;

/// <summary>
/// Pure-managed edge/chamfer shape matching (HALCON find_shape_model / Cognex PatMax
/// direction — NOT parity). Model contour points may carry gradient normals for polarity.
/// Score = 0.7 * coverage + 0.3 * exp(-meanCoveredDistance / tolerance) * coverage, then
/// optional clutter multiply (1 - clutterScore).
/// Depth vs PatMax/HALCON: continuous parabolic angle+scale refine after discrete search,
/// gradient-direction polarity, unexplained-edge clutter, optional XLD-ish contour snap along
/// normals, and multi-level pyramid coarse-to-fine. Still short of PatMax feature vectors /
/// trained clutter models / full HALCON XLD least-squares deformation.
/// </summary>
public static class ChamferShapeMatching
{
    /// <summary>Origin-relative contour sample. Nx/Ny are template-space unit gradient (brighter side); zero = unoriented.</summary>
    public readonly record struct ModelPoint(double X, double Y, double Nx = 0, double Ny = 0)
    {
        public bool HasNormal => Nx * Nx + Ny * Ny > 1e-12;
    }

    public sealed record Options(
        double AngleMinDeg = -180, double AngleMaxDeg = 180, double AngleStepDeg = 5,
        double ScaleMin = 1, double ScaleMax = 1, double ScaleStep = 0.1,
        double MinScore = 0.6, int MaxTargets = 5, double MinCenterDistance = 20,
        double TolerancePx = 2.5, int MaxModelPoints = 240, int CoarseStride = 4,
        bool IgnorePolarity = true,
        double PolarityCosine = 0.0,
        double MinGradient = 0,
        bool IgnoreGlobalPolarity = false,
        bool ClutterEnabled = false,
        double MaxClutterScore = 1,
        bool ScoreUsingClutter = false,
        double ClutterTolerancePx = 0,
        int ClutterRoiX = 0, int ClutterRoiY = 0, int ClutterRoiWidth = 0, int ClutterRoiHeight = 0,
        int PyramidLevels = 1,
        bool ContinuousPoseRefine = true,
        bool XldContourSnap = true,
        bool SubpixelRefine = true,
        double MaxDeformationPx = 0);

    public sealed record Hit(
        double X, double Y, double AngleDeg, double Scale, double Score,
        double Coverage, double MeanDistancePx, int ModelPoints,
        double PolarityMatchFraction = 1,
        double ClutterScore = 0,
        double CoverageScore = 0,
        double DistanceScore = 0,
        double NativeScore = 0,
        double AngleRefineDeltaDeg = 0,
        double ScaleRefineDelta = 0,
        double XldSnapDeltaPx = 0,
        int PyramidLevelUsed = 1,
        double OcclusionRatio = 0,
        double CalibratedScore = 0,
        double Confidence = 0,
        double MeasuredDeformationPx = 0);

    public static ModelPoint[] BuildModel(IReadOnlyList<ModelPoint> points, int maxPoints)
    {
        if (points.Count == 0) return [];
        if (maxPoints <= 0 || points.Count <= maxPoints) return points.ToArray();
        var stride = (double)points.Count / maxPoints;
        var result = new ModelPoint[maxPoints];
        for (var i = 0; i < maxPoints; i++) result[i] = points[(int)(i * stride)];
        return result;
    }

    public static double[,] DistanceTransform(bool[,] edges, CancellationToken cancellationToken = default)
    {
        var h = edges.GetLength(0); var w = edges.GetLength(1);
        const double inf = 1e6; const double d2 = 1.4142135623730951;
        var dist = new double[h, w];
        for (var y = 0; y < h; y++)
        {
            if ((y & 0x3F) == 0) cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < w; x++) dist[y, x] = edges[y, x] ? 0d : inf;
        }
        for (var y = 0; y < h; y++)
        {
            if ((y & 0x3F) == 0) cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < w; x++)
            {
                var v = dist[y, x];
                if (x > 0) v = Math.Min(v, dist[y, x - 1] + 1);
                if (y > 0) v = Math.Min(v, dist[y - 1, x] + 1);
                if (x > 0 && y > 0) v = Math.Min(v, dist[y - 1, x - 1] + d2);
                if (x < w - 1 && y > 0) v = Math.Min(v, dist[y - 1, x + 1] + d2);
                dist[y, x] = v;
            }
        }
        for (var y = h - 1; y >= 0; y--)
        {
            if ((y & 0x3F) == 0) cancellationToken.ThrowIfCancellationRequested();
            for (var x = w - 1; x >= 0; x--)
            {
                var v = dist[y, x];
                if (x < w - 1) v = Math.Min(v, dist[y, x + 1] + 1);
                if (y < h - 1) v = Math.Min(v, dist[y + 1, x] + 1);
                if (x < w - 1 && y < h - 1) v = Math.Min(v, dist[y + 1, x + 1] + d2);
                if (x > 0 && y < h - 1) v = Math.Min(v, dist[y + 1, x - 1] + d2);
                dist[y, x] = v;
            }
        }
        return dist;
    }

    public static (double Score, double Coverage, double MeanDistance, double PolarityMatchFraction, double CoverageScore, double DistanceScore) ScoreAt(
        double[,] dist, IReadOnlyList<ModelPoint> model, double cx, double cy, double angleDeg, double scale, double tolerancePx,
        bool ignorePolarity = true, double[,]? gradX = null, double[,]? gradY = null, double polarityCosine = 0, double minGradient = 0,
        bool ignoreGlobalPolarity = false, double maxDeformationPx = 0)
    {
        var h = dist.GetLength(0); var w = dist.GetLength(1);
        var rad = angleDeg * Math.PI / 180; var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        var effectiveTol = tolerancePx + Math.Max(0d, maxDeformationPx);
        var covered = 0; var coveredDist = 0d; var polarityOk = 0; var polarityChecked = 0;
        var posCount = 0; var posDistSum = 0d; var negCount = 0; var negDistSum = 0d;
        var useGlobalPolarity = ignoreGlobalPolarity && gradX is not null && gradY is not null;
        var usePolarity = !useGlobalPolarity && !ignorePolarity && gradX is not null && gradY is not null;
        foreach (var p in model)
        {
            var x = cx + (cos * p.X + sin * p.Y) * scale;
            var y = cy + (-sin * p.X + cos * p.Y) * scale;
            var xi = (int)Math.Round(x); var yi = (int)Math.Round(y);
            if (xi < 0 || yi < 0 || xi >= w || yi >= h) continue;
            var d = dist[yi, xi];
            if (d > effectiveTol) continue;

            if (useGlobalPolarity)
            {
                if (p.HasNormal)
                {
                    polarityChecked++;
                    var nx = cos * p.Nx + sin * p.Ny;
                    var ny = -sin * p.Nx + cos * p.Ny;
                    var gx = gradX![yi, xi]; var gy = gradY![yi, xi];
                    var mag = Math.Sqrt(gx * gx + gy * gy);
                    if (mag < Math.Max(1e-6, minGradient)) continue;
                    var dot = (nx * gx + ny * gy) / mag;
                    if (dot >= polarityCosine) { posCount++; posDistSum += d; }
                    if (-dot >= polarityCosine) { negCount++; negDistSum += d; }
                }
                else
                {
                    posCount++; posDistSum += d;
                    negCount++; negDistSum += d;
                }
                continue;
            }

            if (usePolarity && p.HasNormal)
            {
                polarityChecked++;
                // Rotate normal with the same image-space convention as points.
                var nx = (cos * p.Nx + sin * p.Ny);
                var ny = (-sin * p.Nx + cos * p.Ny);
                var gx = gradX![yi, xi]; var gy = gradY![yi, xi];
                var mag = Math.Sqrt(gx * gx + gy * gy);
                if (mag < Math.Max(1e-6, minGradient)) continue;
                var dot = (nx * gx + ny * gy) / mag;
                if (dot < polarityCosine) continue;
                polarityOk++;
            }

            covered++;
            coveredDist += d;
        }
        if (useGlobalPolarity)
        {
            var usePos = posCount >= negCount;
            covered = usePos ? posCount : negCount;
            coveredDist = usePos ? posDistSum : negDistSum;
            polarityOk = covered;
        }
        if (model.Count == 0) return (0, 0, double.PositiveInfinity, 1, 0, 0);
        var coverage = (double)covered / model.Count;
        var mean = covered > 0 ? coveredDist / covered : effectiveTol * 4;
        var coverageScore = coverage;
        var distScale = Math.Max(0.1, tolerancePx + Math.Max(0d, maxDeformationPx) * 0.5);
        var distanceScore = Math.Exp(-mean / distScale) * coverage;
        var score = 0.7 * coverageScore + 0.3 * distanceScore;
        var polarityFrac = polarityChecked == 0 ? 1.0 : (double)polarityOk / polarityChecked;
        return (score, coverage, mean, polarityFrac, coverageScore, distanceScore);
    }

    /// <summary>旋转+缩放后的模型点与法向（模板空间），同一 (angle, scale) 下的整张网格共用。</summary>
    private readonly record struct PreparedPoint(double X, double Y, double Nx, double Ny, bool HasNormal);

    /// <summary>
    /// 把旋转与缩放提到网格循环外（2026-12-01）：旧实现每个网格位置都重算 sin/cos 并对全部
    /// 模型点做一次旋转缩放，粗搜索因此是 O(网格×位姿×点数) 次三角函数与乘加。这里每位姿
    /// 只准备一次，网格内退化为加法与查表；运算次序与原实现一致，结果逐位相同。
    /// </summary>
    private static PreparedPoint[] PrepareModel(IReadOnlyList<ModelPoint> model, double angleDeg, double scale)
    {
        var rad = angleDeg * Math.PI / 180; var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        var prepared = new PreparedPoint[model.Count];
        for (var index = 0; index < prepared.Length; index++)
        {
            var p = model[index];
            prepared[index] = new(
                (cos * p.X + sin * p.Y) * scale,
                (-sin * p.X + cos * p.Y) * scale,
                cos * p.Nx + sin * p.Ny,
                -sin * p.Nx + cos * p.Ny,
                p.HasNormal);
        }
        return prepared;
    }

    /// <summary>与 <see cref="ScoreAt"/> 同口径，但模型点已按当前位姿预变换（仅平移）。</summary>
    private static (double Score, double Coverage, double MeanDistance, double PolarityMatchFraction, double CoverageScore, double DistanceScore) ScorePrepared(
        double[,] dist, PreparedPoint[] model, double cx, double cy, double tolerancePx,
        bool ignorePolarity, double[,]? gradX, double[,]? gradY, double polarityCosine, double minGradient,
        bool ignoreGlobalPolarity = false, double maxDeformationPx = 0)
    {
        var h = dist.GetLength(0); var w = dist.GetLength(1);
        var effectiveTol = tolerancePx + Math.Max(0d, maxDeformationPx);
        var covered = 0; var coveredDist = 0d; var polarityOk = 0; var polarityChecked = 0;
        var posCount = 0; var posDistSum = 0d; var negCount = 0; var negDistSum = 0d;
        var useGlobalPolarity = ignoreGlobalPolarity && gradX is not null && gradY is not null;
        var usePolarity = !useGlobalPolarity && !ignorePolarity && gradX is not null && gradY is not null;
        foreach (var p in model)
        {
            var x = cx + p.X;
            var y = cy + p.Y;
            var xi = (int)Math.Round(x); var yi = (int)Math.Round(y);
            if (xi < 0 || yi < 0 || xi >= w || yi >= h) continue;
            var d = dist[yi, xi];
            if (d > effectiveTol) continue;

            if (useGlobalPolarity)
            {
                if (p.HasNormal)
                {
                    polarityChecked++;
                    var gx = gradX![yi, xi]; var gy = gradY![yi, xi];
                    var mag = Math.Sqrt(gx * gx + gy * gy);
                    if (mag < Math.Max(1e-6, minGradient)) continue;
                    var dot = (p.Nx * gx + p.Ny * gy) / mag;
                    if (dot >= polarityCosine) { posCount++; posDistSum += d; }
                    if (-dot >= polarityCosine) { negCount++; negDistSum += d; }
                }
                else
                {
                    posCount++; posDistSum += d;
                    negCount++; negDistSum += d;
                }
                continue;
            }

            if (usePolarity && p.HasNormal)
            {
                polarityChecked++;
                var nx = p.Nx;
                var ny = p.Ny;
                var gx = gradX![yi, xi]; var gy = gradY![yi, xi];
                var mag = Math.Sqrt(gx * gx + gy * gy);
                if (mag < Math.Max(1e-6, minGradient)) continue;
                var dot = (nx * gx + ny * gy) / mag;
                if (dot < polarityCosine) continue;
                polarityOk++;
            }

            covered++;
            coveredDist += d;
        }
        if (useGlobalPolarity)
        {
            var usePos = posCount >= negCount;
            covered = usePos ? posCount : negCount;
            coveredDist = usePos ? posDistSum : negDistSum;
            polarityOk = covered;
        }
        if (model.Length == 0) return (0, 0, double.PositiveInfinity, 1, 0, 0);
        var coverage = (double)covered / model.Length;
        var mean = covered > 0 ? coveredDist / covered : effectiveTol * 4;
        var coverageScore = coverage;
        var distScale = Math.Max(0.1, tolerancePx + Math.Max(0d, maxDeformationPx) * 0.5);
        var distanceScore = Math.Exp(-mean / distScale) * coverage;
        var score = 0.7 * coverageScore + 0.3 * distanceScore;
        var polarityFrac = polarityChecked == 0 ? 1.0 : (double)polarityOk / polarityChecked;
        return (score, coverage, mean, polarityFrac, coverageScore, distanceScore);
    }

    /// <summary>Fraction of scene edge pixels inside ROI that are farther than clutterTolerance from any projected model point.</summary>
    public static double MeasureClutter(
        bool[,] sceneEdges, IReadOnlyList<ModelPoint> model, double cx, double cy, double angleDeg, double scale,
        double clutterTolerancePx, int roiX, int roiY, int roiW, int roiH)
    {
        var h = sceneEdges.GetLength(0); var w = sceneEdges.GetLength(1);
        var x0 = Math.Clamp(roiX, 0, w); var y0 = Math.Clamp(roiY, 0, h);
        var x1 = Math.Clamp(roiX + Math.Max(0, roiW), 0, w); var y1 = Math.Clamp(roiY + Math.Max(0, roiH), 0, h);
        if (x1 <= x0 || y1 <= y0) { x0 = 0; y0 = 0; x1 = w; y1 = h; }

        var rad = angleDeg * Math.PI / 180; var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        var projected = new List<(double X, double Y)>(model.Count);
        foreach (var p in model)
            projected.Add((cx + (cos * p.X + sin * p.Y) * scale, cy + (-sin * p.X + cos * p.Y) * scale));

        var tol2 = clutterTolerancePx * clutterTolerancePx;
        var edgeCount = 0; var unexplained = 0;
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
        {
            if (!sceneEdges[y, x]) continue;
            edgeCount++;
            var explained = false;
            foreach (var (px, py) in projected)
            {
                var dx = x - px; var dy = y - py;
                if (dx * dx + dy * dy <= tol2) { explained = true; break; }
            }
            if (!explained) unexplained++;
        }
        return edgeCount == 0 ? 0 : (double)unexplained / edgeCount;
    }

    /// <summary>
    /// 场景边缘像素的空间索引（2026-12-01）。同一 Search 的所有 clutter 候选共用同一 ROI 边缘集合：
    /// 旧实现为每个候选重新扫描 ROI，并对每个边缘像素遍历全部模型点（O(边缘×模型)）；
    /// 这里按单元格索引边缘像素，改为遍历投影模型点、只检查邻域单元格，判定条件与旧实现逐位一致。
    /// </summary>
    private sealed class ClutterEdgeIndex
    {
        private const double MaxCells = 1_000_000d;
        private readonly int[] _x;
        private readonly int[] _y;
        private readonly int[] _head;
        private readonly int[] _next;
        private readonly int[] _stamp;
        private readonly int _cellsX;
        private readonly int _cellsY;
        private readonly double _cell;
        private readonly double _originX;
        private readonly double _originY;
        private int _generation;

        private ClutterEdgeIndex(int[] x, int[] y, int[] head, int[] next, int[] stamp,
            int cellsX, int cellsY, double cell, double originX, double originY)
            => (_x, _y, _head, _next, _stamp, _cellsX, _cellsY, _cell, _originX, _originY)
                = (x, y, head, next, stamp, cellsX, cellsY, cell, originX, originY);

        public static ClutterEdgeIndex? Build(bool[,] sceneEdges, double tolerancePx, int roiX, int roiY, int roiW, int roiH, CancellationToken cancellationToken = default)
        {
            var h = sceneEdges.GetLength(0); var w = sceneEdges.GetLength(1);
            var x0 = Math.Clamp(roiX, 0, w); var y0 = Math.Clamp(roiY, 0, h);
            var x1 = Math.Clamp(roiX + Math.Max(0, roiW), 0, w); var y1 = Math.Clamp(roiY + Math.Max(0, roiH), 0, h);
            if (x1 <= x0 || y1 <= y0) { x0 = 0; y0 = 0; x1 = w; y1 = h; }

            var xs = new List<int>(); var ys = new List<int>();
            for (var y = y0; y < y1; y++)
            {
                if ((y & 0x3F) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (var x = x0; x < x1; x++)
                    if (sceneEdges[y, x]) { xs.Add(x); ys.Add(y); }
            }
            if (xs.Count == 0) return null;

            // 单元格边长不小于 tolerance：任意"距离 ≤ tolerance"的边缘像素必落在该点的 3×3 邻域内。
            var spanX = Math.Max(0, x1 - x0); var spanY = Math.Max(0, y1 - y0);
            var cell = Math.Max(tolerancePx, 1d);
            if (spanX > 0 && spanY > 0)
                cell = Math.Max(cell, Math.Sqrt(spanX * (double)spanY / MaxCells));
            var cellsX = Math.Max(1, (int)Math.Ceiling(spanX / cell));
            var cellsY = Math.Max(1, (int)Math.Ceiling(spanY / cell));

            var head = new int[cellsX * cellsY];
            Array.Fill(head, -1);
            var next = new int[xs.Count];
            for (var i = 0; i < xs.Count; i++)
            {
                var cellX = Math.Clamp((int)((xs[i] - x0) / cell), 0, cellsX - 1);
                var cellY = Math.Clamp((int)((ys[i] - y0) / cell), 0, cellsY - 1);
                var slot = cellY * cellsX + cellX;
                next[i] = head[slot];
                head[slot] = i;
            }
            return new(xs.ToArray(), ys.ToArray(), head, next, new int[xs.Count], cellsX, cellsY, cell, x0, y0);
        }

        /// <summary>与 <see cref="MeasureClutter"/> 同口径，但只检查投影点邻域内的边缘像素。</summary>
        public double Measure(IReadOnlyList<ModelPoint> model, double cx, double cy, double angleDeg, double scale, double tolerancePx)
        {
            var rad = angleDeg * Math.PI / 180; var cos = Math.Cos(rad); var sin = Math.Sin(rad);
            var tol2 = tolerancePx * tolerancePx;
            var stamp = ++_generation;
            var explained = 0;
            var edgeCount = _x.Length;
            foreach (var p in model)
            {
                var px = cx + (cos * p.X + sin * p.Y) * scale;
                var py = cy + (-sin * p.X + cos * p.Y) * scale;
                var fx = (px - _originX) / _cell;
                var fy = (py - _originY) / _cell;
                // 极端坐标直接跳过：它不可能落在 ROI 边缘像素的 tolerance 邻域内，也避免 int 转换溢出。
                if (!(fx > -32768 && fx < 32767 && fy > -32768 && fy < 32767)) continue;
                var cellX = (int)Math.Floor(fx); var cellY = (int)Math.Floor(fy);
                var lowX = Math.Max(0, cellX - 1); var highX = Math.Min(_cellsX - 1, cellX + 1);
                var lowY = Math.Max(0, cellY - 1); var highY = Math.Min(_cellsY - 1, cellY + 1);
                for (var gridY = lowY; gridY <= highY; gridY++)
                for (var gridX = lowX; gridX <= highX; gridX++)
                {
                    for (var index = _head[gridY * _cellsX + gridX]; index >= 0; index = _next[index])
                    {
                        if (_stamp[index] == stamp) continue;
                        var dx = _x[index] - px; var dy = _y[index] - py;
                        if (dx * dx + dy * dy > tol2) continue;
                        _stamp[index] = stamp;
                        explained++;
                        if (explained == edgeCount) return 0;
                    }
                }
            }
            return (double)(edgeCount - explained) / edgeCount;
        }
    }

    public sealed record SuppressedHit(Hit Hit, string Reason);

    public static IReadOnlyList<Hit> Search(
        double[,] dist, IReadOnlyList<ModelPoint> model, Options o,
        bool[,]? sceneEdges = null, double[,]? gradX = null, double[,]? gradY = null,
        List<SuppressedHit>? suppressed = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (model.Count < 8) throw new InvalidOperationException("Chamfer shape model needs at least 8 contour points.");
        if (!double.IsFinite(o.AngleMinDeg) || !double.IsFinite(o.AngleMaxDeg) || o.AngleMinDeg > o.AngleMaxDeg)
            throw new InvalidOperationException("AngleMinDeg must be finite and <= AngleMaxDeg.");
        if (!double.IsFinite(o.ScaleMin) || !double.IsFinite(o.ScaleMax) || o.ScaleMin <= 0 || o.ScaleMin > o.ScaleMax)
            throw new InvalidOperationException("ScaleMin must be finite, > 0, and <= ScaleMax.");
        var h = dist.GetLength(0); var w = dist.GetLength(1);
        var levels = Math.Clamp(o.PyramidLevels <= 0 ? 1 : o.PyramidLevels, 1, 4);
        var coarse = BuildModel(model, Math.Min(80, o.MaxModelPoints));
        // Pyramid refines seeds only — never coarsens the initial search grid (keeps CoarseStride).
        var stride = Math.Max(1, o.CoarseStride);
        var clutterTol = o.ClutterTolerancePx > 0 ? o.ClutterTolerancePx : o.TolerancePx * 1.5;
        // 边缘像素索引只建一次：同一 Search 的所有候选共用同一场景与 ROI。
        var clutterIndex = o.ClutterEnabled && sceneEdges is not null
            ? ClutterEdgeIndex.Build(sceneEdges, clutterTol, o.ClutterRoiX, o.ClutterRoiY, o.ClutterRoiWidth, o.ClutterRoiHeight, cancellationToken)
            : null;
        var candidates = new List<Hit>();
        // 位姿（scale × angle）彼此独立：按位姿并行，每位姿内部保持原来的 y/x 顺序，
        // 最后按位姿顺序拼接——候选顺序与旧的串行实现逐条一致，后续稳定排序不受影响。
        var poses = new List<(double AngleDeg, double Scale)>();
        for (var scale = o.ScaleMin; scale <= o.ScaleMax + 1e-9; scale += o.ScaleStep <= 0 ? 1 : o.ScaleStep)
        {
            for (var angle = o.AngleMinDeg; angle <= o.AngleMaxDeg + 1e-9; angle += o.AngleStepDeg <= 0 ? 5 : o.AngleStepDeg)
                poses.Add((angle, scale));
            if (o.ScaleStep <= 0) break;
        }
        if (poses.Count > 0)
        {
            var perPose = new List<Hit>[poses.Count];
            Parallel.For(0, poses.Count, new ParallelOptions { CancellationToken = cancellationToken }, poseIndex =>
            {
                var (angle, scale) = poses[poseIndex];
                var prepared = PrepareModel(coarse, angle, scale);
                var scoredHits = new List<Hit>();
                for (var y = stride / 2; y < h; y += stride)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (var x = stride / 2; x < w; x += stride)
                    {
                        var scored = ScorePrepared(dist, prepared, x, y, o.TolerancePx, o.IgnorePolarity, gradX, gradY, o.PolarityCosine, o.MinGradient, o.IgnoreGlobalPolarity, o.MaxDeformationPx);
                        if (scored.Score >= o.MinScore * 0.75)
                            scoredHits.Add(ToHit(x, y, angle, scale, scored, coarse.Length, nativeOnly: true) with { PyramidLevelUsed = levels });
                    }
                }
                perPose[poseIndex] = scoredHits;
            });
            foreach (var scoredHits in perPose) candidates.AddRange(scoredHits);
        }
        for (var level = levels - 1; level >= 1; level--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fineStride = Math.Max(1, o.CoarseStride * Math.Max(1, level));
            var seeds = candidates.OrderByDescending(c => c.Score).Take(24).ToList();
            var next = new List<Hit>();
            foreach (var seed in seeds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var best = seed;
                // 种子位姿固定，邻域搜索复用同一份预变换模型点。
                var prepared = PrepareModel(coarse, seed.AngleDeg, seed.Scale);
                for (var dy = -fineStride; dy <= fineStride; dy += Math.Max(1, fineStride / 2))
                for (var dx = -fineStride; dx <= fineStride; dx += Math.Max(1, fineStride / 2))
                {
                    var scored = ScorePrepared(dist, prepared, seed.X + dx, seed.Y + dy, o.TolerancePx, o.IgnorePolarity, gradX, gradY, o.PolarityCosine, o.MinGradient, o.IgnoreGlobalPolarity, o.MaxDeformationPx);
                    if (scored.Score > best.Score + 1e-9)
                        best = ToHit(seed.X + dx, seed.Y + dy, seed.AngleDeg, seed.Scale, scored, coarse.Length, nativeOnly: true) with { PyramidLevelUsed = level };
                }
                next.Add(best);
            }
            candidates = next;
        }
        var refined = new List<Hit>();
        foreach (var c in candidates.OrderByDescending(c => c.Score).Take(40))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var best = Refine(dist, model, c, o, gradX, gradY);
            if (o.ContinuousPoseRefine)
                best = RefineContinuousPose(dist, model, best, o, gradX, gradY);
            if (o.XldContourSnap)
                best = SnapContourAlongGradient(dist, model, best, o, gradX, gradY);
            best = ApplyClutter(best, model, o, clutterTol, clutterIndex);
            if (best.AngleDeg < o.AngleMinDeg - 1e-6 || best.AngleDeg > o.AngleMaxDeg + 1e-6)
            {
                suppressed?.Add(new SuppressedHit(best, "angle-out-of-range"));
                continue;
            }
            if (best.Scale < o.ScaleMin - 1e-6 || best.Scale > o.ScaleMax + 1e-6)
            {
                suppressed?.Add(new SuppressedHit(best, "scale-out-of-range"));
                continue;
            }
            if (best.Score >= o.MinScore && (!o.ClutterEnabled || best.ClutterScore <= o.MaxClutterScore + 1e-12))
            {
                var occlusionRatio = Math.Clamp(1d - best.Coverage, 0d, 1d);
                var effectiveTol = o.TolerancePx + Math.Max(0d, o.MaxDeformationPx);
                var measuredDeformation = MeasureDeformationPx(dist, model, best.X, best.Y, best.AngleDeg, best.Scale, effectiveTol);
                var deformationPenalty = o.MaxDeformationPx > 0
                    ? Math.Exp(-0.15 * Math.Max(0d, measuredDeformation - 1d) / Math.Max(1d, o.MaxDeformationPx))
                    : 1d;
                var calibratedScore = Math.Clamp(best.Score * (1d - 0.1 * occlusionRatio) * best.PolarityMatchFraction * deformationPenalty, 0d, 1d);
                var confidence = o.MinScore >= 1d - 1e-9
                    ? (calibratedScore >= o.MinScore ? 1d : 0d)
                    : Math.Clamp((calibratedScore - o.MinScore) / Math.Max(1e-9, 1d - o.MinScore), 0d, 1d);
                refined.Add(best with
                {
                    PyramidLevelUsed = levels,
                    OcclusionRatio = occlusionRatio,
                    MeasuredDeformationPx = measuredDeformation,
                    CalibratedScore = calibratedScore,
                    Confidence = confidence
                });
            }
        }
        var hits = new List<Hit>();
        var ordered = refined
            .OrderByDescending(r => r.CalibratedScore)
            .ThenByDescending(r => r.Confidence)
            .ThenBy(r => r.Y).ThenBy(r => r.X)
            .ThenBy(r => Math.Abs(r.AngleDeg))
            .ThenBy(r => Math.Abs(r.Scale - 1d))
            .ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hit = ordered[index];
            if (hits.Any(k => Math.Sqrt((k.X - hit.X) * (k.X - hit.X) + (k.Y - hit.Y) * (k.Y - hit.Y)) < o.MinCenterDistance))
            {
                suppressed?.Add(new SuppressedHit(hit, "min-center-distance"));
                continue;
            }
            if (hits.Count >= Math.Max(1, o.MaxTargets))
            {
                suppressed?.Add(new SuppressedHit(hit, "max-targets"));
                continue;
            }
            var sx = o.SubpixelRefine ? Subpixel(dist, model, hit, 1, o, gradX, gradY) : hit.X;
            var sy = o.SubpixelRefine ? Subpixel(dist, model, hit, 2, o, gradX, gradY) : hit.Y;
            hits.Add(hit with { X = sx, Y = sy });
        }
        return hits;
    }

    /// <summary>Model contour metrics for train diagnostics (point count, oriented point count, mean radius, mean normal magnitude).</summary>
    public static (int PointCount, int OrientedCount, double MeanRadiusPx, double MeanNormalMagnitude) ModelMetrics(IReadOnlyList<ModelPoint> model)
    {
        if (model.Count == 0) return (0, 0, 0, 0);
        var oriented = 0; var radius = 0d; var mag = 0d;
        foreach (var p in model)
        {
            radius += Math.Sqrt(p.X * p.X + p.Y * p.Y);
            var n = Math.Sqrt(p.Nx * p.Nx + p.Ny * p.Ny);
            mag += n;
            if (p.HasNormal) oriented++;
        }
        return (model.Count, oriented, radius / model.Count, mag / model.Count);
    }

    /// <summary>Parabolic peak refine on angle and uniform scale (continuous, not PatMax / HALCON XLD LS).</summary>
    private static Hit RefineContinuousPose(double[,] dist, IReadOnlyList<ModelPoint> model, Hit seed, Options o, double[,]? gradX, double[,]? gradY)
    {
        var da = Math.Max(0.25, o.AngleStepDeg / 4);
        var ds = Math.Max(0.01, (o.ScaleStep <= 0 ? 0.05 : o.ScaleStep) / 4);
        double Score(double a, double s) => ScoreAt(dist, model, seed.X, seed.Y,
            Math.Clamp(a, o.AngleMinDeg, o.AngleMaxDeg),
            Math.Clamp(s, Math.Max(0.05, o.ScaleMin), Math.Max(0.05, o.ScaleMax)),
            o.TolerancePx, o.IgnorePolarity, gradX, gradY, o.PolarityCosine, o.MinGradient, o.IgnoreGlobalPolarity, o.MaxDeformationPx).Score;
        var a0 = Math.Clamp(seed.AngleDeg, o.AngleMinDeg, o.AngleMaxDeg);
        var s0 = Score(a0, seed.Scale); var am = Score(a0 - da, seed.Scale); var ap = Score(a0 + da, seed.Scale);
        var denomA = am - 2 * s0 + ap;
        var angleOff = Math.Abs(denomA) < 1e-12 ? 0 : Math.Clamp(0.5 * (am - ap) / denomA, -1, 1) * da;
        var clampedAngle = Math.Clamp(a0 + angleOff, o.AngleMinDeg, o.AngleMaxDeg);
        var sc0 = Score(clampedAngle, seed.Scale); var sm = Score(clampedAngle, seed.Scale - ds); var sp = Score(clampedAngle, seed.Scale + ds);
        var denomS = sm - 2 * sc0 + sp;
        var scaleOff = Math.Abs(denomS) < 1e-12 ? 0 : Math.Clamp(0.5 * (sm - sp) / denomS, -1, 1) * ds;
        var angle = clampedAngle;
        var scale = Math.Clamp(seed.Scale + scaleOff, Math.Max(0.05, o.ScaleMin), Math.Max(0.05, o.ScaleMax));
        var scored = ScoreAt(dist, model, seed.X, seed.Y, angle, scale, o.TolerancePx, o.IgnorePolarity, gradX, gradY, o.PolarityCosine, o.MinGradient, o.IgnoreGlobalPolarity, o.MaxDeformationPx);
        if (scored.Score + 1e-9 < seed.Score) return seed;
        return ToHit(seed.X, seed.Y, angle, scale, scored, model.Count, nativeOnly: true) with
        {
            AngleRefineDeltaDeg = angle - seed.AngleDeg,
            ScaleRefineDelta = scale - seed.Scale,
            PyramidLevelUsed = seed.PyramidLevelUsed
        };
    }

    /// <summary>XLD-ish snap: average residual along model normals toward the chamfer zero-set (+/-1 px).</summary>
    private static Hit SnapContourAlongGradient(double[,] dist, IReadOnlyList<ModelPoint> model, Hit seed, Options o, double[,]? gradX, double[,]? gradY)
    {
        var h = dist.GetLength(0); var w = dist.GetLength(1);
        var rad = seed.AngleDeg * Math.PI / 180; var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        var sumDx = 0d; var sumDy = 0d; var used = 0;
        foreach (var p in model)
        {
            var lx = (cos * p.X - sin * p.Y) * seed.Scale;
            var ly = (sin * p.X + cos * p.Y) * seed.Scale;
            var px = seed.X + lx; var py = seed.Y + ly;
            var nx = cos * p.Nx - sin * p.Ny; var ny = sin * p.Nx + cos * p.Ny;
            var nmag = Math.Sqrt(nx * nx + ny * ny);
            if (nmag < 1e-6) { nx = lx; ny = ly; nmag = Math.Sqrt(nx * nx + ny * ny); }
            if (nmag < 1e-6) continue;
            nx /= nmag; ny /= nmag;
            var bestT = 0d; var bestD = SampleDist(dist, px, py, h, w);
            for (var t = -1.0; t <= 1.0 + 1e-9; t += 0.5)
            {
                var d = SampleDist(dist, px + t * nx, py + t * ny, h, w);
                if (d < bestD) { bestD = d; bestT = t; }
            }
            sumDx += bestT * nx; sumDy += bestT * ny; used++;
        }
        if (used < 4) return seed;
        var dx = sumDx / used; var dy = sumDy / used;
        var snapMag = Math.Sqrt(dx * dx + dy * dy);
        if (snapMag < 1e-4) return seed with { XldSnapDeltaPx = 0 };
        var scored = ScoreAt(dist, model, seed.X + dx, seed.Y + dy, seed.AngleDeg, seed.Scale, o.TolerancePx, o.IgnorePolarity, gradX, gradY, o.PolarityCosine, o.MinGradient, o.IgnoreGlobalPolarity, o.MaxDeformationPx);
        if (scored.Score + 1e-9 < seed.Score) return seed with { XldSnapDeltaPx = 0 };
        return ToHit(seed.X + dx, seed.Y + dy, seed.AngleDeg, seed.Scale, scored, model.Count, nativeOnly: true) with
        {
            AngleRefineDeltaDeg = seed.AngleRefineDeltaDeg,
            ScaleRefineDelta = seed.ScaleRefineDelta,
            XldSnapDeltaPx = snapMag,
            PyramidLevelUsed = seed.PyramidLevelUsed
        };
    }

    private static double SampleDist(double[,] dist, double x, double y, int h, int w)
    {
        var ix = (int)Math.Round(x); var iy = (int)Math.Round(y);
        if ((uint)ix >= (uint)w || (uint)iy >= (uint)h) return 1e6;
        return dist[iy, ix];
    }

    private static Hit ApplyClutter(Hit hit, IReadOnlyList<ModelPoint> model, Options o, double clutterTol, ClutterEdgeIndex? clutterIndex)
    {
        if (!o.ClutterEnabled || clutterIndex is null) return hit with { NativeScore = hit.Score };
        var clutter = clutterIndex.Measure(model, hit.X, hit.Y, hit.AngleDeg, hit.Scale, clutterTol);
        var native = hit.Score;
        var final = o.ScoreUsingClutter ? native * (1 - clutter) : native;
        return hit with { Score = final, ClutterScore = clutter, NativeScore = native };
    }

    private static Hit ToHit(double x, double y, double angle, double scale,
        (double Score, double Coverage, double MeanDistance, double PolarityMatchFraction, double CoverageScore, double DistanceScore) s,
        int modelPoints, bool nativeOnly)
        => new(x, y, angle, scale, s.Score, s.Coverage, s.MeanDistance, modelPoints, s.PolarityMatchFraction, 0, s.CoverageScore, s.DistanceScore, s.Score,
            OcclusionRatio: Math.Clamp(1d - s.Coverage, 0d, 1d),
            CalibratedScore: s.Score);

    /// <summary>精修邻域步长；用 readonly struct 而非元组数组，是为了能放进 stackalloc 且元素为 unmanaged。</summary>
    private readonly record struct StepOffset(double Dx, double Dy, double Da, double Ds);

    private static Hit Refine(double[,] dist, IReadOnlyList<ModelPoint> model, Hit seed, Options o, double[,]? gradX, double[,]? gradY)
    {
        var best = seed; var stepT = Math.Max(1d, o.CoarseStride / 2d); var stepA = Math.Max(0.5, o.AngleStepDeg / 2); var stepS = Math.Max(0.02, (o.ScaleStep <= 0 ? 0.1 : o.ScaleStep) / 2);
        for (var iter = 0; iter < 60; iter++)
        {
            var improved = false;
            // 8 个邻域偏移此前每轮 new[]{...} 分配一次（40 候选 × 60 轮 ≈ 2400 次/帧）。
            // 元素含运行时步长，用 Span 目标的集合表达式让编译器走 stackalloc，零 GC 压力。
            ReadOnlySpan<StepOffset> steps =
            [
                new(stepT, 0d, 0d, 0d), new(-stepT, 0d, 0d, 0d),
                new(0d, stepT, 0d, 0d), new(0d, -stepT, 0d, 0d),
                new(0d, 0d, stepA, 0d), new(0d, 0d, -stepA, 0d),
                new(0d, 0d, 0d, stepS), new(0d, 0d, 0d, -stepS)
            ];
            foreach (var step in steps)
            {
                var nextAngle = Math.Clamp(best.AngleDeg + step.Da, o.AngleMinDeg, o.AngleMaxDeg);
                var nextScale = Math.Clamp(best.Scale + step.Ds, Math.Max(0.05, o.ScaleMin), Math.Max(0.05, o.ScaleMax));
                var scored = ScoreAt(dist, model, best.X + step.Dx, best.Y + step.Dy, nextAngle, nextScale, o.TolerancePx, o.IgnorePolarity, gradX, gradY, o.PolarityCosine, o.MinGradient, o.IgnoreGlobalPolarity, o.MaxDeformationPx);
                if (scored.Score > best.Score + 1e-9)
                {
                    best = ToHit(best.X + step.Dx, best.Y + step.Dy, nextAngle, nextScale, scored, model.Count, nativeOnly: true);
                    improved = true;
                }
            }
            if (!improved) { stepT /= 2; stepA /= 2; stepS /= 2; if (stepT < 0.25) break; }
        }
        return best;
    }

    private static double Subpixel(double[,] dist, IReadOnlyList<ModelPoint> model, Hit hit, int axis, Options o, double[,]? gradX, double[,]? gradY)
    {
        double At(double d) => axis == 1
            ? ScoreAt(dist, model, hit.X + d, hit.Y, hit.AngleDeg, hit.Scale, o.TolerancePx, o.IgnorePolarity, gradX, gradY, o.PolarityCosine, o.MinGradient, o.IgnoreGlobalPolarity, o.MaxDeformationPx).Score
            : ScoreAt(dist, model, hit.X, hit.Y + d, hit.AngleDeg, hit.Scale, o.TolerancePx, o.IgnorePolarity, gradX, gradY, o.PolarityCosine, o.MinGradient, o.IgnoreGlobalPolarity, o.MaxDeformationPx).Score;
        var s0 = At(0); var sm = At(-1); var sp = At(1); var denom = sm - 2 * s0 + sp;
        var offset = Math.Abs(denom) < 1e-12 ? 0 : Math.Clamp(0.5 * (sm - sp) / denom, -1, 1);
        return (axis == 1 ? hit.X : hit.Y) + offset;
    }

    private static double MeasureDeformationPx(double[,] dist, IReadOnlyList<ModelPoint> model, double cx, double cy, double angleDeg, double scale, double effectiveTol)
    {
        if (model.Count == 0) return 0d;
        var h = dist.GetLength(0); var w = dist.GetLength(1);
        var rad = angleDeg * Math.PI / 180; var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        var sumSq = 0d; var count = 0;
        foreach (var p in model)
        {
            var xi = (int)Math.Round(cx + (cos * p.X + sin * p.Y) * scale);
            var yi = (int)Math.Round(cy + (-sin * p.X + cos * p.Y) * scale);
            if ((uint)xi >= (uint)w || (uint)yi >= (uint)h) continue;
            var d = dist[yi, xi];
            if (d > effectiveTol) continue;
            sumSq += d * d;
            count++;
        }
        return count == 0 ? 0d : Math.Sqrt(sumSq / count);
    }
}