namespace VisionStudio.Algorithms;

/// <summary>Shared deterministic numerical helpers for the Caliper 2.0 measurement pipeline.</summary>
internal static class CaliperAdvancedMath
{
    internal sealed record RobustLineFit(VisionPoint2D Center, VisionLine2D Line, double Rmse,
        int[] UsedIndices, int[] IgnoredIndices);
    internal readonly record struct EdgeQuality(double Score, double SignalToNoise, double PositionUncertaintyPx);

    /// <summary>Multi-sample log-gradient peak fit, bounded to avoid jumping to a neighbouring edge.</summary>
    public static double RefineEsf(IReadOnlyList<double> profile, double position, int radius = 3)
    {
        if (profile.Count < 5 || !double.IsFinite(position)) return position;
        radius = Math.Clamp(radius, 2, 8);
        var center = (int)Math.Floor(position - 0.5);
        var samples = new List<(double X, double Y)>();
        for (var i = Math.Max(0, center - radius); i <= Math.Min(profile.Count - 2, center + radius); i++)
        {
            var a = profile[i]; var b = profile[i + 1];
            if (!double.IsFinite(a) || !double.IsFinite(b)) continue;
            var gradient = Math.Abs(b - a);
            if (gradient > 1e-6) samples.Add((i + 0.5 - position, Math.Log(gradient)));
        }
        if (samples.Count < 5) return position;
        var s0 = (double)samples.Count; var s1 = samples.Sum(p => p.X);
        var s2 = samples.Sum(p => p.X * p.X); var s3 = samples.Sum(p => p.X * p.X * p.X);
        var s4 = samples.Sum(p => p.X * p.X * p.X * p.X);
        var t0 = samples.Sum(p => p.Y); var t1 = samples.Sum(p => p.X * p.Y);
        var t2 = samples.Sum(p => p.X * p.X * p.Y);
        var m = new[,] { { s4, s3, s2, t2 }, { s3, s2, s1, t1 }, { s2, s1, s0, t0 } };
        for (var col = 0; col < 3; col++)
        {
            var pivot = col;
            for (var row = col + 1; row < 3; row++)
                if (Math.Abs(m[row, col]) > Math.Abs(m[pivot, col])) pivot = row;
            if (Math.Abs(m[pivot, col]) < 1e-12) return position;
            if (pivot != col) for (var k = col; k < 4; k++) (m[col, k], m[pivot, k]) = (m[pivot, k], m[col, k]);
            var divisor = m[col, col];
            for (var k = col; k < 4; k++) m[col, k] /= divisor;
            for (var row = 0; row < 3; row++)
            {
                if (row == col) continue;
                var factor = m[row, col];
                for (var k = col; k < 4; k++) m[row, k] -= factor * m[col, k];
            }
        }
        var a2 = m[0, 3]; var a1 = m[1, 3];
        if (!double.IsFinite(a2) || a2 >= -1e-10) return position;
        var offset = -a1 / (2 * a2);
        return position + (double.IsFinite(offset) ? Math.Clamp(offset, -1.5, 1.5) : 0);
    }

    /// <summary>Heuristic quality and localization uncertainty in pixels; not a calibrated metrology uncertainty.</summary>
    public static EdgeQuality EvaluateEdgeQuality(IReadOnlyList<double> profile, double position, double strength, double sampleSpacing = 1)
    {
        sampleSpacing = double.IsFinite(sampleSpacing) && sampleSpacing > 0 ? sampleSpacing : 1;
        var gradients = new List<double>();
        var index = (int)Math.Round(position);
        for (var i = 0; i < profile.Count - 1; i++)
        {
            if (Math.Abs(i - index) <= 2 || !double.IsFinite(profile[i]) || !double.IsFinite(profile[i + 1])) continue;
            gradients.Add(Math.Abs(profile[i + 1] - profile[i]));
        }
        if (gradients.Count == 0) return new(0, 0, double.PositiveInfinity);
        gradients.Sort();
        var median = gradients[gradients.Count / 2];
        var deviations = gradients.Select(x => Math.Abs(x - median)).Order().ToArray();
        var noise = Math.Max(1e-6, 1.4826 * deviations[deviations.Length / 2]);
        var snr = Math.Max(0, strength) / noise;
        var score = Math.Clamp(1 - Math.Exp(-snr / 6), 0, 1);
        var uncertainty = Math.Clamp(noise / Math.Max(Math.Abs(strength), 1e-6), 0.01, 2.0) * sampleSpacing;
        return new(score, snr, uncertainty);
    }

