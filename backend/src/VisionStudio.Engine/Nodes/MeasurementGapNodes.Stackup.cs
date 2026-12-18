using System.Text.Json;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ToleranceStackupNode : IVisionNodeExecutor
{
    public string Type => "tolerance.stackup";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var method = node.GetString("method", "worstCase").ToLowerInvariant();
        if (method is not ("worstcase" or "rss" or "montecarlo"))
            throw new InvalidOperationException($"tolerance.stackup method '{method}' is not supported (worstCase | rss | monteCarlo).");
        var gateMode = node.GetString("gateMode", "nominal").Trim().ToLowerInvariant();
        if (gateMode is not ("nominal" or "interval"))
            throw new InvalidOperationException("tolerance.stackup gateMode must be nominal or interval.");
        var unit = CoordinateValidation.RequireNonEmpty(node.GetString("unit", "mm"), "tolerance.stackup unit");
        if (unit.Length > 16) throw new InvalidOperationException("tolerance.stackup unit must be 1..16 characters.");
        var target = node.GetDouble("targetNominal", 0);
        var tolerance = node.GetDouble("tolerance", 0);
        if (!double.IsFinite(target) || !double.IsFinite(tolerance) || tolerance < 0)
            throw new InvalidOperationException("tolerance.stackup targetNominal and tolerance must be finite, tolerance >= 0 (0 disables the gate).");
        var monteCarloSamples = node.GetInt("monteCarloSamples", 20000);
        if (monteCarloSamples is < 100 or > 500000)
            throw new InvalidOperationException("tolerance.stackup monteCarloSamples must be within 100..500000.");
        var monteCarloSeed = node.GetInt("monteCarloSeed", 12345);
        if (monteCarloSeed is < 0 or > int.MaxValue)
            throw new InvalidOperationException("tolerance.stackup monteCarloSeed must be within 0..2147483647.");
        var confidence = node.GetDouble("confidenceLevel", 0.95);
        if (!double.IsFinite(confidence) || confidence is < 0.5 or > 0.999)
            throw new InvalidOperationException("tolerance.stackup confidenceLevel must be within 0.5..0.999.");

        var json = node.GetString("contributionsJson", "[]");
        if (json.Length > 65536) throw new InvalidOperationException("tolerance.stackup contributions JSON exceeds 64 KiB.");
        List<Contribution> contributions;
        try
        {
            contributions = JsonSerializer.Deserialize<List<Contribution>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch (JsonException ex) { throw new InvalidOperationException("tolerance.stackup contributionsJson must be an array of {name, nominal, plus, minus, sign}.", ex); }
        if (contributions.Count == 0) throw new InvalidOperationException("tolerance.stackup needs at least one contribution.");
        if (contributions.Count > 64) throw new InvalidOperationException("tolerance.stackup supports at most 64 contributions.");
        if (contributions.Any(item => item is null)) throw new InvalidOperationException("tolerance.stackup contributions must be objects.");

        // a..f 覆盖前六个贡献的名义值：把上游实测值接进尺寸链，而不必改 JSON
        var ports = new[] { "a", "b", "c", "d", "e", "f" };
        var wiredPorts = new bool[ports.Length];
        var connectionMask = new List<string>(ports.Length);
        for (var i = 0; i < ports.Length && i < contributions.Count; i++)
        {
            wiredPorts[i] = context.TryGetValue(ports[i], out _);
            if (wiredPorts[i]) contributions[i].Nominal = context.RequireNumber(ports[i]);
            connectionMask.Add($"{ports[i]}={(wiredPorts[i] ? "port" : "json")}");
        }
        var wiredCount = wiredPorts.Count(wired => wired);
        var nominalSource = wiredCount == 0 ? "json"
            : wiredCount == Math.Min(ports.Length, contributions.Count) ? "ports"
            : "mixed";
        foreach (var c in contributions)
        {
            if (!double.IsFinite(c.Nominal) || !double.IsFinite(c.Plus) || !double.IsFinite(c.Minus) || c.Plus < 0 || c.Minus < 0)
                throw new InvalidOperationException($"tolerance.stackup contribution '{c.Name}' has non-finite values or negative tolerances.");
            if (c.Sign is not (1 or -1)) throw new InvalidOperationException($"tolerance.stackup contribution '{c.Name}' sign must be +1 or -1.");
        }

        // 相关系数矩阵：支持完整 n×n 矩阵或 {i,j,rho} 稀疏对；非对角全零视为独立。
        var correlationsJson = node.GetString("correlationsJson", "[]");
        if (correlationsJson.Length > 65536) throw new InvalidOperationException("tolerance.stackup correlationsJson exceeds 64 KiB.");
        var correlationsProvided = false;
        var correlationMatrix = ParseCorrelations(correlationsJson, contributions.Count, out correlationsProvided);
        var hasCorrelations = correlationMatrix is not null;
        var chol = hasCorrelations ? Cholesky(correlationMatrix!, out _) : null;

        var nominal = contributions.Sum(c => c.Sign * c.Nominal);
        var rssMean = nominal;
        var upper = 0.0; var lower = 0.0; var sigmaTotal = 0.0;
        var sigmas = new double[contributions.Count];
        for (var index = 0; index < contributions.Count; index++)
        {
            var c = contributions[index];
            var plus = c.Sign > 0 ? c.Plus : c.Minus;
            var minus = c.Sign > 0 ? c.Minus : c.Plus;
            upper += c.Sign * c.Nominal + plus;
            lower += c.Sign * c.Nominal - minus;
            // 非对称公差带的中心偏移不能丢；RSS 报告围绕实际分布中心，而不是标称值。
            rssMean += c.Sign * (c.Plus - c.Minus) / 2;
            sigmas[index] = c.Plus / 6 + c.Minus / 6;
        }
        var rssVariance = 0.0;
        if (hasCorrelations)
        {
            for (var i = 0; i < sigmas.Length; i++)
                for (var j = 0; j < sigmas.Length; j++)
                    rssVariance += correlationMatrix![i][j] * sigmas[i] * sigmas[j];
            // 数值上应 >= 0；Cholesky 已校验 PSD，这里只防 -1e-18 舍入。
            rssVariance = Math.Max(0, rssVariance);
            sigmaTotal = Math.Sqrt(rssVariance);
        }
        else
        {
            foreach (var sigma in sigmas) sigmaTotal = double.Hypot(sigmaTotal, sigma);
            rssVariance = sigmaTotal * sigmaTotal;
        }
        var rssTolerance = 6 * sigmaTotal;
        var useRss = method == "rss";
        var useMonteCarlo = method == "montecarlo";
        var useStatistical = useRss || useMonteCarlo;
        // RSS/MC 把每个全公差带当成六西格玛；RSS 还要求独立（或显式给出相关系数矩阵）前提声明。
        var assumeIndependent = node.GetBool("assumeIndependent", false);
        var assumeSixSigma = node.GetBool("assumeSixSigma", false);
        if (hasCorrelations && assumeIndependent)
            throw new InvalidOperationException("tolerance.stackup cannot declare assumeIndependent=true when correlationsJson contains non-zero correlations.");
        var assumptionsDeclared = !useStatistical || (assumeSixSigma && (hasCorrelations || assumeIndependent));
        var limitModel = !useStatistical ? "worstCase"
            : useMonteCarlo ? (hasCorrelations ? "monteCarloCorrelated" : "monteCarloIndependent")
            : hasCorrelations ? "correlatedThreeSigmaWithMeanShift" : "independentThreeSigmaWithMeanShift";
        var reportedUpper = useRss ? rssMean + 3 * sigmaTotal : upper;
        var reportedLower = useRss ? rssMean - 3 * sigmaTotal : lower;

        var monteCarloMean = double.NaN;
        var monteCarloStdDev = double.NaN;
        var monteCarloLower = double.NaN;
        var monteCarloUpper = double.NaN;
        if (useMonteCarlo)
        {
            var samples = SampleChain(contributions, sigmas, chol, correlationMatrix != null, rssMean, monteCarloSamples, monteCarloSeed);
            monteCarloMean = samples.Average();
            var sumSq = 0.0;
            for (var i = 0; i < samples.Length; i++) { var d = samples[i] - monteCarloMean; sumSq += d * d; }
            monteCarloStdDev = samples.Length > 1 ? Math.Sqrt(sumSq / (samples.Length - 1)) : 0;
            Array.Sort(samples);
            var alpha = (1 - confidence) / 2;
            monteCarloLower = Quantile(samples, alpha);
            monteCarloUpper = Quantile(samples, 1 - alpha);
            reportedUpper = monteCarloUpper;
            reportedLower = monteCarloLower;
        }

        var gap = gateMode == "interval"
            ? Math.Max(Math.Abs(reportedLower - target), Math.Abs(reportedUpper - target))
            : Math.Abs(nominal - target);
        var gateEnabled = tolerance > 0;
        var margin = gateEnabled ? tolerance - gap : 0;
        var statisticalPass = gateEnabled && gap <= tolerance;
        var within = statisticalPass && assumptionsDeclared;
        var utilization = gateEnabled ? gap / tolerance : 0;
        var evaluationState = !gateEnabled || !assumptionsDeclared ? "not-evaluated" : within ? "pass" : "fail";
        var reason = !gateEnabled ? "tolerance-disabled"
            : !assumptionsDeclared ? "assumptions-undeclared"
            : within ? "ok" : "exceeded";
        var assumptionWarnings = assumptionsDeclared
            ? null
            : "RSS/Monte Carlo treat each full tolerance width as six sigma. Declare assumeSixSigma=true and either assumeIndependent=true or supply a non-zero correlation matrix before using this limit for release.";
        var reportedValues = new List<double> { nominal, upper, lower, rssTolerance, rssMean, reportedUpper, reportedLower, gap, margin, utilization };
        if (useMonteCarlo) reportedValues.AddRange([monteCarloMean, monteCarloStdDev, monteCarloLower, monteCarloUpper]);
        if (!reportedValues.All(double.IsFinite))
            throw new InvalidOperationException("tolerance.stackup calculation exceeded the supported numeric range.");

        var shares = contributions.Select((c, index) =>
        {
            var sigma = sigmas[index];
            var signedNominal = c.Sign * c.Nominal;
            var upperContribution = signedNominal + (c.Sign > 0 ? c.Plus : c.Minus);
            var lowerContribution = signedNominal - (c.Sign > 0 ? c.Minus : c.Plus);
            var item = new Dictionary<string, object?>
            {
                ["schemaVersion"] = 1, ["unit"] = unit,
                ["name"] = c.Name, ["sign"] = c.Sign, ["nominal"] = Math.Round(signedNominal, 6),
                ["signedNominal"] = Math.Round(signedNominal, 6),
                // 图纸口径的上下偏差与符号无关，单独保留，避免审查时从 sign 反推。
                ["plusDeviation"] = Math.Round(c.Plus, 6), ["minusDeviation"] = Math.Round(c.Minus, 6),
                ["upper"] = Math.Round(c.Sign > 0 ? c.Plus : c.Minus, 6),
                ["lower"] = Math.Round(c.Sign > 0 ? c.Minus : c.Plus, 6),
                // 该环对尺寸链极值的带符号贡献：直接相加即可复核 worstCaseMax/Min。
                ["upperContribution"] = Math.Round(upperContribution, 6),
                ["lowerContribution"] = Math.Round(lowerContribution, 6),
                ["sigma"] = Math.Round(sigma, 6),
                ["nominalSource"] = index < wiredPorts.Length && wiredPorts[index] ? "port" : "json"
            };
            if (!useStatistical) return item;
            var ratio = sigmaTotal > 0 ? sigma / sigmaTotal : 0;
            item["varianceShare"] = Math.Round(ratio * ratio, 6);
            if (hasCorrelations)
            {
                var covariance = 0.0;
                for (var j = 0; j < sigmas.Length; j++) covariance += correlationMatrix![index][j] * sigmas[index] * sigmas[j];
                item["covarianceShare"] = rssVariance > 0 ? Math.Round(covariance / rssVariance, 6) : 0;
            }
            return item;
        }).ToArray();
        var contributorSigmasJson = JsonSerializer.Serialize(contributions.Select((c, index) => new
        {
            name = c.Name,
            sigma = Math.Round(sigmas[index], 6),
            nominalSource = index < wiredPorts.Length && wiredPorts[index] ? "port" : "json",
            sign = c.Sign
        }));
        var correlationMatrixJson = hasCorrelations
            ? JsonSerializer.Serialize(correlationMatrix!.Select(row => row.Select(value => Math.Round(value, 6)).ToArray()).ToArray())
            : "[]";

        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("method", method),
            ("contributorCount", contributions.Count), ("nominal", nominal), ("upper", reportedUpper),
            ("lower", reportedLower), ("rssMean", rssMean), ("rssTolerance", rssTolerance),
            ("rssVariance", rssVariance), ("rssSigma", sigmaTotal),
            ("correlationMatrixProvided", correlationsProvided), ("correlationsUsed", hasCorrelations),
            ("margin", margin), ("withinTolerance", within),
            ("limitModel", limitModel), ("gateMode", gateMode), ("gateEnabled", gateEnabled), ("evaluatedDeviation", gap),
            ("unit", unit), ("assumptionsDeclared", assumptionsDeclared), ("assumeIndependent", assumeIndependent),
            ("assumeSixSigma", assumeSixSigma), ("nominalSource", nominalSource), ("evaluationState", evaluationState),
            ("monteCarloSampleCount", useMonteCarlo ? monteCarloSamples : 0),
            ("monteCarloSeed", useMonteCarlo ? monteCarloSeed : 0),
            ("confidenceLevel", useMonteCarlo ? confidence : 0),
            ("reason", reason));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true), ["contributorCount"] = VisionValue.Integer(contributions.Count),
            ["nominal"] = VisionValue.Double(nominal), ["worstCaseMax"] = VisionValue.Double(upper),
            ["worstCaseMin"] = VisionValue.Double(lower), ["rssMean"] = VisionValue.Double(rssMean),
            ["rssTolerance"] = VisionValue.Double(rssTolerance),
            ["rssVariance"] = VisionValue.Double(rssVariance), ["rssSigma"] = VisionValue.Double(sigmaTotal),
            ["upperLimit"] = VisionValue.Double(reportedUpper), ["lowerLimit"] = VisionValue.Double(reportedLower),
            ["margin"] = VisionValue.Double(margin), ["utilization"] = VisionValue.Double(utilization),
            ["limitModel"] = VisionValue.String(limitModel), ["gateMode"] = VisionValue.String(gateMode),
            ["gateEnabled"] = VisionValue.Boolean(gateEnabled), ["evaluatedDeviation"] = VisionValue.Double(gap),
            ["unit"] = VisionValue.String(unit), ["contributionSchemaVersion"] = VisionValue.Integer(1),
            ["assumptionsDeclared"] = VisionValue.Boolean(assumptionsDeclared),
            ["correlationMatrixProvided"] = VisionValue.Boolean(correlationsProvided),
            ["correlationsUsed"] = VisionValue.Boolean(hasCorrelations),
            ["correlationMatrixJson"] = VisionValue.String(correlationMatrixJson),
            ["nominalSource"] = VisionValue.String(nominalSource),
            ["connectionMask"] = VisionValue.String(string.Join(",", connectionMask)),
            ["contributorSigmasJson"] = VisionValue.String(contributorSigmasJson),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["reason"] = VisionValue.String(reason),
            ["contributionsJson"] = VisionValue.String(JsonSerializer.Serialize(shares)),
            ["withinTolerance"] = VisionValue.Boolean(within), ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (useMonteCarlo)
        {
            outputs["monteCarloSampleCount"] = VisionValue.Integer(monteCarloSamples);
            outputs["monteCarloSeed"] = VisionValue.Integer(monteCarloSeed);
            outputs["monteCarloMean"] = VisionValue.Double(monteCarloMean);
            outputs["monteCarloStdDev"] = VisionValue.Double(monteCarloStdDev);
            outputs["monteCarloLower"] = VisionValue.Double(monteCarloLower);
            outputs["monteCarloUpper"] = VisionValue.Double(monteCarloUpper);
            outputs["confidenceLevel"] = VisionValue.Double(confidence);
        }
        var summary = new Dictionary<string, object?>
        {
            ["found"] = true, ["method"] = method, ["nominal"] = nominal, ["worstCaseMax"] = upper,
            ["worstCaseMin"] = lower, ["rssMean"] = rssMean, ["rssTolerance"] = rssTolerance,
            ["rssVariance"] = rssVariance, ["rssSigma"] = sigmaTotal,
            ["correlationsUsed"] = hasCorrelations, ["correlationMatrixProvided"] = correlationsProvided,
            ["correlationMatrixJson"] = correlationMatrixJson,
            ["margin"] = margin, ["lowerLimit"] = reportedLower, ["upperLimit"] = reportedUpper,
            ["limitModel"] = limitModel, ["gateMode"] = gateMode, ["gateEnabled"] = gateEnabled,
            ["evaluatedDeviation"] = gap, ["unit"] = unit, ["contributionSchemaVersion"] = 1,
            ["contributionsJson"] = JsonSerializer.Serialize(shares),
            ["assumptionsDeclared"] = assumptionsDeclared, ["assumptionWarnings"] = assumptionWarnings,
            ["nominalSource"] = nominalSource, ["connectionMask"] = string.Join(",", connectionMask),
            ["evaluationState"] = evaluationState, ["reason"] = reason,
            ["utilization"] = utilization, ["contributorCount"] = contributions.Count,
            ["withinTolerance"] = within, ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
        };
        if (useMonteCarlo)
        {
            summary["monteCarloSampleCount"] = monteCarloSamples;
            summary["monteCarloSeed"] = monteCarloSeed;
            summary["monteCarloMean"] = monteCarloMean;
            summary["monteCarloStdDev"] = monteCarloStdDev;
            summary["monteCarloLower"] = monteCarloLower;
            summary["monteCarloUpper"] = monteCarloUpper;
            summary["confidenceLevel"] = confidence;
        }
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    /// <summary>解析相关矩阵：完整 n×n 数组或 {i,j,rho} 对列表；单位矩阵或无相关返回 null。</summary>
    private static double[][]? ParseCorrelations(string json, int count, out bool provided)
    {
        provided = false;
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidOperationException("tolerance.stackup correlationsJson must be a JSON matrix or a list of {i,j,rho} pairs.", ex); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("tolerance.stackup correlationsJson must be a JSON array.");
            if (root.GetArrayLength() == 0) return null;
            provided = true;
            var matrix = new double[count][];
            for (var i = 0; i < count; i++)
            {
                matrix[i] = new double[count];
                matrix[i][i] = 1;
            }
            var first = root[0];
            if (first.ValueKind == JsonValueKind.Array)
            {
                if (root.GetArrayLength() != count)
                    throw new InvalidOperationException($"tolerance.stackup correlationsJson matrix must be {count}x{count} to match contributorCount.");
                for (var i = 0; i < count; i++)
                {
                    var row = root[i];
                    if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != count)
                        throw new InvalidOperationException($"tolerance.stackup correlationsJson row {i} must have {count} entries.");
                    for (var j = 0; j < count; j++)
                    {
                        if (row[j].ValueKind != JsonValueKind.Number || !row[j].TryGetDouble(out var value) || !double.IsFinite(value))
                            throw new InvalidOperationException($"tolerance.stackup correlationsJson[{i}][{j}] must be a finite number.");
                        if (value is < -1 or > 1)
                            throw new InvalidOperationException($"tolerance.stackup correlationsJson[{i}][{j}] must be within -1..1.");
                        matrix[i][j] = value;
                    }
                }
            }
            else if (first.ValueKind == JsonValueKind.Object)
            {
                var seen = new HashSet<(int, int)>();
                foreach (var item in root.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new InvalidOperationException("tolerance.stackup correlationsJson pairs must be objects {i,j,rho}.");
                    if (!item.TryGetProperty("i", out var iElement) || !iElement.TryGetInt32(out var i)
                        || !item.TryGetProperty("j", out var jElement) || !jElement.TryGetInt32(out var j)
                        || !item.TryGetProperty("rho", out var rhoElement) || !rhoElement.TryGetDouble(out var rho))
                        throw new InvalidOperationException("tolerance.stackup correlationsJson pair needs integer i, j and numeric rho.");
                    if (i < 0 || i >= count || j < 0 || j >= count)
                        throw new InvalidOperationException($"tolerance.stackup correlationsJson pair index ({i},{j}) is outside 0..{count - 1}.");
                    if (!double.IsFinite(rho) || rho is < -1 or > 1)
                        throw new InvalidOperationException($"tolerance.stackup correlationsJson pair ({i},{j}) rho must be within -1..1.");
                    if (i == j)
                    {
                        if (Math.Abs(rho - 1) > 1e-9)
                            throw new InvalidOperationException($"tolerance.stackup correlationsJson diagonal ({i},{i}) must be 1.");
                        continue;
                    }
                    var key = (Math.Min(i, j), Math.Max(i, j));
                    if (!seen.Add(key))
                        throw new InvalidOperationException($"tolerance.stackup correlationsJson pair ({i},{j}) is duplicated.");
                    matrix[i][j] = rho;
                    matrix[j][i] = rho;
                }
            }
            else throw new InvalidOperationException("tolerance.stackup correlationsJson must be a matrix or a list of {i,j,rho} pairs.");

            for (var i = 0; i < count; i++)
            {
                if (Math.Abs(matrix[i][i] - 1) > 1e-9)
                    throw new InvalidOperationException($"tolerance.stackup correlationsJson diagonal ({i},{i}) must be 1.");
                for (var j = i + 1; j < count; j++)
                    if (Math.Abs(matrix[i][j] - matrix[j][i]) > 1e-9)
                        throw new InvalidOperationException($"tolerance.stackup correlationsJson must be symmetric at ({i},{j}).");
            }
            var anyOffDiagonal = false;
            for (var i = 0; i < count && !anyOffDiagonal; i++)
                for (var j = i + 1; j < count; j++)
                    if (Math.Abs(matrix[i][j]) > 1e-12) { anyOffDiagonal = true; break; }
            if (!anyOffDiagonal) return null;
            return matrix;
        }
    }

    /// <summary>Cholesky 分解校验半正定并给出采样用的下三角因子；非半正定直接拒绝。</summary>
    private static double[][] Cholesky(double[][] matrix, out bool positiveDefinite)
    {
        var n = matrix.Length;
        var lower = new double[n][];
        for (var i = 0; i < n; i++) lower[i] = new double[n];
        positiveDefinite = true;
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j <= i; j++)
            {
                var sum = matrix[i][j];
                for (var k = 0; k < j; k++) sum -= lower[i][k] * lower[j][k];
                if (i == j)
                {
                    if (sum < -1e-9)
                        throw new InvalidOperationException("tolerance.stackup correlationsJson must be positive semidefinite.");
                    if (sum <= 1e-12) positiveDefinite = false;
                    lower[i][i] = sum > 0 ? Math.Sqrt(sum) : 0;
                }
                else
                {
                    if (lower[j][j] <= 1e-12)
                    {
                        if (Math.Abs(sum) > 1e-7)
                            throw new InvalidOperationException("tolerance.stackup correlationsJson must be positive semidefinite.");
                        lower[i][j] = 0;
                    }
                    else lower[i][j] = sum / lower[j][j];
                }
            }
        }
        return lower;
    }

    /// <summary>确定性蒙特卡洛：按均值偏移 + σ_i 与相关矩阵的联合正态抽样，返回尺寸链样本。</summary>
    private static double[] SampleChain(IReadOnlyList<Contribution> contributions, double[] sigmas,
        double[][]? chol, bool correlated, double rssMean, int sampleCount, int seed)
    {
        var n = contributions.Count;
        var signs = new int[n];
        for (var i = 0; i < n; i++) signs[i] = contributions[i].Sign;
        var rng = new DeterministicNormal(seed);
        var z = new double[n];
        var values = new double[sampleCount];
        for (var s = 0; s < sampleCount; s++)
        {
            for (var i = 0; i < n; i++) z[i] = rng.Next();
            // 链值 = 标称链 + 各环均值偏移 + 各环 σ_i * 相关正态；rssMean 已含标称与偏移项。
            var sample = rssMean;
            for (var i = 0; i < n; i++)
            {
                double value;
                if (correlated && chol is not null)
                {
                    value = 0;
                    // 相关标准正态 = L * z（Cholesky 下三角因子）
                    for (var k = 0; k <= i; k++) value += chol[i][k] * z[k];
                }
                else value = z[i];
                sample += signs[i] * sigmas[i] * value;
            }
            values[s] = sample;
        }
        return values;
    }

    private static double Quantile(double[] sorted, double probability)
    {
        if (sorted.Length == 0) return 0;
        var position = Math.Clamp(probability, 0, 1) * (sorted.Length - 1);
        var low = (int)Math.Floor(position);
        var high = Math.Min(sorted.Length - 1, low + 1);
        var fraction = position - low;
        return sorted[low] + (sorted[high] - sorted[low]) * fraction;
    }

    /// <summary>xorshift 确定性标准正态（Box-Muller 成对消耗），同种子同结果，跨运行不依赖 System.Random 实现。</summary>
    private struct DeterministicNormal
    {
        private ulong _state;
        private double _spare;
        private bool _hasSpare;

        public DeterministicNormal(int seed)
        {
            _state = (ulong)(uint)seed * 6364136223846793005UL + 1442695040888963407UL;
            if (_state == 0) _state = 0x9E3779B97F4A7C15UL;
            _spare = 0;
            _hasSpare = false;
        }

        public double Next()
        {
            if (_hasSpare) { _hasSpare = false; return _spare; }
            double u1, u2;
            do { u1 = NextUniform(); } while (u1 <= 1e-15);
            u2 = NextUniform();
            var magnitude = Math.Sqrt(-2.0 * Math.Log(u1));
            var angle = 2.0 * Math.PI * u2;
            _spare = magnitude * Math.Sin(angle);
            _hasSpare = true;
            return magnitude * Math.Cos(angle);
        }

        private double NextUniform()
        {
            _state ^= _state << 13;
            _state ^= _state >> 7;
            _state ^= _state << 17;
            return ((_state >> 11) + 0.5) * (1.0 / 9007199254740992.0);
        }
    }

    private sealed class Contribution
    {
        public string Name { get; set; } = "c";
        public double Nominal { get; set; }
        public double Plus { get; set; }
        public double Minus { get; set; }
        public int Sign { get; set; } = 1;
    }
}

