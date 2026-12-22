using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ConcentricityNode : IVisionNodeExecutor
{
    public string Type => "measure.concentricity";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

        var eccentricityMode = (node.GetString("eccentricityMode", "radial") ?? "radial").Trim().ToLowerInvariant();
        if (eccentricityMode is not ("radial" or "diametral" or "coaxial"))
            throw new InvalidOperationException("measure.concentricity eccentricityMode must be radial, diametral or coaxial.");
        var axisDirectionParam = node.GetDouble("axisDirectionDeg", 0);
        if (!double.IsFinite(axisDirectionParam))
            throw new InvalidOperationException("measure.concentricity axisDirectionDeg must be finite.");
        // 参考圆（基准）与实测圆：支持新语义 datumCircle/measuredCircle，同时兼容旧 circleA/circleB。
        var hasDatumCircle = context.TryGetValue("datumCircle", out var datumCircleValue);
        var hasMeasuredCircle = context.TryGetValue("measuredCircle", out var measuredCircleValue);
        var hasLegacyA = context.TryGetValue("circleA", out _);
        var hasLegacyB = context.TryGetValue("circleB", out _);
        VisionCircle circleA, circleB;
        string referenceRole, measuredRole;
        bool legacyCircleInputs;
        if (hasDatumCircle || hasMeasuredCircle)
        {
            if (!hasDatumCircle || !hasMeasuredCircle)
                throw new InvalidOperationException("measure.concentricity datumCircle and measuredCircle inputs must be provided together.");
            if (hasLegacyA || hasLegacyB)
                throw new InvalidOperationException("measure.concentricity accepts either datumCircle/measuredCircle or circleA/circleB, not both.");
            circleA = datumCircleValue.Require<VisionCircle>("datumCircle");
            circleB = measuredCircleValue.Require<VisionCircle>("measuredCircle");
            ValidateCircle(circleA, "datumCircle");
            ValidateCircle(circleB, "measuredCircle");
            referenceRole = "datumCircle";
            measuredRole = "measuredCircle";
            legacyCircleInputs = false;
        }
        else
        {
            circleA = ToleranceGeometry.Circle(context, "circleA");
            circleB = ToleranceGeometry.Circle(context, "circleB");
            referenceRole = "circleA";
            measuredRole = "circleB";
            legacyCircleInputs = true;
        }

        // 两圆可来自不同坐标系：各自可选 Transform2D 映射到同一比较坐标系后再求偏移。
        VisionTransform2D? referenceTransform = null;
        VisionTransform2D? measuredTransform = null;
        if (context.TryGetValue("referenceTransform", out var referenceTransformValue))
            referenceTransform = referenceTransformValue.Require<VisionTransform2D>("referenceTransform");
        if (context.TryGetValue("measuredTransform", out var measuredTransformValue))
            measuredTransform = measuredTransformValue.Require<VisionTransform2D>("measuredTransform");
        if (referenceTransform is not null && measuredTransform is not null &&
            (!string.Equals(referenceTransform.TargetFrame, measuredTransform.TargetFrame, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(referenceTransform.TargetUnit, measuredTransform.TargetUnit, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("measure.concentricity referenceTransform/measuredTransform must target the same frame and unit.");
        var comparisonFrame = referenceTransform?.TargetFrame ?? measuredTransform?.TargetFrame ?? "image";
        var comparisonUnit = referenceTransform?.TargetUnit ?? measuredTransform?.TargetUnit ?? "px";
        var (mappedA, referenceFrameScale) = MapCircle(circleA, referenceTransform);
        var (mappedB, measuredFrameScale) = MapCircle(circleB, measuredTransform);
        var referenceCenter = new VisionPoint2D(mappedA.X, mappedA.Y);
        var measuredCenter = new VisionPoint2D(mappedB.X, mappedB.Y);
        var offset = new VisionPoint2D(measuredCenter.X - referenceCenter.X, measuredCenter.Y - referenceCenter.Y);
        var distance = MeasurementMath.Hypot(offset.X, offset.Y);
        if (!double.IsFinite(distance) || !double.IsFinite(offset.X) || !double.IsFinite(offset.Y)
            || !double.IsFinite(mappedA.Radius) || !double.IsFinite(mappedB.Radius))
            throw new InvalidOperationException("measure.concentricity produced non-finite output.");
        var limit = node.GetDouble("maxCenterDistance", 0);
        if (!double.IsFinite(limit) || limit < 0)
            throw new InvalidOperationException("measure.concentricity maxCenterDistance must be finite and >= 0 (0 disables the tolerance).");
        var requireQualityKnown = node.GetBool("requireQualityKnown", false);
        var requireReferenceQuality = node.GetBool("requireReferenceQuality", false);
        var maxFitError = node.GetDouble("maxFitError", 0);
        var minSampleCount = node.GetInt("minSampleCount", 0);
        var minCoverageDeg = node.GetDouble("minCoverageDeg", 0);
        var maxReferenceFitError = node.GetDouble("maxReferenceFitError", 0);
        var minReferenceSampleCount = node.GetInt("minReferenceSampleCount", 0);
        var minReferenceCoverageDeg = node.GetDouble("minReferenceCoverageDeg", 0);
        if (!double.IsFinite(maxFitError) || maxFitError < 0)
            throw new InvalidOperationException("measure.concentricity maxFitError must be finite and >= 0 (0 disables the gate).");
        if (minSampleCount < 0)
            throw new InvalidOperationException("measure.concentricity minSampleCount must be >= 0 (0 disables the gate).");
        if (!double.IsFinite(minCoverageDeg) || minCoverageDeg is < 0 or > 360)
            throw new InvalidOperationException("measure.concentricity minCoverageDeg must be within 0..360 (0 disables the gate).");
        var maxCenterUncertainty = node.GetDouble("maxCenterUncertainty", 0);
        if (!double.IsFinite(maxCenterUncertainty) || maxCenterUncertainty < 0)
            throw new InvalidOperationException("measure.concentricity maxCenterUncertainty must be finite and >= 0 (0 disables the gate).");
        if (!double.IsFinite(maxReferenceFitError) || maxReferenceFitError < 0)
            throw new InvalidOperationException("measure.concentricity maxReferenceFitError must be finite and >= 0 (0 disables the gate).");
        if (minReferenceSampleCount < 0)
            throw new InvalidOperationException("measure.concentricity minReferenceSampleCount must be >= 0 (0 disables the gate).");
        if (!double.IsFinite(minReferenceCoverageDeg) || minReferenceCoverageDeg is < 0 or > 360)
            throw new InvalidOperationException("measure.concentricity minReferenceCoverageDeg must be within 0..360 (0 disables the gate).");

        // 轴线同心度扩展：datumAxis 提供轴线方向，或 axisDirectionDeg 定义通过参考圆心的轴线方向。
        var axisSource = "referenceCenterDirection";
        var axisDirectionDegValue = NormalizeAngle360(axisDirectionParam);
        var axisRadians = axisDirectionDegValue * Math.PI / 180;
        double referenceAxisOffset, measuredAxisOffset;
        if (context.TryGetValue("datumAxis", out var datumAxisValue))
        {
            var axisLine = datumAxisValue.Require<VisionLine2D>("datumAxis");
            var (lineGeometry, ux, uy, _) = ToleranceGeometry.Line(axisLine);
            axisSource = "datumAxis";
            axisRadians = Math.Atan2(uy, ux);
            axisDirectionDegValue = NormalizeAngle360(axisRadians * 180 / Math.PI);
            var normalX = -Math.Sin(axisRadians);
            var normalY = Math.Cos(axisRadians);
            referenceAxisOffset = (referenceCenter.X - lineGeometry.Start.X) * normalX + (referenceCenter.Y - lineGeometry.Start.Y) * normalY;
            measuredAxisOffset = (measuredCenter.X - lineGeometry.Start.X) * normalX + (measuredCenter.Y - lineGeometry.Start.Y) * normalY;
        }
        else
        {
            var normalX = -Math.Sin(axisRadians);
            var normalY = Math.Cos(axisRadians);
            referenceAxisOffset = 0;
            measuredAxisOffset = offset.X * normalX + offset.Y * normalY;
        }
        var axisUnitX = Math.Cos(axisRadians);
        var axisUnitY = Math.Sin(axisRadians);
        var axisSignedOffset = measuredAxisOffset - referenceAxisOffset;
        var axisRadialOffset = Math.Abs(axisSignedOffset);
        var axisAlongOffset = offset.X * axisUnitX + offset.Y * axisUnitY;
        var axisCoaxiality = 2 * axisRadialOffset;

        var qualityA = legacyCircleInputs
            ? ReadFirstQuality(context, referenceRole, "qualityA", "referenceQuality")
            : ReadFirstQuality(context, referenceRole, "referenceQuality", "qualityA");
        var qualityB = legacyCircleInputs
            ? ReadFirstQuality(context, measuredRole, "qualityB", "measuredQuality")
            : ReadFirstQuality(context, measuredRole, "measuredQuality", "qualityB");
        // 质量门一旦配置就必须有证据：缺少元数据时不得给出合格结论。基准圆可单独启用更严格的门限。
        var referenceMaxFitError = StricterUpperLimit(maxFitError, maxReferenceFitError);
        var referenceMinSampleCount = Math.Max(minSampleCount, minReferenceSampleCount);
        var referenceMinCoverageDeg = Math.Max(minCoverageDeg, minReferenceCoverageDeg);
        var referenceQualityFailure = EvaluateQuality(qualityA, referenceRole, requireQualityKnown || requireReferenceQuality,
            referenceMaxFitError, referenceMinSampleCount, referenceMinCoverageDeg);
        var measuredQualityFailure = EvaluateQuality(qualityB, measuredRole, requireQualityKnown,
            maxFitError, minSampleCount, minCoverageDeg);
        var qualityFailure = referenceQualityFailure ?? measuredQualityFailure;
        var qualityOk = qualityFailure is null;
        var (uncertaintyA, uncertaintySourceA) = ResolveCenterUncertainty(qualityA, referenceFrameScale);
        var (uncertaintyB, uncertaintySourceB) = ResolveCenterUncertainty(qualityB, measuredFrameScale);
        double? centerUncertainty = uncertaintyA is { } ua && uncertaintyB is { } ub ? Math.Sqrt(ua * ua + ub * ub) : null;
        var uncertaintyAvailable = centerUncertainty.HasValue;
        var uncertaintySource = !uncertaintyAvailable ? "unavailable"
            : uncertaintySourceA == uncertaintySourceB ? uncertaintySourceA : "mixed";
        double? offsetStdDevX = qualityA?.CenterStdDevX is { } xA && qualityB?.CenterStdDevX is { } xB
            ? Math.Sqrt(xA * referenceFrameScale * xA * referenceFrameScale + xB * measuredFrameScale * xB * measuredFrameScale) : null;
        double? offsetStdDevY = qualityA?.CenterStdDevY is { } yA && qualityB?.CenterStdDevY is { } yB
            ? Math.Sqrt(yA * referenceFrameScale * yA * referenceFrameScale + yB * measuredFrameScale * yB * measuredFrameScale) : null;
        double? referenceRadiusUncertainty = qualityA?.RadiusStdDev is { } rA ? rA * referenceFrameScale : null;
        double? measuredRadiusUncertainty = qualityB?.RadiusStdDev is { } rB ? rB * measuredFrameScale : null;
        var uncertaintyOk = maxCenterUncertainty <= 0 || centerUncertainty is { } u && u <= maxCenterUncertainty;
        var offsetUpperBound = distance + (centerUncertainty ?? 0);
        double selectedValue, selectedUpperBound;
        if (eccentricityMode == "diametral")
        {
            selectedValue = 2 * distance;
            selectedUpperBound = 2 * offsetUpperBound;
        }
        else if (eccentricityMode == "coaxial")
        {
            selectedValue = axisCoaxiality;
            selectedUpperBound = 2 * (axisRadialOffset + (centerUncertainty ?? 0));
        }
        else
        {
            selectedValue = distance;
            selectedUpperBound = offsetUpperBound;
        }
        var toleranceEnabled = limit > 0;
        var within = toleranceEnabled && selectedUpperBound <= limit + 1e-9 && qualityOk && uncertaintyOk;
        var evaluationState = !toleranceEnabled ? "not-evaluated"
            : !qualityOk ? "quality-insufficient"
            : !uncertaintyOk ? "uncertainty-exceeded"
            : within ? "pass" : "fail";
        var reason = !toleranceEnabled ? "not-evaluated"
            : !qualityOk ? qualityFailure!
            : !uncertaintyOk ? "center-uncertainty-exceeded"
            : within ? "ok" : eccentricityMode == "coaxial" ? "axis-coaxiality-exceeded" : "center-distance-exceeded";
        // 参考圆是基准：centerOffset = measured - reference。图像 y 向下，Atan2(dy,dx) 的正角在屏幕上顺时针。
        var angle = Math.Atan2(offset.Y, offset.X) * 180 / Math.PI;
        var offsetDirectionDeg = NormalizeAngle360(angle);
        var directionDefined = distance > 1e-12;
        var offsetUnitX = directionDefined ? offset.X / distance : 0;
        var offsetUnitY = directionDefined ? offset.Y / distance : 0;
        var referenceQualityOk = referenceQualityFailure is null;
        var measuredQualityOk = measuredQualityFailure is null;
        var angleDirectionText = "image-y-down; positive atan2 angle is clockwise on screen";
        var diag = CoordinateValidation.Diagnostics(Type,
            ("centerDistance", distance), ("diametralOffset", 2 * distance), ("eccentricity", distance),
            ("concentricity", 2 * distance), ("eccentricityMode", eccentricityMode),
            ("measuredValue", selectedValue), ("toleranceUpperBound", selectedUpperBound),
            ("offsetAngleDeg", angle), ("offsetDirectionDeg", offsetDirectionDeg),
            ("directionDefined", directionDefined), ("offsetUnitX", offsetUnitX), ("offsetUnitY", offsetUnitY),
            ("angleDirection", angleDirectionText), ("angleMathDeg", -angle),
            ("centerUncertaintyPx", centerUncertainty), ("offsetUpperBound", offsetUpperBound),
            ("uncertaintyAvailable", uncertaintyAvailable), ("uncertaintySource", uncertaintySource),
            ("referenceCenterUncertainty", uncertaintyA), ("measuredCenterUncertainty", uncertaintyB),
            ("maxCenterUncertainty", maxCenterUncertainty), ("uncertaintyOk", uncertaintyOk),
            ("deltaX", offset.X), ("deltaY", offset.Y), ("referenceCircle", referenceRole),
            ("measuredCircle", measuredRole), ("referenceCenterX", referenceCenter.X), ("referenceCenterY", referenceCenter.Y),
            ("measuredCenterX", measuredCenter.X), ("measuredCenterY", measuredCenter.Y),
            ("referenceRadius", mappedA.Radius), ("measuredRadius", mappedB.Radius),
            ("coordinateTransformApplied", referenceTransform is not null || measuredTransform is not null),
            ("referenceTransformApplied", referenceTransform is not null), ("measuredTransformApplied", measuredTransform is not null),
            ("comparisonFrame", comparisonFrame), ("comparisonUnit", comparisonUnit),
            ("referenceFrameScale", referenceFrameScale), ("measuredFrameScale", measuredFrameScale),
            ("axisSource", axisSource), ("axisDirectionDeg", axisDirectionDegValue),
            ("axisUnitX", axisUnitX), ("axisUnitY", axisUnitY), ("axisSignedOffset", axisSignedOffset),
            ("axisRadialOffset", axisRadialOffset), ("axisAlongOffset", axisAlongOffset), ("axisCoaxiality", axisCoaxiality),
            ("referenceAxisOffset", referenceAxisOffset), ("measuredAxisOffset", measuredAxisOffset),
            ("maxCenterDistance", limit), ("toleranceEnabled", toleranceEnabled),
            ("requireQualityKnown", requireQualityKnown), ("requireReferenceQuality", requireReferenceQuality),
            ("referenceQualityOk", referenceQualityOk), ("referenceQualityReason", referenceQualityFailure ?? "ok"),
            ("measuredQualityOk", measuredQualityOk), ("measuredQualityReason", measuredQualityFailure ?? "ok"),
            ("maxFitError", maxFitError), ("minSampleCount", minSampleCount), ("minCoverageDeg", minCoverageDeg),
            ("maxReferenceFitError", maxReferenceFitError), ("minReferenceSampleCount", minReferenceSampleCount),
            ("minReferenceCoverageDeg", minReferenceCoverageDeg),
            ("fitErrorA", qualityA?.FitError), ("fitErrorB", qualityB?.FitError),
            ("sampleCountA", qualityA?.SampleCount), ("sampleCountB", qualityB?.SampleCount),
            ("coverageDegA", qualityA?.CoverageDeg), ("coverageDegB", qualityB?.CoverageDeg),
            ("evaluationState", evaluationState), ("reason", reason), ("withinTolerance", within));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["centerDistance"] = VisionValue.Double(distance), ["diametralOffset"] = VisionValue.Double(2 * distance),
            ["eccentricity"] = VisionValue.Double(distance), ["concentricity"] = VisionValue.Double(2 * distance),
            ["eccentricityMode"] = VisionValue.String(eccentricityMode),
            ["measuredValue"] = VisionValue.Double(selectedValue),
            ["toleranceBasis"] = VisionValue.String(eccentricityMode), ["toleranceLimit"] = VisionValue.Double(limit),
            ["toleranceUpperBound"] = VisionValue.Double(selectedUpperBound),
            ["centerOffset"] = VisionValue.Point(offset), ["deltaX"] = VisionValue.Double(offset.X), ["deltaY"] = VisionValue.Double(offset.Y),
            ["offsetX"] = VisionValue.Double(offset.X), ["offsetY"] = VisionValue.Double(offset.Y),
            ["offsetDistance"] = VisionValue.Double(distance), ["offsetAngleDeg"] = VisionValue.Double(angle),
            ["offsetDirectionDeg"] = VisionValue.Double(offsetDirectionDeg),
            ["offsetUnitX"] = VisionValue.Double(offsetUnitX), ["offsetUnitY"] = VisionValue.Double(offsetUnitY),
            ["directionDefined"] = VisionValue.Boolean(directionDefined),
            ["referenceCircle"] = VisionValue.String(referenceRole), ["measuredCircle"] = VisionValue.String(measuredRole),
            ["referenceCenter"] = VisionValue.Point(referenceCenter), ["measuredCenter"] = VisionValue.Point(measuredCenter),
            ["referenceRadius"] = VisionValue.Double(mappedA.Radius), ["measuredRadius"] = VisionValue.Double(mappedB.Radius),
            ["unit"] = VisionValue.String(comparisonUnit),
            ["coordinateTransformApplied"] = VisionValue.Boolean(referenceTransform is not null || measuredTransform is not null),
            ["referenceTransformApplied"] = VisionValue.Boolean(referenceTransform is not null),
            ["measuredTransformApplied"] = VisionValue.Boolean(measuredTransform is not null),
            ["comparisonFrame"] = VisionValue.String(comparisonFrame), ["comparisonUnit"] = VisionValue.String(comparisonUnit),
            ["referenceFrameScale"] = VisionValue.Double(referenceFrameScale), ["measuredFrameScale"] = VisionValue.Double(measuredFrameScale),
            ["axisSource"] = VisionValue.String(axisSource), ["axisDirectionDeg"] = VisionValue.Double(axisDirectionDegValue),
            ["axisDirectionUnitX"] = VisionValue.Double(axisUnitX), ["axisDirectionUnitY"] = VisionValue.Double(axisUnitY),
            ["axisSignedOffset"] = VisionValue.Double(axisSignedOffset), ["axisRadialOffset"] = VisionValue.Double(axisRadialOffset),
            ["axisAlongOffset"] = VisionValue.Double(axisAlongOffset), ["axisCoaxiality"] = VisionValue.Double(axisCoaxiality),
            ["referenceAxisOffset"] = VisionValue.Double(referenceAxisOffset), ["measuredAxisOffset"] = VisionValue.Double(measuredAxisOffset),
            ["angleDirection"] = VisionValue.String(angleDirectionText),
            ["angleMathDeg"] = VisionValue.Double(-angle),
            ["centerUncertaintyPx"] = VisionValue.Double(centerUncertainty ?? 0),
            ["uncertaintyAvailable"] = VisionValue.Boolean(uncertaintyAvailable),
            ["uncertaintySource"] = VisionValue.String(uncertaintySource),
            ["referenceCenterUncertainty"] = VisionValue.Double(uncertaintyA ?? 0),
            ["measuredCenterUncertainty"] = VisionValue.Double(uncertaintyB ?? 0),
            ["offsetUpperBound"] = VisionValue.Double(offsetUpperBound),
            ["uncertaintyOk"] = VisionValue.Boolean(uncertaintyOk),
            ["withinTolerance"] = VisionValue.Boolean(within), ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled),
            ["qualityStatusA"] = VisionValue.String(qualityA is null ? "unknown" : "known"),
            ["qualityStatusB"] = VisionValue.String(qualityB is null ? "unknown" : "known"),
            ["referenceQualityStatus"] = VisionValue.String(qualityA is null ? "unknown" : "known"),
            ["measuredQualityStatus"] = VisionValue.String(qualityB is null ? "unknown" : "known"),
            ["referenceQualityOk"] = VisionValue.Boolean(referenceQualityOk),
            ["measuredQualityOk"] = VisionValue.Boolean(measuredQualityOk),
            ["referenceQualityReason"] = VisionValue.String(referenceQualityFailure ?? "ok"),
            ["measuredQualityReason"] = VisionValue.String(measuredQualityFailure ?? "ok"),
            ["evaluationState"] = VisionValue.String(evaluationState), ["reason"] = VisionValue.String(reason),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (offsetStdDevX is { } stdX) outputs["offsetStdDevX"] = VisionValue.Double(stdX);
        if (offsetStdDevY is { } stdY) outputs["offsetStdDevY"] = VisionValue.Double(stdY);
        if (referenceRadiusUncertainty is { } radiusUncertaintyA) outputs["referenceRadiusUncertainty"] = VisionValue.Double(radiusUncertaintyA);
        if (measuredRadiusUncertainty is { } radiusUncertaintyB) outputs["measuredRadiusUncertainty"] = VisionValue.Double(radiusUncertaintyB);
        if (qualityA?.FitError is { } errorA) outputs["fitErrorA"] = VisionValue.Double(errorA);
        if (qualityB?.FitError is { } errorB) outputs["fitErrorB"] = VisionValue.Double(errorB);
        if (qualityA?.SampleCount is { } countA) outputs["sampleCountA"] = VisionValue.Integer(countA);
        if (qualityB?.SampleCount is { } countB) outputs["sampleCountB"] = VisionValue.Integer(countB);
        if (qualityA?.CoverageDeg is { } coverageA) outputs["coverageDegA"] = VisionValue.Double(coverageA);
        if (qualityB?.CoverageDeg is { } coverageB) outputs["coverageDegB"] = VisionValue.Double(coverageB);
        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["centerDistance"] = distance, ["diametralOffset"] = 2 * distance, ["eccentricity"] = distance,
                ["concentricity"] = 2 * distance, ["eccentricityMode"] = eccentricityMode,
                ["measuredValue"] = selectedValue, ["toleranceUpperBound"] = selectedUpperBound,
                ["unit"] = comparisonUnit,
                ["offsetX"] = offset.X, ["offsetY"] = offset.Y, ["offsetDistance"] = distance,
                ["offsetDirectionDeg"] = offsetDirectionDeg, ["directionDefined"] = directionDefined,
                ["offsetAngleDeg"] = angle, ["referenceCircle"] = referenceRole, ["measuredCircle"] = measuredRole,
                ["referenceRadius"] = mappedA.Radius, ["measuredRadius"] = mappedB.Radius,
                ["comparisonFrame"] = comparisonFrame, ["comparisonUnit"] = comparisonUnit,
                ["referenceTransformApplied"] = referenceTransform is not null,
                ["measuredTransformApplied"] = measuredTransform is not null,
                ["axisSource"] = axisSource, ["axisDirectionDeg"] = axisDirectionDegValue,
                ["axisRadialOffset"] = axisRadialOffset, ["axisAlongOffset"] = axisAlongOffset,
                ["axisCoaxiality"] = axisCoaxiality,
                ["angleDirection"] = angleDirectionText,
                ["angleMathDeg"] = -angle, ["centerUncertaintyPx"] = centerUncertainty,
                ["uncertaintyAvailable"] = uncertaintyAvailable, ["uncertaintySource"] = uncertaintySource,
                ["offsetUpperBound"] = offsetUpperBound, ["uncertaintyOk"] = uncertaintyOk,
                ["withinTolerance"] = within, ["toleranceEnabled"] = toleranceEnabled,
                ["qualityStatusA"] = qualityA is null ? "unknown" : "known",
                ["qualityStatusB"] = qualityB is null ? "unknown" : "known",
                ["referenceQualityOk"] = referenceQualityOk, ["measuredQualityOk"] = measuredQualityOk,
                ["referenceQualityReason"] = referenceQualityFailure ?? "ok",
                ["measuredQualityReason"] = measuredQualityFailure ?? "ok",
                ["evaluationState"] = evaluationState, ["reason"] = reason, ["diagnostics"] = diag
            },
            [ToleranceGeometry.Segment("circle-centre-offset", new(referenceCenter, measuredCenter))]));
    }

    /// <summary>上游圆拟合的可选质量证据：缺省表示调用方没有提供，不等于质量合格。</summary>
    private sealed record FitQuality(double? FitError, int? SampleCount, double? CoverageDeg,
        double? CenterStdDevX = null, double? CenterStdDevY = null, double? CenterStdDev = null,
        double? CenterUncertainty = null, double? RadiusStdDev = null);

    private static void ValidateCircle(VisionCircle circle, string port)
    {
        if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y) || !double.IsFinite(circle.Radius)
            || Math.Abs(circle.X) > 100_000_000 || Math.Abs(circle.Y) > 100_000_000 || Math.Abs(circle.Radius) > 100_000_000)
            throw new InvalidOperationException($"measure.concentricity {port} must be finite within +/-100000000 px.");
        if (circle.Radius <= 0)
            throw new InvalidOperationException($"measure.concentricity {port} radius must be positive.");
    }

    private static (VisionCircle Circle, double Scale) MapCircle(VisionCircle circle, VisionTransform2D? transform)
    {
        if (transform is null) return (circle, 1d);
        var center = transform.Apply(new VisionPoint2D(circle.X, circle.Y));
        var px = transform.Apply(new VisionPoint2D(circle.X + 1, circle.Y));
        var py = transform.Apply(new VisionPoint2D(circle.X, circle.Y + 1));
        var sx = MeasurementMath.Hypot(px.X - center.X, px.Y - center.Y);
        var sy = MeasurementMath.Hypot(py.X - center.X, py.Y - center.Y);
        var scale = Math.Sqrt(sx * sy);
        if (!double.IsFinite(scale) || scale <= 0 || !double.IsFinite(center.X) || !double.IsFinite(center.Y))
            throw new InvalidOperationException("measure.concentricity circle transform produced a non-finite or degenerate mapping.");
        var mapped = new VisionCircle(center.X, center.Y, circle.Radius * scale);
        ValidateCircle(mapped, "mapped circle");
        return (mapped, scale);
    }

    private static double NormalizeAngle360(double angle)
    {
        var value = angle % 360;
        return value < 0 ? value + 360 : value;
    }

    private static double StricterUpperLimit(double first, double second)
    {
        if (first <= 0) return second;
        if (second <= 0) return first;
        return Math.Min(first, second);
    }

    private static string? EvaluateQuality(
        FitQuality? quality, string role, bool requireKnown,
        double maxFitError, int minSampleCount, double minCoverageDeg)
    {
        if (quality is null) return requireKnown ? "quality-unknown:" + role : null;
        if (maxFitError > 0)
        {
            if (quality.FitError is not { } fitError) return "quality-unknown:" + role;
            if (fitError > maxFitError + 1e-12) return "quality-insufficient:" + role;
        }
        if (minSampleCount > 0)
        {
            if (quality.SampleCount is not { } sampleCount) return "quality-unknown:" + role;
            if (sampleCount < minSampleCount) return "quality-insufficient:" + role;
        }
        if (minCoverageDeg > 0)
        {
            if (quality.CoverageDeg is not { } coverageDeg) return "quality-unknown:" + role;
            if (coverageDeg < minCoverageDeg) return "quality-insufficient:" + role;
        }
        return null;
    }

    private static (double? Value, string Source) ResolveCenterUncertainty(FitQuality? quality, double frameScale)
    {
        if (quality is null) return (null, "unavailable");
        if (quality.CenterStdDevX is { } stdX && quality.CenterStdDevY is { } stdY)
            return (Math.Sqrt(stdX * stdX + stdY * stdY) * frameScale, "quality-center-stddev");
        if (quality.CenterStdDev is { } std) return (std * frameScale, "quality-center-stddev");
        if (quality.CenterUncertainty is { } uncertainty) return (uncertainty * frameScale, "quality-center-stddev");
        if (quality.FitError is { } fitError)
        {
            var coverage = quality.CoverageDeg ?? 360;
            var lever = Math.Max(1e-9, 1 - Math.Cos(Math.Max(1e-9, coverage / 2 * Math.PI / 180)));
            return (fitError / lever * frameScale, "quality-fit-error-coverage");
        }
        return (null, "unavailable");
    }

    private static FitQuality? ReadFirstQuality(NodeExecutionContext context, string label, params string[] ports)
    {
        foreach (var port in ports)
            if (context.TryGetValue(port, out _)) return ReadQuality(context, label, port);
        return null;
    }

    private static FitQuality? ReadQuality(NodeExecutionContext context, string label, string port)
    {
        if (!context.TryGetValue(port, out var value)) return null;
        var json = value.Require<string>(port);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"{label} quality '{port}' must be a JSON object with fitError/sampleCount/coverageDeg.");
            double? fitError = null; int? sampleCount = null; double? coverageDeg = null;
            double? centerStdDevX = null; double? centerStdDevY = null; double? centerStdDev = null;
            double? centerUncertainty = null; double? radiusStdDev = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var key = property.Name;
                if (key.Equals("fitError", StringComparison.OrdinalIgnoreCase) || key.Equals("rmsError", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("residualPx", StringComparison.OrdinalIgnoreCase) || key.Equals("inlierResidualRms", StringComparison.OrdinalIgnoreCase))
                    fitError = property.Value.GetDouble();
                else if (key.Equals("sampleCount", StringComparison.OrdinalIgnoreCase) || key.Equals("inlierCount", StringComparison.OrdinalIgnoreCase))
                    sampleCount = property.Value.GetInt32();
                else if (key.Equals("coverageDeg", StringComparison.OrdinalIgnoreCase))
                    coverageDeg = property.Value.GetDouble();
                else if (key.Equals("centerStdDevX", StringComparison.OrdinalIgnoreCase))
                    centerStdDevX = property.Value.GetDouble();
                else if (key.Equals("centerStdDevY", StringComparison.OrdinalIgnoreCase))
                    centerStdDevY = property.Value.GetDouble();
                else if (key.Equals("centerStdDev", StringComparison.OrdinalIgnoreCase) || key.Equals("centerStdDevPx", StringComparison.OrdinalIgnoreCase))
                    centerStdDev = property.Value.GetDouble();
                else if (key.Equals("centerUncertaintyPx", StringComparison.OrdinalIgnoreCase) || key.Equals("centerUncertainty", StringComparison.OrdinalIgnoreCase))
                    centerUncertainty = property.Value.GetDouble();
                else if (key.Equals("radiusStdDev", StringComparison.OrdinalIgnoreCase) || key.Equals("radiusUncertainty", StringComparison.OrdinalIgnoreCase))
                    radiusStdDev = property.Value.GetDouble();
            }
            if (fitError is < 0 || sampleCount is < 0 || coverageDeg is < 0 or > 360
                || centerStdDevX is < 0 || centerStdDevY is < 0 || centerStdDev is < 0
                || centerUncertainty is < 0 || radiusStdDev is < 0)
                throw new InvalidOperationException($"{label} quality '{port}' has out-of-range values.");
            return new FitQuality(fitError, sampleCount, coverageDeg,
                centerStdDevX, centerStdDevY, centerStdDev, centerUncertainty, radiusStdDev);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{label} quality '{port}' is not valid JSON: {ex.Message}");
        }
    }
}
