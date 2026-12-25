namespace VisionStudio.Algorithms.ThreeD;

public enum RegistrationMode
{
    RansacPlusIcp,
    IcpOnly,
    None
}

public sealed record RegistrationOptions(
    RegistrationMode Mode = RegistrationMode.RansacPlusIcp,
    int MaxIcpIterations = 40,
    double ConvergenceTolerance = 1e-5,
    double InlierThreshold = 1.0,
    double MinInlierRatio = 0.5,
    double MinQualityScore = 0.5,
    int RansacIterations = 250,
    double VoxelSize = 0.0,
    int RandomSeed = 42);

public sealed record RegistrationResult(
    bool Success,
    bool Converged,
    double[] Transform4x4,
    double Rmse,
    double MeanError,
    double MaxError,
    double InlierRatio,
    int InlierCount,
    int TotalSourceCount,
    int Iterations,
    double RegistrationQualityScore,
    string? FailureCategory,
    string ReasonCode,
    string Reason,
    PointCloud3D TransformedSource)
{
    public static double[] Identity4x4() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
}

public static class PointCloudRegistration3D
{
    public static RegistrationResult Register(
        PointCloud3D? source,
        PointCloud3D? target,
        RegistrationOptions? options = null)
    {
        options ??= new RegistrationOptions();
        var identity = RegistrationResult.Identity4x4();

        if (source is null || source.IsEmpty || source.Count < 3)
        {
            return new RegistrationResult(
                Success: false,
                Converged: false,
                Transform4x4: identity,
                Rmse: double.NaN,
                MeanError: double.NaN,
                MaxError: double.NaN,
                InlierRatio: 0,
                InlierCount: 0,
                TotalSourceCount: source?.Count ?? 0,
                Iterations: 0,
                RegistrationQualityScore: 0,
                FailureCategory: "pointcloud_missing",
                ReasonCode: "pointcloud_missing",
                Reason: "Source point cloud is missing or has fewer than 3 points.",
                TransformedSource: source ?? PointCloud3D.Empty);
        }

        if (target is null || target.IsEmpty || target.Count < 3)
        {
            return new RegistrationResult(
                Success: false,
                Converged: false,
                Transform4x4: identity,
                Rmse: double.NaN,
                MeanError: double.NaN,
                MaxError: double.NaN,
                InlierRatio: 0,
                InlierCount: 0,
                TotalSourceCount: source.Count,
                Iterations: 0,
                RegistrationQualityScore: 0,
                FailureCategory: "pointcloud_missing",
                ReasonCode: "reference_pointcloud_missing",
                Reason: "Reference point cloud is missing or has fewer than 3 points.",
                TransformedSource: source);
        }

        var workingSource = options.VoxelSize > 0 ? source.VoxelDownsample(options.VoxelSize) : source;
        var workingTarget = options.VoxelSize > 0 ? target.VoxelDownsample(options.VoxelSize) : target;
        if (workingSource.Count < 3) workingSource = source;
        if (workingTarget.Count < 3) workingTarget = target;

        var targetTree = new KdTree3D(workingTarget);

        if (options.Mode == RegistrationMode.None)
        {
            var (rmse, mean, max, inliers, ratio) = EvaluateAlignment(source, targetTree, options.InlierThreshold);
            var q = ComputeQualityScore(rmse, ratio, converged: true, options.InlierThreshold);
            var ok = ratio >= options.MinInlierRatio && q >= options.MinQualityScore;
            return new RegistrationResult(
                Success: ok,
                Converged: true,
                Transform4x4: identity,
                Rmse: rmse,
                MeanError: mean,
                MaxError: max,
                InlierRatio: ratio,
                InlierCount: inliers,
                TotalSourceCount: source.Count,
                Iterations: 0,
                RegistrationQualityScore: q,
                FailureCategory: ok ? null : "registration_failed",
                ReasonCode: ok ? "ok" : "registration_failed",
                Reason: ok ? "Identity alignment meets quality thresholds." : $"Alignment quality {q:0.###} or inlierRatio {ratio:0.###} below threshold.",
                TransformedSource: source);
        }

        var currentTransform = identity;
        if (options.Mode == RegistrationMode.RansacPlusIcp)
        {
            currentTransform = CoarseRansac(workingSource, workingTarget, targetTree, options);
        }

        // Fine ICP refinement
        var icpResult = FineIcp(workingSource, targetTree, currentTransform, options);
        var finalCloud = source.Transform(icpResult.Transform);
        var fullTargetTree = ReferenceEquals(workingTarget, target) ? targetTree : new KdTree3D(target);
        var (finalRmse, finalMean, finalMax, finalInliers, finalRatio) =
            EvaluateAlignment(finalCloud, fullTargetTree, options.InlierThreshold);

        var qualityScore = ComputeQualityScore(finalRmse, finalRatio, icpResult.Converged, options.InlierThreshold);
        var passed = icpResult.Converged &&
                     finalRatio >= options.MinInlierRatio &&
                     qualityScore >= options.MinQualityScore;

        string? failureCategory = passed ? null : "registration_failed";
        var reasonCode = passed
            ? "ok"
            : !icpResult.Converged
                ? "registration_not_converged"
                : finalRatio < options.MinInlierRatio
                    ? "registration_low_inlier_ratio"
                    : "registration_low_quality";
        var reason = passed
            ? $"Registration converged in {icpResult.Iterations} ICP iterations (RMSE={finalRmse:0.####}, inlierRatio={finalRatio:0.###}, score={qualityScore:0.###})."
            : $"Registration failed ({reasonCode}): converged={icpResult.Converged}, RMSE={finalRmse:0.####}, inlierRatio={finalRatio:0.###}, score={qualityScore:0.###}.";

        return new RegistrationResult(
            Success: passed,
            Converged: icpResult.Converged,
            Transform4x4: icpResult.Transform,
            Rmse: finalRmse,
            MeanError: finalMean,
            MaxError: finalMax,
            InlierRatio: finalRatio,
            InlierCount: finalInliers,
            TotalSourceCount: source.Count,
            Iterations: icpResult.Iterations,
            RegistrationQualityScore: qualityScore,
            FailureCategory: failureCategory,
            ReasonCode: reasonCode,
            Reason: reason,
            TransformedSource: finalCloud);
    }

