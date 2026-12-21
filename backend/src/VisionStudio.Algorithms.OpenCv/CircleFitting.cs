namespace VisionStudio.Algorithms;

/// <summary>
/// 纯托管圆拟合核心：归一化坐标、Taubin/Pratt/Kasa 初始拟合、Levenberg-Marquardt
/// 几何精修、确定性 RANSAC、MAD/Huber/Tukey 自适应异常点剔除、权重、不确定度、
/// 圆弧覆盖/最大角间隙、多圆候选以及固定半径专用指标。
/// 全部使用确定性算法与补偿求和，相同输入必得相同输出，便于计量复现。
/// </summary>
public static class CircleFitting
{
    public readonly record struct CirclePoint(double X, double Y, double Weight = 1d);

    public sealed class CircleFitOptions
    {
        public string FitMethod { get; init; } = "taubin";
        public string OutlierMethod { get; init; } = "mad";
        public double OutlierThreshold { get; init; }
        public int MaxIterations { get; init; } = 8;
        public int MaxRefinementIterations { get; init; } = 60;
        public double RefinementTolerance { get; init; } = 1e-10;
        public int MinInlierCount { get; init; } = 3;
        public double SeedInlierThresholdPx { get; init; } = 2d;
        public int SeedAttempts { get; init; }
        public bool KeepBestConsensus { get; init; } = true;
        public bool AllowMultipleRuns { get; init; }
        public int MaxCircles { get; init; } = 1;
        public string CircleSelection { get; init; } = "maxSupport";
    }

    public sealed record CircleCandidate(
        VisionCircle Circle,
        int InlierCount,
        int PointCount,
        int OutlierCount,
        double InlierRatio,
        double RmsError,
        double MaxError,
        double AllPointRmsError,
        double AngleCoverageDeg,
        double MaxAngularGapDeg,
        double PointSpan,
        double ConditionNumber,
        double CenterStdDevX,
        double CenterStdDevY,
        double RadiusStdDev,
        double RadiusConfidence,
        double CenterStability,
        string ArcDirection,
        double ArcStartAngleDeg,
        double ArcEndAngleDeg,
        bool IsFullCircle,
        double CenterShift,
        int[] InlierIndices,
        int[] OutlierIndices);

    public sealed record CircleFitResult(
        VisionCircle Circle,
        bool FitFound,
        bool Converged,
        string FitMethod,
        string OutlierMethod,
        double RmsError,
        double MaxError,
        double AllPointRmsError,
        int InlierCount,
        int PointCount,
        int OutlierCount,
        double InlierRatio,
        double[] Residuals,
        double[] SignedResiduals,
        double[] NormalizedWeights,
        bool[] InlierMask,
        int[] InlierIndices,
        int[] OutlierIndices,
        double AngleCoverageDeg,
        double AllPointAngleCoverageDeg,
        double MaxAngularGapDeg,
        double GapStartAngleDeg,
        double GapEndAngleDeg,
        double ArcStartAngleDeg,
        double ArcEndAngleDeg,
        double ArcCoverageDeg,
        string ArcDirection,
        bool IsFullCircle,
        double PointSpan,
        double ConditionNumber,
        double CenterShift,
        double CenterStdDevX,
        double CenterStdDevY,
        double RadiusStdDev,
        double CenterCovarianceXX,
        double CenterCovarianceXY,
        double CenterCovarianceYY,
        double RadiusConfidence,
        double CenterStability,
        int OutlierIterations,
        int RefinementIterations,
        int SeedAttemptsUsed,
        bool WeightedFit,
        int WeightedPointCount,
        double WeightSum,
        IReadOnlyList<CircleCandidate> Candidates);

    public sealed class FixedRadiusFitOptions
    {
        public int MaxIterations { get; init; } = 100;
        public double TolerancePx { get; init; } = 1e-6;
        public string OutlierMethod { get; init; } = "none";
        public double RansacThresholdPx { get; init; } = 1d;
        public int RansacIterations { get; init; } = 200;
        public double RansacConfidence { get; init; } = 0.99;
        public int MinInlierCount { get; init; } = 3;
        public int RandomSeed { get; init; }
        public VisionPoint2D? CenterPrior { get; init; }
        public double CenterPriorWeight { get; init; }
    }

    public sealed record FixedRadiusFitResult(
        VisionCircle Circle,
        bool Converged,
        int Iterations,
        double MaxCenterStep,
        double RmsError,
        double MaxError,
        double MinSignedError,
        double MaxSignedError,
        double MeanSignedError,
        double RadiusBiasStdError,
        bool RadiusSystematicError,
        double CenterStdDevX,
        double CenterStdDevY,
        double CenterCovarianceXX,
        double CenterCovarianceXY,
        double CenterCovarianceYY,
        double CenterRmsError,
        double CenterMaxDeviation,
        double ConditionNumber,
        double AngleCoverageDeg,
        double MaxAngularGapDeg,
        double GapStartAngleDeg,
        double GapEndAngleDeg,
        double PointSpan,
        double[] SignedResiduals,
        double? FittedFreeRadius,
        double? FixedRadiusDeviation,
        double? RadiusConsistency,
        bool WeightedFit,
        int WeightedPointCount,
        double WeightSum,
        double? FreeRadiusStdDev = null,
        double? FreeRmsError = null,
        double RadiusUncertainty = 0d,
        string RadiusUncertaintySource = "residual-mean-stderr",
        string OutlierMethod = "none",
        int InlierCount = 0,
        int OutlierCount = 0,
        int RansacIterations = 0,
        bool[]? InlierMask = null,
        bool CenterPriorApplied = false,
        double CenterPriorPullPx = 0d,
        double CenterPriorWeight = 0d);

    private readonly record struct Normalization(double CenterX, double CenterY, double Scale);
    private readonly record struct NormCircle(double Cx, double Cy, double R);
    private readonly record struct Consensus(double Cx, double Cy, double R, bool Valid, int AttemptsUsed);

    private sealed class PreparedData
    {
        public required CirclePoint[] Points { get; init; }
        public required double[] BaseWeights { get; init; }
        public required int[] ActiveIndices { get; init; }
        public required double[] U { get; init; }
        public required double[] V { get; init; }
        public required Normalization Normalization { get; init; }
        public required bool WeightedFit { get; init; }
        public required int WeightedPointCount { get; init; }
        public required double WeightSum { get; init; }
    }

    private struct CompensatedSum
    {
        private double _sum;
        private double _compensation;

        public void Add(double value)
        {
            var t = _sum + value;
            if (Math.Abs(_sum) >= Math.Abs(value)) _compensation += (_sum - t) + value;
            else _compensation += (value - t) + _sum;
            _sum = t;
        }

        public readonly double Value => _sum + _compensation;
    }

    private const double MaxStdDev = 1e12;
    private const double MinRadiusNorm = 1e-12;
    private const double MaxRadiusNorm = 1e6;

    // ---------------------------------------------------------------------
    // 自由圆拟合
    // ---------------------------------------------------------------------

    public static CircleFitResult Fit(IReadOnlyList<CirclePoint> points, CircleFitOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (points is null) throw new ArgumentNullException(nameof(points));
        options ??= new CircleFitOptions();
        cancellationToken.ThrowIfCancellationRequested();
        if (points.Count < 3)
            throw new InvalidOperationException("A circle fit requires at least three points.");

        var fitMethod = NormalizeFitMethod(options.FitMethod);
        var outlierMethod = NormalizeOutlierMethod(options.OutlierMethod);
        var selection = NormalizeSelection(options.CircleSelection);
        var maxCircles = Math.Clamp(options.MaxCircles, 1, 20);
        var array = points.ToArray();
        var positiveWeightCount = 0;
        foreach (var point in array)
        {
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidOperationException("Circle fit points must have finite coordinates.");
            if (!double.IsFinite(point.Weight) || point.Weight < 0)
                throw new InvalidOperationException("Circle fit point weights must be finite and >= 0.");
            if (point.Weight > 0) positiveWeightCount++;
        }
        if (positiveWeightCount < 3)
            throw new InvalidOperationException("A circle fit requires at least three points with positive weight.");

        var data = Prepare(array, cancellationToken);
        if (maxCircles <= 1)
        {
            var result = FitSingle(data, options, fitMethod, outlierMethod, cancellationToken);
            var candidate = ToCandidate(result);
            return result with { Candidates = [candidate] };
        }
        return FitMultiple(data, options, fitMethod, outlierMethod, selection, maxCircles, cancellationToken);
    }

    private static PreparedData Prepare(CirclePoint[] points, CancellationToken cancellationToken)
    {
        var n = points.Length;
        var active = new List<int>(n);
        var rawWeights = new double[n];
        var weightSum = 0d;
        var weightedFit = false;
        var weightedCount = 0;
        for (var i = 0; i < n; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var weight = points[i].Weight;
            rawWeights[i] = weight;
            if (weight <= 0) continue;
            active.Add(i);
            weightSum += weight;
            weightedCount++;
            if (Math.Abs(weight - 1d) > 1e-12) weightedFit = true;
        }
        if (active.Count < 3)
            throw new InvalidOperationException("A circle fit requires at least three points with positive weight.");
        var meanWeight = weightSum / active.Count;
        var baseWeights = new double[n];
        for (var i = 0; i < n; i++)
        {
            if (rawWeights[i] <= 0) continue;
            baseWeights[i] = rawWeights[i] / meanWeight;
        }

        var sx = new CompensatedSum();
        var sy = new CompensatedSum();
        var sw = new CompensatedSum();
        foreach (var index in active)
        {
            var weight = baseWeights[index];
            sx.Add(points[index].X * weight);
            sy.Add(points[index].Y * weight);
            sw.Add(weight);
        }
        var sumWeight = sw.Value;
        if (!double.IsFinite(sumWeight) || sumWeight <= 0)
            throw new InvalidOperationException("Circle fit is degenerate (invalid point weights).");
        var centerX = sx.Value / sumWeight;
        var centerY = sy.Value / sumWeight;

        var spread = new CompensatedSum();
        foreach (var index in active)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var dx = points[index].X - centerX;
            var dy = points[index].Y - centerY;
            spread.Add(baseWeights[index] * (dx * dx + dy * dy));
        }
        var variance = spread.Value / sumWeight;
        if (!double.IsFinite(variance) || variance <= 0)
            throw new InvalidOperationException("Circle fit is degenerate (points are coincident).");
        var scale = Math.Sqrt(variance);
        if (!double.IsFinite(scale) || scale <= 0)
            throw new InvalidOperationException("Circle fit is degenerate (points are coincident).");

