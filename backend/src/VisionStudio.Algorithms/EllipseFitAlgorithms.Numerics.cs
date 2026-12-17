using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

/// <summary>Numerics for <see cref="EllipseFitAlgorithms"/>: algebraic seeds, deterministic RANSAC, geometric IRLS and linear algebra.</summary>
public static partial class EllipseFitAlgorithms
{
    private static EllipseGeometry? FitAlgebraic(IReadOnlyList<VisionPoint2D> points, double[] weights, string method)
    {
        if (method == "none") return null;
        var conic = FitConic(points, weights, method);
        return conic is null ? null : ConicToEllipse(conic);
    }

    private static double[]? FitConic(IReadOnlyList<VisionPoint2D> points, double[] weights, string method)
    {
        var s1 = new double[3, 3]; var s2 = new double[3, 3]; var s3 = new double[3, 3];
        for (var i = 0; i < points.Count; i++)
        {
            var x = points[i].X; var y = points[i].Y; var w = weights[i];
            var d1 = new[] { x * x, x * y, y * y };
            var d2 = new[] { x, y, 1d };
            for (var a = 0; a < 3; a++)
            {
                for (var b = 0; b < 3; b++) s1[a, b] += w * d1[a] * d1[b];
                for (var b = 0; b < 3; b++) s2[a, b] += w * d1[a] * d2[b];
            }
            for (var a = 0; a < 3; a++) for (var b = 0; b < 3; b++) s3[a, b] += w * d2[a] * d2[b];
        }
        var invS3 = InvertMatrix(s3);
        if (invS3 is null) return null;
        var t = new double[3, 3];
        for (var a = 0; a < 3; a++)
            for (var b = 0; b < 3; b++)
                for (var k = 0; k < 3; k++) t[a, b] -= invS3[a, k] * s2[b, k];
        var m = new double[3, 3];
        for (var a = 0; a < 3; a++)
            for (var b = 0; b < 3; b++)
            {
                m[a, b] = s1[a, b];
                for (var k = 0; k < 3; k++) m[a, b] += s2[a, k] * t[k, b];
            }

        var candidates = new List<double[]>();
        if (method == "taubin")
        {
            candidates.AddRange(FitTaubinConics(m, t));
        }
        else
        {
            // Fitzgibbon constraint A+C=1. Write [A,B,C]=[0,0,1]+A[1,0,-1]+B[0,1,0]
            // and solve the 2x2 stationarity system of aᵀ M a directly.
            var u = new[] { 1d, 0, -1 }; var v = new[] { 0d, 1, 0 }; var e = new[] { 0d, 0, 1 };
            double Inner(double[] left, double[] right)
                => Enumerable.Range(0, 3).SelectMany(i => Enumerable.Range(0, 3).Select(j => left[i] * m[i, j] * right[j])).Sum();
            var system = new double[2, 2];
            system[0, 0] = Inner(u, u); system[0, 1] = Inner(u, v);
            system[1, 0] = Inner(v, u); system[1, 1] = Inner(v, v);
            var rightSide = new[] { -Inner(u, e), -Inner(v, e) };
            var solution = SolveLinear(system, rightSide);
            if (solution is not null)
                candidates.Add(ComposeConic(new[] { solution[0], solution[1], 1 - solution[0] }, t));
            // Fallback: the Taubin pencil is better conditioned for near-degenerate subsets.
            candidates.AddRange(FitTaubinConics(m, t));
        }
        double[]? best = null; var bestScore = double.PositiveInfinity;
        foreach (var conic in candidates)
        {
            var ellipse = ConicToEllipse(conic);
            if (ellipse is null || ellipse.SemiMajor <= 0 || ellipse.SemiMinor <= 0) continue;
            var score = 0d;
            for (var i = 0; i < points.Count; i++) score += weights[i] * ApproximateDistance(points[i], ellipse) * ApproximateDistance(points[i], ellipse);
            if (score < bestScore) { bestScore = score; best = conic; }
        }
        return best;
    }

