using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.OpenCv.Measurement;

namespace VisionStudio.Engine.Nodes;

public sealed class UncertaintyPropagationNode : IVisionNodeExecutor
{
    public string Type => "measure.uncertaintyPropagation";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var values = context.Require<IReadOnlyList<double>>("values");
        var uncertainties = context.Require<IReadOnlyList<double>>("standardUncertainties");

        var modelStr = node.GetString("model", "subtract").Trim().ToLowerInvariant();
        var model = modelStr switch
        {
            "subtract" => UncertaintyModelKind.Subtract,
            "add" => UncertaintyModelKind.Add,
            "scale" => UncertaintyModelKind.Scale,
            "distance2d" => UncertaintyModelKind.Distance2D,
            "linear" => UncertaintyModelKind.Linear,
            _ => throw new InvalidOperationException($"measure.uncertaintyPropagation unsupported model '{modelStr}'.")
        };

        var unit = node.GetString("unit", "mm").Trim();
        var independent = node.GetBool("independent", false);
        var coverageFactor = node.GetDouble("coverageFactor", 2.0);
        var coverageBasis = node.GetString("coverageBasis", "k=2 GUM normal coverage").Trim();
        var scaleFactor = node.GetDouble("scaleFactor", 1.0);
        var useMc = node.GetBool("useMonteCarloOnNonLinear", true);
        var mcSamples = node.GetInt("monteCarloSamples", 10000);
        var mcSeed = node.GetInt("monteCarloSeed", 42);
        var residualOnly = node.GetBool("residualOnlyEstimate", false);

        var covJson = context.TryGetValue("covarianceJson", out var covVal) && covVal.Value is string covStr
            ? covStr : node.GetString("covarianceJson", "");
        var corrJson = context.TryGetValue("correlationJson", out var corrVal) && corrVal.Value is string corrStr
            ? corrStr : node.GetString("correlationJson", "");
        var unitsJson = node.GetString("unitsJson", "");
        var sourceIdsJson = context.TryGetValue("sourceIdsJson", out var srcVal) && srcVal.Value is string srcStr
            ? srcStr : node.GetString("sourceIdsJson", "");
        var weightsJson = node.GetString("weightsJson", "");

        var covMatrix = ParseMatrix(covJson);
        var corrMatrix = ParseMatrix(corrJson);
        var inputUnits = ParseStringList(unitsJson);
        var sourceIds = ParseStringList(sourceIdsJson);
        var weights = ParseDoubleList(weightsJson);

