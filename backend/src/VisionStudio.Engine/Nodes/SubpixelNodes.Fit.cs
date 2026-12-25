using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// measure.fitEllipse: deterministic RANSAC seed → Taubin algebraic fit → geometric-distance IRLS
/// refinement with Huber/Tukey loss, coverage/arc diagnostics, uncertainty and stable failure reasons.
/// Quality-gate failures keep the fitted geometry so the caller can inspect residuals; degenerate
/// inputs return found=false with a machine-readable reason instead of throwing.
/// </summary>
public sealed class FitEllipseNode : IVisionNodeExecutor
{
    public string Type => "measure.fitEllipse";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var contours = context.Require<IReadOnlyList<VisionContour>>("contours");
        if (contours.Count == 0)
            throw new InvalidOperationException("Ellipse fitting requires at least one contour; the input list is empty.");

        var selectBy = node.GetString("selectBy", "largest").Trim().ToLowerInvariant();
        var index = node.GetInt("index", 0);
        if (selectBy is not ("largest" or "smallest" or "first" or "last" or "index"))
            throw new InvalidOperationException("measure.fitEllipse selectBy must be largest, smallest, first, last or index.");
        if (selectBy == "index" && (index < 0 || index >= contours.Count))
            throw new InvalidOperationException($"measure.fitEllipse index {index} is out of range for {contours.Count} contour(s).");
        var selectedIndex = selectBy switch
        {
            "smallest" => IndexOfExtreme(contours, x => x.Area, ascending: true),
            "first" => 0,
            "last" => contours.Count - 1,
            "index" => index,
            _ => IndexOfExtreme(contours, x => x.Area, ascending: false)
        };
        var contour = contours[selectedIndex];

