namespace VisionStudio.Algorithms.OpenCv.Measurement;

public sealed record JointEsfFitResult(
    bool Success,
    double Edge1,
    double Edge2,
    double Width,
    double Sigma1,
    double Sigma2,
    double Amplitude,
    double RmsResidual,
    double PositionCorrelation,
    double WidthStdDev,
    int IterationsUsed,
    bool IterationsExhausted,
    string Reason);

public static class JointEsfEdgeFitter
{
    public static JointEsfFitResult FitPair(
        double[] profile,
        int segmentStart,
        int segmentEnd,
        double initialEdge1,
        double initialEdge2,
        bool isBrightStrip,
        int maxIterations = 40,
        double saturationHigh = 254.5,
        double saturationLow = 0.5)
    {
        var x1 = Math.Min(initialEdge1, initialEdge2);
        var x2 = Math.Max(initialEdge1, initialEdge2);
        if (segmentEnd - segmentStart + 1 < 6)
            return Fail("segment-too-short", 0, false);
        if (x2 - x1 < 0.5)
            return Fail("edges-too-close", 0, false);

        // Extract valid contiguous segment
        var count = segmentEnd - segmentStart + 1;
        var t = new double[count];
        var y = new double[count];
        var satHighCount = 0;
        var satLowCount = 0;
        for (var i = 0; i < count; i++)
        {
            t[i] = segmentStart + i;
            y[i] = profile[segmentStart + i];
            if (!double.IsFinite(y[i]))
                return Fail("non-finite-sample", 0, false);
            if (y[i] >= saturationHigh) satHighCount++;
            if (y[i] <= saturationLow) satLowCount++;
        }

        // Saturation check inside the strip/gap region
        var insideCount = 0;
        var insideSat = 0;
        for (var i = 0; i < count; i++)
        {
            if (t[i] >= x1 && t[i] <= x2)
            {
                insideCount++;
                if (isBrightStrip && y[i] >= saturationHigh) insideSat++;
                if (!isBrightStrip && y[i] <= saturationLow) insideSat++;
            }
        }
        if (insideCount >= 3 && insideSat >= insideCount)
            return Fail("saturated-plateau", 0, false);

        // Initial parameter estimates: p = [b0, b1, A, x1, x2, sigma1, sigma2]
        var tMid = 0.5 * (t[0] + t[^1]);
        var bgSamples = new List<double>();
        var fgSamples = new List<double>();
        for (var i = 0; i < count; i++)
        {
            if (t[i] < x1 - 1.5 || t[i] > x2 + 1.5) bgSamples.Add(y[i]);
            else if (t[i] > x1 + 0.3 && t[i] < x2 - 0.3) fgSamples.Add(y[i]);
        }

        var b0 = bgSamples.Count > 0 ? bgSamples.Average() : (y[0] + y[^1]) * 0.5;
        var fg = fgSamples.Count > 0 ? fgSamples.Average() : (isBrightStrip ? y.Max() : y.Min());
        var amp = fg - b0;
        if (Math.Abs(amp) < 1.0)
            amp = isBrightStrip ? 50.0 : -50.0;

        // Adaptive initial blur sigma from peak gradient around initial edges
        var maxLocalGrad = 0.0;
        for (var i = 0; i < count - 1; i++)
        {
            if (Math.Abs(t[i] - x1) <= 5 || Math.Abs(t[i] - x2) <= 5)
                maxLocalGrad = Math.Max(maxLocalGrad, Math.Abs(y[i + 1] - y[i]));
        }
        var initSigma = maxLocalGrad > 1e-6
            ? Math.Clamp(Math.Abs(amp) / (Math.Sqrt(2.0 * Math.PI) * maxLocalGrad), 0.55, 4.5)
            : 0.65;

        var p = new double[] { b0, 0.0, amp, x1, x2, initSigma, initSigma };
        var lambda = 1e-3;
        var prevCost = ComputeCost(t, y, tMid, p);
        var converged = false;
        var iter = 0;

        for (iter = 1; iter <= maxIterations; iter++)
        {
            var jtj = new double[7, 7];
            var jtr = new double[7];
            var jac = new double[7];

            for (var i = 0; i < count; i++)
            {
                var pred = EvalModelAndJacobian(t[i], tMid, p, jac);
                var r = y[i] - pred;
                for (var a = 0; a < 7; a++)
                {
                    jtr[a] += jac[a] * r;
                    for (var b = a; b < 7; b++)
                        jtj[a, b] += jac[a] * jac[b];
                }
            }
            for (var a = 0; a < 7; a++)
                for (var b = 0; b < a; b++)
                    jtj[a, b] = jtj[b, a];

            var damped = (double[,])jtj.Clone();
            for (var a = 0; a < 7; a++)
                damped[a, a] += lambda * Math.Max(1.0, damped[a, a]);

            if (!TrySolveLinear7(damped, jtr, out var step))
            {
                lambda *= 10.0;
                continue;
            }

            var candidate = (double[])p.Clone();
            for (var a = 0; a < 7; a++) candidate[a] += step[a];
            candidate[5] = Math.Clamp(candidate[5], 0.15, 10.0);
            candidate[6] = Math.Clamp(candidate[6], 0.15, 10.0);

            if (candidate[4] <= candidate[3] + 0.25)
            {
                lambda *= 10.0;
                continue;
            }

            var newCost = ComputeCost(t, y, tMid, candidate);
            if (newCost <= prevCost)
            {
                var stepNorm = Math.Sqrt(step[3] * step[3] + step[4] * step[4]);
                p = candidate;
                var relDrop = (prevCost - newCost) / Math.Max(1.0, prevCost);
                prevCost = newCost;
                lambda = Math.Max(1e-6, lambda * 0.3);
                if (stepNorm < 1e-5 && relDrop < 1e-7)
                {
                    converged = true;
                    break;
                }
            }
            else
            {
                lambda *= 10.0;
                if (lambda > 1e8) break;
            }
        }

        if (!converged)
        {
            return Fail("joint-esf-iterations-exhausted", iter, iter >= maxIterations);
        }

        // Compute covariance at solution: Cov = (J^T J)^(-1) * sigma_res^2
        var finalJtj = new double[7, 7];
        var jacBuf = new double[7];
        var rss = 0.0;
        for (var i = 0; i < count; i++)
        {
            var pred = EvalModelAndJacobian(t[i], tMid, p, jacBuf);
            var r = y[i] - pred;
            rss += r * r;
            for (var a = 0; a < 7; a++)
                for (var b = a; b < 7; b++)
                    finalJtj[a, b] += jacBuf[a] * jacBuf[b];
        }
        for (var a = 0; a < 7; a++)
            for (var b = 0; b < a; b++)
                finalJtj[a, b] = finalJtj[b, a];

        var dof = Math.Max(1, count - 7);
        var rms = Math.Sqrt(rss / count);
        var sigma2Res = rss / dof;

        if (!TryInvert7(finalJtj, out var inv))
            return Fail("joint-esf-unidentifiable", iter, false);

        var var1 = Math.Max(0.0, inv[3, 3] * sigma2Res);
        var var2 = Math.Max(0.0, inv[4, 4] * sigma2Res);
        var cov12 = inv[3, 4] * sigma2Res;
        var corr = (var1 > 1e-18 && var2 > 1e-18)
            ? Math.Clamp(cov12 / Math.Sqrt(var1 * var2), -1.0, 1.0)
            : 0.0;
        var widthVar = Math.Max(0.0, var1 + var2 - 2.0 * cov12);

        return new JointEsfFitResult(
            Success: true,
            Edge1: p[3],
            Edge2: p[4],
            Width: p[4] - p[3],
            Sigma1: p[5],
            Sigma2: p[6],
            Amplitude: p[2],
            RmsResidual: rms,
            PositionCorrelation: corr,
            WidthStdDev: Math.Sqrt(widthVar),
            IterationsUsed: iter,
            IterationsExhausted: false,
            Reason: "ok");

        JointEsfFitResult Fail(string reason, int iters, bool exhausted) => new(
            false, x1, x2, x2 - x1, 0, 0, 0, double.NaN, 0, double.NaN, iters, exhausted, reason);
    }

