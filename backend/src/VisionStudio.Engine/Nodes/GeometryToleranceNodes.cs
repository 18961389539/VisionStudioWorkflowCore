using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class WallThicknessNode : IVisionNodeExecutor
{
    public string Type => "measure.wallThickness";

    private readonly record struct RadialSample(VisionPoint2D Inner, VisionPoint2D Outer, double ThicknessPx);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var inner = ToleranceGeometry.Circle(context, "inner");
        var outer = ToleranceGeometry.Circle(context, "outer");
        if (outer.Radius <= inner.Radius)
            throw new InvalidOperationException("measure.wallThickness requires outer.radius > inner.radius.");
        var count = node.GetInt("sampleCount", 360);
        var start = node.GetDouble("startAngleDeg", 0);
        if (count is < 8 or > 4096 || !double.IsFinite(start) || start is < -3600 or > 3600)
            throw new InvalidOperationException("Wall samples must be 8..4096 and start angle -3600..3600 degrees.");
        var thicknessMode = node.GetString("thicknessMode", "radial").Trim().ToLowerInvariant();
        if (thicknessMode is not ("radial" or "diametral"))
            throw new InvalidOperationException("measure.wallThickness thicknessMode must be radial or diametral.");

        VisionTransform2D? calibration = null;
        var unit = "px";
        var calibrationSource = "pixel-uncalibrated";
        if (context.TryGetValue("calibration", out var calibrationValue))
        {
            calibration = calibrationValue.Require<VisionTransform2D>("calibration");
            ThicknessCalibration.Validate(calibration, "measure.wallThickness.calibration");
            unit = calibration.TargetUnit;
            calibrationSource = $"transform:{calibration.SourceFrame}->{calibration.TargetFrame}";
        }

        var dx = outer.X - inner.X;
        var dy = outer.Y - inner.Y;
        var distance = MeasurementMath.Hypot(dx, dy);
        if (distance + inner.Radius > outer.Radius)
        {
            var missOuterCenter = calibration is null
                ? new VisionPoint2D(outer.X, outer.Y)
                : calibration.Apply(new VisionPoint2D(outer.X, outer.Y));
            var missInnerCenter = calibration is null
                ? new VisionPoint2D(inner.X, inner.Y)
                : calibration.Apply(new VisionPoint2D(inner.X, inner.Y));
            var missCenterOffsetX = missOuterCenter.X - missInnerCenter.X;
            var missCenterOffsetY = missOuterCenter.Y - missInnerCenter.Y;
            var missCenterDistance = MeasurementMath.Hypot(missCenterOffsetX, missCenterOffsetY);
            var missScale = calibration is null ? 1d : ThicknessCalibration.ScaleEstimate(calibration);
            var missOuterRadius = outer.Radius * missScale;
            var missInnerRadius = inner.Radius * missScale;
            var missRadialThickness = missOuterRadius - missInnerRadius;
            var missConcentricity = missRadialThickness > 1e-12 ? missCenterDistance / missRadialThickness : 0;
            var missDiag = CoordinateValidation.Diagnostics(Type, ("found", false), ("reason", "inner-disk-not-contained"),
                ("contained", false), ("centerDistance", distance), ("innerRadius", inner.Radius), ("outerRadius", outer.Radius),
                ("centerOffsetX", missCenterOffsetX), ("centerOffsetY", missCenterOffsetY),
                ("radialThickness", missRadialThickness), ("diametralThickness", 2 * missRadialThickness),
                ("concentricity", missConcentricity), ("thicknessMode", thicknessMode), ("unit", unit),
                ("calibrationSource", calibrationSource));
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "inner-disk-not-contained", new()
            {
                ["contained"] = VisionValue.Boolean(false),
                ["centerDistance"] = VisionValue.Double(distance),
                ["centerOffsetX"] = VisionValue.Double(missCenterOffsetX),
                ["centerOffsetY"] = VisionValue.Double(missCenterOffsetY),
                ["concentricity"] = VisionValue.Double(missConcentricity),
                ["outerRadius"] = VisionValue.Double(missOuterRadius),
                ["innerRadius"] = VisionValue.Double(missInnerRadius),
                ["radialThickness"] = VisionValue.Double(missRadialThickness),
                ["diametralThickness"] = VisionValue.Double(2 * missRadialThickness),
                ["toleranceEnabled"] = VisionValue.Boolean(false),
                ["samplesJson"] = VisionValue.String("[]"),
                ["diagnostics"] = VisionValue.String(missDiag),
                ["thicknessMode"] = VisionValue.String(thicknessMode),
                ["unit"] = VisionValue.String(unit),
                ["qualityPassed"] = VisionValue.Boolean(false),
                ["nestedValid"] = VisionValue.Boolean(false),
                ["outerContourValid"] = VisionValue.Boolean(true),
                ["innerContourValid"] = VisionValue.Boolean(true),
                ["intersectionCount"] = VisionValue.Integer(2),
                ["correspondenceScore"] = VisionValue.Double(0)
            }, nodeType: Type));
        }

        var radialLimitMin = Math.Max(0, outer.Radius - inner.Radius - distance);
        var radialLimitMax = outer.Radius - inner.Radius + distance;

        RadialSample RadialAt(double angleDeg)
        {
            var radians = angleDeg * Math.PI / 180;
            var ux = Math.Cos(radians);
            var uy = Math.Sin(radians);
            var projection = dx * ux + dy * uy;
            var t = projection + Math.Sqrt(Math.Max(0, outer.Radius * outer.Radius - distance * distance + projection * projection));
            var a = new VisionPoint2D(inner.X + inner.Radius * ux, inner.Y + inner.Radius * uy);
            var b = new VisionPoint2D(inner.X + t * ux, inner.Y + t * uy);
            return new RadialSample(a, b, Math.Max(0, t - inner.Radius));
        }

        double RadialThicknessPx(double angleDeg)
        {
            var radians = angleDeg * Math.PI / 180;
            var ux = Math.Cos(radians);
            var uy = Math.Sin(radians);
            var projection = dx * ux + dy * uy;
            var t = projection + Math.Sqrt(Math.Max(0, outer.Radius * outer.Radius - distance * distance + projection * projection));
            return Math.Max(0, t - inner.Radius);
        }

        double DiametralThicknessPx(double angleDeg, out VisionPoint2D innerPlus, out VisionPoint2D innerMinus,
            out VisionPoint2D outerPlus, out VisionPoint2D outerMinus)
        {
            var radians = angleDeg * Math.PI / 180;
            var ux = Math.Cos(radians);
            var uy = Math.Sin(radians);
            var projection = dx * ux + dy * uy;
            var root = Math.Sqrt(Math.Max(0, outer.Radius * outer.Radius - distance * distance + projection * projection));
            var tPlus = projection + root;
            var tMinus = -projection + root;
            innerPlus = new VisionPoint2D(inner.X + inner.Radius * ux, inner.Y + inner.Radius * uy);
            innerMinus = new VisionPoint2D(inner.X - inner.Radius * ux, inner.Y - inner.Radius * uy);
            outerPlus = new VisionPoint2D(inner.X + tPlus * ux, inner.Y + tPlus * uy);
            outerMinus = new VisionPoint2D(inner.X - tMinus * ux, inner.Y - tMinus * uy);
            return Math.Max(0, tPlus + tMinus - 2 * inner.Radius);
        }

        double ValuePx(double angleDeg)
            => thicknessMode == "radial"
                ? RadialThicknessPx(angleDeg)
                : DiametralThicknessPx(angleDeg, out _, out _, out _, out _);

        double ValueUnit(double angleDeg)
        {
            if (thicknessMode == "radial")
            {
                var radial = RadialAt(angleDeg);
                return calibration is null
                    ? radial.ThicknessPx
                    : ThicknessCalibration.MapLength(calibration, radial.Inner, radial.Outer);
            }
            var px = DiametralThicknessPx(angleDeg, out var innerPlus, out var innerMinus, out var outerPlus, out var outerMinus);
            if (calibration is null) return px;
            var outerChord = ThicknessCalibration.MapLength(calibration, outerMinus, outerPlus);
            var innerDiameter = ThicknessCalibration.MapLength(calibration, innerMinus, innerPlus);
            return Math.Max(0, outerChord - innerDiameter);
        }

        var values = new double[count];
        var rawPxValues = new double[count];
        var samples = new List<object>(count);
        var overlays = new List<VisionOverlay>();
        var stride = Math.Max(1, (int)Math.Ceiling(count / 200d));

        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var angle = start + 360d * i / count;
            var value = ValueUnit(angle);
            values[i] = value;
            rawPxValues[i] = ValuePx(angle);
            var radial = RadialAt(angle);
            var a = radial.Inner;
            var b = radial.Outer;
            VisionPoint2D oppositeInner = default;
            VisionPoint2D oppositeOuter = default;
            if (thicknessMode == "diametral")
            {
                DiametralThicknessPx(angle, out _, out var innerMinus, out _, out var outerMinus);
                oppositeInner = innerMinus;
                oppositeOuter = outerMinus;
            }
            samples.Add(new
            {
                Index = i,
                AngleDeg = angle,
                AngleUnit = "deg",
                AngleDirection = "image-y-down; increasing atan2 angle is clockwise on screen",
                CoordinateBasis = "image-pixel",
                ReferenceCenter = "inner-circle-center",
                Inner = a,
                Outer = b,
                Thickness = value,
                ThicknessPx = rawPxValues[i],
                ThicknessMode = thicknessMode,
                ContourPosition = i / (double)count,
                Valid = true,
                Confidence = 1d,
                Unit = unit,
                OppositeInner = thicknessMode == "diametral" ? oppositeInner : (VisionPoint2D?)null,
                OppositeOuter = thicknessMode == "diametral" ? oppositeOuter : (VisionPoint2D?)null
            });
            if (i % stride == 0)
            {
                overlays.Add(ToleranceGeometry.Segment($"wall-{i}", new(a, b)));
                if (thicknessMode == "diametral")
                    overlays.Add(ToleranceGeometry.Segment($"wall-opposite-{i}", new(oppositeInner, oppositeOuter)));
            }
        }

        var weights = Enumerable.Repeat(1d, count).ToArray();
        var allValid = Enumerable.Repeat(true, count).ToArray();
        var filterModeRaw = node.GetString("outlierFilter", "none").Trim().ToLowerInvariant();
        var filterMode = filterModeRaw switch
        {
            "" or "none" => "none",
            "mad" => "mad",
            "huber" => "huber",
            "medianwindow" or "median" => "medianWindow",
            _ => throw new InvalidOperationException("measure.wallThickness outlierFilter must be one of [none, mad, huber, medianWindow].")
        };
        var outlierThreshold = node.GetDouble("outlierThreshold", 3);
        if (!double.IsFinite(outlierThreshold) || outlierThreshold < 0)
            throw new InvalidOperationException("measure.wallThickness outlierThreshold must be finite and >= 0.");
        var medianWindowValue = node.GetDouble("medianWindowSize", 5);
        if (!double.IsFinite(medianWindowValue) || medianWindowValue is < 3 or > 101 || medianWindowValue != Math.Truncate(medianWindowValue))
            throw new InvalidOperationException("measure.wallThickness medianWindowSize must be an integer within 3..101.");
        var filtered = ThicknessStatistics.Filter(values, weights, allValid,
            new ThicknessFilterOptions(filterMode, outlierThreshold, (int)medianWindowValue), cyclic: true);
        var summary = filtered.Summary;
        var rawSummary = filtered.RawSummary;

        var fineCount = Math.Max(4096, count * 8);
        double fineSum = 0;
        for (var i = 0; i < fineCount; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            fineSum += ValueUnit(start + 360d * i / fineCount);
        }
        var meanAnalytic = fineSum / fineCount;

        double analyticMinUnit;
        double analyticMaxUnit;
        double analyticMinAngle;
        double analyticMaxAngle;
        var similarity = calibration is null || ThicknessCalibration.IsSimilarity(calibration, out _);
        var scaleEstimate = ThicknessCalibration.ScaleEstimate(calibration);
        var similarityScale = 1d;
        if (calibration is not null && ThicknessCalibration.IsSimilarity(calibration, out var similarityValue))
            similarityScale = similarityValue;
        if (calibration is null) similarityScale = 1d;

        double NormalizeAngle(double angle)
        {
            angle %= 360;
            if (angle < 0) angle += 360;
            return angle;
        }
        double AngleOfVector(double x, double y) => NormalizeAngle(Math.Atan2(y, x) * 180d / Math.PI);

        if (thicknessMode == "radial")
        {
            analyticMinUnit = radialLimitMin * similarityScale;
            analyticMaxUnit = radialLimitMax * similarityScale;
            analyticMinAngle = distance > 1e-12 ? AngleOfVector(-dx, -dy) : 0;
            analyticMaxAngle = distance > 1e-12 ? AngleOfVector(dx, dy) : 0;
        }
        else
        {
            var diametralMinPx = Math.Max(0, 2 * (Math.Sqrt(Math.Max(0, outer.Radius * outer.Radius - distance * distance)) - inner.Radius));
            var diametralMaxPx = 2 * (outer.Radius - inner.Radius);
            analyticMinUnit = diametralMinPx * similarityScale;
            analyticMaxUnit = diametralMaxPx * similarityScale;
            analyticMinAngle = distance > 1e-12 ? AngleOfVector(-dy, dx) : 0;
            analyticMaxAngle = distance > 1e-12 ? AngleOfVector(dx, dy) : 0;
        }

        double primaryMin;
        double primaryMax;
        double minAngleDeg;
        double maxAngleDeg;
        var minMaxSource = "analytic-closed-form";
        if (filterMode == "none" && similarity)
        {
            primaryMin = analyticMinUnit;
            primaryMax = analyticMaxUnit;
            minAngleDeg = analyticMinAngle;
            maxAngleDeg = analyticMaxAngle;
        }
        else
        {
            primaryMin = summary.Min;
            primaryMax = summary.Max;
            minAngleDeg = summary.MinIndex >= 0 ? NormalizeAngle(start + 360d * summary.MinIndex / count) : 0;
            maxAngleDeg = summary.MaxIndex >= 0 ? NormalizeAngle(start + 360d * summary.MaxIndex / count) : 0;
            minMaxSource = filterMode != "none" ? "filtered-samples" : "calibrated-samples";
        }

        var mean = summary.Mean;
        var deviation = summary.Std;
        var median = summary.Median;
        var p01 = summary.P01;
        var p99 = summary.P99;
        var variation = primaryMax - primaryMin;
        var cv = Math.Abs(mean) > 1e-12 ? deviation / Math.Abs(mean) : 0;
        var uniformity = mean > 1e-12 ? Math.Max(0, 1 - variation / mean) : 0;
        var meanApproximationError = Math.Abs(mean - meanAnalytic);
        var angularStepDeg = 360d / count;
        var samplingPhaseDeg = ((start % 360) + 360) % 360;

        var maxMeanApproximationError = node.GetDouble("maxMeanApproximationError", 0);
        if (!double.IsFinite(maxMeanApproximationError) || maxMeanApproximationError < 0)
            throw new InvalidOperationException("measure.wallThickness maxMeanApproximationError must be finite and >= 0 (0 disables).");
        var samplingDensitySufficient = maxMeanApproximationError <= 0 || meanApproximationError <= maxMeanApproximationError;
        var nominal = node.GetDouble("nominalThickness", 0);
        var tolerance = node.GetDouble("tolerance", 0);
        if (!double.IsFinite(nominal) || nominal < 0) throw new InvalidOperationException("nominalThickness must be finite and >= 0 (0 disables the gate).");
        if (!double.IsFinite(tolerance) || tolerance < 0) throw new InvalidOperationException("tolerance must be finite and >= 0.");
        if (nominal > 0 && tolerance <= 0) throw new InvalidOperationException("tolerance must be > 0 when nominalThickness is set.");
        var minimumLimit = node.GetDouble("minThicknessLimit", 0);
        var maximumLimit = node.GetDouble("maxThicknessLimit", 0);
        if (!double.IsFinite(minimumLimit) || minimumLimit < 0 || !double.IsFinite(maximumLimit) || maximumLimit < 0
            || maximumLimit > 0 && maximumLimit < minimumLimit)
            throw new InvalidOperationException("Wall thickness extrema limits must be finite, non-negative and ordered.");
        var maxVariationLimit = node.GetDouble("maxThicknessVariation", 0);
        var maxStdLimit = node.GetDouble("maxStdThickness", 0);
        if (!double.IsFinite(maxVariationLimit) || maxVariationLimit < 0 || !double.IsFinite(maxStdLimit) || maxStdLimit < 0)
            throw new InvalidOperationException("Wall thickness variation/std limits must be finite and non-negative.");
        var innerUncertaintyPx = node.GetDouble("innerUncertaintyPx", 0.5);
        var outerUncertaintyPx = node.GetDouble("outerUncertaintyPx", 0.5);
        var calibrationUncertaintyLimit = node.GetDouble("calibrationUncertainty", 0);
        if (!double.IsFinite(innerUncertaintyPx) || innerUncertaintyPx < 0
            || !double.IsFinite(outerUncertaintyPx) || outerUncertaintyPx < 0
            || !double.IsFinite(calibrationUncertaintyLimit) || calibrationUncertaintyLimit < 0)
            throw new InvalidOperationException("Wall thickness uncertainty parameters must be finite and non-negative.");

        var meanWithin = nominal <= 0 || Math.Abs(mean - nominal) <= tolerance;
        var variationWithin = maxVariationLimit <= 0 || variation <= maxVariationLimit + 1e-9;
        var stdWithin = maxStdLimit <= 0 || deviation <= maxStdLimit + 1e-9;
        var within = meanWithin
            && (minimumLimit <= 0 || primaryMin >= minimumLimit)
            && (maximumLimit <= 0 || primaryMax <= maximumLimit)
            && variationWithin && stdWithin
            && samplingDensitySufficient;
        var gatesEnabled = nominal > 0 || minimumLimit > 0 || maximumLimit > 0 || maxMeanApproximationError > 0
            || maxVariationLimit > 0 || maxStdLimit > 0;
        var reason = !meanWithin ? "mean-thickness-exceeded"
            : minimumLimit > 0 && primaryMin < minimumLimit ? "min-thickness-below-limit"
            : maximumLimit > 0 && primaryMax > maximumLimit ? "max-thickness-above-limit"
            : !variationWithin ? "thickness-variation-exceeded"
            : !stdWithin ? "std-thickness-exceeded"
            : !samplingDensitySufficient ? "sampling-density-insufficient"
            : "ok";
        var evaluationState = !gatesEnabled ? "not-evaluated" : within ? "pass" : "fail";

        var outerCenter = calibration is null
            ? new VisionPoint2D(outer.X, outer.Y)
            : calibration.Apply(new VisionPoint2D(outer.X, outer.Y));
        var innerCenter = calibration is null
            ? new VisionPoint2D(inner.X, inner.Y)
            : calibration.Apply(new VisionPoint2D(inner.X, inner.Y));
        if (!double.IsFinite(outerCenter.X) || !double.IsFinite(outerCenter.Y)
            || !double.IsFinite(innerCenter.X) || !double.IsFinite(innerCenter.Y))
            throw new InvalidOperationException("Calibration transform produced a non-finite centre.");
        var centerOffsetX = outerCenter.X - innerCenter.X;
        var centerOffsetY = outerCenter.Y - innerCenter.Y;
        var centerDistance = MeasurementMath.Hypot(centerOffsetX, centerOffsetY);
        var outerRadius = outer.Radius * scaleEstimate;
        var innerRadius = inner.Radius * scaleEstimate;
        var radialThickness = outerRadius - innerRadius;
        var diametralThickness = 2 * radialThickness;
        var concentricity = radialThickness > 1e-12 ? centerDistance / radialThickness : 0;

        var samplingUncertainty = Math.Sqrt(
            (count > 0 ? deviation * deviation / count : 0)
            + meanApproximationError * meanApproximationError) * scaleEstimate;
        var uncertainty = ThicknessStatistics.CombineUncertainty(
            innerUncertaintyPx * scaleEstimate,
            outerUncertaintyPx * scaleEstimate,
            samplingUncertainty,
            calibration is null ? 0 : calibrationUncertaintyLimit);

        var anomalies = filtered.Anomalies;
        var anomaliesJson = JsonSerializer.Serialize(anomalies.Select(item => new
        {
            index = item.Index,
            angleDeg = item.Index >= 0 && item.Index < count ? NormalizeAngle(start + 360d * item.Index / count) : 0,
            rawThickness = item.RawThickness,
            filteredThickness = item.FilteredThickness,
            threshold = item.Threshold,
            reason = item.Reason
        }));

        var samplesJson = JsonSerializer.Serialize(samples.Select((item, index) => new
        {
            Index = index,
            AngleDeg = start + 360d * index / count,
            AngleUnit = "deg",
            AngleDirection = "image-y-down; increasing atan2 angle is clockwise on screen",
            CoordinateBasis = "image-pixel",
            ReferenceCenter = "inner-circle-center",
            Inner = RadialAt(start + 360d * index / count).Inner,
            Outer = RadialAt(start + 360d * index / count).Outer,
            Thickness = values[index],
            ThicknessPx = rawPxValues[index],
            ThicknessMode = thicknessMode,
            FilteredThickness = index < filtered.FilteredValues.Count && double.IsFinite(filtered.FilteredValues[index])
                ? filtered.FilteredValues[index] : values[index],
            ContourPosition = index / (double)count,
            Valid = filtered.Valid[index],
            Outlier = filtered.Outlier[index],
            Confidence = filtered.Outlier[index] ? 0.3d : 1d,
            Unit = unit
        }));

        var minRadial = RadialAt(minAngleDeg);
        var maxRadial = RadialAt(maxAngleDeg);
        overlays.Add(new("wall-minimum", VisionOverlayType.Line,
            X: minRadial.Inner.X, Y: minRadial.Inner.Y, X2: minRadial.Outer.X, Y2: minRadial.Outer.Y,
            Stroke: within ? "#faad14" : "#f5222d", StrokeWidth: 4, Label: $"min={primaryMin:0.###} {unit}"));
        overlays.Add(new("wall-maximum", VisionOverlayType.Line,
            X: maxRadial.Inner.X, Y: maxRadial.Inner.Y, X2: maxRadial.Outer.X, Y2: maxRadial.Outer.Y,
            Stroke: "#fa541c", StrokeWidth: 3, Label: $"max={primaryMax:0.###} {unit}"));
        for (var i = 0; i < count; i += stride)
        {
            var radial = RadialAt(start + 360d * i / count);
            var normalized = primaryMax > primaryMin + 1e-12
                ? Math.Clamp((values[i] - primaryMin) / (primaryMax - primaryMin), 0, 1)
                : 0.5;
            overlays.Add(new($"wall-heat-{i}", VisionOverlayType.Line,
                X: radial.Inner.X, Y: radial.Inner.Y, X2: radial.Outer.X, Y2: radial.Outer.Y,
                Stroke: ThicknessPalette.HeatColor(normalized), StrokeWidth: 1.5));
        }

        var diag = CoordinateValidation.Diagnostics(Type,
            ("found", true), ("contained", true), ("sampleCount", count), ("centerDistance", distance),
            ("thicknessMode", thicknessMode), ("unit", unit), ("calibrationSource", calibrationSource),
            ("minThickness", primaryMin), ("maxThickness", primaryMax), ("meanThickness", mean),
            ("medianThickness", median), ("stdDev", deviation), ("stdThickness", deviation),
            ("p01Thickness", p01), ("p99Thickness", p99),
            ("variation", variation), ("cv", cv), ("uniformity", uniformity),
            ("minAngleDeg", minAngleDeg), ("maxAngleDeg", maxAngleDeg),
            ("centerOffsetX", centerOffsetX), ("centerOffsetY", centerOffsetY),
            ("outerRadius", outerRadius), ("innerRadius", innerRadius),
            ("radialThickness", radialThickness), ("diametralThickness", diametralThickness),
            ("concentricity", concentricity),
            ("nominalThickness", nominal), ("tolerance", tolerance),
            ("minThicknessLimit", minimumLimit), ("maxThicknessLimit", maximumLimit),
            ("maxThicknessVariation", maxVariationLimit), ("maxStdThickness", maxStdLimit),
            ("meanWithinTolerance", meanWithin), ("withinTolerance", within), ("qualityPassed", within),
            ("reason", reason), ("minMaxSource", minMaxSource), ("integrationMethod", "midpoint-uniform-angle"),
            ("meanIsApproximate", true), ("angularStepDeg", angularStepDeg), ("samplingPhaseDeg", samplingPhaseDeg),
            ("meanAnalytic", meanAnalytic), ("meanApproximationError", meanApproximationError),
            ("samplingDensitySufficient", samplingDensitySufficient),
            ("gatesEnabled", gatesEnabled), ("evaluationState", evaluationState),
            ("outlierFilter", filterMode), ("outlierCount", anomalies.Count),
            ("thicknessUncertainty", uncertainty.TotalUncertainty),
            ("confidenceInterval95", uncertainty.ConfidenceInterval95),
            ("angleDirection", "image-y-down; increasing atan2 angle is clockwise on screen"));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true),
            ["contained"] = VisionValue.Boolean(true),
            ["sampleCount"] = VisionValue.Integer(count),
            ["centerDistance"] = VisionValue.Double(centerDistance),
            ["minThickness"] = VisionValue.Double(primaryMin),
            ["maxThickness"] = VisionValue.Double(primaryMax),
            ["meanThickness"] = VisionValue.Double(mean),
            ["medianThickness"] = VisionValue.Double(median),
            ["variation"] = VisionValue.Double(variation),
            ["stdDev"] = VisionValue.Double(deviation),
            ["stdThickness"] = VisionValue.Double(deviation),
            ["thicknessStdDev"] = VisionValue.Double(deviation),
            ["p01Thickness"] = VisionValue.Double(p01),
            ["p99Thickness"] = VisionValue.Double(p99),
            ["minAngleDeg"] = VisionValue.Double(minAngleDeg),
            ["maxAngleDeg"] = VisionValue.Double(maxAngleDeg),
            ["centerOffsetX"] = VisionValue.Double(centerOffsetX),
            ["centerOffsetY"] = VisionValue.Double(centerOffsetY),
            ["concentricity"] = VisionValue.Double(concentricity),
            ["outerRadius"] = VisionValue.Double(outerRadius),
            ["innerRadius"] = VisionValue.Double(innerRadius),
            ["radialThickness"] = VisionValue.Double(radialThickness),
            ["diametralThickness"] = VisionValue.Double(diametralThickness),
            ["thicknessMode"] = VisionValue.String(thicknessMode),
            ["unit"] = VisionValue.String(unit),
            ["cv"] = VisionValue.Double(cv),
            ["uniformity"] = VisionValue.Double(uniformity),
            ["withinTolerance"] = VisionValue.Boolean(within),
            ["qualityPassed"] = VisionValue.Boolean(within),
            ["reason"] = VisionValue.String(reason),
            ["toleranceEnabled"] = VisionValue.Boolean(gatesEnabled),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["angleDirection"] = VisionValue.String("image-y-down; increasing atan2 angle is clockwise on screen"),
            ["minMaxSource"] = VisionValue.String(minMaxSource),
            ["integrationMethod"] = VisionValue.String("midpoint-uniform-angle"),
            ["meanIsApproximate"] = VisionValue.Boolean(true),
            ["angularStepDeg"] = VisionValue.Double(angularStepDeg),
            ["samplingPhaseDeg"] = VisionValue.Double(samplingPhaseDeg),
            ["meanAnalytic"] = VisionValue.Double(meanAnalytic),
            ["meanApproximationError"] = VisionValue.Double(meanApproximationError),
            ["samplingDensitySufficient"] = VisionValue.Boolean(samplingDensitySufficient),
            ["rawMinThickness"] = VisionValue.Double(rawSummary.Min),
            ["rawMaxThickness"] = VisionValue.Double(rawSummary.Max),
            ["rawMeanThickness"] = VisionValue.Double(rawSummary.Mean),
            ["rawStdThickness"] = VisionValue.Double(rawSummary.Std),
            ["outlierCount"] = VisionValue.Integer(anomalies.Count),
            ["anomaliesJson"] = VisionValue.String(anomaliesJson),
            ["innerContourUncertainty"] = VisionValue.Double(uncertainty.InnerContourUncertainty),
            ["outerContourUncertainty"] = VisionValue.Double(uncertainty.OuterContourUncertainty),
            ["samplingUncertainty"] = VisionValue.Double(uncertainty.SamplingUncertainty),
            ["calibrationUncertainty"] = VisionValue.Double(uncertainty.CalibrationUncertainty),
            ["thicknessUncertainty"] = VisionValue.Double(uncertainty.TotalUncertainty),
            ["confidenceInterval95"] = VisionValue.Double(uncertainty.ConfidenceInterval95),
            ["outerContourValid"] = VisionValue.Boolean(true),
            ["innerContourValid"] = VisionValue.Boolean(true),
            ["nestedValid"] = VisionValue.Boolean(true),
            ["intersectionCount"] = VisionValue.Integer(0),
            ["correspondenceScore"] = VisionValue.Double(1),
            ["samplesJson"] = VisionValue.String(samplesJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summaryDict = new Dictionary<string, object?>
        {
            ["found"] = true,
            ["contained"] = true,
            ["thicknessMode"] = thicknessMode,
            ["unit"] = unit,
            ["calibrationSource"] = calibrationSource,
            ["minThickness"] = primaryMin,
            ["maxThickness"] = primaryMax,
            ["meanThickness"] = mean,
            ["medianThickness"] = median,
            ["stdDev"] = deviation,
            ["stdThickness"] = deviation,
            ["p01Thickness"] = p01,
            ["p99Thickness"] = p99,
            ["variation"] = variation,
            ["minAngleDeg"] = minAngleDeg,
            ["maxAngleDeg"] = maxAngleDeg,
            ["centerDistance"] = centerDistance,
            ["centerOffsetX"] = centerOffsetX,
            ["centerOffsetY"] = centerOffsetY,
            ["concentricity"] = concentricity,
            ["outerRadius"] = outerRadius,
            ["innerRadius"] = innerRadius,
            ["radialThickness"] = radialThickness,
            ["diametralThickness"] = diametralThickness,
            ["meanAnalytic"] = meanAnalytic,
            ["meanApproximationError"] = meanApproximationError,
            ["angularStepDeg"] = angularStepDeg,
            ["samplingPhaseDeg"] = samplingPhaseDeg,
            ["sampleCount"] = count,
            ["withinTolerance"] = within,
            ["qualityPassed"] = within,
            ["reason"] = reason,
            ["toleranceEnabled"] = gatesEnabled,
            ["evaluationState"] = evaluationState,
            ["diagnostics"] = diag
        };
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summaryDict, overlays));
    }
}
