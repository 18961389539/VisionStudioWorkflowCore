namespace VisionStudio.Algorithms;

public static partial class CircleFitting
{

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
        if (data.Priors is { } priors)
        {
            if (priors.HasCenter)
            {
                var precision = priors.PriorWeight / (priors.CenterSigmaNorm * priors.CenterSigmaNorm);
                jtj[0, 0] += precision;
                jtj[1, 1] += precision;
            }
            if (priors.HasRadius)
                jtj[2, 2] += priors.PriorWeight / (priors.RadiusSigmaNorm * priors.RadiusSigmaNorm);
        }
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
            // Multi-circle extraction must segment by consensus, not by MAD scale estimation:
            // for concentric equal-support rings MAD treats the inter-ring gap as noise and merges both rings.
            OutlierMethod = "ransac",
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
            // Priors constrain single-circle refinement only; multi-circle extraction stays data-driven so
            // runner-up candidates are not pulled onto the primary/nominal radius.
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
                var subData = Prepare(subPoints.ToArray(), cancellationToken);
                subData.Priors = BuildPriors(subOptions, subData.Normalization, subData.ActiveIndices.Length);
                sub = FitSingle(subData, subOptions, "ransacgeometric", subOptions.OutlierMethod, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                break;
            }
            // subResult already used subOptions priors via Prepare; ensure same normalization semantics.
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
    {
        var ellipse = ComputeConfidenceEllipse(result.CenterCovarianceXX, result.CenterCovarianceXY, result.CenterCovarianceYY);
        return new(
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
            result.OutlierIndices,
            result.CenterCovarianceXY,
            result.CenterCovarianceYY,
            ellipse.Major,
            ellipse.Minor,
            ellipse.AngleDeg);
    }
}
