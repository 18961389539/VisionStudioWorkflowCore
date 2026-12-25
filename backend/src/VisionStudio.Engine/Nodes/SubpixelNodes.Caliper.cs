using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 5B-1 · feature.edgeSubpixel：沿搜索线做亚像素边缘定位。
/// 输出 found / point / strength / fitError / sampleCount / searchLine；
/// 未找到超过对比度阈值的边缘时 found=false（summary.reason 说明原因），不抛异常。
/// </summary>
public sealed class EdgeSubpixelNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "feature.edgeSubpixel";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => MeasurementDefinitionValidation.SearchLine(node, catalog, connectedInputs);


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => CaliperNode.ExecuteShared(context, node, cancellationToken, "minContrast", 8, "parabolic");
}

/// <summary>
/// 5B-2 · measure.caliperLine：卡尺找线——沿搜索线定位最强（或指定方向）边缘，
/// 输出过边缘点且垂直于搜索方向的直线（搜索线横穿边缘时即工件边缘本身）。
/// </summary>
public sealed class CaliperLineNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.caliperLine";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        MeasurementDefinitionValidation.SearchLine(node, catalog, connectedInputs);
        MeasurementDefinitionValidation.CaliperSamples(node, catalog, 3);
    }


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var sourceImage = context.RequireImage("image");
        if (sourceImage.Mat.Empty())
            throw new InvalidOperationException("Caliper line measurement requires a non-empty image.");

        var search = SubpixelEdgeCore.ResolveSearchLine(context, node);
        var common = CaliperSamplingSettings.Resolve(node, "direction", defaultSampleWidth: 5, defaultCaliperCount: 9, maxCaliperCount: 101);
        var sampleWidth = common.SampleWidth;
        var minContrast = common.MinContrast;
        var polarity = common.Polarity;
        var direction = common.Direction;
        var refine = SubpixelEdgeCore.ChoiceParameter(node, "refine", "parabolic", "parabolic", "none", "esf", "centroid", "gaussian", "sigmoid", "adaptive", "auto");
        var sigma = common.Sigma;
        var edgeLength = Math.Clamp(SubpixelEdgeCore.RequireFiniteParameter(node, "edgeLength", 0), 0, 10000);
        var caliperCount = common.CaliperCount;
        var minValidCalipers = common.MinValidCalipers;
        var maxFitOutliers = common.MaxFitOutliers;
        var fitOutlierThreshold = common.FitOutlierThreshold;
        var maxFitError = common.MaxFitError;
        var acceptanceMetric = SubpixelEdgeCore.ChoiceParameter(node, "acceptanceMetric", "all", "all", "robust");
        var minAxialCoverageRatio = SubpixelEdgeCore.RequireFiniteParameter(node, "minAxialCoverageRatio", 0);
        if (minAxialCoverageRatio is < 0 or > 1)
            throw new InvalidOperationException("measure.caliperLine minAxialCoverageRatio must be within 0..1 (0 disables).");
        var extrapolatePx = SubpixelEdgeCore.RequireFiniteParameter(node, "extrapolatePx", 0);
        if (extrapolatePx is < 0 or > 100000)
            throw new InvalidOperationException("measure.caliperLine extrapolatePx must be within 0..100000 (0 disables).");
        var suppressGlare = node.GetBool("suppressGlare", true);
        var blurCompensation = node.GetBool("blurCompensation", true);
        var confidenceLevel = SubpixelEdgeCore.RequireFiniteParameter(node, "confidenceLevel", 0.95);
        if (confidenceLevel is <= 0 or >= 1)
            throw new InvalidOperationException("measure.caliperLine confidenceLevel must be within (0, 1).");
        var cal = CaliperCalibrationContext.Resolve(context, node, Type);
        var roi = ContourNodesHelper.ResolveRoi(context, node);

        Mat? mask = null;
        try
        {
            if (roi is not null)
                mask = roi.BuildMaskForMeasurement(sourceImage.Mat.Size(), cancellationToken);
            var gray = PreprocessImageHelpers.ToGrayFloat32(sourceImage.Mat, out var autoGray, out var owned);
            try
            {
                var (start, end, baseClamped, baseIntersects) = SubpixelEdgeCore.ClampLine(search.Start, search.End, gray.Cols, gray.Rows);
                var length = MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y);
                if (length < 2)
                    throw new InvalidOperationException("The search line is too short (minimum 2 px).");
                var span = edgeLength > 0 ? edgeLength : length;
                var tangentX = -(search.End.Y - search.Start.Y) / length;
                var tangentY = (search.End.X - search.Start.X) / length;
                var points = new List<VisionPoint2D>(caliperCount);
                var pointStations = new List<int>(caliperCount);
                var strengths = new List<double>(caliperCount);
                var stationAssessments = new List<SubpixelEdgeRefinement.EdgeAssessment>(caliperCount);
                var glareStations = 0;
                var maxSaturatedRatio = 0d;
                var exposureAnomalyStations = 0;
                var severeExposureStations = 0;
                var underexposureStations = 0;
                var overexposureStations = 0;
                var exposureAnomalyReason = "ok";
                var worstExposureRank = 0;
                var blurCompensatedStations = 0;
                var totalCandidates = 0;
                var risingVotes = 0;
                var fallingVotes = 0;
                var polarityConfSum = 0d;
                var polarityVoteCount = 0;
                // 逐卡尺有界诊断：状态/强度/拟合误差/裁剪长度/候选数，局部遮挡可定位。
                const int maxStationDiagnostics = 256;
                var stationDiagnostics = new List<object>(Math.Min(caliperCount, maxStationDiagnostics));
                void RecordStation(int index, string status, double profileLength, bool clipped,
                    double? strength = null, double? fitError = null, int candidateCount = 0)
                {
                    if (stationDiagnostics.Count >= maxStationDiagnostics) return;
                    stationDiagnostics.Add(new { index, status, profileLength, clipped, strength, fitError, candidateCount });
                }
                var failures = 0;
                var outsideImage = 0;
                var shortAfterClip = 0;
                var profilesWithoutFiniteSamples = 0;
                var profilesWithInsufficientContiguousSamples = 0;
                var profilesClipped = 0;
                var anyProfileClipped = false;
                var overlays = new List<VisionOverlay>();
                if (baseIntersects)
                    overlays.Add(new("caliper-line-search", VisionOverlayType.Line, X: start.X, Y: start.Y, X2: end.X, Y2: end.Y, Stroke: "#597ef7", StrokeWidth: 1.5));
                for (var i = 0; i < caliperCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var offset = caliperCount == 1 ? 0 : (i / (double)(caliperCount - 1) - 0.5) * span;
                    var offsetX = tangentX * offset;
                    var offsetY = tangentY * offset;
                    var requestedStart = new VisionPoint2D(search.Start.X + offsetX, search.Start.Y + offsetY);
                    var requestedEnd = new VisionPoint2D(search.End.X + offsetX, search.End.Y + offsetY);
                    if (SubpixelEdgeCore.SegmentBoundsOutsideImage(requestedStart, requestedEnd, gray.Cols, gray.Rows))
                    { failures++; outsideImage++; RecordStation(i, "search-region-outside-image", 0, false); continue; }
                    var (profileStart, profileEnd, profileClamped, profileIntersects) =
                        SubpixelEdgeCore.ClampLine(requestedStart, requestedEnd, gray.Cols, gray.Rows, 10_005_000);
                    if (profileClamped) { profilesClipped++; anyProfileClipped = true; }
                    if (!profileIntersects) { failures++; outsideImage++; RecordStation(i, "search-region-outside-image", 0, profileClamped); continue; }
                    var profileLength = MeasurementMath.Hypot(profileEnd.X - profileStart.X, profileEnd.Y - profileStart.Y);
                    if (profileLength < 2)
                    { failures++; shortAfterClip++; RecordStation(i, "clipped-too-short", profileLength, profileClamped); continue; }
                    overlays.Add(new($"caliper-line-profile-{i}", VisionOverlayType.Line,
                        X: profileStart.X, Y: profileStart.Y, X2: profileEnd.X, Y2: profileEnd.Y,
                        Stroke: "#91d5ff", StrokeWidth: 0.8));
                    var rawProfile = SubpixelEdgeCore.SampleProfile(gray, mask, profileStart, profileEnd, sampleWidth, out _, out var lineSpacing, cancellationToken);
                    var exposure = SubpixelEdgeRefinement.AnalyzeLocalExposure(rawProfile);
                    if (exposure.HasExposureAnomaly)
                    {
                        exposureAnomalyStations++;
                        if (exposure.SevereExposureAnomaly) severeExposureStations++;
                        if (exposure.HasUnderexposure) underexposureStations++;
                        if (exposure.HasOverexposure) overexposureStations++;
                        var rank = (exposure.SevereExposureAnomaly ? 10 : 0)
                            + (exposure.AnomalyReason == "over-and-underexposed" ? 4
                                : exposure.AnomalyReason is "overexposed-glare" or "underexposed-dark" ? 3 : 1);
                        if (rank > worstExposureRank)
                        {
                            worstExposureRank = rank;
                            exposureAnomalyReason = exposure.AnomalyReason;
                        }
                    }
                    var glare = suppressGlare
                        ? SubpixelEdgeRefinement.SuppressGlare(rawProfile)
                        : new SubpixelEdgeRefinement.GlareAnalysisResult(rawProfile, false, false, 0, 0, new bool[rawProfile.Length]);
                    if (glare.HasGlare) glareStations++;
                    maxSaturatedRatio = Math.Max(maxSaturatedRatio, glare.SaturatedRatio);
                    var profile = glare.SuppressedProfile;
                    var autoPol = SubpixelEdgeRefinement.DetectPolarity(profile, minContrast);
                    if (autoPol.Polarity == "rising") { risingVotes++; polarityConfSum += autoPol.Confidence; polarityVoteCount++; }
                    else if (autoPol.Polarity == "falling") { fallingVotes++; polarityConfSum += autoPol.Confidence; polarityVoteCount++; }
                    var effectivePol = polarity == "auto" ? (autoPol.Polarity == "none" ? "any" : autoPol.Polarity) : polarity;

                    var stationCandidates = new List<CaliperEdgeCandidate>();
                    var edge = SubpixelEdgeCore.FindEdge(profile, lineSpacing, effectivePol, minContrast, direction, refine, sigma, cancellationToken, stationCandidates);
                    totalCandidates += stationCandidates.Count;
                    if (!edge.Found)
                    {
                        failures++;
                        if (edge.Reason == "profile-has-no-finite-samples") profilesWithoutFiniteSamples++;
                        if (edge.Reason == "profile-has-insufficient-contiguous-samples") profilesWithInsufficientContiguousSamples++;
                        RecordStation(i, edge.Reason, profileLength, profileClamped, candidateCount: stationCandidates.Count);
                        continue;
                    }
                    if (blurCompensation && lineSpacing > 0 && refine != "none")
                    {
                        var blurComp = SubpixelEdgeRefinement.CompensateBlur(profile, edge.Position / lineSpacing, lineSpacing);
                        if (blurComp.Compensated)
                        {
                            edge = edge with { Position = blurComp.CompensatedPositionIndex * lineSpacing };
                            blurCompensatedStations++;
                        }
                    }
                    var stationAssess = SubpixelEdgeRefinement.AssessEdge(
                        rawProfile, edge.Position / lineSpacing, edge.Strength, lineSpacing,
                        edge.FitError, glare: glare, minContrast: minContrast, exposure: exposure);
                    stationAssessments.Add(stationAssess);
                    points.Add(SubpixelEdgeCore.Locate(profileStart, profileEnd, edge.Position));
                    pointStations.Add(i);
                    strengths.Add(edge.Strength);
                    RecordStation(i, "ok", profileLength, profileClamped, edge.Strength,
                        double.IsFinite(edge.FitError) && edge.FitError >= 0 ? edge.FitError : null, stationCandidates.Count);
                }
                var fit = FitCaliperLine(points, maxFitOutliers, fitOutlierThreshold);
                var fitSpan = fit?.Line.Length ?? 0;
                var lineSpan = fitSpan + 2 * extrapolatePx;
                var angleUncertaintyDeg = FitAngleUncertaintyDeg(fit, points);
                var allResiduals = fit is not null ? LineResiduals(Enumerable.Range(0, points.Count).ToArray(), points, fit.Line) : [];
                var allRms = allResiduals.Length > 0 ? Math.Sqrt(allResiduals.Sum(r => r * r) / allResiduals.Length) : (double?)null;
                var allMax = allResiduals.Length > 0 ? allResiduals.Max() : (double?)null;
                var acceptanceError = acceptanceMetric == "all" ? allMax : fit?.Error;
                var fitErrorExceedsLimit = acceptanceError is not null && maxFitError > 0 && acceptanceError > maxFitError;

                // 数量够不代表空间覆盖够：3 个聚在一起的站点也能拟合出一条直线。
                var usedStations = fit is not null ? fit.UsedIndices.Select(index => pointStations[index]).ToArray() : [];
                var axialSpanUsed = 0d;
                var axialCoverageRatio = 1d;
                if (caliperCount >= 2 && usedStations.Length > 0)
                {
                    var offsets = usedStations.Select(station => (station / (double)(caliperCount - 1) - 0.5) * span).ToArray();
                    axialSpanUsed = offsets.Max() - offsets.Min();
                    axialCoverageRatio = span > 1e-12 ? Math.Clamp(axialSpanUsed / span, 0, 1) : 0;
                }
                var axialCoverageOk = minAxialCoverageRatio <= 0 || axialCoverageRatio >= minAxialCoverageRatio - 1e-9;
                var geometryFound = fit is not null && fit.UsedIndices.Length >= minValidCalipers && !fitErrorExceedsLimit;
                var found = geometryFound && axialCoverageOk;
                var reportedSearchLine = baseIntersects ? new VisionLine2D(start, end) : search;

                var convertedFitSpan = found && fit is not null
                    ? cal.MeasureDistance(fit.Line.Start, fit.Line.End)
                    : cal.ConvertLength(fitSpan);
                var convertedLineSpan = convertedFitSpan + cal.ConvertLength(2 * extrapolatePx);
                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(sourceImage.CloneOwned()),
                    ["found"] = VisionValue.Boolean(found),
                    ["searchLine"] = VisionValue.Line(reportedSearchLine),
                    ["sampleCount"] = VisionValue.Integer(fit?.UsedIndices.Length ?? points.Count),
                    ["ignoredCount"] = VisionValue.Integer(fit?.IgnoredIndices.Length ?? 0),
                    ["acceptanceMetric"] = VisionValue.String(acceptanceMetric),
                    ["axialSpanUsed"] = VisionValue.Double(axialSpanUsed),
                    ["axialCoverageRatio"] = VisionValue.Double(axialCoverageRatio),
                    ["minAxialCoverageRatio"] = VisionValue.Double(minAxialCoverageRatio),
                    // 拟合线只覆盖保留点的投影范围：把请求跨度和实际跨度分开，避免下游把外推段当真实量测。
                    ["requestedSpan"] = VisionValue.Double(span),
                    ["fitSpan"] = VisionValue.Double(found ? convertedFitSpan : fitSpan),
                    ["lineSpan"] = VisionValue.Double(found ? convertedLineSpan : lineSpan),
                    ["extrapolatePx"] = VisionValue.Double(extrapolatePx),
                    ["caliperDiagnosticsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(stationDiagnostics)),
                    ["caliperDiagnosticsTruncated"] = VisionValue.Boolean(caliperCount > stationDiagnostics.Count),
                    ["angleUncertaintyAvailable"] = VisionValue.Boolean(angleUncertaintyDeg is not null),
                    ["angleUncertaintyKind"] = VisionValue.String("conditional-standard-error; degenerate support returns null")
                };
                if (angleUncertaintyDeg is { } uncertainty) outputs["angleUncertaintyDeg"] = VisionValue.Double(uncertainty);

                if (fit is not null)
                {
                    var usedPoints = fit.UsedIndices.Select(index => points[index]).ToArray();
                    var usedStrengths = fit.UsedIndices.Select(index => strengths[index]).ToArray();
                    // Keep the computed fit-quality metric available for downstream diagnostics
                    // even when the acceptance gate rejects the geometry.
                    var reportedFitError = found ? cal.ConvertLength(fit.Error) : fit.Error;
                    outputs["fitError"] = VisionValue.Double(reportedFitError);
                    outputs["allRms"] = VisionValue.Double(allRms!.Value);
                    outputs["allMaxResidual"] = VisionValue.Double(allMax!.Value);
                    outputs["robustRms"] = VisionValue.Double(fit.Error);
                    outputs["robustMaxResidual"] = VisionValue.Double(LineResiduals(fit.UsedIndices, points, fit.Line).Max());
                    outputs["ignoredStationsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(fit.IgnoredIndices.Select(index => pointStations[index])));
                    if (found)
                    {
                        outputs["value"] = VisionValue.Double(convertedLineSpan);
                        outputs["point"] = VisionValue.Point(fit.Point);
                        outputs["line"] = VisionValue.Line(fit.Line);
                        outputs["strength"] = VisionValue.Double(usedStrengths.Average());
                        if (extrapolatePx > 0)
                        {
                            var ux = (fit.Line.End.X - fit.Line.Start.X) / fit.Line.Length;
                            var uy = (fit.Line.End.Y - fit.Line.Start.Y) / fit.Line.Length;
                            var extended = new VisionLine2D(
                                new(fit.Line.Start.X - ux * extrapolatePx, fit.Line.Start.Y - uy * extrapolatePx),
                                new(fit.Line.End.X + ux * extrapolatePx, fit.Line.End.Y + uy * extrapolatePx));
                            outputs["extrapolatedLine"] = VisionValue.Line(extended);
                            overlays.Add(new VisionOverlay("caliper-line-extrapolated", VisionOverlayType.Line,
                                Label: $"extrapolated ±{extrapolatePx:0.##} px",
                                X: extended.Start.X, Y: extended.Start.Y, X2: extended.End.X, Y2: extended.End.Y,
                                Stroke: "#faad14", StrokeWidth: 1.5));
                        }
                    }
                    overlays.AddRange(usedPoints.Select((point, index) => new VisionOverlay(
                        $"caliper-line-fit-point-{index}", VisionOverlayType.Point, X: point.X, Y: point.Y, Stroke: "#52c41a", StrokeWidth: 2.5)));
                    overlays.AddRange(fit.IgnoredIndices.Select((index, ignoredIndex) => new VisionOverlay(
                        $"caliper-line-ignored-point-{ignoredIndex}", VisionOverlayType.Point, X: points[index].X, Y: points[index].Y, Stroke: "#fa541c", StrokeWidth: 3)));
                    overlays.Add(new VisionOverlay("caliper-line-edge", VisionOverlayType.Line,
                        Label: $"N={usedPoints.Length} RMS={fit.Error:0.###}",
                        X: fit.Line.Start.X, Y: fit.Line.Start.Y, X2: fit.Line.End.X, Y2: fit.Line.End.Y,
                        Stroke: "#f5222d", StrokeWidth: 2.5));
                    overlays.Add(new VisionOverlay("caliper-line-point", VisionOverlayType.Point, X: fit.Point.X, Y: fit.Point.Y, Stroke: "#f5222d", StrokeWidth: 3));
                }
                else
                {
                    outputs["ignoredCount"] = VisionValue.Integer(0);
                    overlays.AddRange(points.Select((point, index) => new VisionOverlay(
                        $"caliper-line-candidate-point-{index}", VisionOverlayType.Point,
                        X: point.X, Y: point.Y, Stroke: "#faad14", StrokeWidth: 2.5)));
                }

                var reason = found ? "ok"
                    : geometryFound && !axialCoverageOk ? "insufficient-axial-coverage"
                    : points.Count > 0 && points.Count < 3 ? "too-few-edge-points"
                    : points.Count >= 3 && (points.Count < minValidCalipers
                        || fit is not null && fit.UsedIndices.Length < minValidCalipers) ? "insufficient-valid-calipers"
                    : fitErrorExceedsLimit ? "fit-error-exceeds-tolerance"
                    : points.Count > 0 ? "degenerate-line-fit"
                    : outsideImage == caliperCount ? "search-region-outside-image"
                    : outsideImage + shortAfterClip == caliperCount && shortAfterClip > 0 ? "search-region-clipped-too-short"
                    : profilesWithoutFiniteSamples == caliperCount - outsideImage - shortAfterClip && profilesWithoutFiniteSamples > 0
                        ? "profile-has-no-finite-samples"
                    : profilesWithoutFiniteSamples + profilesWithInsufficientContiguousSamples == caliperCount - outsideImage - shortAfterClip
                        && profilesWithInsufficientContiguousSamples > 0 ? "profile-has-insufficient-contiguous-samples"
                    : "no-edge-above-threshold";

                var usedAssessments = fit is not null
                    ? fit.UsedIndices.Select(idx => stationAssessments[idx]).ToArray()
                    : stationAssessments.ToArray();
                var meanEdgeQuality = usedAssessments.Length > 0 ? usedAssessments.Average(a => a.QualityScore) : 0.0;
                var minEdgeQuality = usedAssessments.Length > 0 ? usedAssessments.Min(a => a.QualityScore) : 0.0;
                var meanConfidence = usedAssessments.Length > 0 ? usedAssessments.Average(a => a.Confidence) : 0.0;
                var meanBlurSigma = usedAssessments.Length > 0 ? usedAssessments.Average(a => a.BlurSigma) : 0.0;
                var glareContaminatedCount = usedAssessments.Count(a => a.GlareContaminated);
                var blurExcessiveCount = usedAssessments.Count(a => a.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive);
                var lowContrastCount = usedAssessments.Count(a => a.FailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast);
                var inlierRatio = points.Count > 0 && fit is not null ? fit.UsedIndices.Length / (double)points.Count : (found ? 1.0 : 0.0);
                var lineConfidence = found
                    ? Math.Clamp(meanConfidence * Math.Clamp(inlierRatio, 0.2, 1.0) * Math.Clamp(axialCoverageRatio, 0.3, 1.0), 0, 1)
                    : 0.0;
                var lineQualityScore = found
                    ? Math.Clamp(meanEdgeQuality * Math.Clamp(inlierRatio, 0.2, 1.0), 0, 1)
                    : 0.0;
                var edgeStrengthScore = found && usedAssessments.Length > 0
                    ? Math.Clamp(minEdgeQuality, 0, 1)
                    : 0.0;
                var candidateCountOut = totalCandidates > 0 ? totalCandidates : points.Count;
                var selectedCandidateOut = found && fit is not null && fit.UsedIndices.Length > 0
                    ? pointStations[fit.UsedIndices.MaxBy(idx => Math.Abs(strengths[idx]))] + 1
                    : 0;

                string lineFailureCategory;
                string lineFailureReason;
                if (!found)
                {
                    if (glareStations > 0 && maxSaturatedRatio >= 0.25)
                    {
                        lineFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare;
                        lineFailureReason = "overexposed-glare";
                    }
                    else if (severeExposureStations > 0 && underexposureStations > overexposureStations)
                    {
                        lineFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark;
                        lineFailureReason = "underexposed-dark";
                    }
                    else if (fitErrorExceedsLimit || (fit is not null && fit.IgnoredIndices.Length > maxFitOutliers))
                    {
                        lineFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.FitOutlierExceeded;
                        lineFailureReason = fitErrorExceedsLimit ? "fit-error-exceeded" : reason;
                    }
                    else if (points.Count > 0 && (points.Count < minValidCalipers || !axialCoverageOk || points.Count < 3 || (fit is not null && fit.UsedIndices.Length < minValidCalipers)))
                    {
                        lineFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.InsufficientValidCalipers;
                        lineFailureReason = "insufficient-valid-calipers";
                    }
                    else
                    {
                        lineFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.NoEdgeFound;
                        lineFailureReason = reason;
                    }
                }
                else if (glareContaminatedCount > usedAssessments.Length / 2)
                {
                    lineFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare;
                    lineFailureReason = lineFailureCategory;
                }
                else if (blurExcessiveCount > usedAssessments.Length / 2)
                {
                    lineFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive;
                    lineFailureReason = lineFailureCategory;
                }
                else if (lowContrastCount > usedAssessments.Length / 2 || lineQualityScore < 0.45 || lineConfidence < 0.50)
                {
                    lineFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast;
                    lineFailureReason = lineFailureCategory;
                }
                else
                {
                    lineFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.None;
                    lineFailureReason = "ok";
                }

                var qualityPassed = found && lineFailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.None;
                var requiresManualReview = !found || !qualityPassed;
                var detectedLinePolarity = risingVotes == 0 && fallingVotes == 0
                    ? "none"
                    : risingVotes >= fallingVotes ? "rising" : "falling";
                var linePolarityConf = polarityVoteCount > 0 ? polarityConfSum / polarityVoteCount : 0.0;

                if (!found)
                    outputs.Remove("value");
                outputs["edgeQuality"] = VisionValue.Double(lineQualityScore);
                outputs["edgeStrength"] = VisionValue.Double(edgeStrengthScore);
                outputs["qualityScore"] = VisionValue.Double(lineQualityScore);
                outputs["confidence"] = VisionValue.Double(lineConfidence);
                outputs["qualityPassed"] = VisionValue.Boolean(qualityPassed);
                outputs["requiresManualReview"] = VisionValue.Boolean(requiresManualReview);
                outputs["failureCategory"] = VisionValue.String(lineFailureCategory);
                outputs["failureReason"] = VisionValue.String(lineFailureReason);
                outputs["verdict"] = VisionValue.String(qualityPassed ? "Pass" : (found ? "Uncertain" : "Skipped"));
                outputs["detectedPolarity"] = VisionValue.String(detectedLinePolarity);
                outputs["polarityConfidence"] = VisionValue.Double(linePolarityConf);
                outputs["glareDetected"] = VisionValue.Boolean(glareStations > 0);
                outputs["exposureAnomalyDetected"] = VisionValue.Boolean(exposureAnomalyStations > 0);
                outputs["exposureAnomalyStations"] = VisionValue.Integer(exposureAnomalyStations);
                outputs["exposureAnomalyReason"] = VisionValue.String(exposureAnomalyReason);
                outputs["blurCompensated"] = VisionValue.Boolean(blurCompensatedStations > 0);
                outputs["blurSigma"] = VisionValue.Double(meanBlurSigma);
                outputs["candidateCount"] = VisionValue.Integer(candidateCountOut);
                outputs["selectedCandidate"] = VisionValue.Integer(selectedCandidateOut);

                double? lineUncertainty = null;
                double? lineCiLow = null;
                double? lineCiHigh = null;
                if (found && usedAssessments.Length > 0)
                {
                    var uPx = Math.Sqrt(usedAssessments.Sum(a => a.PositionUncertaintyPx * a.PositionUncertaintyPx) / usedAssessments.Length
                        + (fit is not null ? fit.Error * fit.Error / Math.Max(1, usedAssessments.Length) : 0));
                    var u = cal.ConvertLength(uPx);
                    lineUncertainty = u;
                    var ci = VisionStudio.Algorithms.OpenCv.Measurement.UncertaintyPropagator.ComputeConfidenceInterval(convertedLineSpan, u, confidenceLevel);
                    lineCiLow = ci.Lower;
                    lineCiHigh = ci.Upper;
                    outputs["uncertainty"] = VisionValue.Double(u);
                    outputs["confidenceIntervalLower"] = VisionValue.Double(ci.Lower);
                    outputs["confidenceIntervalUpper"] = VisionValue.Double(ci.Upper);
                    outputs["confidenceLevel"] = VisionValue.Double(ci.Level);
                }

                var summary = new Dictionary<string, object?>
                {
                    ["found"] = found,
                    ["reason"] = reason,
                    ["value"] = found ? Math.Round(convertedLineSpan, 6) : null,
                    ["edgeX"] = fit is not null ? Math.Round(fit.Point.X, 3) : null,
                    ["edgeY"] = fit is not null ? Math.Round(fit.Point.Y, 3) : null,
                    ["strength"] = fit is not null ? Math.Round(fit.UsedIndices.Select(index => strengths[index]).Average(), 3) : null,
                    ["fitError"] = fit is not null ? Math.Round(found ? cal.ConvertLength(fit.Error) : fit.Error, 4) : null,
                    ["sampleCount"] = fit?.UsedIndices.Length ?? points.Count,
                    ["fitPoints"] = fit?.UsedIndices.Length ?? 0,
                    ["ignoredByFit"] = fit?.IgnoredIndices.Length ?? 0,
                    ["caliperCount"] = caliperCount,
                    ["candidateCount"] = candidateCountOut,
                    ["selectedCandidate"] = selectedCandidateOut,
                    ["minContrast"] = minContrast,
                    ["edgeLength"] = edgeLength,
                    ["effectiveCaliperSpan"] = span,
                    ["requestedSpan"] = span,
                    ["fitSpan"] = found ? convertedFitSpan : fitSpan,
                    ["lineSpan"] = found ? convertedLineSpan : lineSpan,
                    ["extrapolatePx"] = extrapolatePx,
                    ["angleUncertaintyDeg"] = angleUncertaintyDeg,
                    ["angleUncertaintyAvailable"] = angleUncertaintyDeg is not null,
                    ["angleUncertaintyKind"] = "conditional-standard-error; degenerate support returns null",
                    ["caliperDiagnosticsJson"] = System.Text.Json.JsonSerializer.Serialize(stationDiagnostics),
                    ["caliperDiagnosticsTruncated"] = caliperCount > stationDiagnostics.Count,
                    ["rejectedCalipers"] = failures,
                    ["maxFitOutliers"] = maxFitOutliers,
                    ["fitOutlierThreshold"] = fitOutlierThreshold,
                    ["maxFitError"] = maxFitError,
                    ["acceptanceMetric"] = acceptanceMetric,
                    ["axialSpanUsed"] = Math.Round(axialSpanUsed, 4),
                    ["axialCoverageRatio"] = Math.Round(axialCoverageRatio, 4),
                    ["minAxialCoverageRatio"] = minAxialCoverageRatio,
                    ["allRms"] = allRms, ["allMaxResidual"] = allMax,
                    ["robustRms"] = fit?.Error,
                    ["robustMaxResidual"] = fit is not null ? LineResiduals(fit.UsedIndices, points, fit.Line).Max() : null,
                    ["minValidCalipers"] = minValidCalipers,
                    ["sampleWidth"] = sampleWidth,
                    ["polarity"] = polarity,
                    ["direction"] = direction,
                    ["refine"] = refine,
                    ["sigma"] = sigma,
                    ["lineClampedToImage"] = baseClamped || anyProfileClipped,
                    ["profilesIntersectingImage"] = caliperCount - outsideImage,
                    ["profilesOutsideImage"] = outsideImage,
                    ["profilesClippedToImage"] = profilesClipped,
                    ["profilesTooShortAfterClip"] = shortAfterClip,
                    ["profilesWithoutFiniteSamples"] = profilesWithoutFiniteSamples,
                    ["profilesWithInsufficientContiguousSamples"] = profilesWithInsufficientContiguousSamples,
                    ["autoGray"] = autoGray,
                    ["roi"] = roi?.Type.ToString() ?? "FullImage",
                    ["edgeStrength"] = Math.Round(edgeStrengthScore, 4),
                    ["qualityScore"] = Math.Round(lineQualityScore, 4),
                    ["confidence"] = Math.Round(lineConfidence, 4),
                    ["uncertainty"] = lineUncertainty is { } lu ? Math.Round(lu, 6) : null,
                    ["confidenceLevel"] = lineUncertainty is not null ? confidenceLevel : null,
                    ["confidenceIntervalLower"] = lineCiLow,
                    ["confidenceIntervalUpper"] = lineCiHigh,
                    ["qualityPassed"] = qualityPassed,
                    ["requiresManualReview"] = requiresManualReview,
                    ["failureCategory"] = lineFailureCategory,
                    ["failureReason"] = lineFailureReason,
                    ["verdict"] = qualityPassed ? "Pass" : (found ? "Uncertain" : "Skipped"),
                    ["detectedPolarity"] = detectedLinePolarity,
                    ["polarityConfidence"] = Math.Round(linePolarityConf, 4),
                    ["glareDetected"] = glareStations > 0,
                    ["exposureAnomalyDetected"] = exposureAnomalyStations > 0,
                    ["exposureAnomalyStations"] = exposureAnomalyStations,
                    ["exposureAnomalyReason"] = exposureAnomalyReason,
                    ["blurCompensated"] = blurCompensatedStations > 0,
                    ["blurSigma"] = Math.Round(meanBlurSigma, 4)
                };
                cal.WriteTo(outputs, summary);

                return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
            }
            finally
            {
                owned?.Dispose();
            }
        }
        finally
        {
            mask?.Dispose();
        }
    }

    /// <summary>斜率标准误 → 角度不确定度（度）。支撑点过少或跨度退化时返回 null，而不是伪造 0。</summary>
    private static double? FitAngleUncertaintyDeg(CaliperLineFitResult? fit, IReadOnlyList<VisionPoint2D> points)
    {
        if (fit is null || fit.UsedIndices.Length < 3 || fit.Line.Length < 1e-9) return null;
        var used = fit.UsedIndices.Select(index => points[index]).ToArray();
        var ux = (fit.Line.End.X - fit.Line.Start.X) / fit.Line.Length;
        var uy = (fit.Line.End.Y - fit.Line.Start.Y) / fit.Line.Length;
        var cx = used.Average(point => point.X);
        var cy = used.Average(point => point.Y);
        var positions = used.Select(point => (point.X - cx) * ux + (point.Y - cy) * uy).ToArray();
        var mean = positions.Average();
        var sxx = positions.Sum(value => (value - mean) * (value - mean));
        var dof = used.Length - 2;
        if (dof <= 0 || sxx <= 1e-12) return null;
        var residuals = LineResiduals(fit.UsedIndices, points, fit.Line);
        var standardError = Math.Sqrt(residuals.Sum(value => value * value) / dof / sxx);
        return double.IsFinite(standardError) ? Math.Atan(standardError) * 180 / Math.PI : null;
    }

    private sealed record CaliperLineFitResult(VisionPoint2D Point, VisionLine2D Line, double Error, int[] UsedIndices, int[] IgnoredIndices);

    private static CaliperLineFitResult? FitCaliperLine(IReadOnlyList<VisionPoint2D> points, int maxOutliers, double threshold)
    {
        var robust = CaliperAdvancedMath.FitLineRansacHuber(points, threshold, maxOutliers: maxOutliers);
        return robust is null ? null
            : new(robust.Center, robust.Line, robust.Rmse, robust.UsedIndices, robust.IgnoredIndices);
    }

    private static (VisionPoint2D Point, VisionLine2D Line, double Error)? FitCaliperLineCore(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count < 3) return null;
        var cx = points.Average(p => p.X);
        var cy = points.Average(p => p.Y);
        var xx = points.Sum(p => (p.X - cx) * (p.X - cx));
        var yy = points.Sum(p => (p.Y - cy) * (p.Y - cy));
        if (xx + yy < 1e-8) return null;
        var fitted = JLVisionPointFitting.Line(points.ToArray());
        var ux = (fitted.End.X - fitted.Start.X) / fitted.Length;
        var uy = (fitted.End.Y - fitted.Start.Y) / fitted.Length;
        var nx = -uy;
        var ny = ux;
        var residuals = points.Select(p => (p.X - cx) * nx + (p.Y - cy) * ny).ToArray();
        var error = Math.Sqrt(residuals.Sum(r => r * r) / residuals.Length);
        var half = (points.Max(p => (p.X - cx) * ux + (p.Y - cy) * uy) - points.Min(p => (p.X - cx) * ux + (p.Y - cy) * uy)) / 2;
        if (!double.IsFinite(error) || half < 1e-4) return null;
        return (new VisionPoint2D(cx, cy), new VisionLine2D(new(cx - ux * half, cy - uy * half), new(cx + ux * half, cy + uy * half)), error);
    }

    private static double[] LineResiduals(IReadOnlyList<int> indices, IReadOnlyList<VisionPoint2D> points, VisionLine2D line)
    {
        var length = line.Length;
        if (length < 1e-9) return Enumerable.Repeat(double.PositiveInfinity, indices.Count).ToArray();
        var nx = -(line.End.Y - line.Start.Y) / length;
        var ny = (line.End.X - line.Start.X) / length;
        return indices.Select(index => Math.Abs((points[index].X - line.Start.X) * nx + (points[index].Y - line.Start.Y) * ny)).ToArray();
    }
}
