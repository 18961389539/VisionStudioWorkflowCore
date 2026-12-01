using VisionStudio.Abstractions;
using VisionStudio.Engine.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 轮廓度（tolerance.profile，2026-10-27 · 缺口分析 P1-14）。
///
/// 现场缺口：形状公差里唯一还没落地的是"轮廓度"。`measure.contourDeviation` 做的是
/// **实测轮廓 vs 另一条实测轮廓**的距离，而图纸上的轮廓度是**实测轮廓 vs 理论轮廓**：
/// 公差带的宽度是按理论几何算出来的，跟金标件无关。
///
/// 本节点用理论直线或理论圆做基准，逐点算**有符号法向距离**：
/// - 直线：正值在 +90° 法向侧（右向线的图像下方）；
/// - 圆：正值在圆外（半径偏大）。
///
/// 三种公差带口径，与图纸标注一一对应：
/// - bilateral：公差带对称跨在理论轮廓两侧，实测带宽 = max − min；
/// - unilateralOutside：公差带只在材料外侧，要求所有偏差 ≥ −ε，带宽 = max(0, max)；
/// - unilateralInside：同理在内侧，带宽 = max(0, −min)。
/// 单侧模式下若有点落在错误一侧，直接判不合格并在 diagnostics 写明 crossedSampleCount——
/// 这比"把越界点也算进带宽"更接近计量室的口径。
/// </summary>
public sealed class ProfileToleranceNode : IVisionNodeExecutor
{
    public string Type => "tolerance.profile";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var mode = node.GetString("mode", "bilateral").Trim().ToLowerInvariant();
        if (mode is not ("bilateral" or "unilateraloutside" or "unilateralinside"))
            throw new InvalidOperationException(
                "tolerance.profile mode must be bilateral, unilateralOutside or unilateralInside.");

        var tolerance = node.GetDouble("tolerance", 0);
        if (!double.IsFinite(tolerance) || tolerance is < 0 or > 1_000_000)
            throw new InvalidOperationException("tolerance.profile tolerance must be finite within 0..1000000 (0 disables).");
        var samples = context.Require<IReadOnlyList<VisionPoint2D>>("samples");
        if (samples.Count > ToleranceGeometry.MaxPoints)
            throw new InvalidOperationException(
                $"tolerance.profile sample budget exceeded (max {ToleranceGeometry.MaxPoints} points).");
        if (samples.Count < 3)
        {
            return ValueTask.FromResult(ToleranceGeometry.Missing(samples.Count,
                $"profile needs at least 3 samples, got {samples.Count}", nodeType: Type));
        }

        var hasLine = context.TryGetValue("nominalLine", out _);
        var hasCircle = context.TryGetValue("nominalCircle", out _);
        if (hasLine == hasCircle)
            throw new InvalidOperationException(
                "tolerance.profile requires exactly one nominal: nominalLine or nominalCircle.");