        var maxRms = Gate(node, "maxRmsError", 0, 100000);
        var maxRadial = Gate(node, "maxRadialError", 0, 100000);
        var minCoverage = Gate(node, "minCoverageDeg", 0, 359);
        var legacyCoverage = Gate(node, "minAngleCoverageDeg", 0, 359);
        if (minCoverage <= 0) minCoverage = legacyCoverage;
        var maxGap = Gate(node, "maxAngularGapDeg", 0, 359);
        var minMajorAxis = Gate(node, "minMajorAxis", 0, 100000);
        var minMinorAxis = Gate(node, "minMinorAxis", 0, 100000);
        var minAxisRatio = Gate(node, "minAxisRatio", 0, 100000);
        var maxAxisRatio = Gate(node, "maxAxisRatio", 0, 100000);
        // Legacy eccentricity gate: e = sqrt(1 - (b/a)^2) => a/b = 1/sqrt(1-e^2).
        var legacyEccentricity = Gate(node, "maxEccentricity", 0, 1);
        if (maxAxisRatio <= 0 && legacyEccentricity > 0)
            maxAxisRatio = legacyEccentricity >= 1 ? 100000 : 1 / Math.Sqrt(1 - legacyEccentricity * legacyEccentricity);
        var minPointSpan = Gate(node, "minPointSpan", 0, 100000);
        // 退化椭圆检测：超过该轴比视为近退化并拒绝（保留几何供复核）；0 关闭。默认 10000 只拦截极端压扁的伪椭圆。
        var degenerateAxisRatio = Gate(node, "degenerateAxisRatio", 0, 10_000_000);
        if (degenerateAxisRatio is > 0 and < 1)
            throw new InvalidOperationException("measure.fitEllipse degenerateAxisRatio must be 0 (off) or >= 1.");
        var maxEstimatedTiltDeg = Gate(node, "maxEstimatedTiltDeg", 0, 90);
        var minInlierRatio = node.GetDouble("minInlierRatio", 0.5);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is <= 0 or > 1)
            throw new InvalidOperationException("measure.fitEllipse minInlierRatio must be within (0,1].");
        var fitMethod = node.GetString("fitMethod", "auto").Trim().ToLowerInvariant();
        if (fitMethod is not ("auto" or "ransac" or "taubin" or "ams" or "fitzgibbon" or "geometric" or "legacy"))
            throw new InvalidOperationException("measure.fitEllipse fitMethod must be auto, ransac, taubin, ams, fitzgibbon, geometric or legacy.");
        var loss = node.GetString("loss", "huber").Trim().ToLowerInvariant();
        if (loss is not ("huber" or "tukey" or "none"))
            throw new InvalidOperationException("measure.fitEllipse loss must be huber, tukey or none.");
        var iterations = node.GetInt("maxIterations", 60);
        if (iterations is < 1 or > 1000) throw new InvalidOperationException("measure.fitEllipse maxIterations must be within 1..1000.");
        var ransacIterations = node.GetInt("ransacIterations", 100);
        if (ransacIterations is < 1 or > 2000) throw new InvalidOperationException("measure.fitEllipse ransacIterations must be within 1..2000.");
        var outlierThreshold = Gate(node, "outlierThreshold", 0, 100000);
        var minInlierCount = node.GetInt("minInlierCount", 5);
        if (minInlierCount is < 5 or > 100000) throw new InvalidOperationException("measure.fitEllipse minInlierCount must be within 5..100000.");
        var nearCircleMinorRatio = node.GetDouble("nearCircleMinorRatio", 0.98);
        if (!double.IsFinite(nearCircleMinorRatio) || nearCircleMinorRatio is < 0.5 or > 1)
            throw new InvalidOperationException("measure.fitEllipse nearCircleMinorRatio must be within 0.5..1.");
        var weightSource = node.GetString("weightSource", "").Trim();
        var showOverlays = node.GetBool("showPointOverlays", true);

        var meta = UnifiedGeometryFitHelper.ResolveMetadata(context, node, "contours", minInlierCount);
        var effectiveMaxRms = maxRms > 0 ? maxRms : meta.MaxResidualLimit;
        var effectiveMinValidPoints = meta.MinValidPoints > 0 ? meta.MinValidPoints : minInlierCount;
        var effectiveMaxOutlierRatio = meta.MaxOutlierRatio;

        var weights = string.IsNullOrEmpty(weightSource) ? null : ReadWeights(contour, weightSource);
        var options = new EllipseFitOptions(fitMethod, loss, iterations, ransacIterations, outlierThreshold,
            effectiveMinValidPoints, minInlierRatio, nearCircleMinorRatio, minPointSpan, weights);
        var fit = EllipseFitAlgorithms.Fit(contour.Points, options, cancellationToken);
        var geometry = fit.Geometry ?? new EllipseGeometry(0, 0, 0, 0, 0);
        var width = geometry.SemiMajor * 2;
        var height = geometry.SemiMinor * 2;
        var angle = geometry.AngleDeg;
        var angleMod180 = NormalizeMod180(angle);
        var axisRatio = height > 0 ? width / height : 0;
        var rectangle = new VisionRectangle2D(geometry.CenterX, geometry.CenterY, width, height, angle);
        var arc = fit.Arc;
        var ellipse = new EllipseGeometry(geometry.CenterX, geometry.CenterY, width / 2, height / 2, angle);
        var residuals = fit.Residuals;
        var rmsError = residuals.Count == 0 || !fit.Fitted ? 0 : Math.Sqrt(residuals.Sum(value => value * value) / residuals.Count);
        var maxRadialError = residuals.Count == 0 || !fit.Fitted ? 0 : residuals.Max();

        var angleConvention = "image-y-down; angleDeg measured from +X toward +Y (clockwise on screen) along the major axis, normalized to [0,180)";
        var angleDirection = "cw-positive-on-screen";
        var minorMajorRatio = width > 1e-12 ? height / width : 0d;
        var rmsPassed = effectiveMaxRms <= 0 || rmsError <= effectiveMaxRms;
        var totalPts = contour.Points.Count;
        var inlierRatioVal = fit.Fitted && totalPts > 0 ? (double)fit.InlierMask.Count(x => x) / totalPts : 0d;
        var outlierRatioVal = totalPts > 0 ? 1d - inlierRatioVal : 0d;
        var outlierRatioPassed = effectiveMaxOutlierRatio <= 0 || outlierRatioVal <= effectiveMaxOutlierRatio + 1e-12;
        var minValidPassed = effectiveMinValidPoints <= 0 || !fit.Fitted || fit.InlierMask.Count(x => x) >= effectiveMinValidPoints;
        var radialPassed = maxRadial <= 0 || maxRadialError <= maxRadial;
        var coveragePassed = minCoverage <= 0 || arc.CoverageDeg + 1e-9 >= minCoverage;
        var gapPassed = maxGap <= 0 || arc.MaxAngularGapDeg <= maxGap + 1e-9;
        var coverageSufficient = coveragePassed && gapPassed;
        var coverageReason = !fit.Fitted ? "not-fitted"
            : !coveragePassed ? "coverage-below-min"
            : !gapPassed ? "max-angular-gap-exceeded" : "ok";
        var majorPassed = minMajorAxis <= 0 || width + 1e-9 >= minMajorAxis;
        var minorPassed = minMinorAxis <= 0 || height + 1e-9 >= minMinorAxis;
        var ratioPassed = minAxisRatio <= 0 || axisRatio + 1e-9 >= minAxisRatio;
        var maxRatioPassed = maxAxisRatio <= 0 || axisRatio <= maxAxisRatio + 1e-9;
        var axisRatioPassed = ratioPassed && maxRatioPassed;
        var degenerateExceeded = fit.Fitted && degenerateAxisRatio > 0 && axisRatio > degenerateAxisRatio + 1e-9;
        var isDegenerate = degenerateExceeded || (!fit.Fitted &&
            fit.Reason is "axis-degenerate" or "near-collinear" or "ill-conditioned" or "non-finite-result");
        var degenerateReason = !isDegenerate ? "none" : fit.Fitted ? "extreme-axis-ratio" : fit.Reason;
        var estimatedTiltDeg = fit.Fitted && minorMajorRatio > 0
            ? Math.Acos(Math.Clamp(minorMajorRatio, 0, 1)) * 180 / Math.PI : 0d;
        var perspectiveDistortionRatio = fit.Fitted ? Math.Clamp(1 - minorMajorRatio, 0, 1) : 0d;
        var perspectiveSeverity = !fit.Fitted ? "unknown"
            : estimatedTiltDeg < 15 ? "none"
            : estimatedTiltDeg < 35 ? "mild"
            : estimatedTiltDeg < 55 ? "moderate" : "strong";
        var perspectiveDistortionSuspected = fit.Fitted && !fit.IsNearCircle && estimatedTiltDeg >= 15;
        var tiltAnglePassed = maxEstimatedTiltDeg <= 0 || !fit.Fitted || estimatedTiltDeg <= maxEstimatedTiltDeg + 1e-9;
        var gatesEnabled = effectiveMaxRms > 0 || maxRadial > 0 || minCoverage > 0 || maxGap > 0 || minMajorAxis > 0 ||
                           minMinorAxis > 0 || minAxisRatio > 0 || maxAxisRatio > 0 ||
                           degenerateExceeded || maxEstimatedTiltDeg > 0 || effectiveMaxOutlierRatio > 0 || meta.MinValidPoints > 0;
        var gateFound = rmsPassed && radialPassed && coveragePassed && gapPassed && majorPassed && minorPassed &&
                        axisRatioPassed && !degenerateExceeded && tiltAnglePassed && outlierRatioPassed && minValidPassed;
        var found = fit.Fitted && gateFound;
        var reason = !fit.Fitted ? fit.Reason
            : degenerateExceeded ? "degenerate-ellipse"
            : !minValidPassed ? "insufficient-inliers"
            : !outlierRatioPassed ? "outlier-ratio-exceeded"
            : !rmsPassed ? "rms-exceeded"
            : !radialPassed ? "radial-error-exceeded"
            : !coveragePassed ? "insufficient-coverage"
            : !gapPassed ? "max-angular-gap-exceeded"
            : !majorPassed ? "major-axis-below-minimum"
            : !minorPassed ? "minor-axis-below-minimum"
            : !axisRatioPassed ? "axis-ratio-out-of-range"
            : !tiltAnglePassed ? "tilt-angle-exceeded" : "ok";
        var evaluationState = !fit.Fitted || gatesEnabled ? (found ? "pass" : "fail") : "not-evaluated";
        var inlierIndices = Enumerable.Range(0, residuals.Count).Where(i => fit.InlierMask[i]).ToArray();
        var outlierIndices = Enumerable.Range(0, residuals.Count).Where(i => !fit.InlierMask[i]).ToArray();
        var uncertainty = fit.Uncertainty ?? new EllipseUncertainty(0, 0, 0, 0, 90, "unavailable", "[[0,0],[0,0]]", "[[0,0],[0,0]]", 0);
        var centerUncertaintyPx = Math.Sqrt(uncertainty.CenterStdDevX * uncertainty.CenterStdDevX +
                                            uncertainty.CenterStdDevY * uncertainty.CenterStdDevY);
        var angleRadians = angle * Math.PI / 180;
        var majorAxisUnitX = Math.Cos(angleRadians);
        var majorAxisUnitY = Math.Sin(angleRadians);
        var majorAxisStart = new VisionPoint2D(geometry.CenterX - majorAxisUnitX * geometry.SemiMajor,
            geometry.CenterY - majorAxisUnitY * geometry.SemiMajor);
        var majorAxisEnd = new VisionPoint2D(geometry.CenterX + majorAxisUnitX * geometry.SemiMajor,
            geometry.CenterY + majorAxisUnitY * geometry.SemiMajor);
        var residualsJson = fit.Fitted
            ? JsonSerializer.Serialize(residuals.Select(value => Math.Round(value, 6)).ToArray())
            : "[]";
        var meanResidual = fit.Fitted && residuals.Count > 0 ? residuals.Average() : 0d;
        var inlierResiduals = fit.Fitted ? inlierIndices.Select(index => residuals[index]).ToArray() : [];
        var inlierResidualRms = inlierResiduals.Length > 0
            ? Math.Sqrt(inlierResiduals.Sum(value => value * value) / inlierResiduals.Length) : 0d;
        var inlierResidualMax = inlierResiduals.Length > 0 ? inlierResiduals.Max() : 0d;
        var outlierThresholdUsed = fit.Fitted ? fit.OutlierThresholdUsed : outlierThreshold;
        var outlierThresholdSource = outlierThreshold > 0 ? "parameter" : fit.Fitted ? "auto" : "none";
        var perspectiveDiagnosticsJson = JsonSerializer.Serialize(new
        {
            model = "orthographic-tilt-approximation",
            fitted = fit.Fitted,
            axisRatio = Math.Round(axisRatio, 6),
            minorMajorRatio = Math.Round(minorMajorRatio, 6),
            foreshorteningRatio = Math.Round(minorMajorRatio, 6),
            estimatedTiltDeg = Math.Round(estimatedTiltDeg, 4),
            perspectiveDistortionRatio = Math.Round(perspectiveDistortionRatio, 6),
            severity = perspectiveSeverity,
            suspected = perspectiveDistortionSuspected,
            angleDeg = Math.Round(angle, 4),
            angleConvention,
            majorAxis = Math.Round(width, 6),
            minorAxis = Math.Round(height, 6),
            center = new { x = Math.Round(geometry.CenterX, 6), y = Math.Round(geometry.CenterY, 6) },
            assumptions = "A single 2D ellipse cannot separate a true ellipse from a tilted/perspective-projected circle; tilt is the orthographic estimate acos(minor/major). Use calibrated pose or multi-view for metric 3D interpretation.",
            gateMaxEstimatedTiltDeg = maxEstimatedTiltDeg,
            tiltAnglePassed
        });

        var overlays = BuildOverlays(contour.Points, rectangle, ellipse, arc, fit.InlierMask, uncertainty,
            showOverlays, fit.IsNearCircle);
        var diag = CoordinateValidation.Diagnostics(Type,
            ("selectedIndex", selectedIndex), ("candidateCount", contours.Count), ("selectBy", selectBy),
            ("selectionMetric", "contour-area"), ("pointCount", contour.Points.Count),
            ("fitMethod", fit.MethodUsed), ("loss", loss), ("maxIterations", iterations),
            ("ransacIterations", fit.RansacIterations), ("refinementIterations", fit.RefinementIterations),
            ("outlierThreshold", outlierThreshold), ("outlierThresholdUsed", outlierThresholdUsed),
            ("outlierThresholdSource", outlierThresholdSource),
            ("minInlierCount", minInlierCount), ("minInlierRatio", minInlierRatio),
            ("weightSource", weightSource), ("duplicateCount", fit.DuplicateCount), ("uniquePointCount", fit.UniquePointCount),
            ("dataSpan", fit.DataSpan), ("inlierCount", inlierIndices.Length), ("outlierCount", outlierIndices.Length),
            ("center", $"{geometry.CenterX:0.###},{geometry.CenterY:0.###}"),
            ("width", width), ("height", height), ("majorAxis", width), ("minorAxis", height),
            ("angleDeg", angle), ("angleMod180", angleMod180),
            ("angleConvention", angleConvention), ("angleDirection", angleDirection),
            ("majorAxisUnitX", majorAxisUnitX), ("majorAxisUnitY", majorAxisUnitY),
            ("axisRatio", axisRatio), ("minorMajorRatio", minorMajorRatio), ("axisRatioPassed", axisRatioPassed),
            ("degenerateAxisRatio", degenerateAxisRatio), ("isDegenerate", isDegenerate), ("degenerateReason", degenerateReason),
            ("rmsError", rmsError), ("maxRadialError", maxRadialError), ("meanResidual", meanResidual),
            ("inlierResidualRms", inlierResidualRms), ("inlierResidualMax", inlierResidualMax),
            ("residualDefinition", "newton-nearest-ellipse-distance"),
            ("maxRmsError", maxRms), ("maxRadialErrorLimit", maxRadial),
            ("coverageDeg", arc.CoverageDeg), ("maxAngularGapDeg", arc.MaxAngularGapDeg),
            ("coverageSufficient", coverageSufficient), ("coverageReason", coverageReason),
            ("estimatedTiltDeg", estimatedTiltDeg), ("perspectiveDistortionRatio", perspectiveDistortionRatio),
            ("perspectiveSeverity", perspectiveSeverity), ("perspectiveDistortionSuspected", perspectiveDistortionSuspected),
            ("maxEstimatedTiltDeg", maxEstimatedTiltDeg), ("tiltAnglePassed", tiltAnglePassed),
            ("startAngleDeg", arc.StartAngleDeg), ("endAngleDeg", arc.EndAngleDeg), ("arcDirection", arc.ArcDirection),
            ("minCoverageDeg", minCoverage), ("maxAngularGapDegLimit", maxGap),
            ("coveragePassed", coveragePassed), ("gapPassed", gapPassed),
            ("isNearCircle", fit.IsNearCircle), ("angleValid", fit.AngleValid), ("shape", fit.Shape),
            ("nearCircleMinorRatio", nearCircleMinorRatio), ("angleUncertainty", uncertainty.AngleUncertainty),
            ("centerStdDevX", uncertainty.CenterStdDevX), ("centerStdDevY", uncertainty.CenterStdDevY),
            ("centerUncertaintyPx", centerUncertaintyPx),
            ("majorAxisStdDev", uncertainty.MajorAxisStdDev), ("minorAxisStdDev", uncertainty.MinorAxisStdDev),
            ("angleStdDev", uncertainty.AngleStdDev), ("confidence", uncertainty.Confidence),
            ("centerCovariance", uncertainty.CenterCovariance), ("axisCovariance", uncertainty.AxisCovariance),
            ("gatesEnabled", gatesEnabled), ("found", found), ("reason", reason), ("evaluationState", evaluationState),
            ("count", contours.Count));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["contours"] = VisionValue.Contours(contours),
            ["rectangle"] = VisionValue.Rectangle(rectangle),
            ["center"] = VisionValue.Point(new VisionPoint2D(geometry.CenterX, geometry.CenterY)),
            ["centerX"] = VisionValue.Double(geometry.CenterX),
            ["centerY"] = VisionValue.Double(geometry.CenterY),
            ["pose"] = VisionValue.Pose(new VisionPose2D(geometry.CenterX, geometry.CenterY, angle)),
            ["width"] = VisionValue.Double(width),
            ["height"] = VisionValue.Double(height),
            ["majorAxis"] = VisionValue.Double(width),
            ["minorAxis"] = VisionValue.Double(height),
            ["angle"] = VisionValue.Double(angle),
            ["angleMod180"] = VisionValue.Double(angleMod180),
            ["angleConvention"] = VisionValue.String(angleConvention),
            ["angleDirection"] = VisionValue.String(angleDirection),
            ["majorAxisUnitX"] = VisionValue.Double(majorAxisUnitX),
            ["majorAxisUnitY"] = VisionValue.Double(majorAxisUnitY),
            ["majorAxisStart"] = VisionValue.Point(majorAxisStart),
            ["majorAxisEnd"] = VisionValue.Point(majorAxisEnd),
            ["semiMajor"] = VisionValue.Double(geometry.SemiMajor),
            ["semiMinor"] = VisionValue.Double(geometry.SemiMinor),
            ["axisPolarityKnown"] = VisionValue.Boolean(false),
            ["axisRatio"] = VisionValue.Double(axisRatio),
            ["minorMajorRatio"] = VisionValue.Double(minorMajorRatio),
            ["axisRatioPassed"] = VisionValue.Boolean(axisRatioPassed),
            ["isDegenerate"] = VisionValue.Boolean(isDegenerate),
            ["degenerateReason"] = VisionValue.String(degenerateReason),
            ["rmsError"] = VisionValue.Double(rmsError),
            ["maxRadialError"] = VisionValue.Double(maxRadialError),
            ["meanResidual"] = VisionValue.Double(meanResidual),
            ["inlierResidualRms"] = VisionValue.Double(inlierResidualRms),
            ["inlierResidualMax"] = VisionValue.Double(inlierResidualMax),
            ["residualsJson"] = VisionValue.String(residualsJson),
            ["outlierThresholdUsed"] = VisionValue.Double(outlierThresholdUsed),
            ["outlierThresholdSource"] = VisionValue.String(outlierThresholdSource),
            ["coverageSufficient"] = VisionValue.Boolean(coverageSufficient),
            ["coverageReason"] = VisionValue.String(coverageReason),
            ["estimatedTiltDeg"] = VisionValue.Double(estimatedTiltDeg),
            ["perspectiveDistortionRatio"] = VisionValue.Double(perspectiveDistortionRatio),
            ["perspectiveSeverity"] = VisionValue.String(perspectiveSeverity),
            ["perspectiveDistortionSuspected"] = VisionValue.Boolean(perspectiveDistortionSuspected),
            ["tiltAnglePassed"] = VisionValue.Boolean(tiltAnglePassed),
            ["perspectiveDiagnosticsJson"] = VisionValue.String(perspectiveDiagnosticsJson),
            ["angleCoverageDeg"] = VisionValue.Double(arc.CoverageDeg),
            ["coverageDeg"] = VisionValue.Double(arc.CoverageDeg),
            ["startAngleDeg"] = VisionValue.Double(arc.StartAngleDeg),
            ["endAngleDeg"] = VisionValue.Double(arc.EndAngleDeg),
            ["maxAngularGapDeg"] = VisionValue.Double(arc.MaxAngularGapDeg),
            ["arcDirection"] = VisionValue.String(arc.ArcDirection),
            ["gapStartDeg"] = VisionValue.Double(arc.GapStartDeg),
            ["gapEndDeg"] = VisionValue.Double(arc.GapEndDeg),
            ["supportPointCount"] = VisionValue.Integer(arc.SupportPointCount),
            ["inlierCount"] = VisionValue.Integer(inlierIndices.Length),
            ["outlierCount"] = VisionValue.Integer(outlierIndices.Length),
            ["inlierPointIndicesJson"] = VisionValue.String(Json(indices: inlierIndices)),
            ["outlierPointIndicesJson"] = VisionValue.String(Json(indices: outlierIndices)),
            ["isNearCircle"] = VisionValue.Boolean(fit.IsNearCircle),
            ["angleValid"] = VisionValue.Boolean(fit.AngleValid),
            ["shape"] = VisionValue.String(fit.Shape),
            ["angleUncertainty"] = VisionValue.String(uncertainty.AngleUncertainty),
            ["centerStdDevX"] = VisionValue.Double(uncertainty.CenterStdDevX),
            ["centerStdDevY"] = VisionValue.Double(uncertainty.CenterStdDevY),
            ["centerUncertaintyPx"] = VisionValue.Double(centerUncertaintyPx),
            ["majorAxisStdDev"] = VisionValue.Double(uncertainty.MajorAxisStdDev),
            ["minorAxisStdDev"] = VisionValue.Double(uncertainty.MinorAxisStdDev),
            ["angleStdDev"] = VisionValue.Double(uncertainty.AngleStdDev),
            ["centerCovariance"] = VisionValue.String(uncertainty.CenterCovariance),
            ["axisCovariance"] = VisionValue.String(uncertainty.AxisCovariance),
            ["confidence"] = VisionValue.Double(uncertainty.Confidence),
            ["coveragePassed"] = VisionValue.Boolean(coveragePassed),
            ["gapPassed"] = VisionValue.Boolean(gapPassed),
            ["eccentricity"] = VisionValue.Double(Math.Sqrt(Math.Max(0, 1 - (height * height) / Math.Max(1e-18, width * width)))),
            ["eccentricityPassed"] = VisionValue.Boolean(ratioPassed && maxRatioPassed),
            ["rejectedPointCount"] = VisionValue.Integer(outlierIndices.Length),
            ["rejectedPointIndicesJson"] = VisionValue.String(Json(indices: outlierIndices)),
            ["selectedIndex"] = VisionValue.Integer(selectedIndex),
            ["candidateCount"] = VisionValue.Integer(contours.Count),
            ["selectionMetric"] = VisionValue.String("contour-area"),
            ["fitMethod"] = VisionValue.String(fit.MethodUsed),
            ["fitIterations"] = VisionValue.Integer(fit.RefinementIterations),
            ["duplicateCount"] = VisionValue.Integer(fit.DuplicateCount),
            ["found"] = VisionValue.Boolean(found),
            ["reason"] = VisionValue.String(reason),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["count"] = VisionValue.Integer(contours.Count),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>
        {
            ["selectedIndex"] = selectedIndex, ["selectBy"] = selectBy, ["selectionMetric"] = "contour-area",
            ["candidateCount"] = contours.Count, ["center"] = $"{geometry.CenterX:0.###},{geometry.CenterY:0.###}",
            ["width"] = Math.Round(width, 3), ["height"] = Math.Round(height, 3),
            ["majorAxis"] = Math.Round(width, 3), ["minorAxis"] = Math.Round(height, 3),
            ["angleDeg"] = Math.Round(angle, 3), ["angleMod180"] = Math.Round(angleMod180, 3),
            ["angleDirection"] = angleDirection,
            ["axisRatio"] = Math.Round(axisRatio, 4), ["axisRatioPassed"] = axisRatioPassed,
            ["isDegenerate"] = isDegenerate, ["degenerateReason"] = degenerateReason,
            ["rmsError"] = Math.Round(rmsError, 4), ["maxRadialError"] = Math.Round(maxRadialError, 4),
            ["inlierResidualRms"] = Math.Round(inlierResidualRms, 6),
            ["outlierThresholdUsed"] = Math.Round(outlierThresholdUsed, 6),
            ["coverageDeg"] = Math.Round(arc.CoverageDeg, 3),
            ["maxAngularGapDeg"] = Math.Round(arc.MaxAngularGapDeg, 3),
            ["coverageSufficient"] = coverageSufficient, ["coverageReason"] = coverageReason,
            ["estimatedTiltDeg"] = Math.Round(estimatedTiltDeg, 4),
            ["perspectiveSeverity"] = perspectiveSeverity,
            ["perspectiveDistortionSuspected"] = perspectiveDistortionSuspected,
            ["centerUncertaintyPx"] = Math.Round(centerUncertaintyPx, 6),
            ["isNearCircle"] = fit.IsNearCircle, ["angleValid"] = fit.AngleValid,
            ["inlierCount"] = inlierIndices.Length, ["outlierCount"] = outlierIndices.Length,
            ["confidence"] = Math.Round(uncertainty.Confidence, 4),
            ["fitMethod"] = fit.MethodUsed, ["residualDefinition"] = "newton-nearest-ellipse-distance",
            ["found"] = found, ["reason"] = reason, ["evaluationState"] = evaluationState,
            ["pointCount"] = contour.Points.Count, ["diagnostics"] = diag
        };
        var unified = new UnifiedGeometryFitResult(
            GeometryType: "ellipse",
            Found: found,
            Center: fit.Fitted ? new UnifiedGeometryPoint(geometry.CenterX, geometry.CenterY) : null,
            Radius: null,
            SemiMajor: fit.Fitted ? geometry.SemiMajor : null,
            SemiMinor: fit.Fitted ? geometry.SemiMinor : null,
            Angle: fit.Fitted ? angle : null,
            Length: null,
            StartPoint: null,
            EndPoint: null,
            Residual: rmsError,
            MaxResidual: maxRadialError,
            InlierRatio: inlierRatioVal,
            OutlierRatio: outlierRatioVal,
            Confidence: fit.Fitted ? uncertainty.Confidence : 0d,
            Uncertainty: fit.Fitted
                ? new UnifiedGeometryUncertainty(
                    uncertainty.CenterStdDevX,
                    uncertainty.CenterStdDevY,
                    SemiMajor: uncertainty.MajorAxisStdDev * 0.5,
                    SemiMinor: uncertainty.MinorAxisStdDev * 0.5,
                    Angle: uncertainty.AngleStdDev)
                : null,
            PointCount: totalPts,
            InlierCount: inlierIndices.Length,
            OutlierCount: outlierIndices.Length,
            MinValidPoints: effectiveMinValidPoints,
            MaxResidualLimit: effectiveMaxRms,
            FitMethod: fit.MethodUsed,
            IsDegenerate: isDegenerate,
            DegenerateReason: degenerateReason,
            FailureReason: found ? "none" : reason,
            CoordinateSystem: meta.CoordinateSystem,
            CalibrationVersion: meta.CalibrationVersion,
            PointSource: meta.PointSource,
            RoiCropped: meta.RoiCropped);
        UnifiedGeometryFitHelper.ApplyToOutputsAndSummary(outputs, summary, unified);

        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
    }

    private static double Gate(NodeDefinition node, string key, double minimum, double maximum)
    {
        var value = node.GetDouble(key, 0);
        if (!double.IsFinite(value) || value < minimum || value > maximum)
            throw new InvalidOperationException($"measure.fitEllipse {key} must be finite within {minimum}..{maximum} (0 disables).");
        return value;
    }

    private static IReadOnlyList<double>? ReadWeights(VisionContour contour, string source)
    {
        if (contour.Attributes is not null && contour.Attributes.TryGetValue(source, out var values) && values.Count == contour.Points.Count)
            return values;
        throw new InvalidOperationException($"measure.fitEllipse weightSource '{source}' is missing or has a different length than the contour.");
    }

    private static double NormalizeMod180(double angle)
    {
        var value = angle % 180;
        return value < 0 ? value + 180 : value;
    }

    private static string Json(int[] indices) => JsonSerializer.Serialize(indices);

    private static int IndexOfExtreme(IReadOnlyList<VisionContour> contours, Func<VisionContour, double> key, bool ascending)
    {
        var best = 0;
        for (var i = 1; i < contours.Count; i++)
        {
            var compare = key(contours[i]).CompareTo(key(contours[best]));
            if (ascending ? compare < 0 : compare > 0) best = i;
        }
        return best;
    }

    private static List<VisionOverlay> BuildOverlays(
        IReadOnlyList<VisionPoint2D> points, VisionRectangle2D rectangle, EllipseGeometry ellipse,
        EllipseArcInfo arc, IReadOnlyList<bool> mask, EllipseUncertainty uncertainty, bool showPoints, bool nearCircle)
    {
        var overlays = new List<VisionOverlay>
        {
            new("fit-ellipse-rect", VisionOverlayType.Rectangle,
                Label: $"{rectangle.Width:0.#}x{rectangle.Height:0.#}@{rectangle.AngleDeg:0.#}deg{(nearCircle ? " near-circle" : "")}",
                X: rectangle.X, Y: rectangle.Y, Width: rectangle.Width, Height: rectangle.Height,
                AngleDeg: rectangle.AngleDeg, Stroke: "#722ed1", StrokeWidth: 2),
            new("fit-ellipse-center", VisionOverlayType.Point,
                Label: "center", X: ellipse.CenterX, Y: ellipse.CenterY, Stroke: "#722ed1", StrokeWidth: 2)
        };
        var radians = ellipse.AngleDeg * Math.PI / 180;
        var cos = Math.Cos(radians); var sin = Math.Sin(radians);
        var majorX = ellipse.SemiMajor * cos; var majorY = ellipse.SemiMajor * sin;
        var minorX = -ellipse.SemiMinor * sin; var minorY = ellipse.SemiMinor * cos;
        overlays.Add(new VisionOverlay("fit-ellipse-major-axis", VisionOverlayType.Line,
            X: ellipse.CenterX - majorX, Y: ellipse.CenterY - majorY,
            X2: ellipse.CenterX + majorX, Y2: ellipse.CenterY + majorY, Stroke: "#722ed1", StrokeWidth: 1.5));
        overlays.Add(new VisionOverlay("fit-ellipse-minor-axis", VisionOverlayType.Line,
            X: ellipse.CenterX - minorX, Y: ellipse.CenterY - minorY,
            X2: ellipse.CenterX + minorX, Y2: ellipse.CenterY + minorY, Stroke: "#597ef7", StrokeWidth: 1.5));
        overlays.Add(new VisionOverlay("fit-ellipse-angle", VisionOverlayType.Text,
            X: ellipse.CenterX + majorX * 1.1, Y: ellipse.CenterY + majorY * 1.1,
            Label: nearCircle ? $"angle invalid ({ellipse.AngleDeg:0.#}deg, near circle)" : $"{ellipse.AngleDeg:0.#}deg",
            Stroke: "#722ed1"));
        overlays.Add(SampleArc("fit-ellipse-support-arc", ellipse, arc.StartAngleDeg, arc.EndAngleDeg, "#52c41a", 1.5));
        if (arc.MaxAngularGapDeg > 1)
            overlays.Add(SampleArc("fit-ellipse-gap-arc", ellipse, arc.GapEndDeg, arc.GapStartDeg, "#faad14", 1.5));
        if (uncertainty.MajorAxisStdDev > 0 && uncertainty.MinorAxisStdDev > 0)
            overlays.Add(new VisionOverlay("fit-ellipse-error-band", VisionOverlayType.Rectangle,
                X: ellipse.CenterX, Y: ellipse.CenterY, Width: rectangle.Width + 2 * uncertainty.MajorAxisStdDev,
                Height: rectangle.Height + 2 * uncertainty.MinorAxisStdDev, AngleDeg: ellipse.AngleDeg,
                Stroke: "#d3adf7", StrokeWidth: 1));
        if (showPoints)
        {
            const int limit = 256;
            for (var i = 0; i < points.Count && i < limit; i++)
            {
                var inlier = i < mask.Count && mask[i];
                overlays.Add(new VisionOverlay($"fit-ellipse-{(inlier ? "inlier" : "outlier")}-{i}", VisionOverlayType.Point,
                    X: points[i].X, Y: points[i].Y, Stroke: inlier ? "#52c41a" : "#f5222d", StrokeWidth: 1.5));
            }
        }
        return overlays;
    }

    private static VisionOverlay SampleArc(string id, EllipseGeometry ellipse, double fromDeg, double toDeg, string stroke, double width)
    {
        var span = toDeg - fromDeg;
        while (span < 0) span += 360;
        var steps = Math.Clamp((int)Math.Ceiling(span / 5), 2, 96);
        var points = Enumerable.Range(0, steps + 1).Select(index =>
        {
            var t = (fromDeg + span * index / (double)steps) * Math.PI / 180;
            var x = ellipse.SemiMajor * Math.Cos(t); var y = ellipse.SemiMinor * Math.Sin(t);
            var radians = ellipse.AngleDeg * Math.PI / 180;
            return new VisionOverlayPoint(
                ellipse.CenterX + x * Math.Cos(radians) - y * Math.Sin(radians),
                ellipse.CenterY + x * Math.Sin(radians) + y * Math.Cos(radians));
        }).ToArray();
        return new VisionOverlay(id, VisionOverlayType.Polyline, Points: points, Stroke: stroke, StrokeWidth: width);
    }
}