    private static List<double[]> FitTaubinConics(double[,] m, double[,] t)
    {
        // Taubin constraint 4AC-B²=1: C1 = [[0,0,2],[0,-1,0],[2,0,0]], C1^-1 = [[0,0,.5],[0,-1,0],[.5,0,0]].
        var g = new double[3, 3];
        for (var b = 0; b < 3; b++)
        {
            g[0, b] = 0.5 * m[2, b];
            g[1, b] = -m[1, b];
            g[2, b] = 0.5 * m[0, b];
        }
        var candidates = new List<double[]>();
        foreach (var lambda in CubicRoots(-g[0, 0] - g[1, 1] - g[2, 2],
                     g[0, 0] * g[1, 1] + g[0, 0] * g[2, 2] + g[1, 1] * g[2, 2] - g[0, 1] * g[1, 0] - g[0, 2] * g[2, 0] - g[1, 2] * g[2, 1],
                     -(g[0, 0] * (g[1, 1] * g[2, 2] - g[1, 2] * g[2, 1])
                       - g[0, 1] * (g[1, 0] * g[2, 2] - g[1, 2] * g[2, 0])
                       + g[0, 2] * (g[1, 0] * g[2, 1] - g[1, 1] * g[2, 0]))))
        {
            var vector = EigenVector3(g, lambda);
            if (vector is null) continue;
            var conic = ComposeConic(vector, t);
            if (ConicToEllipse(conic) is { SemiMajor: > 0 }) candidates.Add(conic);
        }
        return candidates;
    }

