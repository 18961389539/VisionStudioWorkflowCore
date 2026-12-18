using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

/// <summary>名义形状拟合结果：nominal[i] 为扣除的名义轮廓 z 值，Rms/Peak 为扣除后的残差统计。</summary>
internal readonly record struct NominalFormFit(string Form, double[] Nominal, double Rms, double Peak, string FitJson);

internal static partial class ProfileMath
{
    /// <summary>最小二乘直线拟合（z = intercept + slope * u）及其残差统计。</summary>
    public static void FitLineStats(double[] u, double[] z, out double intercept, out double slope, out double rms, out double peak)
    {
        var n = u.Length;
        var meanU = 0.0; var meanZ = 0.0;
        for (var i = 0; i < n; i++) { meanU += u[i]; meanZ += z[i]; }
        meanU /= n; meanZ /= n;
        double suu = 0, suz = 0;
        for (var i = 0; i < n; i++)
        {
            var du = u[i] - meanU;
            suu += du * du;
            suz += du * (z[i] - meanZ);
        }
        slope = suu > 1e-18 ? suz / suu : 0;
        intercept = meanZ - slope * meanU;
        rms = 0; peak = 0;
        for (var i = 0; i < n; i++)
        {
            var residual = z[i] - (intercept + slope * u[i]);
            rms += residual * residual;
            peak = Math.Max(peak, Math.Abs(residual));
        }
        rms = n > 0 ? Math.Sqrt(rms / n) : 0;
    }

    /// <summary>
    /// 拟合名义形状并返回应扣除的名义值：
    /// line = 最小二乘直线；circle = 局部 (u,z) 平面的最小二乘圆（取单值分支）；
    /// spline = 均匀节点三次 B 样条最小二乘（固定分段，避免过拟合）。
    /// </summary>
    public static bool TryFitNominalForm(string form, double[] u, double[] z, int splineSegments, out NominalFormFit fit)
    {
        fit = default;
        if (u.Length != z.Length || u.Length < 3) return false;
        if (form == "line")
        {
            FitLineStats(u, z, out var intercept, out var slope, out var rms, out var peak);
            var nominal = new double[u.Length];
            for (var i = 0; i < u.Length; i++) nominal[i] = intercept + slope * u[i];
            fit = new NominalFormFit("line", nominal, rms, peak, JsonSerializer.Serialize(new
            {
                form = "line", intercept = Math.Round(intercept, 9), slope = Math.Round(slope, 9),
                rms = Math.Round(rms, 9), peak = Math.Round(peak, 9)
            }));
            return true;
        }
        if (form == "circle")
        {
            var points = new VisionPoint2D[u.Length];
            for (var i = 0; i < u.Length; i++) points[i] = new VisionPoint2D(u[i], z[i]);
            if (!TryFitCircle(points, out var circle)) return false;
            double cu = circle.X, cz = circle.Y, radius = circle.Radius;
            if (!double.IsFinite(radius) || radius <= 0 || Math.Abs(cz) > 1e6 * Math.Max(1, radius)) return false;
            var best = double.PositiveInfinity; var bestNominal = (double[]?)null; var bestBranch = 0;
            foreach (var branch in new[] { 1, -1 })
            {
                var nominal = new double[u.Length];
                var sse = 0.0; var valid = true;
                for (var i = 0; i < u.Length; i++)
                {
                    var du = u[i] - cu;
                    var inside = radius * radius - du * du;
                    if (inside < -1e-9 * Math.Max(1, radius * radius)) { valid = false; break; }
                    var value = cz + branch * Math.Sqrt(Math.Max(0, inside));
                    nominal[i] = value;
                    var residual = z[i] - value;
                    sse += residual * residual;
                }
                if (valid && sse < best) { best = sse; bestNominal = nominal; bestBranch = branch; }
            }
            if (bestNominal is null) return false;
            var rms = 0.0; var peak = 0.0;
            for (var i = 0; i < u.Length; i++)
            {
                var residual = z[i] - bestNominal[i];
                rms += residual * residual;
                peak = Math.Max(peak, Math.Abs(residual));
            }
            rms = Math.Sqrt(rms / u.Length);
            fit = new NominalFormFit("circle", bestNominal, rms, peak, JsonSerializer.Serialize(new
            {
                form = "circle", centerU = Math.Round(cu, 9), centerZ = Math.Round(cz, 9),
                radius = Math.Round(radius, 9), branch = bestBranch > 0 ? "upper" : "lower",
                rms = Math.Round(rms, 9), peak = Math.Round(peak, 9)
            }));
            return true;
        }
        if (form == "spline")
        {
            return TryFitCubicSpline(u, z, splineSegments, out fit);
        }
        return false;
    }

