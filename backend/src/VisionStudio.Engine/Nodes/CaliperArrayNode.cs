using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Cognex-style multi-caliper width array (鍗″昂闃靛垪): place N edge-pair calipers
/// along a guide parallel to the measured boundaries, each searching along the
/// same profile direction as <c>measure.caliperWidth</c>.
/// Aggregates mean/min/max/std/cv width plus per-caliper JSON (optional profile samples).
/// Honest limits vs Cognex Caliper Tool / HALCON measure_pairs arrays: no circular
/// station layout here (use <c>measure.caliperCircle</c>), no interactive score-curve
/// editor, no multi-pair ranking beyond the shared direction selector, and no
/// fixture-trained expected-width model.
/// </summary>
public sealed class CaliperArrayNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.caliperArray";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        MeasurementDefinitionValidation.SearchLine(node, catalog, connectedInputs);
        MeasurementDefinitionValidation.WidthLimits(node, catalog);
        MeasurementDefinitionValidation.CaliperSamples(node, catalog, 1);
    }


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = context.RequireImage("image");
        if (source.Mat.Empty()) throw new InvalidOperationException("Caliper array measurement requires a non-empty image.");

        var search = SubpixelEdgeCore.ResolveSearchLine(context, node);
        var sampleWidth = SubpixelEdgeCore.NormalizeSampleWidth(SubpixelEdgeCore.ClampedIntParameter(node, "sampleWidth", 5, 1, 99));
        var threshold = SubpixelEdgeCore.RequireFiniteParameter(node, "edgeThreshold", 12);
        var minimum = SubpixelEdgeCore.RequireFiniteParameter(node, "minWidth", 0);
        var maximum = SubpixelEdgeCore.RequireFiniteParameter(node, "maxWidth", 0);
        var nominal = SubpixelEdgeCore.RequireFiniteParameter(node, "nominalWidth", 20);
        var polarity = SubpixelEdgeCore.ChoiceParameter(node, "polarity", "bright", "bright", "dark", "any", "auto");
        var direction = SubpixelEdgeCore.ChoiceParameter(node, "direction", "strongest", "strongest", "firstfromstart", "firstfromend", "closestwidth",
            "continuity", "historical", "nearesttheory");
        var suppressGlare = node.GetBool("suppressGlare", true);
        var blurCompensation = node.GetBool("blurCompensation", true);
        var confidenceLevel = SubpixelEdgeCore.RequireFiniteParameter(node, "confidenceLevel", 0.95);
        if (confidenceLevel is <= 0 or >= 1)
            throw new InvalidOperationException("measure.caliperArray confidenceLevel must be within (0, 1).");
        var edgeFitMode = node.GetString("edgeFitMode", "legacy").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(edgeFitMode)) edgeFitMode = "legacy";
        if (edgeFitMode is not ("legacy" or "independent" or "jointesf" or "auto"))
            throw new InvalidOperationException("Parameter 'edgeFitMode' must be one of [legacy, independent, jointesf, auto].");
        var edgeModel = node.GetString("edgeModel", "legacy").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(edgeModel)) edgeModel = "legacy";
        if (edgeModel == "jointesf") { edgeModel = "legacy"; edgeFitMode = "jointesf"; }
        if (edgeModel is not ("legacy" or "none" or "parabolic" or "centroid" or "gaussian" or "esf" or "erf" or "sigmoid" or "adaptive" or "auto"))
            throw new InvalidOperationException("Parameter 'edgeModel' must be one of [legacy, none, parabolic, centroid, gaussian, esf, sigmoid, adaptive, auto, jointesf].");
        var maxJointFitIterations = SubpixelEdgeCore.ClampedIntParameter(node, "maxJointFitIterations", 40, 1, 500);
        var ambiguityMargin = Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, "ambiguityMargin", 0));
        var historicalWidths = ParseNumberList(node.GetString("historicalWidthsJson", string.Empty));
        var caliperCount = SubpixelEdgeCore.ClampedIntParameter(node, "caliperCount", 9, 1, 101);
        var minValidCalipers = SubpixelEdgeCore.ClampedIntParameter(node, "minValidCalipers", 1, 1, 101);
        var minValidRatio = SubpixelEdgeCore.RequireFiniteParameter(node, "minValidRatio", .5);
        var minCoverageRatio = SubpixelEdgeCore.RequireFiniteParameter(node, "minCoverageRatio", .5);
        var minContinuousRatio = SubpixelEdgeCore.RequireFiniteParameter(node, "minContinuousRatio", .5);
        if (minValidRatio is < 0 or > 1 || minCoverageRatio is < 0 or > 1 || minContinuousRatio is < 0 or > 1)
            throw new InvalidOperationException("Caliper array coverage ratios must be within 0..1.");
        var edgeLength = SubpixelEdgeCore.RequireFiniteParameter(node, "edgeLength", 0);
        var maxWidthStd = SubpixelEdgeCore.RequireFiniteParameter(node, "maxWidthStd", 0);
        // 名义值公差与候选筛选/一致性门限分离：min/maxWidth 只筛候选边缘对，maxWidthStd 只看离散度，
        // 尺寸合格与否必须由 nominalWidth ± 公差 单独判定。
        var lowerTolerance = SubpixelEdgeCore.RequireFiniteParameter(node, "lowerTolerance", 0);
        var upperTolerance = SubpixelEdgeCore.RequireFiniteParameter(node, "upperTolerance", 0);
        if (lowerTolerance < 0 || upperTolerance < 0)
            throw new InvalidOperationException("Width tolerances must be non-negative; 0/0 disables the tolerance gate.");
        var toleranceEnabled = lowerTolerance > 0 || upperTolerance > 0;
        if (edgeLength is < 0 or > 10000) throw new InvalidOperationException("edgeLength must be between 0 and 10000.");
        if (maxWidthStd < 0) throw new InvalidOperationException("maxWidthStd must be >= 0 (0 disables the gate).");
        var includeProfiles = node.GetBool("includeProfiles", false);
        var profileSampleCap = SubpixelEdgeCore.ClampedIntParameter(node, "profileSampleCap", 64, 8, 256);
        var inputBitDepth = node.GetInt("inputBitDepth", 0);
        if (inputBitDepth != 0 && inputBitDepth is < 8 or > 16)
            throw new InvalidOperationException("measure.caliperArray inputBitDepth must be 0 (auto) or within 8..16.");
        var effectiveBitDepth = inputBitDepth > 0 ? inputBitDepth : source.Mat.Depth() == MatType.CV_16U ? 16 : 8;

        if (threshold is < 0 or > 255) throw new InvalidOperationException("Edge threshold must be within 0..255.");
        if (minimum < 0 || maximum < 0 || maximum > 0 && maximum < minimum)
            throw new InvalidOperationException("Width limits must satisfy 0 <= minWidth <= maxWidth; maxWidth=0 disables the upper limit.");
        if (nominal < 0 || direction == "closestwidth" && nominal <= 0)
            throw new InvalidOperationException("Nominal width must be positive when selecting the closest width.");
        if (minValidCalipers > caliperCount)
            throw new InvalidOperationException("minValidCalipers cannot exceed caliperCount.");

        var length = MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y);
        if (length < 2)
            throw new InvalidOperationException("The search line is too short (minimum 2 px).");

        var roi = ContourNodesHelper.ResolveRoi(context, node);
        var cal = CaliperCalibrationContext.Resolve(context, node, Type);
        using var mask = roi?.BuildMaskForMeasurement(source.Mat.Size(), cancellationToken);
        var gray = PreprocessImageHelpers.ToGrayFloat32(source.Mat, out var autoGray, out var owned, inputBitDepth > 0 ? inputBitDepth : null);
        try
        {
            var tangentX = -(search.End.Y - search.Start.Y) / length;
            var tangentY = (search.End.X - search.Start.X) / length;
            var span = edgeLength > 0 ? edgeLength : length;
            var stations = new List<CaliperStation>(caliperCount);
            var overlays = new List<VisionOverlay>();
            var (baseStart, baseEnd, baseClamped, baseIntersects) = SubpixelEdgeCore.ClampLine(search.Start, search.End, gray.Cols, gray.Rows);
            var reportedSearch = baseIntersects ? new VisionLine2D(baseStart, baseEnd) : search;
            if (baseIntersects)
                overlays.Add(VisionGeometryHelpers.OverlayLine("caliper-array-search", reportedSearch, "#597ef7", 1.5));

            var outsideImage = 0;
            var shortAfterClip = 0;
            var noPair = 0;
            var rejectedByWidth = 0;
            double? previousWidth = null;
            var stationUncertainties = new List<double>(caliperCount);
            var stationConfidences = new List<double>(caliperCount);
            var stationQualities = new List<double>(caliperCount);
            var stationBlurSigmas = new List<double>(caliperCount);
            var glareStations = 0;
            var glareContaminatedStations = 0;
            var exposureAnomalyStations = 0;
            var severeExposureStations = 0;
            var underexposedStations = 0;
            var underexposedContaminatedStations = 0;
            var exposureContaminatedStations = 0;
            var underexposedRatioSum = 0d;
            var overexposedRatioSum = 0d;
            var dynamicRangeSum = 0d;
            var exposureSampledCount = 0;
            string? firstExposureReason = null;
            var blurExcessiveStations = 0;
            var lowContrastStations = 0;
            var brightVotes = 0;
            var darkVotes = 0;
            var polarityConfSum = 0d;
            var polarityVoteCount = 0;

            for (var i = 0; i < caliperCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var offset = caliperCount == 1 ? 0 : (i / (double)(caliperCount - 1) - 0.5) * span;
                var requestedStart = new VisionPoint2D(search.Start.X + tangentX * offset, search.Start.Y + tangentY * offset);
                var requestedEnd = new VisionPoint2D(search.End.X + tangentX * offset, search.End.Y + tangentY * offset);
                if (SubpixelEdgeCore.SegmentBoundsOutsideImage(requestedStart, requestedEnd, gray.Cols, gray.Rows))
                {
                    outsideImage++;
                    stations.Add(CaliperStation.Miss(i, "search-region-outside-image"));
                    continue;
                }

                var (profileStart, profileEnd, profileClamped, profileIntersects) =
                    SubpixelEdgeCore.ClampLine(requestedStart, requestedEnd, gray.Cols, gray.Rows, 10_005_000);
                if (!profileIntersects)
                {
                    outsideImage++;
                    stations.Add(CaliperStation.Miss(i, "search-region-outside-image", profileClamped));
                    continue;
                }
                if (MeasurementMath.Hypot(profileEnd.X - profileStart.X, profileEnd.Y - profileStart.Y) < 2)
                {
                    shortAfterClip++;
                    stations.Add(CaliperStation.Miss(i, "search-line-clipped-too-short", profileClamped));
                    continue;
                }

                overlays.Add(new($"caliper-array-profile-{i}", VisionOverlayType.Line,
                    X: profileStart.X, Y: profileStart.Y, X2: profileEnd.X, Y2: profileEnd.Y,
                    Stroke: "#91d5ff", StrokeWidth: 0.8));

                var rawProfile = SubpixelEdgeCore.SampleProfile(gray, mask, profileStart, profileEnd, sampleWidth, out _, out var spacing, cancellationToken);
                var glare = suppressGlare
                    ? SubpixelEdgeRefinement.SuppressGlare(rawProfile)
                    : new SubpixelEdgeRefinement.GlareAnalysisResult(rawProfile, false, false, 0, 0, new bool[rawProfile.Length]);
                if (glare.HasGlare) glareStations++;
                var exposure = SubpixelEdgeRefinement.AnalyzeLocalExposure(rawProfile);
                exposureSampledCount++;
                underexposedRatioSum += exposure.UnderexposedRatio;
                overexposedRatioSum += exposure.OverexposedRatio;
                dynamicRangeSum += exposure.DynamicRange;
                if (exposure.HasExposureAnomaly)
                {
                    exposureAnomalyStations++;
                    firstExposureReason ??= exposure.AnomalyReason;
                    if (exposure.SevereExposureAnomaly) severeExposureStations++;
                    if (exposure.HasUnderexposure && !exposure.HasOverexposure) underexposedStations++;
                }
                var profile = glare.SuppressedProfile;
                var autoPol = SubpixelEdgeRefinement.DetectPairPolarity(profile, threshold);
                if (autoPol.Polarity == "bright") { brightVotes++; polarityConfSum += autoPol.Confidence; polarityVoteCount++; }
                else if (autoPol.Polarity == "dark") { darkVotes++; polarityConfSum += autoPol.Confidence; polarityVoteCount++; }
                var effectivePol = polarity == "auto" ? autoPol.Polarity : polarity;

                var (validSegments, longestSegment) = ProfileSegments(profile);
                var profileDx = profileEnd.X - profileStart.X;
                var profileDy = profileEnd.Y - profileStart.Y;
                var profileLength = MeasurementMath.Hypot(profileDx, profileDy);
                var directionX = profileLength > 0 ? profileDx / profileLength : 0;
                var directionY = profileLength > 0 ? profileDy / profileLength : 0;
                var measurement = JLVisionPairMeasurement.Find(profile, spacing, effectivePol, threshold, cancellationToken);
                var qualified = measurement.Pairs.Where(pair => pair.Width >= minimum - 1e-9
                    && (maximum == 0 || pair.Width <= maximum + 1e-9)).ToArray();
                if (qualified.Length == 0)
                {
                    if (measurement.Pairs.Count > 0) rejectedByWidth++;
                    else noPair++;
                    var missReason = measurement.Pairs.Count > 0 ? "no-pair-within-width-range" : measurement.Reason;
                    stations.Add(CaliperStation.Miss(i, missReason, profileClamped, measurement.SampleCount, measurement.Pairs.Count,
                        includeProfiles ? DownsampleProfile(profile, profileSampleCap) : null,
                        profileStart, profileEnd, spacing, directionX, directionY, validSegments, longestSegment));
                    continue;
                }

                var selected = direction switch
                {
                    "firstfromstart" => qualified[0],
                    "firstfromend" => qualified[^1],
                    "closestwidth" or "nearesttheory" => qualified.OrderBy(pair => Math.Abs(pair.Width - nominal)).ThenByDescending(pair => pair.Strength).First(),
                    "continuity" when previousWidth.HasValue => qualified.OrderBy(pair => Math.Abs(pair.Width - previousWidth.Value)).ThenByDescending(pair => pair.Strength).First(),
                    "historical" when historicalWidths.Count > 0 => qualified.OrderBy(pair => historicalWidths.Min(h => Math.Abs(pair.Width - h))).ThenByDescending(pair => pair.Strength).First(),
                    _ => qualified.OrderByDescending(pair => pair.Strength).ThenBy(pair => pair.First).First()
                };
                var edgeModelUsed = edgeModel is "legacy" or "none" ? edgeModel : "legacy";
                var edgeModelDegraded = false;
                var selectedArrayIndex = Array.IndexOf(qualified, selected);
                var runnerUpWidthDelta = qualified.Length > 1
                    ? qualified.Where((_, index) => index != selectedArrayIndex).Select(pair => Math.Abs(pair.Width - selected.Width)).Min()
                    : (double?)null;
                if (edgeModel is not ("legacy" or "none"))
                {
                    var fit1 = Caliper3Models.RefineIndex(edgeModel, profile, selected.First / spacing, cancellationToken);
                    var fit2 = Caliper3Models.RefineIndex(edgeModel, profile, selected.Second / spacing, cancellationToken);
                    var refinedFirst = fit1.Success ? fit1.Position * spacing : selected.First;
                    var refinedSecond = fit2.Success ? fit2.Position * spacing : selected.Second;
                    if (fit1.Success && fit2.Success && refinedFirst < refinedSecond)
                    {
                        selected = selected with { First = refinedFirst, Second = refinedSecond };
                        edgeModelUsed = fit1.Model == fit2.Model ? fit1.Model : $"{fit1.Model}/{fit2.Model}";
                    }
                    else
                    {
                        edgeModelDegraded = true;
                        if (fit1.Success && fit2.Success && refinedFirst < refinedSecond) edgeModelUsed = fit1.Model;
                    }
                }
                if (edgeFitMode is "jointesf" or "auto")
                {
                    var idx1 = selected.First / spacing;
                    var idx2 = selected.Second / spacing;
                    var segment = FiniteSegmentAround(profile, idx1, idx2);
                    if (segment is { } seg)
                    {
                        var isBright = polarity == "dark" ? false : (polarity == "bright" || selected.FirstAmplitude >= 0);
                        var joint = VisionStudio.Algorithms.OpenCv.Measurement.JointEsfEdgeFitter.FitPair(
                            profile, seg.Start, seg.End, idx1, idx2, isBright, maxJointFitIterations);
                        if (joint.Success && joint.Edge1 < joint.Edge2)
                        {
                            selected = selected with { First = joint.Edge1 * spacing, Second = joint.Edge2 * spacing };
                            edgeModelUsed = "jointESF";
                        }
                        else if (edgeFitMode == "jointesf")
                        {
                            edgeModelDegraded = true;
                        }
                    }
                    else if (edgeFitMode == "jointesf")
                    {
                        edgeModelDegraded = true;
                    }
                }
                previousWidth = selected.Width;
                if (blurCompensation && edgeModel is "legacy" or "none" && edgeModelUsed != "jointESF")
                {
                    var b1 = SubpixelEdgeRefinement.CompensateBlur(profile, selected.First / spacing, spacing);
                    var b2 = SubpixelEdgeRefinement.CompensateBlur(profile, selected.Second / spacing, spacing);
                    if ((b1.Compensated || b2.Compensated) && b1.CompensatedPositionIndex < b2.CompensatedPositionIndex)
                    {
                        selected = selected with { First = b1.CompensatedPositionIndex * spacing, Second = b2.CompensatedPositionIndex * spacing };
                    }
                }
                var first = SubpixelEdgeCore.Locate(profileStart, profileEnd, selected.First);
                var second = SubpixelEdgeCore.Locate(profileStart, profileEnd, selected.Second);
                var center = new VisionPoint2D((first.X + second.X) / 2, (first.Y + second.Y) / 2);
                var assess1 = SubpixelEdgeRefinement.AssessEdge(rawProfile, selected.First / spacing, Math.Abs(selected.FirstAmplitude), spacing, glare: glare, minContrast: threshold, exposure: exposure);
                var assess2 = SubpixelEdgeRefinement.AssessEdge(rawProfile, selected.Second / spacing, Math.Abs(selected.SecondAmplitude), spacing, glare: glare, minContrast: threshold, exposure: exposure);
                var stationQuality = Math.Min(assess1.QualityScore, assess2.QualityScore);
                var stationConfidence = Math.Min(assess1.Confidence, assess2.Confidence);
                var stationUncertainty = Math.Sqrt(assess1.PositionUncertaintyPx * assess1.PositionUncertaintyPx + assess2.PositionUncertaintyPx * assess2.PositionUncertaintyPx);
                var stationBlur = Math.Max(assess1.BlurSigma, assess2.BlurSigma);
                stationQualities.Add(stationQuality);
                stationConfidences.Add(stationConfidence);
                stationUncertainties.Add(stationUncertainty);
                stationBlurSigmas.Add(stationBlur);
                if (assess1.GlareContaminated || assess2.GlareContaminated) glareContaminatedStations++;
                if (assess1.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark || assess2.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark) underexposedContaminatedStations++;
                if (assess1.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.ExposureAnomaly || assess2.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.ExposureAnomaly) exposureContaminatedStations++;
                if (assess1.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive || assess2.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive) blurExcessiveStations++;
                if (assess1.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast || assess2.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast) lowContrastStations++;
                var weight = Math.Clamp(stationQuality, 0, 1);
                stations.Add(new CaliperStation(i, true, "ok", selected.Width, selected.Strength, first, second, center,
                    selected.FirstAmplitude, selected.SecondAmplitude, measurement.SampleCount, qualified.Length,
                    measurement.Pairs.Count - qualified.Length, profileClamped,
                    profileStart, profileEnd, spacing, directionX, directionY, validSegments, longestSegment,
                    includeProfiles ? DownsampleProfile(profile, profileSampleCap) : null,
                    edgeModelUsed, edgeModelDegraded, weight, runnerUpWidthDelta));

                overlays.Add(VisionGeometryHelpers.OverlayLine($"caliper-array-width-{i}", new(first, second), "#52c41a", 2));
                overlays.Add(new($"caliper-array-center-{i}", VisionOverlayType.Point, X: center.X, Y: center.Y, Stroke: "#f5222d", StrokeWidth: 2.5));
            }

            var valid = stations.Where(s => s.Found).ToArray();
            var measurementQuality = valid.Length == 0 ? 0
                : valid.Average(s => Math.Clamp((s.Strength ?? 0d) / 255d, 0, 1));
            var widths = valid.Select(s => s.Width!.Value).ToArray();
            double? widthMean = widths.Length > 0 ? widths.Average() : null;
            double? widthMin = widths.Length > 0 ? widths.Min() : null;
            double? widthMax = widths.Length > 0 ? widths.Max() : null;
            double? widthStd = widths.Length > 1
                ? Math.Sqrt(widths.Sum(w => (w - widthMean!.Value) * (w - widthMean.Value)) / widths.Length)
                : widths.Length == 1 ? 0 : null;
            double? widthCv = widthMean is > 1e-9 && widthStd is not null ? widthStd.Value / widthMean.Value : widthMean is 0 ? 0 : null;
            var stdGateFailed = maxWidthStd > 0 && widthStd is not null && widthStd.Value > maxWidthStd;
            var validIndices = valid.Select(s => s.Index).ToArray();
            var validRatio = (double)valid.Length / caliperCount;
            // 覆盖率按"实际有效采样弧长"统计，而不是首末站点的编号跨度：
            // 仅端点有效时编号跨度看似 100%，但实际只采到两小段，必须判覆盖不足。
            var stationSpacing = caliperCount > 1 ? span / (caliperCount - 1) : span;
            var validArcLength = Math.Min(span, valid.Length * stationSpacing);
            var validSpanArcLength = validIndices.Length > 1 ? Math.Min(span, (validIndices[^1] - validIndices[0]) * stationSpacing) : validArcLength;
            var coverageRatio = span > 1e-9 ? Math.Clamp(validArcLength / span, 0, 1) : 0;
            var longestBlock = 0; var block = 0;
            for (var i = 0; i < caliperCount; i++)
            {
                block = validIndices.Contains(i) ? block + 1 : 0;
                longestBlock = Math.Max(longestBlock, block);
            }
            var longestContinuousArcLength = longestBlock * stationSpacing;
            var continuousRatio = (double)longestBlock / caliperCount;
            var perStationValidSampleRatio = valid.Length == 0 ? 0 : valid.Average(station =>
                station.SampleCount > 0 ? station.LongestValidSegment / (double)station.SampleCount : 0);
            var coverageFailed = validRatio < minValidRatio || coverageRatio < minCoverageRatio || continuousRatio < minContinuousRatio;
            var found = valid.Length >= minValidCalipers && !stdGateFailed && !coverageFailed;
            var widthDeviation = widthMean is null ? (double?)null : widthMean.Value - nominal;
            var withinTolerance = toleranceEnabled && widthDeviation is not null
                && widthDeviation.Value >= -lowerTolerance - 1e-9 && widthDeviation.Value <= upperTolerance + 1e-9;
            var evaluationState = widthMean is null ? "not-measured" : !toleranceEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";
            var weightedStations = valid.Where(s => s.Weight is > 1e-9).ToArray();
            var weightSum = weightedStations.Sum(s => s.Weight!.Value);
            var widthWeightedMean = weightSum > 1e-12 ? (double?)weightedStations.Sum(s => s.Width!.Value * s.Weight!.Value) / weightSum : widthMean;
            var degradedStations = valid.Count(s => s.EdgeModelDegraded);
            var ambiguousStations = ambiguityMargin > 0
                ? valid.Count(s => s.RunnerUpWidthDelta is { } delta && delta < ambiguityMargin)
                : 0;
            var reviewReasons = new List<string>();
            if (!found && valid.Length > 0) reviewReasons.Add("measurement-gate-failed");
            if (degradedStations > 0) reviewReasons.Add("edge-model-degraded");
            if (ambiguousStations > 0) reviewReasons.Add("ambiguous-station-pairs");
            var reviewStatus = valid.Length == 0 ? "not-measured" : !found ? "rejected" : reviewReasons.Count > 0 ? "needs-review" : "ok";
            var needsReview = reviewStatus == "needs-review";
            var reason = found ? "ok"
                : coverageFailed ? "insufficient-spatial-coverage"
                : stdGateFailed ? "width-std-exceeds-tolerance"
                : valid.Length > 0 ? "insufficient-valid-calipers"
                : outsideImage == caliperCount ? "search-region-outside-image"
                : outsideImage + shortAfterClip == caliperCount && shortAfterClip > 0 ? "search-region-clipped-too-short"
                : rejectedByWidth == caliperCount - outsideImage - shortAfterClip && rejectedByWidth > 0 ? "no-pair-within-width-range"
                : "no-edge-pair-above-threshold";

            var arrayQualityScore = valid.Length > 0
                ? Math.Clamp(stationQualities.Average() * Math.Clamp(validRatio, 0.2, 1.0), 0, 1)
                : 0.0;
            var arrayConfidence = found && valid.Length > 0
                ? Math.Clamp(stationConfidences.Average() * Math.Clamp(validRatio, 0.2, 1.0) * Math.Clamp(coverageRatio, 0.3, 1.0), 0, 1)
                : 0.0;
            if (found && (degradedStations > 0 || ambiguousStations > 0))
                arrayConfidence = Math.Min(arrayConfidence, 0.50);
            var arrayBlurSigma = stationBlurSigmas.Count > 0 ? stationBlurSigmas.Average() : 0.0;
            var exposureAnomalyDetected = exposureAnomalyStations > 0;
            var underexposedRatioAvg = exposureSampledCount > 0 ? underexposedRatioSum / exposureSampledCount : 0.0;
            var overexposedRatioAvg = exposureSampledCount > 0 ? overexposedRatioSum / exposureSampledCount : 0.0;
            var localDynamicRangeAvg = exposureSampledCount > 0 ? dynamicRangeSum / exposureSampledCount : 0.0;
            var exposureAnomalyReasonOut = firstExposureReason ?? "ok";

            string arrayFailureCategory;
            if (!found)
            {
                if (valid.Length == 0)
                    arrayFailureCategory = glareStations > 0
                        ? SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare
                        : severeExposureStations > 0
                            ? (underexposedStations > 0 && severeExposureStations == underexposedStations
                                ? SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark
                                : SubpixelEdgeRefinement.EdgeFailureCategories.ExposureAnomaly)
                            : SubpixelEdgeRefinement.EdgeFailureCategories.NoEdgeFound;
                else if (stdGateFailed)
                    arrayFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.FitOutlierExceeded;
                else
                    arrayFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.InsufficientValidCalipers;
            }
            else if (glareContaminatedStations > valid.Length / 2)
            {
                arrayFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare;
            }
            else if (underexposedContaminatedStations > valid.Length / 2)
            {
                arrayFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark;
            }
            else if (exposureContaminatedStations > valid.Length / 2)
            {
                arrayFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.ExposureAnomaly;
            }
            else if (blurExcessiveStations > valid.Length / 2)
            {
                arrayFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive;
            }
            else if (lowContrastStations > valid.Length / 2 || arrayQualityScore < 0.45 || arrayConfidence < 0.50)
            {
                arrayFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast;
            }
            else
            {
                arrayFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.None;
            }

            var arrayQualityPassed = found && arrayFailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.None;
            var requiresManualReview = !found || !arrayQualityPassed || needsReview;
            if (!arrayQualityPassed && found)
            {
                reviewReasons.Add(arrayFailureCategory);
                reviewStatus = "needs-review";
                needsReview = true;
            }

            double? arrayUncertainty = null;
            double? arrayCiLow = null;
            double? arrayCiHigh = null;
            if (valid.Length > 0 && widths.Length == stationUncertainties.Count)
            {
                var prop = VisionStudio.Algorithms.OpenCv.Measurement.UncertaintyPropagator.PropagateArrayMeanUncertainty(
                    widths, stationUncertainties, confidenceLevel);
                arrayUncertainty = prop.CombinedStandardUncertainty;
                arrayCiLow = prop.LowerBound;
                arrayCiHigh = prop.UpperBound;
            }
            var widthMeanInUnit = widthMean is not null ? cal.ConvertLength(widthMean.Value) : (double?)null;
            var widthMinInUnit = widthMin is not null ? cal.ConvertLength(widthMin.Value) : (double?)null;
            var widthMaxInUnit = widthMax is not null ? cal.ConvertLength(widthMax.Value) : (double?)null;
            var widthStdInUnit = widthStd is not null ? cal.ConvertLength(widthStd.Value) : (double?)null;
            var widthWeightedMeanInUnit = widthWeightedMean is not null ? cal.ConvertLength(widthWeightedMean.Value) : (double?)null;
            var widthDeviationInUnit = widthDeviation is not null ? cal.ConvertLength(widthDeviation.Value) : (double?)null;
            var arrayUncertaintyInUnit = arrayUncertainty is not null ? cal.ConvertLength(arrayUncertainty.Value) : (double?)null;
            var arrayCiLowInUnit = arrayCiLow is not null ? cal.ConvertLength(arrayCiLow.Value) : (double?)null;
            var arrayCiHighInUnit = arrayCiHigh is not null ? cal.ConvertLength(arrayCiHigh.Value) : (double?)null;

            var candidateCountOut = valid.Length > 0 ? valid.Length : stations.Sum(s => s.PairCount + s.RejectedByWidth);
            var selectedCandidateOut = 0;
            if (found && valid.Length > 0)
            {
                var orderedValid = valid.OrderBy(s => s.Width!.Value).ToArray();
                selectedCandidateOut = orderedValid[orderedValid.Length / 2].Index + 1;
            }
            var detectedArrayPolarity = brightVotes == 0 && darkVotes == 0
                ? "none"
                : brightVotes >= darkVotes ? "bright" : "dark";
            var arrayPolarityConf = polarityVoteCount > 0 ? polarityConfSum / polarityVoteCount : 0.0;

            if (found && widthMeanInUnit is not null)
            {
                var labelCenter = valid.Length > 0
                    ? new VisionPoint2D(valid.Average(s => s.Center!.Value.X), valid.Average(s => s.Center!.Value.Y))
                    : new VisionPoint2D((search.Start.X + search.End.X) / 2, (search.Start.Y + search.End.Y) / 2);
                overlays.Add(new("caliper-array-label", VisionOverlayType.Text,
                    Label: $"N={valid.Length} mean={widthMeanInUnit:0.000} {cal.Unit} std={widthStdInUnit ?? 0:0.000}",
                    X: labelCenter.X + 7, Y: labelCenter.Y - 10, Stroke: "#52c41a"));
            }

            var arrayFailureReasonOut = found && !arrayQualityPassed
                ? arrayFailureCategory
                : (string.IsNullOrWhiteSpace(reason) ? "no-edge-pair-above-threshold" : reason);
            var arrayVerdictOut = arrayQualityPassed ? "Pass" : (found ? "Uncertain" : "Skipped");

            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(source.CloneOwned()),
                ["found"] = VisionValue.Boolean(found),
                ["searchLine"] = VisionValue.Line(reportedSearch),
                ["caliperCount"] = VisionValue.Integer(caliperCount),
                ["validCount"] = VisionValue.Integer(valid.Length),
                ["candidateCount"] = VisionValue.Integer(candidateCountOut),
                ["selectedCandidate"] = VisionValue.Integer(selectedCandidateOut),
                ["validRatio"] = VisionValue.Double(validRatio),
                ["coverageRatio"] = VisionValue.Double(coverageRatio),
                ["continuousRatio"] = VisionValue.Double(continuousRatio),
                ["validArcLength"] = VisionValue.Double(validArcLength),
                ["validSpanArcLength"] = VisionValue.Double(validSpanArcLength),
                ["longestContinuousArcLength"] = VisionValue.Double(longestContinuousArcLength),
                ["perStationValidSampleRatio"] = VisionValue.Double(perStationValidSampleRatio),
                ["inputBitDepth"] = VisionValue.Integer(effectiveBitDepth),
                ["thresholdUnit"] = VisionValue.String("normalized-8bit"),
                ["invalidStations"] = VisionValue.String(JsonSerializer.Serialize(stations.Where(s => !s.Found).Select(s => new { s.Index, s.Reason }))),
                ["calipersJson"] = VisionValue.String(JsonSerializer.Serialize(stations.Select(s => s.ToJsonObject()))),
                ["measurementQuality"] = VisionValue.Double(measurementQuality),
                ["edgeModelUsed"] = VisionValue.String(edgeModel),
                ["edgeFitModeUsed"] = VisionValue.String(valid.Any(s => s.EdgeModelUsed == "jointESF") ? "jointESF" : "legacy"),
                ["widthWeightedMean"] = VisionValue.Double(widthWeightedMeanInUnit ?? 0),
                ["degradedStationCount"] = VisionValue.Integer(degradedStations),
                ["ambiguousStationCount"] = VisionValue.Integer(ambiguousStations),
                ["reviewStatus"] = VisionValue.String(reviewStatus),
                ["needsReview"] = VisionValue.Boolean(needsReview),
                ["reviewReasonsJson"] = VisionValue.String(JsonSerializer.Serialize(reviewReasons)),
                ["qualityScore"] = VisionValue.Double(arrayQualityScore),
                ["confidence"] = VisionValue.Double(arrayConfidence),
                ["qualityPassed"] = VisionValue.Boolean(arrayQualityPassed),
                ["requiresManualReview"] = VisionValue.Boolean(requiresManualReview),
                ["failureCategory"] = VisionValue.String(arrayFailureCategory),
                ["failureReason"] = VisionValue.String(arrayFailureReasonOut),
                ["verdict"] = VisionValue.String(arrayVerdictOut),
                ["detectedPolarity"] = VisionValue.String(detectedArrayPolarity),
                ["polarityConfidence"] = VisionValue.Double(arrayPolarityConf),
                ["glareDetected"] = VisionValue.Boolean(glareStations > 0),
                ["exposureAnomalyDetected"] = VisionValue.Boolean(exposureAnomalyDetected),
                ["underexposedRatio"] = VisionValue.Double(underexposedRatioAvg),
                ["overexposedRatio"] = VisionValue.Double(overexposedRatioAvg),
                ["localDynamicRange"] = VisionValue.Double(localDynamicRangeAvg),
                ["exposureAnomalyReason"] = VisionValue.String(exposureAnomalyReasonOut),
                ["blurSigma"] = VisionValue.Double(arrayBlurSigma),
};
            if (found && widthMeanInUnit is not null)
                outputs["value"] = VisionValue.Double(widthMeanInUnit.Value);
            if (arrayUncertaintyInUnit is { } au)
            {
                outputs["uncertainty"] = VisionValue.Double(au);
                outputs["widthUncertainty"] = VisionValue.Double(au);
                outputs["confidenceIntervalLower"] = VisionValue.Double(arrayCiLowInUnit!.Value);
                outputs["confidenceIntervalUpper"] = VisionValue.Double(arrayCiHighInUnit!.Value);
                outputs["confidenceLevel"] = VisionValue.Double(confidenceLevel);
            }
            if (widthMeanInUnit is not null) outputs["widthMean"] = VisionValue.Double(widthMeanInUnit.Value);
            if (widthMinInUnit is not null) outputs["widthMin"] = VisionValue.Double(widthMinInUnit.Value);
            if (widthMaxInUnit is not null) outputs["widthMax"] = VisionValue.Double(widthMaxInUnit.Value);
            if (widthStdInUnit is not null) outputs["widthStd"] = VisionValue.Double(widthStdInUnit.Value);
            if (widthCv is not null) outputs["widthCv"] = VisionValue.Double(widthCv.Value);
            outputs["widthDeviation"] = VisionValue.Double(widthDeviationInUnit ?? 0);
            outputs["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled);
            outputs["withinTolerance"] = VisionValue.Boolean(withinTolerance);
            outputs["evaluationState"] = VisionValue.String(evaluationState);
            if (valid.Length > 0)
            {
                outputs["center"] = VisionValue.Point(new VisionPoint2D(valid.Average(s => s.Center!.Value.X), valid.Average(s => s.Center!.Value.Y)));
                outputs["strength"] = VisionValue.Double(valid.Average(s => s.Strength!.Value));
                outputs["edgeStrength"] = VisionValue.Double(arrayQualityScore);
            }

            var diag = CoordinateValidation.Diagnostics(Type,
                ("found", found), ("reason", reason), ("caliperCount", caliperCount),
                ("validCount", valid.Length), ("validRatio", validRatio), ("coverageRatio", coverageRatio),
                ("validArcLength", validArcLength), ("validSpanArcLength", validSpanArcLength),
                ("longestContinuousArcLength", longestContinuousArcLength),
                ("perStationValidSampleRatio", perStationValidSampleRatio),
                ("continuousRatio", continuousRatio), ("coverageFailed", coverageFailed), ("widthMean", widthMean), ("widthStd", widthStd),
                ("inputBitDepth", effectiveBitDepth), ("thresholdUnit", "normalized-8bit"),
                ("nominalWidth", nominal), ("lowerTolerance", lowerTolerance), ("upperTolerance", upperTolerance),
                ("widthDeviation", widthDeviation), ("toleranceEnabled", toleranceEnabled),
                ("withinTolerance", withinTolerance), ("evaluationState", evaluationState),
                ("maxWidthStd", maxWidthStd), ("polarity", polarity), ("direction", direction),
                ("edgeModel", edgeModel), ("edgeFitMode", edgeFitMode), ("widthWeightedMean", widthWeightedMean),
                ("reviewStatus", reviewStatus), ("degradedStationCount", degradedStations), ("ambiguousStationCount", ambiguousStations));
            outputs["diagnostics"] = VisionValue.String(diag);
            var summary = new Dictionary<string, object?>
            {
                ["diagnostics"] = diag,
                ["found"] = found,
                ["reason"] = reason,
                ["value"] = found && widthMeanInUnit is not null ? widthMeanInUnit.Value : null,
                ["caliperCount"] = caliperCount,
                ["validCount"] = valid.Length,
                ["candidateCount"] = candidateCountOut,
                ["selectedCandidate"] = selectedCandidateOut,
                ["validRatio"] = validRatio, ["coverageRatio"] = coverageRatio, ["continuousRatio"] = continuousRatio,
                ["validArcLength"] = validArcLength, ["validSpanArcLength"] = validSpanArcLength,
                ["longestContinuousArcLength"] = longestContinuousArcLength,
                ["perStationValidSampleRatio"] = perStationValidSampleRatio,
                ["inputBitDepth"] = effectiveBitDepth, ["thresholdUnit"] = "normalized-8bit",
                ["coverageFailed"] = coverageFailed,
                ["minValidRatio"] = minValidRatio, ["minCoverageRatio"] = minCoverageRatio, ["minContinuousRatio"] = minContinuousRatio,
                ["failedCount"] = caliperCount - valid.Length,
                ["outsideImage"] = outsideImage,
                ["shortAfterClip"] = shortAfterClip,
                ["noPair"] = noPair,
                ["rejectedByWidth"] = rejectedByWidth,
                ["widthMean"] = widthMeanInUnit,
                ["widthMin"] = widthMinInUnit,
                ["widthMax"] = widthMaxInUnit,
                ["widthStd"] = widthStdInUnit,
                ["widthCv"] = widthCv,
                ["widthWeightedMean"] = widthWeightedMeanInUnit,
                ["edgeModel"] = edgeModel,
                ["edgeFitMode"] = edgeFitMode,
                ["degradedStationCount"] = degradedStations,
                ["ambiguousStationCount"] = ambiguousStations,
                ["reviewStatus"] = reviewStatus,
                ["needsReview"] = needsReview,
                ["reviewReasons"] = reviewReasons,
                ["stdGateFailed"] = stdGateFailed,
                ["maxWidthStd"] = maxWidthStd,
                ["sampleWidth"] = sampleWidth,
                ["polarity"] = polarity,
                ["direction"] = direction,
                ["edgeThreshold"] = threshold,
                ["minWidth"] = minimum,
                ["maxWidth"] = maximum,
                ["nominalWidth"] = nominal,
                ["lowerTolerance"] = lowerTolerance,
                ["upperTolerance"] = upperTolerance,
                ["widthDeviation"] = widthDeviationInUnit,
                ["toleranceEnabled"] = toleranceEnabled,
                ["withinTolerance"] = withinTolerance,
                ["evaluationState"] = evaluationState,
                ["edgeLength"] = span,
                ["minValidCalipers"] = minValidCalipers,
                ["includeProfiles"] = includeProfiles,
                ["lineClampedToImage"] = baseClamped,
                ["autoGray"] = autoGray,
                ["roi"] = roi?.Type.ToString() ?? "FullImage",
                ["edgeStrength"] = valid.Length > 0 ? Math.Round(arrayQualityScore, 4) : null,
                ["qualityScore"] = Math.Round(arrayQualityScore, 4),
                ["confidence"] = Math.Round(arrayConfidence, 4),
                ["uncertainty"] = arrayUncertaintyInUnit is { } sau ? Math.Round(sau, 6) : null,
                ["confidenceLevel"] = arrayUncertaintyInUnit is not null ? confidenceLevel : null,
                ["confidenceIntervalLower"] = arrayCiLowInUnit,
                ["confidenceIntervalUpper"] = arrayCiHighInUnit,
                ["qualityPassed"] = arrayQualityPassed,
                ["requiresManualReview"] = requiresManualReview,
                ["failureCategory"] = arrayFailureCategory,
                ["failureReason"] = arrayFailureReasonOut,
                ["verdict"] = arrayVerdictOut,
                ["detectedPolarity"] = detectedArrayPolarity,
                ["polarityConfidence"] = Math.Round(arrayPolarityConf, 4),
                ["glareDetected"] = glareStations > 0,
                ["exposureAnomalyDetected"] = exposureAnomalyDetected,
                ["underexposedRatio"] = Math.Round(underexposedRatioAvg, 4),
                ["overexposedRatio"] = Math.Round(overexposedRatioAvg, 4),
                ["localDynamicRange"] = Math.Round(localDynamicRangeAvg, 2),
                ["exposureAnomalyReason"] = exposureAnomalyReasonOut,
                ["blurSigma"] = Math.Round(arrayBlurSigma, 4),
                ["limits"] = "No circular station layout; no interactive edge-score curve editor; pair selection matches measure.caliperWidth only."
            };
            cal.WriteTo(outputs, summary);
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
        }
        finally { owned?.Dispose(); }
    }

    private static List<double> ParseNumberList(string raw)
    {
        var values = new List<double>();
        if (string.IsNullOrWhiteSpace(raw)) return values;
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return values;
            foreach (var item in document.RootElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var value) && double.IsFinite(value)) values.Add(value);
        }
        catch (JsonException)
        {
            // Optional historical widths JSON: malformed input is ignored (empty history).
        }
        return values;
    }

    private static (int Start, int End)? FiniteSegmentAround(double[] profile, double idx1, double idx2)
    {
        var low = (int)Math.Floor(Math.Min(idx1, idx2));
        var high = (int)Math.Ceiling(Math.Max(idx1, idx2));
        if (low < 0 || high >= profile.Length || low >= high) return null;
        for (var index = low; index <= high; index++)
            if (!double.IsFinite(profile[index])) return null;
        var start = low;
        while (start > 0 && double.IsFinite(profile[start - 1])) start--;
        var end = high;
        while (end < profile.Length - 1 && double.IsFinite(profile[end + 1])) end++;
        return (start, end);
    }

    /// <summary>有效连续段数/最长段：ROI 空洞会切断剖面，给下游一个可复算的连续性证据。</summary>
    private static (int Segments, int Longest) ProfileSegments(double[] profile)
    {
        var segments = 0;
        var longest = 0;
        for (var index = 0; index < profile.Length;)
        {
            while (index < profile.Length && !double.IsFinite(profile[index])) index++;
            var start = index;
            while (index < profile.Length && double.IsFinite(profile[index])) index++;
            var length = index - start;
            if (length == 0) continue;
            segments++;
            longest = Math.Max(longest, length);
        }
        return (segments, longest);
    }

    private static double[]? DownsampleProfile(double[] profile, int cap)
    {
        if (profile.Length == 0) return [];
        if (profile.Length <= cap) return profile.ToArray();
        var step = (profile.Length - 1) / (double)(cap - 1);
        var samples = new double[cap];
        for (var i = 0; i < cap; i++)
        {
            var index = (int)Math.Round(i * step);
            samples[i] = profile[Math.Clamp(index, 0, profile.Length - 1)];
        }
        return samples;
    }

    private readonly record struct CaliperStation(
        int Index,
        bool Found,
        string Reason,
        double? Width,
        double? Strength,
        VisionPoint2D? Point1,
        VisionPoint2D? Point2,
        VisionPoint2D? Center,
        double? FirstAmplitude,
        double? SecondAmplitude,
        int SampleCount,
        int PairCount,
        int RejectedByWidth,
        bool ProfileClipped,
        VisionPoint2D? ProfileStart,
        VisionPoint2D? ProfileEnd,
        double? Spacing,
        double? DirectionX,
        double? DirectionY,
        int ValidSegmentCount,
        int LongestValidSegment,
        double[]? Profile,
        string EdgeModelUsed = "legacy",
        bool EdgeModelDegraded = false,
        double? Weight = null,
        double? RunnerUpWidthDelta = null)
    {
        public static CaliperStation Miss(int index, string reason, bool clipped = false, int sampleCount = 0, int candidatePairs = 0,
            double[]? profile = null, VisionPoint2D? profileStart = null, VisionPoint2D? profileEnd = null, double? spacing = null,
            double? directionX = null, double? directionY = null, int validSegmentCount = 0, int longestValidSegment = 0)
            => new(index, false, reason, null, null, null, null, null, null, null, sampleCount, 0, candidatePairs, clipped,
                profileStart, profileEnd, spacing, directionX, directionY, validSegmentCount, longestValidSegment, profile);

        public Dictionary<string, object?> ToJsonObject()
        {
            var map = new Dictionary<string, object?>
            {
                ["index"] = Index,
                ["found"] = Found,
                ["reason"] = Reason,
                ["sampleCount"] = SampleCount,
                ["pairCount"] = PairCount,
                ["rejectedByWidth"] = RejectedByWidth,
                ["profileClipped"] = ProfileClipped,
                ["validSampleRatio"] = SampleCount > 0 ? Round(LongestValidSegment / (double)SampleCount) : 0
            };
            // includeProfiles 之外的坐标契约也保留：只有灰度数组无法复原亚像素位置，也无法解释 ROI 空洞。
            if (ProfileStart is not null) map["profileStart"] = Point(ProfileStart.Value);
            if (ProfileEnd is not null) map["profileEnd"] = Point(ProfileEnd.Value);
            if (Spacing is not null) map["spacing"] = Round(Spacing.Value);
            if (DirectionX is not null && DirectionY is not null)
                map["profileDirection"] = new { x = Round(DirectionX.Value), y = Round(DirectionY.Value) };
            if (Profile is not null)
            {
                map["validSegmentCount"] = ValidSegmentCount;
                map["longestValidSegment"] = LongestValidSegment;
                map["profile"] = Profile.Select(Round).ToArray();
            }
            if (Width is not null) map["width"] = Round(Width.Value);
            if (Strength is not null) map["strength"] = Round(Strength.Value);
            if (Point1 is not null) map["point1"] = Point(Point1.Value);
            if (Point2 is not null) map["point2"] = Point(Point2.Value);
            if (Center is not null) map["center"] = Point(Center.Value);
            if (FirstAmplitude is not null) map["firstAmplitude"] = Round(FirstAmplitude.Value);
            if (SecondAmplitude is not null) map["secondAmplitude"] = Round(SecondAmplitude.Value);
            map["edgeModelUsed"] = EdgeModelUsed;
            map["edgeModelDegraded"] = EdgeModelDegraded;
            if (Weight is not null) map["weight"] = Round(Weight.Value);
            if (RunnerUpWidthDelta is not null) map["runnerUpWidthDelta"] = Round(RunnerUpWidthDelta.Value);
            return map;
        }

        private static double Round(double value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);
        private static object Point(VisionPoint2D p) => new { x = Round(p.X), y = Round(p.Y) };
    }
}