        var u = new double[n];
        var v = new double[n];
        for (var i = 0; i < n; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            u[i] = (points[i].X - centerX) / scale;
            v[i] = (points[i].Y - centerY) / scale;
        }
        return new PreparedData
        {
            Points = points,
            BaseWeights = baseWeights,
            ActiveIndices = active.ToArray(),
            U = u,
            V = v,
            Normalization = new Normalization(centerX, centerY, scale),
            WeightedFit = weightedFit,
            WeightedPointCount = weightedCount,
            WeightSum = weightSum
        };
    }

    private static CircleFitResult FitSingle(
        PreparedData data, CircleFitOptions options, string fitMethod, string outlierMethod, CancellationToken cancellationToken)
    {
        var initial = ComputeInitial(data, options, fitMethod, outlierMethod, cancellationToken);
        var seedAttemptsUsed = 0;
        if (fitMethod == "ransacgeometric" || outlierMethod == "ransac")
            seedAttemptsUsed = EffectiveSeedAttempts(options, data.ActiveIndices.Length) * (options.AllowMultipleRuns ? 4 : 1);

        var support = new bool[data.Points.Length];
        foreach (var index in data.ActiveIndices) support[index] = true;
        var circle = initial;
        var outlierIterations = 0;
        var refinementIterations = 0;
        var converged = true;

        if (outlierMethod == "none")
        {
            (circle, refinementIterations, converged) = RefineGeometric(
                data, circle, data.BaseWeights, support, options.MaxRefinementIterations, options.RefinementTolerance, cancellationToken);
        }
        else if (outlierMethod == "ransac")
        {
            var threshold = GetSeedThresholdNorm(options, data.Normalization.Scale);
            var ransacMask = BuildResidualMask(data, circle, data.ActiveIndices, threshold, cancellationToken);
            if (CountMask(ransacMask) >= 3)
            {
                support = ransacMask;
                (circle, refinementIterations, converged) = RefineGeometric(
                    data, circle, data.BaseWeights, support, options.MaxRefinementIterations, options.RefinementTolerance, cancellationToken);
                var refinedMask = BuildResidualMask(data, circle, data.ActiveIndices, threshold, cancellationToken);
                if (CountMask(refinedMask) >= 3 && !MasksEqual(ransacMask, refinedMask))
                {
                    support = refinedMask;
                    var refined = RefineGeometric(
                        data, circle, data.BaseWeights, support, options.MaxRefinementIterations, options.RefinementTolerance, cancellationToken);
                    circle = refined.Circle;
                    refinementIterations += refined.Iterations;
                    converged = refined.Converged;
                }
            }
            else
            {
                (circle, refinementIterations, converged) = RefineGeometric(
                    data, circle, data.BaseWeights, support, options.MaxRefinementIterations, options.RefinementTolerance, cancellationToken);
            }
        }
        else if (outlierMethod == "mad")
        {
            (circle, support, outlierIterations, refinementIterations, converged) = RejectMad(
                data, circle, options, cancellationToken);
        }
        else
        {
            (circle, support, outlierIterations, refinementIterations, converged) = RejectIrls(
                data, circle, options, outlierMethod, cancellationToken);
        }

        return BuildResult(data, circle, support, fitMethod, outlierMethod, outlierIterations,
            refinementIterations, seedAttemptsUsed, converged, cancellationToken);
    }

    private static NormCircle ComputeInitial(
        PreparedData data, CircleFitOptions options, string fitMethod, string outlierMethod, CancellationToken cancellationToken)
    {
        var active = data.ActiveIndices;
        NormCircle algebraic;
        if (fitMethod == "ransacgeometric")
        {
            var threshold = GetSeedThresholdNorm(options, data.Normalization.Scale);
            var seed = RansacSeed(data, threshold, options, cancellationToken);
            if (seed.Valid) return new NormCircle(seed.Cx, seed.Cy, seed.R);
            algebraic = Kasa(data, active, cancellationToken);
            if (!algebraic.IsValid()) throw Degenerate();
            return algebraic;
        }

        algebraic = fitMethod switch
        {
            "pratt" => Pratt(data, active, cancellationToken),
            "taubin" => Taubin(data, active, cancellationToken),
            "levenbergmarquardt" => PrattOrTaubin(data, active, cancellationToken),
            _ => Kasa(data, active, cancellationToken)
        };
        if (!algebraic.IsValid())
        {
            algebraic = fitMethod == "taubin"
                ? Pratt(data, active, cancellationToken)
                : Taubin(data, active, cancellationToken);
        }
        if (!algebraic.IsValid()) throw Degenerate();

        // 含离群点时代数初值会被拉偏；先用 3 点共识种子检查支撑数，必要时切换到 RANSAC 种子。
        if (outlierMethod != "none" && active.Length > 3)
        {
            var threshold = GetSeedThresholdNorm(options, data.Normalization.Scale);
            var (count, score) = ConsensusScore(data, algebraic, active, threshold, cancellationToken);
            if (count < active.Length)
            {
                var seed = RansacSeed(data, threshold, options, cancellationToken);
                if (seed.Valid)
                {
                    var seedCircle = new NormCircle(seed.Cx, seed.Cy, seed.R);
                    var (seedCount, seedScore) = ConsensusScore(data, seedCircle, active, threshold, cancellationToken);
                    if (seedCount > count || (seedCount == count && seedScore < score))
                        return seedCircle;
                }
            }
        }
        return algebraic;
    }

    private static (NormCircle Circle, bool[] Support, int OutlierIterations, int RefinementIterations, bool Converged) RejectMad(
        PreparedData data, NormCircle initial, CircleFitOptions options, CancellationToken cancellationToken)
    {
        var n = data.Points.Length;
        var active = data.ActiveIndices;
        var scale = data.Normalization.Scale;
        var maxIterations = Math.Clamp(options.MaxIterations, 1, 1000);
        var circle = initial;
        var previousMask = new bool[n];
        foreach (var index in active) previousMask[index] = true;
        var support = (bool[])previousMask.Clone();
        var refinementIterations = 0;
        var converged = false;
        var iterations = 0;
        var tolerance = options.RefinementTolerance;

        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations = iteration;
            var residuals = ResidualsNorm(data, circle, active, cancellationToken);
            double limit;
            if (options.OutlierThreshold > 0)
            {
                limit = options.OutlierThreshold / scale;
            }
            else
            {
                // 用有符号残差的标准 MAD 估计噪声 σ，阈值 3σ；对绝对残差做 MAD 会把高斯尾部误判为异常点。
                var mad = RobustScale(residuals);
                limit = Math.Max(3 * mad, 1e-9);
            }

            var mask = new bool[n];
            var count = 0;
            for (var i = 0; i < active.Length; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (Math.Abs(residuals[i]) <= limit)
                {
                    mask[active[i]] = true;
                    count++;
                }
            }
            if (count < 3)
            {
                // 至少保留残差最小的三个点，与“精修至少保留三点”的旧契约一致。
                var keep = Enumerable.Range(0, active.Length)
                    .OrderBy(i => Math.Abs(residuals[i]))
                    .ThenBy(i => active[i])
                    .Take(3)
                    .ToArray();
                Array.Clear(mask);
                foreach (var i in keep) mask[active[i]] = true;
            }

            var refined = RefineGeometric(data, circle, data.BaseWeights, mask, options.MaxRefinementIterations, tolerance, cancellationToken);
            circle = refined.Circle;
            refinementIterations += refined.Iterations;
            converged = refined.Converged;
            support = mask;
            if (MasksEqual(previousMask, mask))
                break;
            previousMask = mask;
        }
        return (circle, support, iterations, refinementIterations, converged);
    }

    private static (NormCircle Circle, bool[] Support, int OutlierIterations, int RefinementIterations, bool Converged) RejectIrls(
        PreparedData data, NormCircle initial, CircleFitOptions options, string outlierMethod, CancellationToken cancellationToken)
    {
        var n = data.Points.Length;
        var active = data.ActiveIndices;
        var scale = data.Normalization.Scale;
        var maxIterations = Math.Clamp(options.MaxIterations, 1, 1000);
        var circle = initial;
        var combined = new double[n];
        var iterations = 0;
        var refinementIterations = 0;
        var converged = false;
        var tolerance = options.RefinementTolerance;

        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations = iteration;
            var residuals = ResidualsNorm(data, circle, active, cancellationToken);
            var sigma = RobustScale(residuals);
            var c = options.OutlierThreshold > 0
                ? options.OutlierThreshold / scale
                : (outlierMethod == "tukey" ? 4.685 : 1.345) * Math.Max(sigma, 1e-9);
            if (c <= 0 || !double.IsFinite(c)) c = 1e-9;

            Array.Clear(combined);
            var positive = 0;
            for (var i = 0; i < active.Length; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var residual = Math.Abs(residuals[i]);
                var robustWeight = outlierMethod == "tukey"
                    ? residual >= c ? 0 : Math.Pow(1 - (residual / c) * (residual / c), 2)
                    : residual <= c ? 1 : c / residual;
                if (robustWeight <= 0) continue;
                combined[active[i]] = data.BaseWeights[active[i]] * robustWeight;
                positive++;
            }
            if (positive < 3) break;

            var refined = RefineGeometric(data, circle, combined, null, options.MaxRefinementIterations, tolerance, cancellationToken);
            refinementIterations += refined.Iterations;
            converged = refined.Converged;
            var moved = Math.Sqrt((refined.Circle.Cx - circle.Cx) * (refined.Circle.Cx - circle.Cx)
                + (refined.Circle.Cy - circle.Cy) * (refined.Circle.Cy - circle.Cy))
                + Math.Abs(refined.Circle.R - circle.R);
            circle = refined.Circle;
            if (moved < tolerance) break;
        }

        var finalResiduals = ResidualsNorm(data, circle, active, cancellationToken);
        var finalSigma = RobustScale(finalResiduals);
        var hardLimit = options.OutlierThreshold > 0
            ? options.OutlierThreshold / scale
            : Math.Max((outlierMethod == "tukey" ? 4.685 : 3) * Math.Max(finalSigma, 1e-9), 1e-9);
        var support = new bool[n];
        for (var i = 0; i < active.Length; i++)
            if (Math.Abs(finalResiduals[i]) <= hardLimit) support[active[i]] = true;
        if (CountMask(support) < 3)
        {
            Array.Clear(support);
            var keep = Enumerable.Range(0, active.Length)
                .OrderBy(i => Math.Abs(finalResiduals[i]))
                .ThenBy(i => active[i])
                .Take(3)
                .ToArray();
            foreach (var i in keep) support[active[i]] = true;
        }

        var finalRefined = RefineGeometric(data, circle, data.BaseWeights, support, options.MaxRefinementIterations, tolerance, cancellationToken);
        circle = finalRefined.Circle;
        refinementIterations += finalRefined.Iterations;
        converged = finalRefined.Converged;

        // 根据精修后的圆再分类一次支持集，避免边界点归属与最终圆不一致。
        var checkResiduals = ResidualsNorm(data, circle, active, cancellationToken);
        var nextSupport = new bool[n];
        for (var i = 0; i < active.Length; i++)
            if (Math.Abs(checkResiduals[i]) <= hardLimit) nextSupport[active[i]] = true;
        if (CountMask(nextSupport) >= 3 && !MasksEqual(support, nextSupport))
        {
            support = nextSupport;
            var again = RefineGeometric(data, circle, data.BaseWeights, support, options.MaxRefinementIterations, tolerance, cancellationToken);
            circle = again.Circle;
            refinementIterations += again.Iterations;
            converged = again.Converged;
        }
        return (circle, support, iterations, refinementIterations, converged);
    }

    private static (NormCircle Circle, int Iterations, bool Converged) RefineGeometric(
        PreparedData data,
        NormCircle start,
        double[] weights,
        bool[]? mask,
        int maxIterations,
        double tolerance,
        CancellationToken cancellationToken)
    {
        var cx = start.Cx;
        var cy = start.Cy;
        var radius = start.R;
        if (!double.IsFinite(cx) || !double.IsFinite(cy) || !double.IsFinite(radius) || radius <= MinRadiusNorm)
            return (start, 0, false);

        var n = data.Points.Length;
        var u = data.U;
        var v = data.V;
        var iterations = 0;
        var converged = false;
        var lambda = 1e-6;
        var currentCost = Cost(data, cx, cy, radius, weights, mask, cancellationToken);
        var best = new NormCircle(cx, cy, radius);
        var bestCost = currentCost;
        var maxIter = Math.Clamp(maxIterations, 1, 500);

        for (var iteration = 1; iteration <= maxIter; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations = iteration;
            var jtj = new double[3, 3];
            var g = new double[3];
            var validPoints = 0;
            for (var i = 0; i < n; i++)
            {
                if (mask is not null && !mask[i]) continue;
                var weight = weights[i];
                if (weight <= 0) continue;
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var dx = u[i] - cx;
                var dy = v[i] - cy;
                var distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance < 1e-14) continue;
                var residual = distance - radius;
                var j0 = -dx / distance;
                var j1 = -dy / distance;
                var j2 = -1d;
                jtj[0, 0] += weight * j0 * j0;
                jtj[0, 1] += weight * j0 * j1;
                jtj[0, 2] += weight * j0 * j2;
                jtj[1, 1] += weight * j1 * j1;
                jtj[1, 2] += weight * j1 * j2;
                jtj[2, 2] += weight * j2 * j2;
                g[0] += weight * j0 * residual;
                g[1] += weight * j1 * residual;
                g[2] += weight * j2 * residual;
                validPoints++;
            }
            if (validPoints < 3) break;
            jtj[1, 0] = jtj[0, 1];
            jtj[2, 0] = jtj[0, 2];
            jtj[2, 1] = jtj[1, 2];

            var accepted = false;
            for (var attempt = 0; attempt < 12; attempt++)
            {
                var a = new double[3, 3];
                for (var r = 0; r < 3; r++)
                for (var c = 0; c < 3; c++)
                    a[r, c] = jtj[r, c] + (r == c ? lambda * (1 + jtj[r, r]) : 0);
                var step = Solve3(a, [-g[0], -g[1], -g[2]]);
                if (step is null)
                {
                    lambda *= 10;
                    if (lambda > 1e14) break;
                    continue;
                }
                var nextCx = cx + step[0];
                var nextCy = cy + step[1];
                var nextRadius = radius + step[2];
                if (!double.IsFinite(nextCx) || !double.IsFinite(nextCy) || !double.IsFinite(nextRadius)
                    || nextRadius <= MinRadiusNorm)
                {
                    lambda *= 10;
                    if (lambda > 1e14) break;
                    continue;
                }
                var nextCost = Cost(data, nextCx, nextCy, nextRadius, weights, mask, cancellationToken);
                if (nextCost <= currentCost + 1e-18 * Math.Max(1, currentCost))
                {
                    var stepNorm = Math.Abs(step[0]) + Math.Abs(step[1]) + Math.Abs(step[2]);
                    cx = nextCx;
                    cy = nextCy;
                    radius = nextRadius;
                    currentCost = nextCost;
                    lambda = Math.Max(1e-12, lambda * 0.25);
                    if (currentCost < bestCost)
                    {
                        bestCost = currentCost;
                        best = new NormCircle(cx, cy, radius);
                    }
                    accepted = true;
                    if (stepNorm <= tolerance * (1 + Math.Abs(cx) + Math.Abs(cy) + Math.Abs(radius)))
                    {
                        converged = true;
                        return (best, iterations, converged);
                    }
                    break;
                }
                lambda *= 4;
                if (lambda > 1e14) break;
            }
            if (!accepted) break;
        }
        return (best, iterations, converged);
    }

    private static double Cost(PreparedData data, double cx, double cy, double radius, double[] weights, bool[]? mask, CancellationToken cancellationToken)
    {
        var sum = new CompensatedSum();
        for (var i = 0; i < data.Points.Length; i++)
        {
            if (mask is not null && !mask[i]) continue;
            var weight = weights[i];
            if (weight <= 0) continue;
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var dx = data.U[i] - cx;
            var dy = data.V[i] - cy;
            var residual = Math.Sqrt(dx * dx + dy * dy) - radius;
            sum.Add(weight * residual * residual);
        }
        return sum.Value;
    }

    // ---------------------------------------------------------------------
    // 代数初值：Kasa / Pratt / Taubin
    // ---------------------------------------------------------------------

    private static NormCircle Kasa(PreparedData data, int[] active, CancellationToken cancellationToken)
    {
        var sxx = new CompensatedSum();
        var syy = new CompensatedSum();
        var sxy = new CompensatedSum();
        var sx = new CompensatedSum();
        var sy = new CompensatedSum();
        var sz = new CompensatedSum();
        var sxz = new CompensatedSum();
        var syz = new CompensatedSum();
        var sw = new CompensatedSum();
        foreach (var index in active)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var weight = data.BaseWeights[index];
            var x = data.U[index];
            var y = data.V[index];
            var z = x * x + y * y;
            sxx.Add(weight * x * x);
            syy.Add(weight * y * y);
            sxy.Add(weight * x * y);
            sx.Add(weight * x);
            sy.Add(weight * y);
            sz.Add(weight * z);
            sxz.Add(weight * x * z);
            syz.Add(weight * y * z);
            sw.Add(weight);
        }
        var n = sw.Value;
        if (n <= 0) return default;
        var a = new[,] { { sxx.Value, sxy.Value, sx.Value }, { sxy.Value, syy.Value, sy.Value }, { sx.Value, sy.Value, n } };
        var b = new[] { -sxz.Value, -syz.Value, -sz.Value };
        var solution = Solve3(a, b);
        if (solution is null) return default;
        var cx = -solution[0] / 2;
        var cy = -solution[1] / 2;
        var radiusSquared = (solution[0] * solution[0] + solution[1] * solution[1]) / 4 - solution[2];
        if (!double.IsFinite(radiusSquared) || radiusSquared <= 0) return default;
        return new NormCircle(cx, cy, Math.Sqrt(radiusSquared));
    }

    private static NormCircle Pratt(PreparedData data, int[] active, CancellationToken cancellationToken)
    {
        var moments = WeightedMoments(data, active, cancellationToken);
        if (moments is null) return default;
        var (mz, mxx, myy, mxy, mxz, myz, mzz) = moments.Value;
        if (mz <= 0) return default;
        var s = 2 * Math.Sqrt(mz);
        if (!double.IsFinite(s) || s <= 0) return default;
        var matrix = new[,]
        {
            { mzz / (s * s), mxz / s, myz / s },
            { mxz / s, mxx, mxy },
            { myz / s, mxy, myy }
        };
        if (!TrySmallestEigenvector3(matrix, out var w)) return default;
        var a = w[0] / s;
        var b = w[1];
        var c = w[2];
        return FromAlgebraic(a, b, c, mz);
    }

    private static NormCircle Taubin(PreparedData data, int[] active, CancellationToken cancellationToken)
    {
        var moments = WeightedMoments(data, active, cancellationToken);
        if (moments is null) return default;
        var (mz, mxx, myy, mxy, mxz, myz, mzz) = moments.Value;
        if (mz <= 0) return default;
        var matrix = new[,]
        {
            { mzz, mxz, myz },
            { mxz, mxx, mxy },
            { myz, mxy, myy }
        };
        if (!TrySmallestEigenvector3(matrix, out var v)) return default;
        return FromAlgebraic(v[0], v[1], v[2], mz);
    }

    private static NormCircle PrattOrTaubin(PreparedData data, int[] active, CancellationToken cancellationToken)
    {
        var pratt = Pratt(data, active, cancellationToken);
        if (pratt.IsValid()) return pratt;
        return Taubin(data, active, cancellationToken);
    }

    private static NormCircle FromAlgebraic(double a, double b, double c, double mz)
    {
        if (Math.Abs(a) < 1e-15) return default;
        var cx = -b / (2 * a);
        var cy = -c / (2 * a);
        var radiusSquared = (b * b + c * c) / (4 * a * a) + mz;
        if (!double.IsFinite(cx) || !double.IsFinite(cy) || !double.IsFinite(radiusSquared) || radiusSquared <= 0) return default;
        var radius = Math.Sqrt(radiusSquared);
        if (!double.IsFinite(radius) || radius <= 0 || radius > MaxRadiusNorm) return default;
        return new NormCircle(cx, cy, radius);
    }

    private static (double Mz, double Mxx, double Myy, double Mxy, double Mxz, double Myz, double Mzz)? WeightedMoments(
        PreparedData data, int[] active, CancellationToken cancellationToken)
    {
        var sw = new CompensatedSum();
        var sz = new CompensatedSum();
        foreach (var index in active)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var weight = data.BaseWeights[index];
            var x = data.U[index];
            var y = data.V[index];
            sw.Add(weight);
            sz.Add(weight * (x * x + y * y));
        }
        var sumWeight = sw.Value;
        if (sumWeight <= 0) return null;
        var mz = sz.Value / sumWeight;
        var mxx = new CompensatedSum();
        var myy = new CompensatedSum();
        var mxy = new CompensatedSum();
        var mxz = new CompensatedSum();
        var myz = new CompensatedSum();
        var mzz = new CompensatedSum();
        foreach (var index in active)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var weight = data.BaseWeights[index];
            var x = data.U[index];
            var y = data.V[index];
            var z = x * x + y * y - mz;
            mxx.Add(weight * x * x);
            myy.Add(weight * y * y);
            mxy.Add(weight * x * y);
            mxz.Add(weight * x * z);
            myz.Add(weight * y * z);
            mzz.Add(weight * z * z);
        }
        return (mz, mxx.Value / sumWeight, myy.Value / sumWeight, mxy.Value / sumWeight,
            mxz.Value / sumWeight, myz.Value / sumWeight, mzz.Value / sumWeight);
    }

    // ---------------------------------------------------------------------
    // 确定性 RANSAC 3 点共识种子
    // ---------------------------------------------------------------------

    private static Consensus RansacSeed(PreparedData data, double thresholdNorm, CircleFitOptions options, CancellationToken cancellationToken)
    {
        var active = data.ActiveIndices;
        if (active.Length < 3) return default;
        var ordered = active
            .OrderBy(index => data.U[index])
            .ThenBy(index => data.V[index])
            .ThenBy(index => index)
            .ToArray();
        var attempts = EffectiveSeedAttempts(options, active.Length);
        var passes = options.AllowMultipleRuns ? 4 : 1;
        var globalBest = new Consensus(0, 0, 0, false, 0);
        var globalCount = -1;
        var globalScore = double.MaxValue;
        var globalAttempts = 0;

        for (var pass = 0; pass < passes; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var passBest = new Consensus(0, 0, 0, false, 0);
            var passCount = -1;
            var passScore = double.MaxValue;
            uint state = unchecked(0x9E3779B9u + (uint)pass * 0x85EBCA6Bu);
            int Next(int bound)
            {
                state = unchecked(state * 1664525u + 1013904223u);
                return (int)(state % (uint)bound);
            }
            if (ordered.Length == 3)
            {
                if (CircleThrough3(data.U, data.V, ordered[0], ordered[1], ordered[2], out var circle))
                {
                    var (count, score) = ConsensusScore(data, circle, ordered, thresholdNorm, cancellationToken);
                    if (count > passCount || (count == passCount && score < passScore))
                    {
                        passBest = new Consensus(circle.Cx, circle.Cy, circle.R, true, attempts);
                        passCount = count;
                        passScore = score;
                    }
                }
            }
            else
            {
                for (var attempt = 0; attempt < attempts; attempt++)
                {
                    if ((attempt & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var i = Next(ordered.Length);
                    var j = Next(ordered.Length);
                    var k = Next(ordered.Length);
                    if (i == j || j == k || i == k) continue;
                    if (!CircleThrough3(data.U, data.V, ordered[i], ordered[j], ordered[k], out var circle)) continue;
                    var (count, score) = ConsensusScore(data, circle, ordered, thresholdNorm, cancellationToken);
                    if (count > passCount || (count == passCount && score < passScore))
                    {
                        passBest = new Consensus(circle.Cx, circle.Cy, circle.R, true, attempts);
                        passCount = count;
                        passScore = score;
                        if (count == ordered.Length) break;
                    }
                }
            }
            globalAttempts += attempts;
            if (passBest.Valid)
            {
                if (!globalBest.Valid || passCount > globalCount || (passCount == globalCount && passScore < globalScore))
                {
                    globalBest = passBest with { AttemptsUsed = globalAttempts };
                    globalCount = passCount;
                    globalScore = passScore;
                }
                else if (!options.KeepBestConsensus)
                {
                    globalBest = passBest with { AttemptsUsed = globalAttempts };
                    globalCount = passCount;
                    globalScore = passScore;
                }
            }
        }
        return globalBest with { AttemptsUsed = globalAttempts };
    }

    private static int EffectiveSeedAttempts(CircleFitOptions options, int pointCount)
        => options.SeedAttempts > 0
            ? Math.Clamp(options.SeedAttempts, 1, 10000)
            : pointCount > 200 ? 80 : 400;

    private static double GetSeedThresholdNorm(CircleFitOptions options, double scale)
    {
        var threshold = options.OutlierThreshold > 0
            ? options.OutlierThreshold
            : options.SeedInlierThresholdPx > 0 ? options.SeedInlierThresholdPx : 2d;
        return threshold / scale;
    }

    private static (int Count, double Score) ConsensusScore(
        PreparedData data, NormCircle circle, int[] indices, double thresholdNorm, CancellationToken cancellationToken)
    {
        var count = 0;
        var score = new CompensatedSum();
        for (var i = 0; i < indices.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var index = indices[i];
            var dx = data.U[index] - circle.Cx;
            var dy = data.V[index] - circle.Cy;
            var residual = Math.Abs(Math.Sqrt(dx * dx + dy * dy) - circle.R);
            if (residual <= thresholdNorm) count++;
            var capped = Math.Min(residual, thresholdNorm);
            score.Add(data.BaseWeights[index] * capped * capped);
        }
        return (count, score.Value);
    }

    private static bool CircleThrough3(double[] u, double[] v, int i, int j, int k, out NormCircle circle)
    {
        circle = default;
        var ax = u[i]; var ay = v[i];
        var bx = u[j]; var by = v[j];
        var cx = u[k]; var cy = v[k];
        var d = 2 * (ax * (by - cy) + bx * (cy - ay) + cx * (ay - by));
        if (!double.IsFinite(d) || Math.Abs(d) < 1e-12) return false;
        var a2 = ax * ax + ay * ay;
        var b2 = bx * bx + by * by;
        var c2 = cx * cx + cy * cy;
        var ux = (a2 * (by - cy) + b2 * (cy - ay) + c2 * (ay - by)) / d;
        var uy = (a2 * (cx - bx) + b2 * (ax - cx) + c2 * (bx - ax)) / d;
        var radius = Math.Sqrt((ax - ux) * (ax - ux) + (ay - uy) * (ay - uy));
        if (!double.IsFinite(ux) || !double.IsFinite(uy) || !double.IsFinite(radius)
            || radius <= MinRadiusNorm || radius > MaxRadiusNorm) return false;
        circle = new NormCircle(ux, uy, radius);
        return true;
    }

    // ---------------------------------------------------------------------
    // 结果指标、角度覆盖、不确定度
    // ---------------------------------------------------------------------

    private static CircleFitResult BuildResult(
        PreparedData data,
        NormCircle normCircle,
        bool[] support,
        string fitMethod,
        string outlierMethod,
        int outlierIterations,
        int refinementIterations,
        int seedAttemptsUsed,
        bool converged,
        CancellationToken cancellationToken)
    {
        var normalization = data.Normalization;
        var circle = ToOriginal(normCircle, normalization);
        var n = data.Points.Length;
        var residuals = new double[n];
        var signed = new double[n];
        var inlierIndices = new List<int>();
        var outlierIndices = new List<int>();
        var inlierCount = 0;
        var inlierSquares = new CompensatedSum();
        var allSquares = new CompensatedSum();
        var maxError = 0d;
        for (var i = 0; i < n; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var dx = data.Points[i].X - circle.X;
            var dy = data.Points[i].Y - circle.Y;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var value = distance - circle.Radius;
            signed[i] = value;
            residuals[i] = Math.Abs(value);
            allSquares.Add(residuals[i] * residuals[i]);
            if (support[i])
            {
                inlierCount++;
                inlierIndices.Add(i);
                inlierSquares.Add(residuals[i] * residuals[i]);
                if (residuals[i] > maxError) maxError = residuals[i];
            }
            else outlierIndices.Add(i);
        }
        var rms = inlierCount > 0 ? Math.Sqrt(inlierSquares.Value / inlierCount) : 0;
        var allPointRms = n > 0 ? Math.Sqrt(allSquares.Value / n) : 0;
        var inlierRatio = n > 0 ? (double)inlierCount / n : 0;

        var inlierAngles = new List<double>(inlierCount);
        for (var i = 0; i < n; i++)
        {
            if (!support[i]) continue;
            var angle = NormalizeAngleDeg(Math.Atan2(data.Points[i].Y - circle.Y, data.Points[i].X - circle.X) * 180 / Math.PI);
            inlierAngles.Add(angle);
        }
        var activeAngles = new List<double>(data.ActiveIndices.Length);
        foreach (var index in data.ActiveIndices)
        {
            var angle = NormalizeAngleDeg(Math.Atan2(data.Points[index].Y - circle.Y, data.Points[index].X - circle.X) * 180 / Math.PI);
            activeAngles.Add(angle);
        }
        var (coverage, maxGap, gapStart, gapEnd, fullCircle) = AngularMetrics(inlierAngles);
        var (allCoverage, _, _, _, _) = AngularMetrics(activeAngles);
        var arcDirection = ResolveArcDirection(data, support, circle, inlierCount);
        var pointSpan = ComputePointSpan(data, support);

        var (conditionNumber, covariance) = ComputeCovarianceAndCondition(data, normCircle, support, residuals, cancellationToken);
        var centerStdDevX = Math.Sqrt(Math.Max(0, covariance[0, 0]));
        var centerStdDevY = Math.Sqrt(Math.Max(0, covariance[1, 1]));
        var radiusStdDev = Math.Sqrt(Math.Max(0, covariance[2, 2]));
        var radiusConfidence = Math.Clamp(Math.Exp(-radiusStdDev / Math.Max(circle.Radius, 1e-12)), 0, 1);
        var centerStability = Math.Clamp(1 / (1 + Math.Max(centerStdDevX, centerStdDevY) / Math.Max(circle.Radius, 1e-12)), 0, 1);
        var centerShift = ComputeCenterShift(data, normCircle, normalization, cancellationToken);

        return new CircleFitResult(
            circle,
            FitFound: true,
            Converged: converged,
            FitMethod: fitMethod,
            OutlierMethod: outlierMethod,
            RmsError: rms,
            MaxError: maxError,
            AllPointRmsError: allPointRms,
            InlierCount: inlierCount,
            PointCount: n,
            OutlierCount: n - inlierCount,
            InlierRatio: inlierRatio,
            Residuals: residuals,
            SignedResiduals: signed,
            NormalizedWeights: data.BaseWeights,
            InlierMask: support,
            InlierIndices: inlierIndices.ToArray(),
            OutlierIndices: outlierIndices.ToArray(),
            AngleCoverageDeg: coverage,
            AllPointAngleCoverageDeg: allCoverage,
            MaxAngularGapDeg: maxGap,
            GapStartAngleDeg: gapStart,
            GapEndAngleDeg: gapEnd,
            ArcStartAngleDeg: gapEnd,
            ArcEndAngleDeg: gapStart,
            ArcCoverageDeg: coverage,
            ArcDirection: arcDirection,
            IsFullCircle: fullCircle,
            PointSpan: pointSpan,
            ConditionNumber: conditionNumber,
            CenterShift: centerShift,
            CenterStdDevX: centerStdDevX,
            CenterStdDevY: centerStdDevY,
            RadiusStdDev: radiusStdDev,
            CenterCovarianceXX: covariance[0, 0],
            CenterCovarianceXY: covariance[0, 1],
            CenterCovarianceYY: covariance[1, 1],
            RadiusConfidence: radiusConfidence,
            CenterStability: centerStability,
            OutlierIterations: outlierIterations,
            RefinementIterations: refinementIterations,
            SeedAttemptsUsed: seedAttemptsUsed,
            WeightedFit: data.WeightedFit,
            WeightedPointCount: data.WeightedPointCount,
            WeightSum: data.WeightSum,
            Candidates: []);
    }

    private static (double ConditionNumber, double[,] Covariance) ComputeCovarianceAndCondition(
        PreparedData data, NormCircle circle, bool[] support, double[] residuals, CancellationToken cancellationToken)
    {
        var n = data.Points.Length;
        var supportCount = 0;
        var weightSum = 0d;
        for (var i = 0; i < n; i++)
        {
            if (!support[i]) continue;
            supportCount++;
            weightSum += data.BaseWeights[i];
        }
        var covariance = new double[3, 3];
        if (supportCount == 0 || weightSum <= 0)
        {
            covariance[0, 0] = MaxStdDev * MaxStdDev;
            covariance[1, 1] = MaxStdDev * MaxStdDev;
            covariance[2, 2] = MaxStdDev * MaxStdDev;
            return (double.MaxValue, covariance);
        }
        var meanWeight = weightSum / supportCount;
        var jtj = new double[3, 3];
        var sigmaSum = new CompensatedSum();
        for (var i = 0; i < n; i++)
        {
            if (!support[i]) continue;
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var weight = data.BaseWeights[i] / meanWeight;
            var dx = data.U[i] - circle.Cx;
            var dy = data.V[i] - circle.Cy;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var j0 = distance < 1e-14 ? 0 : -dx / distance;
            var j1 = distance < 1e-14 ? 0 : -dy / distance;
            var j2 = -1d;
            jtj[0, 0] += weight * j0 * j0;
            jtj[0, 1] += weight * j0 * j1;
            jtj[0, 2] += weight * j0 * j2;
            jtj[1, 1] += weight * j1 * j1;
            jtj[1, 2] += weight * j1 * j2;
            jtj[2, 2] += weight * j2 * j2;
            sigmaSum.Add(weight * residuals[i] * residuals[i]);
        }
        jtj[1, 0] = jtj[0, 1];
        jtj[2, 0] = jtj[0, 2];
        jtj[2, 1] = jtj[1, 2];
        var sigmaSquared = sigmaSum.Value / Math.Max(1, supportCount - 3);
        var inverse = InvertSymmetric3(jtj);
        if (inverse is null)
        {
            covariance[0, 0] = MaxStdDev * MaxStdDev;
            covariance[1, 1] = MaxStdDev * MaxStdDev;
            covariance[2, 2] = MaxStdDev * MaxStdDev;
            return (double.MaxValue, covariance);
        }
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
        {
            var value = sigmaSquared * inverse[r, c];
            covariance[r, c] = double.IsFinite(value) ? Math.Clamp(value, -MaxStdDev * MaxStdDev, MaxStdDev * MaxStdDev) : 0;
        }
        if (!double.IsFinite(sigmaSquared) || sigmaSquared < 0) sigmaSquared = 0;
        var condition = ConditionNumber(jtj);
        return (condition, covariance);
    }

    private static double ComputeCenterShift(
        PreparedData data, NormCircle finalCircle, Normalization normalization, CancellationToken cancellationToken)
    {
        var allMask = new bool[data.Points.Length];
        var uniformWeights = new double[data.Points.Length];
        foreach (var index in data.ActiveIndices)
        {
            allMask[index] = true;
            uniformWeights[index] = 1;
        }
        var allPoint = RefineGeometric(data, finalCircle, uniformWeights, allMask, 40, 1e-10, cancellationToken);
        var dx = (finalCircle.Cx - allPoint.Circle.Cx) * normalization.Scale;
        var dy = (finalCircle.Cy - allPoint.Circle.Cy) * normalization.Scale;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double ComputePointSpan(PreparedData data, bool[] support)
    {
        var minX = double.MaxValue; var minY = double.MaxValue;
        var maxX = double.MinValue; var maxY = double.MinValue;
        var any = false;
        for (var i = 0; i < data.Points.Length; i++)
        {
            if (!support[i]) continue;
            any = true;
            var x = data.Points[i].X;
            var y = data.Points[i].Y;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        return any ? Math.Sqrt((maxX - minX) * (maxX - minX) + (maxY - minY) * (maxY - minY)) : 0;
    }

    private static string ResolveArcDirection(PreparedData data, bool[] support, VisionCircle circle, int inlierCount)
    {
        if (inlierCount < 2) return "unordered";
        double total = 0;
        var hasPrevious = false;
        var previous = 0d;
        for (var i = 0; i < data.Points.Length; i++)
        {
            if (!support[i]) continue;
            var angle = Math.Atan2(data.Points[i].Y - circle.Y, data.Points[i].X - circle.X) * 180 / Math.PI;
            if (hasPrevious)
            {
                var delta = angle - previous;
                while (delta > 180) delta -= 360;
                while (delta <= -180) delta += 360;
                total += delta;
            }
            previous = angle;
            hasPrevious = true;
        }
        if (Math.Abs(total) < 1e-6) return "unordered";
        return total > 0 ? "ccw" : "cw";
    }

    private static (double Coverage, double MaxGap, double GapStart, double GapEnd, bool IsFullCircle) AngularMetrics(IReadOnlyList<double> angles)
    {
        if (angles.Count == 0) return (0, 360, 0, 0, false);
        var sorted = angles.OrderBy(value => value).ToArray();
        if (sorted.Length == 1) return (0, 360, sorted[0], sorted[0], false);
        var gaps = new double[sorted.Length];
        var largestGap = sorted[0] + 360 - sorted[^1];
        gaps[0] = largestGap;
        var gapStart = sorted[^1];
        var gapEnd = sorted[0];
        for (var i = 1; i < sorted.Length; i++)
        {
            var gap = sorted[i] - sorted[i - 1];
            gaps[i] = gap;
            if (gap > largestGap)
            {
                largestGap = gap;
                gapStart = sorted[i - 1];
                gapEnd = sorted[i];
            }
        }
        // 整圆采样时相邻角间距就是采样步距；用中位间距区分“均匀整圆”和“存在真实空缺的圆弧”。
        var medianGap = Median(gaps);
        var fullCircle = sorted.Length >= 3 && largestGap <= Math.Max(1e-6, 2.5 * medianGap) && largestGap <= 120;
        var coverage = fullCircle ? 360 : Math.Max(0, 360 - largestGap);
        return (coverage, largestGap, gapStart, gapEnd, fullCircle);
    }

    private static double NormalizeAngleDeg(double angle)
    {
        var normalized = angle % 360;
        return normalized < 0 ? normalized + 360 : normalized;
    }

    private static double[] ResidualsNorm(PreparedData data, NormCircle circle, int[] active, CancellationToken cancellationToken)
    {
        var residuals = new double[active.Length];
        for (var i = 0; i < active.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var index = active[i];
            var dx = data.U[index] - circle.Cx;
            var dy = data.V[index] - circle.Cy;
            residuals[i] = Math.Sqrt(dx * dx + dy * dy) - circle.R;
        }
        return residuals;
    }

    private static bool[] BuildResidualMask(
        PreparedData data, NormCircle circle, int[] active, double threshold, CancellationToken cancellationToken)
    {
        var mask = new bool[data.Points.Length];
        for (var i = 0; i < active.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var index = active[i];
            var dx = data.U[index] - circle.Cx;
            var dy = data.V[index] - circle.Cy;
            var residual = Math.Abs(Math.Sqrt(dx * dx + dy * dy) - circle.R);
            if (residual <= threshold) mask[index] = true;
        }
        return mask;
    }

    private static int CountMask(bool[] mask)
    {
        var count = 0;
        foreach (var value in mask) if (value) count++;
        return count;
    }

    private static bool MasksEqual(bool[] left, bool[] right)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
            if (left[i] != right[i]) return false;
        return true;
    }

    private static double RobustScale(double[] residuals)
    {
        if (residuals.Length == 0) return 0;
        var median = Median(residuals);
        var deviations = new double[residuals.Length];
        for (var i = 0; i < residuals.Length; i++) deviations[i] = Math.Abs(residuals[i] - median);
        return 1.4826 * Median(deviations);
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        return copy.Length % 2 == 1
            ? copy[copy.Length / 2]
            : copy[copy.Length / 2 - 1] + (copy[copy.Length / 2] - copy[copy.Length / 2 - 1]) / 2;
    }

    // ---------------------------------------------------------------------
    // 多圆候选
    // ---------------------------------------------------------------------

    private static CircleFitResult FitMultiple(
        PreparedData data,
        CircleFitOptions options,
        string fitMethod,
        string outlierMethod,
        string selection,
        int maxCircles,
        CancellationToken cancellationToken)
    {
        var n = data.Points.Length;
        var remaining = new bool[n];
        foreach (var index in data.ActiveIndices) remaining[index] = true;
        var remainingCount = data.ActiveIndices.Length;
        var minSupport = Math.Max(3, options.MinInlierCount);
        var found = new List<(CircleCandidate Candidate, CircleFitResult Result)>();

        var subOptions = new CircleFitOptions
        {
            FitMethod = "ransacGeometric",
            OutlierMethod = outlierMethod == "none" ? "mad" : outlierMethod,
            OutlierThreshold = options.OutlierThreshold,
            MaxIterations = options.MaxIterations,
            MaxRefinementIterations = options.MaxRefinementIterations,
            RefinementTolerance = options.RefinementTolerance,
            MinInlierCount = minSupport,
            SeedInlierThresholdPx = options.SeedInlierThresholdPx,
            SeedAttempts = options.SeedAttempts,
            KeepBestConsensus = options.KeepBestConsensus,
            AllowMultipleRuns = options.AllowMultipleRuns,
            MaxCircles = 1,
            CircleSelection = "maxSupport"
        };

        while (found.Count < maxCircles && remainingCount >= 3)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var subPoints = new List<CirclePoint>(remainingCount);
            var subIndices = new List<int>(remainingCount);
            for (var i = 0; i < n; i++)
            {
                if (!remaining[i]) continue;
                subPoints.Add(data.Points[i]);
                subIndices.Add(i);
            }
            CircleFitResult sub;
            try
            {
                sub = FitSingle(Prepare(subPoints.ToArray(), cancellationToken), subOptions, "ransacgeometric", subOptions.OutlierMethod, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                break;
            }
            var support = new bool[n];
            foreach (var subIndex in sub.InlierIndices)
            {
                if (subIndex >= 0 && subIndex < subIndices.Count) support[subIndices[subIndex]] = true;
            }
            var supportCount = CountMask(support);
            if (supportCount < minSupport) break;

            var candidateResult = BuildResult(data, ToNormalized(sub.Circle, data.Normalization), support,
                fitMethod, outlierMethod, sub.OutlierIterations, sub.RefinementIterations, sub.SeedAttemptsUsed, sub.Converged, cancellationToken);
            found.Add((ToCandidate(candidateResult), candidateResult));
            for (var i = 0; i < n; i++)
                if (support[i])
                {
                    remaining[i] = false;
                    remainingCount--;
                }
        }

        if (found.Count == 0)
        {
            var fallback = FitSingle(data, options, fitMethod, outlierMethod, cancellationToken);
            var candidate = ToCandidate(fallback);
            return fallback with { Candidates = [candidate] };
        }

        var ordered = OrderCandidates(found.Select(item => item.Candidate), selection).ToList();
        var selectedCandidate = ordered[0];
        var selectedResult = found.First(item => ReferenceEquals(item.Candidate, selectedCandidate)).Result;
        return selectedResult with { Candidates = ordered };
    }

    private static NormCircle ToNormalized(VisionCircle circle, Normalization normalization)
        => new(
            (circle.X - normalization.CenterX) / normalization.Scale,
            (circle.Y - normalization.CenterY) / normalization.Scale,
            circle.Radius / normalization.Scale);

    private static IEnumerable<CircleCandidate> OrderCandidates(IEnumerable<CircleCandidate> candidates, string selection)
    {
        var list = candidates.ToList();
        IOrderedEnumerable<CircleCandidate> ordered = selection switch
        {
            "largestradius" => list.OrderByDescending(c => c.Circle.Radius),
            "smallestradius" => list.OrderBy(c => c.Circle.Radius),
            "leftmost" => list.OrderBy(c => c.Circle.X),
            "rightmost" => list.OrderByDescending(c => c.Circle.X),
            "topmost" => list.OrderBy(c => c.Circle.Y),
            "bottommost" => list.OrderByDescending(c => c.Circle.Y),
            "bestrms" => list.OrderBy(c => c.RmsError),
            _ => list.OrderByDescending(c => c.InlierCount)
        };
        return ordered
            .ThenByDescending(c => c.InlierCount)
            .ThenBy(c => c.RmsError)
            .ThenBy(c => c.Circle.X)
            .ThenBy(c => c.Circle.Y)
            .ThenBy(c => c.Circle.Radius);
    }

    private static CircleCandidate ToCandidate(CircleFitResult result)
        => new(
            result.Circle,
            result.InlierCount,
            result.PointCount,
            result.OutlierCount,
            result.InlierRatio,
            result.RmsError,
            result.MaxError,
            result.AllPointRmsError,
            result.AngleCoverageDeg,
            result.MaxAngularGapDeg,
            result.PointSpan,
            result.ConditionNumber,
            result.CenterStdDevX,
            result.CenterStdDevY,
            result.RadiusStdDev,
            result.RadiusConfidence,
            result.CenterStability,
            result.ArcDirection,
            result.ArcStartAngleDeg,
            result.ArcEndAngleDeg,
            result.IsFullCircle,
            result.CenterShift,
            result.InlierIndices,
            result.OutlierIndices);

    // ---------------------------------------------------------------------
    // 固定半径圆拟合
    // ---------------------------------------------------------------------

    public static FixedRadiusFitResult FitFixedRadius(
        IReadOnlyList<CirclePoint> points,
        double radius,
        FixedRadiusFitOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (points is null) throw new ArgumentNullException(nameof(points));
        options ??= new FixedRadiusFitOptions();
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(radius) || radius <= 0)
            throw new InvalidOperationException("Fixed-radius circle fit requires a finite positive radius.");
        if (points.Count < 3)
            throw new InvalidOperationException("A fixed-radius fit needs at least 3 points.");

        var n = points.Count;
        var array = points.ToArray();
        var weights = new double[n];
        var active = new List<int>(n);
        var weightSum = 0d;
        var weightedFit = false;
        var weightedCount = 0;
        for (var i = 0; i < n; i++)
        {
            var point = array[i];
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidOperationException("Fixed-radius circle fit points must have finite coordinates.");
            if (!double.IsFinite(point.Weight) || point.Weight < 0)
                throw new InvalidOperationException("Fixed-radius circle fit point weights must be finite and >= 0.");
            weights[i] = point.Weight;
            if (point.Weight <= 0) continue;
            active.Add(i);
            weightSum += point.Weight;
            weightedCount++;
            if (Math.Abs(point.Weight - 1d) > 1e-12) weightedFit = true;
        }
        if (active.Count < 3)
            throw new InvalidOperationException("A fixed-radius fit needs at least 3 points with positive weight.");
        var meanWeight = weightSum / active.Count;
        var normalizedWeights = new double[n];
        for (var i = 0; i < n; i++)
        {
            if (weights[i] <= 0) continue;
            normalizedWeights[i] = weights[i] / meanWeight;
        }

        var sx = new CompensatedSum();
        var sy = new CompensatedSum();
        var sw = new CompensatedSum();
        foreach (var index in active)
        {
            var weight = normalizedWeights[index];
            sx.Add(array[index].X * weight);
            sy.Add(array[index].Y * weight);
            sw.Add(weight);
        }
        var sumWeight = sw.Value;
        if (!double.IsFinite(sumWeight) || sumWeight <= 0)
            throw new InvalidOperationException("Fixed-radius fit is degenerate (invalid point weights).");
        var centerX = sx.Value / sumWeight;
        var centerY = sy.Value / sumWeight;
        var scale = radius;
        var u = new double[n];
        var v = new double[n];
        for (var i = 0; i < n; i++)
        {
            u[i] = (array[i].X - centerX) / scale;
            v[i] = (array[i].Y - centerY) / scale;
        }

        var outlierMethod = (options.OutlierMethod ?? "none").Trim().ToLowerInvariant();
        if (outlierMethod is not ("none" or "ransac"))
            throw new InvalidOperationException("Fixed-radius outlierMethod must be none or ransac.");
        if (!double.IsFinite(options.RansacThresholdPx) || options.RansacThresholdPx <= 0)
            throw new InvalidOperationException("Fixed-radius ransacThresholdPx must be finite and > 0.");
        if (!double.IsFinite(options.RansacConfidence) || options.RansacConfidence is <= 0 or >= 1)
            throw new InvalidOperationException("Fixed-radius ransacConfidence must be within (0, 1).");
        if (!double.IsFinite(options.CenterPriorWeight) || options.CenterPriorWeight < 0)
            throw new InvalidOperationException("Fixed-radius centerPriorWeight must be finite and >= 0.");
        if (options.CenterPriorWeight > 0 && options.CenterPrior is null)
            throw new InvalidOperationException("Fixed-radius centerPriorWeight requires a center prior point.");
        if (options.CenterPrior is { } priorPoint && (!double.IsFinite(priorPoint.X) || !double.IsFinite(priorPoint.Y)))
            throw new InvalidOperationException("Fixed-radius center prior must be finite.");
        var priorWeight = options.CenterPriorWeight > 0 && options.CenterPrior.HasValue ? options.CenterPriorWeight : 0d;
        var priorApplied = priorWeight > 0;
        var priorU = priorApplied ? (options.CenterPrior!.Value.X - centerX) / scale : 0d;
        var priorV = priorApplied ? (options.CenterPrior!.Value.Y - centerY) / scale : 0d;
        var thresholdNorm = options.RansacThresholdPx / scale;
        var maxIterations = Math.Clamp(options.MaxIterations, 1, 1000);
        var toleranceNorm = options.TolerancePx / scale;

        var fitIndices = active;
        var ransacIterations = 0;
        if (outlierMethod == "ransac")
        {
            var selection = SelectFixedRadiusRansac(u, v, normalizedWeights, active, thresholdNorm,
                Math.Clamp(options.RansacIterations, 1, 100000), options.RansacConfidence,
                Math.Max(3, options.MinInlierCount), options.RandomSeed, cancellationToken);
            fitIndices = selection.Inliers;
            ransacIterations = selection.Iterations;
            if (fitIndices.Count < 3)
                throw new InvalidOperationException("fixed-radius RANSAC could not find at least 3 inliers");
        }

        var startCx = priorApplied ? priorU : 0d;
        var startCy = priorApplied ? priorV : 0d;
        var fit = FixedRadiusSpath(u, v, normalizedWeights, fitIndices, startCx, startCy,
            priorU, priorV, priorWeight, maxIterations, toleranceNorm, cancellationToken);
        var finalCx = fit.Cx;
        var finalCy = fit.Cy;
        var converged = fit.Converged;
        var iterations = fit.Iterations;
        var maxCenterStep = fit.MaxStep;
        if (outlierMethod == "ransac")
        {
            var refined = new List<int>();
            foreach (var index in active)
            {
                var dx = u[index] - finalCx;
                var dy = v[index] - finalCy;
                if (Math.Abs(Math.Sqrt(dx * dx + dy * dy) - 1) <= thresholdNorm) refined.Add(index);
            }
            if (refined.Count >= 3 && !SameIndexSet(refined, fitIndices))
            {
                fitIndices = refined;
                var second = FixedRadiusSpath(u, v, normalizedWeights, fitIndices, finalCx, finalCy,
                    priorU, priorV, priorWeight, maxIterations, toleranceNorm, cancellationToken);
                finalCx = second.Cx;
                finalCy = second.Cy;
                converged = second.Converged;
                iterations += second.Iterations;
                maxCenterStep = Math.Max(maxCenterStep, second.MaxStep);
            }
        }

        var circle = new VisionCircle(centerX + finalCx * scale, centerY + finalCy * scale, radius);
        var signed = new double[n];
        for (var i = 0; i < n; i++)
        {
            var dx = array[i].X - circle.X;
            var dy = array[i].Y - circle.Y;
            signed[i] = Math.Sqrt(dx * dx + dy * dy) - radius;
        }

        var inlierMask = new bool[n];
        var inlierIndices = new List<int>(active.Count);
        foreach (var index in active)
        {
            var keep = outlierMethod != "ransac" || Math.Abs(signed[index]) <= options.RansacThresholdPx + 1e-9;
            if (!keep) continue;
            inlierMask[index] = true;
            inlierIndices.Add(index);
        }
        if (inlierIndices.Count < 3)
        {
            // 收敛后阈值内不足 3 点：退回 RANSAC 选中的拟合集，保证统计量有定义。
            inlierIndices.Clear();
            Array.Clear(inlierMask);
            foreach (var index in fitIndices)
            {
                inlierMask[index] = true;
                inlierIndices.Add(index);
            }
            if (inlierIndices.Count < 3)
                throw new InvalidOperationException("fixed-radius fit degenerate: fewer than 3 inlier points after rejection");
        }
        var statCount = inlierIndices.Count;
        var squares = new CompensatedSum();
        var maxError = 0d;
        var minSigned = 0d;
        var maxSigned = 0d;
        var signedSum = new CompensatedSum();
        foreach (var index in inlierIndices)
        {
            var value = signed[index];
            var error = Math.Abs(value);
            squares.Add(error * error);
            signedSum.Add(value);
            if (error > maxError) maxError = error;
            if (value < minSigned) minSigned = value;
            if (value > maxSigned) maxSigned = value;
        }
        var rms = Math.Sqrt(squares.Value / statCount);
        var meanSigned = signedSum.Value / statCount;
        var variance = new CompensatedSum();
        foreach (var index in inlierIndices)
        {
            var delta = signed[index] - meanSigned;
            variance.Add(delta * delta);
        }
        var stdDev = Math.Sqrt(variance.Value / Math.Max(1, statCount - 1));
        var stdError = stdDev / Math.Sqrt(statCount);
        var systematic = stdError <= 1e-12
            ? Math.Abs(meanSigned) > 1e-9
            : Math.Abs(meanSigned) > 3 * stdError && Math.Abs(meanSigned) > 1e-9;

        var (centerStdX, centerStdY, cov00, cov01, cov11, centerRms, conditionNumber) =
            FixedRadiusCovariance(u, v, normalizedWeights, inlierIndices, signed, finalCx, finalCy, priorWeight, cancellationToken);
        var angles = new List<double>(statCount);
        foreach (var index in inlierIndices)
        {
            var angle = NormalizeAngleDeg(Math.Atan2(array[index].Y - circle.Y, array[index].X - circle.X) * 180 / Math.PI);
            angles.Add(angle);
        }
        var (coverage, maxGap, gapStart, gapEnd, _) = AngularMetrics(angles);
        var span = ComputePointSpan(array, i => inlierMask[i]);
        var maxCenterStepPx = maxCenterStep * scale;
        var inlierCount = statCount;
        var outlierCount = active.Count - inlierCount;
        var priorPull = priorApplied && options.CenterPrior is { } priorCenter
            ? Math.Sqrt((circle.X - priorCenter.X) * (circle.X - priorCenter.X) + (circle.Y - priorCenter.Y) * (circle.Y - priorCenter.Y))
            : 0d;

        double? freeRadius = null;
        double? deviation = null;
        double? consistency = null;
        double? freeRms = null;
        double? freeRadiusStdDev = null;
        var freePoints = inlierIndices.Select(index => array[index]).ToArray();
        try
        {
            var free = Fit(freePoints, new CircleFitOptions
            {
                FitMethod = "taubin",
                OutlierMethod = "none",
                MaxIterations = 1,
                MaxRefinementIterations = 40,
                MinInlierCount = 3,
                MaxCircles = 1
            }, cancellationToken);
            freeRadius = free.Circle.Radius;
            deviation = freeRadius.Value - radius;
            consistency = Math.Clamp(1 - Math.Abs(deviation.Value) / Math.Max(radius, 1e-12), 0, 1);
            freeRms = free.RmsError;
            freeRadiusStdDev = free.RadiusStdDev;
        }
        catch (InvalidOperationException)
        {
            // 固定半径退化输入（近似共线）无法做自由对照，保留空值而不是伪造 0。
        }
        var radiusUncertainty = freeRadiusStdDev ?? stdError;
        var radiusUncertaintySource = freeRadiusStdDev.HasValue ? "free-fit-radius-stddev" : "residual-mean-stderr";

        return new FixedRadiusFitResult(
            circle,
            converged,
            iterations,
            maxCenterStepPx,
            rms,
            maxError,
            minSigned,
            maxSigned,
            meanSigned,
            stdError,
            systematic,
            centerStdX,
            centerStdY,
            cov00,
            cov01,
            cov11,
            centerRms,
            maxError,
            conditionNumber,
            coverage,
            maxGap,
            gapStart,
            gapEnd,
            span,
            signed,
            freeRadius,
            deviation,
            consistency,
            weightedFit,
            weightedCount,
            weightSum,
            freeRadiusStdDev,
            freeRms,
            radiusUncertainty,
            radiusUncertaintySource,
            outlierMethod,
            inlierCount,
            outlierCount,
            ransacIterations,
            inlierMask,
            priorApplied,
            priorPull,
            priorWeight);
    }

    private static (double Cx, double Cy, bool Converged, int Iterations, double MaxStep) FixedRadiusSpath(
        double[] u, double[] v, double[] weights, List<int> indices, double startCx, double startCy,
        double priorU, double priorV, double priorWeight, int maxIterations, double toleranceNorm, CancellationToken cancellationToken)
    {
        var cx = startCx;
        var cy = startCy;
        var bestCx = cx;
        var bestCy = cy;
        var bestCost = FixedRadiusCost(u, v, weights, cx, cy, indices, priorU, priorV, priorWeight, cancellationToken);
        var maxCenterStep = 0d;
        var converged = false;
        var iterations = 0;
        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations = iteration;
            var sumU = new CompensatedSum();
            var sumV = new CompensatedSum();
            var sumW = new CompensatedSum();
            var used = 0;
            foreach (var index in indices)
            {
                if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var weight = weights[index];
                if (weight <= 0) continue;
                var dx = u[index] - cx;
                var dy = v[index] - cy;
                var distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance < 1e-14) continue;
                // Späth 定点迭代：把每个点沿径向外推 R 后按权重取平均，等价于一步高斯-牛顿。
                sumU.Add(weight * (u[index] - dx / distance));
                sumV.Add(weight * (v[index] - dy / distance));
                sumW.Add(weight);
                used++;
            }
            if (used < 3)
                throw new InvalidOperationException("fixed-radius fit degenerate: fewer than 3 distinct points around the centre");
            // 圆心先验作为额外的二次惩罚项进入同一高斯-牛顿步：c ← (Σw(p−R·u)+λ·c0)/(Σw+λ)。
            var nextCx = (sumU.Value + priorWeight * priorU) / (sumW.Value + priorWeight);
            var nextCy = (sumV.Value + priorWeight * priorV) / (sumW.Value + priorWeight);
            var moved = Math.Sqrt((nextCx - cx) * (nextCx - cx) + (nextCy - cy) * (nextCy - cy));
            if (moved > maxCenterStep) maxCenterStep = moved;
            cx = nextCx;
            cy = nextCy;
            var cost = FixedRadiusCost(u, v, weights, cx, cy, indices, priorU, priorV, priorWeight, cancellationToken);
            if (cost < bestCost)
            {
                bestCost = cost;
                bestCx = cx;
                bestCy = cy;
            }
            if (moved < toleranceNorm)
            {
                converged = true;
                break;
            }
        }
        return (bestCx, bestCy, converged, iterations, maxCenterStep);
    }

    private static (List<int> Inliers, int Iterations) SelectFixedRadiusRansac(
        double[] u, double[] v, double[] weights, List<int> active, double thresholdNorm,
        int maxIterations, double confidence, int minInlierCount, int seed, CancellationToken cancellationToken)
    {
        if (active.Count < 3) return (new List<int>(), 0);
        var random = new Random(seed == 0 ? 12345 : seed);
        var best = new List<int>();
        var bestCost = double.PositiveInfinity;
        var iterationsUsed = 0;
        var minInliers = Math.Max(3, minInlierCount);
        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterationsUsed = iteration;
            var i1 = active[random.Next(active.Count)];
            var i2 = active[random.Next(active.Count)];
            if (i1 == i2) continue;
            var candidateCount = TryFixedRadiusCenters2(u[i1], v[i1], u[i2], v[i2],
                out var cx1, out var cy1, out var cx2, out var cy2);
            for (var candidate = 0; candidate < candidateCount; candidate++)
            {
                var cx = candidate == 0 ? cx1 : cx2;
                var cy = candidate == 0 ? cy1 : cy2;
                var inliers = new List<int>();
                var cost = 0d;
                foreach (var index in active)
                {
                    if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var dx = u[index] - cx;
                    var dy = v[index] - cy;
                    var residual = Math.Sqrt(dx * dx + dy * dy) - 1;
                    if (Math.Abs(residual) > thresholdNorm) continue;
                    inliers.Add(index);
                    cost += weights[index] * residual * residual;
                }
                if (inliers.Count > best.Count || inliers.Count == best.Count && cost < bestCost)
                {
                    best = inliers;
                    bestCost = cost;
                }
            }
            if (best.Count >= minInliers)
            {
                var ratio = best.Count / (double)active.Count;
                if (ratio >= 1d) break;
                var p2 = ratio * ratio;
                if (p2 > 0 && p2 < 1)
                {
                    var required = Math.Log(1 - confidence) / Math.Log(1 - p2);
                    if (double.IsFinite(required) && iterationsUsed >= required) break;
                }
            }
        }
        if (best.Count < minInliers) return (new List<int>(), iterationsUsed);
        return (best, iterationsUsed);
    }

    /// <summary>
    /// 固定半径约束下，两点的单位圆交点是圆心候选：中点加减弦垂线 h=sqrt(1-d²/4)。
    /// 返回 0（无交点/重合）、1（相切）或 2 个候选中心。
    /// </summary>
    private static int TryFixedRadiusCenters2(
        double u1, double v1, double u2, double v2,
        out double cx1, out double cy1, out double cx2, out double cy2)
    {
        cx1 = cy1 = cx2 = cy2 = 0d;
        var dx = u2 - u1;
        var dy = v2 - v1;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        if (!double.IsFinite(distance) || distance <= 1e-12 || distance > 2 + 1e-9) return 0;
        var half = distance / 2;
        var heightSquared = 1 - half * half;
        if (heightSquared < 0) heightSquared = 0;
        var height = Math.Sqrt(heightSquared);
        var mx = (u1 + u2) / 2;
        var my = (v1 + v2) / 2;
        var ox = -dy / distance * height;
        var oy = dx / distance * height;
        cx1 = mx + ox;
        cy1 = my + oy;
        if (height <= 1e-12) return 1;
        cx2 = mx - ox;
        cy2 = my - oy;
        return 2;
    }

    private static bool SameIndexSet(List<int> left, List<int> right)
    {
        if (left.Count != right.Count) return false;
        var set = new HashSet<int>(right);
        foreach (var index in left)
            if (!set.Contains(index)) return false;
        return true;
    }

    private static double FixedRadiusCost(
        double[] u, double[] v, double[] weights, double cx, double cy, List<int> indices,
        double priorU, double priorV, double priorWeight, CancellationToken cancellationToken)
    {
        var sum = new CompensatedSum();
        for (var i = 0; i < indices.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var index = indices[i];
            var weight = weights[index];
            if (weight <= 0) continue;
            var dx = u[index] - cx;
            var dy = v[index] - cy;
            var residual = Math.Sqrt(dx * dx + dy * dy) - 1;
            sum.Add(weight * residual * residual);
        }
        if (priorWeight > 0)
        {
            var pu = cx - priorU;
            var pv = cy - priorV;
            sum.Add(priorWeight * (pu * pu + pv * pv));
        }
        return sum.Value;
    }

    private static (double StdX, double StdY, double CovXX, double CovXY, double CovYY, double CenterRms, double Condition) FixedRadiusCovariance(
        double[] u, double[] v, double[] weights, List<int> active, double[] residuals, double cxNorm, double cyNorm,
        double priorWeight, CancellationToken cancellationToken)
    {
        var count = active.Count;
        var weightSum = 0d;
        foreach (var index in active) weightSum += weights[index];
        var meanWeight = count > 0 ? weightSum / count : 1;
        var n00 = 0d; var n01 = 0d; var n11 = 0d;
        var sigmaSum = new CompensatedSum();
        foreach (var index in active)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var weight = weights[index] / meanWeight;
            var dx = u[index] - cxNorm;
            var dy = v[index] - cyNorm;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var j0 = distance < 1e-14 ? 0 : -dx / distance;
            var j1 = distance < 1e-14 ? 0 : -dy / distance;
            n00 += weight * j0 * j0;
            n01 += weight * j0 * j1;
            n11 += weight * j1 * j1;
            sigmaSum.Add(weight * residuals[index] * residuals[index]);
        }
        // 圆心先验对法方程添加 λ·I，反映先验对圆心不确定度的约束。
        n00 += priorWeight;
        n11 += priorWeight;
        var sigmaSquared = sigmaSum.Value / Math.Max(1, count - 2);
        var det = n00 * n11 - n01 * n01;
        var scale = Math.Max(1e-300, Math.Max(Math.Abs(n00), Math.Abs(n11)));
        if (!double.IsFinite(det) || Math.Abs(det) <= scale * scale * 1e-18)
        {
            var cap = MaxStdDev * MaxStdDev;
            return (MaxStdDev, MaxStdDev, cap, 0, cap, Math.Sqrt(2) * MaxStdDev, double.MaxValue);
        }
        var cov00 = sigmaSquared * n11 / det;
        var cov01 = -sigmaSquared * n01 / det;
        var cov11 = sigmaSquared * n00 / det;
        var limit = MaxStdDev * MaxStdDev;
        cov00 = double.IsFinite(cov00) ? Math.Clamp(cov00, 0, limit) : 0;
        cov01 = double.IsFinite(cov01) ? Math.Clamp(cov01, -limit, limit) : 0;
        cov11 = double.IsFinite(cov11) ? Math.Clamp(cov11, 0, limit) : 0;
        var trace = n00 + n11;
        var diff = n00 - n11;
        var disc = Math.Sqrt((diff * diff) / 4 + n01 * n01);
        var lambdaMax = trace / 2 + disc;
        var lambdaMin = trace / 2 - disc;
        var condition = lambdaMin > 0 && double.IsFinite(lambdaMax / lambdaMin) ? lambdaMax / lambdaMin : double.MaxValue;
        return (Math.Sqrt(Math.Max(0, cov00)), Math.Sqrt(Math.Max(0, cov11)),
            cov00, cov01, cov11, Math.Sqrt(Math.Max(0, cov00) + Math.Max(0, cov11)), condition);
    }

    // ---------------------------------------------------------------------
    // 数值工具
    // ---------------------------------------------------------------------

    private static VisionCircle ToOriginal(NormCircle circle, Normalization normalization)
        => new(
            normalization.CenterX + circle.Cx * normalization.Scale,
            normalization.CenterY + circle.Cy * normalization.Scale,
            circle.R * normalization.Scale);

    private static double[]? Solve3(double[,] a, double[] b)
    {
        var m = new double[3, 4];
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 3; c++) m[r, c] = a[r, c];
            m[r, 3] = b[r];
        }
        var scale = 0d;
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++) scale = Math.Max(scale, Math.Abs(m[r, c]));
        if (scale <= 0 || !double.IsFinite(scale)) return null;
        var threshold = scale * 1e-14;
        for (var col = 0; col < 3; col++)
        {
            var pivot = col;
            for (var r = col + 1; r < 3; r++)
                if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
            if (Math.Abs(m[pivot, col]) < threshold) return null;
            if (pivot != col)
                for (var c = 0; c < 4; c++) (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
            for (var r = 0; r < 3; r++)
            {
                if (r == col) continue;
                var factor = m[r, col] / m[col, col];
                for (var c = col; c < 4; c++) m[r, c] -= factor * m[col, c];
            }
        }
        return [m[0, 3] / m[0, 0], m[1, 3] / m[1, 1], m[2, 3] / m[2, 2]];
    }

    private static double[,]? InvertSymmetric3(double[,] a)
    {
        var c00 = a[1, 1] * a[2, 2] - a[1, 2] * a[1, 2];
        var c01 = a[0, 2] * a[1, 2] - a[0, 1] * a[2, 2];
        var c02 = a[0, 1] * a[1, 2] - a[0, 2] * a[1, 1];
        var det = a[0, 0] * c00 + a[0, 1] * c01 + a[0, 2] * c02;
        var scale = Math.Max(1e-300, Math.Max(Math.Abs(a[0, 0]), Math.Max(Math.Abs(a[1, 1]), Math.Abs(a[2, 2]))));
        if (!double.IsFinite(det) || Math.Abs(det) <= scale * scale * scale * 1e-18) return null;
        var c11 = a[0, 0] * a[2, 2] - a[0, 2] * a[0, 2];
        var c12 = a[0, 1] * a[0, 2] - a[0, 0] * a[1, 2];
        var c22 = a[0, 0] * a[1, 1] - a[0, 1] * a[0, 1];
        return new[,]
        {
            { c00 / det, c01 / det, c02 / det },
            { c01 / det, c11 / det, c12 / det },
            { c02 / det, c12 / det, c22 / det }
        };
    }

    private static double ConditionNumber(double[,] matrix)
    {
        var (values, _) = JacobiEigen(matrix, 3);
        var min = double.MaxValue;
        var max = 0d;
        foreach (var value in values)
        {
            if (value < min) min = value;
            if (value > max) max = value;
        }
        if (!double.IsFinite(min) || !double.IsFinite(max) || min <= 0) return double.MaxValue;
        var condition = max / min;
        return double.IsFinite(condition) ? condition : double.MaxValue;
    }

    private static bool TrySmallestEigenvector3(double[,] matrix, out double[] vector)
    {
        var (values, vectors) = JacobiEigen(matrix, 3);
        var best = 0;
        for (var i = 1; i < 3; i++)
            if (values[i] < values[best]) best = i;
        vector = [vectors[0, best], vectors[1, best], vectors[2, best]];
        return double.IsFinite(values[best]) && (vector[0] != 0 || vector[1] != 0 || vector[2] != 0);
    }

    private static (double[] Values, double[,] Vectors) JacobiEigen(double[,] input, int n)
    {
        var a = new double[n, n];
        var v = new double[n, n];
        for (var r = 0; r < n; r++)
        for (var c = 0; c < n; c++)
        {
            a[r, c] = input[r, c];
            v[r, c] = r == c ? 1 : 0;
        }
        for (var sweep = 0; sweep < 60; sweep++)
        {
            var off = 0d;
            for (var p = 0; p < n; p++)
            for (var q = p + 1; q < n; q++) off += Math.Abs(a[p, q]);
            if (off <= 1e-15) break;
            for (var p = 0; p < n; p++)
            for (var q = p + 1; q < n; q++)
            {
                var apq = a[p, q];
                if (Math.Abs(apq) <= 1e-18) continue;
                var theta = 0.5 * Math.Atan2(2 * apq, a[q, q] - a[p, p]);
                var c = Math.Cos(theta);
                var s = Math.Sin(theta);
                var app = a[p, p];
                var aqq = a[q, q];
                for (var i = 0; i < n; i++)
                {
                    if (i == p || i == q) continue;
                    var aip = a[i, p];
                    var aiq = a[i, q];
                    a[i, p] = a[p, i] = c * aip - s * aiq;
                    a[i, q] = a[q, i] = s * aip + c * aiq;
                }
                a[p, p] = c * c * app - 2 * s * c * apq + s * s * aqq;
                a[q, q] = s * s * app + 2 * s * c * apq + c * c * aqq;
                a[p, q] = a[q, p] = 0;
                for (var i = 0; i < n; i++)
                {
                    var vip = v[i, p];
                    var viq = v[i, q];
                    v[i, p] = c * vip - s * viq;
                    v[i, q] = s * vip + c * viq;
                }
            }
        }
        var values = new double[n];
        for (var i = 0; i < n; i++) values[i] = a[i, i];
        return (values, v);
    }

    private static string NormalizeFitMethod(string? method)
    {
        var value = (method ?? "taubin").Trim().ToLowerInvariant();
        return value switch
        {
            "geometric" => "geometric",
            "pratt" => "pratt",
            "taubin" => "taubin",
            "levenbergmarquardt" => "levenbergmarquardt",
            "ransacgeometric" => "ransacgeometric",
            _ => throw new InvalidOperationException("Circle fit method must be geometric, pratt, taubin, levenbergMarquardt or ransacGeometric.")
        };
    }

    private static string NormalizeOutlierMethod(string? method)
    {
        var value = (method ?? "mad").Trim().ToLowerInvariant();
        return value switch
        {
            "mad" => "mad",
            "huber" => "huber",
            "tukey" => "tukey",
            "ransac" => "ransac",
            "none" => "none",
            _ => throw new InvalidOperationException("Circle outlier method must be mad, huber, tukey, ransac or none.")
        };
    }

    private static string NormalizeSelection(string? selection)
    {
        var value = (selection ?? "maxsupport").Trim().ToLowerInvariant();
        return value switch
        {
            "maxsupport" => "maxsupport",
            "largestradius" => "largestradius",
            "smallestradius" => "smallestradius",
            "leftmost" => "leftmost",
            "rightmost" => "rightmost",
            "topmost" => "topmost",
            "bottommost" => "bottommost",
            "bestrms" => "bestrms",
            _ => throw new InvalidOperationException("Circle selection must be maxSupport, largestRadius, smallestRadius, leftmost, rightmost, topmost, bottommost or bestRms.")
        };
    }

    private static InvalidOperationException Degenerate()
        => new("Circle fit is degenerate (points are collinear or coincident).");

    private static bool IsValid(this NormCircle circle)
        => double.IsFinite(circle.Cx) && double.IsFinite(circle.Cy) && double.IsFinite(circle.R)
           && circle.R > MinRadiusNorm && circle.R <= MaxRadiusNorm;

    private static double ComputePointSpan(CirclePoint[] points, Func<int, bool> include)
    {
        var minX = double.MaxValue; var minY = double.MaxValue;
        var maxX = double.MinValue; var maxY = double.MinValue;
        var any = false;
        for (var i = 0; i < points.Length; i++)
        {
            if (!include(i)) continue;
            any = true;
            var x = points[i].X;
            var y = points[i].Y;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        return any ? Math.Sqrt((maxX - minX) * (maxX - minX) + (maxY - minY) * (maxY - minY)) : 0;
    }
}