    private static double ComputeCost(double[] t, double[] y, double tMid, double[] p)
    {
        var jac = new double[7];
        var sum = 0.0;
        for (var i = 0; i < t.Length; i++)
        {
            var pred = EvalModelAndJacobian(t[i], tMid, p, jac);
            var r = y[i] - pred;
            sum += r * r;
        }
        return sum;
    }

    private static double EvalModelAndJacobian(double ti, double tMid, double[] p, double[] jac)
    {
        // p = [b0, b1, A, x1, x2, s1, s2]
        var b0 = p[0];
        var b1 = p[1];
        var amp = p[2];
        var x1 = p[3];
        var x2 = p[4];
        var s1 = p[5];
        var s2 = p[6];

        var invSqrt2 = 1.0 / Math.Sqrt(2.0);
        var invSqrtPi = 1.0 / Math.Sqrt(Math.PI);

        var z1 = (ti - x1) * invSqrt2 / s1;
        var z2 = (ti - x2) * invSqrt2 / s2;

        var e1 = Erf(z1);
        var e2 = Erf(z2);
        var box = 0.5 * (e1 - e2);

        var pred = b0 + b1 * (ti - tMid) + amp * box;

        var g1 = 2.0 * invSqrtPi * Math.Exp(-z1 * z1); // d(erf(z1))/dz1
        var g2 = 2.0 * invSqrtPi * Math.Exp(-z2 * z2); // d(erf(z2))/dz2

        jac[0] = 1.0;
        jac[1] = ti - tMid;
        jac[2] = box;
        jac[3] = 0.5 * amp * g1 * (-invSqrt2 / s1);
        jac[4] = -0.5 * amp * g2 * (-invSqrt2 / s2);
        jac[5] = 0.5 * amp * g1 * (-z1 / s1);
        jac[6] = -0.5 * amp * g2 * (-z2 / s2);

        return pred;
    }

