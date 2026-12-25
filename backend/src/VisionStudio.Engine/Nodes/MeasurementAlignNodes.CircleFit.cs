using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 固定半径拟合（measure.fitCircleFixedRadius）：半径已知，只解圆心。
/// 在归一化坐标下用加权 Späth 定点迭代最小化 Σw(‖p−c‖−R)²，半径全程不参与优化；
/// 额外输出圆心协方差、半径偏差/系统性误差、最大角间隙与自由拟合对照指标。
/// </summary>
public sealed class FixedRadiusCircleFitNode : IVisionNodeExecutor
{
    public string Type => "measure.fitCircleFixedRadius";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var points = context.Require<IReadOnlyList<VisionPoint2D>>("points");
        var meta = UnifiedGeometryFitHelper.ResolveMetadata(context, node, "points", node.GetInt("minInlierCount", 3));
        var outlierMethod = (node.GetString("outlierMethod", "none") ?? "none").Trim().ToLowerInvariant();
        if (outlierMethod is not ("none" or "ransac" or "huber" or "tukey"))
            throw new InvalidOperationException("measure.fitCircleFixedRadius outlierMethod must be none, ransac, huber or tukey.");
        if (points.Count < 3)
            return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                "circle", $"fixedRadius-{outlierMethod}", points.Count, "insufficient-points", false, "none", meta));
        for (var i = 0; i < points.Count; i++)
        {
            if (!double.IsFinite(points[i].X) || !double.IsFinite(points[i].Y))
                return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                    "circle", $"fixedRadius-{outlierMethod}", points.Count, "non-finite-points", true, "non-finite-coordinates", meta));
        }

        var radius = node.GetDouble("radius", 50);
        if (!double.IsFinite(radius) || radius is <= 0 or > 10_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius radius must be finite within (0, 10000000].");

        var maxRms = node.GetDouble("maxRmsError", 0);
        if (!double.IsFinite(maxRms) || maxRms is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius maxRmsError must be within 0..1000000 (0 disables).");

        var maxIterations = node.GetInt("maxIterations", 100);
        if (maxIterations is < 1 or > 1000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius maxIterations must be within 1..1000.");

        // 新名字与实测输出 maxRadialError 解耦；旧参数名保留为别名。
        var maxRadial = node.GetDouble("maxAllowedRadialError", node.GetDouble("maxRadialError", 0));
        if (!double.IsFinite(maxRadial) || maxRadial is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius maxAllowedRadialError must be within 0..1000000 (0 disables).");
        var minArcCoverage = node.GetDouble("minArcCoverageDeg", 0);
        if (!double.IsFinite(minArcCoverage) || minArcCoverage is < 0 or > 359)
            throw new InvalidOperationException("measure.fitCircleFixedRadius minArcCoverageDeg must be within 0..359 (0 disables).");
        var maxAngularGapLimit = node.GetDouble("maxAngularGapDeg", 0);
        if (!double.IsFinite(maxAngularGapLimit) || maxAngularGapLimit is < 0 or > 360)
            throw new InvalidOperationException("measure.fitCircleFixedRadius maxAngularGapDeg must be within 0..360 (0 disables).");
        var maxCenterUncertainty = node.GetDouble("maxCenterUncertainty", 0);
        if (!double.IsFinite(maxCenterUncertainty) || maxCenterUncertainty is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius maxCenterUncertainty must be within 0..1000000 (0 disables).");

        var tolerance = node.GetDouble("tolerancePx", 1e-6);
        if (!double.IsFinite(tolerance) || tolerance is <= 0 or > 1)
            throw new InvalidOperationException("measure.fitCircleFixedRadius tolerancePx must be within (0, 1].");

        // 固定半径误差范围：maxAllowedRadialError 管外侧（too far），minAllowedRadialError 管内侧（too close）；
        // minAllowedRadialError=0 沿用旧语义，与 maxAllowedRadialError 对称。
        var minAllowedRadialError = node.GetDouble("minAllowedRadialError", 0);
        if (!double.IsFinite(minAllowedRadialError) || minAllowedRadialError is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius minAllowedRadialError must be within 0..1000000 (0 disables/uses maxAllowedRadialError).");

        var ransacThresholdPx = node.GetDouble("ransacThresholdPx", 1.0);
        if (outlierMethod == "ransac" && (!double.IsFinite(ransacThresholdPx) || ransacThresholdPx is <= 0 or > 1_000_000))
            throw new InvalidOperationException("measure.fitCircleFixedRadius ransacThresholdPx must be finite within (0, 1000000].");
        var ransacIterations = node.GetInt("ransacIterations", 200);
        if (ransacIterations is < 1 or > 100_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius ransacIterations must be within 1..100000.");
        var ransacConfidence = node.GetDouble("ransacConfidence", 0.99);
        if (!double.IsFinite(ransacConfidence) || ransacConfidence is <= 0 or >= 1)
            throw new InvalidOperationException("measure.fitCircleFixedRadius ransacConfidence must be within (0, 1).");
        var minInlierCount = node.GetInt("minInlierCount", 3);
        if (minInlierCount is < 3 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius minInlierCount must be within 3..1000000.");
        var randomSeed = node.GetInt("randomSeed", 0);
        if (randomSeed < 0)
            throw new InvalidOperationException("measure.fitCircleFixedRadius randomSeed must be >= 0.");
        var centerPriorWeight = node.GetDouble("centerPriorWeight", 0);
        if (!double.IsFinite(centerPriorWeight) || centerPriorWeight is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius centerPriorWeight must be within 0..1000000 (0 disables).");
        var radiusDeviationWarningRatio = node.GetDouble("radiusDeviationWarningRatio", 0.02);
        if (!double.IsFinite(radiusDeviationWarningRatio) || radiusDeviationWarningRatio is < 0 or > 1)
            throw new InvalidOperationException("measure.fitCircleFixedRadius radiusDeviationWarningRatio must be within 0..1.");

        VisionPoint2D? centerPrior = null;
        if (context.TryGetValue("centerPrior", out var centerPriorValue))
        {
            centerPrior = centerPriorValue.Require<VisionPoint2D>("centerPrior");
            if (!double.IsFinite(centerPrior.Value.X) || !double.IsFinite(centerPrior.Value.Y))
                throw new InvalidOperationException("measure.fitCircleFixedRadius centerPrior must be finite.");
        }
        if (centerPriorWeight > 0 && centerPrior is null)
            throw new InvalidOperationException("measure.fitCircleFixedRadius centerPriorWeight > 0 requires the centerPrior input port.");

        if (points.Count < 3)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(
                $"fixed-radius fit needs at least 3 points, got {points.Count}", points.Count, radius, timer));
        }

        double[]? inputWeights = null;
        if (context.TryGetValue("weights", out var weightsValue))
        {
            var weightList = weightsValue.Require<IReadOnlyList<double>>("weights");
            if (weightList.Count != points.Count)
                throw new InvalidOperationException(
                    $"measure.fitCircleFixedRadius weights length ({weightList.Count}) must match the number of fit points ({points.Count}).");
            inputWeights = new double[weightList.Count];
            for (var i = 0; i < weightList.Count; i++)
            {
                var weight = weightList[i];
                if (!double.IsFinite(weight) || weight < 0)
                    throw new InvalidOperationException("measure.fitCircleFixedRadius weights must be finite and >= 0.");
                inputWeights[i] = weight;
            }
        }
        var fitPoints = new CircleFitting.CirclePoint[points.Count];
        for (var i = 0; i < points.Count; i++)
            fitPoints[i] = new CircleFitting.CirclePoint(points[i].X, points[i].Y, inputWeights is null ? 1d : inputWeights[i]);

        CircleFitting.FixedRadiusFitResult result;
        try
        {
            result = CircleFitting.FitFixedRadius(fitPoints, radius, new CircleFitting.FixedRadiusFitOptions
            {
                MaxIterations = maxIterations,
                TolerancePx = tolerance,
                OutlierMethod = outlierMethod,
                RansacThresholdPx = ransacThresholdPx,
                RansacIterations = ransacIterations,
                RansacConfidence = ransacConfidence,
                MinInlierCount = minInlierCount,
                RandomSeed = randomSeed,
                CenterPrior = centerPrior,
                CenterPriorWeight = centerPriorWeight
            }, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(ex.Message, points.Count, radius, timer));
        }

        var circle = result.Circle;
        var residuals = result.SignedResiduals;
        var outerRadialLimit = maxRadial;
        var innerRadialLimit = minAllowedRadialError > 0 ? minAllowedRadialError : maxRadial;
        var tooCloseCount = 0;
        var tooFarCount = 0;
        if (innerRadialLimit > 0 || outerRadialLimit > 0)
        {
            for (var i = 0; i < residuals.Length; i++)
            {
                if (result.InlierMask is { } mask && i < mask.Length && !mask[i]) continue;
                var signed = residuals[i];
                if (innerRadialLimit > 0 && signed < -innerRadialLimit) tooCloseCount++;
                else if (outerRadialLimit > 0 && signed > outerRadialLimit) tooFarCount++;
            }
        }
        var halfSweepRad = Math.Max(1e-9, result.AngleCoverageDeg / 2 * Math.PI / 180);
        var lever = Math.Max(1e-9, 1 - Math.Cos(halfSweepRad));
        var centerUncertaintyPx = result.RmsError / lever;
        var arcCoverageOk = minArcCoverage <= 0 || result.AngleCoverageDeg + 1e-9 >= minArcCoverage;
        var angularGapOk = maxAngularGapLimit <= 0 || result.MaxAngularGapDeg + 1e-9 <= maxAngularGapLimit;
        var observabilityOk = maxCenterUncertainty <= 0 || centerUncertaintyPx <= maxCenterUncertainty;
        var rmsPassed = maxRms <= 0 || result.RmsError <= maxRms + 1e-12;
        var radialPassed = (innerRadialLimit <= 0 || tooCloseCount == 0) && (outerRadialLimit <= 0 || tooFarCount == 0);
        var gatesEnabled = maxRms > 0 || maxRadial > 0 || minAllowedRadialError > 0
            || minArcCoverage > 0 || maxAngularGapLimit > 0 || maxCenterUncertainty > 0;
        var withinTolerance = rmsPassed && radialPassed && arcCoverageOk && angularGapOk && observabilityOk;
        // 未收敛的圆心只是迭代历史最优，不能参与判定；收敛后才看公差。
        var fitFound = result.Converged;
        var qualityPassed = withinTolerance;
        var found = fitFound && withinTolerance;
        var reason = !result.Converged ? "not-converged"
            : !arcCoverageOk ? "arc-coverage-insufficient"
            : !angularGapOk ? "angular-gap-exceeded"
            : !observabilityOk ? "center-observability-weak"
            : !rmsPassed ? "rms-exceeded"
            : !radialPassed ? "radial-error-exceeded" : "ok";
        var evaluationState = !result.Converged ? "fail" : !gatesEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";
        var centerCovarianceJson = JsonSerializer.Serialize(new
        {
            xx = Math.Round(result.CenterCovarianceXX, 9),
            xy = Math.Round(result.CenterCovarianceXY, 9),
            yy = Math.Round(result.CenterCovarianceYY, 9)
        });
        var freeAvailable = result.FittedFreeRadius.HasValue;
        var fittedFreeRadius = result.FittedFreeRadius ?? 0;
        var fixedRadiusDeviation = result.FixedRadiusDeviation ?? 0;
        var radiusConsistency = result.RadiusConsistency ?? 0;
        var activePointCount = result.InlierCount + result.OutlierCount;
        var inlierRatio = activePointCount > 0 ? result.InlierCount / (double)activePointCount : 0d;
        var radiusDeviation = result.FixedRadiusDeviation ?? result.MeanSignedError;
        var radiusDeviationSource = result.FixedRadiusDeviation.HasValue ? "free-fit" : "mean-radial-residual";
        var radiusDeviationPct = radius > 1e-12 ? radiusDeviation / radius * 100d : 0d;

        var warnings = new List<Dictionary<string, object?>>();
        if (result.FittedFreeRadius.HasValue && result.FixedRadiusDeviation is { } fixedDeviation)
        {
            var freeRms = result.FreeRmsError ?? result.RmsError;
            var warnThreshold = Math.Max(3d * freeRms, radiusDeviationWarningRatio * radius);
            if (Math.Abs(fixedDeviation) > warnThreshold + 1e-9)
            {
                warnings.Add(new Dictionary<string, object?>
                {
                    ["code"] = "fixed-radius-deviates-from-fit",
                    ["message"] = "Fixed radius deviates from the free-fit radius well beyond residual noise; verify the known radius.",
                    ["fixedRadius"] = radius,
                    ["fittedFreeRadius"] = Math.Round(fittedFreeRadius, 6),
                    ["deviation"] = Math.Round(fixedDeviation, 6),
                    ["threshold"] = Math.Round(warnThreshold, 6)
                });
            }
        }
        if (result.RadiusSystematicError)
        {
            warnings.Add(new Dictionary<string, object?>
            {
                ["code"] = "radius-systematic-bias",
                ["message"] = "Radial residuals show a systematic bias against the fixed radius (points tend to one side).",
                ["meanSignedError"] = Math.Round(result.MeanSignedError, 6),
                ["stdError"] = Math.Round(result.RadiusBiasStdError, 6)
            });
        }
        if (outlierMethod == "ransac" && activePointCount > 0 && result.OutlierCount / (double)activePointCount > 0.3)
        {
            warnings.Add(new Dictionary<string, object?>
            {
                ["code"] = "high-outlier-ratio",
                ["message"] = "More than 30% of weighted points were rejected as outliers; verify the fixed radius and input points.",
                ["inlierCount"] = result.InlierCount,
                ["outlierCount"] = result.OutlierCount,
                ["outlierRatio"] = Math.Round(result.OutlierCount / (double)activePointCount, 6)
            });
        }
        var radiusWarning = warnings.Count > 0;
        var warningsJson = JsonSerializer.Serialize(warnings);
        var centerResidualsJson = JsonSerializer.Serialize(Enumerable.Range(0, points.Count).Select(i =>
        {
            var dx = points[i].X - circle.X;
            var dy = points[i].Y - circle.Y;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var radial = residuals[i];
            var unit = distance > 1e-12 ? radial / distance : 0d;
            return new
            {
                index = i,
                x = Math.Round(points[i].X, 6),
                y = Math.Round(points[i].Y, 6),
                radial = Math.Round(radial, 6),
                residualX = Math.Round(dx * unit, 6),
                residualY = Math.Round(dy * unit, 6),
                inlier = result.InlierMask is null || i >= result.InlierMask.Length || result.InlierMask[i]
            };
        }));
        timer.Stop();

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("radius", radius), ("centerX", circle.X), ("centerY", circle.Y),
            ("rmsError", result.RmsError), ("maxError", result.MaxError), ("pointCount", points.Count),
            ("iterations", result.Iterations), ("converged", result.Converged), ("withinTolerance", withinTolerance),
            ("maxRmsError", maxRms), ("maxAllowedRadialError", maxRadial),
            ("minAllowedRadialError", minAllowedRadialError),
            ("innerRadialLimit", innerRadialLimit), ("outerRadialLimit", outerRadialLimit),
            ("tooCloseCount", tooCloseCount), ("tooFarCount", tooFarCount),
            ("minSignedError", result.MinSignedError), ("maxSignedError", result.MaxSignedError),
            ("radiusBias", result.MeanSignedError), ("radiusBiasStdError", result.RadiusBiasStdError),
            ("radiusSystematicError", result.RadiusSystematicError),
            ("radiusDeviation", radiusDeviation), ("radiusDeviationPct", radiusDeviationPct),
            ("radiusDeviationSource", radiusDeviationSource),
            ("radiusUncertainty", result.RadiusUncertainty), ("radiusUncertaintySource", result.RadiusUncertaintySource),
            ("freeRadiusStdDev", result.FreeRadiusStdDev), ("freeRmsError", result.FreeRmsError),
            ("outlierMethod", outlierMethod), ("inlierCount", result.InlierCount), ("outlierCount", result.OutlierCount),
            ("inlierRatio", inlierRatio), ("ransacIterations", result.RansacIterations),
            ("ransacThresholdPx", ransacThresholdPx), ("ransacConfidence", ransacConfidence), ("minInlierCount", minInlierCount),
            ("centerPriorApplied", result.CenterPriorApplied), ("centerPriorPullPx", result.CenterPriorPullPx),
            ("centerPriorWeight", result.CenterPriorWeight),
            ("centerResidualRms", result.RmsError), ("centerResidualMax", result.MaxError),
            ("radiusWarning", radiusWarning), ("warningCount", warnings.Count), ("warningsJson", warningsJson),
            ("fitMode", "centerOnly"),
            ("fittedFreeRadius", fittedFreeRadius), ("fixedRadiusDeviation", fixedRadiusDeviation),
            ("radiusConsistency", radiusConsistency), ("freeFitAvailable", freeAvailable),
            ("arcCoverageDeg", result.AngleCoverageDeg), ("minArcCoverageDeg", minArcCoverage), ("arcCoverageOk", arcCoverageOk),
            ("maxAngularGapDeg", result.MaxAngularGapDeg), ("maxAngularGapDegLimit", maxAngularGapLimit), ("angularGapOk", angularGapOk),
            ("centerUncertaintyPx", centerUncertaintyPx), ("maxCenterUncertainty", maxCenterUncertainty),
            ("observabilityOk", observabilityOk), ("observabilityModel", "rms/(1-cos(coverage/2))"),
            ("centerStdDevX", result.CenterStdDevX), ("centerStdDevY", result.CenterStdDevY),
            ("centerRmsError", result.CenterRmsError), ("centerMaxDeviation", result.CenterMaxDeviation),
            ("centerCovariance", centerCovarianceJson), ("maxCenterStep", result.MaxCenterStep),
            ("conditionNumber", result.ConditionNumber), ("pointSpan", result.PointSpan),
            ("weightedFit", result.WeightedFit), ("weightedPointCount", result.WeightedPointCount), ("weightSum", result.WeightSum),
            ("fitFound", fitFound), ("qualityPassed", qualityPassed),
            ("found", found), ("reason", reason), ("evaluationState", evaluationState),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["circle"] = VisionValue.Circle(circle),
            ["centerX"] = VisionValue.Double(circle.X),
            ["centerY"] = VisionValue.Double(circle.Y),
            ["radius"] = VisionValue.Double(radius),
            ["rmsError"] = VisionValue.Double(result.RmsError),
            ["maxError"] = VisionValue.Double(result.MaxError),
            ["maxRadialError"] = VisionValue.Double(result.MaxError),
            ["pointCount"] = VisionValue.Integer(points.Count),
            ["iterations"] = VisionValue.Integer(result.Iterations),
            ["converged"] = VisionValue.Boolean(result.Converged),
            ["withinTolerance"] = VisionValue.Boolean(withinTolerance),
            ["tooCloseCount"] = VisionValue.Integer(tooCloseCount),
            ["tooFarCount"] = VisionValue.Integer(tooFarCount),
            ["minSignedError"] = VisionValue.Double(result.MinSignedError),
            ["maxSignedError"] = VisionValue.Double(result.MaxSignedError),
            ["arcCoverageDeg"] = VisionValue.Double(result.AngleCoverageDeg),
            ["minArcCoverageDeg"] = VisionValue.Double(minArcCoverage),
            ["arcCoverageOk"] = VisionValue.Boolean(arcCoverageOk),
            ["maxAngularGapDeg"] = VisionValue.Double(result.MaxAngularGapDeg),
            ["angularGapOk"] = VisionValue.Boolean(angularGapOk),
            ["centerUncertaintyPx"] = VisionValue.Double(centerUncertaintyPx),
            ["maxCenterUncertainty"] = VisionValue.Double(maxCenterUncertainty),
            ["observabilityOk"] = VisionValue.Boolean(observabilityOk),
            ["centerStdDevX"] = VisionValue.Double(result.CenterStdDevX),
            ["centerStdDevY"] = VisionValue.Double(result.CenterStdDevY),
            ["centerRmsError"] = VisionValue.Double(result.CenterRmsError),
            ["centerCovariance"] = VisionValue.String(centerCovarianceJson),
            ["centerMaxDeviation"] = VisionValue.Double(result.CenterMaxDeviation),
            ["maxCenterStep"] = VisionValue.Double(result.MaxCenterStep),
            ["conditionNumber"] = VisionValue.Double(result.ConditionNumber),
            ["pointSpan"] = VisionValue.Double(result.PointSpan),
            ["radiusBias"] = VisionValue.Double(result.MeanSignedError),
            ["radiusBiasStdError"] = VisionValue.Double(result.RadiusBiasStdError),
            ["radiusSystematicError"] = VisionValue.Boolean(result.RadiusSystematicError),
            ["fitMode"] = VisionValue.String("centerOnly"),
            ["radiusDeviation"] = VisionValue.Double(radiusDeviation),
            ["radiusDeviationPct"] = VisionValue.Double(radiusDeviationPct),
            ["radiusDeviationSource"] = VisionValue.String(radiusDeviationSource),
            ["radiusUncertainty"] = VisionValue.Double(result.RadiusUncertainty),
            ["radiusUncertaintySource"] = VisionValue.String(result.RadiusUncertaintySource),
            ["centerResidualRms"] = VisionValue.Double(result.RmsError),
            ["centerResidualMax"] = VisionValue.Double(result.MaxError),
            ["centerResidualsJson"] = VisionValue.String(centerResidualsJson),
            ["inlierCount"] = VisionValue.Integer(result.InlierCount),
            ["outlierCount"] = VisionValue.Integer(result.OutlierCount),
            ["inlierRatio"] = VisionValue.Double(inlierRatio),
            ["outlierMethod"] = VisionValue.String(outlierMethod),
            ["ransacIterations"] = VisionValue.Integer(result.RansacIterations),
            ["centerPriorApplied"] = VisionValue.Boolean(result.CenterPriorApplied),
            ["centerPriorPullPx"] = VisionValue.Double(result.CenterPriorPullPx),
            ["centerPriorWeight"] = VisionValue.Double(result.CenterPriorWeight),
            ["radiusWarning"] = VisionValue.Boolean(radiusWarning),
            ["warningCount"] = VisionValue.Integer(warnings.Count),
            ["warningsJson"] = VisionValue.String(warningsJson),
            ["fittedFreeRadius"] = VisionValue.Double(fittedFreeRadius),
            ["fixedRadiusDeviation"] = VisionValue.Double(fixedRadiusDeviation),
            ["radiusConsistency"] = VisionValue.Double(radiusConsistency),
            ["freeFitAvailable"] = VisionValue.Boolean(freeAvailable),
            ["weightedFit"] = VisionValue.Boolean(result.WeightedFit),
            ["weightedPointCount"] = VisionValue.Integer(result.WeightedPointCount),
            ["weightSum"] = VisionValue.Double(result.WeightSum),
            ["residualsJson"] = VisionValue.String(JsonSerializer.Serialize(residuals.Select(value => Math.Round(value, 6)).ToArray())),
            ["fitFound"] = VisionValue.Boolean(fitFound),
            ["qualityPassed"] = VisionValue.Boolean(qualityPassed),
            ["found"] = VisionValue.Boolean(found),
            ["reason"] = VisionValue.String(reason),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (result.FreeRadiusStdDev is { } freeRadiusStdDev)
            outputs["freeRadiusStdDev"] = VisionValue.Double(freeRadiusStdDev);
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["radius"] = radius, ["centerX"] = Math.Round(circle.X, 6), ["centerY"] = Math.Round(circle.Y, 6),
            ["rmsError"] = Math.Round(result.RmsError, 6), ["maxError"] = Math.Round(result.MaxError, 6),
            ["pointCount"] = points.Count, ["iterations"] = result.Iterations, ["converged"] = result.Converged,
            ["withinTolerance"] = withinTolerance, ["maxRmsError"] = maxRms, ["maxAllowedRadialError"] = maxRadial,
            ["tooCloseCount"] = tooCloseCount, ["tooFarCount"] = tooFarCount,
            ["minSignedError"] = Math.Round(result.MinSignedError, 6), ["maxSignedError"] = Math.Round(result.MaxSignedError, 6),
            ["radiusBias"] = Math.Round(result.MeanSignedError, 6),
            ["radiusBiasStdError"] = Math.Round(result.RadiusBiasStdError, 6),
            ["radiusSystematicError"] = result.RadiusSystematicError,
            ["fitMode"] = "centerOnly",
            ["radiusDeviation"] = Math.Round(radiusDeviation, 6),
            ["radiusDeviationPct"] = Math.Round(radiusDeviationPct, 6),
            ["radiusDeviationSource"] = radiusDeviationSource,
            ["radiusUncertainty"] = Math.Round(result.RadiusUncertainty, 6),
            ["radiusUncertaintySource"] = result.RadiusUncertaintySource,
            ["centerResidualRms"] = Math.Round(result.RmsError, 6),
            ["centerResidualMax"] = Math.Round(result.MaxError, 6),
            ["inlierCount"] = result.InlierCount, ["outlierCount"] = result.OutlierCount,
            ["inlierRatio"] = Math.Round(inlierRatio, 6), ["outlierMethod"] = outlierMethod,
            ["ransacIterations"] = result.RansacIterations,
            ["centerPriorApplied"] = result.CenterPriorApplied,
            ["centerPriorPullPx"] = Math.Round(result.CenterPriorPullPx, 6),
            ["centerPriorWeight"] = result.CenterPriorWeight,
            ["radiusWarning"] = radiusWarning, ["warningCount"] = warnings.Count,
            ["fittedFreeRadius"] = Math.Round(fittedFreeRadius, 6),
            ["fixedRadiusDeviation"] = Math.Round(fixedRadiusDeviation, 6),
            ["radiusConsistency"] = Math.Round(radiusConsistency, 6),
            ["arcCoverageDeg"] = Math.Round(result.AngleCoverageDeg, 4),
            ["minArcCoverageDeg"] = minArcCoverage, ["arcCoverageOk"] = arcCoverageOk,
            ["maxAngularGapDeg"] = Math.Round(result.MaxAngularGapDeg, 4), ["angularGapOk"] = angularGapOk,
            ["centerUncertaintyPx"] = Math.Round(centerUncertaintyPx, 6), ["maxCenterUncertainty"] = maxCenterUncertainty,
            ["observabilityOk"] = observabilityOk,
            ["centerStdDevX"] = Math.Round(result.CenterStdDevX, 6),
            ["centerStdDevY"] = Math.Round(result.CenterStdDevY, 6),
            ["centerRmsError"] = Math.Round(result.CenterRmsError, 6),
            ["centerMaxDeviation"] = Math.Round(result.CenterMaxDeviation, 6),
            ["conditionNumber"] = Math.Round(result.ConditionNumber, 6),
            ["fitFound"] = fitFound, ["qualityPassed"] = qualityPassed,
            ["found"] = found, ["reason"] = reason, ["evaluationState"] = evaluationState,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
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
            InlierRatio: inlierRatio,
            OutlierRatio: points.Count > 0 ? (double)result.OutlierCount / points.Count : 0d,
            Confidence: Math.Clamp(1d / (1d + result.RmsError), 0, 1),
            Uncertainty: new UnifiedGeometryUncertainty(result.CenterStdDevX, result.CenterStdDevY, Radius: result.RadiusUncertainty),
            PointCount: points.Count,
            InlierCount: result.InlierCount,
            OutlierCount: result.OutlierCount,
            MinValidPoints: meta.MinValidPoints,
            MaxResidualLimit: meta.MaxResidualLimit > 0 ? meta.MaxResidualLimit : maxRms,
            FitMethod: $"fixedRadius-{outlierMethod}",
            IsDegenerate: false,
            DegenerateReason: "none",
            FailureReason: found ? "none" : reason,
            CoordinateSystem: meta.CoordinateSystem,
            CalibrationVersion: meta.CalibrationVersion,
            PointSource: meta.PointSource,
            RoiCropped: meta.RoiCropped);
        UnifiedGeometryFitHelper.ApplyToOutputsAndSummary(outputs, summary, unified);

        var overlays = new List<VisionOverlay>
        {
            new("fixed-radius-circle", VisionOverlayType.Circle,
                X: circle.X, Y: circle.Y, Radius: circle.Radius, Stroke: "#52c41a", StrokeWidth: 2.5,
                Label: $"R={circle.Radius:0.###}"),
            new("fixed-radius-center", VisionOverlayType.Point,
                X: circle.X, Y: circle.Y, Stroke: "#ff4d4f", StrokeWidth: 2)
        };
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
    }

    private static NodeExecutorResult Missing(string reason, int count, double radius, Stopwatch timer)
    {
        var diagnostics = CoordinateValidation.Diagnostics(
            "measure.fitCircleFixedRadius", ("found", false), ("fitFound", false), ("qualityPassed", false),
            ("reason", reason), ("pointCount", count), ("radius", radius),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = VisionValue.Boolean(false),
                ["fitFound"] = VisionValue.Boolean(false),
                ["qualityPassed"] = VisionValue.Boolean(false),
                ["pointCount"] = VisionValue.Integer(count),
                ["iterations"] = VisionValue.Integer(0),
                ["fitMode"] = VisionValue.String("centerOnly"),
                ["inlierCount"] = VisionValue.Integer(0),
                ["outlierCount"] = VisionValue.Integer(0),
                ["radiusWarning"] = VisionValue.Boolean(false),
                ["warningCount"] = VisionValue.Integer(0),
                ["warningsJson"] = VisionValue.String("[]"),
                ["reason"] = VisionValue.String(reason),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["fitFound"] = false, ["qualityPassed"] = false,
                ["reason"] = reason, ["pointCount"] = count, ["radius"] = radius,
                ["fitMode"] = "centerOnly", ["radiusWarning"] = false, ["warningCount"] = 0,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            });
    }
}
