using System.Diagnostics;

namespace VisionStudio.Algorithms;

/// <summary>
/// Deterministic, unit-agnostic robust line fitting methods (TLS/Huber/Tukey/RANSAC/Theil-Sen)
/// with optional point weights, covariance-based uncertainty and geometric conditioning metrics.
/// All thresholds are expressed in the caller's coordinate/residual unit; nothing here assumes pixels.
/// </summary>
public static class LineFittingMethods
{
    public sealed record Options(
        string Method = "tukey",
        double SeedThreshold = 2,
        double[]? Weights = null,
        int MaxIterations = 0,
        double RansacConfidence = 0.99,
        int RandomSeed = 0,
        double HuberK = 1.345,
        double TukeyC = 4.685);

    public sealed record Result(
        VisionLine2D Line,
        double CenterX, double CenterY, double DirectionX, double DirectionY,
        double RmsError, double MaxError, int MaxResidualIndex,
        int InlierCount, int PointCount,
        bool[] InlierMask, double[] Residuals, double InlierLimit,
        string Method, int Iterations, double ElapsedMs,
        double AngleStdDevDeg, double LineOffsetStdDev, double DirectionStdDevRad, double PositionStdDev,
        double Confidence, double EffectivePointCount, double SupportSpan, double SupportMaxGap,
        double NormalSpread, double ConditionNumber,
        double Sigma, double OffsetVariance, double SlopeVariance, double OffsetSlopeCovariance,
        double[] NormalizedWeights);

    public static string NormalizeMethod(string? method)
    {
        var value = (method ?? "tukey").Trim().ToLowerInvariant();
        return value switch
        {
            "" or "tukey" => "tukey",
            "ols" or "ordinary" or "ordinaryleastsquares" or "ordinary-least-squares" => "ols",
            "tls" or "least-squares" or "leastsquares" => "tls",
            "huber" => "huber",
            "ransac" => "ransac",
            "theilsen" or "theil-sen" or "theil_sen" => "theilSen",
            _ => throw new InvalidOperationException(
                $"measure.fitLine fitMethod '{method}' must be ols, tls, huber, tukey, ransac or theilSen.")
        };
    }

