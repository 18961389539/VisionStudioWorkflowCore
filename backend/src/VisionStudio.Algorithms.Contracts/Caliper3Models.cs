using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace VisionStudio.Algorithms;

/// <summary>Caliper 3.0 edge localization models: parabolic, gradient centroid, Gaussian gradient fit,
/// ESF/erf fit, sigmoid fit and adaptive model selection.</summary>
internal static class Caliper3Models
{
    internal sealed record EdgeModelFit(
        bool Success, double Position, double Strength, double RmsResidual, double Sigma,
        string Model, string Reason);

    private static readonly string[] AdaptiveCandidates = ["parabolic", "gaussian", "esf", "sigmoid", "centroid"];

    public static bool IsManagedModel(string model)
        => model is "centroid" or "gaussian" or "sigmoid" or "adaptive" or "auto";

    public static EdgeModelFit RefineIndex(string model, double[] profile, double positionIndex,
        CancellationToken cancellationToken = default, int windowRadius = 8)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = (model ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "parabolic" => FitParabolic(profile, positionIndex, cancellationToken, windowRadius),
            "centroid" => FitCentroid(profile, positionIndex, cancellationToken, windowRadius),
            "gaussian" => FitGaussian(profile, positionIndex, cancellationToken, windowRadius),
            "esf" or "erf" => FitSigmoidFamily(profile, positionIndex, "esf", cancellationToken, windowRadius),
            "sigmoid" or "logistic" => FitSigmoidFamily(profile, positionIndex, "sigmoid", cancellationToken, windowRadius),
            "adaptive" or "auto" => FitAdaptive(profile, positionIndex, cancellationToken, windowRadius),
            _ => Fail("unsupported-model", positionIndex)
        };
    }

    private static EdgeModelFit Fail(string reason, double position) =>
        new(false, position, 0, double.NaN, 0, "unknown", reason);

    private static (int Start, int End) Window(double[] profile, double position, int radius)
    {
        if (profile.Length < 4 || !double.IsFinite(position)) return (0, -1);
        var center = Math.Clamp((int)Math.Round(position), 0, profile.Length - 1);
        if (!double.IsFinite(profile[center]))
        {
            var found = -1;
            for (var distance = 1; distance < profile.Length / 2; distance++)
            {
                if (center - distance >= 0 && double.IsFinite(profile[center - distance])) { found = center - distance; break; }
                if (center + distance < profile.Length && double.IsFinite(profile[center + distance])) { found = center + distance; break; }
            }
            if (found < 0) return (0, -1);
            center = found;
        }
        var start = center;
        while (start > 0 && center - start < radius && double.IsFinite(profile[start - 1])) start--;
        var end = center;
        while (end < profile.Length - 1 && end - center < radius && double.IsFinite(profile[end + 1])) end++;
        return (start, end);
    }

    private static double Contrast(double[] profile, int start, int end)
    {
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        for (var i = start; i <= end; i++)
        {
            var value = profile[i];
            if (!double.IsFinite(value)) continue;
            if (value < min) min = value;
            if (value > max) max = value;
        }
        return double.IsFinite(min) && double.IsFinite(max) ? Math.Max(0, max - min) : 0;
    }

    private static EdgeModelFit FitCentroid(double[] profile, double position, CancellationToken token, int radius)
    {
        radius = Math.Clamp(radius, 3, 12);
        var (start, end) = Window(profile, position, radius);
        if (end - start < 4) return Fail("window-too-short", position);
        double weighted = 0, weightSum = 0;
        for (var i = start; i < end; i++)
        {
            if ((i & 63) == 0) token.ThrowIfCancellationRequested();
            var g = Math.Abs(profile[i + 1] - profile[i]);
            if (!double.IsFinite(g)) continue;
            weighted += (i + 0.5) * g;
            weightSum += g;
        }
        if (weightSum < 1e-9) return Fail("zero-gradient", position);
        var centroid = weighted / weightSum;
        var strength = Contrast(profile, start, end);
        var rms = GradientNoise(profile, start, end, centroid);
        return new EdgeModelFit(true, centroid, strength, rms, 0.5, "centroid", "ok");
    }

    private static EdgeModelFit FitParabolic(double[] profile, double position, CancellationToken token, int radius)
    {
        radius = Math.Clamp(radius, 3, 10);
        var (start, end) = Window(profile, position, radius);
        if (end - start < 4) return Fail("window-too-short", position);
        var center = (int)Math.Round(position);
        var bestIndex = -1; double bestAbs = -1;
        var searchRadius = Math.Max(2, Math.Min(3, radius));
        var searchStart = Math.Max(start, center - searchRadius);
        var searchEnd = Math.Min(end - 1, center + searchRadius);
        for (var i = searchStart; i <= searchEnd; i++)
        {
            token.ThrowIfCancellationRequested();
            var g = Math.Abs(profile[i + 1] - profile[i]);
            if (!double.IsFinite(g) || g <= bestAbs) continue;
            bestAbs = g; bestIndex = i;
        }
        if (bestIndex < 1 || bestIndex + 2 >= profile.Length) return Fail("gradient-peak-not-found", position);
        var gLeft = profile[bestIndex] - profile[bestIndex - 1];
        var gCenter = profile[bestIndex + 1] - profile[bestIndex];
        var gRight = profile[bestIndex + 2] - profile[bestIndex + 1];
        var denominator = gLeft - 2 * gCenter + gRight;
        var offset = Math.Abs(denominator) > 1e-12
            ? Math.Clamp(0.5 * (gLeft - gRight) / denominator, -0.5, 0.5)
            : 0;
        var refined = bestIndex + 0.5 + offset;
        // Residual of a 5-sample quadratic fit around the gradient peak (intensity-scale compatible).
        double sum = 0; var used = 0;
        var xs = new List<double>(5);
        var ys = new List<double>(5);
        for (var i = Math.Max(start, bestIndex - 2); i <= Math.Min(end - 1, bestIndex + 2); i++)
        {
            var g = profile[i + 1] - profile[i];
            if (!double.IsFinite(g)) continue;
            xs.Add(i - bestIndex); ys.Add(g);
        }
        if (xs.Count >= 3)
        {
            var coeff = FitQuadratic(xs, ys);
            if (coeff is not null)
            {
                for (var i = 0; i < xs.Count; i++)
                {
                    var residual = ys[i] - (coeff[0] + coeff[1] * xs[i] + coeff[2] * xs[i] * xs[i]);
                    sum += residual * residual; used++;
                }
            }
        }
        var rms = used > 0 ? Math.Sqrt(sum / used) : 0;
        return new EdgeModelFit(true, refined, Contrast(profile, start, end), rms, 0.5, "parabolic", "ok");
    }

    private static double[]? FitQuadratic(List<double> xs, List<double> ys)
    {
        double s0 = xs.Count, s1 = 0, s2 = 0, s3 = 0, s4 = 0, t0 = 0, t1 = 0, t2 = 0;
        for (var i = 0; i < xs.Count; i++)
        {
            var x = xs[i]; var y = ys[i];
            var x2 = x * x; var x3 = x2 * x; var x4 = x3 * x;
            s1 += x; s2 += x2; s3 += x3; s4 += x4;
            t0 += y; t1 += x * y; t2 += x2 * y;
        }
        var m = new[,] { { s4, s3, s2 }, { s3, s2, s1 }, { s2, s1, s0 } };
        var rhs = new[] { t2, t1, t0 };
        if (!TrySolve(m, rhs, 3, out var solution)) return null;
        return [solution[2], solution[1], solution[0]];
    }

    private static double GradientNoise(double[] profile, int start, int end, double centroid)
    {
        var gradients = new List<double>();
        for (var i = start; i < end; i++)
        {
            if (Math.Abs(i + 0.5 - centroid) <= 1.0) continue;
            var g = profile[i + 1] - profile[i];
            if (double.IsFinite(g)) gradients.Add(g);
        }
        if (gradients.Count == 0) return 0;
        gradients.Sort();
        var median = gradients[gradients.Count / 2];
        var deviations = gradients.Select(value => Math.Abs(value - median)).Order().ToArray();
        return 1.4826 * deviations[deviations.Length / 2];
    }
    private static EdgeModelFit FitGaussian(double[] profile, double position, CancellationToken token, int radius)
    {
        radius = Math.Clamp(radius, 5, 14);
        var (start, end) = Window(profile, position, radius);
        if (end - start < 6) return Fail("window-too-short", position);
        var xs = new List<double>();
        var ys = new List<double>();
        double maxGradient = 0;
        for (var i = start; i < end; i++)
        {
            if ((i & 31) == 0) token.ThrowIfCancellationRequested();
            var a = profile[i]; var b = profile[i + 1];
            if (!double.IsFinite(a) || !double.IsFinite(b)) continue;
            var g = Math.Abs(b - a);
            xs.Add(i + 0.5 - position);
            ys.Add(g);
            if (g > maxGradient) maxGradient = g;
        }
        if (xs.Count < 6 || maxGradient < 1e-9) return Fail("gradient-too-weak", position);
        var baseline = Math.Min(ys[0], ys[^1]);
        var amplitude = Math.Max(1e-6, maxGradient - baseline);
        var initial = new[] { amplitude, baseline, 0d, 1.0 };
        var lower = new[] { -1e9, -1e9, -radius - 2d, 0.12 };
        var upper = new[] { 1e9, 1e9, radius + 2d, 8.0 };
        var fitted = FitLm(xs, ys, initial, lower, upper,
            (x, p) => p[0] * Math.Exp(-(x - p[2]) * (x - p[2]) / (2 * p[3] * p[3])) + p[1], 80, token);
        if (!fitted.Success) return Fail(fitted.Reason, position);
        var p = fitted.Parameters;
        var sigma = p[3];
        if (!double.IsFinite(sigma) || sigma is < 0.12 or > 8.0) return Fail("sigma-out-of-range", position);
        return new EdgeModelFit(true, position + p[2], Contrast(profile, start, end), fitted.Rms, sigma, "gaussian", "ok");
    }

    private static EdgeModelFit FitSigmoidFamily(double[] profile, double position, string model,
        CancellationToken token, int radius)
    {
        radius = Math.Clamp(radius, 5, 14);
        var (start, end) = Window(profile, position, radius);
        if (end - start < 6) return Fail("window-too-short", position);
        var xs = new List<double>();
        var ys = new List<double>();
        for (var i = start; i <= end; i++)
        {
            if ((i & 31) == 0) token.ThrowIfCancellationRequested();
            if (!double.IsFinite(profile[i])) continue;
            xs.Add(i - position);
            ys.Add(profile[i]);
        }
        if (xs.Count < 6) return Fail("window-too-short", position);
        var side = Math.Min(3, xs.Count / 3);
        var first = Enumerable.Range(0, side).Average(i => ys[i]);
        var last = Enumerable.Range(ys.Count - side, side).Average(i => ys[i]);
        if (Math.Abs(last - first) < 1e-6) return Fail("contrast-too-low", position);
        var initial = new[] { first, last - first, 0d, 1.0 };
        var lower = new[] { -1e9, -1e9, -radius - 2d, 0.08 };
        var upper = new[] { 1e9, 1e9, radius + 2d, 12.0 };
        var fitted = FitLm(xs, ys, initial, lower, upper,
            (x, p) => model == "esf"
                ? p[0] + p[1] * 0.5 * (1 + Erf((x - p[2]) / (Math.Sqrt(2) * p[3])))
                : p[0] + p[1] / (1 + Math.Exp(-Math.Clamp((x - p[2]) / p[3], -60, 60))),
            80, token);
        if (!fitted.Success) return Fail(fitted.Reason, position);
        var parameters = fitted.Parameters;
        var sigma = parameters[3];
        if (!double.IsFinite(sigma) || sigma is < 0.08 or > 12.0) return Fail("sigma-out-of-range", position);
        if (!double.IsFinite(parameters[2]) || Math.Abs(parameters[2]) > radius + 2.5) return Fail("position-out-of-window", position);
        return new EdgeModelFit(true, position + parameters[2], Math.Abs(parameters[1]), fitted.Rms, sigma, model, "ok");
    }

    private static EdgeModelFit FitAdaptive(double[] profile, double position, CancellationToken token, int radius)
    {
        EdgeModelFit? best = null;
        var bestScore = double.PositiveInfinity;
        foreach (var candidate in AdaptiveCandidates)
        {
            token.ThrowIfCancellationRequested();
            var fit = candidate switch
            {
                "parabolic" => FitParabolic(profile, position, token, radius),
                "centroid" => FitCentroid(profile, position, token, radius),
                "gaussian" => FitGaussian(profile, position, token, radius),
                "esf" => FitSigmoidFamily(profile, position, "esf", token, radius),
                _ => FitSigmoidFamily(profile, position, "sigmoid", token, radius)
            };
            if (!fit.Success || !double.IsFinite(fit.Position) || !double.IsFinite(fit.RmsResidual)) continue;
            var score = fit.RmsResidual / Math.Max(1.0, Math.Abs(fit.Strength));
            if (score < bestScore)
            {
                bestScore = score;
                best = fit;
            }
        }
        return best ?? Fail("all-models-failed", position);
    }

    private sealed record LmResult(bool Success, double[] Parameters, double Rms, string Reason);

    private static LmResult FitLm(IReadOnlyList<double> xs, IReadOnlyList<double> ys, double[] initial,
        double[] lower, double[] upper, Func<double, double[], double> model, int maxIterations, CancellationToken token)
    {
        var count = xs.Count;
        var dimension = initial.Length;
        if (count < dimension + 1) return new(false, initial, double.NaN, "insufficient-samples");
        var parameters = new double[dimension];
        for (var i = 0; i < dimension; i++) parameters[i] = Math.Clamp(initial[i], lower[i], upper[i]);
        double Cost(double[] p)
        {
            double sum = 0;
            for (var i = 0; i < count; i++)
            {
                var predicted = model(xs[i], p);
                if (!double.IsFinite(predicted)) return double.PositiveInfinity;
                var residual = ys[i] - predicted;
                sum += residual * residual;
            }
            return sum;
        }
        var cost = Cost(parameters);
        if (!double.IsFinite(cost)) return new(false, parameters, double.NaN, "non-finite-cost");
        var lambda = 1e-3;
        var jacobian = new double[count, dimension];
        for (var iteration = 0; iteration < maxIterations; iteration++)
        {
            token.ThrowIfCancellationRequested();
            for (var i = 0; i < count; i++)
            {
                var expected = model(xs[i], parameters);
                for (var j = 0; j < dimension; j++)
                {
                    var step = 1e-5 * Math.Max(1.0, Math.Abs(parameters[j]));
                    var probe = (double[])parameters.Clone();
                    var direction = parameters[j] + step <= upper[j] ? 1 : -1;
                    probe[j] = Math.Clamp(parameters[j] + direction * step, lower[j], upper[j]);
                    var delta = probe[j] - parameters[j];
                    if (Math.Abs(delta) < 1e-12) { jacobian[i, j] = 0; continue; }
                    jacobian[i, j] = (model(xs[i], probe) - expected) / delta;
                }
            }
            var normal = new double[dimension, dimension];
            var rhs = new double[dimension];
            for (var i = 0; i < count; i++)
            {
                var residual = ys[i] - model(xs[i], parameters);
                for (var a = 0; a < dimension; a++)
                {
                    var ja = jacobian[i, a];
                    rhs[a] += ja * residual;
                    for (var b = a; b < dimension; b++)
                        normal[a, b] += ja * jacobian[i, b];
                }
            }
            for (var a = 0; a < dimension; a++)
                for (var b = 0; b < a; b++) normal[a, b] = normal[b, a];
            for (var a = 0; a < dimension; a++)
                normal[a, a] += lambda * Math.Max(1.0, normal[a, a]);
            if (!TrySolve(normal, rhs, dimension, out var stepVector))
            {
                lambda *= 10;
                if (lambda > 1e10) break;
                continue;
            }
            var candidate = new double[dimension];
            for (var a = 0; a < dimension; a++)
                candidate[a] = Math.Clamp(parameters[a] + stepVector[a], lower[a], upper[a]);
            var newCost = Cost(candidate);
            if (newCost <= cost)
            {
                var improvement = cost - newCost;
                var stepNorm = 0d;
                for (var a = 0; a < dimension; a++) stepNorm = Math.Max(stepNorm, Math.Abs(candidate[a] - parameters[a]));
                parameters = candidate;
                cost = newCost;
                lambda = Math.Max(1e-7, lambda * 0.3);
                if (stepNorm < 1e-6 && improvement < 1e-9 * Math.Max(1.0, cost))
                    return new(true, parameters, Math.Sqrt(Math.Max(0, cost) / count), "ok");
            }
            else
            {
                lambda *= 10;
                if (lambda > 1e10) break;
            }
        }
        return double.IsFinite(cost)
            ? new(true, parameters, Math.Sqrt(Math.Max(0, cost) / count), "ok")
            : new(false, parameters, double.NaN, "did-not-converge");
    }

    private static bool TrySolve(double[,] matrix, double[] vector, int size, out double[] solution)
    {
        var a = (double[,])matrix.Clone();
        var b = (double[])vector.Clone();
        return GaussianSolve(a, b, size, out solution);
    }

    private static bool GaussianSolve(double[,] a, double[] b, int size, out double[] solution)
    {
        solution = new double[size];
        for (var col = 0; col < size; col++)
        {
            var pivot = col;
            for (var row = col + 1; row < size; row++)
                if (Math.Abs(a[row, col]) > Math.Abs(a[pivot, col])) pivot = row;
            if (Math.Abs(a[pivot, col]) < 1e-14) return false;
            if (pivot != col)
            {
                for (var c = 0; c < size; c++) (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                (b[col], b[pivot]) = (b[pivot], b[col]);
            }
            var diagonal = a[col, col];
            for (var row = col + 1; row < size; row++)
            {
                var factor = a[row, col] / diagonal;
                if (factor == 0) continue;
                for (var c = col; c < size; c++) a[row, c] -= factor * a[col, c];
                b[row] -= factor * b[col];
            }
        }
        for (var row = size - 1; row >= 0; row--)
        {
            var sum = b[row];
            for (var c = row + 1; c < size; c++) sum -= a[row, c] * solution[c];
            solution[row] = sum / a[row, row];
        }
        return solution.All(double.IsFinite);
    }

    private static double Erf(double x)
    {
        var sign = Math.Sign(x);
        x = Math.Abs(x);
        const double a1 = 0.254829592, a2 = -0.284496736, a3 = 1.421413741, a4 = -1.453152027, a5 = 1.061405429, p = 0.3275911;
        var t = 1.0 / (1.0 + p * x);
        var y = 1.0 - (((((a5 * t + a4) * t) + a3) * t + a2) * t + a1) * t * Math.Exp(-x * x);
        return sign * y;
    }
}