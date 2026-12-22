namespace VisionStudio.Algorithms.OpenCv.Measurement;

public enum UncertaintyModelKind
{
    Subtract,
    Add,
    Scale,
    Distance2D,
    Linear
}

public sealed record UncertaintyContribution(
    int Index,
    string SourceId,
    double Jacobian,
    double StandardUncertainty,
    double VarianceContribution);

public sealed record UncertaintyPropagationResult(
    double Value,
    double CombinedStandardUncertainty,
    double CoverageFactor,
    double ExpandedUncertainty,
    double LowerBound,
    double UpperBound,
    string Unit,
    string Method,
    bool EstimateOnly,
    bool MissingSource,
    IReadOnlyList<UncertaintyContribution> Contributions,
    double CorrelationCrossTermVariance);

public static class UncertaintyPropagator
{
    public static double UnitScaleToTarget(string fromUnit, string targetUnit)
    {
        var f = NormalizeUnit(fromUnit);
        var t = NormalizeUnit(targetUnit);
        if (f == t) return 1.0;

        static double ToMeters(string u) => u switch
        {
            "m" => 1.0,
            "mm" => 1e-3,
            "um" or "µm" => 1e-6,
            _ => double.NaN
        };

        var fm = ToMeters(f);
        var tm = ToMeters(t);
        if (!double.IsFinite(fm) || !double.IsFinite(tm))
            throw new ArgumentException($"Incompatible units '{fromUnit}' and '{targetUnit}'.");
        return fm / tm;
    }

    private static string NormalizeUnit(string? unit)
    {
        var u = (unit ?? "").Trim().ToLowerInvariant();
        return u switch
        {
            "μm" => "um",
            _ => u
        };
    }

    public static UncertaintyPropagationResult Propagate(
        IReadOnlyList<double> values,
        IReadOnlyList<double> standardUncertainties,
        UncertaintyModelKind model,
        string targetUnit = "mm",
        IReadOnlyList<string>? inputUnits = null,
        IReadOnlyList<string>? sourceIds = null,
        double[,]? covarianceMatrix = null,
        double[,]? correlationMatrix = null,
        bool independent = false,
        double coverageFactor = 2.0,
        double scaleFactor = 1.0,
        IReadOnlyList<double>? linearWeights = null,
        bool useMonteCarloOnNonLinear = true,
        int monteCarloSamples = 10000,
        int monteCarloSeed = 42,
        bool residualOnlyEstimate = false)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(standardUncertainties);

        if (values.Count == 0 || values.Count != standardUncertainties.Count)
            throw new ArgumentException("values and standardUncertainties must be non-empty and have the same length.");
        if (!double.IsFinite(coverageFactor) || coverageFactor <= 0)
            throw new ArgumentException("coverageFactor must be positive and finite.");
        if (!double.IsFinite(scaleFactor))
            throw new ArgumentException("scaleFactor must be finite.");

        var n = values.Count;
        var scaledValues = new double[n];
        var scaledUnc = new double[n];

        for (var i = 0; i < n; i++)
        {
            if (!double.IsFinite(values[i]))
                throw new ArgumentException($"values[{i}] is not finite.");
            if (!double.IsFinite(standardUncertainties[i]) || standardUncertainties[i] < 0)
                throw new ArgumentException($"standardUncertainties[{i}] must be finite and non-negative.");

            var unitScale = inputUnits is not null && i < inputUnits.Count && !string.IsNullOrWhiteSpace(inputUnits[i])
                ? UnitScaleToTarget(inputUnits[i], targetUnit)
                : 1.0;

            scaledValues[i] = values[i] * unitScale;
            scaledUnc[i] = standardUncertainties[i] * unitScale;
        }