    /// <summary>
    /// Estimates a scale-aware seed/residual threshold from point-coordinate noise (MAD of a
    /// Theil-Sen prefit). Returns null when the points are exactly collinear so callers can keep
    /// their legacy fallback threshold unchanged.
    /// </summary>
    public static double? EstimateResidualThreshold(IReadOnlyList<VisionPoint2D> points, CancellationToken cancellationToken = default)
    {
        if (points.Count < 3) return null;
        try
        {
            var options = new Options(Method: "theilSen", MaxIterations: 4000);
            var fit = FitCore(points, options, cancellationToken, out var weights, out _, out _);
            var residuals = Residuals(points, fit.Cx, fit.Cy, fit.Ux, fit.Uy, cancellationToken);
            var sigma = 1.4826 * Median(residuals);
            if (!(sigma > 0) || !double.IsFinite(sigma)) return null;
            var projections = new double[points.Count];
            for (var i = 0; i < points.Count; i++)
                projections[i] = (points[i].X - fit.Cx) * fit.Ux + (points[i].Y - fit.Cy) * fit.Uy;
            var span = projections.Max() - projections.Min();
            if (!(span > 0) || !double.IsFinite(span)) return null;
            var threshold = 3 * sigma;
            threshold = Math.Max(threshold, 1e-6 * span);
            threshold = Math.Min(threshold, 0.25 * span);
            return double.IsFinite(threshold) && threshold > 0 ? threshold : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static bool TryFit(
        IReadOnlyList<VisionPoint2D> points,
        Options options,
        out Result? result,
        out string failureReason,
        out bool isDegenerate,
        CancellationToken cancellationToken = default)
    {
        result = null;
        isDegenerate = false;
        if (points is null || points.Count < 2)
        {
            failureReason = "insufficient-points";
            return false;
        }
        for (var i = 0; i < points.Count; i++)
        {
            if (!double.IsFinite(points[i].X) || !double.IsFinite(points[i].Y))
            {
                failureReason = "non-finite-points";
                isDegenerate = true;
                return false;
            }
        }
        try
        {
            result = Fit(points, options, cancellationToken);
            failureReason = "ok";
            return true;
        }
        catch (InvalidOperationException ex)
        {
            isDegenerate = true;
            failureReason = ex.Message.Contains("coincide", StringComparison.OrdinalIgnoreCase)
                ? "coincident-points"
                : ex.Message.Contains("two points", StringComparison.OrdinalIgnoreCase)
                    ? "insufficient-points"
                    : "degenerate-line";
            if (failureReason == "insufficient-points") isDegenerate = false;
            return false;
        }
    }

    public static Result Fit(IReadOnlyList<VisionPoint2D> points, Options options, CancellationToken cancellationToken = default)
    {
        if (points.Count < 2) throw new InvalidOperationException("A line fit requires at least two points.");
        for (var i = 0; i < points.Count; i++)
        {
            if (!double.IsFinite(points[i].X) || !double.IsFinite(points[i].Y))
                throw new InvalidOperationException("Fit points must have finite coordinates.");
        }
        var method = NormalizeMethod(options.Method);
        var stopwatch = Stopwatch.StartNew();
        var core = FitCore(points, options with { Method = method }, cancellationToken, out var weights, out var limit, out var iterations);
        var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
        return BuildResult(points, weights, core.Cx, core.Cy, core.Ux, core.Uy, limit, method, iterations, elapsedMs, null, null, cancellationToken);
    }

    private static (double Cx, double Cy, double Ux, double Uy) FitCore(
        IReadOnlyList<VisionPoint2D> points, Options options, CancellationToken cancellationToken,
        out double[] weights, out double inlierLimit, out int iterations)
    {
        var method = NormalizeMethod(options.Method);
        weights = NormalizeWeights(options.Weights, points.Count);
        var threshold = double.IsFinite(options.SeedThreshold) && options.SeedThreshold > 0 ? options.SeedThreshold : 2;
        switch (method)
        {
            case "ols":
            {
                var fit = WeightedOls(points, weights);
                var residuals = Residuals(points, fit.Cx, fit.Cy, fit.Ux, fit.Uy, cancellationToken);
                var (limit, _) = MadLimit(residuals, 2, NumericalFloor(points));
                iterations = 1;
                inlierLimit = limit;
                return fit;
            }
            case "tls":
            {
                var all = Enumerable.Range(0, points.Count).ToArray();
                var fit = WeightedTls(points, weights, all);
                var residuals = Residuals(points, fit.Cx, fit.Cy, fit.Ux, fit.Uy, cancellationToken);
                var (limit, _) = MadLimit(residuals, 2, NumericalFloor(points));
                iterations = 1;
                inlierLimit = limit;
                return fit;
            }
            case "huber":
            case "tukey":
                return FitIirls(points, weights, options, method, threshold, cancellationToken, out inlierLimit, out iterations);
            case "ransac":
                return FitRansac(points, weights, options, threshold, cancellationToken, out inlierLimit, out iterations);
            case "theilSen":
                return FitTheilSen(points, weights, options, cancellationToken, out inlierLimit, out iterations);
            default:
                throw new InvalidOperationException($"Unsupported fitMethod '{method}'.");
        }
    }

    private static (double Cx, double Cy, double Ux, double Uy) FitIirls(
        IReadOnlyList<VisionPoint2D> points, double[] weights, Options options, string method, double threshold,
        CancellationToken cancellationToken, out double inlierLimit, out int iterations)
    {
        var n = points.Count;
        var (seedIndices, seedIterations) = PairConsensusSeed(points, weights, threshold, cancellationToken);
        iterations = seedIterations;
        var fit = WeightedTls(points, weights, seedIndices);
        var robustWeights = Enumerable.Repeat(1d, n).ToArray();
        var maxIterations = options.MaxIterations > 0 ? options.MaxIterations : 50;
        var huberK = double.IsFinite(options.HuberK) && options.HuberK > 0 ? options.HuberK : 1.345;
        var tukeyC = double.IsFinite(options.TukeyC) && options.TukeyC > 0 ? options.TukeyC : 4.685;
        for (var iteration = 0; iteration < maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var residuals = Residuals(points, fit.Cx, fit.Cy, fit.Ux, fit.Uy, cancellationToken);
            var sigma = 1.4826 * Median(residuals);
            if (!(sigma > 0) || !double.IsFinite(sigma)) break;
            var cutoff = (method == "huber" ? huberK : tukeyC) * sigma;
            if (!(cutoff > 1e-15) || !double.IsFinite(cutoff)) break;
            var changed = false;
            var combined = new double[n];
            var positive = 0;
            for (var i = 0; i < n; i++)
            {
                var residual = residuals[i];
                double weight;
                if (method == "huber")
                    weight = residual <= cutoff ? 1 : cutoff / Math.Max(residual, 1e-300);
                else
                {
                    var u = residual / cutoff;
                    weight = u < 1 ? (1 - u * u) * (1 - u * u) : 0;
                }
                if (Math.Abs(weight - robustWeights[i]) > 1e-9) changed = true;
                robustWeights[i] = weight;
                combined[i] = weights[i] * weight;
                if (combined[i] > 0) positive++;
            }
            if (positive < 2) break;
            var next = WeightedTls(points, combined, null);
            var angleChange = Math.Abs(next.Ux * fit.Uy - next.Uy * fit.Ux);
            fit = next;
            iterations++;
            if (!changed && angleChange < 1e-12) break;
        }
        var finalResiduals = Residuals(points, fit.Cx, fit.Cy, fit.Ux, fit.Uy, cancellationToken);
        var (limit, _) = MadLimit(finalResiduals, 2, NumericalFloor(points));
        inlierLimit = limit;
        return fit;
    }

    private static (double Cx, double Cy, double Ux, double Uy) FitRansac(
        IReadOnlyList<VisionPoint2D> points, double[] weights, Options options, double threshold,
        CancellationToken cancellationToken, out double inlierLimit, out int iterations)
    {
        var n = points.Count;
        var maxIterations = options.MaxIterations > 0 ? options.MaxIterations : (n <= 120 ? 512 : 1024);
        var confidence = options.RansacConfidence is > 0 and < 1 ? options.RansacConfidence : 0.99;
        var state = options.RandomSeed != 0 ? unchecked((uint)options.RandomSeed) : 0x9E3779B9u;
        int Next(int bound)
        {
            state = unchecked(state * 1664525u + 1013904223u);
            return (int)(state % (uint)bound);
        }
        var bestMask = new bool[n];
        var bestCount = -1;
        var bestScore = double.MaxValue;
        var bestCx = 0d; var bestCy = 0d; var bestUx = 1d; var bestUy = 0d;
        var evaluationScale = Math.Max(1, Math.Max(1, points.Max(p => Math.Abs(p.X)) + points.Max(p => Math.Abs(p.Y))));
        var epsilon = 1e-12 * evaluationScale;
        var iterationCount = 0;
        void EvaluatePair(int i, int j)
        {
            var dx = points[j].X - points[i].X;
            var dy = points[j].Y - points[i].Y;
            var length = double.Hypot(dx, dy);
            if (!(length > epsilon) || !double.IsFinite(length)) return;
            var ux = dx / length; var uy = dy / length;
            var count = 0;
            var score = 0d;
            for (var k = 0; k < n; k++)
            {
                var residual = Math.Abs(-(points[k].X - points[i].X) * uy + (points[k].Y - points[i].Y) * ux);
                if (residual <= threshold) count++;
                var capped = Math.Min(residual, threshold);
                score += weights[k] * capped * capped;
            }
            if (count > bestCount || count == bestCount && score < bestScore)
            {
                bestCount = count;
                bestScore = score;
                bestCx = points[i].X; bestCy = points[i].Y; bestUx = ux; bestUy = uy;
                for (var k = 0; k < n; k++)
                    bestMask[k] = Math.Abs(-(points[k].X - points[i].X) * uy + (points[k].Y - points[i].Y) * ux) <= threshold;
            }
        }
        bool ShouldStop()
        {
            if (bestCount < 2) return false;
            var w = (double)bestCount / n;
            if (w >= 1) return true;
            if (iterationCount < 16) return false;
            var denominator = Math.Log(1 - w * w);
            if (!(denominator < 0)) return false;
            var needed = Math.Log(1 - confidence) / denominator;
            return iterationCount >= needed;
        }
        if (n <= 40)
        {
            for (var i = 0; i < n - 1 && iterationCount < maxIterations; i++)
            {
                for (var j = i + 1; j < n && iterationCount < maxIterations; j++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    iterationCount++;
                    EvaluatePair(i, j);
                    if (ShouldStop()) break;
                }
                if (ShouldStop()) break;
            }
        }
        else
        {
            while (iterationCount < maxIterations)
            {
                if ((iterationCount & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                iterationCount++;
                var i = Next(n); var j = Next(n);
                if (i == j) continue;
                EvaluatePair(i, j);
                if (ShouldStop()) break;
            }
        }
        iterations = iterationCount;
        if (bestCount < 2)
        {
            var all = Enumerable.Range(0, n).ToArray();
            var fallback = WeightedTls(points, weights, all);
            var fallbackResiduals = Residuals(points, fallback.Cx, fallback.Cy, fallback.Ux, fallback.Uy, cancellationToken);
            var (limit, _) = MadLimit(fallbackResiduals, 2, NumericalFloor(points));
            inlierLimit = limit;
            return fallback;
        }
        var indices = Enumerable.Range(0, n).Where(i => bestMask[i]).ToArray();
        if (indices.Length < 2) indices = Enumerable.Range(0, n).ToArray();
        var fit = WeightedTls(points, weights, indices);
        inlierLimit = threshold;
        return fit;
    }

    private static (double Cx, double Cy, double Ux, double Uy) FitTheilSen(
        IReadOnlyList<VisionPoint2D> points, double[] weights, Options options,
        CancellationToken cancellationToken, out double inlierLimit, out int iterations)
    {
        var n = points.Count;
        (double Cx, double Cy, double Ux, double Uy) reference;
        try { reference = WeightedTls(points, weights, null); }
        catch (InvalidOperationException)
        {
            var cx0 = points.Average(p => p.X);
            var cy0 = points.Average(p => p.Y);
            reference = (cx0, cy0, 1d, 0d);
        }
        var ux = reference.Ux; var uy = reference.Uy;
        var nx = -uy; var ny = ux;
        var t = new double[n];
        var r = new double[n];
        for (var i = 0; i < n; i++)
        {
            var px = points[i].X - reference.Cx;
            var py = points[i].Y - reference.Cy;
            t[i] = px * ux + py * uy;
            r[i] = px * nx + py * ny;
        }
        var span = t.Max() - t.Min();
        var epsilon = Math.Max(1e-12, 1e-9 * span);
        var totalPairs = (long)n * (n - 1) / 2;
        var budgetLong = options.MaxIterations > 0 ? (long)options.MaxIterations : (n <= 200 ? totalPairs : 20000);
        var budget = (int)Math.Min(budgetLong, int.MaxValue);
        var slopes = new List<double>((int)Math.Min(budgetLong, 20000));
        iterations = 0;
        if (n <= 200)
        {
            for (var a = 0; a < n - 1 && iterations < budget; a++)
            {
                for (var b = a + 1; b < n && iterations < budget; b++)
                {
                    if ((iterations & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    iterations++;
                    var dt = t[b] - t[a];
                    if (Math.Abs(dt) <= epsilon) continue;
                    slopes.Add((r[b] - r[a]) / dt);
                }
            }
        }
        else
        {
            var state = options.RandomSeed != 0 ? unchecked((uint)options.RandomSeed) : 0x9E3779B9u;
            int Next(int bound)
            {
                state = unchecked(state * 1664525u + 1013904223u);
                return (int)(state % (uint)bound);
            }
            while (iterations < budget)
            {
                if ((iterations & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                iterations++;
                var a = Next(n); var b = Next(n);
                if (a == b) continue;
                var dt = t[b] - t[a];
                if (Math.Abs(dt) <= epsilon) continue;
                slopes.Add((r[b] - r[a]) / dt);
            }
        }
        double cx, cy, wux, wuy;
        if (slopes.Count == 0)
        {
            var fallback = WeightedTls(points, weights, null);
            cx = fallback.Cx; cy = fallback.Cy; wux = fallback.Ux; wuy = fallback.Uy;
        }
        else
        {
            slopes.Sort();
            var slope = MedianSorted(slopes);
            var intercepts = new double[n];
            for (var i = 0; i < n; i++) intercepts[i] = r[i] - slope * t[i];
            Array.Sort(intercepts);
            var intercept = MedianSorted(intercepts);
            cx = reference.Cx + intercept * nx;
            cy = reference.Cy + intercept * ny;
            wux = ux + slope * nx;
            wuy = uy + slope * ny;
            var length = double.Hypot(wux, wuy);
            if (!(length > 1e-15) || !double.IsFinite(length))
            {
                wux = ux; wuy = uy;
            }
            else { wux /= length; wuy /= length; }
        }
        var residuals = Residuals(points, cx, cy, wux, wuy, cancellationToken);
        var (limit, _) = MadLimit(residuals, 2, NumericalFloor(points));
        var inlierIndices = Enumerable.Range(0, n).Where(i => residuals[i] <= limit).ToArray();
        if (inlierIndices.Length >= 2)
        {
            var refined = WeightedTls(points, weights, inlierIndices);
            cx = refined.Cx; cy = refined.Cy; wux = refined.Ux; wuy = refined.Uy;
            var refinedResiduals = Residuals(points, cx, cy, wux, wuy, cancellationToken);
            (limit, _) = MadLimit(refinedResiduals, 2, NumericalFloor(points));
        }
        inlierLimit = limit;
        return (cx, cy, wux, wuy);
    }

    private static (int[] Indices, int Iterations) PairConsensusSeed(
        IReadOnlyList<VisionPoint2D> points, double[] weights, double threshold, CancellationToken cancellationToken)
    {
        var n = points.Count;
        if (n < 3) return (Enumerable.Range(0, n).ToArray(), 0);
        var candidateCount = n <= 120 ? n : n > 1000 ? 60 : 120;
        var candidates = n <= 120
            ? Enumerable.Range(0, n).ToArray()
            : Enumerable.Range(0, candidateCount).Select(i => i * n / candidateCount).ToArray();
        var evaluation = n <= 500
            ? Enumerable.Range(0, n).ToArray()
            : Enumerable.Range(0, 500).Select(i => i * n / 500).ToArray();
        var bestCount = 0;
        var bestScore = double.MaxValue;
        var bestOrigin = points[0];
        var bestUx = 0d; var bestUy = 0d;
        var iterations = 0;
        for (var i = 0; i < candidates.Length; i++)
        {
            for (var j = i + 1; j < candidates.Length; j++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                iterations++;
                var dx = points[candidates[j]].X - points[candidates[i]].X;
                var dy = points[candidates[j]].Y - points[candidates[i]].Y;
                var length = double.Hypot(dx, dy);
                if (!(length > 1e-12) || !double.IsFinite(length)) continue;
                dx /= length; dy /= length;
                var count = 0;
                var score = 0d;
                for (var k = 0; k < evaluation.Length; k++)
                {
                    var index = evaluation[k];
                    var residual = Math.Abs(-(points[index].X - points[candidates[i]].X) * dy + (points[index].Y - points[candidates[i]].Y) * dx);
                    if (residual <= threshold) count++;
                    var capped = Math.Min(residual, threshold);
                    score += weights[index] * capped * capped;
                }
                if (count > bestCount || count == bestCount && score < bestScore)
                {
                    bestCount = count;
                    bestScore = score;
                    bestOrigin = points[candidates[i]];
                    bestUx = dx; bestUy = dy;
                }
            }
        }
        if (bestCount < 2) return (Enumerable.Range(0, n).ToArray(), iterations);
        var inliers = new List<int>(bestCount);
        for (var i = 0; i < n; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var residual = Math.Abs(-(points[i].X - bestOrigin.X) * bestUy + (points[i].Y - bestOrigin.Y) * bestUx);
            if (residual <= threshold) inliers.Add(i);
        }
        return inliers.Count >= 2 ? (inliers.ToArray(), iterations) : (Enumerable.Range(0, n).ToArray(), iterations);
    }

    public static Result BuildResult(
        IReadOnlyList<VisionPoint2D> points, double[]? weights, double cx, double cy, double ux, double uy,
        double inlierLimit, string method, int iterations, double elapsedMs, bool[]? fixedMask = null,
        VisionLine2D? fixedLine = null, CancellationToken cancellationToken = default)
    {
        var n = points.Count;
        var normalizedWeights = NormalizeWeights(weights, n);
        var residuals = new double[n];
        var signed = new double[n];
        for (var i = 0; i < n; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var value = -(points[i].X - cx) * uy + (points[i].Y - cy) * ux;
            if (!double.IsFinite(value))
                throw new InvalidOperationException("Fit residuals exceed the finite numeric range; adjust coordinates or units.");
            signed[i] = value;
            residuals[i] = Math.Abs(value);
        }
        var mask = fixedMask is { Length: > 0 } && fixedMask.Length == n
            ? fixedMask.ToArray()
            : residuals.Select(r => r <= inlierLimit).ToArray();
        if (mask.Count(flag => flag) < 2)
        {
            var order = Enumerable.Range(0, n).OrderBy(i => residuals[i]).ToArray();
            inlierLimit = residuals[order[Math.Min(1, n - 1)]];
            mask = residuals.Select(r => r <= inlierLimit).ToArray();
        }
        var inlierIndices = Enumerable.Range(0, n).Where(i => mask[i]).ToArray();
        var inlierCount = inlierIndices.Length;
        double sumSquares = 0, maxError = 0;
        var maxResidualIndex = 0;
        for (var i = 0; i < n; i++)
        {
            if (residuals[i] > residuals[maxResidualIndex]) maxResidualIndex = i;
            if (!mask[i]) continue;
            sumSquares += residuals[i] * residuals[i];
            if (residuals[i] > maxError) maxError = residuals[i];
        }
        var rms = Math.Sqrt(sumSquares / inlierCount);
        var projections = new double[inlierCount];
        for (var k = 0; k < inlierCount; k++)
        {
            var point = points[inlierIndices[k]];
            projections[k] = (point.X - cx) * ux + (point.Y - cy) * uy;
        }
        var tMin = projections.Min();
        var tMax = projections.Max();
        var supportSpan = tMax - tMin;
        var coordinateScale = Math.Max(1, Math.Max(Math.Max(Math.Abs(cx), Math.Abs(cy)),
            points.Max(p => Math.Max(Math.Abs(p.X), Math.Abs(p.Y)))));
        if (!(supportSpan > 1e-12 * coordinateScale) || !double.IsFinite(supportSpan))
            throw new InvalidOperationException("A line fit is degenerate: supporting points coincide along the fitted line.");
        VisionLine2D line;
        if (fixedLine is { } existing)
            line = existing;
        else
        {
            var start = new VisionPoint2D(cx + ux * tMin, cy + uy * tMin);
            var end = new VisionPoint2D(cx + ux * tMax, cy + uy * tMax);
            line = start.X < end.X || start.X == end.X && start.Y <= end.Y ? new VisionLine2D(start, end) : new VisionLine2D(end, start);
        }
        var sortedProjections = projections.OrderBy(value => value).ToArray();
        var supportMaxGap = 0d;
        for (var i = 1; i < sortedProjections.Length; i++)
            supportMaxGap = Math.Max(supportMaxGap, sortedProjections[i] - sortedProjections[i - 1]);
        var meanSigned = 0d;
        for (var k = 0; k < inlierCount; k++) meanSigned += signed[inlierIndices[k]];
        meanSigned /= inlierCount;
        var normalVariance = 0d;
        for (var k = 0; k < inlierCount; k++)
        {
            var delta = signed[inlierIndices[k]] - meanSigned;
            normalVariance += delta * delta;
        }
        var normalSpread = Math.Sqrt(normalVariance / inlierCount);

        double weightSum = 0, weightProjectionSum = 0, weightSquareSum = 0;
        for (var k = 0; k < inlierCount; k++)
        {
            var w = normalizedWeights[inlierIndices[k]];
            var projection = projections[k];
            weightSum += w;
            weightProjectionSum += w * projection;
            weightSquareSum += w * w;
        }
        var effectivePointCount = weightSquareSum > 0 ? weightSum * weightSum / weightSquareSum : inlierCount;
        var meanProjection = weightSum > 0 ? weightProjectionSum / weightSum : 0;
        double s0 = 0, s1 = 0, s2 = 0, weightedResidualSquare = 0;
        for (var k = 0; k < inlierCount; k++)
        {
            var index = inlierIndices[k];
            var w = normalizedWeights[index];
            var dt = projections[k] - meanProjection;
            s0 += w;
            s1 += w * dt;
            s2 += w * dt * dt;
            weightedResidualSquare += w * signed[index] * signed[index];
        }
        var degreesOfFreedom = Math.Max(1.0, effectivePointCount - 2.0);
        var sigmaSquared = weightedResidualSquare / degreesOfFreedom;
        var sigma = Math.Sqrt(Math.Max(0, sigmaSquared));
        var determinant = s0 * s2 - s1 * s1;
        double offsetVariance = 0, slopeVariance = 0, offsetSlopeCovariance = 0;
        double angleStdDevDeg = 0, lineOffsetStdDev = 0, directionStdDevRad = 0, positionStdDev = 0;
        if (determinant > 1e-18 * Math.Max(1, s0 * s2))
        {
            offsetVariance = sigmaSquared * s2 / determinant;
            slopeVariance = sigmaSquared * s0 / determinant;
            offsetSlopeCovariance = -sigmaSquared * s1 / determinant;
            lineOffsetStdDev = Math.Sqrt(Math.Max(0, offsetVariance));
            directionStdDevRad = Math.Sqrt(Math.Max(0, slopeVariance));
            angleStdDevDeg = directionStdDevRad * 180.0 / Math.PI;
            var midpointOffset = (tMin + tMax) / 2 - meanProjection;
            var positionVariance = offsetVariance + 2 * midpointOffset * offsetSlopeCovariance + midpointOffset * midpointOffset * slopeVariance;
            positionStdDev = Math.Sqrt(Math.Max(0, positionVariance));
        }
        double a = 0, b = 0, c = 0;
        for (var k = 0; k < inlierCount; k++)
        {
            var w = normalizedWeights[inlierIndices[k]];
            var normalizedProjection = (projections[k] - meanProjection) / supportSpan;
            a += w;
            b += w * normalizedProjection;
            c += w * normalizedProjection * normalizedProjection;
        }
        var trace = a + c;
        var discriminant = Math.Sqrt(Math.Max(0, ((a - c) / 2) * ((a - c) / 2) + b * b));
        var lambdaMax = trace / 2 + discriminant;
        var lambdaMin = trace / 2 - discriminant;
        var conditionNumber = lambdaMin > 1e-18 * Math.Max(1, lambdaMax) && lambdaMax > 0
            ? Math.Sqrt(lambdaMax / lambdaMin)
            : 1e12;
        var inlierRatio = (double)inlierCount / n;
        var residualQuality = Math.Exp(-rms / Math.Max(inlierLimit, 1e-12));
        var angularQuality = Math.Exp(-angleStdDevDeg / 5.0);
        var confidence = Math.Clamp(inlierRatio * residualQuality * angularQuality, 0, 1);
        if (!double.IsFinite(confidence)) confidence = 0;
        return new Result(
            line, cx, cy, ux, uy,
            rms, maxError, maxResidualIndex,
            inlierCount, n,
            mask, residuals, inlierLimit,
            method, iterations, elapsedMs,
            angleStdDevDeg, lineOffsetStdDev, directionStdDevRad, positionStdDev,
            confidence, effectivePointCount, supportSpan, supportMaxGap,
            normalSpread, conditionNumber,
            sigma, offsetVariance, slopeVariance, offsetSlopeCovariance,
            normalizedWeights);
    }

    public static double[] NormalizeWeights(double[]? weights, int count)
    {
        if (weights is null)
        {
            var ones = new double[count];
            Array.Fill(ones, 1d);
            return ones;
        }
        if (weights.Length != count)
            throw new InvalidOperationException($"measure.fitLine weights count {weights.Length} must match point count {count}.");
        var sum = 0d;
        for (var i = 0; i < count; i++)
        {
            if (!double.IsFinite(weights[i]) || weights[i] <= 0)
                throw new InvalidOperationException("measure.fitLine weights must be finite and > 0.");
            sum += weights[i];
        }
        if (!(sum > 0) || !double.IsFinite(sum))
            throw new InvalidOperationException("measure.fitLine weights must have a finite positive sum.");
        var mean = sum / count;
        var normalized = new double[count];
        for (var i = 0; i < count; i++) normalized[i] = weights[i] / mean;
        return normalized;
    }

    private static (double Cx, double Cy, double Ux, double Uy) WeightedTls(
        IReadOnlyList<VisionPoint2D> points, double[] weights, int[]? indices)
    {
        double total = 0, cx = 0, cy = 0;
        if (indices is null)
        {
            for (var i = 0; i < points.Count; i++)
            {
                var w = weights[i];
                if (w <= 0) continue;
                total += w; cx += points[i].X * w; cy += points[i].Y * w;
            }
        }
        else
        {
            for (var k = 0; k < indices.Length; k++)
            {
                var i = indices[k];
                var w = weights[i];
                if (w <= 0) continue;
                total += w; cx += points[i].X * w; cy += points[i].Y * w;
            }
        }
        if (!(total > 1e-12) || !double.IsFinite(total))
            throw new InvalidOperationException("A line cannot be fit when all supporting points coincide or have zero weight.");
        cx /= total; cy /= total;
        double sxx = 0, syy = 0, sxy = 0;
        if (indices is null)
        {
            for (var i = 0; i < points.Count; i++)
            {
                var w = weights[i];
                if (w <= 0) continue;
                var ex = points[i].X - cx; var ey = points[i].Y - cy;
                sxx += w * ex * ex; syy += w * ey * ey; sxy += w * ex * ey;
            }
        }
        else
        {
            for (var k = 0; k < indices.Length; k++)
            {
                var i = indices[k];
                var w = weights[i];
                if (w <= 0) continue;
                var ex = points[i].X - cx; var ey = points[i].Y - cy;
                sxx += w * ex * ex; syy += w * ey * ey; sxy += w * ex * ey;
            }
        }
        var lambda1 = (sxx + syy) / 2 + Math.Sqrt(Math.Pow((sxx - syy) / 2, 2) + sxy * sxy);
        if (!(lambda1 > 1e-18) || !double.IsFinite(lambda1))
            throw new InvalidOperationException("A line cannot be fit when all points coincide.");
        double ux, uy;
        if (Math.Abs(sxy) < 1e-18)
        {
            if (sxx >= syy) { ux = 1; uy = 0; }
            else { ux = 0; uy = 1; }
        }
        else
        {
            var x = lambda1 - syy;
            var y = sxy;
            var length = double.Hypot(x, y);
            if (!(length > 1e-18) || !double.IsFinite(length)) { ux = 1; uy = 0; }
            else { ux = x / length; uy = y / length; }
        }
        return (cx, cy, ux, uy);
    }

    /// <summary>
    /// 普通最小二乘（OLS）：最小化单一坐标方向的平方残差。按方差主轴自动选择 y 对 x
    /// 或 x 对 y 回归，因此水平线与垂直线都不会因斜率除零或无限大而失稳；返回拟合直线的
    /// 加权质心与单位方向，后续残差/不确定度仍按垂直距离统一计算。
    /// </summary>
    private static (double Cx, double Cy, double Ux, double Uy) WeightedOls(
        IReadOnlyList<VisionPoint2D> points, double[] weights)
    {
        double total = 0, cx = 0, cy = 0;
        for (var i = 0; i < points.Count; i++)
        {
            var w = weights[i];
            if (w <= 0) continue;
            total += w;
            cx += points[i].X * w;
            cy += points[i].Y * w;
        }
        if (!(total > 1e-12) || !double.IsFinite(total))
            throw new InvalidOperationException("A line cannot be fit when all supporting points coincide or have zero weight.");
        cx /= total;
        cy /= total;
        double sxx = 0, syy = 0, sxy = 0;
        for (var i = 0; i < points.Count; i++)
        {
            var w = weights[i];
            if (w <= 0) continue;
            var ex = points[i].X - cx;
            var ey = points[i].Y - cy;
            sxx += w * ex * ex;
            syy += w * ey * ey;
            sxy += w * ex * ey;
        }
        double ux, uy;
        if (sxx >= syy)
        {
            if (!(sxx > 1e-18) || !double.IsFinite(sxx))
                throw new InvalidOperationException("A line cannot be fit when all points coincide.");
            // 以 x 为自变量、y 为因变量：y = a·x + b 的普通最小二乘。
            ux = 1;
            uy = sxy / sxx;
        }
        else
        {
            if (!(syy > 1e-18) || !double.IsFinite(syy))
                throw new InvalidOperationException("A line cannot be fit when all points coincide.");
            // 垂直/近垂直分布改用 x 对 y 回归，避免斜率无限大把方向算丢。
            ux = sxy / syy;
            uy = 1;
        }
        var length = double.Hypot(ux, uy);
        if (!(length > 1e-12) || !double.IsFinite(length))
            throw new InvalidOperationException("A line cannot be fit when all points coincide.");
        return (cx, cy, ux / length, uy / length);
    }

    private static double[] Residuals(IReadOnlyList<VisionPoint2D> points, double cx, double cy, double ux, double uy,
        CancellationToken cancellationToken)
    {
        var residuals = new double[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var residual = Math.Abs(-(points[i].X - cx) * uy + (points[i].Y - cy) * ux);
            if (!double.IsFinite(residual) || residual < 0)
                throw new InvalidOperationException("Fit residuals exceed the finite numeric range; adjust coordinates or units.");
            residuals[i] = residual;
        }
        return residuals;
    }

    private static (double Limit, double Sigma) MadLimit(double[] residuals, int minimumCount, double numericalFloor)
    {
        var sorted = residuals.OrderBy(value => value).ToArray();
        var median = MedianSorted(sorted);
        var deviations = residuals.Select(value => Math.Abs(value - median)).OrderBy(value => value).ToArray();
        var sigma = 1.4826 * MedianSorted(deviations);
        var limit = 3 * sigma;
        if (!double.IsFinite(limit)) limit = double.MaxValue;
        limit = Math.Max(limit, sorted[Math.Min(minimumCount - 1, sorted.Length - 1)]);
        limit = Math.Max(limit, numericalFloor);
        return (limit, sigma);
    }

    /// <summary>
    /// Relative numerical floor for MAD residual limits: exactly collinear points can still
    /// produce ~1e-13 residuals after rotation/scaling, and a zero-scale MAD must not drop
    /// those endpoints from the support set.
    /// </summary>
    private static double NumericalFloor(IReadOnlyList<VisionPoint2D> points)
    {
        var scale = points.Count == 0 ? 1 : points.Max(p => Math.Max(Math.Abs(p.X), Math.Abs(p.Y)));
        return 1e-12 * Math.Max(1, scale);
    }

    private static double Median(double[] values) => MedianSorted(values.OrderBy(value => value).ToArray());

    private static double MedianSorted(IReadOnlyList<double> sorted)
        => sorted.Count % 2 == 1 ? sorted[sorted.Count / 2]
            : sorted[sorted.Count / 2 - 1] + (sorted[sorted.Count / 2] - sorted[sorted.Count / 2 - 1]) / 2;
}
