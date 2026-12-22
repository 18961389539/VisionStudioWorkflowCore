using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed partial class HomographyRegistrationNode
{

    private static UncertaintyMetrics EstimateUncertainty(
        double[] h, IReadOnlyList<VisionPoint2D> sourcePoints, IReadOnlyList<VisionPoint2D> targetPoints,
        byte[] inlierMask, VisionPoint2D[] corners)
    {
        var inlierIndices = new List<int>();
        for (var index = 0; index < sourcePoints.Count; index++)
            if (inlierMask[index] != 0) inlierIndices.Add(index);
        var parameterStd = new double[8];
        var cornerStd = new double[4];
        var sigma2 = 0d;
        var dof = Math.Max(0, 2 * inlierIndices.Count - 8);
        if (inlierIndices.Count >= 5 && dof > 0)
        {
            var normal = new double[8, 8];
            var ssr = 0d;
            foreach (var index in inlierIndices)
            {
                var source = sourcePoints[index];
                var w = h[6] * source.X + h[7] * source.Y + h[8];
                if (!double.IsFinite(w) || Math.Abs(w) < 1e-12) continue;
                var u = (h[0] * source.X + h[1] * source.Y + h[2]) / w;
                var v = (h[3] * source.X + h[4] * source.Y + h[5]) / w;
                var dx = u - targetPoints[index].X;
                var dy = v - targetPoints[index].Y;
                ssr += dx * dx + dy * dy;
                AccumulateJacobian(normal, source.X, source.Y, u, v, w);
            }
            sigma2 = ssr / dof;
            var inverse = Invert8(normal);
            if (inverse is not null)
            {
                for (var index = 0; index < 8; index++)
                    parameterStd[index] = SafeStd(sigma2 * inverse[index, index]);

                var minX = sourcePoints.Min(point => point.X);
                var maxX = sourcePoints.Max(point => point.X);
                var minY = sourcePoints.Min(point => point.Y);
                var maxY = sourcePoints.Max(point => point.Y);
                var sourceCorners = new[]
                {
                    new VisionPoint2D(minX, minY), new VisionPoint2D(maxX, minY),
                    new VisionPoint2D(maxX, maxY), new VisionPoint2D(minX, maxY)
                };
                for (var cornerIndex = 0; cornerIndex < 4; cornerIndex++)
                {
                    var source = sourceCorners[cornerIndex];
                    var w = h[6] * source.X + h[7] * source.Y + h[8];
                    if (!double.IsFinite(w) || Math.Abs(w) < 1e-12) continue;
                    var u = (h[0] * source.X + h[1] * source.Y + h[2]) / w;
                    var v = (h[3] * source.X + h[4] * source.Y + h[5]) / w;
                    var invW = 1.0 / w;
                    var du = new[] { source.X * invW, source.Y * invW, invW, 0, 0, 0, -u * source.X * invW, -u * source.Y * invW };
                    var dv = new[] { 0, 0, 0, source.X * invW, source.Y * invW, invW, -v * source.X * invW, -v * source.Y * invW };
                    var variance = sigma2 * (Quadratic(du, inverse) + Quadratic(dv, inverse));
                    cornerStd[cornerIndex] = SafeStd(variance);
                }
            }
        }

        var maxCorner = cornerStd.Max();
        var meanCorner = cornerStd.Average();
        var reprojStd = SafeStd(sigma2);
        var roundedStd = parameterStd.Select(value => Math.Round(value, 10)).ToArray();
        var roundedCorners = cornerStd.Select(value => Math.Round(value, 10)).ToArray();
        var homographyStdJson = JsonSerializer.Serialize(roundedStd);
        var cornerUncertaintyJson = JsonSerializer.Serialize(roundedCorners);
        var uncertaintyJson = JsonSerializer.Serialize(new
        {
            inlierCount = inlierIndices.Count,
            dof,
            reprojStdPx = Math.Round(reprojStd, 10),
            homographyStd = roundedStd,
            cornerStdPx = roundedCorners,
            meanCornerStdPx = Math.Round(meanCorner, 10),
            maxCornerStdPx = Math.Round(maxCorner, 10)
        });
        return new UncertaintyMetrics(maxCorner, meanCorner, reprojStd, homographyStdJson, cornerUncertaintyJson, uncertaintyJson);
    }

    private static double Quadratic(double[] vector, double[,] matrix)
    {
        var sum = 0d;
        for (var row = 0; row < 8; row++)
        {
            if (Math.Abs(vector[row]) < 1e-18) continue;
            for (var column = 0; column < 8; column++)
                sum += vector[row] * matrix[row, column] * vector[column];
        }
        return sum;
    }

    private static double SafeStd(double variance)
    {
        if (!double.IsFinite(variance) || variance <= 0) return 0;
        return Math.Min(Math.Sqrt(variance), 1e12);
    }

    private static void AccumulateJacobian(double[,] normal, double x, double y, double u, double v, double w)
    {
        var invW = 1.0 / w;
        var du = new[] { x * invW, y * invW, invW, 0, 0, 0, -u * x * invW, -u * y * invW };
        var dv = new[] { 0, 0, 0, x * invW, y * invW, invW, -v * x * invW, -v * y * invW };
        for (var row = 0; row < 8; row++)
        {
            for (var column = 0; column < 8; column++)
                normal[row, column] += du[row] * du[column] + dv[row] * dv[column];
        }
    }

    private static double[,]? Invert8(double[,] matrix)
    {
        const int size = 8;
        var augmented = new double[size, size * 2];
        for (var row = 0; row < size; row++)
        {
            for (var column = 0; column < size; column++) augmented[row, column] = matrix[row, column];
            augmented[row, size + row] = 1;
        }
        for (var column = 0; column < size; column++)
        {
            var pivotRow = column;
            var pivotValue = Math.Abs(augmented[column, column]);
            for (var row = column + 1; row < size; row++)
            {
                var candidate = Math.Abs(augmented[row, column]);
                if (candidate > pivotValue) { pivotValue = candidate; pivotRow = row; }
            }
            if (pivotValue < 1e-14) return null;
            if (pivotRow != column)
            {
                for (var k = 0; k < size * 2; k++)
                    (augmented[column, k], augmented[pivotRow, k]) = (augmented[pivotRow, k], augmented[column, k]);
            }
            var pivot = augmented[column, column];
            for (var k = 0; k < size * 2; k++) augmented[column, k] /= pivot;
            for (var row = 0; row < size; row++)
            {
                if (row == column) continue;
                var factor = augmented[row, column];
                if (Math.Abs(factor) < 1e-18) continue;
                for (var k = 0; k < size * 2; k++) augmented[row, k] -= factor * augmented[column, k];
            }
        }
        var inverse = new double[size, size];
        for (var row = 0; row < size; row++)
            for (var column = 0; column < size; column++)
                inverse[row, column] = augmented[row, size + column];
        return inverse;
    }

    private static double MatrixConditionNumber(double[] matrix)
    {
        // Infinity-norm condition estimate for a normalized 3x3 matrix. Explicit inverse keeps
        // this deterministic and avoids relying on native SVD builds for a small fixed matrix.
        var a = matrix[0]; var b = matrix[1]; var c = matrix[2];
        var d = matrix[3]; var e = matrix[4]; var f = matrix[5];
        var g = matrix[6]; var h = matrix[7]; var i = matrix[8];
        var determinant = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-15) return double.PositiveInfinity;
        var inverse = new[]
        {
            (e * i - f * h) / determinant, (c * h - b * i) / determinant, (b * f - c * e) / determinant,
            (f * g - d * i) / determinant, (a * i - c * g) / determinant, (c * d - a * f) / determinant,
            (d * h - e * g) / determinant, (b * g - a * h) / determinant, (a * e - b * d) / determinant
        };
        if (inverse.Any(value => !double.IsFinite(value))) return double.PositiveInfinity;
        static double Norm(double[] values) => Enumerable.Range(0, 3).Max(row =>
            Math.Abs(values[row * 3]) + Math.Abs(values[row * 3 + 1]) + Math.Abs(values[row * 3 + 2]));
        return Norm(matrix) * Norm(inverse);
    }

    private static void ValidatePoint(VisionPoint2D point, string port)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)
            || Math.Abs(point.X) > 100_000_000 || Math.Abs(point.Y) > 100_000_000)
            throw new InvalidOperationException($"match.homography {port} contains a non-finite or out-of-range coordinate.");
    }

    private static NodeExecutorResult Missing(string reason, int pointCount, Stopwatch timer, bool planarityConfirmed = false,
        double? reprojectionRms = null, double? maxError = null, double? conditionNumber = null)
    {
        var diagnostics = CoordinateValidation.Diagnostics(
            "match.homography", ("found", false), ("reason", reason), ("pointCount", pointCount),
            ("reprojectionRms", reprojectionRms), ("maxError", maxError), ("conditionNumber", conditionNumber),
            ("planarityConfirmed", planarityConfirmed), ("robotSafe", false),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(false),
            ["pointCount"] = VisionValue.Integer(pointCount),
            ["inlierCount"] = VisionValue.Integer(0),
            ["planarityConfirmed"] = VisionValue.Boolean(planarityConfirmed),
            ["robotSafe"] = VisionValue.Boolean(false),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (reprojectionRms is { } rms) outputs["reprojRms"] = VisionValue.Double(rms);
        if (maxError is { } error) outputs["maxError"] = VisionValue.Double(error);
        if (conditionNumber is { } condition) outputs["conditionNumber"] = VisionValue.Double(condition);
        return new NodeExecutorResult(outputs,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["reason"] = reason, ["pointCount"] = pointCount,
                ["planarityConfirmed"] = planarityConfirmed, ["robotSafe"] = false,
                ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
            });
    }
}