        // Build and validate covariance matrix Sigma (in targetUnit^2)
        double[,] sigma;
        if (covarianceMatrix is not null)
        {
            ValidateSquareMatrix(covarianceMatrix, n, "covariance");
            sigma = new double[n, n];
            for (var i = 0; i < n; i++)
            {
                var scaleI = inputUnits is not null && i < inputUnits.Count && !string.IsNullOrWhiteSpace(inputUnits[i])
                    ? UnitScaleToTarget(inputUnits[i], targetUnit)
                    : 1.0;
                for (var j = 0; j < n; j++)
                {
                    var scaleJ = inputUnits is not null && j < inputUnits.Count && !string.IsNullOrWhiteSpace(inputUnits[j])
                        ? UnitScaleToTarget(inputUnits[j], targetUnit)
                        : 1.0;
                    sigma[i, j] = covarianceMatrix[i, j] * scaleI * scaleJ;
                }
                var expectedVar = scaledUnc[i] * scaledUnc[i];
                if (Math.Abs(sigma[i, i] - expectedVar) > 1e-9 * Math.Max(1.0, expectedVar))
                    throw new ArgumentException($"Covariance diagonal [{i},{i}]={sigma[i, i]} is inconsistent with u[{i}]^2={expectedVar}.");
            }
            EnsurePositiveSemiDefinite(sigma, n, "covariance");
        }
        else if (correlationMatrix is not null)
        {
            ValidateSquareMatrix(correlationMatrix, n, "correlation");
            for (var i = 0; i < n; i++)
            {
                if (Math.Abs(correlationMatrix[i, i] - 1.0) > 1e-9)
                    throw new ArgumentException($"Correlation matrix diagonal [{i},{i}] must be 1.0.");
                for (var j = 0; j < n; j++)
                {
                    if (correlationMatrix[i, j] < -1.0 - 1e-9 || correlationMatrix[i, j] > 1.0 + 1e-9)
                        throw new ArgumentException($"Correlation [{i},{j}]={correlationMatrix[i, j]} out of [-1, 1].");
                }
            }
            EnsurePositiveSemiDefinite(correlationMatrix, n, "correlation");
            sigma = new double[n, n];
            for (var i = 0; i < n; i++)
                for (var j = 0; j < n; j++)
                    sigma[i, j] = correlationMatrix[i, j] * scaledUnc[i] * scaledUnc[j];
        }
        else if (independent || n == 1)
        {
            sigma = new double[n, n];
            for (var i = 0; i < n; i++)
                sigma[i, i] = scaledUnc[i] * scaledUnc[i];
        }
        else
        {
            throw new ArgumentException("Independence must be explicitly declared (independent=true) when no covariance or correlation matrix is provided.");
        }

        var missingSource = sourceIds is null || sourceIds.Count < n || sourceIds.Any(string.IsNullOrWhiteSpace);

        // Evaluate output value and Jacobian J
        double outValue;
        var jacobian = new double[n];
        var method = "gum-linear";