public sealed class DatumReferenceFrameNode : IVisionNodeExecutor
{
    public string Type => "tolerance.drf";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var name = CoordinateValidation.RequireNonEmpty(node.GetString("datumName", "A|B"), "datumName");
        if (name.Length > 32) throw new InvalidOperationException("tolerance.drf datumName must be at most 32 characters.");
        var limit = node.GetDouble("maxOrthogonalityErrorDeg", 0);
        if (!double.IsFinite(limit) || limit is < 0 or > 90) throw new InvalidOperationException("tolerance.drf maxOrthogonalityErrorDeg must be within 0..90 (0 disables the gate).");
        var flip = node.GetBool("flipAxis", false);
        var unit = CoordinateValidation.RequireNonEmpty(node.GetString("unit", "px"), "unit");

        var primary = ToleranceGeometry.Line(context, "primary");
        var secondary = ToleranceGeometry.Line(context, "secondary");
        var cross = primary.X * secondary.Y - primary.Y * secondary.X;
        if (Math.Abs(cross) < 1e-9)
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "parallel-datums", nodeType: Type));

        // 两条近似平行的线交点对方向误差极敏感：条件数 = 1/|sinθ| 给出放大倍率，
        // 再配上“交点到两条实测线段的距离”，才够判断这个原点是否还能实用。
        var maxConditionNumber = node.GetDouble("maxConditionNumber", 0);
        var maxIntersectionDistance = node.GetDouble("maxIntersectionDistance", 0);
        if (!double.IsFinite(maxConditionNumber) || maxConditionNumber < 0 ||
            !double.IsFinite(maxIntersectionDistance) || maxIntersectionDistance < 0)
            throw new InvalidOperationException(
                "tolerance.drf maxConditionNumber and maxIntersectionDistance must be finite and >= 0 (0 disables).");

        // 两条基准线的交点即基准系原点（A|B 交点），不是投影点
        var t = ((secondary.Line.Start.X - primary.Line.Start.X) * secondary.Y - (secondary.Line.Start.Y - primary.Line.Start.Y) * secondary.X) / cross;
        var origin = new VisionPoint2D(primary.Line.Start.X + t * primary.X, primary.Line.Start.Y + t * primary.Y);
        ToleranceGeometry.Finite(origin.X, origin.Y);
        var angle = primary.Line.AngleDeg;
        // 基准 B 相对基准 A 的正交误差：|90 - 两线夹角|
        var cosine = Math.Clamp(Math.Abs(primary.X * secondary.X + primary.Y * secondary.Y), 0, 1);
        var orthogonality = Math.Abs(90 - Math.Acos(cosine) * 180 / Math.PI);
        var secondaryAngle = secondary.Line.AngleDeg;

        double? originOffset = null;
        var tertiaryProvided = context.TryGetValue("tertiary", out var tertiaryValue);
        if (tertiaryProvided)
        {
            var tertiary = tertiaryValue.Require<VisionPoint2D>("tertiary");
            ToleranceGeometry.Finite(tertiary.X, tertiary.Y);
            originOffset = (tertiary.X - origin.X) * primary.X + (tertiary.Y - origin.Y) * primary.Y;
        }
        var pose = new VisionPose2D(origin.X, origin.Y, flip ? angle + 180 : angle);
        var within = limit <= 0 || orthogonality <= limit;
        var allowOriginExtrapolation = node.GetBool("allowOriginExtrapolation", false);

        var conditionNumber = 1d / Math.Abs(cross);
        var intersectionDistanceA = PointToSegmentDistance(origin, primary.Line);
        var intersectionDistanceB = PointToSegmentDistance(origin, secondary.Line);
        var intersectionDistanceToSegments = Math.Max(intersectionDistanceA, intersectionDistanceB);
        // 关闭距离门时也要报告交点是否落在两条实测线段内：外推原点不能默认放行。
        var tPrimary = ProjectionT(origin, primary.Line);
        var tSecondary = ProjectionT(origin, secondary.Line);
        var originWithinMeasuredSegments = tPrimary is >= -1e-9 and <= 1 + 1e-9 && tSecondary is >= -1e-9 and <= 1 + 1e-9;
        var conditionExceeded = maxConditionNumber > 0 && conditionNumber > maxConditionNumber;
        var distanceExceeded = maxIntersectionDistance > 0 && intersectionDistanceToSegments > maxIntersectionDistance;
        var originUnreliable = conditionExceeded || distanceExceeded || !originWithinMeasuredSegments && !allowOriginExtrapolation;
        // 几何可构造 ≠ 基准可用：交点飘到线段之外时位姿仍能算出来，但不能再拿去放行。
        var datumValid = within && !originUnreliable;

        var payload = JsonSerializer.Serialize(new
        {
            name, origin = new { x = Math.Round(origin.X, 6), y = Math.Round(origin.Y, 6) },
            primaryAngleDeg = Math.Round(angle, 6), secondaryAngleDeg = Math.Round(secondaryAngle, 6),
            orthogonalityErrorDeg = Math.Round(orthogonality, 6), unit, flipped = flip,
            conditionNumber = Math.Round(conditionNumber, 6),
            primaryRole = "A", secondaryRole = "B",
            orthogonalityAssumption = "strict-90deg; orthogonality error reported, not silently corrected",
            fitQualitySource = "upstream line fits; this node does not consume fit RMS",
            tPrimary, tSecondary, originWithinMeasuredSegments, allowOriginExtrapolation,
            originExtrapolationPx = Math.Round(Math.Max(0, intersectionDistanceToSegments), 6),
            intersectionDistanceToSegments = Math.Round(intersectionDistanceToSegments, 6),
            intersectionDistanceA = Math.Round(intersectionDistanceA, 6),
            intersectionDistanceB = Math.Round(intersectionDistanceB, 6),
            originUnreliable, datumValid, tertiaryProvided, originOffset
        });
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("datum", name),
            ("orthogonalityErrorDeg", orthogonality), ("primaryAngleDeg", angle), ("secondaryAngleDeg", secondaryAngle),
            ("withinTolerance", within), ("unit", unit), ("conditionNumber", conditionNumber),
            ("intersectionDistanceToSegments", intersectionDistanceToSegments),
            ("tPrimary", tPrimary), ("tSecondary", tSecondary),
            ("originWithinMeasuredSegments", originWithinMeasuredSegments), ("allowOriginExtrapolation", allowOriginExtrapolation),
            ("primaryRole", "A"), ("secondaryRole", "B"), ("orthogonalityAssumption", "strict-90deg"),
            ("fitQualitySource", "upstream line fits; fit RMS not consumed"),
            ("originUnreliable", originUnreliable), ("datumValid", datumValid), ("tertiaryProvided", tertiaryProvided),
            ("maxConditionNumber", maxConditionNumber), ("maxIntersectionDistance", maxIntersectionDistance));
        var outputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["pose"] = VisionValue.Pose(pose),
                ["origin"] = VisionValue.Point(origin), ["primaryAngleDeg"] = VisionValue.Double(angle),
                ["secondaryAngleDeg"] = VisionValue.Double(secondaryAngle), ["orthogonalityErrorDeg"] = VisionValue.Double(orthogonality),
                ["tertiaryProvided"] = VisionValue.Boolean(tertiaryProvided),
                ["conditionNumber"] = VisionValue.Double(conditionNumber),
                ["intersectionDistanceToSegments"] = VisionValue.Double(intersectionDistanceToSegments),
                ["originExtrapolationPx"] = VisionValue.Double(intersectionDistanceToSegments),
                ["tPrimary"] = VisionValue.Double(tPrimary ?? 0), ["tSecondary"] = VisionValue.Double(tSecondary ?? 0),
                ["originWithinMeasuredSegments"] = VisionValue.Boolean(originWithinMeasuredSegments),
                ["primaryRole"] = VisionValue.String("A"), ["secondaryRole"] = VisionValue.String("B"),
                ["orthogonalityAssumption"] = VisionValue.String("strict-90deg"),
                ["fitQualitySource"] = VisionValue.String("upstream line fits; fit RMS not consumed"),
                ["originUnreliable"] = VisionValue.Boolean(originUnreliable),
                ["datumValid"] = VisionValue.Boolean(datumValid),
                ["datumJson"] = VisionValue.String(payload), ["withinTolerance"] = VisionValue.Boolean(within),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
        // 未连接 tertiary 时省略 originOffset：0 是合法真实值，不能用它表达“没有提供”。
        if (originOffset is { } tertiaryOffset) outputs["originOffset"] = VisionValue.Double(tertiaryOffset);
        return ValueTask.FromResult(new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["datum"] = name, ["origin"] = origin, ["orthogonalityErrorDeg"] = orthogonality,
                ["primaryAngleDeg"] = angle, ["secondaryAngleDeg"] = secondaryAngle, ["originOffset"] = originOffset,
                ["tertiaryProvided"] = tertiaryProvided,
                ["withinTolerance"] = within, ["unit"] = unit, ["conditionNumber"] = conditionNumber,
                ["intersectionDistanceToSegments"] = intersectionDistanceToSegments,
                ["originUnreliable"] = originUnreliable, ["datumValid"] = datumValid,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            },
            [ToleranceGeometry.Segment("datum-a", primary.Line, "A"), ToleranceGeometry.Segment("datum-b", secondary.Line, "B"),
             new("datum-origin", VisionOverlayType.Point, X: origin.X, Y: origin.Y, Label: name)]));
    }

    private static double? ProjectionT(VisionPoint2D point, VisionLine2D line)
    {
        var dx = line.End.X - line.Start.X;
        var dy = line.End.Y - line.Start.Y;
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared < 1e-18) return null;
        return ((point.X - line.Start.X) * dx + (point.Y - line.Start.Y) * dy) / lengthSquared;
    }

    /// <summary>点到线段的最近距离；投影落在延长线外时取端点距离。</summary>
    private static double PointToSegmentDistance(VisionPoint2D point, VisionLine2D line)
    {
        var dx = line.End.X - line.Start.X;
        var dy = line.End.Y - line.Start.Y;
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared < 1e-18) return MeasurementMath.Hypot(point.X - line.Start.X, point.Y - line.Start.Y);
        var t = Math.Clamp(((point.X - line.Start.X) * dx + (point.Y - line.Start.Y) * dy) / lengthSquared, 0, 1);
        return MeasurementMath.Hypot(point.X - (line.Start.X + t * dx), point.Y - (line.Start.Y + t * dy));
    }
}