    private static double[] CoarseRansac(
        PointCloud3D source,
        PointCloud3D target,
        KdTree3D targetTree,
        RegistrationOptions options)
    {
        var rng = new Random(options.RandomSeed);
        var srcPts = source.Points;
        var tgtPts = target.Points;
        var nSrc = srcPts.Count;
        var nTgt = tgtPts.Count;

        // Subsample source for fast scoring during RANSAC
        var evalStep = Math.Max(1, nSrc / 128);
        var evalIndices = new List<int>(128);
        for (var i = 0; i < nSrc; i += evalStep) evalIndices.Add(i);

        var bestTransform = RegistrationResult.Identity4x4();
        var bestScore = -1.0;
        var inlierThreshSq = Math.Max(options.InlierThreshold * options.InlierThreshold * 4.0, 1e-6);
        // Also evaluate identity and PCA principal-axis alignments (4 proper rotations) as deterministic candidates
        bestScore = ScoreTransform(srcPts, evalIndices, targetTree, bestTransform, inlierThreshSq);
        foreach (var pcaCandidate in GeneratePcaCandidates(source, target))
        {
            var pcaScore = ScoreTransform(srcPts, evalIndices, targetTree, pcaCandidate, inlierThreshSq);
            if (pcaScore > bestScore)
            {
                bestScore = pcaScore;
                bestTransform = pcaCandidate;
            }
        }

        var minSide = Math.Max(1e-3, source.Bounds.Diagonal * 0.08);
        var distTol = Math.Max(1e-3, Math.Min(options.InlierThreshold, source.Bounds.Diagonal * 0.015));

        var sTri = new Vec3d[3];
        var tTri = new Vec3d[3];

        for (var iter = 0; iter < options.RansacIterations; iter++)
        {
            var i0 = rng.Next(nSrc);
            var i1 = rng.Next(nSrc);
            var i2 = rng.Next(nSrc);
            if (i0 == i1 || i1 == i2 || i0 == i2) continue;

            var s0 = srcPts[i0];
            var s1 = srcPts[i1];
            var s2 = srcPts[i2];
            var d01 = Vec3d.Distance(s0, s1);
            var d12 = Vec3d.Distance(s1, s2);
            var d02 = Vec3d.Distance(s0, s2);
            if (d01 < minSide || d12 < minSide || d02 < minSide) continue;
            if (Vec3d.Cross(s1 - s0, s2 - s0).LengthSquared() < 1e-8) continue;

            // Find congruent triangle in target
            var j0 = rng.Next(nTgt);
            var t0 = tgtPts[j0];

            var candidates1 = targetTree.RadiusSearch(t0, d01 + distTol);
            var candidates2 = targetTree.RadiusSearch(t0, d02 + distTol);
            var tested = 0;
            for (var c1 = 0; c1 < candidates1.Count && tested < 4; c1++)
            {
                var j1 = candidates1[c1].Index;
                if (j1 == j0) continue;
                var d1 = Math.Sqrt(candidates1[c1].DistanceSquared);
                if (Math.Abs(d1 - d01) > distTol) continue;
                var t1 = tgtPts[j1];

                for (var c2 = 0; c2 < candidates2.Count && tested < 4; c2++)
                {
                    var j2 = candidates2[c2].Index;
                    if (j2 == j0 || j2 == j1) continue;
                    var d02Cand = Math.Sqrt(candidates2[c2].DistanceSquared);
                    if (Math.Abs(d02Cand - d02) > distTol) continue;
                    var d12Cand = Vec3d.Distance(t1, tgtPts[j2]);
                    if (Math.Abs(d12Cand - d12) > distTol) continue;

                    tested++;
                    sTri[0] = s0; sTri[1] = s1; sTri[2] = s2;
                    tTri[0] = t0; tTri[1] = t1; tTri[2] = tgtPts[j2];

                    var candidateTransform = SolveRigidTransformKabsch(sTri, tTri);
                    var score = ScoreTransform(srcPts, evalIndices, targetTree, candidateTransform, inlierThreshSq);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestTransform = candidateTransform;
                    }
                }
            }
        }

