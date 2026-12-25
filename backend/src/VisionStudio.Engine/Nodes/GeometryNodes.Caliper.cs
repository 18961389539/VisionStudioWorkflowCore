using VisionStudio.Algorithms;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class CaliperNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.caliper";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => MeasurementDefinitionValidation.SearchLine(node, catalog, connectedInputs);


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => ExecuteShared(context, node, cancellationToken, "edgeThreshold", 12, "none");

    internal static ValueTask<NodeExecutorResult> ExecuteShared(NodeExecutionContext context, NodeDefinition node,
        CancellationToken cancellationToken, string contrastParameter, double defaultContrast, string defaultRefine)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var nodeType = node.Type;
        var sourceImage = context.RequireImage("image");
        if (sourceImage.Mat.Empty())
            throw new InvalidOperationException("Caliper measurement requires a non-empty image.");

        var search = SubpixelEdgeCore.ResolveSearchLine(context, node);
        var sampleWidth = SubpixelEdgeCore.NormalizeSampleWidth(SubpixelEdgeCore.ClampedIntParameter(node, "sampleWidth", 5, 1, 99));
        var minContrast = Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, contrastParameter, defaultContrast));
        if (minContrast > 255)
            throw new InvalidOperationException($"{nodeType} {contrastParameter} must be within 0..255 in normalized 8-bit gray levels.");
        var inputBitDepth = node.GetInt("inputBitDepth", 0);
        if (inputBitDepth != 0 && inputBitDepth is < 8 or > 16)
            throw new InvalidOperationException($"{nodeType} inputBitDepth must be 0 (auto) or within 8..16.");
        var sourceDepth = sourceImage.Mat.Depth();
        var sourceBitDepth = inputBitDepth > 0 ? inputBitDepth : sourceDepth == MatType.CV_16U ? 16 : 8;
        var normalizationMode = sourceDepth == MatType.CV_8U ? "identity-8bit"
            : sourceDepth == MatType.CV_16U
                ? inputBitDepth > 0 ? $"uint16-{inputBitDepth}bit-to-float32" : "uint16-full-range-to-float32"
                : "numeric-to-float32";
        var polarity = SubpixelEdgeCore.ChoiceParameter(node, "polarity", "any", "any", "rising", "falling", "auto");
        var direction = SubpixelEdgeCore.ChoiceParameter(node, "direction", "strongest", "strongest", "firstfromstart", "firstfromend",
            "closestcenter", "nearesttheory", "historical", "continuity");
        var refine = SubpixelEdgeCore.ChoiceParameter(node, "refine", defaultRefine, "none", "parabolic", "esf", "centroid", "gaussian", "sigmoid", "adaptive", "auto");
        var suppressGlare = node.GetBool("suppressGlare", true);
        var blurCompensation = node.GetBool("blurCompensation", true);
        var confidenceLevel = SubpixelEdgeCore.RequireFiniteParameter(node, "confidenceLevel", 0.95);
        if (confidenceLevel is <= 0 or >= 1)
            throw new InvalidOperationException($"{nodeType} confidenceLevel must be within (0, 1).");
        var expectedEdgePosition = OptionalParameter(node, "expectedEdgePosition");
        var centerPosition = OptionalParameter(node, "centerPosition");
        var continuityHint = OptionalParameter(node, "continuityHint");
        var historicalPositions = ParseHistoricalPositions(node);
        var sigma = SubpixelEdgeCore.SigmaParameter(node);
        var roi = ContourNodesHelper.ResolveRoi(context, node);
        var cal = CaliperCalibrationContext.Resolve(context, node, nodeType);

        Mat? mask = null;
        try
        {
            if (roi is not null)
                mask = roi.BuildMaskForMeasurement(sourceImage.Mat.Size(), cancellationToken);
            var gray = PreprocessImageHelpers.ToGrayFloat32(sourceImage.Mat, out var autoGray, out var owned, inputBitDepth > 0 ? inputBitDepth : null);
            try
            {
                if (MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y) < 2)
                    throw new InvalidOperationException("The search line is too short (minimum 2 px).");
                var (start, end, clamped, intersects) = SubpixelEdgeCore.ClampLine(search.Start, search.End, gray.Cols, gray.Rows);
                var clippedLine = new VisionLine2D(start, end);
                var searchLine = intersects ? clippedLine : search;
                var clippedLength = MeasurementMath.Hypot(end.X - start.X, end.Y - start.Y);
                // measure.caliper 需要候选集来判定歧义，不能只在诊断捕获开启时才收集。
                var candidates = CaliperEdgeDiagnosticCapture.Enabled || nodeType is "measure.caliper" or "feature.edgeSubpixel" ? new List<CaliperEdgeCandidate>() : null;
                double[] profile = [];
                double[] rawProfile = [];
                SubpixelEdgeRefinement.GlareAnalysisResult? glare = null;
                SubpixelEdgeRefinement.LocalExposureResult? exposure = null;
                SubpixelEdgeRefinement.AutoPolarityResult? autoPolarity = null;
                SubpixelEdgeRefinement.BlurCompensationResult? blurComp = null;
                var effectivePolarity = polarity;
                var spacing = 0d;
                var edge = !intersects
                    ? SubpixelEdgeCore.EdgeResult.NotFound("search-line-outside-image")
                    : clippedLength < 2
                        ? SubpixelEdgeCore.EdgeResult.NotFound("search-line-clipped-too-short")
                        : SampleAndFind();
                var filter = ProfileFilter(profile, sigma);
                SubpixelEdgeCore.EdgeResult SampleAndFind()
                {
                    rawProfile = SubpixelEdgeCore.SampleProfile(gray, mask, start, end, sampleWidth, out _, out spacing, cancellationToken);
                    exposure = SubpixelEdgeRefinement.AnalyzeLocalExposure(rawProfile);
                    glare = suppressGlare
                        ? SubpixelEdgeRefinement.SuppressGlare(rawProfile)
                        : new SubpixelEdgeRefinement.GlareAnalysisResult(rawProfile, false, false, 0, 0, new bool[rawProfile.Length]);
                    profile = glare.SuppressedProfile;
                    autoPolarity = SubpixelEdgeRefinement.DetectPolarity(profile, minContrast);
                    effectivePolarity = polarity == "auto"
                        ? (autoPolarity.Polarity == "none" ? "any" : autoPolarity.Polarity)
                        : polarity;
                    var foundEdge = SubpixelEdgeCore.FindEdge(profile, spacing, effectivePolarity, minContrast, direction, refine, sigma, cancellationToken, candidates,
                        double.IsFinite(centerPosition) ? centerPosition : null,
                        double.IsFinite(expectedEdgePosition) ? expectedEdgePosition : null,
                        historicalPositions,
                        double.IsFinite(continuityHint) ? continuityHint : null);
                    if (foundEdge.Found && blurCompensation && spacing > 0)
                    {
                        blurComp = SubpixelEdgeRefinement.CompensateBlur(profile, foundEdge.Position / spacing, spacing);
                        if (blurComp.Compensated && refine != "none")
                        {
                            foundEdge = foundEdge with { Position = blurComp.CompensatedPositionIndex * spacing };
                        }
                    }
                    return foundEdge;
                }
                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(sourceImage.CloneOwned()),
                    ["found"] = VisionValue.Boolean(edge.Found),
                    ["searchLine"] = VisionValue.Line(searchLine),
                    ["sampleCount"] = VisionValue.Integer(edge.SampleCount),
                    ["sourceBitDepth"] = VisionValue.Integer(sourceBitDepth),
                    ["normalizationMode"] = VisionValue.String(normalizationMode),
                    ["contrastUnit"] = VisionValue.String("normalized-8bit-gray-levels")
                };
                if (nodeType == "feature.edgeSubpixel")
                {
                    var fallbackUsed = profile.Length > 0 && profile.Length < 8;
                    outputs["searchLineSource"] = VisionValue.String(context.TryGetValue("searchLine", out _) ? "port" : "parameters");
                    outputs["effectiveSampleWidth"] = VisionValue.Integer(sampleWidth);
                    outputs["filterBackend"] = VisionValue.String(filter.Backend);
                    outputs["effectiveSigma"] = VisionValue.Double(filter.EffectiveSigma);
                    outputs["fallbackUsed"] = VisionValue.Boolean(fallbackUsed);
                    outputs["fallbackReason"] = VisionValue.String(fallbackUsed ? "short-profile-gradient" : filter.FallbackReason);
                }
                var overlays = new List<VisionOverlay>();
                if (intersects) overlays.Add(VisionGeometryHelpers.OverlayLine((nodeType == "feature.edgeSubpixel" ? "edge-search" : "caliper-search"), searchLine, "#597ef7", 1.5));
                VisionPoint2D? edgePoint = null;
                if (edge.Found)
                {
                    edgePoint = SubpixelEdgeCore.Locate(start, end, edge.Position);
                    outputs["point"] = VisionValue.Point(edgePoint.Value);
                    outputs["strength"] = VisionValue.Double(edge.Strength);
                    var edgeQuality = CaliperAdvancedMath.EvaluateEdgeQuality(profile, edge.Position / spacing, edge.Strength, spacing);
                    outputs["edgeQuality"] = VisionValue.Double(edgeQuality.Score);
                    outputs["edgeSignalToNoise"] = VisionValue.Double(edgeQuality.SignalToNoise);
                    outputs["positionUncertainty"] = VisionValue.Double(edgeQuality.PositionUncertaintyPx);

                    if (double.IsFinite(edge.FitError) && edge.FitError >= 0)
                        outputs["fitError"] = VisionValue.Double(edge.FitError);
                    overlays.Add(new VisionOverlay(nodeType == "feature.edgeSubpixel" ? "edge-subpixel" : "caliper-edge", VisionOverlayType.Point,
                        X: edgePoint.Value.X, Y: edgePoint.Value.Y, Stroke: "#f5222d", StrokeWidth: 3));
                    overlays.Add(new VisionOverlay("caliper-label", VisionOverlayType.Text,
                        Label: $"G={edge.Strength:0.0}", X: edgePoint.Value.X + 7, Y: edgePoint.Value.Y - 7,
                        Stroke: "#ff7875", StrokeWidth: 1));
                }

                var found = edge.Found;
                var reason = edge.Reason;
                double? strengthMarginForAssess = null;
                IReadOnlyList<SubpixelEdgeRefinement.RankedEdgeCandidate> rankedCandidates = [];
                if (candidates is { Count: > 0 } && spacing > 0)
                {
                    rankedCandidates = SubpixelEdgeRefinement.RankCandidates(
                        profile, spacing,
                        candidates.Select(c => (c.Position / spacing, c.Amplitude)).ToArray(),
                        glare, direction,
                        double.IsFinite(centerPosition) ? centerPosition : null,
                        double.IsFinite(expectedEdgePosition) ? expectedEdgePosition : null,
                        exposure);
                    outputs["rankedCandidatesJson"] = VisionValue.String(JsonSerializer.Serialize(rankedCandidates.Take(10)));
                }

                if (nodeType == "measure.caliper")
                {
                    var requestedLength = MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y);
                    outputs["requestedSearchLine"] = VisionValue.Line(search);
                    outputs["effectiveSearchLine"] = VisionValue.Line(searchLine);
                    outputs["clippedLengthRatio"] = VisionValue.Double(requestedLength > 0 ? clippedLength / requestedLength : 0);
                    // 短剖面会退到忽略 sigma 的托管梯度：把实际滤波器/有效 sigma 显式化，
                    // 避免同一参数在不同图像尺寸下产生无法解释的定位差异。
                    outputs["filterBackend"] = VisionValue.String(filter.Backend);
                    outputs["effectiveSigma"] = VisionValue.Double(filter.EffectiveSigma);
                    outputs["fallbackReason"] = VisionValue.String(filter.FallbackReason);
                    outputs["reason"] = VisionValue.String(reason);
                    outputs["edgeModelUsed"] = VisionValue.String(edge.Model);
                    var ambiguityMargin = Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, "ambiguityMargin", 0));
                    var rivals = candidates is null || !edge.Found
                        ? []
                        : candidates.Where(candidate => Math.Sign(candidate.Amplitude) == Math.Sign(edge.Strength)
                                && Math.Abs(candidate.Position - edge.Position) > 1e-9)
                            .OrderByDescending(candidate => Math.Abs(candidate.Amplitude)).ToArray();
                    outputs["candidateCount"] = VisionValue.Integer(candidates?.Count ?? 0);
                    if (candidates is null || candidates.Count == 0)
                    {
                        outputs["ambiguous"] = VisionValue.Boolean(false);
                    }
                    else
                    {
                        var runnerUp = rivals.Length == 0 ? (CaliperEdgeCandidate?)null : rivals[0];
                        var margin = runnerUp is null ? double.PositiveInfinity : Math.Abs(edge.Strength) - Math.Abs(runnerUp.Amplitude);
                        if (double.IsFinite(margin)) strengthMarginForAssess = margin;
                        var ambiguous = ambiguityMargin > 0 && runnerUp is not null && margin < ambiguityMargin;
                        outputs["ambiguous"] = VisionValue.Boolean(ambiguous);
                        if (double.IsFinite(margin)) outputs["strengthMargin"] = VisionValue.Double(margin);
                        if (runnerUp is not null) outputs["runnerUpPoint"] = VisionValue.Point(SubpixelEdgeCore.Locate(start, end, runnerUp.Position));
                        if (ambiguous)
                        {
                            // 强度余量低于门限时两个候选都可能才是真边缘：不给出唯一测量点，让下游显式处理。
                            found = false;
                            reason = "ambiguous-edge";
                            outputs["found"] = VisionValue.Boolean(false);
                            outputs["reason"] = VisionValue.String(reason);
                            outputs.Remove("point");
                            outputs.Remove("strength");
                            outputs.Remove("fitError");
                            overlays.RemoveAll(overlay => overlay.Id is "caliper-edge" or "caliper-label");
                        }
                    }
                }

                var detectedPolarity = autoPolarity?.Polarity is { Length: > 0 } p && p != "none"
                    ? p
                    : (found ? (edge.Strength >= 0 ? "rising" : "falling") : "none");
                var polarityConfidence = autoPolarity?.Confidence ?? (found ? 1.0 : 0.0);
                outputs["detectedPolarity"] = VisionValue.String(detectedPolarity);
                outputs["polarityConfidence"] = VisionValue.Double(polarityConfidence);
                outputs["glareDetected"] = VisionValue.Boolean(glare?.HasGlare ?? false);
                outputs["glareSaturatedRatio"] = VisionValue.Double(glare?.SaturatedRatio ?? 0.0);
                outputs["exposureAnomalyDetected"] = VisionValue.Boolean(exposure?.HasExposureAnomaly ?? false);
                outputs["underexposedRatio"] = VisionValue.Double(exposure?.UnderexposedRatio ?? 0.0);
                outputs["overexposedRatio"] = VisionValue.Double(exposure?.OverexposedRatio ?? 0.0);
                outputs["localDynamicRange"] = VisionValue.Double(exposure?.DynamicRange ?? 0.0);
                outputs["exposureAnomalyReason"] = VisionValue.String(exposure?.AnomalyReason ?? "ok");
                outputs["blurCompensated"] = VisionValue.Boolean(blurComp?.Compensated ?? false);
                var candidateCountOut = candidates?.Count ?? (found ? 1 : 0);
                var selectedCandidateOut = found
                    ? (rankedCandidates.Count > 0 ? SubpixelEdgeRefinement.SelectCandidateIndex(rankedCandidates, edge.Position) : 1)
                    : 0;
                outputs["candidateCount"] = VisionValue.Integer(candidateCountOut);
                outputs["selectedCandidate"] = VisionValue.Integer(selectedCandidateOut);

                SubpixelEdgeRefinement.EdgeAssessment? assessment = null;
                double? measuredValueInUnit = null;
                double? uncertaintyInUnit = null;
                if (found && spacing > 0)
                {
                    var runnerUpQuality = rankedCandidates.Count > 1 ? rankedCandidates[1].QualityScore : (double?)null;
                    assessment = SubpixelEdgeRefinement.AssessEdge(
                        rawProfile, edge.Position / spacing, edge.Strength, spacing,
                        edge.FitError, strengthMarginForAssess, runnerUpQuality, glare, minContrast,
                        exposure: exposure);
                    measuredValueInUnit = edgePoint.HasValue
                        ? cal.MeasureDistance(searchLine.Start, edgePoint.Value)
                        : cal.ConvertLength(edge.Position);
                    uncertaintyInUnit = cal.ConvertLength(assessment.PositionUncertaintyPx);
                    var ci = VisionStudio.Algorithms.OpenCv.Measurement.UncertaintyPropagator.ComputeConfidenceInterval(
                        measuredValueInUnit.Value, uncertaintyInUnit.Value, confidenceLevel);
                    outputs["value"] = VisionValue.Double(measuredValueInUnit.Value);
                    outputs["edgeQuality"] = VisionValue.Double(assessment.QualityScore);
                    outputs["edgeStrength"] = VisionValue.Double(assessment.QualityScore);
                    outputs["qualityScore"] = VisionValue.Double(assessment.QualityScore);
                    outputs["confidence"] = VisionValue.Double(assessment.Confidence);
                    outputs["edgeSignalToNoise"] = VisionValue.Double(assessment.SignalToNoise);
                    outputs["positionUncertainty"] = VisionValue.Double(uncertaintyInUnit.Value);
                    outputs["uncertainty"] = VisionValue.Double(uncertaintyInUnit.Value);
                    outputs["confidenceIntervalLower"] = VisionValue.Double(ci.Lower);
                    outputs["confidenceIntervalUpper"] = VisionValue.Double(ci.Upper);
                    outputs["confidenceLevel"] = VisionValue.Double(ci.Level);
                    outputs["blurSigma"] = VisionValue.Double(assessment.BlurSigma);
                    outputs["qualityPassed"] = VisionValue.Boolean(assessment.IsStable);
                    outputs["requiresManualReview"] = VisionValue.Boolean(assessment.RequiresManualReview);
                    outputs["failureCategory"] = VisionValue.String(assessment.FailureCategory);
                    outputs["failureReason"] = VisionValue.String(assessment.FailureReason);
                    outputs["verdict"] = VisionValue.String(assessment.IsStable ? "Pass" : "Uncertain");
                }
                else
                {
                    var maxRawGrad = autoPolarity is not null
                        ? Math.Max(autoPolarity.RisingStrength, autoPolarity.FallingStrength)
                        : 0d;
                    var failCat = glare?.SevereGlare == true
                        ? SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare
                        : exposure?.SevereExposureAnomaly == true
                            ? (exposure.HasUnderexposure && !exposure.HasOverexposure
                                ? SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark
                                : SubpixelEdgeRefinement.EdgeFailureCategories.ExposureAnomaly)
                            : reason == "ambiguous-edge" || (maxRawGrad > 1.0 && maxRawGrad < minContrast)
                                ? SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast
                                : SubpixelEdgeRefinement.EdgeFailureCategories.NoEdgeFound;
                    outputs.Remove("value");
                    outputs["confidence"] = VisionValue.Double(0.0);
                    outputs["qualityScore"] = VisionValue.Double(0.0);
                    outputs["qualityPassed"] = VisionValue.Boolean(false);
                    outputs["requiresManualReview"] = VisionValue.Boolean(true);
                    outputs["failureCategory"] = VisionValue.String(failCat);
                    outputs["failureReason"] = VisionValue.String(reason);
                    outputs["verdict"] = VisionValue.String(reason == "ambiguous-edge" ? "Uncertain" : "Skipped");
                }

                if (candidates is not null)
                {
                    int? selectedIndex = candidates.Count == 0 ? null : direction switch
                    {
                        "firstfromstart" => Enumerable.Range(0, candidates.Count).MinBy(i => candidates[i].Position),
                        "firstfromend" => Enumerable.Range(0, candidates.Count).MaxBy(i => candidates[i].Position),
                        _ => Enumerable.Range(0, candidates.Count).MaxBy(i => Math.Abs(candidates[i].Amplitude))
                    };
                    CaliperEdgeDiagnosticCapture.Publish(new(gray.Cols, gray.Rows, sourceImage.CoordinateFrame,
                        search.Start, search.End, intersects ? start : null, intersects ? end : null, clamped,
                        intersects ? MeasurementMath.Hypot(start.X - search.Start.X, start.Y - search.Start.Y) : 0,
                        spacing, minContrast, sampleWidth, polarity, direction, refine, edge.Found, edge.Reason,
                        profile, candidates, selectedIndex, edge.Found ? edge.Position : null, edgePoint,
                        edge.Found ? edge.Strength : null,
                        edge.Found && double.IsFinite(edge.FitError) && edge.FitError >= 0 ? edge.FitError : null));
                }

                var baseDiagnosticFields = new List<(string Key, object? Value)>
                {
                    ("found", found), ("reason", reason), ("sampleCount", edge.SampleCount),
                    ("polarity", polarity), ("direction", direction), ("refine", refine), ("edgeModelUsed", edge.Model), ("sigma", sigma),
                    (contrastParameter, minContrast), ("sampleWidth", sampleWidth),
                    ("sourceBitDepth", sourceBitDepth), ("normalizationMode", normalizationMode),
                    ("contrastUnit", "normalized-8bit-gray-levels"),
                    ("lineClampedToImage", clamped), ("roi", roi?.Type.ToString() ?? "FullImage")
                };
                if (nodeType == "feature.edgeSubpixel")
                {
                    baseDiagnosticFields.Add(("searchLineSource", context.TryGetValue("searchLine", out _) ? "port" : "parameters"));
                    baseDiagnosticFields.Add(("effectiveSampleWidth", sampleWidth));
                    baseDiagnosticFields.Add(("fallbackUsed", profile.Length > 0 && profile.Length < 8));
                    baseDiagnosticFields.Add(("fallbackReason", profile.Length > 0 && profile.Length < 8 ? "short-profile-gradient" : filter.FallbackReason));
                    baseDiagnosticFields.Add(("filterBackend", filter.Backend));
                    baseDiagnosticFields.Add(("effectiveSigma", filter.EffectiveSigma));
                    baseDiagnosticFields.Add(("shortProfileSegments", filter.ShortSegments));
                    baseDiagnosticFields.Add(("longProfileSegments", filter.LongSegments));
                }
                else if (nodeType == "measure.caliper")
                {
                    baseDiagnosticFields.Add(("filterBackend", filter.Backend));
                    baseDiagnosticFields.Add(("effectiveSigma", filter.EffectiveSigma));
                    baseDiagnosticFields.Add(("fallbackReason", filter.FallbackReason));
                    baseDiagnosticFields.Add(("shortProfileSegments", filter.ShortSegments));
                    baseDiagnosticFields.Add(("longProfileSegments", filter.LongSegments));
                }
                // 单个可反序列化 JSON：此前 edgeSubpixel 把两段 JSON 用空格拼接，调用方无法一次解析。
                var diag = CoordinateValidation.Diagnostics(nodeType, [.. baseDiagnosticFields]);
                outputs["diagnostics"] = VisionValue.String(diag);
                var summary = new Dictionary<string, object?>
                {
                    ["found"] = found,
                    ["reason"] = reason,
                    ["value"] = measuredValueInUnit.HasValue ? Math.Round(measuredValueInUnit.Value, 4) : null,
                    ["position"] = found ? Math.Round(edge.Position, 4) : null,
                    ["x"] = found ? Math.Round(edgePoint!.Value.X, 4) : null,
                    ["y"] = found ? Math.Round(edgePoint!.Value.Y, 4) : null,
                    ["strength"] = found ? Math.Round(edge.Strength, 3) : null,
                    ["edgeStrength"] = assessment is not null ? Math.Round(assessment.QualityScore, 4) : null,
                    ["fitError"] = found && double.IsFinite(edge.FitError) && edge.FitError >= 0 ? Math.Round(edge.FitError, 4) : null,
                    ["sampleCount"] = edge.SampleCount,
                    ["candidateCount"] = candidateCountOut,
                    ["selectedCandidate"] = selectedCandidateOut,
                    ["polarity"] = polarity,
                    ["direction"] = direction,
                    ["refine"] = refine,
                    ["edgeModelUsed"] = edge.Model,
                    ["sigma"] = sigma,
                    ["filterBackend"] = filter.Backend,
                    ["effectiveSigma"] = filter.EffectiveSigma,
                    ["fallbackReason"] = filter.FallbackReason,
                    [contrastParameter] = minContrast,
                    ["sampleWidth"] = sampleWidth,
                    ["sourceBitDepth"] = sourceBitDepth,
                    ["normalizationMode"] = normalizationMode,
                    ["contrastUnit"] = "normalized-8bit-gray-levels",
                    ["lineClampedToImage"] = clamped,
                    ["autoGray"] = autoGray,
                    ["roi"] = roi?.Type.ToString() ?? "FullImage",
                    ["detectedPolarity"] = detectedPolarity,
                    ["polarityConfidence"] = Math.Round(polarityConfidence, 4),
                    ["glareDetected"] = glare?.HasGlare ?? false,
                    ["glareSaturatedRatio"] = Math.Round(glare?.SaturatedRatio ?? 0.0, 4),
                    ["exposureAnomalyDetected"] = exposure?.HasExposureAnomaly ?? false,
                    ["underexposedRatio"] = Math.Round(exposure?.UnderexposedRatio ?? 0.0, 4),
                    ["overexposedRatio"] = Math.Round(exposure?.OverexposedRatio ?? 0.0, 4),
                    ["localDynamicRange"] = Math.Round(exposure?.DynamicRange ?? 0.0, 2),
                    ["exposureAnomalyReason"] = exposure?.AnomalyReason ?? "ok",
                    ["blurCompensated"] = blurComp?.Compensated ?? false,
                    ["blurSigma"] = assessment is not null ? Math.Round(assessment.BlurSigma, 4) : null,
                    ["qualityScore"] = Math.Round(assessment?.QualityScore ?? 0.0, 4),
                    ["confidence"] = Math.Round(assessment?.Confidence ?? 0.0, 4),
                    ["uncertainty"] = uncertaintyInUnit.HasValue ? Math.Round(uncertaintyInUnit.Value, 6) : null,
                    ["confidenceLevel"] = assessment is not null ? confidenceLevel : null,
                    ["confidenceIntervalLower"] = outputs.TryGetValue("confidenceIntervalLower", out var ciLow) ? ciLow.Value : null,
                    ["confidenceIntervalUpper"] = outputs.TryGetValue("confidenceIntervalUpper", out var ciHigh) ? ciHigh.Value : null,
                    ["qualityPassed"] = assessment?.IsStable ?? false,
                    ["requiresManualReview"] = assessment?.RequiresManualReview ?? true,
                    ["failureCategory"] = outputs["failureCategory"].Value,
                    ["failureReason"] = outputs["failureReason"].Value,
                    ["diagnostics"] = diag
                };
                cal.WriteTo(outputs, summary);
                return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
            }
            finally { owned?.Dispose(); }
        }
        finally { mask?.Dispose(); }
    }

    private static double OptionalParameter(NodeDefinition node, string name)
    {
        var value = node.GetDouble(name, double.NaN);
        if (double.IsInfinity(value))
            throw new InvalidOperationException($"Parameter '{name}' must be finite when provided.");
        // Catalog numeric parameters default to 0, which is the "unset" sentinel for optional hints.
        return value == 0 ? double.NaN : value;
    }

    private static IReadOnlyList<double>? ParseHistoricalPositions(NodeDefinition node)
    {
        var raw = node.GetString("historicalEdgePositionsJson", string.Empty);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var values = new List<double>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var value) || !double.IsFinite(value)) continue;
                values.Add(value);
            }
            return values.Count > 0 ? values : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 与 JLVisionEdgeMeasurement 的 8 样本闸门保持一致：短剖面走 local-gradient（忽略 sigma），
    /// 长剖面走高斯；混合剖面两者都有。输出证据而不是让参数“看似生效”。
    /// </summary>
    private static (string Backend, double EffectiveSigma, string FallbackReason, int ShortSegments, int LongSegments) ProfileFilter(
        double[] profile, double sigma)
    {
        var shortSegments = 0;
        var longSegments = 0;
        for (var index = 0; index < profile.Length;)
        {
            while (index < profile.Length && !double.IsFinite(profile[index])) index++;
            var start = index;
            while (index < profile.Length && double.IsFinite(profile[index])) index++;
            var length = index - start;
            if (length >= 8) longSegments++;
            else if (length >= 3) shortSegments++;
        }
        var backend = longSegments > 0 && shortSegments > 0 ? "mixed"
            : longSegments > 0 ? "gaussian"
            : shortSegments > 0 ? "local-gradient"
            : "none";
        var fallbackReason = shortSegments > 0
            ? longSegments > 0 ? "mixed-short-profile" : "short-profile-gradient"
            : "none";
        return (backend, longSegments > 0 ? sigma : 0, fallbackReason, shortSegments, longSegments);
    }
}