        switch (model)
        {
            case UncertaintyModelKind.Subtract:
                if (n != 2) throw new ArgumentException("Subtract model requires exactly 2 inputs.");
                outValue = scaledValues[0] - scaledValues[1];
                jacobian[0] = 1.0;
                jacobian[1] = -1.0;
                break;

            case UncertaintyModelKind.Add:
                outValue = scaledValues.Sum();
                Array.Fill(jacobian, 1.0);
                break;

            case UncertaintyModelKind.Scale:
                if (n != 1) throw new ArgumentException("Scale model requires exactly 1 input.");
                outValue = scaleFactor * scaledValues[0];
                jacobian[0] = scaleFactor;
                break;

            case UncertaintyModelKind.Linear:
                if (linearWeights is null || linearWeights.Count != n)
                    throw new ArgumentException("Linear model requires linearWeights matching values count.");
                outValue = 0;
                for (var i = 0; i < n; i++)
                {
                    outValue += linearWeights[i] * scaledValues[i];
                    jacobian[i] = linearWeights[i];
                }
                break;

            case UncertaintyModelKind.Distance2D:
                if (n is not (2 or 4))
                    throw new ArgumentException("Distance2D model requires 2 inputs [dx, dy] or 4 inputs [x1, y1, x2, y2].");
                var dx = n == 2 ? scaledValues[0] : scaledValues[2] - scaledValues[0];
                var dy = n == 2 ? scaledValues[1] : scaledValues[3] - scaledValues[1];
                outValue = Math.Sqrt(dx * dx + dy * dy);
                if (outValue <= 1e-12)
                {
                    if (!useMonteCarloOnNonLinear)
                        throw new InvalidOperationException("Distance2D is non-differentiable at zero distance and Monte Carlo is disabled.");

                    var mc = RunMonteCarloDistance2D(scaledValues, sigma, n, monteCarloSamples, monteCarloSeed);
                    var mcExpanded = coverageFactor * mc.StdDev;
                    return new UncertaintyPropagationResult(
                        Value: mc.Mean,
                        CombinedStandardUncertainty: mc.StdDev,
                        CoverageFactor: coverageFactor,
                        ExpandedUncertainty: mcExpanded,
                        LowerBound: mc.Mean - mcExpanded,
                        UpperBound: mc.Mean + mcExpanded,
                        Unit: targetUnit,
                        Method: $"monte-carlo(seed={monteCarloSeed},n={monteCarloSamples})",
                        EstimateOnly: true,
                        MissingSource: missingSource,
                        Contributions: Enumerable.Range(0, n).Select(i => new UncertaintyContribution(
                            i, sourceIds is not null && i < sourceIds.Count ? sourceIds[i] : "", 0, scaledUnc[i], 0)).ToArray(),
                        CorrelationCrossTermVariance: 0);
                }

                if (n == 2)
                {
                    jacobian[0] = dx / outValue;
                    jacobian[1] = dy / outValue;
                }
                else
                {
                    jacobian[0] = -dx / outValue;
                    jacobian[1] = -dy / outValue;
                    jacobian[2] = dx / outValue;
                    jacobian[3] = dy / outValue;
                }
                method = "gum-first-order";
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(model));
        }

        // u^2 = J * Sigma * J^T
        double diagVarianceSum = 0;
        double crossTermSum = 0;
        var contributions = new List<UncertaintyContribution>(n);
        for (var i = 0; i < n; i++)
        {
            var diagTerm = jacobian[i] * jacobian[i] * sigma[i, i];
            diagVarianceSum += diagTerm;
            contributions.Add(new UncertaintyContribution(
                Index: i,
                SourceId: sourceIds is not null && i < sourceIds.Count ? sourceIds[i] : "",
                Jacobian: jacobian[i],
                StandardUncertainty: scaledUnc[i],
                VarianceContribution: diagTerm));

            for (var j = 0; j < n; j++)
            {
                if (i == j) continue;
                crossTermSum += jacobian[i] * jacobian[j] * sigma[i, j];
            }
        }

        var totalVariance = Math.Max(0.0, diagVarianceSum + crossTermSum);
        // Clamp tiny numerical noise when rho = +1/-1 cancels exactly
        if (totalVariance < 1e-24) totalVariance = 0.0;

        var u = Math.Sqrt(totalVariance);
        var expanded = coverageFactor * u;

        return new UncertaintyPropagationResult(
            Value: outValue,
            CombinedStandardUncertainty: u,
            CoverageFactor: coverageFactor,
            ExpandedUncertainty: expanded,
            LowerBound: outValue - expanded,
            UpperBound: outValue + expanded,
            Unit: targetUnit,
            Method: method,
            EstimateOnly: residualOnlyEstimate,
            MissingSource: missingSource,
            Contributions: contributions,
            CorrelationCrossTermVariance: crossTermSum);
    }

    private static (double Mean, double StdDev) RunMonteCarloDistance2D(
        double[] values, double[,] sigma, int n, int samples, int seed)
    {
        var rng = new Random(seed);
        var chol = CholeskyWithJitter(sigma, n);
        var z = new double[n];
        var draw = new double[n];
        var sum = 0.0;
        var sumSq = 0.0;

        for (var s = 0; s < samples; s++)
        {
            for (var i = 0; i < n; i++)
            {
                var u1 = 1.0 - rng.NextDouble();
                var u2 = 1.0 - rng.NextDouble();
                z[i] = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            }
            for (var i = 0; i < n; i++)
            {
                var acc = values[i];
                for (var k = 0; k <= i; k++) acc += chol[i, k] * z[k];
                draw[i] = acc;
            }
            var dx = n == 2 ? draw[0] : draw[2] - draw[0];
            var dy = n == 2 ? draw[1] : draw[3] - draw[1];
            var d = Math.Sqrt(dx * dx + dy * dy);
            sum += d;
            sumSq += d * d;
        }

        var mean = sum / samples;
        var varVal = Math.Max(0.0, sumSq / samples - mean * mean);
        return (mean, Math.Sqrt(varVal));
    }

    private static double[,] CholeskyWithJitter(double[,] matrix, int n)
    {
        var l = new double[n, n];
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j <= i; j++)
            {
                var sum = matrix[i, j];
                for (var k = 0; k < j; k++) sum -= l[i, k] * l[j, k];
                if (i == j)
                {
                    l[i, j] = sum > 0 ? Math.Sqrt(sum) : 0.0;
                }
                else
                {
                    l[i, j] = l[j, j] > 1e-15 ? sum / l[j, j] : 0.0;
                }
            }
        }
        return l;
    }

    private static void ValidateSquareMatrix(double[,] matrix, int n, string name)
    {
        if (matrix.GetLength(0) != n || matrix.GetLength(1) != n)
            throw new ArgumentException($"{name} matrix must be {n}x{n}.");
        for (var i = 0; i < n; i++)
        {
            for (var j = i; j < n; j++)
            {
                if (!double.IsFinite(matrix[i, j]) || !double.IsFinite(matrix[j, i]))
                    throw new ArgumentException($"{name} matrix contains non-finite entry.");
                if (Math.Abs(matrix[i, j] - matrix[j, i]) > 1e-10)
                    throw new ArgumentException($"{name} matrix is not symmetric at [{i},{j}].");
            }
        }
    }

    private static void EnsurePositiveSemiDefinite(double[,] matrix, int n, string name)
    {
        // Jacobi eigenvalue check for small matrices
        var a = (double[,])matrix.Clone();
        for (var iter = 0; iter < 50 * n * n; iter++)
        {
            var maxVal = 0.0;
            int p = 0, q = 0;
            for (var i = 0; i < n; i++)
                for (var j = i + 1; j < n; j++)
                    if (Math.Abs(a[i, j]) > maxVal) { maxVal = Math.Abs(a[i, j]); p = i; q = j; }
            if (maxVal < 1e-12) break;

            var app = a[p, p];
            var aqq = a[q, q];
            var apq = a[p, q];
            var phi = 0.5 * Math.Atan2(2.0 * apq, aqq - app);
            var c = Math.Cos(phi);
            var s = Math.Sin(phi);

            for (var i = 0; i < n; i++)
            {
                if (i == p || i == q) continue;
                var aip = a[i, p];
                var aiq = a[i, q];
                a[i, p] = a[p, i] = c * aip - s * aiq;
                a[i, q] = a[q, i] = s * aip + c * aiq;
            }
            a[p, p] = c * c * app - 2 * s * c * apq + s * s * aqq;
            a[q, q] = s * s * app + 2 * s * c * apq + c * c * aqq;
            a[p, q] = a[q, p] = 0.0;
        }

        for (var i = 0; i < n; i++)
        {
            if (a[i, i] < -1e-9)
                throw new ArgumentException($"{name} matrix is not positive semi-definite (min eigenvalue ~ {a[i, i]}).");
        }
    }
}
