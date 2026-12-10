using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// JLVision native shape-model matching (find_shape_model direction). Managed chamfer is
/// explicit opt-in only (engine=managedChamfer|chamfer). engine=auto is an alias of native
/// and never silently falls back to chamfer. Surfaces pyramid levels, anisotropic scale,
/// clutter/polarity, deformation, and model metrics. Honest gap vs PatMax: no feature-vector
/// PatMax / trained clutter model / full HALCON XLD LS deformation.
/// </summary>

public sealed class ShapeMatchNode : IVisionNodeExecutor
{
    public string Type => "match.shape";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var level = NodeCompletionGuards.DiagnosticsLevel(node);
        const int attempts = 1;
        _ = context.RequireImage("image");
        if (context.RequireImage("image").Mat.Empty())
            throw new InvalidOperationException("match.shape requires a non-empty scene image.");

        ValidateShapePolicies(node);

        var engine = node.GetString("engine", "native").Trim().ToLowerInvariant();
        if (engine is "managedchamfer" or "chamfer")
        {
            if (!string.IsNullOrWhiteSpace(node.GetString("modelAssetId", string.Empty)) ||
                !string.IsNullOrWhiteSpace(node.GetString("trainedModelData", string.Empty)))
                throw new InvalidOperationException(
                    "match.shape managedChamfer does not consume trained native model assets; select engine=native or clear the model asset/trained model to avoid silently matching a different template.");
        }
        NodeExecutorResult result;
        if (engine is "managedchamfer" or "chamfer")
            result = ManagedShapeMatch.Execute(context, node, cancellationToken);
        else if (engine == "auto")
        {
            // JLVision-first: auto == native. Never silent-fallback to managed chamfer.
            // Labs/tests that need chamfer must set engine=managedChamfer|chamfer explicitly.
            try { result = JLVisionMatching.Execute(context, node, true, cancellationToken); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or TypeInitializationException)
            {
                throw new InvalidOperationException(
                    "match.shape engine=auto requires JLVision native matching and does not fall back to managed chamfer. " +
                    "Set engine=managedChamfer explicitly for the lab/cross-platform chamfer path. " +
                    $"Native load failed: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }
        else if (engine == "native")
            result = JLVisionMatching.Execute(context, node, true, cancellationToken);
        else
            throw new InvalidOperationException($"match.shape engine '{engine}' is not supported (native|managedChamfer|auto).");

        var outputs = new Dictionary<string, VisionValue>(result.Outputs);
        var summary = new Dictionary<string, object?>(result.Summary) { ["engine"] = engine };
        var managed = engine is "managedchamfer" or "chamfer";
        summary["matchingBackend"] = managed ? "managed" : "jlvision";
        summary["algorithmBackend"] = managed ? "managed" : "jlvision";

        var found = outputs.TryGetValue("found", out var foundValue) && foundValue.Require<bool>("found");
        var score = outputs.TryGetValue("score", out var scoreValue) ? scoreValue.Require<double>("score") : 0d;
        var count = outputs.TryGetValue("count", out var countValue) ? countValue.Require<long>("count") : 0L;
        if (!double.IsFinite(score)) throw new InvalidOperationException("match.shape score must be finite.");
        if (score is < 0 or > 1) throw new InvalidOperationException("match.shape score must be within [0,1].");
        if (count < 0) throw new InvalidOperationException("match.shape count must be non-negative.");

        EmitDouble(outputs, summary, "pyramidLevels", "pyramidLevels");
        EmitDouble(outputs, summary, "maxDeformationPx", "maxDeformationPx");
        EmitDouble(outputs, summary, "angleRefineDeltaDeg", "angleRefineDeltaDeg");
        EmitDouble(outputs, summary, "scaleRefineDelta", "scaleRefineDelta");
        EmitDouble(outputs, summary, "xldSnapDeltaPx", "xldSnapDeltaPx");
        EmitDouble(outputs, summary, "modelMeanRadiusPx", "modelMeanRadiusPx");
        EmitDouble(outputs, summary, "modelMeanNormalMagnitude", "modelMeanNormalMagnitude");
        EmitBool(outputs, summary, "clutterEnabled", "clutterEnabled");
        EmitBool(outputs, summary, "modelCacheHit", "modelCacheHit");
        EmitString(outputs, summary, "polarityMode", "polarityMode");
        EmitString(outputs, summary, "subpixelMethod", "subpixelMethod");
        EmitDouble(outputs, summary, "suppressedCount", "suppressedCount");
        if (summary.TryGetValue("suppressionReasons", out var suppressionReasons))
            outputs["suppressionReasonsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(suppressionReasons));

        if (!summary.ContainsKey("subpixelMethod"))
        {
            summary["subpixelMethod"] = engine is "managedchamfer" or "chamfer"
                ? "parabolic_xy+continuous_angle_scale+xld_normal_snap"
                : "jlvision_least_squares";
            outputs["subpixelMethod"] = VisionValue.String((string)summary["subpixelMethod"]!);
        }

        var scaleTolX = node.GetDouble("scaleToleranceXPercent", 0);
        var scaleTolY = node.GetDouble("scaleToleranceYPercent", 0);
        var anisotropic = scaleTolX > 0 || scaleTolY > 0;
        summary["anisotropicScale"] = anisotropic;
        outputs["anisotropicScale"] = VisionValue.Boolean(anisotropic);

        if (outputs.TryGetValue("scaleX", out var sxv) && outputs.TryGetValue("scaleY", out var syv))
        {
            var sx = sxv.Require<double>("scaleX"); var sy = syv.Require<double>("scaleY");
            if (!double.IsFinite(sx) || !double.IsFinite(sy) || sx <= 0 || sy <= 0)
                throw new InvalidOperationException("match.shape scaleX/scaleY must be finite and > 0.");
        }

        var warn = NodeCompletionGuards.CountWarnings(
            found && score < node.GetDouble("minScore", 0.6) - 1e-9,
            count == 0 && found,
            anisotropic && engine is "managedchamfer" or "chamfer");

        var diag = NodeCompletionGuards.BuildDiagnostics(
            Type, level, warn, attempts,
            ("engine", engine), ("found", found), ("score", score), ("count", count),
            ("pyramidLevels", summary.GetValueOrDefault("pyramidLevels")),
            ("maxDeformationPx", summary.GetValueOrDefault("maxDeformationPx")),
            ("clutterEnabled", summary.GetValueOrDefault("clutterEnabled")),
            ("polarityMode", summary.GetValueOrDefault("polarityMode")),
            ("anisotropicScale", anisotropic),
            ("angleRefineDeltaDeg", summary.GetValueOrDefault("angleRefineDeltaDeg")),
            ("scaleRefineDelta", summary.GetValueOrDefault("scaleRefineDelta")),
            ("xldSnapDeltaPx", summary.GetValueOrDefault("xldSnapDeltaPx")),
            ("modelMeanRadiusPx", summary.GetValueOrDefault("modelMeanRadiusPx")),
            ("subpixelMethod", summary.GetValueOrDefault("subpixelMethod")),
            ("suppressedCount", summary.GetValueOrDefault("suppressedCount")),
            ("overlapMetric", summary.GetValueOrDefault("overlapMetric")),
            ("duplicateOverlap", summary.GetValueOrDefault("duplicateOverlap")),
            ("minCenterDistanceUnit", summary.GetValueOrDefault("minCenterDistanceUnit")),
            ("limits", "native least_squares + deformation/clutter/aniso; managed chamfer is explicit opt-in only (no auto silent fallback); short of PatMax feature vectors / trained clutter"));

        outputs["diagnostics"] = VisionValue.String(diag);
        summary["diagnostics"] = diag;
        summary["warningCount"] = warn;
        summary["diagnosticsLevel"] = level;

        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }

    private static void ValidateShapePolicies(NodeDefinition node)
    {
        var engine = node.GetString("engine", "native").Trim().ToLowerInvariant();
        if (engine is not ("native" or "managedchamfer" or "chamfer" or "auto"))
            throw new InvalidOperationException("engine must be native|managedChamfer|auto.");
        var pyramid = node.GetInt("pyramidLevels", 0);
        if (pyramid is < 0 or > 8)
            throw new InvalidOperationException("pyramidLevels must be between 0 (auto) and 8.");
        var minScore = node.GetDouble("minScore", 0.6);
        if (!double.IsFinite(minScore) || minScore is < 0 or > 1)
            throw new InvalidOperationException("minScore must be finite in [0,1].");
        var maxDef = node.GetInt("maxDeformationPx", 0);
        if (maxDef is < 0 or > 32)
            throw new InvalidOperationException("maxDeformationPx must be in 0..32.");
        var maxClutter = node.GetDouble("maxClutterScore", 0.2);
        if (!double.IsFinite(maxClutter) || maxClutter is < 0 or > 1)
            throw new InvalidOperationException("maxClutterScore must be finite in [0,1].");
        var greediness = node.GetDouble("greediness", 0.8);
        if (!double.IsFinite(greediness) || greediness is < 0 or > 1)
            throw new InvalidOperationException("greediness must be finite in [0,1].");
        var maxOverlap = node.GetDouble("maxOverlap", 0.5);
        if (!double.IsFinite(maxOverlap) || maxOverlap is < 0 or > 1)
            throw new InvalidOperationException("maxOverlap must be finite in [0,1].");
        var scaleTolerance = node.GetDouble("scaleTolerancePercent", 0);
        var scaleToleranceX = node.GetDouble("scaleToleranceXPercent", 0);
        var scaleToleranceY = node.GetDouble("scaleToleranceYPercent", 0);
        if (!double.IsFinite(scaleTolerance) || scaleTolerance is < 0 or > 50 ||
            !double.IsFinite(scaleToleranceX) || scaleToleranceX is < 0 or > 50 ||
            !double.IsFinite(scaleToleranceY) || scaleToleranceY is < 0 or > 50)
            throw new InvalidOperationException("match.shape scale tolerances must be finite and within 0..50 percent; NaN/Infinity is rejected instead of clamped.");
        if (engine is "managedchamfer" or "chamfer" && (scaleToleranceX > 0 || scaleToleranceY > 0))
            throw new InvalidOperationException(
                "match.shape.anisotropicScaleUnsupported: the managed chamfer engine cannot evaluate independent X/Y scale tolerances; use engine=native or remove scaleToleranceXPercent/scaleToleranceYPercent.");
    }

    private static void EmitDouble(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string outName, string key)
    {
        if (outputs.ContainsKey(outName)) return;
        if (!summary.TryGetValue(key, out var v) || v is null) return;
        var d = v switch { double x => x, float x => x, int x => x, long x => x, _ => double.NaN };
        if (!double.IsFinite(d)) return;
        outputs[outName] = VisionValue.Double(d);
    }

    private static void EmitString(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string outName, string key)
    {
        if (outputs.ContainsKey(outName)) return;
        if (!summary.TryGetValue(key, out var v) || v is null) return;
        var s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(s)) return;
        outputs[outName] = VisionValue.String(s);
    }

    private static void EmitBool(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string outName, string key)
    {
        if (outputs.ContainsKey(outName)) return;
        if (!summary.TryGetValue(key, out var v) || v is not bool b) return;
        outputs[outName] = VisionValue.Boolean(b);
    }
}