        return bestTransform;
    }

    private static List<double[]> GeneratePcaCandidates(PointCloud3D source, PointCloud3D target)
    {
        var (meanS, axesS) = ComputePcaFrame(source.Points);
        var (meanT, axesT) = ComputePcaFrame(target.Points);

        // 4 proper sign combinations (s0, s1, s0*s1) so det(R) = +1
        int[][] signs = [[1, 1, 1], [1, -1, -1], [-1, 1, -1], [-1, -1, 1]];
        var results = new List<double[]>(4);
        foreach (var s in signs)
        {
            var r = new double[3, 3];
            for (var row = 0; row < 3; row++)
            for (var col = 0; col < 3; col++)
            {
                r[row, col] =
                    s[0] * axesT[0].Component(row) * axesS[0].Component(col) +
                    s[1] * axesT[1].Component(row) * axesS[1].Component(col) +
                    s[2] * axesT[2].Component(row) * axesS[2].Component(col);
            }
            var tx = meanT.X - (r[0, 0] * meanS.X + r[0, 1] * meanS.Y + r[0, 2] * meanS.Z);
            var ty = meanT.Y - (r[1, 0] * meanS.X + r[1, 1] * meanS.Y + r[1, 2] * meanS.Z);
            var tz = meanT.Z - (r[2, 0] * meanS.X + r[2, 1] * meanS.Y + r[2, 2] * meanS.Z);
            results.Add(
            [
                r[0, 0], r[0, 1], r[0, 2], tx,
                r[1, 0], r[1, 1], r[1, 2], ty,
                r[2, 0], r[2, 1], r[2, 2], tz,
                0, 0, 0, 1
            ]);
        }
        return results;
    }

    private static (Vec3d Mean, Vec3d[] Axes) ComputePcaFrame(IReadOnlyList<Vec3d> pts)
    {
        var mean = Vec3d.Zero;
        for (var i = 0; i < pts.Count; i++) mean += pts[i];
        mean /= Math.Max(1, pts.Count);

        double cxx = 0, cxy = 0, cxz = 0, cyy = 0, cyz = 0, czz = 0;
        for (var i = 0; i < pts.Count; i++)
        {
            var d = pts[i] - mean;
            cxx += d.X * d.X; cxy += d.X * d.Y; cxz += d.X * d.Z;
            cyy += d.Y * d.Y; cyz += d.Y * d.Z; czz += d.Z * d.Z;
        }

        var a = new double[3, 3] { { cxx, cxy, cxz }, { cxy, cyy, cyz }, { cxz, cyz, czz } };
        var v = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        for (var iter = 0; iter < 30; iter++)
        {
            var p = 0; var q = 1; var maxVal = Math.Abs(a[0, 1]);
            if (Math.Abs(a[0, 2]) > maxVal) { p = 0; q = 2; maxVal = Math.Abs(a[0, 2]); }
            if (Math.Abs(a[1, 2]) > maxVal) { p = 1; q = 2; maxVal = Math.Abs(a[1, 2]); }
            if (maxVal < 1e-15) break;
            var tau = (a[q, q] - a[p, p]) / (2.0 * a[p, q]);
            var t = tau >= 0 ? 1.0 / (tau + Math.Sqrt(1 + tau * tau)) : -1.0 / (-tau + Math.Sqrt(1 + tau * tau));
            var c = 1.0 / Math.Sqrt(1 + t * t);
            var s = t * c;
            var app = a[p, p]; var aqq = a[q, q]; var apq = a[p, q];
            a[p, p] = app - t * apq; a[q, q] = aqq + t * apq; a[p, q] = a[q, p] = 0;
            for (var r = 0; r < 3; r++)
            {
                if (r == p || r == q) continue;
                var arp = a[r, p]; var arq = a[r, q];
                a[r, p] = a[p, r] = c * arp - s * arq;
                a[r, q] = a[q, r] = s * arp + c * arq;
            }
            for (var r = 0; r < 3; r++)
            {
                var vrp = v[r, p]; var vrq = v[r, q];
                v[r, p] = c * vrp - s * vrq;
                v[r, q] = s * vrp + c * vrq;
            }
        }

        int[] order = [0, 1, 2];
        Array.Sort(order, (i, j) => a[j, j].CompareTo(a[i, i]));
        var e0 = new Vec3d(v[0, order[0]], v[1, order[0]], v[2, order[0]]).Normalized();
        var e1 = new Vec3d(v[0, order[1]], v[1, order[1]], v[2, order[1]]).Normalized();
        var e2 = Vec3d.Cross(e0, e1).Normalized();
        return (mean, [e0, e1, e2]);
    }

    private static double ScoreTransform(
        IReadOnlyList<Vec3d> srcPts,
        List<int> evalIndices,
        KdTree3D targetTree,
        double[] transform,
        double inlierThreshSq)
    {
        double score = 0;
        for (var i = 0; i < evalIndices.Count; i++)
        {
            var p = srcPts[evalIndices[i]].TransformPoint(transform);
            var (_, d2) = targetTree.NearestNeighbor(p);
            if (d2 <= inlierThreshSq)
                score += 1.0 - 0.5 * (d2 / inlierThreshSq);
        }
        return score;
    }

    private static (double[] Transform, bool Converged, int Iterations) FineIcp(
        PointCloud3D source,
        KdTree3D targetTree,
        double[] initialTransform,
        RegistrationOptions options)
    {
        var current = (double[])initialTransform.Clone();
        var srcPts = source.Points;
        var n = srcPts.Count;
        var prevRmse = double.PositiveInfinity;
        var converged = false;
        var iterations = 0;
        var maxCorrDistSq = options.InlierThreshold > 0
            ? Math.Pow(Math.Max(options.InlierThreshold * 5.0, source.Bounds.Diagonal * 0.25), 2)
            : double.PositiveInfinity;

        var corrSrc = new List<Vec3d>(n);
        var corrTgt = new List<Vec3d>(n);

        for (var iter = 1; iter <= options.MaxIcpIterations; iter++)
        {
            iterations = iter;
            corrSrc.Clear();
            corrTgt.Clear();

            double sqSum = 0;
            for (var i = 0; i < n; i++)
            {
                var p = srcPts[i].TransformPoint(current);
                var (idx, d2) = targetTree.NearestNeighbor(p);
                if (idx >= 0 && d2 <= maxCorrDistSq)
                {
                    corrSrc.Add(p);
                    corrTgt.Add(targetTree.GetPoint(idx));
                    sqSum += d2;
                }
            }

            if (corrSrc.Count < 3)
                return (current, false, iterations);

            var rmse = Math.Sqrt(sqSum / corrSrc.Count);
            var delta = SolveRigidTransformKabsch(corrSrc, corrTgt);
            var next = Multiply4x4(delta, current);

            var rotDelta = RotationAngleFromDelta(delta);
            var transDelta = Math.Sqrt(delta[3] * delta[3] + delta[7] * delta[7] + delta[11] * delta[11]);
            current = next;

            if (Math.Abs(prevRmse - rmse) <= options.ConvergenceTolerance &&
                transDelta <= options.ConvergenceTolerance &&
                rotDelta <= options.ConvergenceTolerance)
            {
                converged = true;
                break;
            }
            prevRmse = rmse;
        }

        // If we reached max iterations with small RMSE, check final step
        if (!converged && prevRmse <= options.InlierThreshold * 0.5)
            converged = true;

        return (current, converged, iterations);
    }

    /// <summary>
    /// Solves the optimal rigid transform (R, t) minimizing sum ||R * s_i + t - t_i||^2
    /// using Horn's unit quaternion method (4x4 symmetric Jacobi eigensolver, guaranteed det(R)=+1).
    /// </summary>
    public static double[] SolveRigidTransformKabsch(IReadOnlyList<Vec3d> source, IReadOnlyList<Vec3d> target)
    {
        if (source.Count != target.Count)
            throw new ArgumentException("Source and target correspondence lists must have the same length.");
        if (source.Count < 3)
            return RegistrationResult.Identity4x4();

        var n = source.Count;
        var meanS = Vec3d.Zero;
        var meanT = Vec3d.Zero;
        for (var i = 0; i < n; i++)
        {
            meanS += source[i];
            meanT += target[i];
        }
        meanS /= n;
        meanT /= n;

        double sxx = 0, sxy = 0, sxz = 0;
        double syx = 0, syy = 0, syz = 0;
        double szx = 0, szy = 0, szz = 0;

        for (var i = 0; i < n; i++)
        {
            var a = source[i] - meanS;
            var b = target[i] - meanT;
            sxx += a.X * b.X; sxy += a.X * b.Y; sxz += a.X * b.Z;
            syx += a.Y * b.X; syy += a.Y * b.Y; syz += a.Y * b.Z;
            szx += a.Z * b.X; szy += a.Z * b.Y; szz += a.Z * b.Z;
        }

        // Horn's 4x4 symmetric matrix N
        var k = new double[4, 4]
        {
            { sxx + syy + szz, syz - szy,       szx - sxz,       sxy - syx },
            { syz - szy,       sxx - syy - szz, sxy + syx,       szx + sxz },
            { szx - sxz,       sxy + syx,      -sxx + syy - szz, syz + szy },
            { sxy - syx,       szx + sxz,       syz + szy,      -sxx - syy + szz }
        };

        var q = LargestEigenvector4x4(k);
        var w = q[0]; var x = q[1]; var y = q[2]; var z = q[3];

        var r00 = 1 - 2 * (y * y + z * z);
        var r01 = 2 * (x * y - z * w);
        var r02 = 2 * (x * z + y * w);
        var r10 = 2 * (x * y + z * w);
        var r11 = 1 - 2 * (x * x + z * z);
        var r12 = 2 * (y * z - x * w);
        var r20 = 2 * (x * z - y * w);
        var r21 = 2 * (y * z + x * w);
        var r22 = 1 - 2 * (x * x + y * y);

        var tx = meanT.X - (r00 * meanS.X + r01 * meanS.Y + r02 * meanS.Z);
        var ty = meanT.Y - (r10 * meanS.X + r11 * meanS.Y + r12 * meanS.Z);
        var tz = meanT.Z - (r20 * meanS.X + r21 * meanS.Y + r22 * meanS.Z);

        return
        [
            r00, r01, r02, tx,
            r10, r11, r12, ty,
            r20, r21, r22, tz,
            0,   0,   0,   1
        ];
    }

    private static double[] LargestEigenvector4x4(double[,] a)
    {
        var v = new double[4, 4]
        {
            { 1, 0, 0, 0 },
            { 0, 1, 0, 0 },
            { 0, 0, 1, 0 },
            { 0, 0, 0, 1 }
        };

        for (var iter = 0; iter < 40; iter++)
        {
            var p = 0;
            var q = 1;
            var maxVal = Math.Abs(a[0, 1]);
            for (var i = 0; i < 4; i++)
            for (var j = i + 1; j < 4; j++)
            {
                var abs = Math.Abs(a[i, j]);
                if (abs > maxVal) { maxVal = abs; p = i; q = j; }
            }
            if (maxVal < 1e-15) break;

            var app = a[p, p];
            var aqq = a[q, q];
            var apq = a[p, q];
            var tau = (aqq - app) / (2.0 * apq);
            var t = tau >= 0
                ? 1.0 / (tau + Math.Sqrt(1.0 + tau * tau))
                : -1.0 / (-tau + Math.Sqrt(1.0 + tau * tau));
            var c = 1.0 / Math.Sqrt(1.0 + t * t);
            var s = t * c;

            a[p, p] = app - t * apq;
            a[q, q] = aqq + t * apq;
            a[p, q] = 0;
            a[q, p] = 0;

            for (var r = 0; r < 4; r++)
            {
                if (r == p || r == q) continue;
                var arp = a[r, p];
                var arq = a[r, q];
                a[r, p] = a[p, r] = c * arp - s * arq;
                a[r, q] = a[q, r] = s * arp + c * arq;
            }

            for (var r = 0; r < 4; r++)
            {
                var vrp = v[r, p];
                var vrq = v[r, q];
                v[r, p] = c * vrp - s * vrq;
                v[r, q] = s * vrp + c * vrq;
            }
        }

        var maxCol = 0;
        for (var i = 1; i < 4; i++)
            if (a[i, i] > a[maxCol, maxCol]) maxCol = i;

        var res = new[] { v[0, maxCol], v[1, maxCol], v[2, maxCol], v[3, maxCol] };
        var norm = Math.Sqrt(res[0] * res[0] + res[1] * res[1] + res[2] * res[2] + res[3] * res[3]);
        if (norm < 1e-15) return [1, 0, 0, 0];
        for (var i = 0; i < 4; i++) res[i] /= norm;
        if (res[0] < 0) for (var i = 0; i < 4; i++) res[i] = -res[i];
        return res;
    }

    private static (double Rmse, double Mean, double Max, int Inliers, double InlierRatio) EvaluateAlignment(
        PointCloud3D source,
        KdTree3D targetTree,
        double inlierThreshold)
    {
        var pts = source.Points;
        if (pts.Count == 0) return (0, 0, 0, 0, 0);
        var threshSq = inlierThreshold * inlierThreshold;
        double sumSq = 0;
        double sum = 0;
        double max = 0;
        var inliers = 0;
        for (var i = 0; i < pts.Count; i++)
        {
            var (_, d2) = targetTree.NearestNeighbor(pts[i]);
            var d = Math.Sqrt(d2);
            sumSq += d2;
            sum += d;
            if (d > max) max = d;
            if (d2 <= threshSq) inliers++;
        }
        return (Math.Sqrt(sumSq / pts.Count), sum / pts.Count, max, inliers, (double)inliers / pts.Count);
    }

    private static double ComputeQualityScore(double rmse, double inlierRatio, bool converged, double inlierThreshold)
    {
        if (!double.IsFinite(rmse) || !double.IsFinite(inlierRatio)) return 0;
        var scale = Math.Max(1e-6, inlierThreshold);
        var rmseScore = Math.Exp(-rmse / scale);
        var raw = 0.6 * Math.Clamp(inlierRatio, 0, 1) + 0.4 * rmseScore;
        if (!converged) raw *= 0.5;
        return Math.Clamp(raw, 0, 1);
    }

    private static double[] Multiply4x4(double[] a, double[] b)
    {
        var result = RegistrationResult.Identity4x4();
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 3; c++)
                result[r * 4 + c] = a[r * 4] * b[c] + a[r * 4 + 1] * b[4 + c] + a[r * 4 + 2] * b[8 + c];
            result[r * 4 + 3] = a[r * 4] * b[3] + a[r * 4 + 1] * b[7] + a[r * 4 + 2] * b[11] + a[r * 4 + 3];
        }
        return result;
    }

    private static double RotationAngleFromDelta(double[] m)
        => Math.Acos(Math.Clamp((m[0] + m[5] + m[10] - 1.0) * 0.5, -1.0, 1.0));
}