        var measurementOnly = node.GetBool("measurementOnly", false);
        // measurementOnly 是"只报告不判定"：即使 tolerance>0 也不得产出 pass/fail 判定。
        var gateEnabled = tolerance > 0 && !measurementOnly;
        // tolerance=0 不再静默算合格：报告场景必须显式声明 measurementOnly，避免配方漏配公差被当成 PASS。
        if (!gateEnabled && !measurementOnly)
            throw new InvalidOperationException(
                "tolerance.profile tolerance=0 disables the gate; set measurementOnly=true to report the profile without a judgement.");
        var unit = node.GetString("unit", "px").Trim();
        if (unit.Length is < 1 or > 16)
            throw new InvalidOperationException("tolerance.profile unit must be 1..16 characters (label only, no conversion).");
        // 标定来源必须是真实标定/变换溯源（px→物理的 VisionTransform2D，携带来源/尺度/坐标系）；
        // unit 标签本身不构成标定证据，没有真实尺度来源时只允许量测报告。
        var calibrationConnected = context.TryGetValue("calibration", out var calibrationValue);
        var calibrationSource = string.Equals(unit, "px", StringComparison.OrdinalIgnoreCase) ? "pixel-uncalibrated" : "declared-unit";
        if (calibrationConnected)
        {
            var calibration = calibrationValue.Require<VisionTransform2D>("calibration");
            CoordinateValidation.ValidateTransform(calibration, "tolerance.profile.calibration");
            if (!string.Equals(calibration.SourceUnit, "px", StringComparison.OrdinalIgnoreCase)
                || string.Equals(calibration.TargetUnit, "px", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "tolerance.profile.calibration must map pixel coordinates to a physical unit (sourceUnit=px, targetUnit=physical).");
            if (!string.Equals(calibration.TargetUnit, unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"tolerance.profile unit '{unit}' does not match calibration target unit '{calibration.TargetUnit}'. Align the unit label with the calibration provenance.");
            calibrationSource = $"transform:{calibration.SourceFrame}->{calibration.TargetFrame}";
        }
        if (!string.Equals(unit, "px", StringComparison.OrdinalIgnoreCase) && !measurementOnly && !calibrationConnected)
            throw new InvalidOperationException(
                $"tolerance.profile.unit-not-calibrated: unit '{unit}' is a label only. Wire a calibration transform (px -> {unit}) carrying real scale/frame provenance, keep px here, or set measurementOnly=true to report without a judgement.");

        var deviations = new double[samples.Count];
        var parameters = new double[samples.Count];
        var nominalRadius = 0d;
        var nominalLength = 0d;
        if (hasLine)
        {
            var line = context.Require<VisionLine2D>("nominalLine");
            var (_, ux, uy, length) = ToleranceGeometry.Line(line);
            nominalLength = length;
            for (var index = 0; index < samples.Count; index++)
            {
                var point = samples[index];
                GdtMath.Finite(point.X, point.Y);
                var rx = point.X - line.Start.X;
                var ry = point.Y - line.Start.Y;
                // 有符号法向距离：正 = 线的 +90° 侧（右向线即图像下方）。
                deviations[index] = ry * ux - rx * uy;
                parameters[index] = rx * ux + ry * uy;
            }
        }
        else
        {
            var circle = context.Require<VisionCircle>("nominalCircle");
            GdtMath.Finite(circle.X, circle.Y, circle.Radius);
            if (circle.Radius <= 0)
                throw new InvalidOperationException("tolerance.profile nominalCircle radius must be positive.");
            nominalRadius = circle.Radius;
            for (var index = 0; index < samples.Count; index++)
            {
                var point = samples[index];
                GdtMath.Finite(point.X, point.Y);
                var dx = point.X - circle.X;
                var dy = point.Y - circle.Y;
                deviations[index] = Math.Sqrt(dx * dx + dy * dy) - circle.Radius;
                parameters[index] = Math.Atan2(dy, dx);
            }
        }

        var maxIndex = 0;
        var minIndex = 0;
        var sum = 0d;
        var squared = 0d;
        for (var index = 0; index < deviations.Length; index++)
        {
            if (deviations[index] > deviations[maxIndex]) maxIndex = index;
            if (deviations[index] < deviations[minIndex]) minIndex = index;
            sum += deviations[index];
            squared += deviations[index] * deviations[index];
        }

        var maxDeviation = deviations[maxIndex];
        var minDeviation = deviations[minIndex];
        var mean = sum / deviations.Length;
        var rms = Math.Sqrt(squared / deviations.Length);

        var epsilon = 1e-9;
        var crossed = 0;
        double profile;
        switch (mode)
        {
            case "unilateraloutside":
                crossed = deviations.Count(value => value < -epsilon);
                profile = Math.Max(0, maxDeviation);
                break;
            case "unilateralinside":
                crossed = deviations.Count(value => value > epsilon);
                profile = Math.Max(0, -minDeviation);
                break;
            default:
                profile = maxDeviation - minDeviation;
                break;
        }

        // 样本顺序校验：乱序样本直接按输入相邻点算间距会低估采样误差。
        // 圆基准先把角度展开成连续序列，再检测方向反转。
        var orderedParameters = new double[samples.Count];
        if (hasLine)
            Array.Copy(parameters, orderedParameters, parameters.Length);
        else
        {
            orderedParameters[0] = parameters[0];
            for (var index = 1; index < parameters.Length; index++)
            {
                var delta = parameters[index] - parameters[index - 1];
                while (delta > Math.PI) delta -= 2 * Math.PI;
                while (delta < -Math.PI) delta += 2 * Math.PI;
                orderedParameters[index] = orderedParameters[index - 1] + delta;
            }
        }
        var orderReversals = 0;
        var expectedDirection = 0;
        var orderDirection = "undefined";
        for (var index = 1; index < orderedParameters.Length; index++)
        {
            var delta = orderedParameters[index] - orderedParameters[index - 1];
            if (Math.Abs(delta) <= 1e-9) continue;
            var sign = Math.Sign(delta);
            if (expectedDirection == 0)
            {
                expectedDirection = sign;
                orderDirection = sign > 0 ? "increasing" : "decreasing";
            }
            else if (sign != expectedDirection) orderReversals++;
        }
        var sampleOrderValid = orderReversals == 0;
        var sortedForSamplingError = !sampleOrderValid;
        var sortedIndices = Enumerable.Range(0, samples.Count).OrderBy(index => orderedParameters[index]).ToArray();

        var coverageLength = 0d;
        var maxAdjacentPointDistance = 0d;
        for (var sorted = 1; sorted < sortedIndices.Length; sorted++)
        {
            var previous = samples[sortedIndices[sorted - 1]];
            var current = samples[sortedIndices[sorted]];
            var spacing = MeasurementMath.Hypot(current.X - previous.X, current.Y - previous.Y);
            coverageLength += spacing;
            maxAdjacentPointDistance = Math.Max(maxAdjacentPointDistance, spacing);
        }
        var meanSampleSpacing = samples.Count > 1 ? coverageLength / (samples.Count - 1) : 0;

        // 理论要素范围：直线段外的样本必须显式标记，不能只按法向偏差判合格。
        var outsideExtentIndices = new List<int>();
        var extentTolerance = Math.Max(1e-6, nominalLength * 1e-9);
        if (hasLine)
        {
            for (var index = 0; index < parameters.Length; index++)
                if (parameters[index] < -extentTolerance || parameters[index] > nominalLength + extentTolerance)
                    outsideExtentIndices.Add(index);
        }
        var nominalExtentCoveredRatio = hasLine && nominalLength > 1e-12
            ? Math.Clamp((orderedParameters.Max() - orderedParameters.Min()) / nominalLength, 0, 1)
            : 1;
        var outsideExtentIndicesJson = System.Text.Json.JsonSerializer.Serialize(outsideExtentIndices.Take(256));

        var firstCrossedIndex = -1;
        if (crossed > 0)
        {
            for (var index = 0; index < deviations.Length; index++)
            {
                var wrongSide = mode == "unilateraloutside" ? deviations[index] < -epsilon : deviations[index] > epsilon;
                if (wrongSide) { firstCrossedIndex = index; break; }
            }
        }

        var worstPointIndex = mode == "unilateralinside" ? minIndex : maxIndex;
        var worstSignedDeviation = deviations[worstPointIndex];
        var outsideNominalExtent = outsideExtentIndices.Count > 0;
        var within = gateEnabled && profile <= tolerance + epsilon && crossed == 0 && !outsideNominalExtent;

        // 稀疏采样会漏掉两点之间的窄高点：贴着公差上限时要求加密复测，而不是直接放行。
        // 圆基准用弦高 s²/(8R) 作误差上界；直线基准没有曲率可依，取保守的半个采样间距。
        var samplingErrorBoundPx = hasCircle && nominalRadius > 1e-12
            ? maxAdjacentPointDistance * maxAdjacentPointDistance / (8 * nominalRadius)
            : maxAdjacentPointDistance / 2;
        var samplingDensitySufficient = !gateEnabled || samplingErrorBoundPx <= tolerance / 4 + epsilon;
        var denseResampleRequired = !samplingDensitySufficient && within && profile > tolerance * 0.8;
        if (denseResampleRequired) within = false;

        var reason = !gateEnabled ? "measurement-only"
            : crossed > 0 ? "crossed-material-side"
            : outsideNominalExtent ? "outside-nominal-extent"
            : profile > tolerance + epsilon ? "profile-exceeded"
            : denseResampleRequired ? "dense-resample-required"
            : "ok";
        var evaluationState = !gateEnabled ? "not-evaluated" : within ? "pass" : "fail";
        var worstPoint = samples[worstPointIndex];

        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("mode", mode), ("sampleCount", samples.Count), ("tolerance", tolerance),
            ("profile", profile), ("maxDeviation", maxDeviation), ("minDeviation", minDeviation),
            ("meanDeviation", mean), ("rmsDeviation", rms), ("crossedSampleCount", crossed),
            ("firstCrossedIndex", firstCrossedIndex), ("worstPointIndex", worstPointIndex),
            ("worstSignedDeviation", worstSignedDeviation),
            ("nominal", hasLine ? "line" : "circle"), ("nominalType", hasLine ? "line" : "circle"),
            ("meanSampleSpacing", meanSampleSpacing), ("maxAdjacentPointDistance", maxAdjacentPointDistance),
            ("sampleOrderValid", sampleOrderValid), ("sampleOrderDirection", orderDirection),
            ("sampleOrderReversals", orderReversals), ("sortedForSamplingError", sortedForSamplingError),
            ("nominalExtentLength", hasLine ? nominalLength : 2 * Math.PI * nominalRadius),
            ("nominalExtentKind", hasLine ? "line-segment" : "full-circle"),
            ("nominalExtentCoveredRatio", nominalExtentCoveredRatio),
            ("outsideNominalExtentCount", outsideExtentIndices.Count),
            ("outsideNominalExtentIndicesJson", outsideExtentIndicesJson),
            ("samplingErrorBoundPx", samplingErrorBoundPx),
            ("coverageLength", coverageLength), ("samplingDensitySufficient", samplingDensitySufficient),
            ("gateEnabled", gateEnabled), ("measurementOnly", measurementOnly), ("unit", unit),
            ("calibrationSource", calibrationSource), ("evaluationState", evaluationState),
            ("reason", reason), ("withinTolerance", within));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = VisionValue.Boolean(true),
                ["sampleCount"] = VisionValue.Integer(samples.Count),
                ["profile"] = VisionValue.Double(profile),
                ["maxDeviation"] = VisionValue.Double(maxDeviation),
                ["minDeviation"] = VisionValue.Double(minDeviation),
                ["meanDeviation"] = VisionValue.Double(mean),
                ["rmsDeviation"] = VisionValue.Double(rms),
                ["crossedSampleCount"] = VisionValue.Integer(crossed),
                ["firstCrossedIndex"] = VisionValue.Integer(firstCrossedIndex),
                ["worstPointIndex"] = VisionValue.Integer(worstPointIndex),
                ["worstSignedDeviation"] = VisionValue.Double(worstSignedDeviation),
                ["worstPoint"] = VisionValue.Point(worstPoint),
                ["nominalType"] = VisionValue.String(hasLine ? "line" : "circle"),
                ["meanSampleSpacing"] = VisionValue.Double(meanSampleSpacing),
                ["maxAdjacentPointDistance"] = VisionValue.Double(maxAdjacentPointDistance),
                ["sampleOrderValid"] = VisionValue.Boolean(sampleOrderValid),
                ["sampleOrderDirection"] = VisionValue.String(orderDirection),
                ["sampleOrderReversals"] = VisionValue.Integer(orderReversals),
                ["sortedForSamplingError"] = VisionValue.Boolean(sortedForSamplingError),
                ["nominalExtentLength"] = VisionValue.Double(hasLine ? nominalLength : 2 * Math.PI * nominalRadius),
                ["nominalExtentKind"] = VisionValue.String(hasLine ? "line-segment" : "full-circle"),
                ["nominalExtentCoveredRatio"] = VisionValue.Double(nominalExtentCoveredRatio),
                ["outsideNominalExtentCount"] = VisionValue.Integer(outsideExtentIndices.Count),
                ["outsideNominalExtentIndicesJson"] = VisionValue.String(outsideExtentIndicesJson),
                ["samplingErrorBoundPx"] = VisionValue.Double(samplingErrorBoundPx),
                ["coverageLength"] = VisionValue.Double(coverageLength),
                ["samplingDensitySufficient"] = VisionValue.Boolean(samplingDensitySufficient),
                ["gateEnabled"] = VisionValue.Boolean(gateEnabled),
                ["evaluationState"] = VisionValue.String(evaluationState),
                ["unit"] = VisionValue.String(unit),
                ["calibrationSource"] = VisionValue.String(calibrationSource),
                ["reason"] = VisionValue.String(reason),
                ["withinTolerance"] = VisionValue.Boolean(within),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["mode"] = mode, ["sampleCount"] = samples.Count, ["tolerance"] = tolerance,
                ["profile"] = profile, ["maxDeviation"] = maxDeviation, ["minDeviation"] = minDeviation,
                ["meanDeviation"] = mean, ["rmsDeviation"] = rms, ["crossedSampleCount"] = crossed,
                ["firstCrossedIndex"] = firstCrossedIndex, ["worstPointIndex"] = worstPointIndex,
                ["worstSignedDeviation"] = worstSignedDeviation,
                ["meanSampleSpacing"] = meanSampleSpacing, ["maxAdjacentPointDistance"] = maxAdjacentPointDistance,
                ["sampleOrderValid"] = sampleOrderValid, ["sampleOrderDirection"] = orderDirection,
                ["sampleOrderReversals"] = orderReversals, ["sortedForSamplingError"] = sortedForSamplingError,
                ["nominalExtentLength"] = hasLine ? nominalLength : 2 * Math.PI * nominalRadius,
                ["nominalExtentKind"] = hasLine ? "line-segment" : "full-circle",
                ["nominalExtentCoveredRatio"] = nominalExtentCoveredRatio,
                ["outsideNominalExtentCount"] = outsideExtentIndices.Count,
                ["outsideNominalExtentIndicesJson"] = outsideExtentIndicesJson,
                ["samplingErrorBoundPx"] = samplingErrorBoundPx, ["coverageLength"] = coverageLength,
                ["samplingDensitySufficient"] = samplingDensitySufficient,
                ["nominal"] = hasLine ? "line" : "circle", ["nominalType"] = hasLine ? "line" : "circle",
                ["gateEnabled"] = gateEnabled, ["evaluationState"] = evaluationState,
                ["unit"] = unit, ["calibrationSource"] = calibrationSource,
                ["reason"] = reason, ["withinTolerance"] = within,
                ["diagnostics"] = diagnostics
            }));
    }
}