        UncertaintyPropagationResult res;
        try
        {
            res = UncertaintyPropagator.Propagate(
                values,
                uncertainties,
                model,
                targetUnit: unit,
                inputUnits: inputUnits,
                sourceIds: sourceIds,
                covarianceMatrix: covMatrix,
                correlationMatrix: corrMatrix,
                independent: independent,
                coverageFactor: coverageFactor,
                scaleFactor: scaleFactor,
                linearWeights: weights,
                useMonteCarloOnNonLinear: useMc,
                monteCarloSamples: mcSamples,
                monteCarloSeed: mcSeed,
                residualOnlyEstimate: residualOnly);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"measure.uncertaintyPropagation invalid input: {ex.Message}", ex);
        }

        var enableTolerance = node.GetBool("enableTolerance", false);
        var lowerSpec = node.GetDouble("lowerSpec", 0);
        var upperSpec = node.GetDouble("upperSpec", 0);
        var guardbandRuleStr = node.GetString("guardbandRule", "iso14253_1").Trim().ToLowerInvariant();
        var guardbandRule = guardbandRuleStr switch
        {
            "iso14253_1" or "iso14253-1" => Measurements.GuardbandRule.Iso14253_1,
            "asmeb89_7_3_1" or "asme" => Measurements.GuardbandRule.AsmeB89_7_3_1,
            "ilac_g8" or "ilacg8" => Measurements.GuardbandRule.IlacG8,
            "simple" or "simpleacceptance" => Measurements.GuardbandRule.SimpleAcceptance,
            "custom" or "custommultiplier" => Measurements.GuardbandRule.CustomMultiplier,
            _ => throw new InvalidOperationException($"measure.uncertaintyPropagation unsupported guardbandRule '{guardbandRuleStr}'.")
        };
        var guardbandMultiplier = node.GetDouble("guardbandMultiplier", 1.0);

        Measurements.GuardbandResult? guardband = null;
        string decision;
        if (res.MissingSource || res.EstimateOnly)
        {
            decision = "REVIEW";
        }
        else if (!enableTolerance)
        {
            decision = "REVIEW";
        }
        else
        {
            if (!double.IsFinite(lowerSpec) || !double.IsFinite(upperSpec) || lowerSpec > upperSpec)
                throw new InvalidOperationException("measure.uncertaintyPropagation requires finite lowerSpec <= upperSpec.");
            if (!double.IsFinite(guardbandMultiplier) || guardbandMultiplier < 0)
                throw new InvalidOperationException("measure.uncertaintyPropagation requires finite guardbandMultiplier >= 0.");

            if (upperSpec > lowerSpec)
            {
                guardband = Measurements.MeasurementSystemAnalysis.EvaluateGuardband(
                    lowerSpec,
                    upperSpec,
                    res.ExpandedUncertainty,
                    res.Value,
                    guardbandRule,
                    guardbandMultiplier);

                decision = guardband.Verdict switch
                {
                    "Conformant" => "OK",
                    "NonConformant" => "NG",
                    _ => "REVIEW"
                };
            }
            else
            {
                if (res.LowerBound >= lowerSpec && res.UpperBound <= upperSpec)
                    decision = "OK";
                else if (res.UpperBound < lowerSpec || res.LowerBound > upperSpec)
                    decision = "NG";
                else
                    decision = "REVIEW";
            }
        }

        var contributionsJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            unit = res.Unit,
            method = res.Method,
            coverageBasis,
            estimateOnly = res.EstimateOnly,
            missingSource = res.MissingSource,
            correlationCrossTermVariance = res.CorrelationCrossTermVariance,
            items = res.Contributions
        });

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("model", modelStr),
            ("value", res.Value),
            ("u", res.CombinedStandardUncertainty),
            ("k", res.CoverageFactor),
            ("U", res.ExpandedUncertainty),
            ("lowerBound", res.LowerBound),
            ("upperBound", res.UpperBound),
            ("unit", res.Unit),
            ("method", res.Method),
            ("decision", decision),
            ("guardbandRule", guardbandRuleStr),
            ("acceptanceLower", guardband?.AcceptanceLower),
            ("acceptanceUpper", guardband?.AcceptanceUpper),
            ("tur", guardband?.Tur),
            ("missingSource", res.MissingSource),
            ("estimateOnly", res.EstimateOnly));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["value"] = VisionValue.Double(res.Value),
            ["combinedStandardUncertainty"] = VisionValue.Double(res.CombinedStandardUncertainty),
            ["coverageFactor"] = VisionValue.Double(res.CoverageFactor),
            ["expandedUncertainty"] = VisionValue.Double(res.ExpandedUncertainty),
            ["lowerBound"] = VisionValue.Double(res.LowerBound),
            ["upperBound"] = VisionValue.Double(res.UpperBound),
            ["contributionsJson"] = VisionValue.String(contributionsJson),
            ["decision"] = VisionValue.String(decision),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (guardband is not null)
        {
            outputs["acceptanceLower"] = VisionValue.Double(guardband.AcceptanceLower);
            outputs["acceptanceUpper"] = VisionValue.Double(guardband.AcceptanceUpper);
            outputs["guardbandWidth"] = VisionValue.Double(guardband.GuardbandWidth);
            if (double.IsFinite(guardband.Tur))
                outputs["tur"] = VisionValue.Double(guardband.Tur);
        }

        var summary = new Dictionary<string, object?>
        {
            ["value"] = res.Value,
            ["combinedStandardUncertainty"] = res.CombinedStandardUncertainty,
            ["expandedUncertainty"] = res.ExpandedUncertainty,
            ["decision"] = decision,
            ["unit"] = res.Unit
        };

        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    private static double[,]? ParseMatrix(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Matrix JSON must be a 2D array.");
        var rows = doc.RootElement.GetArrayLength();
        if (rows == 0) return null;
        var cols = doc.RootElement[0].GetArrayLength();
        var m = new double[rows, cols];
        for (var i = 0; i < rows; i++)
        {
            if (doc.RootElement[i].GetArrayLength() != cols)
                throw new InvalidOperationException("Matrix JSON rows must have equal length.");
            for (var j = 0; j < cols; j++)
            {
                m[i, j] = doc.RootElement[i][j].GetDouble();
            }
        }
        return m;
    }

    private static string[]? ParseStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        return doc.RootElement.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
    }

    private static double[]? ParseDoubleList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        return doc.RootElement.EnumerateArray().Select(e => e.GetDouble()).ToArray();
    }
}
