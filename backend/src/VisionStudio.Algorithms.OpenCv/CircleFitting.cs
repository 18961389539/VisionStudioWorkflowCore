namespace VisionStudio.Algorithms;

/// <summary>
/// 纯托管圆拟合核心：归一化坐标、Taubin/Pratt/Kasa 初始拟合、Levenberg-Marquardt
/// 几何精修、确定性 RANSAC、MAD/Huber/Tukey 自适应异常点剔除、权重、不确定度、
/// 圆弧覆盖/最大角间隙、多圆候选以及固定半径专用指标。
/// 全部使用确定性算法与补偿求和，相同输入必得相同输出，便于计量复现。
/// </summary>
public static partial class CircleFitting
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
        // 6.1 small-arc priors: soft constraints in normalized geometric refinement.
        public double? ExpectedRadius { get; init; }
        public double RadiusPriorTolerance { get; init; }
        public VisionPoint2D? ExpectedCenter { get; init; }
        public double CenterPriorTolerance { get; init; }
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
        int[] OutlierIndices,
        double CenterCovarianceXY = 0d,
        double CenterCovarianceYY = 0d,
        double ConfidenceEllipseMajor = 0d,
        double ConfidenceEllipseMinor = 0d,
        double ConfidenceEllipseAngleDeg = 0d);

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
        IReadOnlyList<CircleCandidate> Candidates,
        string FailureReason = "ok",
        bool IsDegenerate = false);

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
    private readonly record struct CirclePriors(
        bool HasRadius, double ExpectedRadiusNorm, double RadiusSigmaNorm,
        bool HasCenter, double ExpectedCenterXNorm, double ExpectedCenterYNorm, double CenterSigmaNorm,
        double PriorWeight);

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
        public CirclePriors? Priors { get; set; }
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

    public static CircleFitResult TryFit(IReadOnlyList<CirclePoint> points, CircleFitOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (points is null) throw new ArgumentNullException(nameof(points));
        options ??= new CircleFitOptions();
        cancellationToken.ThrowIfCancellationRequested();
        var fitMethod = NormalizeFitMethod(options.FitMethod);
        var outlierMethod = NormalizeOutlierMethod(options.OutlierMethod);
        var selection = NormalizeSelection(options.CircleSelection);
        var maxCircles = Math.Clamp(options.MaxCircles, 1, 20);

        static CircleFitResult Failed(string reason, bool degenerate, int count, string method, string outlier) => new(
            new VisionCircle(0, 0, 0), false, false, method, outlier,
            0, 0, 0, 0, count, count, 0,
            [], [], [], [], [], Enumerable.Range(0, count).ToArray(),
            0, 0, 360, 0, 0, 0, 0, 0, "unknown", false, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, 0, 0, [], reason, degenerate);

        if (points.Count < 3)
            return Failed("insufficient-points", false, points.Count, fitMethod, outlierMethod);

        var array = points.ToArray();
        var positiveWeightCount = 0;
        foreach (var point in array)
        {
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                return Failed("non-finite-points", true, array.Length, fitMethod, outlierMethod);
            if (!double.IsFinite(point.Weight) || point.Weight < 0)
                return Failed("invalid-weights", true, array.Length, fitMethod, outlierMethod);
            if (point.Weight > 0) positiveWeightCount++;
        }
        if (positiveWeightCount < 3)
            return Failed("insufficient-points", false, array.Length, fitMethod, outlierMethod);

        PreparedData data;
        try
        {
            data = Prepare(array, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            var reason = ex.Message.Contains("coincident", StringComparison.OrdinalIgnoreCase) ? "coincident-points"
                : ex.Message.Contains("weights", StringComparison.OrdinalIgnoreCase) ? "invalid-weights"
                : "degenerate-circle";
            return Failed(reason, true, array.Length, fitMethod, outlierMethod);
        }

        if (IsCollinear(data))
            return Failed("collinear-points", true, array.Length, fitMethod, outlierMethod);

        data.Priors = BuildPriors(options, data.Normalization, data.ActiveIndices.Length);
        try
        {
            var result = maxCircles <= 1
                ? FitSingle(data, options, fitMethod, outlierMethod, cancellationToken) with { Candidates = [] }
                : FitMultiple(data, options, fitMethod, outlierMethod, selection, maxCircles, cancellationToken);
            if (maxCircles <= 1)
                result = result with { Candidates = [ToCandidate(result)] };
            if (!double.IsFinite(result.Circle.Radius) || result.Circle.Radius <= 0 || !double.IsFinite(result.RmsError))
                return Failed("degenerate-circle", true, array.Length, fitMethod, outlierMethod);
            return result;
        }
        catch (InvalidOperationException)
        {
            return Failed("degenerate-circle", true, array.Length, fitMethod, outlierMethod);
        }
    }

    private static bool IsCollinear(PreparedData data)
    {
        var active = data.ActiveIndices;
        if (active.Length < 3) return true;
        var sxx = new CompensatedSum();
        var syy = new CompensatedSum();
        var sxy = new CompensatedSum();
        var sw = new CompensatedSum();
        foreach (var index in active)
        {
            var w = data.BaseWeights[index];
            var u = data.U[index];
            var v = data.V[index];
            sxx.Add(w * u * u);
            syy.Add(w * v * v);
            sxy.Add(w * u * v);
            sw.Add(w);
        }
        var wSum = sw.Value;
        if (wSum <= 0) return true;
        var cxx = sxx.Value / wSum;
        var cyy = syy.Value / wSum;
        var cxy = sxy.Value / wSum;
        var halfTrace = 0.5 * (cxx + cyy);
        var disc = Math.Sqrt(Math.Max(0, 0.25 * (cxx - cyy) * (cxx - cyy) + cxy * cxy));
        var lambdaMin = Math.Max(0, halfTrace - disc);
        var lambdaMax = halfTrace + disc;
        if (lambdaMax <= 1e-18) return true;
        return Math.Sqrt(lambdaMin / lambdaMax) < 1e-5;
    }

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
        data.Priors = BuildPriors(options, data.Normalization, data.ActiveIndices.Length);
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
        var currentCost = Cost(data, cx, cy, radius, weights, mask, cancellationToken) + PriorCost(data, cx, cy, radius);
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
            if (data.Priors is { } priors)
            {
                var priorWeight = priors.PriorWeight;
                if (priors.HasCenter)
                {
                    var precision = priorWeight / (priors.CenterSigmaNorm * priors.CenterSigmaNorm);
                    jtj[0, 0] += precision;
                    jtj[1, 1] += precision;
                    g[0] += precision * (cx - priors.ExpectedCenterXNorm);
                    g[1] += precision * (cy - priors.ExpectedCenterYNorm);
                }
                if (priors.HasRadius)
                {
                    var precision = priorWeight / (priors.RadiusSigmaNorm * priors.RadiusSigmaNorm);
                    jtj[2, 2] += precision;
                    g[2] += precision * (radius - priors.ExpectedRadiusNorm);
                }
            }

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
                var nextCost = Cost(data, nextCx, nextCy, nextRadius, weights, mask, cancellationToken)
                    + PriorCost(data, nextCx, nextCy, nextRadius);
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

    private static CirclePriors? BuildPriors(CircleFitOptions options, Normalization normalization, int activeCount)
    {
        var hasRadius = options.ExpectedRadius is { } radius && double.IsFinite(radius) && radius > 0;
        var hasCenter = options.ExpectedCenter is { } center && double.IsFinite(center.X) && double.IsFinite(center.Y);
        if (!hasRadius && !hasCenter) return null;
        var scale = normalization.Scale;
        var expectedRadius = hasRadius ? options.ExpectedRadius!.Value : 0d;
        var radiusTolerance = options.RadiusPriorTolerance > 0 && double.IsFinite(options.RadiusPriorTolerance)
            ? options.RadiusPriorTolerance
            : Math.Max(1e-6, expectedRadius * 0.01);
        var centerTolerance = options.CenterPriorTolerance > 0 && double.IsFinite(options.CenterPriorTolerance)
            ? options.CenterPriorTolerance
            : Math.Max(1e-6, (hasRadius ? expectedRadius : scale) * 0.01);
        var radiusSigma = Math.Max(1e-12, radiusTolerance / 2 / scale);
        var centerSigma = Math.Max(1e-12, centerTolerance / 2 / scale);
        var expectedCenter = hasCenter ? options.ExpectedCenter!.Value : default;
        return new CirclePriors(
            hasRadius,
            hasRadius ? expectedRadius / scale : 0d,
            radiusSigma,
            hasCenter,
            hasCenter ? (expectedCenter.X - normalization.CenterX) / scale : 0d,
            hasCenter ? (expectedCenter.Y - normalization.CenterY) / scale : 0d,
            centerSigma,
            Math.Max(1, activeCount));
    }

    private static double PriorCost(PreparedData data, double cx, double cy, double radius)
    {
        if (data.Priors is not { } priors) return 0;
        var cost = 0d;
        if (priors.HasCenter)
        {
            var dx = cx - priors.ExpectedCenterXNorm;
            var dy = cy - priors.ExpectedCenterYNorm;
            cost += priors.PriorWeight * (dx * dx + dy * dy) / (priors.CenterSigmaNorm * priors.CenterSigmaNorm);
        }
        if (priors.HasRadius)
        {
            var delta = radius - priors.ExpectedRadiusNorm;
            cost += priors.PriorWeight * delta * delta / (priors.RadiusSigmaNorm * priors.RadiusSigmaNorm);
        }
        return cost;
    }

    /// <summary>2-DOF confidence ellipse from the centre covariance (default 95% chi-square scaling).</summary>
    public static (double Major, double Minor, double AngleDeg) ComputeConfidenceEllipse(
        double covarianceXX, double covarianceXY, double covarianceYY, double confidenceLevel = 0.95)
    {
        var xx = double.IsFinite(covarianceXX) ? Math.Max(0, covarianceXX) : 0d;
        var yy = double.IsFinite(covarianceYY) ? Math.Max(0, covarianceYY) : 0d;
        var xy = double.IsFinite(covarianceXY) ? covarianceXY : 0d;
        var chiSquare = confidenceLevel >= 0.999 ? 13.815510557964274
            : confidenceLevel >= 0.99 ? 9.210340371976184
            : confidenceLevel >= 0.95 ? 5.991464547107979
            : confidenceLevel >= 0.90 ? 4.605170185988091 : 1d;
        var trace = xx + yy;
        var discriminant = Math.Sqrt(Math.Max(0, (xx - yy) * (xx - yy) + 4 * xy * xy));
        var majorEigen = Math.Max(0, (trace + discriminant) / 2);
        var minorEigen = Math.Max(0, (trace - discriminant) / 2);
        var major = Math.Sqrt(chiSquare * majorEigen);
        var minor = Math.Sqrt(chiSquare * minorEigen);
        var angle = 0.5 * Math.Atan2(2 * xy, xx - yy) * 180 / Math.PI;
        if (!double.IsFinite(angle)) angle = 0;
        angle %= 180;
        if (angle < 0) angle += 180;
        return (major, minor, angle);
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
}