public sealed class RotatedRectangleNode : IVisionNodeExecutor
{
    public string Type => "measure.rotatedRect";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var sourceImage = context.RequireImage("image");
        var minArea = node.GetDouble("minArea", 500);
        if (!double.IsFinite(minArea) || minArea <= 0) throw new InvalidOperationException("measure.rotatedRect minArea must be finite and > 0.");
        var unit = (node.GetString("unit", "px") ?? "px").Trim();
        if (unit.Length is < 1 or > 16) throw new InvalidOperationException("measure.rotatedRect unit must be 1..16 characters.");
        var deviationTolerancePx = node.GetDouble("deviationTolerancePx", 1.0);
        if (!double.IsFinite(deviationTolerancePx) || deviationTolerancePx is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.rotatedRect deviationTolerancePx must be finite within 0..1000000.");
        double? previousAngle = null;
        if (context.TryGetValue("previousAngle", out _))
        {
            previousAngle = context.RequireNumber("previousAngle");
            if (!double.IsFinite(previousAngle.Value))
                throw new InvalidOperationException("measure.rotatedRect previousAngle must be finite.");
        }
        // 像素量不能直接当物理尺寸放行；本节点没有标定来源，手填物理单位也不能证明尺度。
        var dimensionalUseAllowed = false;
        var dimensionalUseBlockedReason = string.Equals(unit, "px", StringComparison.OrdinalIgnoreCase)
            ? "pixel-unit"
            : "no-calibration-evidence";
        var roi = node.GetRoi();

        using var gray = VisionGeometryHelpers.ToGray(sourceImage.Mat);
        using var analysis = VisionGeometryHelpers.ApplyRoi(gray, roi);
        JLVisionOperators.FindContours(analysis, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var areas = contours.Select(contour => JLVisionOperators.ContourArea(contour)).ToArray();
        var candidates = contours.Select((contour, index) => (Contour: contour, Area: areas[index], Index: index))
            .Where(x => x.Area >= minArea)
            .OrderByDescending(x => x.Area)
            .ToArray();
        var selectedIndex = candidates.Length > 0 ? candidates[0].Index : -1;
        var filteredCount = contours.Length - candidates.Length;

        if (candidates.Length == 0)
        {
            if (contours.Length == 0)
                throw new InvalidOperationException("measure.rotatedRect.noContours: no external contour was found in the analysis region.");
            var largest = areas.Length > 0 ? areas.Max() : 0;
            throw new InvalidOperationException(
                $"measure.rotatedRect.allContoursBelowMinArea: {contours.Length} contour(s) found, all below minArea={minArea:0.##} (largest={largest:0.##}, filtered={filteredCount}). Lower minArea or check the threshold.");
        }

        var best = candidates[0];

        // ROI 触边检测：轮廓贴到 ROI 边界时，最小矩形仍可能“正常返回”，但工件已被裁掉一部分。
        var roiBounds = RoiAxisAlignedBounds(roi);
        var touchesRoiBoundary = false;
        var roiBoundaryDistance = double.PositiveInfinity;
        foreach (var point in best.Contour)
        {
            var distance = RoiBoundaryDistance(roi, new VisionPoint2D(point.X, point.Y), roiBounds);
            if (distance is not { } value) continue;
            roiBoundaryDistance = Math.Min(roiBoundaryDistance, value);
            if (value <= 1.0) touchesRoiBoundary = true;
        }
        var roiBoundaryBasis = roi?.Type switch
        {
            null => "none",
            VisionRoiType.Rectangle => "axis-aligned-roi-bounds",
            VisionRoiType.Circle => "true-circle-boundary",
            VisionRoiType.Polygon => "true-polygon-boundary",
            VisionRoiType.Brush => "true-brush-stroke-boundary",
            _ => "axis-aligned-roi-bounds"
        };

        var rr = JLVisionOperators.MinAreaRect(best.Contour);
        // 统一长边/短边与角度范围：width/length 永远是长边、height/breadth 永远是短边，angle 是长边方向
        // 归一到 [0,180)。这样旋转跨过 90° 时不会出现宽高互换 + 角度跳 90° 的假跳变。
        var rawWidth = rr.Size.Width; var rawHeight = rr.Size.Height;
        var length = Math.Max(rawWidth, rawHeight);
        var breadth = Math.Min(rawWidth, rawHeight);
        var longAngle = NormalizeAngle180(rawWidth >= rawHeight ? rr.Angle : rr.Angle + 90);
        var rectangle = new VisionRectangle2D(rr.Center.X, rr.Center.Y, length, breadth, longAngle);
        var continuousAngle = longAngle;
        double? angleDelta = null;
        if (previousAngle is { } angleReference)
        {
            continuousAngle = longAngle + 180d * Math.Round((angleReference - longAngle) / 180d, MidpointRounding.AwayFromZero);
            angleDelta = continuousAngle - angleReference;
        }
        var angleRadians = longAngle * Math.PI / 180;
        var cosA = Math.Cos(angleRadians); var sinA = Math.Sin(angleRadians);
        var halfLength = length / 2; var halfBreadth = breadth / 2;
        VisionPoint2D MapCorner(double lx, double ly) =>
            new(rr.Center.X + cosA * lx - sinA * ly, rr.Center.Y + sinA * lx + cosA * ly);
        var corners = new[]
        {
            MapCorner(-halfLength, -halfBreadth), MapCorner(halfLength, -halfBreadth),
            MapCorner(halfLength, halfBreadth), MapCorner(-halfLength, halfBreadth)
        };
        var cornersJson = JsonSerializer.Serialize(corners.Select((point, index) => new
        {
            index,
            x = Math.Round(point.X, 6),
            y = Math.Round(point.Y, 6)
        }).ToArray());
        var outerBox = new VisionRectangle2D(
            (corners.Min(point => point.X) + corners.Max(point => point.X)) / 2,
            (corners.Min(point => point.Y) + corners.Max(point => point.Y)) / 2,
            corners.Max(point => point.X) - corners.Min(point => point.X),
            corners.Max(point => point.Y) - corners.Min(point => point.Y), 0);
        // 内接框：旋转长宽 L×B 完全包含的中心轴对齐最大矩形（θ 折叠到 [0,90]）。
        // 约束 c·a + s·b <= L/2 与 s·a + c·b <= B/2（2a×2b 为轴对齐内接框），
        // 中间角度区最优只压短边约束，靠近 0°/90° 时两条约束同时生效。
        var foldedAngle = longAngle > 90 ? 180 - longAngle : longAngle;
        var foldedRadians = foldedAngle * Math.PI / 180;
        var cosT = Math.Cos(foldedRadians); var sinT = Math.Sin(foldedRadians);
        double innerWidth, innerHeight;
        if (breadth <= length * Math.Sin(2 * foldedRadians) + 1e-12 && sinT > 1e-12 && cosT > 1e-12)
        {
            innerWidth = breadth / (2 * sinT);
            innerHeight = breadth / (2 * cosT);
        }
        else
        {
            var cos2Diff = cosT * cosT - sinT * sinT;
            if (Math.Abs(cos2Diff) < 1e-12)
            {
                innerWidth = breadth / (2 * Math.Sqrt(0.5));
                innerHeight = innerWidth;
            }
            else
            {
                innerWidth = (length * cosT - breadth * sinT) / cos2Diff;
                innerHeight = (breadth * cosT - length * sinT) / cos2Diff;
            }
        }
        var innerBox = new VisionRectangle2D(rr.Center.X, rr.Center.Y,
            Math.Max(0, innerWidth), Math.Max(0, innerHeight), 0);

        var contourPoints = best.Contour;
        var deviationSumSquares = 0d;
        var deviationMax = 0d;
        var deviationInliers = 0;
        var edgeOrder = new[] { "top", "right", "bottom", "left" };
        var edgePoints = edgeOrder.ToDictionary(edge => edge, _ => new List<(double X, double Y)>());
        var edgeAlong = edgeOrder.ToDictionary(edge => edge, _ => new List<double>());
        var edgeAssigned = edgeOrder.ToDictionary(edge => edge, _ => 0);
        for (var index = 0; index < contourPoints.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var point = contourPoints[index];
            var localDx = point.X - rr.Center.X; var localDy = point.Y - rr.Center.Y;
            var localX = cosA * localDx + sinA * localDy;
            var localY = -sinA * localDx + cosA * localDy;
            var toLeft = Math.Abs(localX + halfLength);
            var toRight = Math.Abs(localX - halfLength);
            var toTop = Math.Abs(localY + halfBreadth);
            var toBottom = Math.Abs(localY - halfBreadth);
            var deviation = Math.Min(Math.Min(toLeft, toRight), Math.Min(toTop, toBottom));
            var edge = deviation == toLeft ? "left" : deviation == toRight ? "right" : deviation == toTop ? "top" : "bottom";
            var along = edge is "left" or "right" ? localY : localX;
            edgeAlong[edge].Add(along);
            edgePoints[edge].Add((localX, localY));
            edgeAssigned[edge]++;
            deviationSumSquares += deviation * deviation;
            if (deviation > deviationMax) deviationMax = deviation;
            if (deviation <= deviationTolerancePx + 1e-9) deviationInliers++;
        }
        var contourPointCount = contourPoints.Length;
        var deviationRms = contourPointCount > 0 ? Math.Sqrt(deviationSumSquares / contourPointCount) : 0;
        var deviationInlierRatio = contourPointCount > 0 ? deviationInliers / (double)contourPointCount : 0;
        var rectangleArea = length * breadth;
        var rectangularity = rectangleArea > 1e-12 ? Math.Clamp(best.Area / rectangleArea, 0, 1) : 0;
        var edgeCoverage = new Dictionary<string, double>();
        foreach (var edge in edgeOrder)
        {
            var extent = edge is "left" or "right" ? breadth : length;
            var along = edgeAlong[edge];
            if (edgeAssigned[edge] == 0 || extent <= 1e-12) { edgeCoverage[edge] = 0; continue; }
            along.Sort();
            var low = along[Math.Min(along.Count - 1, (int)Math.Floor((along.Count - 1) * 0.05))];
            var high = along[Math.Min(along.Count - 1, (int)Math.Ceiling((along.Count - 1) * 0.95))];
            edgeCoverage[edge] = Math.Clamp((high - low) / extent, 0, 1);
        }
        var minCoverage = edgeCoverage.Values.Min();
        var edgeDirections = new List<Dictionary<string, object?>>();
        var edgeDirectionDeviationMax = 0d;
        var validEdgeCount = 0;
        foreach (var edge in edgeOrder)
        {
            var fitted = FitEdgeDirectionDeg(edgePoints[edge]);
            var expected = edge is "top" or "bottom" ? 0d : 90d;
            var deviation = fitted is { } fittedAngle ? AxisDeviationDeg(fittedAngle, expected) : 0d;
            if (fitted.HasValue)
            {
                validEdgeCount++;
                edgeDirectionDeviationMax = Math.Max(edgeDirectionDeviationMax, deviation);
            }
            edgeDirections.Add(new Dictionary<string, object?>
            {
                ["edge"] = edge,
                ["pointCount"] = edgePoints[edge].Count,
                ["valid"] = fitted.HasValue,
                ["angleDeg"] = fitted is { } angleValue ? Math.Round(angleValue, 6) : null,
                ["deviationDeg"] = fitted.HasValue ? Math.Round(deviation, 6) : null
            });
        }
        var edgeGeometryValid = validEdgeCount == 4;
        var directionStability = Math.Clamp(1d - edgeDirectionDeviationMax / 10d, 0, 1)
            * (validEdgeCount / 4d) * Math.Min(1d, minCoverage / 0.5);
        var isRectangleLike = rectangularity >= 0.9 && deviationInlierRatio >= 0.9 && edgeGeometryValid;
        var edgeCoverageJson = JsonSerializer.Serialize(edgeCoverage);
        var edgeDirectionsJson = JsonSerializer.Serialize(edgeDirections);
        var overlayPoints = corners.Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray();
        var overlays = new[]
        {
            new VisionOverlay("rotated-rect", VisionOverlayType.Polygon, Points: overlayPoints, Stroke: "#fa8c16", StrokeWidth: 2.5),
            new VisionOverlay("rotated-rect-center", VisionOverlayType.Point, X: rectangle.X, Y: rectangle.Y, Stroke: "#ff4d4f", StrokeWidth: 2),
            new VisionOverlay("rotated-rect-outer-box", VisionOverlayType.Rectangle, X: outerBox.X, Y: outerBox.Y, Width: outerBox.Width, Height: outerBox.Height, AngleDeg: 0, Stroke: "#8c8c8c", StrokeWidth: 1),
            new VisionOverlay("rotated-rect-inner-box", VisionOverlayType.Rectangle, X: innerBox.X, Y: innerBox.Y, Width: innerBox.Width, Height: innerBox.Height, AngleDeg: 0, Stroke: "#13c2c2", StrokeWidth: 1),
            new VisionOverlay("rotated-rect-label", VisionOverlayType.Text, Label: $"{rectangle.Width:0.0}×{rectangle.Height:0.0} @{rectangle.AngleDeg:0.0}°", X: rectangle.X + 8, Y: rectangle.Y - 8, Stroke: "#ffc069", StrokeWidth: 1)
        };

        var angleConvention = "image-y-down; angleDeg measured from +X toward +Y (clockwise on screen) along the long side, normalized to [0,180)";
        var rotatedRectOutputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(sourceImage),
                ["rectangle"] = VisionValue.Rectangle(rectangle),
                ["center"] = VisionValue.Point(new VisionPoint2D(rectangle.X, rectangle.Y)),
                ["pose"] = VisionValue.Pose(new VisionPose2D(rectangle.X, rectangle.Y, rectangle.AngleDeg)),
                ["angle"] = VisionValue.Double(rectangle.AngleDeg),
                ["angleMod180"] = VisionValue.Double(longAngle),
                ["angleConvention"] = VisionValue.String(angleConvention),
                ["continuousAngleDeg"] = VisionValue.Double(continuousAngle),
                ["angleReferenceUsed"] = VisionValue.Boolean(previousAngle.HasValue),
                ["width"] = VisionValue.Double(rectangle.Width),
                ["height"] = VisionValue.Double(rectangle.Height),
                ["length"] = VisionValue.Double(length),
                ["breadth"] = VisionValue.Double(breadth),
                ["area"] = VisionValue.Double(best.Area),
                ["aspectRatio"] = VisionValue.Double(breadth > 1e-12 ? length / breadth : 0),
                ["corners"] = VisionValue.PointList(corners),
                ["cornersJson"] = VisionValue.String(cornersJson),
                ["cornerOrder"] = VisionValue.String("clockwise-in-image-coords from local (-length/2,-breadth/2): 0 top-left, 1 top-right, 2 bottom-right, 3 bottom-left"),
                ["outerBox"] = VisionValue.Rectangle(outerBox),
                ["innerBox"] = VisionValue.Rectangle(innerBox),
                ["rectangularity"] = VisionValue.Double(rectangularity),
                ["deviationRms"] = VisionValue.Double(deviationRms),
                ["deviationMax"] = VisionValue.Double(deviationMax),
                ["deviationTolerancePx"] = VisionValue.Double(deviationTolerancePx),
                ["inlierRatio"] = VisionValue.Double(deviationInlierRatio),
                ["isRectangleLike"] = VisionValue.Boolean(isRectangleLike),
                ["edgeCoverageJson"] = VisionValue.String(edgeCoverageJson),
                ["minEdgeCoverage"] = VisionValue.Double(minCoverage),
                ["edgeDirectionsJson"] = VisionValue.String(edgeDirectionsJson),
                ["edgeGeometryValid"] = VisionValue.Boolean(edgeGeometryValid),
                ["edgeDirectionDeviationDeg"] = VisionValue.Double(edgeDirectionDeviationMax),
                ["directionStability"] = VisionValue.Double(directionStability),
                ["candidateCount"] = VisionValue.Integer(contours.Length),
                ["filteredCount"] = VisionValue.Integer(filteredCount),
                ["selectedIndex"] = VisionValue.Integer(selectedIndex),
                ["selectionRule"] = VisionValue.String("largestArea"),
                ["unit"] = VisionValue.String(unit),
                ["dimensionalUseAllowed"] = VisionValue.Boolean(dimensionalUseAllowed),
                ["dimensionalUseBlockedReason"] = VisionValue.String(dimensionalUseBlockedReason),
                ["roiApplied"] = VisionValue.Boolean(roiBounds is not null),
                ["touchesRoiBoundary"] = VisionValue.Boolean(touchesRoiBoundary),
                ["roiBoundaryBasis"] = VisionValue.String(roiBoundaryBasis),
                ["roiTouchReason"] = VisionValue.String(!touchesRoiBoundary ? "none" : "contour-touches-roi-boundary"),
                ["diagnostics"] = VisionValue.String(CoordinateValidation.Diagnostics(Type,
                    ("width", rectangle.Width), ("height", rectangle.Height), ("length", length), ("breadth", breadth),
                    ("angleDeg", rectangle.AngleDeg), ("angleMod180", longAngle), ("continuousAngleDeg", continuousAngle),
                    ("angleReferenceUsed", previousAngle.HasValue), ("angleDeltaDeg", angleDelta),
                    ("angleConvention", angleConvention), ("contourArea", best.Area), ("minArea", minArea),
                    ("candidateContours", contours.Length), ("filteredContours", filteredCount), ("selectedIndex", selectedIndex),
                    ("rectangularity", rectangularity), ("deviationRms", deviationRms), ("deviationMax", deviationMax),
                    ("deviationTolerancePx", deviationTolerancePx), ("inlierRatio", deviationInlierRatio),
                    ("isRectangleLike", isRectangleLike), ("minEdgeCoverage", minCoverage),
                    ("edgeGeometryValid", edgeGeometryValid), ("edgeDirectionDeviationDeg", edgeDirectionDeviationMax),
                    ("directionStability", directionStability),
                    ("unit", unit), ("dimensionalUseAllowed", dimensionalUseAllowed),
                    ("dimensionalUseBlockedReason", dimensionalUseBlockedReason),
                    ("roiApplied", roiBounds is not null), ("touchesRoiBoundary", touchesRoiBoundary),
                    ("roiBoundaryDistancePx", double.IsFinite(roiBoundaryDistance) ? roiBoundaryDistance : null)))
            };
        if (angleDelta is { } angleDeltaValue)
            rotatedRectOutputs["angleDeltaDeg"] = VisionValue.Double(angleDeltaValue);
        if (double.IsFinite(roiBoundaryDistance))
            rotatedRectOutputs["roiBoundaryDistancePx"] = VisionValue.Double(roiBoundaryDistance);
        return ValueTask.FromResult(new NodeExecutorResult(
            rotatedRectOutputs,
            new Dictionary<string, object?>
            {
                ["center"] = $"({rectangle.X:0.0},{rectangle.Y:0.0})",
                ["width"] = Math.Round(rectangle.Width, 2),
                ["height"] = Math.Round(rectangle.Height, 2),
                ["length"] = Math.Round(length, 2),
                ["breadth"] = Math.Round(breadth, 2),
                ["angleDeg"] = Math.Round(rectangle.AngleDeg, 2),
                ["angleMod180"] = Math.Round(longAngle, 2),
                ["continuousAngleDeg"] = Math.Round(continuousAngle, 2),
                ["rectangularity"] = Math.Round(rectangularity, 4),
                ["deviationRms"] = Math.Round(deviationRms, 4),
                ["deviationMax"] = Math.Round(deviationMax, 4),
                ["inlierRatio"] = Math.Round(deviationInlierRatio, 4),
                ["isRectangleLike"] = isRectangleLike,
                ["minEdgeCoverage"] = Math.Round(minCoverage, 4),
                ["directionStability"] = Math.Round(directionStability, 4),
                ["edgeDirectionDeviationDeg"] = Math.Round(edgeDirectionDeviationMax, 4),
                ["contourArea"] = Math.Round(best.Area, 2),
                ["candidateCount"] = contours.Length, ["filteredCount"] = filteredCount,
                ["selectedIndex"] = selectedIndex, ["selectionRule"] = "largestArea",
                ["unit"] = unit, ["dimensionalUseAllowed"] = dimensionalUseAllowed,
                ["dimensionalUseBlockedReason"] = dimensionalUseBlockedReason,
                ["roiApplied"] = roiBounds is not null, ["touchesRoiBoundary"] = touchesRoiBoundary,
                ["roiBoundaryDistancePx"] = double.IsFinite(roiBoundaryDistance) ? roiBoundaryDistance : null
            },
            overlays));
    }

