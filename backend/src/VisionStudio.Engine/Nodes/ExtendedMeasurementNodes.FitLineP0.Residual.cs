using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed partial class FitLineNode
{
    private sealed record ResidualMorphology(
        string Pattern,
        string Subtype,
        double Confidence,
        double Bimodality,
        double BimodalGap,
        double BimodalSeparation,
        double CurvatureR2,
        double LinearR2,
        double CurvatureAmplitude,
        double AnomalyFraction,
        double MaxAdjacentJump,
        int LocalAnomalyCount,
        double NoiseSigma,
        string Json);

    private static ResidualMorphology AnalyzeResidualMorphology(
        VisionPoint2D[] fitPoints, VisionLine2D line, LineFittingMethods.Result fitResult, int maxEvidencePoints,
        CancellationToken cancellationToken)
    {
        var n = fitPoints.Length;
        if (n == 0)
            return new("randomNoise", "empty", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, "{}");
        var length = line.Length;
        var ux = (line.End.X - line.Start.X) / length;
        var uy = (line.End.Y - line.Start.Y) / length;
        var nx = -uy; var ny = ux;
        var samples = new (double T, double Signed, double Abs, bool Inlier, int Index)[n];
        for (var i = 0; i < n; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var dx = fitPoints[i].X - line.Start.X;
            var dy = fitPoints[i].Y - line.Start.Y;
            var t = dx * ux + dy * uy;
            var signed = dx * nx + dy * ny;
            samples[i] = (t, signed, Math.Abs(signed), fitResult.InlierMask[i], i + 1);
        }
        var sortedByT = samples.OrderBy(s => s.T).ThenBy(s => s.Index).ToArray();
        var signedValues = samples.Select(s => s.Signed).ToArray();
        var inlierResiduals = samples.Where(s => s.Inlier).Select(s => s.Abs).ToArray();
        var noiseSigma = double.IsFinite(fitResult.RmsError) && fitResult.RmsError > 1e-9
            ? fitResult.RmsError
            : RobustSigma(inlierResiduals.Length >= 3 ? inlierResiduals : samples.Select(s => s.Abs).ToArray(), 0d);
        var floor = Math.Max(1e-9, noiseSigma);
        var maxAbs = samples.Max(s => s.Abs);
        var totalSpan = Math.Max(1e-12, sortedByT[^1].T - sortedByT[0].T);
        double NormalizeT(double t) => 2 * (t - sortedByT[0].T) / totalSpan - 1;

        // 1) Bimodal signed-residual distribution: two tight clusters separated beyond noise (second edge/line).
        var sortedSigned = signedValues.OrderBy(v => v).ToArray();
        var minCluster = Math.Max(2, (int)Math.Ceiling(0.12 * n));
        var totalMean = sortedSigned.Average();
        var totalSse = sortedSigned.Sum(v => (v - totalMean) * (v - totalMean));
        var bestSse = double.PositiveInfinity;
        var bestSplit = -1; var betweenRatio = 0d; var gap = 0d; var withinSpread = 0d; var separation = 0d;
        var boundaryGap = 0d;
        if (n >= minCluster * 2 && totalSse > 1e-18)
        {
            var prefix = new double[n + 1];
            for (var i = 0; i < n; i++) prefix[i + 1] = prefix[i] + sortedSigned[i];
            for (var k = minCluster; k <= n - minCluster; k++)
            {
                var mean1 = prefix[k] / k;
                var mean2 = (prefix[n] - prefix[k]) / (n - k);
                var sse = 0d;
                for (var i = 0; i < k; i++) sse += (sortedSigned[i] - mean1) * (sortedSigned[i] - mean1);
                for (var i = k; i < n; i++) sse += (sortedSigned[i] - mean2) * (sortedSigned[i] - mean2);
                if (sse < bestSse)
                {
                    bestSse = sse; bestSplit = k;
                    gap = Math.Abs(mean2 - mean1);
                    betweenRatio = Math.Max(0, 1 - sse / totalSse);
                    withinSpread = Math.Sqrt(sse / n);
                }
            }
            if (bestSplit > 0)
            {
                separation = gap / Math.Max(withinSpread, 1e-12);
                boundaryGap = sortedSigned[bestSplit] - sortedSigned[bestSplit - 1];
            }
        }
        // True bimodality needs an actual low-density gap between clusters; a smooth curved/bulge residual
        // profile can also split into high/low halves in 2-means without any empty gap in the middle.
        var bimodal = bestSplit > 0 && betweenRatio >= 0.72 && separation >= 2.8
            && gap > Math.Max(5 * floor, 0.25 * Math.Max(fitResult.InlierLimit, 1e-9))
            && boundaryGap >= Math.Max(3 * floor, 0.3 * gap)
            && boundaryGap >= 2.0 * withinSpread;

        // 2) Local abrupt anomaly: isolated spike or piecewise-constant step.
        var spikeThreshold = Math.Max(6 * floor, 0.5 * Math.Max(fitResult.InlierLimit, 1e-9));
        var localAnomalies = new bool[n];
        var anomalyCount = 0;
        for (var i = 0; i < n; i++)
        {
            var s = sortedByT[i].Signed;
            double dev;
            if (i == 0) dev = Math.Abs(s - sortedByT[1].Signed);
            else if (i == n - 1) dev = Math.Abs(s - sortedByT[n - 2].Signed);
            else dev = Math.Abs(s - 0.5 * (sortedByT[i - 1].Signed + sortedByT[i + 1].Signed));
            var neighborDev = i == 0 ? 0 : i == n - 1 ? 0
                : Math.Max(Math.Abs(sortedByT[i - 1].Signed - s), Math.Abs(sortedByT[i + 1].Signed - s));
            var isolated = i > 0 && i < n - 1
                ? Math.Abs(sortedByT[i - 1].Signed - sortedByT[i + 1].Signed) < Math.Max(3 * floor, 0.5 * dev)
                : true;
            if (isolated && dev > spikeThreshold && dev > 0.6 * neighborDev)
            {
                localAnomalies[i] = true;
                anomalyCount++;
            }
        }
        var maxJump = 0d; var maxJumpIndex = -1;
        for (var i = 1; i < n; i++)
        {
            var jump = Math.Abs(sortedByT[i].Signed - sortedByT[i - 1].Signed);
            if (jump > maxJump) { maxJump = jump; maxJumpIndex = i; }
        }
        var stepGap = 0d; var stepIndex = -1; var stepRatio = 0d;
        if (n >= 6)
        {
            var signedByT = sortedByT.Select(s => s.Signed).ToArray();
            var prefix = new double[n + 1];
            for (var i = 0; i < n; i++) prefix[i + 1] = prefix[i] + signedByT[i];
            var totalSseT = 0d;
            var meanAll = prefix[n] / n;
            for (var i = 0; i < n; i++) totalSseT += (signedByT[i] - meanAll) * (signedByT[i] - meanAll);
            var best = double.PositiveInfinity;
            for (var k = 2; k <= n - 2; k++)
            {
                var mean1 = prefix[k] / k; var mean2 = (prefix[n] - prefix[k]) / (n - k);
                var sse = 0d;
                for (var i = 0; i < k; i++) sse += (signedByT[i] - mean1) * (signedByT[i] - mean1);
                for (var i = k; i < n; i++) sse += (signedByT[i] - mean2) * (signedByT[i] - mean2);
                if (sse >= best) continue;
                best = sse; stepIndex = k; stepGap = Math.Abs(mean2 - mean1);
                stepRatio = totalSseT > 1e-18 ? Math.Max(0, 1 - sse / totalSseT) : 0;
            }
            if (stepIndex < 0 || stepGap < Math.Max(6 * floor, 1.2 * Math.Max(fitResult.InlierLimit, 1e-9))
                || stepRatio < 0.8 || Math.Sqrt(best / n) > 0.35 * stepGap)
                stepIndex = -1;
        }
        var localAbrupt = anomalyCount >= 1 || stepIndex >= 0;
        var localSubtype = stepIndex >= 0 && bestSplit >= 0 && stepGap > Math.Max(4 * floor, 1.2 * Math.Max(fitResult.InlierLimit, 1e-9))
            ? "step" : anomalyCount >= 1 ? "spike" : stepIndex >= 0 ? "step" : "none";

        // 3) Smooth low-order trend: linear / quadratic / cubic fit on residuals ordered along the line.
        var ts = new double[n]; var ys = new double[n];
        for (var i = 0; i < n; i++) { ts[i] = NormalizeT(sortedByT[i].T); ys[i] = sortedByT[i].Signed; }
        var poly2 = FitPolynomial(ts, ys, 2);
        var poly3 = FitPolynomial(ts, ys, 3);
        var meanY = ys.Average();
        var sseTotal = ys.Sum(y => (y - meanY) * (y - meanY));
        var linearCoef = FitPolynomial(ts, ys, 1);
        var linearR2 = PolynomialR2(ts, ys, linearCoef, sseTotal);
        var quadR2 = PolynomialR2(ts, ys, poly2, sseTotal);
        var cubicR2 = PolynomialR2(ts, ys, poly3, sseTotal);
        var curvatureR2 = sseTotal > 1e-18 ? Math.Max(quadR2, cubicR2) : 0;
        var amplitude = poly2.Length >= 3 ? PolynomialAmplitude(poly2, ts) : 0d;
        var anomalyThreshold = Math.Max(4 * floor, 0.15 * Math.Max(maxAbs, 1e-9));
        var anomalyFraction = n == 0 ? 0 : (double)samples.Count(s => s.Abs > anomalyThreshold) / n;
        var endRms = sortedByT.Where(s => Math.Abs(NormalizeT(s.T)) >= 0.75).Select(s => s.Abs).DefaultIfEmpty(0).ToArray();
        var endRmsValue = endRms.Length > 0 ? Math.Sqrt(endRms.Average(v => v * v)) : 0d;
        var vertex = poly2.Length >= 3 && Math.Abs(poly2[2]) > 1e-12 ? -poly2[1] / (2 * poly2[2]) : double.PositiveInfinity;
        double MeanSigned(Func<double, bool> predicate)
        {
            var values = sortedByT.Where(s => predicate(NormalizeT(s.T))).Select(s => s.Signed).ToArray();
            return values.Length > 0 ? values.Average() : 0d;
        }
        var leftEndMean = MeanSigned(t => t <= -0.55);
        var rightEndMean = MeanSigned(t => t >= 0.55);
        var centerMean = MeanSigned(t => Math.Abs(t) <= 0.45);
        var endLevel = 0.5 * (leftEndMean + rightEndMean);
        var middleContrast = Math.Abs(centerMean - endLevel);
        var endAsymmetry = Math.Abs(leftEndMean - rightEndMean);

        string pattern; string subtype; double confidence;
        if (bimodal)
        {
            pattern = "bimodal"; subtype = "second-edge-or-line";
            confidence = Math.Clamp(betweenRatio * Math.Min(1, separation / 4), 0, 1);
        }
        else if (localAbrupt)
        {
            pattern = "localAbrupt"; subtype = localSubtype;
            confidence = Math.Clamp(anomalyCount > 0 ? Math.Min(1, anomalyCount / Math.Max(1.0, 0.2 * n)) : stepRatio, 0, 1);
        }
        else if ((curvatureR2 >= 0.32 && amplitude >= Math.Max(3 * floor, 0.5 * Math.Max(fitResult.InlierLimit, 1e-9))
                && maxAbs > Math.Max(2.5 * floor, 1e-12))
            || (anomalyFraction is > 0.04 and <= 0.62
                && endRmsValue <= 0.45 * Math.Max(maxAbs, 1e-12)
                && middleContrast >= Math.Max(4 * floor, 0.25 * Math.Max(maxAbs, 1e-9))
                && endAsymmetry <= 0.55 * middleContrast
                && maxJump <= 0.65 * middleContrast))
        {
            var localized = (Math.Abs(vertex) <= 0.45 && anomalyFraction <= 0.62
                    && endRmsValue <= 0.45 * Math.Max(maxAbs, 1e-12))
                || (anomalyFraction is > 0.04 and <= 0.62
                    && endRmsValue <= 0.45 * Math.Max(maxAbs, 1e-12)
                    && middleContrast >= Math.Max(4 * floor, 0.25 * Math.Max(maxAbs, 1e-9))
                    && endAsymmetry <= 0.55 * middleContrast && maxJump <= 0.65 * middleContrast);
            pattern = localized ? "middleBulge" : "continuousCurvature";
            subtype = localized ? "center-deformation" : "non-straight-edge";
            confidence = Math.Clamp(Math.Max(curvatureR2, localized ? 1 - anomalyFraction : curvatureR2), 0, 1);
        }
        else
        {
            pattern = "randomNoise"; subtype = n < 4 ? "insufficient-samples" : "normal-noise";
            confidence = Math.Clamp(1 - curvatureR2 / 0.32, 0, 1);
        }

        var profile = sortedByT.Take(maxEvidencePoints).Select(s => new
        {
            sampleIndex = s.Index,
            t = Math.Round(s.T, 6),
            residual = Math.Round(s.Abs, 6),
            signedResidual = Math.Round(s.Signed, 6),
            isInlier = s.Inlier
        }).ToArray();
        var analysis = new
        {
            pattern,
            subtype,
            confidence = Math.Round(confidence, 6),
            noiseSigma = Math.Round(noiseSigma, 6),
            inlierRms = Math.Round(fitResult.RmsError, 6),
            inlierLimit = Math.Round(fitResult.InlierLimit, 6),
            bimodality = Math.Round(betweenRatio, 6),
            bimodalGap = Math.Round(gap, 6),
            bimodalSeparation = Math.Round(separation, 6),
            bimodalBoundaryGap = Math.Round(boundaryGap, 6),
            middleContrast = Math.Round(middleContrast, 6),
            endAsymmetry = Math.Round(endAsymmetry, 6),
            curvatureR2 = Math.Round(curvatureR2, 6),
            linearR2 = Math.Round(linearR2, 6),
            quadraticAmplitude = Math.Round(amplitude, 6),
            anomalyFraction = Math.Round(anomalyFraction, 6),
            maxAdjacentJump = Math.Round(maxJump, 6),
            maxAdjacentJumpIndex = maxJumpIndex,
            localAnomalyCount = anomalyCount,
            localAnomalySubtype = localSubtype,
            stepGap = Math.Round(stepGap, 6),
            stepIndex = stepIndex,
            profileSampleCount = profile.Length,
            profileTruncated = n > maxEvidencePoints,
            profile
        };
        return new ResidualMorphology(pattern, subtype, Math.Round(confidence, 6),
            Math.Round(betweenRatio, 6), Math.Round(gap, 6), Math.Round(separation, 6),
            Math.Round(curvatureR2, 6), Math.Round(linearR2, 6), Math.Round(amplitude, 6),
            Math.Round(anomalyFraction, 6), Math.Round(maxJump, 6), anomalyCount, Math.Round(noiseSigma, 6),
            JsonSerializer.Serialize(analysis));
    }

    private static double RobustSigma(double[] residuals, double fallback)
    {
        if (residuals.Length == 0) return Math.Max(1e-9, fallback > 0 ? fallback : 1e-9);
        var sorted = residuals.OrderBy(v => v).ToArray();
        var median = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
            : 0.5 * (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]);
        var deviations = residuals.Select(v => Math.Abs(v - median)).OrderBy(v => v).ToArray();
        var mad = deviations.Length % 2 == 1 ? deviations[deviations.Length / 2]
            : 0.5 * (deviations[deviations.Length / 2 - 1] + deviations[deviations.Length / 2]);
        var sigma = 1.4826 * mad;
        if (!(sigma > 1e-12) || !double.IsFinite(sigma)) sigma = Math.Max(1e-9, fallback * 0.5);
        return sigma;
    }

    private static double[] FitPolynomial(double[] x, double[] y, int degree)
    {
        var size = degree + 1;
        var matrix = new double[size, size];
        var rhs = new double[size];
        for (var i = 0; i < x.Length; i++)
        {
            var powers = new double[2 * degree + 1];
            powers[0] = 1;
            for (var p = 1; p < powers.Length; p++) powers[p] = powers[p - 1] * x[i];
            for (var r = 0; r < size; r++)
            {
                for (var c = 0; c < size; c++) matrix[r, c] += powers[r + c];
                rhs[r] += y[i] * powers[r];
            }
        }
        for (var col = 0; col < size; col++)
        {
            var pivot = col;
            for (var row = col + 1; row < size; row++)
                if (Math.Abs(matrix[row, col]) > Math.Abs(matrix[pivot, col])) pivot = row;
            if (Math.Abs(matrix[pivot, col]) < 1e-14) return new double[size];
            if (pivot != col)
            {
                for (var c = 0; c < size; c++) (matrix[col, c], matrix[pivot, c]) = (matrix[pivot, c], matrix[col, c]);
                (rhs[col], rhs[pivot]) = (rhs[pivot], rhs[col]);
            }
            var diagonal = matrix[col, col];
            for (var row = col + 1; row < size; row++)
            {
                var factor = matrix[row, col] / diagonal;
                if (factor == 0) continue;
                for (var c = col; c < size; c++) matrix[row, c] -= factor * matrix[col, c];
                rhs[row] -= factor * rhs[col];
            }
        }
        var solution = new double[size];
        for (var row = size - 1; row >= 0; row--)
        {
            var sum = rhs[row];
            for (var c = row + 1; c < size; c++) sum -= matrix[row, c] * solution[c];
            solution[row] = sum / matrix[row, row];
        }
        return solution;
    }

    private static double PolynomialValue(double[] coefficients, double x)
    {
        var value = 0d;
        for (var i = coefficients.Length - 1; i >= 0; i--) value = value * x + coefficients[i];
        return value;
    }

    private static double PolynomialR2(double[] x, double[] y, double[] coefficients, double sseTotal)
    {
        if (sseTotal <= 1e-18) return 0;
        var sse = 0d;
        for (var i = 0; i < x.Length; i++)
        {
            var error = y[i] - PolynomialValue(coefficients, x[i]);
            sse += error * error;
        }
        return Math.Clamp(1 - sse / sseTotal, 0, 1);
    }

    private static double PolynomialAmplitude(double[] coefficients, double[] xs)
    {
        var min = double.PositiveInfinity; var max = double.NegativeInfinity;
        foreach (var x in xs)
        {
            var value = PolynomialValue(coefficients, x);
            if (value < min) min = value;
            if (value > max) max = value;
        }
        return double.IsFinite(max - min) ? max - min : 0;
    }
}
