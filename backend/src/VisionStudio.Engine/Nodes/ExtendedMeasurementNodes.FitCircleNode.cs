using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed partial class FitCircleNode : IVisionNodeExecutor
{
    public string Type => "measure.fitCircle";

    private const int MaxOverlayPoints = 512;

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var maxRms = node.GetDouble("maxRmsError", 0);
        if (!double.IsFinite(maxRms) || maxRms < 0)
            throw new InvalidOperationException("measure.fitCircle maxRmsError must be finite and >= 0 (0 disables the gate).");
        var minInlierCount = node.GetInt("minInlierCount", 0);
        if (minInlierCount < 0)
            throw new InvalidOperationException("measure.fitCircle minInlierCount must be >= 0 (0 disables the gate).");
        var minInlierRatio = node.GetDouble("minInlierRatio", 0);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is < 0 or > 1)
            throw new InvalidOperationException("measure.fitCircle minInlierRatio must be within 0..1 (0 disables the gate).");
        var seedToleranceParameter = node.GetDouble("seedInlierThresholdPx", 2);
        if (!double.IsFinite(seedToleranceParameter) || seedToleranceParameter is < 0 or > 100)
            throw new InvalidOperationException("measure.fitCircle seedInlierThresholdPx must be within 0..100 (0 uses the 2 px default).");
        var seedAttemptsParameter = node.GetInt("seedAttempts", 0);
        if (seedAttemptsParameter is < 0 or > 10000)
            throw new InvalidOperationException("measure.fitCircle seedAttempts must be within 0..10000 (0 auto).");
        var minAngleCoverage = node.GetDouble("minAngleCoverageDeg", 0);
        if (!double.IsFinite(minAngleCoverage) || minAngleCoverage is < 0 or > 359)
            throw new InvalidOperationException("measure.fitCircle minAngleCoverageDeg must be within 0..359 (0 disables).");

        var fitMethodInput = (node.GetString("fitMethod", "taubin") ?? "taubin").Trim();
        var fitMethodKey = fitMethodInput.ToLowerInvariant();
        if (fitMethodKey is not ("geometric" or "pratt" or "taubin" or "levenbergmarquardt" or "ransacgeometric"))
            throw new InvalidOperationException("measure.fitCircle fitMethod must be geometric, pratt, taubin, levenbergMarquardt or ransacGeometric.");
        var fitMethodOutput = fitMethodKey switch
        {
            "levenbergmarquardt" => "levenbergMarquardt",
            "ransacgeometric" => "ransacGeometric",
            _ => fitMethodKey
        };
        var outlierMethod = (node.GetString("outlierMethod", "mad") ?? "mad").Trim().ToLowerInvariant();
        if (outlierMethod is not ("mad" or "huber" or "tukey" or "ransac" or "none"))
            throw new InvalidOperationException("measure.fitCircle outlierMethod must be mad, huber, tukey, ransac or none.");
        var outlierThreshold = node.GetDouble("outlierThreshold", 0);
        if (!double.IsFinite(outlierThreshold) || outlierThreshold is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircle outlierThreshold must be within 0..1000000 (0 auto).");
        var maxIterations = node.GetInt("maxIterations", 8);
        if (maxIterations is < 1 or > 1000)
            throw new InvalidOperationException("measure.fitCircle maxIterations must be within 1..1000.");
        var keepBestConsensus = node.GetBool("keepBestConsensus", true);
        var allowMultipleRuns = node.GetBool("allowMultipleRuns", false);
        var minRadius = node.GetDouble("minRadius", 0);
        var maxRadius = node.GetDouble("maxRadius", 0);
        if (!double.IsFinite(minRadius) || minRadius is < 0 or > 1_000_000_000
            || !double.IsFinite(maxRadius) || maxRadius is < 0 or > 1_000_000_000
            || (minRadius > 0 && maxRadius > 0 && minRadius > maxRadius))
            throw new InvalidOperationException("measure.fitCircle minRadius/maxRadius must be finite >= 0 and satisfy minRadius <= maxRadius when both are enabled.");
        var minPointSpan = node.GetDouble("minPointSpan", 0);
        if (!double.IsFinite(minPointSpan) || minPointSpan is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitCircle minPointSpan must be finite and >= 0 (0 disables).");
        var minInlierAngleCoverageDeg = node.GetDouble("minInlierAngleCoverageDeg", 0);
        if (!double.IsFinite(minInlierAngleCoverageDeg) || minInlierAngleCoverageDeg is < 0 or > 359)
            throw new InvalidOperationException("measure.fitCircle minInlierAngleCoverageDeg must be within 0..359 (0 disables).");
        var maxAngularGapDegLimit = node.GetDouble("maxAngularGapDeg", 0);
        if (!double.IsFinite(maxAngularGapDegLimit) || maxAngularGapDegLimit is < 0 or > 360)
            throw new InvalidOperationException("measure.fitCircle maxAngularGapDeg must be within 0..360 (0 disables).");
        var maxCenterShift = node.GetDouble("maxCenterShift", 0);
        if (!double.IsFinite(maxCenterShift) || maxCenterShift is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitCircle maxCenterShift must be finite and >= 0 (0 disables).");
        var maxConditionNumber = node.GetDouble("maxConditionNumber", 0);
        if (!double.IsFinite(maxConditionNumber) || maxConditionNumber is < 0 or > 1e15)
            throw new InvalidOperationException("measure.fitCircle maxConditionNumber must be within 0..1e15 (0 disables).");
        var maxCircles = node.GetInt("maxCircles", 1);
        if (maxCircles is < 1 or > 20)
            throw new InvalidOperationException("measure.fitCircle maxCircles must be within 1..20.");
        var selectionInput = (node.GetString("circleSelection", "maxSupport") ?? "maxSupport").Trim().ToLowerInvariant();
        if (selectionInput is not ("maxsupport" or "largestradius" or "smallestradius" or "leftmost" or "rightmost" or "topmost" or "bottommost" or "bestrms"))
            throw new InvalidOperationException("measure.fitCircle circleSelection must be maxSupport, largestRadius, smallestRadius, leftmost, rightmost, topmost, bottommost or bestRms.");
        var selectionOutput = selectionInput switch
        {
            "maxsupport" => "maxSupport",
            "largestradius" => "largestRadius",
            "smallestradius" => "smallestRadius",
            "bestrms" => "bestRms",
            _ => selectionInput
        };
        var maxEvidencePoints = node.GetInt("maxEvidencePoints", 2000);
        if (maxEvidencePoints is < 1 or > 20000)
            throw new InvalidOperationException("measure.fitCircle maxEvidencePoints must be within 1..20000.");

        // 6.1 small-arc priors, policy and covariance-derived uncertainty gates.
        var expectedRadius = node.GetDouble("expectedRadius", 0);
        if (!double.IsFinite(expectedRadius) || expectedRadius is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitCircle expectedRadius must be finite and within 0..1000000000 (0 disables).");
        var radiusPriorTolerance = node.GetDouble("radiusPriorTolerance", 0);
        if (!double.IsFinite(radiusPriorTolerance) || radiusPriorTolerance is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitCircle radiusPriorTolerance must be finite and >= 0.");
        if (radiusPriorTolerance > 0 && expectedRadius <= 0)
            throw new InvalidOperationException("measure.fitCircle radiusPriorTolerance requires expectedRadius > 0.");
        var expectedCenter = ResolveExpectedCenter(context, node);
        var centerPriorTolerance = node.GetDouble("centerPriorTolerance", 0);
        if (!double.IsFinite(centerPriorTolerance) || centerPriorTolerance is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitCircle centerPriorTolerance must be finite and >= 0.");
        if (centerPriorTolerance > 0 && expectedCenter is null)
            throw new InvalidOperationException("measure.fitCircle centerPriorTolerance requires expectedCenter (port or parameter).");
        var smallArcPolicy = NormalizeSmallArcPolicy(node.GetString("smallArcPolicy", "auto"));
        var maxRadiusUncertainty = node.GetDouble("maxRadiusUncertainty", 0);
        if (!double.IsFinite(maxRadiusUncertainty) || maxRadiusUncertainty is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitCircle maxRadiusUncertainty must be finite and >= 0 (0 disables).");
        var maxCenterUncertainty = node.GetDouble("maxCenterUncertainty", 0);
        if (!double.IsFinite(maxCenterUncertainty) || maxCenterUncertainty is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitCircle maxCenterUncertainty must be finite and >= 0 (0 disables).");

        // 可选 PointList 端口突破 point1..12 上限；与单点端口同时连接时拒绝，避免隐式合并出不可追溯的点序。
        var hasPointList = context.TryGetValue("points", out var pointListValue);
        var hasIndividualPoints = context.Inputs.Keys.Any(name =>
            name.StartsWith("point", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(5), out var slot) && slot is >= 1 and <= 12
            && name.Equals($"point{slot}", StringComparison.OrdinalIgnoreCase));
        if (hasPointList && hasIndividualPoints)
            throw new InvalidOperationException("measure.fitCircle accepts either the points PointList or point1..point12 inputs, not both.");
        var defaultPointSource = hasPointList ? "points" : "point1..12";
        var meta = UnifiedGeometryFitHelper.ResolveMetadata(context, node, defaultPointSource, minInlierCount);
        var effectiveMinValidPoints = meta.MinValidPoints > 0 ? meta.MinValidPoints : minInlierCount;
        var effectiveMaxResidualLimit = meta.MaxResidualLimit > 0 ? meta.MaxResidualLimit : maxRms;
        var effectiveMaxOutlierRatio = meta.MaxOutlierRatio;

        VisionPoint2D[] points;
        if (hasPointList)
        {
            var list = pointListValue.Require<IReadOnlyList<VisionPoint2D>>("points");
            for (var i = 0; i < list.Count; i++)
            {
                if (!double.IsFinite(list[i].X) || !double.IsFinite(list[i].Y))
                    return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                        "circle", fitMethodOutput, list.Count, "non-finite-points", true, "non-finite-coordinates", meta));
            }
            points = list.ToArray();
        }
        else points = MultiPointFit.Read(context, cancellationToken, minimumCount: 0);

        if (points.Length < 3)
            return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                "circle", fitMethodOutput, points.Length, "insufficient-points", false, "none", meta));

        double[]? inputWeights = null;
        if (context.TryGetValue("weights", out var weightsValue))
        {
            var weightList = weightsValue.Require<IReadOnlyList<double>>("weights");
            if (weightList.Count != points.Length)
                throw new InvalidOperationException(
                    $"measure.fitCircle weights length ({weightList.Count}) must match the number of fit points ({points.Length}).");
            inputWeights = new double[weightList.Count];
            for (var i = 0; i < weightList.Count; i++)
            {
                var weight = weightList[i];
                if (!double.IsFinite(weight) || weight < 0)
                    throw new InvalidOperationException("measure.fitCircle weights must be finite and >= 0.");
                inputWeights[i] = weight;
            }
        }

        var seedTolerance = seedToleranceParameter > 0 ? seedToleranceParameter : 2;
        var seedAttempts = seedAttemptsParameter > 0 ? seedAttemptsParameter : points.Length > 200 ? 80 : 400;
        var fitPoints = new CircleFitting.CirclePoint[points.Length];
        for (var i = 0; i < points.Length; i++)
            fitPoints[i] = new CircleFitting.CirclePoint(points[i].X, points[i].Y, inputWeights is null ? 1d : inputWeights[i]);

        var result = CircleFitting.TryFit(fitPoints, new CircleFitting.CircleFitOptions
        {
            FitMethod = fitMethodKey,
            OutlierMethod = outlierMethod,
            OutlierThreshold = outlierThreshold,
            MaxIterations = maxIterations,
            MinInlierCount = effectiveMinValidPoints,
            SeedInlierThresholdPx = seedTolerance,
            SeedAttempts = seedAttemptsParameter,
            KeepBestConsensus = keepBestConsensus,
            AllowMultipleRuns = allowMultipleRuns,
            MaxCircles = maxCircles,
            CircleSelection = selectionInput,
            ExpectedRadius = expectedRadius > 0 ? expectedRadius : null,
            RadiusPriorTolerance = radiusPriorTolerance,
            ExpectedCenter = expectedCenter,
            CenterPriorTolerance = centerPriorTolerance
        }, cancellationToken);
        if (!result.FitFound)
        {
            return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                "circle", fitMethodOutput, points.Length, result.FailureReason, result.IsDegenerate,
                result.IsDegenerate ? result.FailureReason : "none", meta));
        }
        var circle = result.Circle;
        if (!double.IsFinite(result.RmsError) || !double.IsFinite(result.MaxError) || !double.IsFinite(circle.Radius) || circle.Radius <= 0)
            return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                "circle", fitMethodOutput, points.Length, "degenerate-circle", true, "non-finite-or-non-positive-radius", meta));
        CircleFitting.CircleFitResult? unconstrainedFit = null;
        if (expectedRadius > 0 || expectedCenter is not null)
        {
            try
            {
                unconstrainedFit = CircleFitting.Fit(fitPoints, new CircleFitting.CircleFitOptions
                {
                    FitMethod = fitMethodKey,
                    OutlierMethod = outlierMethod,
                    OutlierThreshold = outlierThreshold,
                    MaxIterations = maxIterations,
                    MinInlierCount = minInlierCount,
                    SeedInlierThresholdPx = seedTolerance,
                    SeedAttempts = seedAttemptsParameter,
                    KeepBestConsensus = keepBestConsensus,
                    AllowMultipleRuns = allowMultipleRuns,
                    MaxCircles = maxCircles,
                    CircleSelection = selectionInput
                }, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                unconstrainedFit = null;
            }
        }

        var ellipse = CircleFitting.ComputeConfidenceEllipse(result.CenterCovarianceXX, result.CenterCovarianceXY,
            result.CenterCovarianceYY, ConfidenceEllipseLevel);
        var centerUncertainty = Math.Sqrt(Math.Max(0, result.CenterCovarianceXX) + Math.Max(0, result.CenterCovarianceYY));
        var radiusUncertainty = result.RadiusStdDev;
        var radiusPriorApplied = expectedRadius > 0;
        var centerPriorApplied = expectedCenter is not null;
        var priorApplied = radiusPriorApplied || centerPriorApplied;
        var effectiveRadiusPriorTolerance = radiusPriorApplied
            ? radiusPriorTolerance > 0 ? radiusPriorTolerance : Math.Max(1e-6, expectedRadius * 0.01) : 0d;
        var effectiveCenterPriorTolerance = centerPriorApplied
            ? centerPriorTolerance > 0 ? centerPriorTolerance : Math.Max(1e-6, Math.Max(1, expectedRadius > 0 ? expectedRadius : circle.Radius) * 0.01) : 0d;
        var radiusPriorDeviation = radiusPriorApplied ? circle.Radius - expectedRadius : 0d;
        var centerPriorDeviation = expectedCenter is { } expectedCenterValue
            ? Math.Sqrt((circle.X - expectedCenterValue.X) * (circle.X - expectedCenterValue.X)
                + (circle.Y - expectedCenterValue.Y) * (circle.Y - expectedCenterValue.Y)) : 0d;
        var radiusPriorPassed = !radiusPriorApplied || Math.Abs(radiusPriorDeviation) <= effectiveRadiusPriorTolerance + 1e-9;
        var centerPriorPassed = !centerPriorApplied || centerPriorDeviation <= effectiveCenterPriorTolerance + 1e-9;
        var validPrior = priorApplied && radiusPriorPassed && centerPriorPassed;
        var unconstrainedRms = unconstrainedFit?.RmsError;
        var priorConflictTolerance = Math.Max(1e-6, 0.5 * Math.Max(effectiveRadiusPriorTolerance, effectiveCenterPriorTolerance));
        var priorConflictsWithData = unconstrainedRms is { } freeRms && priorApplied
            && result.RmsError > freeRms + priorConflictTolerance
            && result.RmsError > 2.0 * freeRms + 1e-12;
        if (priorConflictsWithData) validPrior = false;
        var arcRiskLevel = ArcRiskLevel(result.AngleCoverageDeg);
        string? smallArcViolation = smallArcPolicy switch
        {
            "auto" => arcRiskLevel == "highRisk" && !validPrior ? "small-arc-high-risk" : null,
            "requirePrior" => result.AngleCoverageDeg < 90 && !validPrior ? "small-arc-prior-required" : null,
            "reject" => result.AngleCoverageDeg < 45 ? "small-arc-high-risk" : null,
            "strict" => result.AngleCoverageDeg < 45
                ? validPrior ? null : "small-arc-high-risk"
                : result.AngleCoverageDeg < 90 && !validPrior ? "small-arc-prior-required" : null,
            _ => null
        };
        var smallArcWarnings = new List<string>();
        if (arcRiskLevel == "priorRecommended" && !validPrior) smallArcWarnings.Add("small-arc-prior-recommended");
        if (arcRiskLevel == "highRisk" && smallArcPolicy == "warn" && !validPrior) smallArcWarnings.Add("small-arc-high-risk");
        if (validPrior && arcRiskLevel is "highRisk" or "priorRecommended") smallArcWarnings.Add("small-arc-prior-constrained");

        var violations = new List<string>();
        var outlierRatio = points.Length > 0 ? (double)result.OutlierCount / points.Length : 0d;
        if (effectiveMinValidPoints > 0 && result.InlierCount < effectiveMinValidPoints) violations.Add("insufficient-inliers");
        if (minInlierRatio > 0 && result.InlierRatio < minInlierRatio - 1e-12) violations.Add("insufficient-inlier-ratio");
        if (effectiveMaxOutlierRatio > 0 && outlierRatio > effectiveMaxOutlierRatio + 1e-12) violations.Add("outlier-ratio-exceeded");
        if (effectiveMaxResidualLimit > 0 && result.RmsError > effectiveMaxResidualLimit + 1e-12) violations.Add("rms-exceeded");
        if (minAngleCoverage > 0 && result.AngleCoverageDeg + 1e-9 < minAngleCoverage) violations.Add("angle-coverage-insufficient");
        if (minRadius > 0 && circle.Radius + 1e-12 < minRadius) violations.Add("radius-below-min");
        if (maxRadius > 0 && circle.Radius > maxRadius + 1e-12) violations.Add("radius-above-max");
        if (minPointSpan > 0 && result.PointSpan + 1e-9 < minPointSpan) violations.Add("point-span-too-small");
        if (minInlierAngleCoverageDeg > 0 && result.AngleCoverageDeg + 1e-9 < minInlierAngleCoverageDeg) violations.Add("inlier-angle-coverage-insufficient");
        if (maxAngularGapDegLimit > 0 && result.MaxAngularGapDeg > maxAngularGapDegLimit + 1e-9) violations.Add("angular-gap-exceeded");
        if (maxCenterShift > 0 && result.CenterShift > maxCenterShift + 1e-9) violations.Add("center-shift-exceeded");
        if (maxConditionNumber > 0 && result.ConditionNumber > maxConditionNumber + 1e-9) violations.Add("condition-number-exceeded");
        if (priorConflictsWithData)
        {
            if (radiusPriorApplied) violations.Add("radius-prior-exceeded");
            else if (centerPriorApplied) violations.Add("center-prior-exceeded");
        }
        if (radiusPriorApplied && !radiusPriorPassed && !violations.Contains("radius-prior-exceeded")) violations.Add("radius-prior-exceeded");
        if (centerPriorApplied && !centerPriorPassed && !violations.Contains("center-prior-exceeded")) violations.Add("center-prior-exceeded");
        if (maxRadiusUncertainty > 0 && radiusUncertainty > maxRadiusUncertainty + 1e-12) violations.Add("radius-uncertainty-exceeded");
        if (maxCenterUncertainty > 0 && centerUncertainty > maxCenterUncertainty + 1e-12) violations.Add("center-uncertainty-exceeded");
        if (smallArcViolation is not null) violations.Add(smallArcViolation);
        var smallArcAccepted = smallArcViolation is null;

        var gatesEnabled = maxRms > 0 || minInlierCount > 0 || minInlierRatio > 0 || minAngleCoverage > 0
            || minRadius > 0 || maxRadius > 0 || minPointSpan > 0 || minInlierAngleCoverageDeg > 0
            || maxAngularGapDegLimit > 0 || maxCenterShift > 0 || maxConditionNumber > 0
            || expectedRadius > 0 || expectedCenter is not null || maxRadiusUncertainty > 0 || maxCenterUncertainty > 0
            || smallArcViolation is not null;
        var qualityPassed = violations.Count == 0;
        var fitFound = result.FitFound;
        var found = fitFound && qualityPassed;
        var reason = violations.Count == 0 ? "ok" : violations[0];
        var evaluationState = !gatesEnabled ? "not-evaluated" : qualityPassed ? "pass" : "fail";
        var coveragePassed = minAngleCoverage <= 0 || result.AngleCoverageDeg + 1e-9 >= minAngleCoverage;

        var inlierSources = result.InlierIndices.Select(index => index + 1).ToArray();
        var outlierSources = result.OutlierIndices.Select(index => index + 1).ToArray();
        var evidenceTruncated = points.Length > maxEvidencePoints;
        var inlierSourcesJson = System.Text.Json.JsonSerializer.Serialize(inlierSources.Take(maxEvidencePoints).ToArray());
        var outlierSourcesJson = System.Text.Json.JsonSerializer.Serialize(outlierSources.Take(maxEvidencePoints).ToArray());
        var evidence = new List<object>(Math.Min(points.Length, maxEvidencePoints));
        for (var i = 0; i < points.Length && i < maxEvidencePoints; i++)
        {
            var angle = Math.Atan2(points[i].Y - circle.Y, points[i].X - circle.X) * 180 / Math.PI;
            angle = ((angle % 360) + 360) % 360;
            evidence.Add(new
            {
                sourceIndex = i + 1,
                x = Math.Round(points[i].X, 6),
                y = Math.Round(points[i].Y, 6),
                residual = Math.Round(result.Residuals[i], 6),
                signedResidual = Math.Round(result.SignedResiduals[i], 6),
                angleDeg = Math.Round(angle, 4),
                isInlier = result.InlierMask[i],
                weight = inputWeights is null ? 1d : inputWeights[i]
            });
        }
        var pointResidualsJson = System.Text.Json.JsonSerializer.Serialize(evidence);
        var primaryCandidate = result.Candidates[0];
        var competition = EvaluateCompetition(result.Candidates, expectedRadius, expectedCenter);
        var candidateObjects = result.Candidates.Select((candidate, index) => new
        {
            index,
            isPrimary = index == 0,
            x = Math.Round(candidate.Circle.X, 6),
            y = Math.Round(candidate.Circle.Y, 6),
            radius = Math.Round(candidate.Circle.Radius, 6),
            inlierCount = candidate.InlierCount,
            pointCount = candidate.PointCount,
            outlierCount = candidate.OutlierCount,
            inlierRatio = Math.Round(candidate.InlierRatio, 6),
            rmsError = Math.Round(candidate.RmsError, 6),
            maxError = Math.Round(candidate.MaxError, 6),
            angleCoverageDeg = Math.Round(candidate.AngleCoverageDeg, 4),
            maxAngularGapDeg = Math.Round(candidate.MaxAngularGapDeg, 4),
            conditionNumber = Math.Round(candidate.ConditionNumber, 6),
            centerStdDevX = Math.Round(candidate.CenterStdDevX, 6),
            centerStdDevY = Math.Round(candidate.CenterStdDevY, 6),
            centerCovarianceXY = Math.Round(candidate.CenterCovarianceXY, 9),
            centerCovarianceYY = Math.Round(candidate.CenterCovarianceYY, 9),
            radiusStdDev = Math.Round(candidate.RadiusStdDev, 6),
            radiusConfidence = Math.Round(candidate.RadiusConfidence, 6),
            centerStability = Math.Round(candidate.CenterStability, 6),
            confidenceEllipseMajor = Math.Round(candidate.ConfidenceEllipseMajor, 6),
            confidenceEllipseMinor = Math.Round(candidate.ConfidenceEllipseMinor, 6),
            confidenceEllipseAngle = Math.Round(candidate.ConfidenceEllipseAngleDeg, 4),
            arcStartAngleDeg = Math.Round(candidate.ArcStartAngleDeg, 4),
            arcEndAngleDeg = Math.Round(candidate.ArcEndAngleDeg, 4),
            arcDirection = candidate.ArcDirection,
            isFullCircle = candidate.IsFullCircle,
            candidateScore = Math.Round(CandidateScore(candidate), 6),
            edgePolarity = CandidateEdgePolarity(index, result.Candidates),
            theoreticalRadiusDeviation = expectedRadius > 0 ? Math.Round(candidate.Circle.Radius - expectedRadius, 6) : (double?)null,
            expectedCenterDistancePx = expectedCenter is { } candidateExpectedCenter
                ? Math.Round(Math.Sqrt((candidate.Circle.X - candidateExpectedCenter.X) * (candidate.Circle.X - candidateExpectedCenter.X)
                    + (candidate.Circle.Y - candidateExpectedCenter.Y) * (candidate.Circle.Y - candidateExpectedCenter.Y)), 6) : (double?)null,
            centerConsistencyPx = index == 0 ? 0d
                : Math.Round(Math.Sqrt((candidate.Circle.X - primaryCandidate.Circle.X) * (candidate.Circle.X - primaryCandidate.Circle.X)
                    + (candidate.Circle.Y - primaryCandidate.Circle.Y) * (candidate.Circle.Y - primaryCandidate.Circle.Y)), 6),
            centerDistanceFromPrimary = index == 0 ? 0d
                : Math.Round(Math.Sqrt((candidate.Circle.X - primaryCandidate.Circle.X) * (candidate.Circle.X - primaryCandidate.Circle.X)
                    + (candidate.Circle.Y - primaryCandidate.Circle.Y) * (candidate.Circle.Y - primaryCandidate.Circle.Y)), 6),
            radiusDifferenceFromPrimary = Math.Round(candidate.Circle.Radius - primaryCandidate.Circle.Radius, 6)
        }).ToArray();
        var circleCandidatesJson = System.Text.Json.JsonSerializer.Serialize(candidateObjects);
        var qualityViolationsJson = System.Text.Json.JsonSerializer.Serialize(violations);
        var centerCovarianceJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            xx = Math.Round(result.CenterCovarianceXX, 9),
            xy = Math.Round(result.CenterCovarianceXY, 9),
            yy = Math.Round(result.CenterCovarianceYY, 9)
        });
        var confidenceEllipseJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            major = Math.Round(ellipse.Major, 6),
            minor = Math.Round(ellipse.Minor, 6),
            angleDeg = Math.Round(ellipse.AngleDeg, 4),
            level = ConfidenceEllipseLevel,
            covarianceXX = Math.Round(result.CenterCovarianceXX, 9),
            covarianceXY = Math.Round(result.CenterCovarianceXY, 9),
            covarianceYY = Math.Round(result.CenterCovarianceYY, 9)
        });
        var competitionJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            candidateCount = result.Candidates.Count,
            primaryRadius = Math.Round(circle.Radius, 6),
            primaryInlierCount = result.InlierCount,
            primaryRmsError = Math.Round(result.RmsError, 6),
            primaryScore = competition.PrimaryScore,
            hasRunnerUp = competition.HasRunnerUp,
            runnerUpRadius = competition.RunnerUpRadius,
            runnerUpInlierCount = competition.RunnerUpInlierCount,
            runnerUpRmsError = competition.RunnerUpRmsError,
            runnerUpCenterX = competition.RunnerUpCenterX,
            runnerUpCenterY = competition.RunnerUpCenterY,
            runnerUpScore = competition.RunnerUpScore,
            bestRunnerUpGap = competition.ScoreGap,
            candidateScoreGap = competition.ScoreGap,
            supportGap = competition.SupportGap,
            rmsGap = competition.RmsGap,
            candidateOverlapRatio = competition.OverlapRatio,
            concentric = competition.Concentric,
            centerConsistencyPx = competition.CenterDistance,
            runnerUpCenterConsistencyPx = competition.CenterDistance,
            radiusDifference = competition.RadiusDifference,
            primaryEdgePolarity = competition.PrimaryEdgePolarity,
            runnerUpEdgePolarity = competition.RunnerUpEdgePolarity,
            innerOuterPolarity = competition.InnerOuterPolarity,
            theoreticalRadiusDeviation = expectedRadius > 0 ? Math.Round(circle.Radius - expectedRadius, 6) : (double?)null,
            runnerUpTheoreticalRadiusDeviation = competition.RunnerUpTheoreticalRadiusDeviation,
            runnerUpExpectedCenterDistancePx = competition.RunnerUpExpectedCenterDistance,
            geometryClose = competition.GeometryClose,
            closeSupport = competition.CloseSupport,
            closeRms = competition.CloseRms,
            ambiguous = competition.Ambiguous,
            reviewStatus = competition.Ambiguous ? "review" : "ok"
        });
        var smallArcWarningsJson = System.Text.Json.JsonSerializer.Serialize(smallArcWarnings);
        var reviewReasons = new List<string>();
        if (competition.Ambiguous) reviewReasons.Add("ambiguous-candidates");
        foreach (var warning in smallArcWarnings) reviewReasons.Add(warning);
        var reviewStatus = reviewReasons.Count > 0 ? "review" : "ok";
        var needsReview = reviewReasons.Count > 0;
        var reviewReasonsJson = System.Text.Json.JsonSerializer.Serialize(reviewReasons);
        var primaryExpectedDistance = expectedCenter is { } expCenter
            ? Math.Sqrt((circle.X - expCenter.X) * (circle.X - expCenter.X) + (circle.Y - expCenter.Y) * (circle.Y - expCenter.Y)) : (double?)null;
        var theoreticalRadiusDeviation = expectedRadius > 0 ? circle.Radius - expectedRadius : (double?)null;

        var overlayPointLimit = MaxOverlayPoints;
        var overlayTruncated = result.InlierCount > overlayPointLimit || result.OutlierCount > overlayPointLimit;
        var diag = CoordinateValidation.Diagnostics(Type,
            ("pointCount", points.Length), ("inlierCount", result.InlierCount), ("outlierCount", result.OutlierCount),
            ("inlierRatio", result.InlierRatio), ("rmsError", result.RmsError), ("maxError", result.MaxError),
            ("allPointRmsError", result.AllPointRmsError), ("maxRmsError", maxRms),
            ("minInlierCount", minInlierCount), ("minInlierRatio", minInlierRatio),
            ("fitMethod", fitMethodOutput), ("outlierMethod", outlierMethod), ("outlierThreshold", outlierThreshold),
            ("outlierIterations", result.OutlierIterations), ("refinementIterations", result.RefinementIterations),
            ("keepBestConsensus", keepBestConsensus), ("allowMultipleRuns", allowMultipleRuns),
            ("seedInlierThresholdPx", seedTolerance), ("seedAttempts", seedAttempts),
            ("gatesEnabled", gatesEnabled), ("fitFound", fitFound), ("qualityPassed", qualityPassed),
            ("found", found), ("reason", reason), ("evaluationState", evaluationState),
            ("angleCoverageDeg", result.AngleCoverageDeg), ("allPointAngleCoverageDeg", result.AllPointAngleCoverageDeg),
            ("minAngleCoverageDeg", minAngleCoverage), ("minInlierAngleCoverageDeg", minInlierAngleCoverageDeg),
            ("coveragePassed", coveragePassed), ("maxAngularGapDeg", result.MaxAngularGapDeg),
            ("maxAngularGapDegLimit", maxAngularGapDegLimit), ("gapStartAngleDeg", result.GapStartAngleDeg),
            ("gapEndAngleDeg", result.GapEndAngleDeg), ("arcStartAngleDeg", result.ArcStartAngleDeg),
            ("arcEndAngleDeg", result.ArcEndAngleDeg), ("arcCoverageDeg", result.ArcCoverageDeg),
            ("arcDirection", result.ArcDirection), ("isFullCircle", result.IsFullCircle),
            ("pointSpan", result.PointSpan), ("minPointSpan", minPointSpan),
            ("conditionNumber", result.ConditionNumber), ("maxConditionNumber", maxConditionNumber),
            ("centerShift", result.CenterShift), ("maxCenterShift", maxCenterShift),
            ("centerStdDevX", result.CenterStdDevX), ("centerStdDevY", result.CenterStdDevY),
            ("radiusStdDev", result.RadiusStdDev), ("radiusConfidence", result.RadiusConfidence),
            ("centerStability", result.CenterStability),
            ("minRadius", minRadius), ("maxRadius", maxRadius),
            ("weightedFit", result.WeightedFit), ("weightedPointCount", result.WeightedPointCount), ("weightSum", result.WeightSum),
            ("maxCircles", maxCircles), ("circleSelection", selectionOutput), ("candidateCount", result.Candidates.Count),
            ("maxEvidencePoints", maxEvidencePoints), ("evidenceTruncated", evidenceTruncated),
            ("overlayPointLimit", overlayPointLimit), ("overlayTruncated", overlayTruncated),
            ("expectedRadius", expectedRadius), ("radiusPriorTolerance", effectiveRadiusPriorTolerance),
            ("radiusPriorApplied", radiusPriorApplied), ("radiusPriorDeviation", radiusPriorDeviation),
            ("radiusPriorPassed", radiusPriorPassed),
            ("expectedCenter", expectedCenter), ("centerPriorTolerance", effectiveCenterPriorTolerance),
            ("centerPriorApplied", centerPriorApplied), ("centerPriorDeviationPx", centerPriorDeviation),
            ("centerPriorPassed", centerPriorPassed), ("priorConstrainApplied", priorApplied), ("validPrior", validPrior),
            ("unconstrainedRmsError", unconstrainedRms), ("priorConflictsWithData", priorConflictsWithData),
            ("smallArcPolicy", smallArcPolicy), ("arcRiskLevel", arcRiskLevel), ("smallArcRiskLevel", arcRiskLevel),
            ("smallArcAccepted", smallArcAccepted), ("smallArcViolation", smallArcViolation),
            ("smallArcWarnings", smallArcWarnings), ("maxRadiusUncertainty", maxRadiusUncertainty),
            ("maxCenterUncertainty", maxCenterUncertainty), ("radiusUncertainty", radiusUncertainty),
            ("centerUncertainty", centerUncertainty),
            ("centerCovarianceXY", result.CenterCovarianceXY),
            ("confidenceEllipseMajor", ellipse.Major), ("confidenceEllipseMinor", ellipse.Minor),
            ("confidenceEllipseAngle", ellipse.AngleDeg), ("confidenceEllipseLevel", ConfidenceEllipseLevel),
            ("hasRunnerUp", competition.HasRunnerUp), ("runnerUpAmbiguous", competition.Ambiguous),
            ("bestRunnerUpGap", competition.ScoreGap), ("candidateOverlapRatio", competition.OverlapRatio),
            ("innerOuterPolarity", competition.InnerOuterPolarity),
            ("reviewStatus", reviewStatus), ("reviewReasons", reviewReasons),
            ("radius", circle.Radius), ("centerX", circle.X), ("centerY", circle.Y));

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["circle"] = VisionValue.Circle(circle),
            ["center"] = VisionValue.Point(new(circle.X, circle.Y)),
            ["radius"] = VisionValue.Double(circle.Radius),
            ["rmsError"] = VisionValue.Double(result.RmsError),
            ["maxError"] = VisionValue.Double(result.MaxError),
            ["allPointRmsError"] = VisionValue.Double(result.AllPointRmsError),
            ["inlierCount"] = VisionValue.Integer(result.InlierCount),
            ["pointCount"] = VisionValue.Integer(points.Length),
            ["outlierCount"] = VisionValue.Integer(result.OutlierCount),
            ["inlierRatio"] = VisionValue.Double(result.InlierRatio),
            ["found"] = VisionValue.Boolean(found),
            ["fitFound"] = VisionValue.Boolean(fitFound),
            ["qualityPassed"] = VisionValue.Boolean(qualityPassed),
            ["reason"] = VisionValue.String(reason),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["fitMethod"] = VisionValue.String(fitMethodOutput),
            ["outlierMethod"] = VisionValue.String(outlierMethod),
            ["outlierIterations"] = VisionValue.Integer(result.OutlierIterations),
            ["refinementIterations"] = VisionValue.Integer(result.RefinementIterations),
            ["seedInlierThresholdPx"] = VisionValue.Double(seedTolerance),
            ["seedAttempts"] = VisionValue.Integer(seedAttempts),
            ["angleCoverageDeg"] = VisionValue.Double(result.AngleCoverageDeg),
            ["coveragePassed"] = VisionValue.Boolean(coveragePassed),
            ["inlierAngleCoverageDeg"] = VisionValue.Double(result.AngleCoverageDeg),
            ["allPointAngleCoverageDeg"] = VisionValue.Double(result.AllPointAngleCoverageDeg),
            ["maxAngularGapDeg"] = VisionValue.Double(result.MaxAngularGapDeg),
            ["gapStartAngleDeg"] = VisionValue.Double(result.GapStartAngleDeg),
            ["gapEndAngleDeg"] = VisionValue.Double(result.GapEndAngleDeg),
            ["arcStartAngleDeg"] = VisionValue.Double(result.ArcStartAngleDeg),
            ["arcEndAngleDeg"] = VisionValue.Double(result.ArcEndAngleDeg),
            ["arcCoverageDeg"] = VisionValue.Double(result.ArcCoverageDeg),
            ["arcDirection"] = VisionValue.String(result.ArcDirection),
            ["isFullCircle"] = VisionValue.Boolean(result.IsFullCircle),
            ["pointSpan"] = VisionValue.Double(result.PointSpan),
            ["conditionNumber"] = VisionValue.Double(result.ConditionNumber),
            ["centerShift"] = VisionValue.Double(result.CenterShift),
            ["centerStdDevX"] = VisionValue.Double(result.CenterStdDevX),
            ["centerStdDevY"] = VisionValue.Double(result.CenterStdDevY),
            ["centerStdX"] = VisionValue.Double(result.CenterStdDevX),
            ["centerStdY"] = VisionValue.Double(result.CenterStdDevY),
            ["radiusStdDev"] = VisionValue.Double(result.RadiusStdDev),
            ["centerCovariance"] = VisionValue.String(centerCovarianceJson),
            ["centerCovarianceXY"] = VisionValue.Double(result.CenterCovarianceXY),
            ["confidenceEllipseMajor"] = VisionValue.Double(ellipse.Major),
            ["confidenceEllipseMinor"] = VisionValue.Double(ellipse.Minor),
            ["confidenceEllipseAngle"] = VisionValue.Double(ellipse.AngleDeg),
            ["confidenceEllipseLevel"] = VisionValue.Double(ConfidenceEllipseLevel),
            ["confidenceEllipseJson"] = VisionValue.String(confidenceEllipseJson),
            ["radiusUncertainty"] = VisionValue.Double(radiusUncertainty),
            ["centerUncertainty"] = VisionValue.Double(centerUncertainty),
            ["radiusConfidence"] = VisionValue.Double(result.RadiusConfidence),
            ["centerStability"] = VisionValue.Double(result.CenterStability),
            ["expectedRadius"] = VisionValue.Double(expectedRadius),
            ["radiusPriorApplied"] = VisionValue.Boolean(radiusPriorApplied),
            ["radiusPriorTolerance"] = VisionValue.Double(effectiveRadiusPriorTolerance),
            ["radiusPriorDeviation"] = VisionValue.Double(radiusPriorDeviation),
            ["radiusPriorWithinTolerance"] = VisionValue.Boolean(radiusPriorPassed),
            ["centerPriorApplied"] = VisionValue.Boolean(centerPriorApplied),
            ["centerPriorTolerance"] = VisionValue.Double(effectiveCenterPriorTolerance),
            ["centerPriorDeviationPx"] = VisionValue.Double(centerPriorDeviation),
            ["centerPriorWithinTolerance"] = VisionValue.Boolean(centerPriorPassed),
            ["priorApplied"] = VisionValue.Boolean(priorApplied),
            ["priorConsistentWithData"] = VisionValue.Boolean(!priorConflictsWithData),
            ["priorConflictsWithData"] = VisionValue.Boolean(priorConflictsWithData),
            ["unconstrainedRmsError"] = VisionValue.Double(unconstrainedRms ?? 0d),
            ["smallArcPolicy"] = VisionValue.String(smallArcPolicy),
            ["arcRiskLevel"] = VisionValue.String(arcRiskLevel),
            ["smallArcRiskLevel"] = VisionValue.String(arcRiskLevel),
            ["smallArcRisk"] = VisionValue.String(arcRiskLevel),
            ["smallArcAccepted"] = VisionValue.Boolean(smallArcAccepted),
            ["smallArcReason"] = VisionValue.String(smallArcViolation ?? "ok"),
            ["smallArcWarningsJson"] = VisionValue.String(smallArcWarningsJson),
            ["maxRadiusUncertainty"] = VisionValue.Double(maxRadiusUncertainty),
            ["maxCenterUncertainty"] = VisionValue.Double(maxCenterUncertainty),
            ["theoreticalRadiusDeviation"] = VisionValue.Double(theoreticalRadiusDeviation ?? 0d),
            ["radiusDeviationFromExpected"] = VisionValue.Double(theoreticalRadiusDeviation ?? 0d),
            ["runnerUpCandidateCount"] = VisionValue.Integer(Math.Max(0, result.Candidates.Count - 1)),
            ["bestRunnerUpGap"] = VisionValue.Double(competition.ScoreGap),
            ["candidateScoreGap"] = VisionValue.Double(competition.ScoreGap),
            ["runnerUpGap"] = VisionValue.Double(competition.ScoreGap),
            ["topTwoCandidateGap"] = VisionValue.Double(competition.ScoreGap),
            ["supportGap"] = VisionValue.Integer(competition.SupportGap),
            ["rmsGap"] = VisionValue.Double(competition.RmsGap),
            ["runnerUpCandidateOverlap"] = VisionValue.Double(competition.OverlapRatio),
            ["candidateOverlapRatio"] = VisionValue.Double(competition.OverlapRatio),
            ["candidateOverlap"] = VisionValue.Double(competition.OverlapRatio),
            ["circleOverlapRatio"] = VisionValue.Double(competition.OverlapRatio),
            ["concentricWithRunnerUp"] = VisionValue.Boolean(competition.Concentric),
            ["centerConsistencyPx"] = VisionValue.Double(competition.CenterDistance),
            ["centerConsistency"] = VisionValue.Double(competition.CenterDistance),
            ["runnerUpCenterConsistencyPx"] = VisionValue.Double(competition.CenterDistance),
            ["expectedCenterDistancePx"] = VisionValue.Double(primaryExpectedDistance ?? 0d),
            ["innerOuterPolarity"] = VisionValue.String(competition.InnerOuterPolarity),
            ["edgePolarity"] = VisionValue.String(competition.PrimaryEdgePolarity),
            ["primaryEdgePolarity"] = VisionValue.String(competition.PrimaryEdgePolarity),
            ["runnerUpEdgePolarity"] = VisionValue.String(competition.RunnerUpEdgePolarity),
            ["runnerUpRadius"] = VisionValue.Double(competition.RunnerUpRadius ?? 0d),
            ["runnerUpInlierCount"] = VisionValue.Integer(competition.RunnerUpInlierCount ?? 0),
            ["runnerUpRmsError"] = VisionValue.Double(competition.RunnerUpRmsError ?? 0d),
            ["runnerUpTheoreticalRadiusDeviation"] = VisionValue.Double(competition.RunnerUpTheoreticalRadiusDeviation ?? 0d),
            ["runnerUpExpectedCenterDistancePx"] = VisionValue.Double(competition.RunnerUpExpectedCenterDistance ?? 0d),
            ["ambiguousCandidates"] = VisionValue.Boolean(competition.Ambiguous),
            ["candidateAmbiguity"] = VisionValue.Boolean(competition.Ambiguous),
            ["candidateAmbiguous"] = VisionValue.Boolean(competition.Ambiguous),
            ["reviewStatus"] = VisionValue.String(reviewStatus),
            ["review"] = VisionValue.Boolean(needsReview),
            ["reviewRequired"] = VisionValue.Boolean(needsReview),
            ["needsReview"] = VisionValue.Boolean(needsReview),
            ["reviewReasonsJson"] = VisionValue.String(reviewReasonsJson),
            ["competitionJson"] = VisionValue.String(competitionJson),
            ["candidateCount"] = VisionValue.Integer(result.Candidates.Count),
            ["circleCandidatesJson"] = VisionValue.String(circleCandidatesJson),
            ["inlierSourceIndicesJson"] = VisionValue.String(inlierSourcesJson),
            ["outlierSourceIndicesJson"] = VisionValue.String(outlierSourcesJson),
            ["pointResidualsJson"] = VisionValue.String(pointResidualsJson),
            ["evidenceTruncated"] = VisionValue.Boolean(evidenceTruncated),
            ["qualityViolationsJson"] = VisionValue.String(qualityViolationsJson),
            ["weightedFit"] = VisionValue.Boolean(result.WeightedFit),
            ["weightedPointCount"] = VisionValue.Integer(result.WeightedPointCount),
            ["weightSum"] = VisionValue.Double(result.WeightSum),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["pointCount"] = points.Length,
            ["x"] = Math.Round(circle.X, 6), ["y"] = Math.Round(circle.Y, 6), ["radius"] = Math.Round(circle.Radius, 6),
            ["rmsError"] = Math.Round(result.RmsError, 6), ["maxError"] = Math.Round(result.MaxError, 6),
            ["allPointRmsError"] = Math.Round(result.AllPointRmsError, 6),
            ["inlierCount"] = result.InlierCount, ["outlierCount"] = result.OutlierCount,
            ["inlierRatio"] = Math.Round(result.InlierRatio, 6),
            ["fitMethod"] = fitMethodOutput, ["outlierMethod"] = outlierMethod,
            ["outlierIterations"] = result.OutlierIterations, ["refinementIterations"] = result.RefinementIterations,
            ["seedInlierThresholdPx"] = Math.Round(seedTolerance, 4), ["seedAttempts"] = seedAttempts,
            ["angleCoverageDeg"] = Math.Round(result.AngleCoverageDeg, 4),
            ["maxAngularGapDeg"] = Math.Round(result.MaxAngularGapDeg, 4),
            ["arcStartAngleDeg"] = Math.Round(result.ArcStartAngleDeg, 4),
            ["arcEndAngleDeg"] = Math.Round(result.ArcEndAngleDeg, 4),
            ["arcDirection"] = result.ArcDirection, ["isFullCircle"] = result.IsFullCircle,
            ["pointSpan"] = Math.Round(result.PointSpan, 6),
            ["conditionNumber"] = Math.Round(result.ConditionNumber, 6),
            ["centerShift"] = Math.Round(result.CenterShift, 6),
            ["centerStdDevX"] = Math.Round(result.CenterStdDevX, 6),
            ["centerStdDevY"] = Math.Round(result.CenterStdDevY, 6),
            ["centerStdX"] = Math.Round(result.CenterStdDevX, 6),
            ["centerStdY"] = Math.Round(result.CenterStdDevY, 6),
            ["centerCovarianceXY"] = Math.Round(result.CenterCovarianceXY, 9),
            ["radiusStdDev"] = Math.Round(result.RadiusStdDev, 6),
            ["confidenceEllipseMajor"] = Math.Round(ellipse.Major, 6),
            ["confidenceEllipseMinor"] = Math.Round(ellipse.Minor, 6),
            ["confidenceEllipseAngle"] = Math.Round(ellipse.AngleDeg, 4),
            ["confidenceEllipseLevel"] = ConfidenceEllipseLevel,
            ["centerUncertainty"] = Math.Round(centerUncertainty, 6),
            ["radiusUncertainty"] = Math.Round(radiusUncertainty, 6),
            ["radiusConfidence"] = Math.Round(result.RadiusConfidence, 6),
            ["centerStability"] = Math.Round(result.CenterStability, 6),
            ["expectedRadius"] = expectedRadius,
            ["radiusPriorApplied"] = radiusPriorApplied,
            ["radiusPriorDeviation"] = Math.Round(radiusPriorDeviation, 6),
            ["centerPriorApplied"] = centerPriorApplied,
            ["centerPriorDeviationPx"] = Math.Round(centerPriorDeviation, 6),
            ["priorApplied"] = priorApplied,
            ["priorConsistentWithData"] = !priorConflictsWithData,
            ["smallArcPolicy"] = smallArcPolicy,
            ["arcRiskLevel"] = arcRiskLevel,
            ["smallArcRiskLevel"] = arcRiskLevel,
            ["smallArcAccepted"] = smallArcAccepted,
            ["smallArcReason"] = smallArcViolation ?? "ok",
            ["smallArcWarnings"] = smallArcWarnings,
            ["theoreticalRadiusDeviation"] = theoreticalRadiusDeviation is { } theoreticalValue ? Math.Round(theoreticalValue, 6) : null,
            ["bestRunnerUpGap"] = competition.ScoreGap,
            ["candidateOverlapRatio"] = competition.OverlapRatio,
            ["innerOuterPolarity"] = competition.InnerOuterPolarity,
            ["centerConsistencyPx"] = competition.CenterDistance,
            ["ambiguousCandidates"] = competition.Ambiguous,
            ["reviewStatus"] = reviewStatus,
            ["reviewRequired"] = needsReview,
            ["reviewReasons"] = reviewReasons,
            ["candidateCount"] = result.Candidates.Count,
            ["coveragePassed"] = coveragePassed,
            ["weightedFit"] = result.WeightedFit,
            ["fitFound"] = fitFound, ["qualityPassed"] = qualityPassed,
            ["found"] = found, ["reason"] = reason, ["evaluationState"] = evaluationState,
            ["algorithmBackend"] = "managed", ["diagnostics"] = diag
        };

        var unified = new UnifiedGeometryFitResult(
            GeometryType: "circle",
            Found: found,
            Center: new UnifiedGeometryPoint(circle.X, circle.Y),
            Radius: circle.Radius,
            SemiMajor: null,
            SemiMinor: null,
            Angle: null,
            Length: null,
            StartPoint: null,
            EndPoint: null,
            Residual: result.RmsError,
            MaxResidual: result.MaxError,
            InlierRatio: result.InlierRatio,
            OutlierRatio: outlierRatio,
            Confidence: result.RadiusConfidence,
            Uncertainty: new UnifiedGeometryUncertainty(result.CenterStdDevX, result.CenterStdDevY, Radius: result.RadiusStdDev),
            PointCount: points.Length,
            InlierCount: result.InlierCount,
            OutlierCount: result.OutlierCount,
            MinValidPoints: effectiveMinValidPoints,
            MaxResidualLimit: effectiveMaxResidualLimit,
            FitMethod: fitMethodOutput,
            IsDegenerate: result.IsDegenerate,
            DegenerateReason: result.IsDegenerate ? result.FailureReason : "none",
            FailureReason: found ? "none" : reason,
            CoordinateSystem: meta.CoordinateSystem,
            CalibrationVersion: meta.CalibrationVersion,
            PointSource: meta.PointSource,
            RoiCropped: meta.RoiCropped);
        UnifiedGeometryFitHelper.ApplyToOutputsAndSummary(outputs, summary, unified);

        var overlays = BuildOverlays(result, points);
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
    }

    private static List<VisionOverlay> BuildOverlays(CircleFitting.CircleFitResult result, VisionPoint2D[] points)
    {
        var overlays = new List<VisionOverlay>();
        var circle = result.Circle;
        overlays.Add(new VisionOverlay("fit-circle", VisionOverlayType.Circle,
            X: circle.X, Y: circle.Y, Radius: circle.Radius, Stroke: "#52c41a", StrokeWidth: 2.5,
            Label: $"R={circle.Radius:0.###}"));
        overlays.Add(new VisionOverlay("fit-center", VisionOverlayType.Point,
            X: circle.X, Y: circle.Y, Stroke: "#ff4d4f", StrokeWidth: 2));
        if (result.RmsError > 0 && circle.Radius > result.RmsError)
        {
            overlays.Add(new VisionOverlay("fit-error-band-outer", VisionOverlayType.Circle,
                X: circle.X, Y: circle.Y, Radius: circle.Radius + result.RmsError, Stroke: "#8c8c8c", StrokeWidth: 1));
            overlays.Add(new VisionOverlay("fit-error-band-inner", VisionOverlayType.Circle,
                X: circle.X, Y: circle.Y, Radius: Math.Max(0, circle.Radius - result.RmsError), Stroke: "#8c8c8c", StrokeWidth: 1));
        }
        if (!result.IsFullCircle && result.ArcCoverageDeg > 0)
        {
            overlays.Add(new VisionOverlay("fit-arc-coverage", VisionOverlayType.Polyline,
                Points: SampleArc(circle.X, circle.Y, circle.Radius, result.ArcStartAngleDeg, result.ArcCoverageDeg),
                Stroke: "#1677ff", StrokeWidth: 1.5, Label: $"coverage {result.ArcCoverageDeg:0.#}°"));
        }
        if (!result.IsFullCircle && result.MaxAngularGapDeg > 0)
        {
            overlays.Add(new VisionOverlay("fit-max-gap", VisionOverlayType.Polyline,
                Points: SampleArc(circle.X, circle.Y, circle.Radius, result.GapStartAngleDeg, result.MaxAngularGapDeg),
                Stroke: "#fa8c16", StrokeWidth: 1.5, Label: $"gap {result.MaxAngularGapDeg:0.#}°"));
        }

        var inlierShown = 0;
        var outlierShown = 0;
        for (var i = 0; i < points.Length; i++)
        {
            if (result.InlierMask[i])
            {
                if (inlierShown < MaxOverlayPoints)
                    overlays.Add(new VisionOverlay($"fit-inlier-{i}", VisionOverlayType.Point,
                        X: points[i].X, Y: points[i].Y, Stroke: "#52c41a", StrokeWidth: 1.5));
                inlierShown++;
            }
            else
            {
                if (outlierShown < MaxOverlayPoints)
                    overlays.Add(new VisionOverlay($"fit-outlier-{i}", VisionOverlayType.Point,
                        X: points[i].X, Y: points[i].Y, Stroke: "#ff4d4f", StrokeWidth: 1.5));
                outlierShown++;
            }
        }

        if (result.InlierIndices.Length > 0)
        {
            var worstIndex = result.InlierIndices[0];
            for (var i = 1; i < result.InlierIndices.Length; i++)
            {
                var index = result.InlierIndices[i];
                if (result.Residuals[index] > result.Residuals[worstIndex]) worstIndex = index;
            }
            var point = points[worstIndex];
            var dx = point.X - circle.X;
            var dy = point.Y - circle.Y;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance > 1e-12)
            {
                var projection = new VisionPoint2D(
                    circle.X + dx / distance * circle.Radius,
                    circle.Y + dy / distance * circle.Radius);
                overlays.Add(new VisionOverlay("fit-max-residual-line", VisionOverlayType.Line,
                    X: point.X, Y: point.Y, X2: projection.X, Y2: projection.Y, Stroke: "#faad14", StrokeWidth: 1.5));
            }
            overlays.Add(new VisionOverlay("fit-max-residual", VisionOverlayType.Point,
                X: point.X, Y: point.Y, Stroke: "#faad14", StrokeWidth: 3,
                Label: $"max {result.MaxError:0.###}"));
        }

        for (var i = 1; i < result.Candidates.Count; i++)
        {
            var candidate = result.Candidates[i];
            overlays.Add(new VisionOverlay($"fit-circle-candidate-{i}", VisionOverlayType.Circle,
                X: candidate.Circle.X, Y: candidate.Circle.Y, Radius: candidate.Circle.Radius,
                Stroke: "#597ef7", StrokeWidth: 1.5));
        }
        return overlays;
    }

    private static IReadOnlyList<VisionOverlayPoint> SampleArc(double cx, double cy, double radius, double startDeg, double sweepDeg)
    {
        var sweep = Math.Clamp(sweepDeg, 0, 360);
        var segments = Math.Clamp((int)Math.Ceiling(sweep / 5), 8, 128);
        var points = new VisionOverlayPoint[segments + 1];
        for (var i = 0; i <= segments; i++)
        {
            var angle = (startDeg + sweep * i / segments) * Math.PI / 180;
            points[i] = new VisionOverlayPoint(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
        }
        return points;
    }
}
