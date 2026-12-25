namespace VisionStudio.Algorithms;

public static partial class CircleFitting
{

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
        if (outlierMethod is not ("none" or "ransac" or "huber" or "tukey"))
            throw new InvalidOperationException("Fixed-radius outlierMethod must be none, ransac, huber or tukey.");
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
        var mEstWeights = (double[])normalizedWeights.Clone();
        if (outlierMethod is "huber" or "tukey")
        {
            var res = new double[active.Count];
            for (var iter = 0; iter < 10; iter++)
            {
                for (var k = 0; k < active.Count; k++)
                {
                    var idx = active[k];
                    res[k] = Math.Abs(Math.Sqrt((u[idx] - finalCx) * (u[idx] - finalCx) + (v[idx] - finalCy) * (v[idx] - finalCy)) - 1);
                }
                var sorted = res.OrderBy(x => x).ToArray();
                var med = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : 0.5 * (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]);
                var scaleEst = Math.Max(1.4826 * med, 1e-6);
                var cutoff = outlierMethod == "huber" ? 1.345 * scaleEst : 4.685 * scaleEst;
                var wSum = 0d;
                for (var k = 0; k < active.Count; k++)
                {
                    var idx = active[k];
                    var r = res[k];
                    double rw;
                    if (outlierMethod == "huber")
                        rw = r <= cutoff ? 1d : cutoff / r;
                    else
                    {
                        var uRatio = r / cutoff;
                        rw = uRatio >= 1d ? 0d : (1 - uRatio * uRatio) * (1 - uRatio * uRatio);
                    }
                    mEstWeights[idx] = normalizedWeights[idx] * rw;
                    wSum += mEstWeights[idx];
                }
                if (wSum <= 1e-12) break;
                var stepFit = FixedRadiusSpath(u, v, mEstWeights, active, finalCx, finalCy,
                    priorU, priorV, priorWeight, maxIterations, toleranceNorm, cancellationToken);
                finalCx = stepFit.Cx;
                finalCy = stepFit.Cy;
                converged = stepFit.Converged;
                iterations += stepFit.Iterations;
                maxCenterStep = Math.Max(maxCenterStep, stepFit.MaxStep);
            }
        }
        else if (outlierMethod == "ransac")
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
            var keep = outlierMethod == "ransac"
                ? Math.Abs(signed[index]) <= options.RansacThresholdPx + 1e-9
                : outlierMethod is "huber" or "tukey"
                    ? mEstWeights[index] > 1e-6 * normalizedWeights[index]
                    : true;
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