    /// <summary>Deterministic RANSAC followed by Huber IRLS total-least-squares refinement.</summary>
    public static RobustLineFit? FitLineRansacHuber(IReadOnlyList<VisionPoint2D> points, double threshold,
        int iterations = 256, double huberK = 1.345, int maxOutliers = int.MaxValue)
    {
        if (points.Count < 3 || points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) return null;
        threshold = double.IsFinite(threshold) && threshold > 0 ? threshold : 0.5;
        var best = Array.Empty<int>(); var tested = 0;
        for (var a = 0; a < points.Count - 1 && tested < iterations; a++)
        for (var b = a + 1; b < points.Count && tested < iterations; b++, tested++)
        {
            var dx = points[b].X - points[a].X; var dy = points[b].Y - points[a].Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 1e-9) continue;
            var nx = -dy / length; var ny = dx / length;
            var inliers = Enumerable.Range(0, points.Count)
                .Where(i => Math.Abs((points[i].X - points[a].X) * nx + (points[i].Y - points[a].Y) * ny) <= threshold)
                .ToArray();
            if (inliers.Length > best.Length) best = inliers;
        }
        if (best.Length < 3 || points.Count - best.Length > Math.Max(0, maxOutliers))
            best = Enumerable.Range(0, points.Count).ToArray();

        var weights = Enumerable.Repeat(1d, best.Length).ToArray();
        (VisionPoint2D Center, double Ux, double Uy, double Error)? fit = null;
        for (var iteration = 0; iteration < 8; iteration++)
        {
            fit = WeightedTls(points, best, weights);
            if (fit is null) return null;
            var residuals = best.Select(i => Math.Abs(-(points[i].X - fit.Value.Center.X) * fit.Value.Uy
                + (points[i].Y - fit.Value.Center.Y) * fit.Value.Ux)).ToArray();
            var sorted = residuals.Order().ToArray();
            var median = sorted[sorted.Length / 2];
            var mad = residuals.Select(x => Math.Abs(x - median)).Order().ElementAt(residuals.Length / 2);
            var cutoff = huberK * Math.Max(1e-6, 1.4826 * mad);
            for (var i = 0; i < weights.Length; i++)
                weights[i] = residuals[i] <= cutoff ? 1 : cutoff / Math.Max(residuals[i], 1e-12);
        }
        fit = WeightedTls(points, best, weights);
        if (fit is null) return null;
        var projection = best.Select(i => (points[i].X - fit.Value.Center.X) * fit.Value.Ux
            + (points[i].Y - fit.Value.Center.Y) * fit.Value.Uy).ToArray();
        var half = (projection.Max() - projection.Min()) / 2;
        if (!double.IsFinite(half) || half < 1e-4) return null;
        var line = new VisionLine2D(
            new(fit.Value.Center.X - fit.Value.Ux * half, fit.Value.Center.Y - fit.Value.Uy * half),
            new(fit.Value.Center.X + fit.Value.Ux * half, fit.Value.Center.Y + fit.Value.Uy * half));
        var ignored = Enumerable.Range(0, points.Count).Except(best).ToArray();
        return new(fit.Value.Center, line, fit.Value.Error, best, ignored);
    }

    private static (VisionPoint2D Center, double Ux, double Uy, double Error)? WeightedTls(
        IReadOnlyList<VisionPoint2D> points, IReadOnlyList<int> indices, IReadOnlyList<double> weights)
    {
        var total = weights.Sum();
        if (total <= 1e-12) return null;
        var cx = indices.Select((i, k) => points[i].X * weights[k]).Sum() / total;
        var cy = indices.Select((i, k) => points[i].Y * weights[k]).Sum() / total;
        var xx = 0d; var yy = 0d; var xy = 0d;
        for (var k = 0; k < indices.Count; k++)
        {
            var dx = points[indices[k]].X - cx; var dy = points[indices[k]].Y - cy;
            xx += weights[k] * dx * dx; yy += weights[k] * dy * dy; xy += weights[k] * dx * dy;
        }
        if (xx + yy < 1e-10) return null;
        var angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
        var ux = Math.Cos(angle); var uy = Math.Sin(angle); var error = 0d;
        for (var k = 0; k < indices.Count; k++)
        {
            var p = points[indices[k]];
            var residual = -(p.X - cx) * uy + (p.Y - cy) * ux;
            error += weights[k] * residual * residual;
        }
        return (new(cx, cy), ux, uy, Math.Sqrt(error / total));
    }
}
