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
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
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
        var trainingMode = node.GetBool("trainingMode", false);
        var previewOnly = node.GetBool("trainingPreviewOnly", false) || node.GetBool("searchPreviewOnly", false);
        using var budget = MatchingBudget.Start(node, cancellationToken);
        var matchToken = trainingMode || previewOnly ? cancellationToken : budget.Token;
        NodeExecutorResult result;
        try
        {
            if (engine is "managedchamfer" or "chamfer")
                result = ManagedShapeMatch.Execute(context, node, matchToken);
            else if (engine == "auto")
            {
                // JLVision-first: auto == native. Never silent-fallback to managed chamfer.
                // Labs/tests that need chamfer must set engine=managedChamfer|chamfer explicitly.
                try { result = JLVisionMatching.Execute(context, node, true, matchToken); }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or TypeInitializationException)
                {
                    throw new InvalidOperationException(
                        "match.shape engine=auto requires JLVision native matching and does not fall back to managed chamfer. " +
                        "Set engine=managedChamfer explicitly for the lab/cross-platform chamfer path. " +
                        $"Native load failed: {ex.GetType().Name}: {ex.Message}", ex);
                }
            }
            else if (engine == "native")
                result = JLVisionMatching.Execute(context, node, true, matchToken);
            else
                throw new InvalidOperationException($"match.shape engine '{engine}' is not supported (native|managedChamfer|auto).");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !trainingMode && !previewOnly)
        {
            return ValueTask.FromResult(BuildBudgetFailure(context, node, budget, engine, cancellationToken));
        }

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
        EmitString(outputs, summary, "polarityModeResolved", "polarityModeResolved");
        EmitString(outputs, summary, "subpixelMethod", "subpixelMethod");
        EmitDouble(outputs, summary, "edgeCoverage", "edgeCoverage");
        EmitDouble(outputs, summary, "validEdgePointRatio", "validEdgePointRatio");
        EmitDouble(outputs, summary, "gradientConsistency", "gradientConsistency");
        EmitDouble(outputs, summary, "shapeOverlap", "shapeOverlap");
        EmitDouble(outputs, summary, "occludedPointRatio", "occludedPointRatio");
        EmitDouble(outputs, summary, "backgroundCompetition", "backgroundCompetition");
        EmitDouble(outputs, summary, "localScore", "localScore");
        EmitDouble(outputs, summary, "globalScore", "globalScore");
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

        var maxOcclusionRatio = found && outputs.TryGetValue("occludedPointRatio", out var occludedValue)
            ? Math.Clamp(MatchingContract.ToDouble(occludedValue.Value, 0), 0, 1)
            : found && outputs.TryGetValue("coverageScore", out var coverageValue)
                ? Math.Clamp(1d - MatchingContract.ToDouble(coverageValue.Value, 1d), 0, 1)
                : 0d;
        var minScoreValue = node.GetDouble("minScore", 0.6);
        var maxDeformationPx = node.GetInt("maxDeformationPx", 0);
        var rejectFalseMatches = node.GetBool("rejectFalseMatches", true);
        var minValidEdgeRatio = Math.Clamp(node.GetDouble("minValidEdgeRatio", 0.2), 0, 1);
        var minGradientConsistency = Math.Clamp(node.GetDouble("minGradientConsistency", 0.3), 0, 1);
        var maxBackgroundCompetition = Math.Clamp(node.GetDouble("maxBackgroundCompetition", 0.85), 0, 1);
        var clutterEnabled = node.GetRoi("clutterRoi") is { Type: VisionRoiType.Rectangle };
        var effectiveMaxBgCompetition = clutterEnabled
            ? Math.Max(maxBackgroundCompetition, Math.Clamp(node.GetDouble("maxClutterScore", 0.2), 0, 1))
            : maxBackgroundCompetition;
        var minContrast = Math.Clamp(node.GetDouble("minContrast", 5), 0, 255);
        var minConfidence = Math.Clamp(node.GetDouble("minConfidence", 0.05), 0, 1);

        if (found && rejectFalseMatches && !clutterEnabled)
        {
            string? falseMatchReason = null;
            var hasValidEdge = outputs.TryGetValue("validEdgePointRatio", out var validEdgeOut) && validEdgeOut is not null;
            var validEdgeVal = hasValidEdge ? MatchingContract.ToDouble(validEdgeOut!.Value, 1d) : 1d;
            var hasGradCons = outputs.TryGetValue("gradientConsistency", out var gradConsOut) && gradConsOut is not null;
            var gradConsVal = hasGradCons ? MatchingContract.ToDouble(gradConsOut!.Value, 1d) : 1d;
            var hasBgComp = outputs.TryGetValue("backgroundCompetition", out var bgCompOut) && bgCompOut is not null;
            var bgCompVal = hasBgComp ? MatchingContract.ToDouble(bgCompOut!.Value, 0d) : 0d;
            var orientedModelPts = outputs.TryGetValue("orientedModelPointCount", out var orientedOut) && orientedOut is not null
                ? (long)Math.Round(MatchingContract.ToDouble(orientedOut.Value, 0))
                : 0L;

            if (hasValidEdge && minContrast > 0 && validEdgeVal < minValidEdgeRatio)
                falseMatchReason = "low-contrast";
            else if (hasGradCons && (orientedModelPts >= 8 || !managed) && gradConsVal < minGradientConsistency)
                falseMatchReason = "texture-only-false-match";
            else if (hasBgComp && bgCompVal > effectiveMaxBgCompetition)
                falseMatchReason = "high-clutter-false-match";

            if (falseMatchReason is not null)
            {
                found = false;
                count = 0L;
                score = 0d;
                maxOcclusionRatio = 0d;
                outputs["found"] = VisionValue.Boolean(false);
                outputs["count"] = VisionValue.Integer(0);
                outputs["score"] = VisionValue.Double(0d);
                outputs["calibratedScore"] = VisionValue.Double(0d);
                outputs["detections"] = VisionValue.Detections([]);
                summary["found"] = false;
                summary["reason"] = falseMatchReason;
            }
        }

        var measuredDeformation = found
            ? (outputs.TryGetValue("measuredDeformation", out var defOut)
                ? Math.Max(0d, MatchingContract.ToDouble(defOut.Value, 0d))
                : Math.Max(0d, MatchingContract.ToDouble(summary.GetValueOrDefault("meanEdgeDistancePx"), 0d)))
            : 0d;
        outputs["measuredDeformation"] = VisionValue.Double(measuredDeformation);
        summary["measuredDeformation"] = measuredDeformation;
        outputs["maxDeformationPx"] = VisionValue.Double(maxDeformationPx);
        summary["maxDeformationPx"] = (double)maxDeformationPx;

        double calibratedScore;
        if (found)
        {
            if (outputs.TryGetValue("calibratedScore", out var calOut))
            {
                calibratedScore = Math.Clamp(MatchingContract.ToDouble(calOut.Value, score), 0d, 1d);
            }
            else
            {
                var edgeCov = outputs.TryGetValue("edgeCoverage", out var ecOut) ? Math.Clamp(MatchingContract.ToDouble(ecOut.Value, 1d - maxOcclusionRatio), 0d, 1d) : Math.Clamp(1d - maxOcclusionRatio, 0d, 1d);
                var gradCons = outputs.TryGetValue("gradientConsistency", out var gcOut) ? Math.Clamp(MatchingContract.ToDouble(gcOut.Value, 1d), 0d, 1d) : 1d;
                var bgComp = outputs.TryGetValue("backgroundCompetition", out var bcOut) ? Math.Clamp(MatchingContract.ToDouble(bcOut.Value, 0d), 0d, 1d) : 0d;
                var qualityFactor = Math.Clamp(0.45 * edgeCov + 0.30 * gradCons + 0.25 * (1d - bgComp), 0d, 1d);
                var defPenalty = maxDeformationPx > 0
                    ? Math.Exp(-0.15 * Math.Max(0d, measuredDeformation - 1d) / Math.Max(1d, maxDeformationPx))
                    : 1d;
                calibratedScore = Math.Clamp(score * (0.7 + 0.3 * qualityFactor) * defPenalty, 0d, 1d);
            }
        }
        else
        {
            calibratedScore = 0d;
        }
        outputs["calibratedScore"] = VisionValue.Double(calibratedScore);
        summary["calibratedScore"] = calibratedScore;

        if (found && !managed)
            ApplyMultiTargetRanking(outputs, summary, node.GetString("sortBy", "calibratedScore"), minScoreValue, calibratedScore, maxOcclusionRatio, measuredDeformation);

        var expectedCount = node.GetInt("expectedCount", -1);
        var countDelta = expectedCount >= 0 ? count - expectedCount : 0L;
        var countChanged = expectedCount >= 0 && count != expectedCount;
        var countAlert = countChanged
            ? $"count-changed: expected {expectedCount}, actual {count} (delta {countDelta:+#;-#;0})"
            : "none";
        outputs["expectedCount"] = VisionValue.Integer(expectedCount);
        outputs["countDelta"] = VisionValue.Integer(countDelta);
        outputs["countChanged"] = VisionValue.Boolean(countChanged);
        outputs["countAlert"] = VisionValue.String(countAlert);
        summary["expectedCount"] = expectedCount;
        summary["countDelta"] = countDelta;
        summary["countChanged"] = countChanged;
        summary["countAlert"] = countAlert;

        var rawConfidence = found ? MatchingContract.NormalizeMargin(score, minScoreValue, 0d, 1d) : 0d;
        var calibratedConfidence = found ? MatchingContract.NormalizeMargin(calibratedScore, minScoreValue, 0d, 1d) : 0d;
        var effectiveConfidence = Math.Min(rawConfidence, calibratedConfidence);
        bool releaseBlocked;
        string verdict;
        if (!found)
        {
            releaseBlocked = true;
            verdict = "Fail";
        }
        else if (score < minScoreValue - 1e-9 || calibratedScore < minScoreValue - 1e-9)
        {
            releaseBlocked = true;
            verdict = calibratedScore < minScoreValue * 0.85 ? "Fail" : "Uncertain";
        }
        else if (effectiveConfidence < minConfidence - 1e-9)
        {
            releaseBlocked = true;
            verdict = "Uncertain";
        }
        else if (countChanged)
        {
            releaseBlocked = true;
            verdict = (count == 0 && expectedCount > 0) ? "Fail" : "Uncertain";
        }
        else
        {
            releaseBlocked = false;
            verdict = "Pass";
        }

        var frame = context.RequireImage("image").CoordinateFrame;
        var rawCandidateCount = summary.TryGetValue("rawCandidateCount", out var rawCandidateValue)
            ? (long)Math.Round(MatchingContract.ToDouble(rawCandidateValue, 0))
            : count + (long)Math.Round(MatchingContract.ToDouble(summary.GetValueOrDefault("suppressedCount"), 0));
        var candidates = MatchingContract.CollectCandidatesFromSummary(summary);
        var inlierCount = summary.TryGetValue("inlierCount", out var inlierValue)
            ? (long)Math.Round(MatchingContract.ToDouble(inlierValue, 0))
            : (found && outputs.TryGetValue("coverageScore", out var coverageForInliers) && outputs.TryGetValue("modelPointCount", out var modelPointsForInliers)
                ? (long)Math.Round(MatchingContract.ToDouble(coverageForInliers.Value, 0) * MatchingContract.ToDouble(modelPointsForInliers.Value, 0))
                : 0L);
        var occlusionRatio = maxOcclusionRatio;
        var failureReason = found ? "none" : DeriveShapeFailureReason(summary, rawCandidateCount, managed, trainingMode, previewOnly);
        MatchingContract.Apply(outputs, summary, new MatchingContractReport
        {
            NodeType = Type,
            AlgorithmBackend = managed ? "managed" : "jlvision",
            ScoreSemantics = managed
                ? "chamfer score = 0.7 * coverage + 0.3 * exp(-meanDistance/tolerance) * coverage (0..1, higher is better); globalScore = overall score; localScore = mean per-point edge proximity x gradient direction agreement"
                : "JLVision shape-model similarity score (0..1, higher is better); globalScore = overall shape score; localScore = mean per-point edge proximity x gradient direction agreement",
            AmbiguitySemantics = "second-best distinct candidate score / best score (0 = unique or no runner-up, 1 = tie)",
            CandidateCountSemantics = managed
                ? "candidates scored by the managed chamfer search (accepted + suppressed)"
                : "raw candidates returned by JLVision FindShapeModel before acceptance/NMS",
            InlierCountSemantics = managed
                ? "covered model points within tolerance = round(coverageScore * modelPointCount); 0 when not found"
                : "covered model points when coverageScore is reported (round(coverageScore * modelPointCount)); 0 otherwise",
            OverlapSemantics = "max axis-aligned IoU of the best match box with other accepted matches (0 when single target)",
            OcclusionRatioSemantics = "occludedPointRatio = 1 - edgeCoverage (fraction of model contour points with no scene edge within qualityTolerancePx); 0 when not found",
            ScoreThreshold = minScoreValue,
            CandidateCount = rawCandidateCount,
            InlierCount = inlierCount,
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
            CalibratedScore = calibratedScore,
            ReleaseBlocked = releaseBlocked,
            Verdict = verdict,
            Parameters = new Dictionary<string, object?>
            {
                ["engine"] = engine,
                ["minScore"] = minScoreValue,
                ["maxTargets"] = node.GetInt("maxTargets", 5),
                ["searchAngleStartDeg"] = node.GetDouble("searchAngleStartDeg", -180),
                ["searchAngleEndDeg"] = node.GetDouble("searchAngleEndDeg", 180),
                ["searchScaleMinPercent"] = node.GetDouble("searchScaleMinPercent", 50),
                ["searchScaleMaxPercent"] = node.GetDouble("searchScaleMaxPercent", 150),
                ["pyramidLevels"] = node.GetInt("pyramidLevels", 0),
                ["duplicateOverlap"] = node.GetDouble("duplicateOverlap", 0.3),
                ["minCenterDistance"] = node.GetDouble("minCenterDistance", 20),
                ["maxOverlap"] = node.GetDouble("maxOverlap", 0.5),
                ["greediness"] = node.GetDouble("greediness", 0.8),
                ["polarityMode"] = node.GetString("polarityMode", "auto"),
                ["subpixel"] = node.GetBool("subpixel", true),
                ["nmsMode"] = node.GetString("nmsMode", "hard"),
                ["maxOcclusionRatio"] = node.GetDouble("maxOcclusionRatio", 1),
                ["qualityTolerancePx"] = node.GetDouble("qualityTolerancePx", 2.5),
                ["timeoutMs"] = budget.TimeoutMs,
                ["computeBudgetMs"] = budget.ComputeBudgetMs,
                ["chamferTolerancePx"] = managed ? node.GetDouble("chamferTolerancePx", 2.5) : null,
                ["chamferAngleStepDeg"] = managed ? node.GetDouble("chamferAngleStepDeg", 5) : null,
                ["chamferScaleStepPercent"] = managed ? node.GetDouble("chamferScaleStepPercent", 10) : null
            },
            ExtraDiagnostics = new Dictionary<string, object?>
            {
                ["engine"] = engine,
                ["secondBestScore"] = summary.GetValueOrDefault("secondBestScore"),
                ["peakScore"] = summary.GetValueOrDefault("peakScore"),
                ["suppressedCount"] = summary.GetValueOrDefault("suppressedCount"),
                ["subpixelMethod"] = summary.GetValueOrDefault("subpixelMethod"),
                ["coverageScore"] = outputs.TryGetValue("coverageScore", out var coverageOut) ? coverageOut.Value : null,
                ["edgeCoverage"] = summary.GetValueOrDefault("edgeCoverage"),
                ["validEdgePointRatio"] = summary.GetValueOrDefault("validEdgePointRatio"),
                ["gradientConsistency"] = summary.GetValueOrDefault("gradientConsistency"),
                ["shapeOverlap"] = summary.GetValueOrDefault("shapeOverlap"),
                ["occludedPointRatio"] = summary.GetValueOrDefault("occludedPointRatio"),
                ["backgroundCompetition"] = summary.GetValueOrDefault("backgroundCompetition"),
                ["localScore"] = summary.GetValueOrDefault("localScore"),
                ["globalScore"] = summary.GetValueOrDefault("globalScore"),
                ["polarityMode"] = summary.GetValueOrDefault("polarityMode"),
                ["polarityModeResolved"] = summary.GetValueOrDefault("polarityModeResolved"),
                ["nmsMode"] = node.GetString("nmsMode", "hard"),
                ["maxOcclusionRatio"] = node.GetDouble("maxOcclusionRatio", 1),
                ["qualityTolerancePx"] = node.GetDouble("qualityTolerancePx", 2.5),
                ["subpixel"] = node.GetBool("subpixel", true),
                ["calibratedScore"] = calibratedScore,
                ["measuredDeformation"] = measuredDeformation,
                ["maxDeformationPx"] = maxDeformationPx,
                ["expectedCount"] = expectedCount,
                ["countDelta"] = countDelta,
                ["countChanged"] = countChanged,
                ["countAlert"] = countAlert,
                ["releaseBlocked"] = releaseBlocked,
                ["verdict"] = verdict
            },
            OverlayCount = result.Overlays?.Count ?? 0,
            Capabilities = new Dictionary<string, object?>
            {
                ["roi"] = true, ["mask"] = true, ["angleRange"] = true, ["scaleRange"] = true,
                ["pyramidLevels"] = true, ["minScore"] = true, ["multiCandidate"] = true, ["nms"] = true,
                ["timeout"] = true, ["computeBudget"] = true, ["visualization"] = true,
                ["failureReason"] = true, ["coordinateFrame"] = true,
                ["inlierCount"] = true, ["occlusionRatio"] = true,
                ["polarityModes"] = true, ["gradientDirection"] = true, ["subpixel"] = true,
                ["qualityMetrics"] = true, ["localAndGlobalScore"] = true,
                ["calibratedScore"] = true, ["multiTargetRanking"] = true,
                ["localDeformation"] = true, ["falseMatchRejection"] = true,
                ["countChangeDetection"] = true, ["releaseGate"] = true
            }
        });

        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }

    private NodeExecutorResult BuildBudgetFailure(NodeExecutionContext context, NodeDefinition node, MatchingBudget budget, string engine, CancellationToken cancellationToken)
    {
        var level = NodeCompletionGuards.DiagnosticsLevel(node);
        var reason = budget.ResolveExceededReason() ?? "timeout";
        var minScore = node.GetDouble("minScore", 0.6);
        var source = context.RequireImage("image");
        var frame = source.CoordinateFrame;
        var managed = engine is "managedchamfer" or "chamfer";
        var image = VisionImage.Own(source.Mat.Clone());
        return NodeOutputContracts.CreateOwnedResult(image, () =>
        {
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(image),
                ["found"] = VisionValue.Boolean(false),
                ["score"] = VisionValue.Double(0),
                ["scale"] = VisionValue.Double(1),
                ["scaleX"] = VisionValue.Double(1),
                ["scaleY"] = VisionValue.Double(1),
                ["count"] = VisionValue.Integer(0),
                ["detections"] = VisionValue.Detections([]),
                ["suppressedCount"] = VisionValue.Integer(0),
                ["suppressionReasonsJson"] = VisionValue.String("[]"),
                ["calibratedScore"] = VisionValue.Double(0d),
                ["measuredDeformation"] = VisionValue.Double(0d),
                ["maxDeformationPx"] = VisionValue.Double(node.GetInt("maxDeformationPx", 0)),
                ["expectedCount"] = VisionValue.Integer(node.GetInt("expectedCount", -1)),
                ["countDelta"] = VisionValue.Integer(node.GetInt("expectedCount", -1) >= 0 ? -node.GetInt("expectedCount", -1) : 0),
                ["countChanged"] = VisionValue.Boolean(node.GetInt("expectedCount", -1) > 0),
                ["countAlert"] = VisionValue.String(node.GetInt("expectedCount", -1) > 0 ? $"count-changed: expected {node.GetInt("expectedCount", -1)}, actual 0 (delta {-node.GetInt("expectedCount", -1):+#;-#;0})" : "none")
            };
            var summary = new Dictionary<string, object?>
            {
                ["found"] = false, ["score"] = 0d, ["reason"] = reason, ["rawCandidateCount"] = 0,
                ["engine"] = engine, ["matchingBackend"] = managed ? "managed" : "jlvision",
                ["algorithmBackend"] = managed ? "managed" : "jlvision",
                ["elapsedMs"] = budget.ElapsedMs, ["timeoutMs"] = budget.TimeoutMs,
                ["computeBudgetMs"] = budget.ComputeBudgetMs
            };
            var diag = NodeCompletionGuards.BuildDiagnostics(Type, level, 1, 1,
                ("engine", engine), ("found", false), ("score", 0d), ("count", 0L), ("reason", reason),
                ("timeoutMs", budget.TimeoutMs), ("computeBudgetMs", budget.ComputeBudgetMs),
                ("elapsedMs", budget.ElapsedMs));
            outputs["diagnostics"] = VisionValue.String(diag);
            summary["diagnostics"] = diag;
            MatchingContract.Apply(outputs, summary, new MatchingContractReport
            {
                NodeType = Type,
                AlgorithmBackend = managed ? "managed" : "jlvision",
                ScoreSemantics = managed
                    ? "chamfer score = 0.7 * coverage + 0.3 * exp(-meanDistance/tolerance) * coverage (0..1, higher is better); globalScore = overall score; localScore = mean per-point edge proximity x gradient direction agreement"
                    : "JLVision shape-model similarity score (0..1, higher is better); globalScore = overall shape score; localScore = mean per-point edge proximity x gradient direction agreement",
                AmbiguitySemantics = "second-best distinct candidate score / best score (0 = unique or no runner-up, 1 = tie)",
                CandidateCountSemantics = managed
                    ? "candidates scored by the managed chamfer search (accepted + suppressed)"
                    : "raw candidates returned by JLVision FindShapeModel before acceptance/NMS",
                InlierCountSemantics = managed
                    ? "covered model points within tolerance = round(coverageScore * modelPointCount); 0 when not found"
                    : "covered model points when coverageScore is reported (round(coverageScore * modelPointCount)); 0 otherwise",
                OverlapSemantics = "max axis-aligned IoU of the best match box with other accepted matches (0 when single target)",
                OcclusionRatioSemantics = "occludedPointRatio = 1 - edgeCoverage (fraction of model contour points with no scene edge within qualityTolerancePx); 0 when not found",
                ScoreThreshold = minScore,
                CandidateCount = 0,
                InlierCount = 0,
                OcclusionRatio = 0,
                FailureReason = reason,
                CoordinateFrame = frame,
                ElapsedMs = budget.ElapsedMs,
                TimeoutMs = budget.TimeoutMs,
                ComputeBudgetMs = budget.ComputeBudgetMs,
                BudgetExceededReason = reason,
                CalibratedScore = 0d,
                ReleaseBlocked = true,
                Verdict = "Fail",
                Parameters = new Dictionary<string, object?>
                {
                    ["engine"] = engine, ["minScore"] = minScore,
                    ["polarityMode"] = node.GetString("polarityMode", "auto"),
                    ["subpixel"] = node.GetBool("subpixel", true),
                    ["nmsMode"] = node.GetString("nmsMode", "hard"),
                    ["maxOcclusionRatio"] = node.GetDouble("maxOcclusionRatio", 1),
                    ["qualityTolerancePx"] = node.GetDouble("qualityTolerancePx", 2.5),
                    ["timeoutMs"] = budget.TimeoutMs, ["computeBudgetMs"] = budget.ComputeBudgetMs
                },
                OverlayCount = 0,
                Capabilities = new Dictionary<string, object?>
                {
                    ["roi"] = true, ["mask"] = true, ["angleRange"] = true, ["scaleRange"] = true,
                    ["pyramidLevels"] = true, ["minScore"] = true, ["multiCandidate"] = true, ["nms"] = true,
                    ["timeout"] = true, ["computeBudget"] = true, ["visualization"] = true,
                    ["failureReason"] = true, ["coordinateFrame"] = true,
                    ["inlierCount"] = true, ["occlusionRatio"] = true,
                    ["polarityModes"] = true, ["gradientDirection"] = true, ["subpixel"] = true,
                    ["qualityMetrics"] = true, ["localAndGlobalScore"] = true
                }
            });
            return new NodeExecutorResult(outputs, summary, []);
        }, cancellationToken);
    }

    private static string DeriveShapeFailureReason(Dictionary<string, object?> summary, long rawCandidateCount, bool managed, bool trainingMode, bool previewOnly)
    {
        if (trainingMode) return "training-mode";
        if (previewOnly) return "preview-only";
        if (summary.TryGetValue("reason", out var reasonValue) && reasonValue is string reason && !string.IsNullOrWhiteSpace(reason))
            return reason;
        if (managed && rawCandidateCount <= 0) return "score-below-threshold";
        if (rawCandidateCount <= 0) return "no-candidate";
        return "score-below-threshold";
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
        var polarityMode = node.GetString("polarityMode", "auto").Trim().ToLowerInvariant();
        if (polarityMode is not ("auto" or "positive" or "negative" or "bidirectional" or "local"
            or "use_polarity" or "negative_polarity" or "ignore_global_polarity" or "ignore_local_polarity" or "ignorelocalpolarity"))
            throw new InvalidOperationException("polarityMode must be auto|positive|negative|bidirectional|local.");
        var nmsMode = node.GetString("nmsMode", "hard").Trim().ToLowerInvariant();
        if (nmsMode is not ("hard" or "soft"))
            throw new InvalidOperationException("nmsMode must be hard or soft.");
        var maxOcclusionRatio = node.GetDouble("maxOcclusionRatio", 1);
        if (!double.IsFinite(maxOcclusionRatio) || maxOcclusionRatio is < 0 or > 1)
            throw new InvalidOperationException("maxOcclusionRatio must be finite in [0,1].");
        var qualityTolerancePx = node.GetDouble("qualityTolerancePx", 2.5);
        if (!double.IsFinite(qualityTolerancePx) || qualityTolerancePx is < 0.5 or > 20)
            throw new InvalidOperationException("qualityTolerancePx must be finite in 0.5..20.");
        var angleStart = node.GetDouble("searchAngleStartDeg", -180);
        var angleEnd = node.GetDouble("searchAngleEndDeg", 180);
        if (!double.IsFinite(angleStart) || !double.IsFinite(angleEnd) || angleStart > angleEnd)
            throw new InvalidOperationException("searchAngleStartDeg must be finite and <= searchAngleEndDeg.");
        var scaleMinPct = node.GetDouble("searchScaleMinPercent", 50);
        var scaleMaxPct = node.GetDouble("searchScaleMaxPercent", 150);
        if (!double.IsFinite(scaleMinPct) || !double.IsFinite(scaleMaxPct) || scaleMinPct <= 0 || scaleMinPct > scaleMaxPct)
            throw new InvalidOperationException("searchScaleMinPercent must be finite, > 0, and <= searchScaleMaxPercent.");
        var expectedCount = node.GetInt("expectedCount", -1);
        if (expectedCount < -1)
            throw new InvalidOperationException("expectedCount must be >= -1 (-1 disables count change detection).");
        var minConfidence = node.GetDouble("minConfidence", 0.05);
        if (!double.IsFinite(minConfidence) || minConfidence is < 0 or > 1)
            throw new InvalidOperationException("minConfidence must be finite in [0,1].");
        var minValidEdgeRatio = node.GetDouble("minValidEdgeRatio", 0.2);
        var minGradientConsistency = node.GetDouble("minGradientConsistency", 0.3);
        var maxBackgroundCompetition = node.GetDouble("maxBackgroundCompetition", 0.85);
        if (!double.IsFinite(minValidEdgeRatio) || minValidEdgeRatio is < 0 or > 1 ||
            !double.IsFinite(minGradientConsistency) || minGradientConsistency is < 0 or > 1 ||
            !double.IsFinite(maxBackgroundCompetition) || maxBackgroundCompetition is < 0 or > 1)
            throw new InvalidOperationException("minValidEdgeRatio, minGradientConsistency, and maxBackgroundCompetition must be finite in [0,1].");
    }

    private static void ApplyMultiTargetRanking(
        Dictionary<string, VisionValue> outputs,
        Dictionary<string, object?> summary,
        string sortByRaw,
        double minScore,
        double topCalibratedScore,
        double topOcclusionRatio,
        double topMeasuredDeformation)
    {
        if (!summary.TryGetValue("candidateList", out var listObj) || listObj is not IEnumerable<object?> rawList)
            return;
        var entries = rawList.OfType<IDictionary<string, object?>>().ToList();
        if (entries.Count == 0) return;

        var topScore = Math.Max(1e-9, MatchingContract.ToDouble(entries[0].TryGetValue("score", out var s0) ? s0 : null, 1d));
        var calibrationScale = Math.Clamp(topCalibratedScore / topScore, 0d, 1d);
        foreach (var entry in entries)
        {
            var entryScore = MatchingContract.ToDouble(entry.TryGetValue("score", out var sv) ? sv : null, 0d);
            var entryCal = entry.TryGetValue("calibratedScore", out var cv) && cv is not null
                ? Math.Clamp(MatchingContract.ToDouble(cv, entryScore), 0d, 1d)
                : Math.Clamp(entryScore * calibrationScale, 0d, 1d);
            var entryConf = minScore >= 1d - 1e-9
                ? (entryCal >= minScore ? 1d : 0d)
                : Math.Clamp((entryCal - minScore) / Math.Max(1e-9, 1d - minScore), 0d, 1d);
            entry["calibratedScore"] = entryCal;
            entry["confidence"] = entryConf;
            if (!entry.ContainsKey("occlusionRatio")) entry["occlusionRatio"] = topOcclusionRatio;
            if (!entry.ContainsKey("measuredDeformation")) entry["measuredDeformation"] = topMeasuredDeformation;
        }

        if (entries.Count <= 1)
        {
            entries[0]["rank"] = 1;
            return;
        }

        var sortBy = sortByRaw.Trim().ToLowerInvariant();
        var sorted = sortBy switch
        {
            "position" or "rowfirst" => entries
                .OrderBy(e => MatchingContract.ToDouble(e.TryGetValue("y", out var y) ? y : null, 0d))
                .ThenBy(e => MatchingContract.ToDouble(e.TryGetValue("x", out var x) ? x : null, 0d))
                .ThenByDescending(e => MatchingContract.ToDouble(e.TryGetValue("calibratedScore", out var c) ? c : null, 0d))
                .ToList(),
            "score" => entries
                .OrderByDescending(e => MatchingContract.ToDouble(e.TryGetValue("score", out var s) ? s : null, 0d))
                .ThenBy(e => MatchingContract.ToDouble(e.TryGetValue("y", out var y) ? y : null, 0d))
                .ThenBy(e => MatchingContract.ToDouble(e.TryGetValue("x", out var x) ? x : null, 0d))
                .ToList(),
            _ => entries
                .OrderByDescending(e => MatchingContract.ToDouble(e.TryGetValue("calibratedScore", out var c) ? c : null, 0d))
                .ThenByDescending(e => MatchingContract.ToDouble(e.TryGetValue("confidence", out var cf) ? cf : null, 0d))
                .ThenBy(e => MatchingContract.ToDouble(e.TryGetValue("y", out var y) ? y : null, 0d))
                .ThenBy(e => MatchingContract.ToDouble(e.TryGetValue("x", out var x) ? x : null, 0d))
                .ToList()
        };

        for (var i = 0; i < sorted.Count; i++)
        {
            sorted[i]["index"] = i;
            sorted[i]["rank"] = i + 1;
        }
        summary["candidateList"] = sorted;

        if (outputs.TryGetValue("detections", out var detVal) && detVal.Value is IReadOnlyList<VisionDetection> dets && dets.Count == sorted.Count)
        {
            var reordered = sorted.Select((e, newIdx) =>
            {
                var ex = MatchingContract.ToDouble(e.TryGetValue("x", out var xv) ? xv : null, 0d);
                var ey = MatchingContract.ToDouble(e.TryGetValue("y", out var yv) ? yv : null, 0d);
                var match = dets.OrderBy(d => Math.Pow(d.BoundingBox.X + d.BoundingBox.Width / 2d - ex, 2) + Math.Pow(d.BoundingBox.Y + d.BoundingBox.Height / 2d - ey, 2)).First();
                return match with { Index = newIdx };
            }).ToArray();
            outputs["detections"] = VisionValue.Detections(reordered);
            var best = sorted[0];
            var bx = MatchingContract.ToDouble(best.TryGetValue("x", out var bxv) ? bxv : null, 0d);
            var by = MatchingContract.ToDouble(best.TryGetValue("y", out var byv) ? byv : null, 0d);
            var bang = MatchingContract.ToDouble(best.TryGetValue("angle", out var bav) ? bav : null, 0d);
            var bscale = MatchingContract.ToDouble(best.TryGetValue("scale", out var bsv) ? bsv : null, 1d);
            var bscore = MatchingContract.ToDouble(best.TryGetValue("score", out var bsc) ? bsc : null, 0d);
            var bcal = MatchingContract.ToDouble(best.TryGetValue("calibratedScore", out var bcalv) ? bcalv : null, bscore);
            outputs["x"] = VisionValue.Double(bx);
            outputs["y"] = VisionValue.Double(by);
            outputs["angle"] = VisionValue.Double(bang);
            outputs["scale"] = VisionValue.Double(bscale);
            outputs["score"] = VisionValue.Double(bscore);
            outputs["calibratedScore"] = VisionValue.Double(bcal);
            outputs["center"] = VisionValue.Point(new(bx, by));
            outputs["position"] = VisionValue.Point(new(bx, by));
            outputs["pose"] = VisionValue.Pose(new(bx, by, bang));
            outputs["rectangle"] = VisionValue.Rectangle(reordered[0].BoundingBox);
        }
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