    private static bool TryFitCubicSpline(double[] u, double[] z, int requestedSegments, out NominalFormFit fit)
    {
        fit = default;
        var n = u.Length;
        if (n < 5) return false;
        var u0 = u[0]; var u1 = u[^1];
        var range = u1 - u0;
        if (!(range > 1e-12)) return false;
        var segments = Math.Clamp(requestedSegments, 2, Math.Max(2, (n - 1) / 2));
        const int degree = 3;
        var basisCount = segments + degree;
        var knotCount = basisCount + degree + 1;
        var knots = new double[knotCount];
        for (var i = 0; i < degree + 1; i++) knots[i] = 0;
        for (var j = 1; j < segments; j++) knots[degree + j] = j / (double)segments;
        for (var i = knotCount - degree - 1; i < knotCount; i++) knots[i] = 1;
        var normalized = new double[n];
        for (var i = 0; i < n; i++) normalized[i] = (u[i] - u0) / range;
        var basis = new double[n][];
        for (var i = 0; i < n; i++)
        {
            basis[i] = new double[basisCount];
            for (var b = 0; b < basisCount; b++) basis[i][b] = BSplineBasis(b, degree, normalized[i], knots);
        }
        // 正规方程 A^T A c = A^T z，带极小岭项稳定短弧/端点聚集。
        var ata = new double[basisCount][];
        var atz = new double[basisCount];
        for (var i = 0; i < basisCount; i++)
        {
            ata[i] = new double[basisCount];
            ata[i][i] = 1e-10;
        }
        for (var i = 0; i < n; i++)
        {
            for (var a = 0; a < basisCount; a++)
            {
                atz[a] += basis[i][a] * z[i];
                for (var b = 0; b < basisCount; b++) ata[a][b] += basis[i][a] * basis[i][b];
            }
        }
        if (!SolveLinearSystem(ata, atz, out var coefficients)) return false;
        var nominal = new double[n];
        var rms = 0.0; var peak = 0.0;
        for (var i = 0; i < n; i++)
        {
            var value = 0.0;
            for (var b = 0; b < basisCount; b++) value += basis[i][b] * coefficients[b];
            nominal[i] = value;
            var residual = z[i] - value;
            rms += residual * residual;
            peak = Math.Max(peak, Math.Abs(residual));
        }
        rms = Math.Sqrt(rms / n);
        fit = new NominalFormFit("spline", nominal, rms, peak, JsonSerializer.Serialize(new
        {
            form = "spline", degree, segments, requestedSegments,
            knots = knots.Select(value => Math.Round(value, 9)).ToArray(),
            coefficients = coefficients.Select(value => Math.Round(value, 9)).ToArray(),
            rms = Math.Round(rms, 9), peak = Math.Round(peak, 9)
        }));
        return true;
    }

    private static double BSplineBasis(int index, int degree, double x, double[] knots)
    {
        if (degree == 0)
        {
            if (x >= knots[^1])
                return knots[index] < knots[index + 1] && knots[index + 1] == knots[^1] ? 1 : 0;
            return x >= knots[index] && x < knots[index + 1] ? 1 : 0;
        }
        var left = 0.0; var right = 0.0;
        var d1 = knots[index + degree] - knots[index];
        if (d1 > 1e-15) left = (x - knots[index]) / d1 * BSplineBasis(index, degree - 1, x, knots);
        var d2 = knots[index + degree + 1] - knots[index + 1];
        if (d2 > 1e-15) right = (knots[index + degree + 1] - x) / d2 * BSplineBasis(index + 1, degree - 1, x, knots);
        return left + right;
    }

    private static bool SolveLinearSystem(double[][] matrix, double[] rhs, out double[] solution)
    {
        var n = rhs.Length;
        var augmented = new double[n][];
        for (var i = 0; i < n; i++)
        {
            augmented[i] = new double[n + 1];
            Array.Copy(matrix[i], augmented[i], n);
            augmented[i][n] = rhs[i];
        }
        for (var column = 0; column < n; column++)
        {
            var pivot = column;
            for (var row = column + 1; row < n; row++)
                if (Math.Abs(augmented[row][column]) > Math.Abs(augmented[pivot][column])) pivot = row;
            if (Math.Abs(augmented[pivot][column]) < 1e-14)
            {
                solution = [];
                return false;
            }
            (augmented[column], augmented[pivot]) = (augmented[pivot], augmented[column]);
            var divisor = augmented[column][column];
            for (var row = column + 1; row < n; row++)
            {
                var factor = augmented[row][column] / divisor;
                if (factor == 0) continue;
                for (var k = column; k <= n; k++) augmented[row][k] -= factor * augmented[column][k];
            }
        }
        solution = new double[n];
        for (var row = n - 1; row >= 0; row--)
        {
            var value = augmented[row][n];
            for (var col = row + 1; col < n; col++) value -= augmented[row][col] * solution[col];
            solution[row] = value / augmented[row][row];
        }
        return solution.All(double.IsFinite);
    }
}
