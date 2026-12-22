using System.Globalization;
using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Native JLVision NCC (find_ncc_model direction) with pyramid levels. Default multi-match
/// hard path prefers FindNccModel MaxOverlap; Soft-NMS and soft ignoreRoi are explicit
/// advanced extras (engine-managed, not JL soft-NCC). Discrete scale uses JLVisionOperators.Resize.
/// scoreMap remains diagnostic OpenCV planes (not the JLVision pyramid cube). Remaining gaps
/// vs PatMax: no anisotropic NCC model, no continuous scale, no soft-weighted NCC integral.
/// </summary>
public sealed class TemplateMatchNode : IVisionNodeExecutor
{
    public string Type => "match.template";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var level = NodeCompletionGuards.DiagnosticsLevel(node);
        const int attempts = 1;
        _ = context.RequireImage("image");
        if (context.RequireImage("image").Mat.Empty())
            throw new InvalidOperationException("match.template requires a non-empty scene image.");

        ValidateTemplatePolicies(node);

        using var budget = MatchingBudget.Start(node, cancellationToken);
        NodeExecutorResult result;
        try
        {
            result = JLVisionMatching.Execute(context, node, false, budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(BuildBudgetFailure(context, node, budget));
        }
        var outputs = new Dictionary<string, VisionValue>(result.Outputs);
        var summary = new Dictionary<string, object?>(result.Summary);

        var found = outputs.TryGetValue("found", out var foundValue) && foundValue.Require<bool>("found");
        var score = outputs.TryGetValue("score", out var scoreValue) ? scoreValue.Require<double>("score") : 0d;
        var count = outputs.TryGetValue("count", out var countValue) ? countValue.Require<long>("count") : 0L;
        if (!double.IsFinite(score)) throw new InvalidOperationException("match.template score must be finite.");
        if (score is < -1 or > 1) throw new InvalidOperationException("match.template score must be within [-1,1] (NCC).");
        if (count < 0) throw new InvalidOperationException("match.template count must be non-negative.");

        // Surface JLVisionMatching summary metrics as first-class outs (HALCON-style diagnostics).
        EmitSummaryDouble(outputs, summary, "pyramidLevels", "pyramidLevels");
        EmitSummaryDouble(outputs, summary, "nmsSuppressedCount", "nmsSuppressedCount");
        EmitSummaryDouble(outputs, summary, "nmsSoftDecayedCount", "nmsSoftDecayedCount");
        EmitSummaryString(outputs, summary, "nmsMode", "nmsMode");
        EmitSummaryString(outputs, summary, "ignoreMode", "ignoreMode");
        EmitSummaryString(outputs, summary, "scaleSearch", "scaleSearch");
        EmitSummaryBool(outputs, summary, "scoreMapEmitted", "scoreMapEmitted");
        EmitSummaryBool(outputs, summary, "modelCacheHit", "modelCacheHit");
        EmitSummaryString(outputs, summary, "templateSource", "templateSource");
        EmitSummaryString(outputs, summary, "templatePriority", "templatePriority");
        EmitSummaryDouble(outputs, summary, "suppressedCount", "suppressedCount");
        EmitSummaryDouble(outputs, summary, "hardIgnoredCount", "hardIgnoredCount");
        EmitSummaryDouble(outputs, summary, "softIgnoredCount", "softIgnoredCount");
        EmitSummaryDouble(outputs, summary, "softIgnoreMeanWeight", "softIgnoreMeanWeight");
        if (summary.TryGetValue("suppressionReasons", out var suppressionReasons))
            outputs["suppressionReasonsJson"] = VisionValue.String(JsonSerializer.Serialize(suppressionReasons));
        EmitSummaryString(outputs, summary, "polarityMode", "polarityMode");
        if (!outputs.ContainsKey("scale") && summary.TryGetValue("matchedScale", out var ms) && ms is double msd && double.IsFinite(msd))
            outputs["scale"] = VisionValue.Double(msd);

        var angleStart = node.GetDouble("searchAngleStartDeg", 0);
        var angleEnd = node.GetDouble("searchAngleEndDeg", 0);
        var angleSpan = Math.Abs(angleEnd - angleStart);
        if (angleSpan < 1e-9)
        {
            var half = Math.Abs(node.GetDouble("angleRangeDeg", 0));
            angleSpan = half * 2;
        }
        outputs["angleSpanDeg"] = VisionValue.Double(angleSpan);
        summary["angleSpanDeg"] = angleSpan;
        if (!summary.ContainsKey("subpixelMethod"))
            summary["subpixelMethod"] = summary.TryGetValue("subpixel", out var sp) && sp is true
                ? "jlvision-find_ncc_model"
                : "none";
        outputs["subpixelMethod"] = VisionValue.String(Convert.ToString(summary["subpixelMethod"], CultureInfo.InvariantCulture) ?? "none");
        var scoringMode = ResolveTemplateScoringMode(node, summary);
        summary["scoringMode"] = scoringMode;
        summary["scoreRangeMin"] = 0d;
        summary["scoreRangeMax"] = 1d;
        summary["scoreDirection"] = "higher-is-better";
        outputs["scoringMode"] = VisionValue.String(scoringMode);
        outputs["scoreRangeMin"] = VisionValue.Double(0);
        outputs["scoreRangeMax"] = VisionValue.Double(1);
        outputs["scoreDirection"] = VisionValue.String("higher-is-better");
        EmitSummaryDouble(outputs, summary, "templateVariance", "templateVariance");
        EmitSummaryDouble(outputs, summary, "validMaskRatio", "validMaskRatio");
        EmitSummaryDouble(outputs, summary, "scoreGap", "scoreGap");
        EmitSummaryDouble(outputs, summary, "peakToSecondPeakRatio", "peakToSecondPeakRatio");
        if (summary.TryGetValue("degenerateResponseCount", out var degenerateCountValue) && degenerateCountValue is not null)
            outputs["degenerateResponseCount"] = VisionValue.Integer(Convert.ToInt32(degenerateCountValue, CultureInfo.InvariantCulture));
        EmitSummaryDouble(outputs, summary, "matchRegionArea", "matchRegionArea");
        EmitSummaryDouble(outputs, summary, "validOverlapRatio", "validOverlapRatio");

        var warn = NodeCompletionGuards.CountWarnings(
            count == 0 && found,
            found && score < node.GetDouble("minScore", 0.5) - 1e-9);

        var diag = NodeCompletionGuards.BuildDiagnostics(
            Type, level, warn, attempts,
            ("found", found), ("score", score), ("count", count),
            ("pyramidLevels", summary.GetValueOrDefault("pyramidLevels")),
            ("nmsSuppressedCount", summary.GetValueOrDefault("nmsSuppressedCount")),
            ("nmsSoftDecayedCount", summary.GetValueOrDefault("nmsSoftDecayedCount")),
            ("nmsMode", summary.GetValueOrDefault("nmsMode")),
            ("ignoreMode", summary.GetValueOrDefault("ignoreMode")),
            ("scaleSearch", summary.GetValueOrDefault("scaleSearch")),
            ("scoreMapEmitted", summary.GetValueOrDefault("scoreMapEmitted")),
            ("polarityMode", summary.GetValueOrDefault("polarityMode")),
            ("modelCacheHit", summary.GetValueOrDefault("modelCacheHit")),
            ("templateSource", summary.GetValueOrDefault("templateSource")),
            ("templatePriority", summary.GetValueOrDefault("templatePriority")),
            ("suppressedCount", summary.GetValueOrDefault("suppressedCount")),
            ("hardIgnoredCount", summary.GetValueOrDefault("hardIgnoredCount")),
            ("softIgnoredCount", summary.GetValueOrDefault("softIgnoredCount")),
            ("softIgnoreMeanWeight", summary.GetValueOrDefault("softIgnoreMeanWeight")),
            ("angleSpanDeg", angleSpan),
            ("subpixelMethod", summary["subpixelMethod"]),
            ("scoringMode", scoringMode),
            ("templateMode", summary.GetValueOrDefault("templateMode")),
            ("templateVariance", summary.GetValueOrDefault("templateVariance")),
            ("validMaskRatio", summary.GetValueOrDefault("validMaskRatio")),
            ("scoreGap", summary.GetValueOrDefault("scoreGap")),
            ("peakToSecondPeakRatio", summary.GetValueOrDefault("peakToSecondPeakRatio")),
            ("degenerateResponseCount", summary.GetValueOrDefault("degenerateResponseCount")),
            ("occlusionRatio", summary.GetValueOrDefault("occlusionRatio")),
            ("limits", "JLVision NCC pyramid; hard multi-match prefers Find MaxOverlap; Soft-NMS/soft-ignore are explicit engine extras; scoreMap is diagnostic OpenCV; discrete JL resize scale only (no anisotropic NCC / PatMax)"));

        outputs["diagnostics"] = VisionValue.String(diag);
        summary["diagnostics"] = diag;
        summary["warningCount"] = warn;
        summary["matchingBackend"] = "jlvision";
        summary["algorithmBackend"] = "jlvision";
        summary["scoreMapBackend"] = "opencv-diagnostic";
        summary["diagnosticsLevel"] = level;

        var frame = context.RequireImage("image").CoordinateFrame;
        var minScoreValue = node.GetDouble("minScore", 0.5);
        var rawCandidateCount = summary.TryGetValue("rawCandidateCount", out var rawCandidateValue)
            ? (long)Math.Round(MatchingContract.ToDouble(rawCandidateValue, 0))
            : count + (long)Math.Round(MatchingContract.ToDouble(summary.GetValueOrDefault("suppressedCount"), 0));
        var candidates = MatchingContract.CollectCandidatesFromSummary(summary);
        var failureReason = found ? "none" : DeriveTemplateFailureReason(summary, rawCandidateCount);
        var occlusionRatio = found ? MatchingContract.ToDouble(summary.GetValueOrDefault("occlusionRatio"), 0) : 0;
        MatchingContract.Apply(outputs, summary, new MatchingContractReport
        {
            NodeType = Type,
            AlgorithmBackend = "jlvision",
            ScoreSemantics = TemplateScoreSemantics(scoringMode),
            AmbiguitySemantics = "second-best distinct candidate score / best score (0 = unique or no runner-up, 1 = tie)",
            CandidateCountSemantics = "raw candidates returned by JLVision FindNccModel before acceptance/NMS",
            InlierCountSemantics = "not-applicable: template matching has no inlier model (0)",
            OverlapSemantics = "max axis-aligned IoU of the best match box with other accepted matches (0 when single target)",
            OcclusionRatioSemantics = "estimated fraction of valid template pixels whose aligned scene residual exceeds occlusionThreshold after least-squares brightness/contrast fit (0 when not found or template variance is zero)",
            ScoreThreshold = minScoreValue,
            ScoreRangeMin = 0,
            ScoreRangeMax = 1,
            ScoreDirection = "higher-is-better",
            CandidateCount = rawCandidateCount,
            InlierCount = 0,
            OcclusionRatio = occlusionRatio,
            FailureReason = failureReason,
            Candidates = candidates,
            CoordinateFrame = frame,
            Unit = "px",
            ElapsedMs = budget.ElapsedMs,
            TimeoutMs = budget.TimeoutMs,
            ComputeBudgetMs = budget.ComputeBudgetMs,
            BudgetExceededReason = budget.ResolveExceededReason(),
            MinScoreMargin = node.GetDouble("minScoreMargin", 0.05),
            MaxAmbiguityScore = node.GetDouble("maxAmbiguityScore", 0.92),
            Parameters = new Dictionary<string, object?>
            {
                ["minScore"] = minScoreValue,
                ["scoringMode"] = scoringMode,
                ["subpixel"] = node.GetBool("subpixel", true),
                ["templateMode"] = node.GetString("templateMode", "gray"),
                ["edgeLowThreshold"] = node.GetDouble("edgeLowThreshold", 50),
                ["edgeHighThreshold"] = node.GetDouble("edgeHighThreshold", 150),
                ["lowTexturePolicy"] = node.GetString("lowTexturePolicy", "downgrade"),
                ["minTemplateVariance"] = node.GetDouble("minTemplateVariance", 0),
                ["occlusionThreshold"] = node.GetDouble("occlusionThreshold", 25),
                ["maxTargets"] = node.GetInt("maxTargets", 1),
                ["searchAngleStartDeg"] = node.GetDouble("searchAngleStartDeg", 0),
                ["searchAngleEndDeg"] = node.GetDouble("searchAngleEndDeg", 0),
                ["angleRangeDeg"] = node.GetDouble("angleRangeDeg", 0),
                ["scaleMinPercent"] = node.GetDouble("scaleMinPercent", 100),
                ["scaleMaxPercent"] = node.GetDouble("scaleMaxPercent", 100),
                ["pyramidLevels"] = node.GetInt("pyramidLevels", 0),
                ["duplicateOverlapThreshold"] = node.GetDouble("duplicateOverlapThreshold", 0.3),
                ["nmsMode"] = node.GetString("nmsMode", "hard"),
                ["timeoutMs"] = budget.TimeoutMs,
                ["computeBudgetMs"] = budget.ComputeBudgetMs,
                ["searchRoi"] = summary.ContainsKey("searchRegion"),
                ["ignoreRoi"] = summary.ContainsKey("ignoreRegion")
            },
            ExtraDiagnostics = new Dictionary<string, object?>
            {
                ["secondBestScore"] = summary.GetValueOrDefault("secondBestScore"),
                ["peakScore"] = summary.GetValueOrDefault("peakScore"),
                ["scoreMapEmitted"] = summary.GetValueOrDefault("scoreMapEmitted"),
                ["method"] = node.GetString("method", "ccoeff-normed"),
                ["scoringMode"] = scoringMode,
                ["scoreRangeMin"] = 0d,
                ["scoreRangeMax"] = 1d,
                ["scoreDirection"] = "higher-is-better",
                ["templateMode"] = summary.GetValueOrDefault("templateMode"),
                ["subpixel"] = summary.GetValueOrDefault("subpixel"),
                ["subpixelMethod"] = summary.GetValueOrDefault("subpixelMethod"),
                ["templateVariance"] = summary.GetValueOrDefault("templateVariance"),
                ["validMaskRatio"] = summary.GetValueOrDefault("validMaskRatio"),
                ["texturePenaltyFactor"] = summary.GetValueOrDefault("texturePenaltyFactor"),
                ["scoreGap"] = summary.GetValueOrDefault("scoreGap"),
                ["peakToSecondPeakRatio"] = summary.GetValueOrDefault("peakToSecondPeakRatio"),
                ["degenerateResponseCount"] = summary.GetValueOrDefault("degenerateResponseCount"),
                ["occlusionThreshold"] = node.GetDouble("occlusionThreshold", 25),
                ["occlusionResidualRms"] = summary.GetValueOrDefault("occlusionResidualRms"),
                ["matchRegionArea"] = summary.GetValueOrDefault("matchRegionArea"),
                ["validOverlapRatio"] = summary.GetValueOrDefault("validOverlapRatio"),
                ["pyramidLevels"] = summary.GetValueOrDefault("pyramidLevels"),
                ["suppressedCount"] = summary.GetValueOrDefault("suppressedCount")
            },
            OverlayCount = result.Overlays?.Count ?? 0,
            Capabilities = new Dictionary<string, object?>
            {
                ["roi"] = true, ["mask"] = true, ["angleRange"] = true, ["scaleRange"] = true,
                ["pyramidLevels"] = true, ["minScore"] = true, ["multiCandidate"] = true, ["nms"] = true,
                ["timeout"] = true, ["computeBudget"] = true, ["visualization"] = true,
                ["failureReason"] = true, ["coordinateFrame"] = true,
                ["edgeTemplate"] = true, ["subpixel"] = true, ["scoreRange"] = true,
                ["inlierCount"] = false, ["occlusionRatio"] = true
            }
        });

        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }

