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
        BestFitMath.ValidatePoints(points, Type, "points");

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
                TolerancePx = tolerance
            }, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(ex.Message, points.Count, radius, timer));
        }

        var circle = result.Circle;
        var residuals = result.SignedResiduals;
        var tooCloseCount = 0;
        var tooFarCount = 0;
        if (maxRadial > 0)
        {
            foreach (var signed in residuals)
            {
                if (signed < -maxRadial) tooCloseCount++;
                else if (signed > maxRadial) tooFarCount++;
            }
        }
        var halfSweepRad = Math.Max(1e-9, result.AngleCoverageDeg / 2 * Math.PI / 180);
        var lever = Math.Max(1e-9, 1 - Math.Cos(halfSweepRad));
        var centerUncertaintyPx = result.RmsError / lever;
        var arcCoverageOk = minArcCoverage <= 0 || result.AngleCoverageDeg + 1e-9 >= minArcCoverage;
        var angularGapOk = maxAngularGapLimit <= 0 || result.MaxAngularGapDeg + 1e-9 <= maxAngularGapLimit;
        var observabilityOk = maxCenterUncertainty <= 0 || centerUncertaintyPx <= maxCenterUncertainty;
        var rmsPassed = maxRms <= 0 || result.RmsError <= maxRms + 1e-12;
        var radialPassed = maxRadial <= 0 || tooCloseCount == 0 && tooFarCount == 0;
        var gatesEnabled = maxRms > 0 || maxRadial > 0 || minArcCoverage > 0 || maxAngularGapLimit > 0 || maxCenterUncertainty > 0;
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
        timer.Stop();

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("radius", radius), ("centerX", circle.X), ("centerY", circle.Y),
            ("rmsError", result.RmsError), ("maxError", result.MaxError), ("pointCount", points.Count),
            ("iterations", result.Iterations), ("converged", result.Converged), ("withinTolerance", withinTolerance),
            ("maxRmsError", maxRms), ("maxAllowedRadialError", maxRadial),
            ("tooCloseCount", tooCloseCount), ("tooFarCount", tooFarCount),
            ("minSignedError", result.MinSignedError), ("maxSignedError", result.MaxSignedError),
            ("radiusBias", result.MeanSignedError), ("radiusBiasStdError", result.RadiusBiasStdError),
            ("radiusSystematicError", result.RadiusSystematicError),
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
                ["reason"] = VisionValue.String(reason),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["fitFound"] = false, ["qualityPassed"] = false,
                ["reason"] = reason, ["pointCount"] = count, ["radius"] = radius,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            });
    }
}
