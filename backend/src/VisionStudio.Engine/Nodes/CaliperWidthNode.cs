using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class CaliperWidthNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.caliperWidth";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        MeasurementDefinitionValidation.SearchLine(node, catalog, connectedInputs);
        MeasurementDefinitionValidation.WidthLimits(node, catalog);
    }


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var source = context.RequireImage("image");
        if (source.Mat.Empty()) throw new InvalidOperationException("Caliper width measurement requires a non-empty image.");
        var search = SubpixelEdgeCore.ResolveSearchLine(context, node);
        var sampleWidth = SubpixelEdgeCore.NormalizeSampleWidth(SubpixelEdgeCore.ClampedIntParameter(node, "sampleWidth", 5, 1, 99));
        var threshold = SubpixelEdgeCore.RequireFiniteParameter(node, "edgeThreshold", 12);
        var minimum = SubpixelEdgeCore.RequireFiniteParameter(node, "minWidth", 0);
        var maximum = SubpixelEdgeCore.RequireFiniteParameter(node, "maxWidth", 0);
        var nominal = SubpixelEdgeCore.RequireFiniteParameter(node, "nominalWidth", 20);
        // 产品公差与候选筛选分离：minWidth/maxWidth 只筛候选边缘对，尺寸判定必须走独立公差，
        // 否则超差会表现成 found=false，NG 与“未测到”在下游无法区分。
        var lowerTolerance = SubpixelEdgeCore.RequireFiniteParameter(node, "lowerTolerance", 0);
        var upperTolerance = SubpixelEdgeCore.RequireFiniteParameter(node, "upperTolerance", 0);
        if (lowerTolerance < 0 || upperTolerance < 0)
            throw new InvalidOperationException("Width tolerances must be non-negative; 0/0 disables the tolerance gate.");
        var toleranceEnabled = lowerTolerance > 0 || upperTolerance > 0;
        var polarity = SubpixelEdgeCore.ChoiceParameter(node, "polarity", "bright", "bright", "dark", "any", "auto");
        var direction = SubpixelEdgeCore.ChoiceParameter(node, "direction", "strongest", "strongest", "firstfromstart", "firstfromend", "closestwidth");
        var suppressGlare = node.GetBool("suppressGlare", true);
        var blurCompensation = node.GetBool("blurCompensation", true);
        var confidenceLevel = SubpixelEdgeCore.RequireFiniteParameter(node, "confidenceLevel", 0.95);
        if (confidenceLevel is <= 0 or >= 1)
            throw new InvalidOperationException("measure.caliperWidth confidenceLevel must be within (0, 1).");
        var edgeFitMode = SubpixelEdgeCore.ChoiceParameter(node, "edgeFitMode", "legacy", "legacy", "independent", "jointesf", "auto");
        var edgeModel = node.GetString("edgeModel", "legacy").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(edgeModel)) edgeModel = "legacy";
        if (edgeModel == "jointesf") { edgeModel = "legacy"; edgeFitMode = "jointesf"; }
        if (edgeModel is not ("legacy" or "none" or "parabolic" or "centroid" or "gaussian" or "esf" or "erf" or "sigmoid" or "adaptive" or "auto"))
            throw new InvalidOperationException("Parameter 'edgeModel' must be one of [legacy, none, parabolic, centroid, gaussian, esf, sigmoid, adaptive, auto, jointesf].");
        var maxJointFitIterations = SubpixelEdgeCore.ClampedIntParameter(node, "maxJointFitIterations", 40, 1, 500);
        var minEdgeSegmentSamples = SubpixelEdgeCore.ClampedIntParameter(node, "minEdgeSegmentSamples", 0, 0, 100000);
        var inputBitDepth = node.GetInt("inputBitDepth", 0);
        if (inputBitDepth != 0 && inputBitDepth is < 8 or > 16)
            throw new InvalidOperationException("measure.caliperWidth inputBitDepth must be 0 (auto) or within 8..16.");
        var effectiveBitDepth = inputBitDepth > 0 ? inputBitDepth : source.Mat.Depth() == MatType.CV_16U ? 16 : 8;
        if (threshold is < 0 or > 255) throw new InvalidOperationException("Edge threshold must be within 0..255.");
        if (minimum < 0 || maximum < 0 || maximum > 0 && maximum < minimum)
            throw new InvalidOperationException("Width limits must satisfy 0 <= minWidth <= maxWidth; maxWidth=0 disables the upper limit.");
        if (nominal < 0 || direction == "closestwidth" && nominal <= 0)
            throw new InvalidOperationException("Nominal width must be positive when selecting the closest width.");
        if (MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y) < 2)
            throw new InvalidOperationException("The search line is too short (minimum 2 px).");

        var roi = ContourNodesHelper.ResolveRoi(context, node);
        var cal = CaliperCalibrationContext.Resolve(context, node, Type);
        using var mask = roi?.BuildMaskForMeasurement(source.Mat.Size(), cancellationToken);
        var gray = PreprocessImageHelpers.ToGrayFloat32(source.Mat, out var autoGray, out var owned, inputBitDepth > 0 ? inputBitDepth : null);
        try
        {
            var (start, end, clamped, intersects) = SubpixelEdgeCore.ClampLine(search.Start, search.End, gray.Cols, gray.Rows);
            var line = intersects ? new VisionLine2D(start, end) : search;
            double[]? profile = null;
            double[]? rawProfile = null;
            SubpixelEdgeRefinement.GlareAnalysisResult? glare = null;
            SubpixelEdgeRefinement.LocalExposureResult? exposure = null;
            SubpixelEdgeRefinement.AutoPolarityResult? autoPolarity = null;
            var effectivePolarity = polarity;
            var spacing = 1d;
            var measurement = !intersects
                ? new JLVisionPairMeasurement.Result([], 0, "search-line-outside-image")
                : MeasurementMath.Hypot(end.X - start.X, end.Y - start.Y) < 2
                    ? new JLVisionPairMeasurement.Result([], 0, "search-line-clipped-too-short")
                    : Measure();
            JLVisionPairMeasurement.Result Measure()
            {
                rawProfile = SubpixelEdgeCore.SampleProfile(gray, mask, start, end, sampleWidth, out _, out spacing, cancellationToken);
                glare = suppressGlare
                    ? SubpixelEdgeRefinement.SuppressGlare(rawProfile)
                    : new SubpixelEdgeRefinement.GlareAnalysisResult(rawProfile, false, false, 0, 0, new bool[rawProfile.Length]);
                exposure = SubpixelEdgeRefinement.AnalyzeLocalExposure(rawProfile);
                profile = glare.SuppressedProfile;
                autoPolarity = SubpixelEdgeRefinement.DetectPairPolarity(profile, threshold);
                effectivePolarity = polarity == "auto" ? autoPolarity.Polarity : polarity;
                return JLVisionPairMeasurement.Find(profile, spacing, effectivePolarity, threshold, cancellationToken);
            }

            // ROI 空洞会把剖面拆成多段：边缘对跨洞时“宽度”没有物理意义，必须拒绝。
            var valid = profile?.Select(value => double.IsFinite(value)).ToArray() ?? [];
            var segments = new List<(int Start, int End)>();
            var maskBreaks = new List<int>();
            for (var index = 0; index < valid.Length;)
            {
                if (!valid[index]) { maskBreaks.Add(index); index++; continue; }
                var segmentStart = index;
                while (index < valid.Length && valid[index]) index++;
                segments.Add((segmentStart, index - 1));
            }
            var longestContinuousSamples = segments.Count == 0 ? 0 : segments.Max(segment => segment.End - segment.Start + 1);
            var continuityRejected = 0;
            // 原生边对可能把同一对端点以不同顺序/重复返回；按端点集合去重，保留最强的一条。
            static string EndpointKey(JLVisionPairMeasurement.Pair pair)
                => string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{Math.Min(pair.First, pair.Second):0.###}|{Math.Max(pair.First, pair.Second):0.###}");
            var deduplicatedPairs = measurement.Pairs
                .GroupBy(EndpointKey, StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(pair => pair.Strength).ThenBy(pair => pair.First).First())
                .ToArray();
            var duplicatePairCount = measurement.Pairs.Count - deduplicatedPairs.Length;
            var qualified = deduplicatedPairs.Where(pair => pair.Width >= minimum - 1e-9
                && (maximum == 0 || pair.Width <= maximum + 1e-9)).ToArray();
            var qualifiedPairs = qualified.Where(pair =>
            {
                if (maskBreaks.Count > 0)
                {
                    var low = (int)Math.Floor(Math.Min(pair.First, pair.Second));
                    var high = (int)Math.Ceiling(Math.Max(pair.First, pair.Second));
                    if (maskBreaks.Any(index => index >= low && index <= high)) { continuityRejected++; return false; }
                }
                if (minEdgeSegmentSamples > 0)
                {
                    if (SegmentLengthAt(pair.First) is not { } firstLength || firstLength < minEdgeSegmentSamples ||
                        SegmentLengthAt(pair.Second) is not { } secondLength || secondLength < minEdgeSegmentSamples)
                    { continuityRejected++; return false; }
                }
                return true;
            }).ToArray();
            var found = qualifiedPairs.Length > 0;
            // 与选择器同序排列，次优对才是真正的“下一个候选”，而不是碰巧数组里的下一项。
            var orderedPairs = !found ? Array.Empty<JLVisionPairMeasurement.Pair>() : direction switch
            {
                "firstfromstart" => qualifiedPairs,
                "firstfromend" => qualifiedPairs.Reverse().ToArray(),
                "closestwidth" => qualifiedPairs.OrderBy(pair => Math.Abs(pair.Width - nominal)).ThenByDescending(pair => pair.Strength).ToArray(),
                _ => qualifiedPairs.OrderByDescending(pair => pair.Strength).ThenBy(pair => pair.First).ToArray()
            };
            var selected = found ? orderedPairs[0] : default;
            var runnerUp = orderedPairs.Length > 1 ? orderedPairs[1] : (JLVisionPairMeasurement.Pair?)null;
            var selectedPairIndex = found ? Array.IndexOf(qualifiedPairs, selected) : -1;
            var runnerUpPairIndex = runnerUp is { } runnerUpPair ? Array.IndexOf(qualifiedPairs, runnerUpPair) : -1;
            var runnerUpDistinctEndpoints = !found || runnerUp is not { } distinctRunnerUp || EndpointKey(distinctRunnerUp) != EndpointKey(selected);
            var reason = found ? "ok"
                : qualified.Length > 0 ? "edge-pair-spans-mask-break"
                : measurement.Pairs.Count > 0 ? "no-pair-within-width-range"
                : measurement.Reason;

            int? SegmentLengthAt(double position)
            {
                var index = (int)Math.Round(position);
                foreach (var segment in segments)
                    if (index >= segment.Start && index <= segment.End) return segment.End - segment.Start + 1;
                return null;
            }
            var overlays = new List<VisionOverlay>();
            if (intersects) overlays.Add(VisionGeometryHelpers.OverlayLine("caliper-width-search", line, "#597ef7", 1.5));
            var candidateCountOut = qualified.Length > 0 ? qualified.Length : measurement.Pairs.Count;
            var selectedCandidateOut = found ? selectedPairIndex + 1 : 0;
            var outputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(found),
                ["searchLine"] = VisionValue.Line(line),
                ["sampleCount"] = VisionValue.Integer(measurement.SampleCount),
                ["pairCount"] = VisionValue.Integer(qualified.Length),
                ["candidateCount"] = VisionValue.Integer(candidateCountOut),
                ["selectedCandidate"] = VisionValue.Integer(selectedCandidateOut),
                ["continuousPairCount"] = VisionValue.Integer(qualifiedPairs.Length),
                ["continuousSegmentCount"] = VisionValue.Integer(segments.Count),
                ["longestContinuousSamples"] = VisionValue.Integer(longestContinuousSamples),
                ["maskBreakCount"] = VisionValue.Integer(maskBreaks.Count),
                ["maskBreakIndicesJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(maskBreaks)),
                ["continuityRejectedCount"] = VisionValue.Integer(continuityRejected),
                ["minEdgeSegmentSamples"] = VisionValue.Integer(minEdgeSegmentSamples),
                ["candidatePairCount"] = VisionValue.Integer(measurement.Pairs.Count),
                ["duplicatePairCount"] = VisionValue.Integer(duplicatePairCount),
                ["runnerUpDistinctEndpoints"] = VisionValue.Boolean(runnerUpDistinctEndpoints),
                ["selectedPairIndex"] = VisionValue.Integer(selectedPairIndex),
                ["inputBitDepth"] = VisionValue.Integer(effectiveBitDepth),
                ["thresholdUnit"] = VisionValue.String("normalized-8bit"),
                ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled)
            };
            var widthDeviation = 0d;
            var withinTolerance = false;
            var widthOutOfTolerance = false;
            VisionPoint2D? center = null;
            var edgeFitModeUsed = edgeFitMode == "legacy" ? "legacy" : "independent";
            var edgeFitResidual = double.NaN;
            var positionCorrelation = 0d;
            var edgeFitDegraded = false;
            var edgeFitReason = "ok";
            double? jointWidthUncertainty = null;
            var edgeModelUsed = edgeModel is "legacy" or "none" ? edgeModel : "legacy";
            var edgeModelDegraded = false;
            var edgeModelReason = "ok";

            if (found && edgeModel is not ("legacy" or "none") && profile is not null)
            {
                var firstFit = Caliper3Models.RefineIndex(edgeModel, profile, selected.First / spacing, cancellationToken);
                var secondFit = Caliper3Models.RefineIndex(edgeModel, profile, selected.Second / spacing, cancellationToken);
                var refinedFirst = firstFit.Success ? firstFit.Position * spacing : selected.First;
                var refinedSecond = secondFit.Success ? secondFit.Position * spacing : selected.Second;
                if (refinedFirst >= refinedSecond)
                {
                    edgeModelDegraded = true;
                    edgeModelReason = "refined-order-invalid";
                }
                else
                {
                    if (firstFit.Success && secondFit.Success)
                    {
                        selected = selected with { First = refinedFirst, Second = refinedSecond };
                        edgeModelUsed = firstFit.Model == secondFit.Model ? firstFit.Model : $"{firstFit.Model}/{secondFit.Model}";
                    }
                    else if (firstFit.Success || secondFit.Success)
                    {
                        selected = selected with { First = refinedFirst, Second = refinedSecond };
                        edgeModelUsed = firstFit.Success ? $"{firstFit.Model}/fallback" : $"fallback/{secondFit.Model}";
                        edgeModelDegraded = true;
                        edgeModelReason = firstFit.Success ? secondFit.Reason : firstFit.Reason;
                    }
                    else
                    {
                        edgeModelDegraded = true;
                        edgeModelReason = firstFit.Reason;
                    }
                }
            }

            if (found && edgeFitMode is "jointesf" or "auto" && profile is not null)
            {
                var idx1 = selected.First / spacing;
                var idx2 = selected.Second / spacing;
                var seg = segments.FirstOrDefault(s => idx1 >= s.Start && idx1 <= s.End && idx2 >= s.Start && idx2 <= s.End);
                if (seg.End > seg.Start)
                {
                    var isBright = polarity == "dark" ? false : (polarity == "bright" || selected.FirstAmplitude >= 0);
                    var fit = VisionStudio.Algorithms.OpenCv.Measurement.JointEsfEdgeFitter.FitPair(
                        profile, seg.Start, seg.End, idx1, idx2, isBright, maxJointFitIterations);
                    if (fit.Success)
                    {
                        selected = selected with
                        {
                            First = fit.Edge1 * spacing,
                            Second = fit.Edge2 * spacing
                        };
                        edgeFitModeUsed = "jointESF";
                        edgeFitResidual = fit.RmsResidual;
                        positionCorrelation = fit.PositionCorrelation;
                        jointWidthUncertainty = fit.WidthStdDev * spacing;
                    }
                    else
                    {
                        edgeFitDegraded = true;
                        edgeFitReason = fit.Reason;
                        if (edgeFitMode == "jointesf")
                        {
                            found = false;
                            reason = fit.Reason;
                            edgeFitModeUsed = "jointESF";
                        }
                        else
                        {
                            edgeFitModeUsed = "independent";
                        }
                    }
                }
            }

            outputs["edgeFitModeUsed"] = VisionValue.String(edgeFitModeUsed);
            outputs["edgeModelUsed"] = VisionValue.String(edgeModelUsed);
            outputs["edgeModelDegraded"] = VisionValue.Boolean(edgeModelDegraded);
            outputs["edgeModelReason"] = VisionValue.String(edgeModelReason);
            outputs["edgeFitResidual"] = VisionValue.Double(double.IsFinite(edgeFitResidual) ? edgeFitResidual : 0d);
            outputs["positionCorrelation"] = VisionValue.Double(positionCorrelation);
            outputs["edgeFitDegraded"] = VisionValue.Boolean(edgeFitDegraded);
            outputs["edgeFitReason"] = VisionValue.String(edgeFitReason);
            outputs["found"] = VisionValue.Boolean(found);

            var blurCompensated = false;
            var widthBlurSigma = 0d;
            double? widthConfidence = null;
            double? widthQualityScore = null;
            double? widthCiLow = null;
            double? widthCiHigh = null;
            double? finalWidthUncertainty = null;
            var widthFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.None;
            var widthQualityPassed = false;
            var widthRequiresReview = true;

            var detectedWidthPolarity = autoPolarity?.Polarity is { Length: > 0 } wp ? wp : effectivePolarity;
            var widthPolarityConf = autoPolarity?.Confidence ?? 1.0;
            outputs["detectedPolarity"] = VisionValue.String(detectedWidthPolarity);
            outputs["polarityConfidence"] = VisionValue.Double(widthPolarityConf);
            outputs["glareDetected"] = VisionValue.Boolean(glare?.HasGlare ?? false);
            outputs["glareSaturatedRatio"] = VisionValue.Double(glare?.SaturatedRatio ?? 0.0);
            outputs["exposureAnomalyDetected"] = VisionValue.Boolean(exposure?.HasExposureAnomaly ?? false);
            outputs["underexposedRatio"] = VisionValue.Double(exposure?.UnderexposedRatio ?? 0.0);
            outputs["overexposedRatio"] = VisionValue.Double(exposure?.OverexposedRatio ?? 0.0);
            outputs["localDynamicRange"] = VisionValue.Double(exposure?.DynamicRange ?? 0.0);
            outputs["exposureAnomalyReason"] = VisionValue.String(exposure?.AnomalyReason ?? "ok");
            double? widthInUnit = null;
            double? widthPxOut = null;
            double? widthDeviationInUnit = null;

            if (found)
            {
                if (blurCompensation && edgeModel is "legacy" or "none" && edgeFitModeUsed != "jointESF" && profile is not null)
                {
                    var b1 = SubpixelEdgeRefinement.CompensateBlur(profile, selected.First / spacing, spacing);
                    var b2 = SubpixelEdgeRefinement.CompensateBlur(profile, selected.Second / spacing, spacing);
                    widthBlurSigma = Math.Max(b1.BlurSigma, b2.BlurSigma);
                    if ((b1.Compensated || b2.Compensated) && b1.CompensatedPositionIndex < b2.CompensatedPositionIndex)
                    {
                        selected = selected with
                        {
                            First = b1.CompensatedPositionIndex * spacing,
                            Second = b2.CompensatedPositionIndex * spacing
                        };
                        blurCompensated = true;
                    }
                }

                var first = SubpixelEdgeCore.Locate(start, end, selected.First);
                var second = SubpixelEdgeCore.Locate(start, end, selected.Second);
                center = new VisionPoint2D((first.X + second.X) / 2, (first.Y + second.Y) / 2);
                widthPxOut = selected.Width;
                widthInUnit = cal.MeasureDistance(first, second);
                outputs["point1"] = VisionValue.Point(first);
                outputs["point2"] = VisionValue.Point(second);
                outputs["center"] = VisionValue.Point(center.Value);
                outputs["width"] = VisionValue.Double(widthInUnit.Value);
                outputs["value"] = VisionValue.Double(widthInUnit.Value);
                outputs["widthPx"] = VisionValue.Double(widthPxOut.Value);
                outputs["strength"] = VisionValue.Double(selected.Strength);
                var assessProfile = rawProfile ?? profile!;
                var assess1 = SubpixelEdgeRefinement.AssessEdge(assessProfile, selected.First / spacing, Math.Abs(selected.FirstAmplitude), spacing,
                    double.IsFinite(edgeFitResidual) ? edgeFitResidual : double.NaN, glare: glare, minContrast: threshold, exposure: exposure);
                var assess2 = SubpixelEdgeRefinement.AssessEdge(assessProfile, selected.Second / spacing, Math.Abs(selected.SecondAmplitude), spacing,
                    double.IsFinite(edgeFitResidual) ? edgeFitResidual : double.NaN, glare: glare, minContrast: threshold, exposure: exposure);
                widthBlurSigma = Math.Max(widthBlurSigma, Math.Max(assess1.BlurSigma, assess2.BlurSigma));

                var propagated = VisionStudio.Algorithms.OpenCv.Measurement.UncertaintyPropagator.PropagateWidthUncertainty(
                    selected.First, assess1.PositionUncertaintyPx,
                    selected.Second, assess2.PositionUncertaintyPx,
                    positionCorrelation, confidenceLevel);
                var widthUncertainty = jointWidthUncertainty.HasValue && double.IsFinite(jointWidthUncertainty.Value)
                    ? Math.Max(jointWidthUncertainty.Value, propagated.CombinedStandardUncertainty)
                    : propagated.CombinedStandardUncertainty;
                var widthUncertaintyInUnit = cal.ConvertLength(widthUncertainty);
                finalWidthUncertainty = widthUncertaintyInUnit;
                var ci = VisionStudio.Algorithms.OpenCv.Measurement.UncertaintyPropagator.ComputeConfidenceInterval(
                    selected.Width, widthUncertainty, confidenceLevel);
                widthCiLow = cal.ConvertLength(ci.Lower);
                widthCiHigh = cal.ConvertLength(ci.Upper);

                widthQualityScore = Math.Min(assess1.QualityScore, assess2.QualityScore);
                var pairConfidence = Math.Min(assess1.Confidence, assess2.Confidence);
                if (runnerUp is { } ru && Math.Abs(selected.Strength - ru.Strength) < 0.15 * selected.Strength)
                    pairConfidence = Math.Min(pairConfidence, 0.55);
                if (edgeFitDegraded || edgeModelDegraded)
                    pairConfidence = Math.Min(pairConfidence, 0.45);
                widthConfidence = pairConfidence;

                if (assess1.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare
                    || assess2.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare)
                    widthFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare;
                else if (assess1.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark
                    || assess2.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark)
                    widthFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark;
                else if (assess1.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.ExposureAnomaly
                    || assess2.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.ExposureAnomaly)
                    widthFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.ExposureAnomaly;
                else if (assess1.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive
                    || assess2.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive)
                    widthFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive;
                else if (assess1.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast
                    || assess2.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast
                    || pairConfidence < 0.50)
                    widthFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast;
                else
                    widthFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.None;

                widthQualityPassed = widthFailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.None;
                widthRequiresReview = !widthQualityPassed;

                outputs["edge1Quality"] = VisionValue.Double(assess1.QualityScore);
                outputs["edge2Quality"] = VisionValue.Double(assess2.QualityScore);
                outputs["edgeStrength"] = VisionValue.Double(widthQualityScore.Value);
                outputs["measurementQuality"] = VisionValue.Double(widthQualityScore.Value);
                outputs["qualityScore"] = VisionValue.Double(widthQualityScore.Value);
                outputs["confidence"] = VisionValue.Double(widthConfidence.Value);
                outputs["widthUncertainty"] = VisionValue.Double(widthUncertaintyInUnit);
                outputs["uncertainty"] = VisionValue.Double(widthUncertaintyInUnit);
                outputs["confidenceIntervalLower"] = VisionValue.Double(widthCiLow.Value);
                outputs["confidenceIntervalUpper"] = VisionValue.Double(widthCiHigh.Value);
                outputs["confidenceLevel"] = VisionValue.Double(ci.Level);
                outputs["blurSigma"] = VisionValue.Double(widthBlurSigma);
                outputs["blurCompensated"] = VisionValue.Boolean(blurCompensated);
                outputs["qualityPassed"] = VisionValue.Boolean(widthQualityPassed);
                outputs["requiresManualReview"] = VisionValue.Boolean(widthRequiresReview);
                outputs["failureCategory"] = VisionValue.String(widthFailureCategory);
                outputs["failureReason"] = VisionValue.String(widthQualityPassed ? "ok" : widthFailureCategory);
                outputs["verdict"] = VisionValue.String(widthQualityPassed ? "Pass" : "Uncertain");

                widthDeviation = selected.Width - nominal;
                widthDeviationInUnit = cal.ConvertLength(widthDeviation);
                withinTolerance = toleranceEnabled && widthDeviation >= -lowerTolerance - 1e-9 && widthDeviation <= upperTolerance + 1e-9;
                widthOutOfTolerance = toleranceEnabled && !withinTolerance;
                outputs["widthDeviation"] = VisionValue.Double(widthDeviationInUnit.Value);
                outputs["widthOutOfTolerance"] = VisionValue.Boolean(widthOutOfTolerance);
                // 两端边缘幅值 + 次优对差值：direction=closestWidth 选错目标时能直接看出竞争关系。
                outputs["firstAmplitude"] = VisionValue.Double(selected.FirstAmplitude);
                outputs["secondAmplitude"] = VisionValue.Double(selected.SecondAmplitude);
                if (runnerUp is { } selectedRunnerUp)
                {
                    outputs["runnerUpPairIndex"] = VisionValue.Integer(runnerUpPairIndex);
                    outputs["runnerUpWidth"] = VisionValue.Double(selectedRunnerUp.Width);
                    outputs["runnerUpStrength"] = VisionValue.Double(selectedRunnerUp.Strength);
                    outputs["widthDeltaToRunnerUp"] = VisionValue.Double(Math.Abs(selected.Width - selectedRunnerUp.Width));
                    outputs["strengthDeltaToRunnerUp"] = VisionValue.Double(selected.Strength - selectedRunnerUp.Strength);
                }
                overlays.Add(VisionGeometryHelpers.OverlayLine("caliper-width-result", new(first, second), "#52c41a", 3));
                overlays.Add(new("caliper-width-first", VisionOverlayType.Point, X: first.X, Y: first.Y, Stroke: "#f5222d", StrokeWidth: 4));
                overlays.Add(new("caliper-width-second", VisionOverlayType.Point, X: second.X, Y: second.Y, Stroke: "#f5222d", StrokeWidth: 4));
                overlays.Add(new("caliper-width-label", VisionOverlayType.Text, Label: $"W={widthInUnit:0.000} {cal.Unit}", X: center.Value.X + 7, Y: center.Value.Y - 10, Stroke: "#52c41a"));
            }
            else
            {
                widthFailureCategory = glare?.SevereGlare == true
                    ? SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare
                    : exposure?.SevereExposureAnomaly == true
                        ? (exposure.HasUnderexposure && !exposure.HasOverexposure
                            ? SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark
                            : SubpixelEdgeRefinement.EdgeFailureCategories.ExposureAnomaly)
                        : reason is "joint-esf-iterations-exhausted" or "joint-esf-unidentifiable"
                            ? SubpixelEdgeRefinement.EdgeFailureCategories.FitOutlierExceeded
                            : SubpixelEdgeRefinement.EdgeFailureCategories.NoEdgeFound;
                outputs.Remove("value");
                outputs["qualityScore"] = VisionValue.Double(0.0);
                outputs["confidence"] = VisionValue.Double(0.0);
                outputs["blurCompensated"] = VisionValue.Boolean(false);
                outputs["qualityPassed"] = VisionValue.Boolean(false);
                outputs["requiresManualReview"] = VisionValue.Boolean(true);
                outputs["failureCategory"] = VisionValue.String(widthFailureCategory);
                outputs["failureReason"] = VisionValue.String(string.IsNullOrWhiteSpace(reason) ? "no-edge-pair-above-threshold" : reason);
                outputs["verdict"] = VisionValue.String("Skipped");
            }
            cancellationToken.ThrowIfCancellationRequested();
            // 公差关闭时 withinTolerance 恒为 false，并显式标记 not-evaluated；
            // 任何消费者都不能把“未评价”当成 PASS。
            var evaluationState = !found ? "not-measured" : !toleranceEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";
            outputs["withinTolerance"] = VisionValue.Boolean(withinTolerance);
            outputs["evaluationState"] = VisionValue.String(evaluationState);
            outputs["image"] = VisionValue.Image(source.CloneOwned());
            var diag = CoordinateValidation.Diagnostics(Type,
                ("found", found), ("reason", reason), ("pairCount", qualified.Length),
                ("sampleCount", measurement.SampleCount), ("polarity", polarity), ("direction", direction),
                ("minWidth", minimum), ("maxWidth", maximum), ("nominalWidth", nominal),
                ("lowerTolerance", lowerTolerance), ("upperTolerance", upperTolerance),
                ("continuousSegmentCount", segments.Count), ("longestContinuousSamples", longestContinuousSamples),
                ("maskBreakCount", maskBreaks.Count), ("continuityRejectedCount", continuityRejected),
                ("minEdgeSegmentSamples", minEdgeSegmentSamples),
                ("candidatePairCount", measurement.Pairs.Count), ("selectedPairIndex", selectedPairIndex),
                ("duplicatePairCount", duplicatePairCount), ("runnerUpDistinctEndpoints", runnerUpDistinctEndpoints),
                ("inputBitDepth", effectiveBitDepth), ("thresholdUnit", "normalized-8bit"),
                ("runnerUpPairIndex", runnerUpPairIndex),
                ("firstAmplitude", found ? selected.FirstAmplitude : null),
                ("secondAmplitude", found ? selected.SecondAmplitude : null),
                ("widthDeltaToRunnerUp", runnerUp is { } diagRunnerUp ? Math.Abs(selected.Width - diagRunnerUp.Width) : null),
                ("strengthDeltaToRunnerUp", runnerUp is { } diagRunnerUp2 ? selected.Strength - diagRunnerUp2.Strength : null),
                ("widthDeviation", found ? widthDeviation : null), ("toleranceEnabled", toleranceEnabled),
                ("withinTolerance", withinTolerance), ("evaluationState", evaluationState),
                ("roi", roi?.Type.ToString() ?? "FullImage"));
            outputs["diagnostics"] = VisionValue.String(diag);
            var summary = new Dictionary<string, object?>
            {
                ["found"] = found, ["reason"] = reason,
                ["value"] = widthInUnit, ["width"] = widthInUnit, ["widthPx"] = widthPxOut,
                ["centerX"] = center?.X, ["centerY"] = center?.Y,
                ["strength"] = found ? selected.Strength : null,
                ["edgeStrength"] = widthQualityScore is { } es ? Math.Round(es, 4) : null,
                ["firstAmplitude"] = found ? selected.FirstAmplitude : null,
                ["secondAmplitude"] = found ? selected.SecondAmplitude : null,
                ["candidatePairCount"] = measurement.Pairs.Count, ["pairCount"] = qualified.Length,
                ["candidateCount"] = candidateCountOut, ["selectedCandidate"] = selectedCandidateOut,
                ["duplicatePairCount"] = duplicatePairCount, ["runnerUpDistinctEndpoints"] = runnerUpDistinctEndpoints,
                ["inputBitDepth"] = effectiveBitDepth, ["thresholdUnit"] = "normalized-8bit",
                ["selectedPairIndex"] = selectedPairIndex, ["runnerUpPairIndex"] = runnerUpPairIndex,
                ["runnerUpWidth"] = runnerUp?.Width, ["runnerUpStrength"] = runnerUp?.Strength,
                ["widthDeltaToRunnerUp"] = runnerUp is { } summaryRunnerUp ? Math.Abs(selected.Width - summaryRunnerUp.Width) : null,
                ["strengthDeltaToRunnerUp"] = runnerUp is { } summaryRunnerUp2 ? selected.Strength - summaryRunnerUp2.Strength : null,
                ["rejectedByWidth"] = measurement.Pairs.Count - qualified.Length,
                ["continuousPairCount"] = qualifiedPairs.Length,
                ["continuousSegmentCount"] = segments.Count, ["longestContinuousSamples"] = longestContinuousSamples,
                ["maskBreakCount"] = maskBreaks.Count, ["maskBreakIndices"] = maskBreaks,
                ["continuityRejectedCount"] = continuityRejected, ["minEdgeSegmentSamples"] = minEdgeSegmentSamples,
                ["sampleCount"] = measurement.SampleCount, ["sampleWidth"] = sampleWidth,
                ["polarity"] = polarity, ["direction"] = direction, ["edgeThreshold"] = threshold,
                ["minWidth"] = minimum, ["maxWidth"] = maximum, ["nominalWidth"] = nominal,
                ["lowerTolerance"] = lowerTolerance, ["upperTolerance"] = upperTolerance,
                ["widthDeviation"] = widthDeviationInUnit, ["toleranceEnabled"] = toleranceEnabled,
                ["withinTolerance"] = withinTolerance, ["widthOutOfTolerance"] = widthOutOfTolerance,
                ["evaluationState"] = evaluationState,
                ["lineClampedToImage"] = clamped, ["autoGray"] = autoGray,
                ["detectedPolarity"] = detectedWidthPolarity,
                ["polarityConfidence"] = Math.Round(widthPolarityConf, 4),
                ["glareDetected"] = glare?.HasGlare ?? false,
                ["glareSaturatedRatio"] = Math.Round(glare?.SaturatedRatio ?? 0.0, 4),
                ["exposureAnomalyDetected"] = exposure?.HasExposureAnomaly ?? false,
                ["underexposedRatio"] = Math.Round(exposure?.UnderexposedRatio ?? 0.0, 4),
                ["overexposedRatio"] = Math.Round(exposure?.OverexposedRatio ?? 0.0, 4),
                ["localDynamicRange"] = Math.Round(exposure?.DynamicRange ?? 0.0, 2),
                ["exposureAnomalyReason"] = exposure?.AnomalyReason ?? "ok",
                ["blurCompensated"] = blurCompensated,
                ["blurSigma"] = found ? Math.Round(widthBlurSigma, 4) : null,
                ["qualityScore"] = widthQualityScore is { } wqs ? Math.Round(wqs, 4) : 0.0,
                ["confidence"] = widthConfidence is { } wc ? Math.Round(wc, 4) : 0.0,
                ["uncertainty"] = finalWidthUncertainty is { } wu ? Math.Round(wu, 6) : null,
                ["confidenceLevel"] = finalWidthUncertainty is not null ? confidenceLevel : null,
                ["confidenceIntervalLower"] = widthCiLow,
                ["confidenceIntervalUpper"] = widthCiHigh,
                ["qualityPassed"] = widthQualityPassed,
                ["requiresManualReview"] = widthRequiresReview,
                ["failureCategory"] = widthFailureCategory,
                ["failureReason"] = outputs["failureReason"].Value,
                ["verdict"] = outputs["verdict"].Value,
                ["roi"] = roi?.Type.ToString() ?? "FullImage", ["diagnostics"] = diag
            };
            cal.WriteTo(outputs, summary);
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
        }
        finally { owned?.Dispose(); }
    }
}