    private static double NormalizeAngle180(double angle)
    {
        var value = angle % 180;
        if (value < 0) value += 180;
        return value;
    }

    private static double? FitEdgeDirectionDeg(List<(double X, double Y)> points)
    {
        if (points.Count < 2) return null;
        var meanX = 0d; var meanY = 0d;
        foreach (var point in points) { meanX += point.X; meanY += point.Y; }
        meanX /= points.Count; meanY /= points.Count;
        double sxx = 0, syy = 0, sxy = 0;
        foreach (var point in points)
        {
            var dx = point.X - meanX; var dy = point.Y - meanY;
            sxx += dx * dx; syy += dy * dy; sxy += dx * dy;
        }
        if (sxx + syy < 1e-12) return null;
        var angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy) * 180 / Math.PI;
        return NormalizeAngle180(angle);
    }

    private static double AxisDeviationDeg(double angleDeg, double expectedDeg)
    {
        var difference = angleDeg - expectedDeg;
        difference %= 180;
        if (difference > 90) difference -= 180;
        if (difference <= -90) difference += 180;
        return Math.Abs(difference);
    }

    /// <summary>轮廓点到 ROI 真实边界的距离；圆形/多边形/笔刷不再用轴对齐包络误判触边。</summary>
    private static double? RoiBoundaryDistance(VisionRoi? roi, VisionPoint2D point,
        (double Left, double Top, double Right, double Bottom)? bounds)
    {
        if (roi is null) return null;
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle when bounds is { } rectangle:
                return Math.Min(Math.Min(point.X - rectangle.Left, rectangle.Right - point.X),
                    Math.Min(point.Y - rectangle.Top, rectangle.Bottom - point.Y));
            case VisionRoiType.Circle:
            {
                var centerX = roi.X ?? 0; var centerY = roi.Y ?? 0; var radius = roi.Radius ?? 0;
                return Math.Abs(MeasurementMath.Hypot(point.X - centerX, point.Y - centerY) - radius);
            }
            case VisionRoiType.Polygon when roi.Points is { Count: > 0 } points:
                return DistanceToPolyline(point, points.Select(p => new VisionPoint2D(p.X, p.Y)).ToArray(), closed: true);
            case VisionRoiType.Brush when roi.Strokes is { Count: > 0 } strokes:
            {
                var best = double.PositiveInfinity;
                foreach (var stroke in strokes)
                {
                    if (stroke.Points.Count == 0) continue;
                    var half = Math.Max(0, stroke.Width) / 2;
                    best = Math.Min(best, Math.Max(0,
                        DistanceToPolyline(point, stroke.Points.Select(p => new VisionPoint2D(p.X, p.Y)).ToArray(), closed: false) - half));
                }
                return double.IsFinite(best) ? best : null;
            }
            default:
                return bounds is { } fallback
                    ? Math.Min(Math.Min(point.X - fallback.Left, fallback.Right - point.X),
                        Math.Min(point.Y - fallback.Top, fallback.Bottom - point.Y))
                    : null;
        }
    }

    private static double DistanceToPolyline(VisionPoint2D point, IReadOnlyList<VisionPoint2D> points, bool closed)
    {
        var best = double.PositiveInfinity;
        var segments = closed ? points.Count : points.Count - 1;
        for (var index = 0; index < segments; index++)
        {
            var a = points[index]; var b = points[(index + 1) % points.Count];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var lengthSquared = dx * dx + dy * dy;
            var t = lengthSquared > 1e-18
                ? Math.Clamp(((point.X - a.X) * dx + (point.Y - a.Y) * dy) / lengthSquared, 0, 1)
                : 0;
            best = Math.Min(best, MeasurementMath.Hypot(point.X - (a.X + t * dx), point.Y - (a.Y + t * dy)));
        }
        return best;
    }

    /// <summary>ROI 的轴对齐包络：矩形/圆/多边形/笔刷都用同一包络判断“轮廓是否贴边”。</summary>
    private static (double Left, double Top, double Right, double Bottom)? RoiAxisAlignedBounds(VisionRoi? roi)
    {
        if (roi is null) return null;
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
            {
                var left = roi.X ?? 0;
                var top = roi.Y ?? 0;
                return (left, top, left + (roi.Width ?? 0), top + (roi.Height ?? 0));
            }
            case VisionRoiType.Circle:
            {
                var centerX = roi.X ?? 0;
                var centerY = roi.Y ?? 0;
                var radius = roi.Radius ?? 0;
                return (centerX - radius, centerY - radius, centerX + radius, centerY + radius);
            }
            case VisionRoiType.Polygon when roi.Points is { Count: > 0 } points:
                return (points.Min(point => point.X), points.Min(point => point.Y),
                    points.Max(point => point.X), points.Max(point => point.Y));
            case VisionRoiType.Brush when roi.Strokes is { Count: > 0 } strokes:
            {
                var half = strokes.Max(stroke => Math.Max(0, stroke.Width) / 2);
                var all = strokes.SelectMany(stroke => stroke.Points).ToArray();
                if (all.Length == 0) return null;
                return (all.Min(point => point.X) - half, all.Min(point => point.Y) - half,
                    all.Max(point => point.X) + half, all.Max(point => point.Y) + half);
            }
            default:
                return null;
        }
    }
}