    private static double[] ComposeConic(double[] vector, double[,] t)
    {
        var result = new double[6];
        result[0] = vector[0]; result[1] = vector[1]; result[2] = vector[2];
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++) result[3 + row] += t[row, column] * vector[column];
        return result;
    }

    private static EllipseGeometry? ConicToEllipse(double[] conic)
    {
        var scale = Math.Max(1e-300, conic.Take(5).Select(Math.Abs).Append(Math.Abs(conic[5])).Max());
        var a = conic[0] / scale; var b = conic[1] / scale; var c = conic[2] / scale;
        var d = conic[3] / scale; var e = conic[4] / scale; var f = conic[5] / scale;
        // The conic is homogeneous; normalize the sign so Q = [[A,B/2],[B/2,C]] is positive definite.
        if (a + c < 0) { a = -a; b = -b; c = -c; d = -d; e = -e; f = -f; }
        var determinant = 4 * a * c - b * b;
        if (determinant <= 1e-12) return null;
        var cx = (b * e - 2 * c * d) / determinant;
        var cy = (b * d - 2 * a * e) / determinant;
        var constant = f + (d * cx + e * cy) / 2;
        if (constant >= -1e-12) return null;
        var trace = a + c;
        var root = Math.Sqrt((a - c) * (a - c) + b * b);
        var lambdaMajor = (trace - root) / 2;
        if (lambdaMajor <= 1e-12) return null;
        var lambdaMinor = (trace + root) / 2;
        var semiMajor = Math.Sqrt(-constant / lambdaMajor);
        var semiMinor = Math.Sqrt(-constant / lambdaMinor);
        if (!double.IsFinite(semiMajor) || !double.IsFinite(semiMinor)) return null;
        double vx; double vy;
        if (Math.Abs(b) > 1e-14) { vx = b / 2; vy = lambdaMajor - a; }
        else if (a <= c) { vx = 1; vy = 0; }
        else { vx = 0; vy = 1; }
        var angle = Math.Atan2(vy, vx) * 180 / Math.PI;
        return new(cx, cy, semiMajor, semiMinor, angle);
    }

    private static (EllipseGeometry? Seed, int Iterations) Ransac(
        IReadOnlyList<VisionPoint2D> points, double[] weights, double threshold,
        EllipseFitOptions options, CancellationToken cancellationToken)
    {
        var order = Enumerable.Range(0, points.Count).OrderBy(i => points[i].X).ThenBy(i => points[i].Y).ToArray();
        var random = new Random(20261217); // deterministic across reversed input order
        var budget = Math.Clamp(options.RansacIterations, 1, 2000);
        EllipseGeometry? best = null;
        var bestInliers = -1; var bestResidual = double.PositiveInfinity; var used = 0;
        var enumerateAll = points.Count <= 12;
        var total = enumerateAll ? Combinations(order.Length, 5) : budget;
        for (var iteration = 0; iteration < total; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int[] sample;
            if (enumerateAll)
            {
                sample = NthCombination(order, 5, iteration)!;
            }
            else
            {
                var chosen = new HashSet<int>();
                while (chosen.Count < 5) chosen.Add(random.Next(order.Length));
                sample = chosen.Select(index => order[index]).ToArray();
            }
            var subset = sample.Select(index => points[index]).ToArray();
            var subsetWeights = sample.Select(index => weights[index]).ToArray();
            var candidate = FitAlgebraic(subset, subsetWeights, "fitzgibbon");
            if (candidate is null || !IsFinite(candidate)) continue;
            candidate = Canonicalize(candidate);
            // Points are normalized to RMS radius 1: a real ellipse seed must be of comparable size.
            if (candidate.SemiMajor > 5 || candidate.SemiMinor < 0.05 ||
                Math.Abs(candidate.CenterX) > 3 || Math.Abs(candidate.CenterY) > 3) continue;
            var inliers = 0; var residual = 0d;
            for (var i = 0; i < points.Count; i++)
            {
                var distance = ApproximateDistance(points[i], candidate);
                if (distance <= threshold) { inliers++; residual += weights[i] * distance; }
            }
            used++;
            if (inliers > bestInliers || (inliers == bestInliers && residual < bestResidual))
            {
                bestInliers = inliers; bestResidual = residual; best = candidate;
            }
            if (bestInliers >= points.Count * 0.95 && iteration >= 8) break;
        }
        return (best, used);
    }

    private static int Combinations(int n, int k)
    {
        if (k > n) return 0;
        var result = 1;
        for (var i = 1; i <= k; i++) { result *= n - k + i; result /= i; }
        return result;
    }

    private static int[]? NthCombination(int[] order, int k, int index)
    {
        if (index >= Combinations(order.Length, k)) return null;
        var result = new int[k];
        var start = 0;
        for (var position = 0; position < k; position++)
        {
            for (var candidate = start; candidate < order.Length; candidate++)
            {
                var remaining = order.Length - candidate - 1;
                var needed = k - position - 1;
                var count = needed > remaining ? 0 : Combinations(remaining, needed);
                if (index >= count) { index -= count; continue; }
                result[position] = order[candidate]; start = candidate + 1; break;
            }
        }
        return result;
    }

    private static EllipseGeometry? Refine(
        IReadOnlyList<VisionPoint2D> points, double[] weights, EllipseGeometry initial,
        double threshold, string loss, int maxIterations, out int iterations)
    {
        iterations = 0;
        var parameters = new[]
        {
            initial.CenterX, initial.CenterY,
            Math.Log(Math.Max(MinimumAxis, initial.SemiMajor)), Math.Log(Math.Max(MinimumAxis, initial.SemiMinor)),
            initial.AngleDeg * Math.PI / 180
        };
        var baseline = new double[points.Count];
        for (var i = 0; i < points.Count; i++) baseline[i] = ApproximateDistance(points[i], initial);
        var mad = Median(baseline.Select(Math.Abs).ToArray());
        var sigma = 1.4826 * Median(baseline.Select(value => Math.Abs(value - mad)).ToArray());
        var scaleK = threshold > 0 ? threshold : Math.Max(0.005, sigma * (loss == "tukey" ? 4.685 : 1.345));
        var lambda = 1e-3;
        var previous = Cost(points, weights, parameters, scaleK, loss);
        for (var iteration = 0; iteration < Math.Clamp(maxIterations, 1, 1000); iteration++)
        {
            var normal = new double[5, 5]; var gradient = new double[5];
            for (var i = 0; i < points.Count; i++)
            {
                var (residual, jacobian) = ResidualAndJacobian(points[i], parameters);
                var weight = RobustWeight(residual, scaleK, loss) * weights[i];
                for (var a = 0; a < 5; a++)
                {
                    gradient[a] += weight * jacobian[a] * residual;
                    for (var b = 0; b < 5; b++) normal[a, b] += weight * jacobian[a] * jacobian[b];
                }
            }
            var damped = (double[,])normal.Clone();
            for (var a = 0; a < 5; a++) damped[a, a] *= 1 + lambda;
            var step = SolveLinear(damped, gradient.Select(value => -value).ToArray());
            if (step is null) break;
            step[0] = Math.Clamp(step[0], -50, 50);
            step[1] = Math.Clamp(step[1], -50, 50);
            step[2] = Math.Clamp(step[2], -0.5, 0.5);
            step[3] = Math.Clamp(step[3], -0.5, 0.5);
            step[4] = Math.Clamp(step[4], -0.35, 0.35);
            var trial = parameters.Select((value, index) => value + step[index]).ToArray();
            // Keep the search inside the data's normalized neighbourhood; short-arc seeds otherwise
            // escape to a huge ellipse with a smaller algebraic cost but no geometric support.
            if (Math.Exp(trial[2]) > 5 || Math.Exp(trial[3]) < 0.02 ||
                Math.Abs(trial[0]) > 5 || Math.Abs(trial[1]) > 5)
            {
                lambda *= 10;
                if (lambda > 1e9) break;
                continue;
            }
            var cost = Cost(points, weights, trial, scaleK, loss);
            if (double.IsFinite(cost) && cost < previous)
            {
                parameters = trial; previous = cost; iterations = iteration + 1;
                lambda = Math.Max(1e-9, lambda / 3);
            }
            else
            {
                lambda *= 10;
                if (lambda > 1e9) break;
            }
        }
        var candidate = new EllipseGeometry(parameters[0], parameters[1], Math.Exp(parameters[2]), Math.Exp(parameters[3]), parameters[4] * 180 / Math.PI);
        return IsFinite(candidate) ? Canonicalize(candidate) : null;
    }

    private static double RobustWeight(double residual, double k, string loss)
    {
        var absolute = Math.Abs(residual);
        if (absolute < 1e-12) return 1;
        return loss switch
        {
            "tukey" => absolute >= k ? 0 : Math.Pow(1 - (absolute / k) * (absolute / k), 2),
            "none" => 1,
            _ => absolute <= k ? 1 : k / absolute
        };
    }

    private static double Cost(IReadOnlyList<VisionPoint2D> points, double[] weights, double[] parameters, double k, string loss)
    {
        var total = 0d;
        for (var i = 0; i < points.Count; i++)
        {
            var (residual, _) = ResidualAndJacobian(points[i], parameters);
            var absolute = Math.Abs(residual);
            var rho = loss switch
            {
                "tukey" => absolute >= k ? k * k / 6 : k * k / 6 * (1 - Math.Pow(1 - (absolute / k) * (absolute / k), 3)),
                "none" => 0.5 * residual * residual,
                _ => absolute <= k ? 0.5 * residual * residual : k * (absolute - 0.5 * k)
            };
            total += weights[i] * rho;
        }
        return total;
    }

    private static (double Residual, double[] Jacobian) ResidualAndJacobian(VisionPoint2D point, double[] parameters)
    {
        var cos = Math.Cos(parameters[4]); var sin = Math.Sin(parameters[4]);
        var dx = point.X - parameters[0]; var dy = point.Y - parameters[1];
        var x = dx * cos + dy * sin; var y = -dx * sin + dy * cos;
        var a = Math.Exp(parameters[2]); var b = Math.Exp(parameters[3]);
        var ux = x * cos / (a * a) - y * sin / (b * b);
        var uy = x * sin / (a * a) + y * cos / (b * b);
        var g = Math.Max(1e-9, Math.Sqrt(ux * ux + uy * uy));
        var residual = (x * x / (a * a) + y * y / (b * b) - 1) / (2 * g);
        return (residual, new[]
        {
            -ux / g, -uy / g, -x * x / (a * a) / g, -y * y / (b * b) / g,
            x * y * (1 / (a * a) - 1 / (b * b)) / g
        });
    }

    private static double ApproximateDistance(VisionPoint2D point, EllipseGeometry ellipse)
    {
        var parameters = new[]
        {
            ellipse.CenterX, ellipse.CenterY, Math.Log(Math.Max(MinimumAxis, ellipse.SemiMajor)),
            Math.Log(Math.Max(MinimumAxis, ellipse.SemiMinor)), ellipse.AngleDeg * Math.PI / 180
        };
        return Math.Abs(ResidualAndJacobian(point, parameters).Residual);
    }

    /// <summary>Newton iteration for the true nearest point, used for reported residuals and quality gates.</summary>
    internal static double ExactDistance(VisionPoint2D point, EllipseGeometry ellipse)
    {
        var radians = ellipse.AngleDeg * Math.PI / 180;
        var dx = point.X - ellipse.CenterX; var dy = point.Y - ellipse.CenterY;
        var x = dx * Math.Cos(radians) + dy * Math.Sin(radians);
        var y = -dx * Math.Sin(radians) + dy * Math.Cos(radians);
        var a = Math.Max(MinimumAxis, ellipse.SemiMajor); var b = Math.Max(MinimumAxis, ellipse.SemiMinor);
        var theta = Math.Atan2(y / b, x / a);
        for (var iteration = 0; iteration < 12; iteration++)
        {
            var cos = Math.Cos(theta); var sin = Math.Sin(theta);
            var ex = a * cos - x; var ey = b * sin - y;
            var f = ex * -a * sin + ey * b * cos;
            var derivative = a * a * sin * sin + b * b * cos * cos - ex * a * cos - ey * b * sin;
            if (Math.Abs(derivative) < 1e-15) break;
            var next = theta - f / derivative;
            if (!double.IsFinite(next)) break;
            if (Math.Abs(next - theta) < 1e-12) { theta = next; break; }
            theta = next;
        }
        return double.Hypot(a * Math.Cos(theta) - x, b * Math.Sin(theta) - y);
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        return copy.Length % 2 == 1 ? copy[copy.Length / 2] : (copy[copy.Length / 2 - 1] + copy[copy.Length / 2]) / 2;
    }

    private static double[]? SolveLinear(double[,] input, double[] right)
    {
        var size = right.Length;
        var a = new double[size, size + 1];
        for (var i = 0; i < size; i++)
        {
            for (var j = 0; j < size; j++) a[i, j] = input[i, j];
            a[i, size] = right[i];
        }
        for (var column = 0; column < size; column++)
        {
            var pivot = column;
            for (var row = column + 1; row < size; row++) if (Math.Abs(a[row, column]) > Math.Abs(a[pivot, column])) pivot = row;
            if (Math.Abs(a[pivot, column]) < 1e-14) return null;
            if (pivot != column) for (var j = column; j <= size; j++) (a[column, j], a[pivot, j]) = (a[pivot, j], a[column, j]);
            for (var row = column + 1; row < size; row++)
            {
                var factor = a[row, column] / a[column, column];
                if (factor == 0) continue;
                for (var j = column; j <= size; j++) a[row, j] -= factor * a[column, j];
            }
        }
        var solution = new double[size];
        for (var row = size - 1; row >= 0; row--)
        {
            var value = a[row, size];
            for (var j = row + 1; j < size; j++) value -= a[row, j] * solution[j];
            solution[row] = value / a[row, row];
        }
        return solution.All(double.IsFinite) ? solution : null;
    }

    private static double[,]? InvertMatrix(double[,] input)
    {
        var size = input.GetLength(0);
        var inverse = new double[size, size];
        for (var column = 0; column < size; column++)
        {
            var basis = new double[size]; basis[column] = 1;
            var solution = SolveLinear(input, basis);
            if (solution is null) return null;
            for (var row = 0; row < size; row++) inverse[row, column] = solution[row];
        }
        return inverse;
    }

    private static (double[] Values, double[,] Vectors) JacobiEigen3(double[,] source)
    {
        var a = (double[,])source.Clone();
        var vectors = new double[3, 3];
        for (var i = 0; i < 3; i++) vectors[i, i] = 1;
        for (var sweep = 0; sweep < 40; sweep++)
        {
            var largest = 0d;
            for (var i = 0; i < 3; i++) for (var j = i + 1; j < 3; j++) largest = Math.Max(largest, Math.Abs(a[i, j]));
            if (largest < 1e-15) break;
            for (var p = 0; p < 2; p++)
                for (var q = p + 1; q < 3; q++)
                {
                    if (Math.Abs(a[p, q]) < 1e-16) continue;
                    var theta = (a[q, q] - a[p, p]) / (2 * a[p, q]);
                    var t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(1 + theta * theta));
                    if (theta == 0) t = 1;
                    var c = 1 / Math.Sqrt(1 + t * t); var s = t * c;
                    for (var k = 0; k < 3; k++)
                    {
                        if (k == p || k == q) continue;
                        var akp = a[k, p]; var akq = a[k, q];
                        a[k, p] = c * akp - s * akq; a[p, k] = a[k, p];
                        a[k, q] = s * akp + c * akq; a[q, k] = a[k, q];
                    }
                    var app = a[p, p]; var aqq = a[q, q]; var apq = a[p, q];
                    a[p, p] = c * c * app - 2 * s * c * apq + s * s * aqq;
                    a[q, q] = s * s * app + 2 * s * c * apq + c * c * aqq;
                    a[p, q] = 0; a[q, p] = 0;
                    for (var k = 0; k < 3; k++)
                    {
                        var vkp = vectors[k, p]; var vkq = vectors[k, q];
                        vectors[k, p] = c * vkp - s * vkq;
                        vectors[k, q] = s * vkp + c * vkq;
                    }
                }
        }
        return (new[] { a[0, 0], a[1, 1], a[2, 2] }, vectors);
    }

    private static double[] CubicRoots(double a, double b, double c)
    {
        var p = b - a * a / 3;
        var q = 2 * a * a * a / 27 - a * b / 3 + c;
        var discriminant = q * q / 4 + p * p * p / 27;
        if (p < 0 && discriminant <= 0)
        {
            var radius = 2 * Math.Sqrt(-p / 3);
            var argument = Math.Clamp((3 * q / (2 * p)) * Math.Sqrt(-3 / p), -1, 1);
            var phi = Math.Acos(argument) / 3;
            return Enumerable.Range(0, 3).Select(k => radius * Math.Cos(phi - 2 * Math.PI * k / 3) - a / 3).ToArray();
        }
        var root = Math.Sqrt(Math.Max(0, discriminant));
        return new[] { Math.Cbrt(-q / 2 + root) + Math.Cbrt(-q / 2 - root) - a / 3 };
    }

    private static double[]? EigenVector3(double[,] matrix, double lambda)
    {
        var m = new double[3, 3];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++) m[i, j] = matrix[i, j] - (i == j ? lambda : 0);
        double[]? best = null; var bestNorm = 0d;
        var pairs = new[] { (0, 1), (0, 2), (1, 2) };
        foreach (var (first, second) in pairs)
        {
            var vector = new[]
            {
                m[first, 1] * m[second, 2] - m[first, 2] * m[second, 1],
                m[first, 2] * m[second, 0] - m[first, 0] * m[second, 2],
                m[first, 0] * m[second, 1] - m[first, 1] * m[second, 0]
            };
            var norm = Math.Sqrt(vector.Sum(value => value * value));
            if (norm > bestNorm && norm > 1e-12) { bestNorm = norm; best = vector; }
        }
        if (best is null) return null;
        return best.Select(value => value / bestNorm).ToArray();
    }
}
