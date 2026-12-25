using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 5B-3 · measure.caliperCircle：卡尺找圆——沿一圈径向采样条带定位边缘，
/// 对有效边缘点做最小二乘圆拟合，输出圆/半径/圆度（半径极差）与拟合误差。
/// 有效边缘点少于 3 个时 found=false（退化拟合不抛异常，由 reason 说明）。
/// </summary>
public sealed class CaliperCircleNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.caliperCircle";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        var start = MeasurementDefinitionValidation.Number(node, catalog, "angleStartDeg");
        var end = MeasurementDefinitionValidation.Number(node, catalog, "angleEndDeg");
        if (ArcSpan(start, end).Span == 0)
            throw new InvalidOperationException(
                $"Node '{node.Id}' arc start and end angles are equal, producing only one radial caliper. Widen the arc angle range to fit a circle.");

        var angleStep = Math.Clamp(MeasurementDefinitionValidation.Number(node, catalog, "angleStepDeg"), 0.5, 45);
        var count = SamplingMode(node) == "count"
            ? MeasurementDefinitionValidation.Rounded(node, catalog, "caliperCount", 3, 361)
            : BuildAnglesByStep(start, end, angleStep, out _).Length;
        if (count < 3)
            throw new InvalidOperationException(
                $"Node '{node.Id}' arc and angleStepDeg generate only {count} radial caliper(s); circle fitting requires at least 3. " +
                "Widen the arc or reduce angleStepDeg.");

        var minimum = MeasurementDefinitionValidation.Rounded(node, catalog, "minValidCalipers", 3, 361);
        if (minimum > count)
            throw new InvalidOperationException(
                $"Node '{node.Id}' requires {minimum} valid calipers, but its arc and sampling settings generate only {count}. " +
                "Lower minValidCalipers, widen the arc, or increase sampling density.");
    }

    private static string SamplingMode(NodeDefinition node)
    {
        var requested = node.GetString("samplingMode", "").Trim().ToLowerInvariant();
        return requested switch
        {
            "count" or "step" => requested,
            // Existing workflows with only angleStepDeg retain their fixed-step spacing.
            "" => node.Parameters?.ContainsKey("angleStepDeg") == true ? "step" : "count",
            _ => throw new InvalidOperationException("Parameter 'samplingMode' must be one of [count, step].")
        };
    }


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var sourceImage = context.RequireImage("image");
        if (sourceImage.Mat.Empty())
            throw new InvalidOperationException("Caliper circle measurement requires a non-empty image.");
        // UInt16 的归一化必须与实际位深一致：10/12 bit 相机按满量程 1/257 压到 0..255 会让 minContrast 失去物理含义。
        var inputBitDepth = PreprocessImageHelpers.InputBitDepth(node, Type);

        // circle 输入端口（可来自 roi.transform 的动态圆）优先于参数。
        var center = new VisionPoint2D(node.GetDouble("centerX", 320), node.GetDouble("centerY", 240));
        var nominalRadius = node.GetDouble("radius", 100);
        if (context.TryGetValue("circle", out var circleValue))
        {
            var circle = circleValue.Require<VisionCircle>("circle");
            if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y) || !double.IsFinite(circle.Radius) || circle.Radius <= 0)
                throw new InvalidOperationException("The connected circle input must have a finite center and positive radius.");
            center = new VisionPoint2D(circle.X, circle.Y);
            nominalRadius = circle.Radius;
        }
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Y) || !double.IsFinite(nominalRadius) || nominalRadius <= 0)
            throw new InvalidOperationException("Caliper circle requires a finite center and a positive radius.");
        if (Math.Abs(center.X) > 10_000_000 || Math.Abs(center.Y) > 10_000_000 || nominalRadius > 10_000_000)
            throw new InvalidOperationException("Caliper circle coordinates and radius must be within 10000000 pixels.");

        var angleStart = SubpixelEdgeCore.RequireFiniteParameter(node, "angleStartDeg", -180);
        var angleEnd = SubpixelEdgeCore.RequireFiniteParameter(node, "angleEndDeg", 180);
        if (Math.Abs(angleEnd - angleStart) < 1e-9)
            throw new InvalidOperationException("Caliper circle start and end angles are equal, which creates a single radial caliper and cannot fit a circle. Increase the search arc angle range.");
        var fixture = MeasurementFixture.Resolve(context);
        if (fixture is not null)
        {
            center = fixture.Apply(center);
            // Arc angles use image axes (positive clockwise). Preserve the unwrapped span,
            // including a full 360-degree circle, when rotating both ends.
            var rotation = Math.Atan2(fixture.H10, fixture.H00) * 180 / Math.PI;
            angleStart += rotation;
            angleEnd += rotation;
        }
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Y)
            || Math.Abs(center.X) > 10_000_000 || Math.Abs(center.Y) > 10_000_000)
            throw new InvalidOperationException("Caliper circle center after coordinate correction must be finite and within +/-10000000 pixels.");
        var samplingMode = SamplingMode(node);
        var angleStep = Math.Clamp(SubpixelEdgeCore.RequireFiniteParameter(node, "angleStepDeg", 5), 0.5, 45);
        var common = CaliperSamplingSettings.Resolve(node, "searchDirection", defaultSampleWidth: 3, defaultCaliperCount: 72, maxCaliperCount: 361);
        var caliperCount = common.CaliperCount;
        var minValidCalipers = common.MinValidCalipers;
        var band = Math.Clamp(SubpixelEdgeCore.RequireFiniteParameter(node, "radialBand", 8), 1, 500);
        var minContrast = common.MinContrast;
        var polarity = common.Polarity;
        var searchDirection = common.Direction;
        var refine = SubpixelEdgeCore.ChoiceParameter(node, "refine", "parabolic", "parabolic", "none", "esf", "centroid", "gaussian", "sigmoid", "adaptive", "auto");
        var sampleWidth = common.SampleWidth;
        var sigma = common.Sigma;
        var suppressGlare = node.GetBool("suppressGlare", true);
        var blurCompensation = node.GetBool("blurCompensation", true);
        var confidenceLevel = SubpixelEdgeCore.RequireFiniteParameter(node, "confidenceLevel", 0.95);
        if (confidenceLevel is <= 0 or >= 1)
            throw new InvalidOperationException("measure.caliperCircle confidenceLevel must be within (0, 1).");
        var cal = CaliperCalibrationContext.Resolve(context, node, Type);
        var maxDeviation = Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, "maxRadiusDeviation", 0));
        // 偏心圆的圆心误差会让一侧边缘超出名义半径带；postfit 模式先拟合再判偏差，避免预筛把一侧全部削掉。
        var deviationFilterStage = SubpixelEdgeCore.ChoiceParameter(node, "deviationFilterStage", "prefit", "prefit", "postfit");
        var maxFitOutliers = common.MaxFitOutliers;
        var fitOutlierThreshold = common.FitOutlierThreshold;
        var fitRadiusTolerance = Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, "fitRadiusTolerance", 0));
        var maxFitError = common.MaxFitError;
        var acceptanceMetric = SubpixelEdgeCore.ChoiceParameter(node, "acceptanceMetric", "all", "all", "robust");
        var minCoverageDeg = SubpixelEdgeCore.RequireFiniteParameter(node, "minCoverageDeg", 0);
        var maxAngularGapDeg = SubpixelEdgeCore.RequireFiniteParameter(node, "maxAngularGapDeg", 0);
        if (minCoverageDeg is < 0 or > 360 || maxAngularGapDeg is < 0 or > 360)
            throw new InvalidOperationException("measure.caliperCircle minCoverageDeg/maxAngularGapDeg must be within 0..360 (0 disables each).");
        var innerRadius = Math.Max(0, nominalRadius - band);
        var outerRadius = nominalRadius + band;
        var roi = ContourNodesHelper.ResolveRoi(context, node);

        Mat? mask = null;
        try
        {
            if (roi is not null)
                mask = roi.BuildMaskForMeasurement(sourceImage.Mat.Size(), cancellationToken);
            var gray = PreprocessImageHelpers.ToGrayFloat32(sourceImage.Mat, out var autoGray, out var owned, inputBitDepth);
            // 记录源位深与归一化方式，让 minContrast（8-bit gray）在不同相机配置下可解释。
            var sourceDepth = sourceImage.Mat.Depth();
            var sourceBitDepth = sourceDepth == MatType.CV_8U ? 8 : sourceDepth == MatType.CV_16U ? 16 : 32;
            var grayScale = sourceDepth == MatType.CV_16U ? PreprocessImageHelpers.ByteScale(inputBitDepth) : 1d;
            var normalizationMode = sourceDepth == MatType.CV_8U ? "identity-8bit"
                : sourceDepth == MatType.CV_16U
                    ? inputBitDepth is { } bits ? $"uint16-{bits}bit-to-8bit" : "uint16-full-range-to-8bit"
                    : "numeric-saturate-to-8bit";
            try
            {
                var angles = samplingMode == "count"
                    ? BuildAnglesByCount(angleStart, angleEnd, caliperCount, out var effectiveStep)
                    : BuildAnglesByStep(angleStart, angleEnd, angleStep, out effectiveStep);
                var edgePoints = new List<VisionPoint2D>();
                var edgeSampleIndices = new List<int>();
                var edgeStrengths = new List<double>();
                var stationAssessments = new List<SubpixelEdgeRefinement.EdgeAssessment>();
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
                var rejected = 0;
                var rejectedByDeviation = 0;
                var spokesOutsideImage = 0;
                var spokesTooShortAfterClip = 0;
                var spokesWithoutFiniteSamples = 0;
                var spokesWithInsufficientContiguousSamples = 0;
                var spokesWithEdgeCandidate = 0;
                var spokesClipped = 0;
                var spokeOverlays = new List<VisionOverlay>(angles.Length);
                var diagnosticSpokes = CaliperCircleDiagnosticCapture.Enabled ? new List<CaliperSpokeDiagnostic>(angles.Length) : null;
                var edgeSpokeIndices = diagnosticSpokes is not null ? new List<int>() : null;
                for (var spokeIndex = 0; spokeIndex < angles.Length; spokeIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var angleDeg = angles[spokeIndex];
                    var radians = angleDeg * Math.PI / 180.0;
                    var dirX = Math.Cos(radians);
                    var dirY = Math.Sin(radians);
                    // A radial search cannot continue through a negative radius and emerge on the far side.
                    // Clip the inner limit at the center so first-from-start always searches outward.
                    var start = new VisionPoint2D(center.X + dirX * innerRadius, center.Y + dirY * innerRadius);
                    var end = new VisionPoint2D(center.X + dirX * outerRadius, center.Y + dirY * outerRadius);
                    var diagnostic = diagnosticSpokes is not null ? new CaliperSpokeDiagnostic(spokeIndex, angleDeg, start, end) : null;
                    if (diagnostic is not null) diagnosticSpokes!.Add(diagnostic);
                    if (SubpixelEdgeCore.SegmentBoundsOutsideImage(start, end, gray.Cols, gray.Rows))
                    { rejected++; spokesOutsideImage++; continue; }
                    var (profileStart, profileEnd, spokeClipped, spokeIntersects) =
                        SubpixelEdgeCore.ClampLine(start, end, gray.Cols, gray.Rows, 20_000_500);
                    if (spokeClipped) spokesClipped++;
                    if (!spokeIntersects) { rejected++; spokesOutsideImage++; continue; }
                    var clippedStartRadius = (profileStart.X - center.X) * dirX + (profileStart.Y - center.Y) * dirY;
                    if (diagnostic is not null)
                    {
                        diagnostic.ProfileStart = profileStart;
                        diagnostic.ProfileEnd = profileEnd;
                        diagnostic.Clipped = spokeClipped;
                        diagnostic.StartRadius = clippedStartRadius;
                        diagnostic.Status = "clipped-too-short";
                    }
                    if (MeasurementMath.Hypot(profileEnd.X - profileStart.X, profileEnd.Y - profileStart.Y) < 2)
                    { rejected++; spokesTooShortAfterClip++; continue; }
                    var rawProfile = SubpixelEdgeCore.SampleProfile(gray, mask, profileStart, profileEnd, sampleWidth, out _, out var spokeSpacing, cancellationToken);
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

                    var spokeCandidates = new List<CaliperEdgeCandidate>();
                    var edge = SubpixelEdgeCore.FindEdge(profile, spokeSpacing, effectivePol, minContrast, searchDirection, refine, sigma, cancellationToken,
                        spokeCandidates);
                    totalCandidates += spokeCandidates.Count;
                    if (diagnostic is not null)
                    {
                        diagnostic.Candidates.AddRange(spokeCandidates);
                        diagnostic.Profile = profile;
                        diagnostic.Spacing = spokeSpacing;
                        diagnostic.Status = edge.Reason;
                    }
                    if (!edge.Found)
                    {
                        spokeOverlays.Add(new($"caliper-circle-search-{spokeIndex}", VisionOverlayType.Line,
                            X: profileStart.X, Y: profileStart.Y, X2: profileEnd.X, Y2: profileEnd.Y,
                            Stroke: "#bfbfbf", StrokeWidth: 0.7));
                        rejected++;
                        if (edge.Reason == "profile-has-no-finite-samples") spokesWithoutFiniteSamples++;
                        if (edge.Reason == "profile-has-insufficient-contiguous-samples") spokesWithInsufficientContiguousSamples++;
                        continue;
                    }
                    if (blurCompensation && spokeSpacing > 0 && refine != "none")
                    {
                        var blurComp = SubpixelEdgeRefinement.CompensateBlur(profile, edge.Position / spokeSpacing, spokeSpacing);
                        if (blurComp.Compensated)
                        {
                            edge = edge with { Position = blurComp.CompensatedPositionIndex * spokeSpacing };
                            blurCompensatedStations++;
                        }
                    }
                    var stationAssess = SubpixelEdgeRefinement.AssessEdge(
                        rawProfile, edge.Position / spokeSpacing, edge.Strength, spokeSpacing,
                        edge.FitError, glare: glare, minContrast: minContrast, exposure: exposure);
                    spokesWithEdgeCandidate++;
                    var edgeRadius = clippedStartRadius + edge.Position;
                    if (diagnostic is not null)
                    {
                        diagnostic.EdgeRadius = edgeRadius;
                        diagnostic.EdgeStrength = edge.Strength;
                        diagnostic.EdgePoint = new VisionPoint2D(center.X + dirX * edgeRadius, center.Y + dirY * edgeRadius);
                        diagnostic.Status = "radius-deviation";
                    }
                    if (deviationFilterStage == "prefit" && maxDeviation > 0 && Math.Abs(edgeRadius - nominalRadius) > maxDeviation)
                    {
                        var candidate = new VisionPoint2D(center.X + dirX * edgeRadius, center.Y + dirY * edgeRadius);
                        spokeOverlays.Add(new($"caliper-circle-search-{spokeIndex}", VisionOverlayType.Line,
                            X: profileStart.X, Y: profileStart.Y, X2: profileEnd.X, Y2: profileEnd.Y,
                            Stroke: "#faad14", StrokeWidth: 1));
                        spokeOverlays.Add(new($"caliper-circle-radius-rejected-{spokeIndex}", VisionOverlayType.Point,
                            Label: $"ΔR={edgeRadius - nominalRadius:+0.##;-0.##;0}", X: candidate.X, Y: candidate.Y,
                            Stroke: "#faad14", StrokeWidth: 3));
                        rejected++;
                        rejectedByDeviation++;
                        continue;
                    }
                    spokeOverlays.Add(new($"caliper-circle-search-{spokeIndex}", VisionOverlayType.Line,
                        X: profileStart.X, Y: profileStart.Y, X2: profileEnd.X, Y2: profileEnd.Y,
                        Stroke: "#91d5ff", StrokeWidth: 0.7));
                    edgePoints.Add(new VisionPoint2D(center.X + dirX * edgeRadius, center.Y + dirY * edgeRadius));
                    edgeSampleIndices.Add(spokeIndex);
                    edgeStrengths.Add(edge.Strength);
                    stationAssessments.Add(stationAssess);
                    edgeSpokeIndices?.Add(spokeIndex);
                }

                var hasEnoughPoints = edgePoints.Count >= 3;
                var fit = hasEnoughPoints ? FitCircleWithOutlierRejection(edgePoints, maxFitOutliers, fitOutlierThreshold, cancellationToken) : null;
                var radiusOutsideTolerance = fit is not null && fitRadiusTolerance > 0
                    && Math.Abs(fit.Circle.Radius - nominalRadius) > fitRadiusTolerance;
                var fitErrorExceedsLimit = fit is not null && maxFitError > 0
                    && (acceptanceMetric == "all" ? AllResiduals(edgePoints, fit.Circle).Max() : fit.Rmse) > maxFitError;
                var hasMinimumCalipers = fit is not null
                    ? fit.UsedIndices.Length >= minValidCalipers
                    : edgePoints.Count >= minValidCalipers;
                // 数量够不代表角度分布够：全部站点挤在一小段弧上，拟合半径同样“稳定”。
                var usedAngles = fit is not null
                    ? fit.UsedIndices.Select(index => angles[edgeSampleIndices[index]]).ToArray()
                    : [];
                var (coverageDeg, maxGapDeg) = AngularCoverage(usedAngles);
                var angularCoverageOk =
                    (minCoverageDeg <= 0 || coverageDeg >= minCoverageDeg - 1e-9) &&
                    (maxAngularGapDeg <= 0 || maxGapDeg <= maxAngularGapDeg + 1e-9);
                // 物理覆盖 = 采样点覆盖 + 一个平均角步长（两端各半步），与“点覆盖”分开报告。
                var meanAngleStep = angles.Length > 1 ? coverageDeg / (angles.Length - 1) : 0;
                var physicalCoverageDeg = Math.Min(360, coverageDeg + meanAngleStep);
                var postfitDeviationExceeded = false;
                if (fit is not null && deviationFilterStage == "postfit" && maxDeviation > 0)
                    postfitDeviationExceeded = fit.UsedIndices.Any(index =>
                    {
                        var point = edgePoints[index];
                        return Math.Abs(MeasurementMath.Hypot(point.X - fit.Circle.X, point.Y - fit.Circle.Y) - nominalRadius) > maxDeviation;
                    });
                var found = fit is not null && hasMinimumCalipers && !radiusOutsideTolerance && !fitErrorExceedsLimit
                    && angularCoverageOk && !postfitDeviationExceeded;
                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(sourceImage.CloneOwned()),
                    ["found"] = VisionValue.Boolean(found),
                    ["sourceBitDepth"] = VisionValue.Integer(sourceBitDepth),
                    ["normalizationMode"] = VisionValue.String(normalizationMode),
                    ["grayScale"] = VisionValue.Double(grayScale),
                    ["contrastUnit"] = VisionValue.String("8-bit-gray-levels"),
                    ["sampleCount"] = VisionValue.Integer(fit?.UsedIndices.Length ?? edgePoints.Count),
                    ["ignoredCount"] = VisionValue.Integer(fit?.IgnoredIndices.Length ?? 0),
                    ["acceptanceMetric"] = VisionValue.String(acceptanceMetric),
                    ["coverageDeg"] = VisionValue.Double(coverageDeg),
                    ["physicalCoverageDeg"] = VisionValue.Double(physicalCoverageDeg),
                    ["coverageDefinition"] = VisionValue.String("sampleCoverage=360-maxGap; physicalCoverage=sampleCoverage+meanAngleStep"),
                    ["angleDirection"] = VisionValue.String("image-y-down; positive angle is clockwise on screen"),
                    ["maxGapDeg"] = VisionValue.Double(maxGapDeg),
                    ["minCoverageDeg"] = VisionValue.Double(minCoverageDeg),
                    ["maxAngularGapDeg"] = VisionValue.Double(maxAngularGapDeg),
                    ["angularCoverageOk"] = VisionValue.Boolean(angularCoverageOk),
                    ["deviationFilterStage"] = VisionValue.String(deviationFilterStage),
                    ["postfitDeviationExceeded"] = VisionValue.Boolean(postfitDeviationExceeded)
                };
                var overlays = new List<VisionOverlay>
                {
                    new("caliper-circle-nominal", VisionOverlayType.Circle, X: center.X, Y: center.Y, Radius: nominalRadius, Stroke: "#597ef7", StrokeWidth: 1)
                };
                overlays.AddRange(spokeOverlays);
                var reason = found ? "ok"
                    : fit is not null && hasMinimumCalipers && !angularCoverageOk ? "insufficient-angular-coverage"
                    : postfitDeviationExceeded ? "max-radius-deviation-exceeded"
                    : edgePoints.Count >= 3 && !hasMinimumCalipers ? "insufficient-valid-calipers"
                    : radiusOutsideTolerance ? "fitted-radius-outside-tolerance"
                    : fitErrorExceedsLimit ? "fit-error-exceeds-tolerance"
                    : edgePoints.Count == 0 && rejectedByDeviation > 0 && rejectedByDeviation == spokesWithEdgeCandidate
                        ? "all-spokes-exceed-max-radius-deviation"
                    : edgePoints.Count == 0 && spokesOutsideImage == angles.Length ? "search-region-outside-image"
                    : edgePoints.Count == 0 && spokesOutsideImage + spokesTooShortAfterClip == angles.Length && spokesTooShortAfterClip > 0
                        ? "search-region-clipped-too-short"
                    : edgePoints.Count == 0 && spokesWithoutFiniteSamples == angles.Length - spokesOutsideImage - spokesTooShortAfterClip
                        && spokesWithoutFiniteSamples > 0 ? "profile-has-no-finite-samples"
                    : edgePoints.Count == 0 && spokesWithoutFiniteSamples + spokesWithInsufficientContiguousSamples == angles.Length - spokesOutsideImage - spokesTooShortAfterClip
                        && spokesWithInsufficientContiguousSamples > 0 ? "profile-has-insufficient-contiguous-samples"
                    : edgePoints.Count == 0 ? "no-edge-above-threshold"
                    : edgePoints.Count < 3 ? "too-few-edge-points"
                    : "degenerate-circle-fit";
                var summary = new Dictionary<string, object?>
                {
                    ["found"] = found,
                    ["reason"] = reason,
                    ["value"] = null,
                    ["sourceBitDepth"] = sourceBitDepth,
                    ["normalizationMode"] = normalizationMode,
                    ["grayScale"] = grayScale,
                    ["contrastUnit"] = "8-bit-gray-levels",
                    ["spokes"] = angles.Length,
                    ["sampleCount"] = fit?.UsedIndices.Length ?? edgePoints.Count,
                    ["edgePoints"] = edgePoints.Count,
                    ["rejectedSpokes"] = rejected,
                    ["rejectedByDeviation"] = rejectedByDeviation,
                    ["spokesWithEdgeCandidate"] = spokesWithEdgeCandidate,
                    ["spokesOutsideImage"] = spokesOutsideImage,
                    ["spokesTooShortAfterClip"] = spokesTooShortAfterClip,
                    ["spokesWithoutFiniteSamples"] = spokesWithoutFiniteSamples,
                    ["spokesWithInsufficientContiguousSamples"] = spokesWithInsufficientContiguousSamples,
                    ["spokesClippedToImage"] = spokesClipped,
                    ["centerX"] = Math.Round(center.X, 4),
                    ["centerY"] = Math.Round(center.Y, 4),
                    ["nominalRadius"] = Math.Round(nominalRadius, 3),
                    ["angleStartDeg"] = Math.Round(angleStart, 4),
                    ["angleEndDeg"] = Math.Round(angleEnd, 4),
                    ["samplingMode"] = samplingMode,
                    ["caliperCount"] = angles.Length,
                    ["angleStepDeg"] = effectiveStep,
                    ["coverageDeg"] = Math.Round(coverageDeg, 3),
                    ["physicalCoverageDeg"] = Math.Round(physicalCoverageDeg, 3),
                    ["coverageDefinition"] = "sampleCoverage=360-maxGap; physicalCoverage=sampleCoverage+meanAngleStep",
                    ["angleDirection"] = "image-y-down; positive angle is clockwise on screen",
                    ["maxGapDeg"] = Math.Round(maxGapDeg, 3),
                    ["minCoverageDeg"] = minCoverageDeg,
                    ["maxAngularGapDeg"] = maxAngularGapDeg,
                    ["angularCoverageOk"] = angularCoverageOk,
                    ["radialBand"] = band,
                    ["radialSearchMinRadius"] = innerRadius,
                    ["radialSearchMaxRadius"] = outerRadius,
                    ["minContrast"] = minContrast,
                    ["sampleWidth"] = sampleWidth,
                    ["maxRadiusDeviation"] = maxDeviation,
                    ["fitRadiusTolerance"] = fitRadiusTolerance,
                    ["maxFitError"] = maxFitError,
                    ["minValidCalipers"] = minValidCalipers,
                    ["maxFitOutliers"] = maxFitOutliers,
                    ["fitOutlierThreshold"] = fitOutlierThreshold,
                    ["polarity"] = polarity,
                    ["searchDirection"] = searchDirection,
                    ["refine"] = refine,
                    ["sigma"] = sigma,
                    ["autoGray"] = autoGray,
                    ["roi"] = roi?.Type.ToString() ?? "FullImage"
                };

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
                var inlierRatio = edgePoints.Count > 0 && fit is not null ? fit.UsedIndices.Length / (double)edgePoints.Count : (found ? 1.0 : 0.0);
                var coverageRatio = Math.Clamp(coverageDeg / 360.0, 0, 1);
                var circleConfidence = found
                    ? Math.Clamp(meanConfidence * Math.Clamp(inlierRatio, 0.2, 1.0) * Math.Clamp(coverageRatio, 0.3, 1.0), 0, 1)
                    : 0.0;
                var circleQualityScore = found
                    ? Math.Clamp(meanEdgeQuality * Math.Clamp(inlierRatio, 0.2, 1.0), 0, 1)
                    : 0.0;
                var edgeStrengthScore = found && usedAssessments.Length > 0
                    ? Math.Clamp(minEdgeQuality, 0, 1)
                    : 0.0;
                var candidateCountOut = totalCandidates > 0 ? totalCandidates : edgePoints.Count;
                var selectedCandidateOut = found && fit is not null && fit.UsedIndices.Length > 0
                    ? edgeSampleIndices[fit.UsedIndices.MaxBy(idx => Math.Abs(edgeStrengths[idx]))] + 1
                    : 0;

                string circleFailureCategory;
                string circleFailureReason;
                if (!found)
                {
                    if (glareStations > 0 && maxSaturatedRatio >= 0.25)
                    {
                        circleFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare;
                        circleFailureReason = "overexposed-glare";
                    }
                    else if (severeExposureStations > 0 && underexposureStations > overexposureStations)
                    {
                        circleFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark;
                        circleFailureReason = "underexposed-dark";
                    }
                    else if (fitErrorExceedsLimit || (fit is not null && fit.IgnoredIndices.Length > maxFitOutliers))
                    {
                        circleFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.FitOutlierExceeded;
                        circleFailureReason = fitErrorExceedsLimit ? "fit-error-exceeded" : reason;
                    }
                    else if (edgePoints.Count > 0 && (!hasMinimumCalipers || !angularCoverageOk || edgePoints.Count < 3))
                    {
                        circleFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.InsufficientValidCalipers;
                        circleFailureReason = "insufficient-valid-calipers";
                    }
                    else
                    {
                        circleFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.NoEdgeFound;
                        circleFailureReason = reason;
                    }
                }
                else if (glareContaminatedCount > usedAssessments.Length / 2)
                {
                    circleFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare;
                    circleFailureReason = circleFailureCategory;
                }
                else if (blurExcessiveCount > usedAssessments.Length / 2)
                {
                    circleFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive;
                    circleFailureReason = circleFailureCategory;
                }
                else if (lowContrastCount > usedAssessments.Length / 2 || circleQualityScore < 0.45 || circleConfidence < 0.50)
                {
                    circleFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast;
                    circleFailureReason = circleFailureCategory;
                }
                else
                {
                    circleFailureCategory = SubpixelEdgeRefinement.EdgeFailureCategories.None;
                    circleFailureReason = "ok";
                }

                var qualityPassed = found && circleFailureCategory == SubpixelEdgeRefinement.EdgeFailureCategories.None;
                var requiresManualReview = !found || !qualityPassed;
                var detectedCirclePolarity = risingVotes == 0 && fallingVotes == 0
                    ? "none"
                    : risingVotes >= fallingVotes ? "rising" : "falling";
                var circlePolarityConf = polarityVoteCount > 0 ? polarityConfSum / polarityVoteCount : 0.0;

                double? circleUncertainty = null;
                double? circleCiLow = null;
                double? circleCiHigh = null;

                if (fit is not null)
                {
                    var usedIndices = fit.UsedIndices;
                    var usedPoints = usedIndices.Select(i => edgePoints[i]).ToArray();
                    var circle = fit.Circle;
                    // Roundness/radius extrema must be measured around the fitted center;
                    // using the nominal center would turn a small center offset into false runout.
                    var usedRadii = usedPoints.Select(point => MeasurementMath.Hypot(point.X - circle.X, point.Y - circle.Y)).ToArray();
                    var radiusSpread = usedRadii.Max() - usedRadii.Min();
                    var rmse = fit.Rmse;
                    var convertedRadius = cal.ConvertLength(circle.Radius);
                    var convertedDiameter = convertedRadius * 2.0;
                    var convertedRoundness = cal.ConvertLength(radiusSpread);
                    var convertedFitError = cal.ConvertLength(rmse);
                    outputs["sampleCount"] = VisionValue.Integer(usedPoints.Length);
                    outputs["ignoredCount"] = VisionValue.Integer(fit.IgnoredIndices.Length);
                    summary["fittedRadius"] = Math.Round(found ? convertedRadius : circle.Radius, 3);
                    summary["radiusDelta"] = Math.Round(circle.Radius - nominalRadius, 3);
                    summary["radiusSpread"] = Math.Round(found ? convertedRoundness : radiusSpread, 3);
                    summary["fitError"] = Math.Round(found ? convertedFitError : rmse, 4);
                    summary["fitPoints"] = usedPoints.Length;
                    summary["ignoredByFit"] = fit.IgnoredIndices.Length;
                    // These quality metrics describe the available fit and remain useful when
                    // a radius or fit-error gate rejects its geometry.
                    outputs["radiusSpread"] = VisionValue.Double(found ? convertedRoundness : radiusSpread);
                    outputs["fitError"] = VisionValue.Double(found ? convertedFitError : rmse);
                    var allResiduals = AllResiduals(edgePoints, circle);
                    outputs["allRms"] = VisionValue.Double(Math.Sqrt(allResiduals.Sum(r => r * r) / allResiduals.Length));
                    outputs["allMaxResidual"] = VisionValue.Double(allResiduals.Max());
                    outputs["robustRms"] = VisionValue.Double(rmse);
                    outputs["robustMaxResidual"] = VisionValue.Double(usedRadii.Select(r => Math.Abs(r - circle.Radius)).Max());
                    outputs["ignoredSamplesJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(fit.IgnoredIndices.Select(index => edgeSampleIndices[index])));
                    if (found)
                    {
                        outputs["value"] = VisionValue.Double(convertedRadius);
                        outputs["circle"] = VisionValue.Circle(circle);
                        outputs["center"] = VisionValue.Point(new VisionPoint2D(circle.X, circle.Y));
                        outputs["radius"] = VisionValue.Double(convertedRadius);
                        outputs["diameter"] = VisionValue.Double(convertedDiameter);
                        outputs["roundness"] = VisionValue.Double(convertedRoundness);
                        outputs["radiusMin"] = VisionValue.Double(cal.ConvertLength(usedRadii.Min()));
                        outputs["radiusMax"] = VisionValue.Double(cal.ConvertLength(usedRadii.Max()));

                        var uPx = usedAssessments.Length > 0
                            ? Math.Sqrt(usedAssessments.Sum(a => a.PositionUncertaintyPx * a.PositionUncertaintyPx) / usedAssessments.Length
                                + rmse * rmse / Math.Max(1, usedAssessments.Length))
                            : rmse;
                        var u = cal.ConvertLength(uPx);
                        circleUncertainty = u;
                        var ci = VisionStudio.Algorithms.OpenCv.Measurement.UncertaintyPropagator.ComputeConfidenceInterval(convertedRadius, u, confidenceLevel);
                        circleCiLow = ci.Lower;
                        circleCiHigh = ci.Upper;
                        outputs["uncertainty"] = VisionValue.Double(u);
                        outputs["radiusUncertainty"] = VisionValue.Double(u);
                        outputs["confidenceIntervalLower"] = VisionValue.Double(ci.Lower);
                        outputs["confidenceIntervalUpper"] = VisionValue.Double(ci.Upper);
                        outputs["confidenceLevel"] = VisionValue.Double(ci.Level);

                        summary["value"] = Math.Round(convertedRadius, 6);
                        summary["diameter"] = Math.Round(convertedDiameter, 3);
                        summary["roundness"] = Math.Round(convertedRoundness, 3);
                    }
                    overlays.Add(new VisionOverlay("caliper-circle-fit", VisionOverlayType.Circle,
                        Label: $"R={circle.Radius:0.###}",
                        X: circle.X, Y: circle.Y, Radius: circle.Radius, Stroke: found ? "#52c41a" : "#fa541c", StrokeWidth: 2));
                    overlays.AddRange(usedPoints.Select((point, i) => new VisionOverlay(
                        $"caliper-circle-point-{i}", VisionOverlayType.Point, X: point.X, Y: point.Y, Stroke: "#52c41a", StrokeWidth: 2.5)));
                    overlays.AddRange(fit.IgnoredIndices.Select((index, i) => new VisionOverlay(
                        $"caliper-circle-ignored-{i}", VisionOverlayType.Point, X: edgePoints[index].X, Y: edgePoints[index].Y, Stroke: "#fa541c", StrokeWidth: 3)));
                }
                else
                {
                    outputs["ignoredCount"] = VisionValue.Integer(0);
                    overlays.AddRange(edgePoints.Select((point, index) => new VisionOverlay(
                        $"caliper-circle-candidate-point-{index}", VisionOverlayType.Point,
                        X: point.X, Y: point.Y, Stroke: "#faad14", StrokeWidth: 2.5)));
                }

                if (!found)
                    outputs.Remove("value");
                outputs["edgeQuality"] = VisionValue.Double(circleQualityScore);
                outputs["edgeStrength"] = VisionValue.Double(edgeStrengthScore);
                outputs["qualityScore"] = VisionValue.Double(circleQualityScore);
                outputs["confidence"] = VisionValue.Double(circleConfidence);
                outputs["qualityPassed"] = VisionValue.Boolean(qualityPassed);
                outputs["requiresManualReview"] = VisionValue.Boolean(requiresManualReview);
                outputs["failureCategory"] = VisionValue.String(circleFailureCategory);
                outputs["failureReason"] = VisionValue.String(circleFailureReason);
                outputs["verdict"] = VisionValue.String(qualityPassed ? "Pass" : (found ? "Uncertain" : "Skipped"));
                outputs["detectedPolarity"] = VisionValue.String(detectedCirclePolarity);
                outputs["polarityConfidence"] = VisionValue.Double(circlePolarityConf);
                outputs["glareDetected"] = VisionValue.Boolean(glareStations > 0);
                outputs["exposureAnomalyDetected"] = VisionValue.Boolean(exposureAnomalyStations > 0);
                outputs["exposureAnomalyStations"] = VisionValue.Integer(exposureAnomalyStations);
                outputs["exposureAnomalyReason"] = VisionValue.String(exposureAnomalyReason);
                outputs["blurCompensated"] = VisionValue.Boolean(blurCompensatedStations > 0);
                outputs["blurSigma"] = VisionValue.Double(meanBlurSigma);
                outputs["candidateCount"] = VisionValue.Integer(candidateCountOut);
                outputs["selectedCandidate"] = VisionValue.Integer(selectedCandidateOut);

                summary["candidateCount"] = candidateCountOut;
                summary["selectedCandidate"] = selectedCandidateOut;
                summary["edgeStrength"] = Math.Round(edgeStrengthScore, 4);
                summary["qualityScore"] = Math.Round(circleQualityScore, 4);
                summary["confidence"] = Math.Round(circleConfidence, 4);
                summary["uncertainty"] = circleUncertainty is { } cu ? Math.Round(cu, 6) : null;
                summary["radiusUncertainty"] = circleUncertainty is { } ru ? Math.Round(ru, 6) : null;
                summary["confidenceLevel"] = circleUncertainty is not null ? confidenceLevel : null;
                summary["confidenceIntervalLower"] = circleCiLow;
                summary["confidenceIntervalUpper"] = circleCiHigh;
                summary["qualityPassed"] = qualityPassed;
                summary["requiresManualReview"] = requiresManualReview;
                summary["failureCategory"] = circleFailureCategory;
                summary["failureReason"] = circleFailureReason;
                summary["verdict"] = qualityPassed ? "Pass" : (found ? "Uncertain" : "Skipped");
                summary["detectedPolarity"] = detectedCirclePolarity;
                summary["polarityConfidence"] = Math.Round(circlePolarityConf, 4);
                summary["glareDetected"] = glareStations > 0;
                summary["exposureAnomalyDetected"] = exposureAnomalyStations > 0;
                summary["exposureAnomalyStations"] = exposureAnomalyStations;
                summary["exposureAnomalyReason"] = exposureAnomalyReason;
                summary["blurCompensated"] = blurCompensatedStations > 0;
                summary["blurSigma"] = Math.Round(meanBlurSigma, 4);

                cal.WriteTo(outputs, summary);

                if (diagnosticSpokes is not null)
                {
                    var ignored = fit?.IgnoredIndices.ToHashSet();
                    for (var index = 0; index < edgeSpokeIndices!.Count; index++)
                        diagnosticSpokes[edgeSpokeIndices[index]].Status = fit is null ? "fit-unavailable"
                            : ignored!.Contains(index) ? "fit-outlier" : "used";
                    CaliperCircleDiagnosticCapture.Publish(new(gray.Cols, gray.Rows, sourceImage.CoordinateFrame, center,
                        nominalRadius, band, minContrast, sampleWidth, polarity, searchDirection, found, reason, diagnosticSpokes));
                }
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

    private sealed record CircleFitResult(VisionCircle Circle, int[] UsedIndices, int[] IgnoredIndices, double Rmse);

    private static CircleFitResult? FitCircleWithOutlierRejection(IReadOnlyList<VisionPoint2D> points, int maxOutliers, double threshold, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var used = Enumerable.Range(0, points.Count).ToList();
        var ignored = new List<int>();
        var fittedCircle = TryFitCircle(used.Select(i => points[i]).ToArray(), cancellationToken);
        if (fittedCircle is null) return null;
        var circle = fittedCircle.Value;
        var residuals = Residuals(used, points, circle);
        for (var i = 0; i < maxOutliers && used.Count > 3; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var worst = Array.IndexOf(residuals, residuals.Max());
            if (residuals[worst] <= threshold) break;
            var removedIndex = used[worst];
            var candidateUsed = used.Where((_, index) => index != worst).ToList();
            var candidateFit = TryFitCircle(candidateUsed.Select(index => points[index]).ToArray(), cancellationToken);
            if (candidateFit is null) break;
            used = candidateUsed;
            ignored.Add(removedIndex);
            circle = candidateFit.Value;
            residuals = Residuals(used, points, circle);
        }
        return new(circle, used.ToArray(), ignored.ToArray(), Math.Sqrt(residuals.Sum(x => x * x) / residuals.Length));
    }

    private static VisionCircle? TryFitCircle(IReadOnlyList<VisionPoint2D> points, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (points.Count < 3) return null;
        var centerX = points.Average(point => point.X);
        var centerY = points.Average(point => point.Y);
        var xx = points.Sum(point => (point.X - centerX) * (point.X - centerX));
        var yy = points.Sum(point => (point.Y - centerY) * (point.Y - centerY));
        var xy = points.Sum(point => (point.X - centerX) * (point.Y - centerY));
        var spread = xx + yy;
        var determinant = xx * yy - xy * xy;
        // A very short arc can look almost like a straight line and yield a finite but wildly
        // incorrect circle. Reject poorly conditioned point clouds instead of reporting that
        // unstable radius as a successful measurement.
        const double minimumNormalizedSpread = 2e-3;
        if (!double.IsFinite(spread) || !double.IsFinite(determinant) || spread < 1e-8
            || determinant <= spread * spread * minimumNormalizedSpread)
            return null;
        try { return MultiPointFit.Circle(points.ToArray(), cancellationToken); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>角度覆盖 = 360° − 相邻有效站点的最大缺口（与 measure.roundness 同口径）。</summary>
    private static (double Coverage, double MaxGap) AngularCoverage(double[] angles)
    {
        if (angles.Length == 0) return (0, 360);
        var normalized = angles.Select(angle => ((angle % 360) + 360) % 360).OrderBy(angle => angle).ToArray();
        var maxGap = normalized[0] + 360 - normalized[^1];
        for (var index = 1; index < normalized.Length; index++)
            maxGap = Math.Max(maxGap, normalized[index] - normalized[index - 1]);
        return (Math.Max(0, 360 - maxGap), maxGap);
    }

    private static double[] AllResiduals(IReadOnlyList<VisionPoint2D> points, VisionCircle circle)        => Residuals(Enumerable.Range(0, points.Count).ToArray(), points, circle);

    private static double[] Residuals(IReadOnlyList<int> indices, IReadOnlyList<VisionPoint2D> points, VisionCircle circle) =>
        indices.Select(i => Math.Abs(MeasurementMath.Hypot(points[i].X - circle.X, points[i].Y - circle.Y) - circle.Radius)).ToArray();

    private static (double Span, bool FullCircle) ArcSpan(double start, double end)
    {
        if (start == end) return (0, false);
        var raw = end - start;
        if (double.IsFinite(raw) && Math.Abs(raw) < 1e-9) return (0, false);
        // Reduce each endpoint before subtracting if the difference overflows. The
        // modulo of the endpoints preserves the clockwise arc while keeping it finite.
        var span = double.IsFinite(raw)
            ? raw % 360
            : ((end % 360) - (start % 360)) % 360;
        if (Math.Abs(span) < 1e-9) return (360, true);
        if (span < 0) span += 360;
        return (span, false);
    }

    private static double NormalizeAngle(double angle, double samplingStep)
    {
        // Preserve the existing trigonometric path for ordinary angles. Normalize only
        // when floating-point spacing would noticeably distort adjacent caliper directions.
        var ulp = Math.Abs(Math.BitIncrement(angle) - angle);
        if (double.IsFinite(ulp) && ulp <= Math.Abs(samplingStep) * 0.01) return angle;
        var normalized = angle % 360;
        return normalized < 0 ? normalized + 360 : normalized;
    }

    private static double[] BuildAnglesByCount(double start, double end, int count, out double effectiveStep)
    {
        var (span, fullCircle) = ArcSpan(start, end);
        if (span == 0)
        {
            effectiveStep = 0;
            return [start];
        }
        count = Math.Clamp(count, 3, 361);
        effectiveStep = fullCircle ? span / count : span / (count - 1);
        var angles = new double[count];
        var normalizedStart = NormalizeAngle(start, effectiveStep);
        for (var i = 0; i < count; i++) angles[i] = normalizedStart + i * effectiveStep;
        return angles;
    }

    private static double[] BuildAnglesByStep(double start, double end, double step, out double effectiveStep)
    {
        var (span, fullCircle) = ArcSpan(start, end);
        effectiveStep = step;
        if (span == 0) return [start];

        var intervalCount = span / effectiveStep;
        var nearestIntervalCount = (int)Math.Round(intervalCount);
        var reachesEnd = nearestIntervalCount > 0
            && Math.Abs(nearestIntervalCount * effectiveStep - span) <= 1e-9;
        var count = fullCircle && reachesEnd
            ? nearestIntervalCount
            : (int)Math.Floor(intervalCount) + 1;
        var maximumCount = fullCircle ? 360 : 361;
        if (count > maximumCount)
        {
            effectiveStep = span / (fullCircle ? maximumCount : maximumCount - 1);
            count = maximumCount;
        }
        var angles = new double[count];
        var normalizedStart = NormalizeAngle(start, effectiveStep);
        for (var i = 0; i < count; i++) angles[i] = normalizedStart + i * effectiveStep;
        return angles;
    }
}

internal readonly record struct CaliperSamplingSettings(
    int SampleWidth,
    double MinContrast,
    string Polarity,
    string Direction,
    double Sigma,
    int CaliperCount,
    int MinValidCalipers,
    int MaxFitOutliers,
    double FitOutlierThreshold,
    double MaxFitError)
{
    public static CaliperSamplingSettings Resolve(
        NodeDefinition node,
        string directionParameter,
        int defaultSampleWidth,
        int defaultCaliperCount,
        int maxCaliperCount) => new(
            SampleWidth: SubpixelEdgeCore.NormalizeSampleWidth(SubpixelEdgeCore.ClampedIntParameter(node, "sampleWidth", defaultSampleWidth, 1, 99)),
            MinContrast: Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, "minContrast", 8)),
            Polarity: SubpixelEdgeCore.ChoiceParameter(node, "polarity", "any", "any", "rising", "falling", "auto"),
            Direction: SubpixelEdgeCore.ChoiceParameter(node, directionParameter, "strongest", "strongest", "firstfromstart", "firstfromend"),
            Sigma: SubpixelEdgeCore.SigmaParameter(node),
            CaliperCount: SubpixelEdgeCore.ClampedIntParameter(node, "caliperCount", defaultCaliperCount, 3, maxCaliperCount),
            MinValidCalipers: SubpixelEdgeCore.ClampedIntParameter(node, "minValidCalipers", 3, 3, maxCaliperCount),
            MaxFitOutliers: SubpixelEdgeCore.ClampedIntParameter(node, "maxFitOutliers", 0, 0, 16),
            FitOutlierThreshold: Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, "fitOutlierThreshold", 2)),
            MaxFitError: Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, "maxFitError", 0)));
}