    private NodeExecutorResult BuildBudgetFailure(NodeExecutionContext context, NodeDefinition node, MatchingBudget budget)
    {
        var level = NodeCompletionGuards.DiagnosticsLevel(node);
        var reason = budget.ResolveExceededReason() ?? "timeout";
        var minScore = node.GetDouble("minScore", 0.5);
        var frame = context.RequireImage("image").CoordinateFrame;
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(false),
            ["score"] = VisionValue.Double(0),
            ["count"] = VisionValue.Integer(0),
            ["detections"] = VisionValue.Detections([])
        };
        var summary = new Dictionary<string, object?>
        {
            ["found"] = false, ["score"] = 0d, ["reason"] = reason, ["rawCandidateCount"] = 0,
            ["algorithmBackend"] = "jlvision", ["elapsedMs"] = budget.ElapsedMs,
            ["timeoutMs"] = budget.TimeoutMs, ["computeBudgetMs"] = budget.ComputeBudgetMs
        };
        var diag = NodeCompletionGuards.BuildDiagnostics(Type, level, 1, 1,
            ("found", false), ("score", 0d), ("count", 0L), ("reason", reason),
            ("timeoutMs", budget.TimeoutMs), ("computeBudgetMs", budget.ComputeBudgetMs),
            ("elapsedMs", budget.ElapsedMs));
        outputs["diagnostics"] = VisionValue.String(diag);
        summary["diagnostics"] = diag;
        var scoringMode = ResolveTemplateScoringMode(node, summary);
        MatchingContract.Apply(outputs, summary, new MatchingContractReport
        {
            NodeType = Type,
            AlgorithmBackend = "jlvision",
            ScoreSemantics = TemplateScoreSemantics(scoringMode),
            AmbiguitySemantics = "second-best distinct candidate score / best score (0 = unique or no runner-up, 1 = tie)",
            CandidateCountSemantics = "raw candidates returned by JLVision FindNccModel before acceptance/NMS",
            InlierCountSemantics = "not-applicable: template matching has no inlier model (0)",
            OverlapSemantics = "max axis-aligned IoU of the best match box with other accepted matches (0 when single target)",
            OcclusionRatioSemantics = "estimated fraction of valid template pixels whose aligned scene residual exceeds occlusionThreshold after least-squares brightness/contrast fit (0 when not found or template variance is zero)",
            ScoreThreshold = minScore,
            ScoreRangeMin = 0,
            ScoreRangeMax = 1,
            ScoreDirection = "higher-is-better",
            CandidateCount = 0,
            InlierCount = 0,
            OcclusionRatio = 0,
            FailureReason = reason,
            CoordinateFrame = frame,
            ElapsedMs = budget.ElapsedMs,
            TimeoutMs = budget.TimeoutMs,
            ComputeBudgetMs = budget.ComputeBudgetMs,
            BudgetExceededReason = reason,
            Parameters = new Dictionary<string, object?>
            {
                ["minScore"] = minScore,
                ["scoringMode"] = scoringMode,
                ["subpixel"] = node.GetBool("subpixel", true),
                ["templateMode"] = node.GetString("templateMode", "gray"),
                ["lowTexturePolicy"] = node.GetString("lowTexturePolicy", "downgrade"),
                ["minTemplateVariance"] = node.GetDouble("minTemplateVariance", 0),
                ["occlusionThreshold"] = node.GetDouble("occlusionThreshold", 25),
                ["timeoutMs"] = budget.TimeoutMs, ["computeBudgetMs"] = budget.ComputeBudgetMs
            },
            OverlayCount = 0,
            Capabilities = new Dictionary<string, object?>
            {
                ["roi"] = true, ["mask"] = true, ["angleRange"] = true, ["scaleRange"] = true,
                ["pyramidLevels"] = true, ["minScore"] = true, ["multiCandidate"] = true, ["nms"] = true,
                ["timeout"] = true, ["computeBudget"] = true, ["visualization"] = true,
                ["failureReason"] = true, ["coordinateFrame"] = true,
                ["edgeTemplate"] = true, ["subpixel"] = true, ["scoreRange"] = true,
                ["inlierCount"] = false, ["occlusionRatio"] = true
            }
        });
        return new NodeExecutorResult(outputs, summary, []);
    }

    private static string ResolveTemplateScoringMode(NodeDefinition node, Dictionary<string, object?> summary)
    {
        if (summary.TryGetValue("scoringMode", out var scoringValue) && scoringValue is string scoringMode && scoringMode.Length > 0)
            return scoringMode;
        return node.GetString("method", "ccoeff-normed").Trim().ToLowerInvariant() switch
        {
            "ncc" or "ccorr-normed" => "ncc",
            "sqdiff" or "sqdiff-normed" => "sqdiff",
            _ => "zncc"
        };
    }

    private static string TemplateScoreSemantics(string scoringMode) => scoringMode switch
    {
        "ncc" => "normalized correlation without mean subtraction (raw-intensity cosine similarity dot/sqrt(sum(a^2)*sum(t^2)), clamped to 0..1; higher is better; invariant to contrast gain, sensitive to brightness offset)",
        "sqdiff" => "1 - normalized sum of squared differences (1 - sum((a-t)^2)/sqrt(sum(a^2)*sum(t^2)), clamped to 0..1; higher is better; sensitive to brightness and contrast changes)",
        _ => "zero-mean normalized cross-correlation (JLVision FindNccModel native score, clamped to 0..1; higher is better; invariant to linear brightness/contrast changes)"
    };

    private static string DeriveTemplateFailureReason(Dictionary<string, object?> summary, long rawCandidateCount)
    {
        if (summary.TryGetValue("reason", out var reasonValue) && reasonValue is string reason && !string.IsNullOrWhiteSpace(reason))
            return reason;
        if (summary.TryGetValue("searchRegionEmpty", out var empty) && empty is true) return "search-roi-empty";
        if (rawCandidateCount <= 0) return "no-candidate";
        return "score-below-threshold";
    }

    private static void ValidateTemplatePolicies(NodeDefinition node)
    {
        var pyramid = node.GetInt("pyramidLevels", 0);
        if (pyramid is < 0 or > 8)
            throw new InvalidOperationException("pyramidLevels must be between 0 (auto) and 8.");
        var minScore = node.GetDouble("minScore", 0.5);
        if (!double.IsFinite(minScore) || minScore is < 0 or > 1)
            throw new InvalidOperationException("minScore must be finite in [0,1].");
        var maxTargets = node.GetInt("maxTargets", 1);
        if (maxTargets is < 1 or > 50)
            throw new InvalidOperationException("maxTargets must be in 1..50.");
    }

    private static void EmitSummaryDouble(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string outName, string key)
    {
        if (!summary.TryGetValue(key, out var v) || v is null) return;
        var d = v switch
        {
            double x => x,
            float x => x,
            int x => x,
            long x => x,
            _ => double.NaN
        };
        if (!double.IsFinite(d)) return;
        outputs[outName] = VisionValue.Double(d);
    }

    private static void EmitSummaryString(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string outName, string key)
    {
        if (!summary.TryGetValue(key, out var v) || v is null) return;
        var s = Convert.ToString(v, CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(s)) return;
        outputs[outName] = VisionValue.String(s);
    }

    private static void EmitSummaryBool(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string outName, string key)
    {
        if (!summary.TryGetValue(key, out var v) || v is null) return;
        if (v is bool b) outputs[outName] = VisionValue.Boolean(b);
    }
}