    public static double Erf(double x)
    {
        // Abramowitz & Stegun 7.1.26 (max error ~1.5e-7)
        var sign = x < 0 ? -1.0 : 1.0;
        var ax = Math.Abs(x);
        const double a1 = 0.254829592;
        const double a2 = -0.284496736;
        const double a3 = 1.421413741;
        const double a4 = -1.453152027;
        const double a5 = 1.061405429;
        const double p = 0.3275911;
        var t = 1.0 / (1.0 + p * ax);
        var y = 1.0 - (((((a5 * t + a4) * t) + a3) * t + a2) * t + a1) * t * Math.Exp(-ax * ax);
        return sign * y;
    }

    private static bool TrySolveLinear7(double[,] a, double[] b, out double[] x)
    {
        x = new double[7];
        var m = new double[7, 8];
        for (var i = 0; i < 7; i++)
        {
            for (var j = 0; j < 7; j++) m[i, j] = a[i, j];
            m[i, 7] = b[i];
        }

        for (var col = 0; col < 7; col++)
        {
            var piv = col;
            var best = Math.Abs(m[col, col]);
            for (var r = col + 1; r < 7; r++)
            {
                if (Math.Abs(m[r, col]) > best) { best = Math.Abs(m[r, col]); piv = r; }
            }
            if (best < 1e-14) return false;
            if (piv != col)
            {
                for (var c = col; c < 8; c++) (m[col, c], m[piv, c]) = (m[piv, c], m[col, c]);
            }
            var diag = m[col, col];
            for (var c = col; c < 8; c++) m[col, c] /= diag;
            for (var r = 0; r < 7; r++)
            {
                if (r == col) continue;
                var f = m[r, col];
                for (var c = col; c < 8; c++) m[r, c] -= f * m[col, c];
            }
        }
        for (var i = 0; i < 7; i++) x[i] = m[i, 7];
        return true;
    }

    private static bool TryInvert7(double[,] a, out double[,] inv)
    {
        inv = new double[7, 7];
        var m = new double[7, 14];
        for (var i = 0; i < 7; i++)
        {
            for (var j = 0; j < 7; j++) m[i, j] = a[i, j];
            m[i, 7 + i] = 1.0;
        }
        for (var col = 0; col < 7; col++)
        {
            var piv = col;
            var best = Math.Abs(m[col, col]);
            for (var r = col + 1; r < 7; r++)
            {
                if (Math.Abs(m[r, col]) > best) { best = Math.Abs(m[r, col]); piv = r; }
            }
            if (best < 1e-14) return false;
            if (piv != col)
            {
                for (var c = 0; c < 14; c++) (m[col, c], m[piv, c]) = (m[piv, c], m[col, c]);
            }
            var diag = m[col, col];
            for (var c = 0; c < 14; c++) m[col, c] /= diag;
            for (var r = 0; r < 7; r++)
            {
                if (r == col) continue;
                var f = m[r, col];
                for (var c = 0; c < 14; c++) m[r, c] -= f * m[col, c];
            }
        }
        for (var i = 0; i < 7; i++)
            for (var j = 0; j < 7; j++)
                inv[i, j] = m[i, 7 + j];
        return true;
    }
}
