using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed partial class ContourThicknessNode
{

    private RegionOutcome BuildSuccessOutcome(
        int regionId, int innerIndex, int outerIndex, Settings settings,
        VisionTransform2D? calibration, string unit, string calibrationSource,
        ContourThicknessMeasurement.Result result, string overlayPrefix,
        VisionPoint2D[] innerPoints, VisionPoint2D[] outerPoints,
        CancellationToken cancellationToken)
    {
        var samples = result.Samples.ToArray();
        var count = samples.Length;
        var weights = new double[count];
        var rawUnit = new double[count];
        var geometricallyValid = new bool[count];
        var valid = new bool[count];
        for (var i = 0; i < count; i++)
        {
            var sample = samples[i];
            weights[i] = sample.Weight;
            if (!sample.Valid)
            {
                valid[i] = false;
                rawUnit[i] = 0;
                continue;
            }
            var thickness = calibration is null
                ? sample.Thickness
                : ThicknessCalibration.MapLength(calibration, sample.Inner, sample.Outer);
            if (!double.IsFinite(thickness))
            {
                valid[i] = false;
                rawUnit[i] = 0;
                continue;
            }
            rawUnit[i] = thickness;
            geometricallyValid[i] = true;
            valid[i] = true;
        }
        var jumpAnomalies = new List<ThicknessAnomaly>();
        if (settings.MaxJump > 0)
        {
            for (var i = 0; i < count; i++)
            {
                if (!valid[i]) continue;
                var previous = (i - 1 + count) % count;
                var steps = 0;
                while (previous != i && !valid[previous] && steps < count)
                {
                    previous = (previous - 1 + count) % count;
                    steps++;
                }
                if (previous == i || !valid[previous]) continue;
                if (Math.Abs(rawUnit[i] - rawUnit[previous]) > settings.MaxJump + 1e-9)
                {
                    valid[i] = false;
                    jumpAnomalies.Add(new ThicknessAnomaly(i, "adjacent-thickness-jump",
                        rawUnit[i], rawUnit[i], settings.MaxJump));
                }
            }
        }
        var filtered = ThicknessStatistics.Filter(rawUnit, weights, valid,
            new ThicknessFilterOptions(settings.OutlierFilter, settings.OutlierThreshold, settings.MedianWindow), cyclic: true);
        var anomalies = jumpAnomalies.Concat(filtered.Anomalies).OrderBy(item => item.Index).ToArray();
        var summary = filtered.Summary;
        var rawSummary = filtered.RawSummary;
        if (!double.IsFinite(summary.Min) || summary.MinIndex < 0)
        {
            return MissingOutcome(regionId, innerIndex, outerIndex, "sampling-coverage-incomplete", false,
                settings, unit, calibrationSource,
                result with { Reason = "sampling-coverage-incomplete", Samples = [] },
                overlayPrefix, cancellationToken, innerPoints, outerPoints);
        }

        var innerCentroid = Centroid(innerPoints);
        var exactMinUnit = double.NaN;
        if (result.MinimumExact && result.MinimumLine is not null)
        {
            exactMinUnit = calibration is null
                ? result.Minimum
                : ThicknessCalibration.MapLength(calibration, result.MinimumInner, result.MinimumOuter);
        }
        var useExactMinimum = settings.OutlierFilter == "none" && result.MinimumExact
            && double.IsFinite(exactMinUnit);
        double primaryMin;
        double primaryMax;
        double minAngleDeg;
        double maxAngleDeg;
        double minContourPosition;
        double maxContourPosition;
        VisionPoint2D minInnerPoint;
        VisionPoint2D minOuterPoint;
        VisionLine2D minLine;
        var maxIndex = summary.MaxIndex;
        if (useExactMinimum)
        {
            primaryMin = exactMinUnit;
            primaryMax = summary.Max;
            minInnerPoint = result.MinimumInner;
            minOuterPoint = result.MinimumOuter;
            minLine = result.MinimumLine!.Value;
            minAngleDeg = AngleDeg(minInnerPoint, innerCentroid);
            var nearest = 0;
            var best = double.PositiveInfinity;
            for (var i = 0; i < count; i++)
            {
                if (!samples[i].Valid) continue;
                var distance = MeasurementMath.Hypot(samples[i].Inner.X - minInnerPoint.X, samples[i].Inner.Y - minInnerPoint.Y);
                if (distance < best) { best = distance; nearest = i; }
            }
            minContourPosition = samples.Length > 0 ? samples[nearest].ContourPosition : 0;
        }
        else
        {
            primaryMin = summary.Min;
            primaryMax = summary.Max;
            var minSample = samples[summary.MinIndex];
            minInnerPoint = minSample.Inner;
            minOuterPoint = minSample.Outer;
            minLine = new VisionLine2D(minSample.Inner, minSample.Outer);
            minAngleDeg = minSample.AngleDeg;
            minContourPosition = minSample.ContourPosition;
        }
        var maxSample = samples[maxIndex];
        maxAngleDeg = maxSample.AngleDeg;
        maxContourPosition = maxSample.ContourPosition;
        var variation = primaryMax - primaryMin;
        var maxUnsampledArc = result.Samples.Count > 0 ? result.Samples.Max(sample => sample.Weight) : 0;
        var samplingUncertaintyPx = maxUnsampledArc / 2;
        var scale = ThicknessCalibration.ScaleEstimate(calibration);
        var uncertainty = ThicknessStatistics.CombineUncertainty(
            settings.InnerUncertaintyPx * scale,
            settings.OuterUncertaintyPx * scale,
            samplingUncertaintyPx * scale,
            calibration is null ? 0 : settings.CalibrationUncertainty);
        var largestGapUnit = result.LargestContourGapPx * scale;
        var longestValidRunUnit = filtered.LongestValidRunLength * scale;

        var lower = settings.Lower;
        var upper = settings.Upper;
        var thicknessOk = primaryMin >= lower && (upper == 0 || primaryMax <= upper);
        var variationOk = settings.MaxVariation <= 0 || variation <= settings.MaxVariation + 1e-9;
        var stdOk = settings.MaxStd <= 0 || summary.Std <= settings.MaxStd + 1e-9;
        var validRatioOk = settings.MinValidRatio <= 0 || summary.ValidRatio >= settings.MinValidRatio - 1e-9;
        var invalidRatioOk = settings.MaxInvalidRatio <= 0 || 1 - summary.ValidRatio <= settings.MaxInvalidRatio + 1e-9;
        var coverageOk = settings.MinCoverage <= 0 || summary.ValidRatio >= settings.MinCoverage - 1e-9;
        var gapOk = settings.MaxGap <= 0 || largestGapUnit <= settings.MaxGap + 1e-9;
        var continuousOk = settings.MinContinuousLength <= 0 || longestValidRunUnit >= settings.MinContinuousLength - 1e-9;
        var jumpOk = settings.MaxJump <= 0 || jumpAnomalies.Count == 0;
        var pass = thicknessOk && variationOk && stdOk && validRatioOk && invalidRatioOk
            && coverageOk && gapOk && continuousOk && jumpOk;
        var reason = "ok";
        if (!thicknessOk) reason = primaryMin < lower ? "min-thickness-below-limit" : "max-thickness-above-limit";
        else if (!variationOk) reason = "thickness-variation-exceeded";
        else if (!stdOk) reason = "std-thickness-exceeded";
        else if (!validRatioOk) reason = "valid-sample-ratio-below-minimum";
        else if (!invalidRatioOk) reason = "invalid-sample-ratio-exceeded";
        else if (!coverageOk) reason = "contour-coverage-below-minimum";
        else if (!gapOk) reason = "contour-gap-exceeded";
        else if (!continuousOk) reason = "continuous-valid-length-below-minimum";
        else if (!jumpOk) reason = "adjacent-thickness-jump-exceeded";

        var thin = 0;
        var outside = 0;
        var upperFailures = 0;
        for (var i = 0; i < count; i++)
        {
            if (!samples[i].Valid || !double.IsFinite(rawUnit[i])) continue;
            if (rawUnit[i] < lower) thin++;
            if (rawUnit[i] < lower || upper > 0 && rawUnit[i] > upper) outside++;
            if (upper > 0 && rawUnit[i] > upper) upperFailures++;
        }
        var minimumExact = useExactMinimum;
        var extremaBasis = settings.Method is "minimumDistance" or "normal"
            ? "minimum=exact-global-distance; maximum=discrete-samples-only"
            : "minimum=valid-samples; maximum=discrete-samples-only";
        if (result.GapAffectedMinimum)
            extremaBasis += "; exact-minimum-excluded-by-gap";
        var samplesJson = SerializeSuccessSamples(samples, rawUnit, filtered, geometricallyValid, lower, upper, unit);
        var anomaliesJson = JsonSerializer.Serialize(anomalies.Select(item => new
        {
            index = item.Index,
            angleDeg = item.Index >= 0 && item.Index < samples.Length ? samples[item.Index].AngleDeg : 0,
            contourPosition = item.Index >= 0 && item.Index < samples.Length ? samples[item.Index].ContourPosition : 0,
            rawThickness = item.RawThickness,
            filteredThickness = item.FilteredThickness,
            threshold = item.Threshold,
            reason = item.Reason
        }));
        var gapJson = SerializeGapIntervals(result.GapIntervals);
        var invalidRanges = BuildInvalidRanges(
            Enumerable.Range(0, count).Select(i => !filtered.Valid[i]).ToArray(), samples);
        var invalidIntervalsJson = JsonSerializer.Serialize(new
        {
            gapIntervals = (result.GapIntervals ?? []).Select(gap => new
            {
                contour = gap.Contour,
                segmentIndex = gap.SegmentIndex,
                arcStart = gap.ArcStart,
                arcEnd = gap.ArcEnd,
                lengthPx = gap.LengthPx
            }),
            invalidSampleRanges = invalidRanges
        });
        var invalidIndices = Enumerable.Range(0, count).Where(i => !filtered.Valid[i]).Take(256).ToArray();
        var invalidIndicesJson = result.InvalidIndices is { Count: > 0 } && result.InvalidIndices.Count > invalidIndices.Length
            ? JsonSerializer.Serialize(result.InvalidIndices)
            : JsonSerializer.Serialize(invalidIndices);
        var diag = CoordinateValidation.Diagnostics(Type,
            ("found", true), ("reason", reason), ("measurementValid", true), ("qualityPassed", pass),
            ("contained", result.Contained), ("thicknessMethod", settings.Method), ("unit", unit),
            ("calibrationSource", calibrationSource), ("sampleStep", settings.Step),
            ("maxSamplesPerBoundary", settings.Budget), ("sampleCount", count),
            ("requestedSamples", result.RequestedSamples), ("invalidSamples", result.InvalidSamples),
            ("invalidSampleIndices", invalidIndicesJson), ("samplesTruncated", false),
            ("coverageComplete", true), ("samplingPlanComplete", true),
            ("extremaGuaranteed", false), ("minimumExact", minimumExact), ("maximumExact", false),
            ("maxUnsampledArcPx", maxUnsampledArc), ("samplingUncertaintyPx", samplingUncertaintyPx),
            ("outerContourValid", result.OuterContourValid), ("innerContourValid", result.InnerContourValid),
            ("nestedValid", result.NestedValid), ("intersectionCount", result.IntersectionCount),
            ("correspondenceScore", result.CorrespondenceScore), ("gapDetected", result.GapDetected),
            ("gapSegmentCount", result.GapSegmentCount), ("largestContourGapPx", result.LargestContourGapPx),
            ("gapAffectedMinimum", result.GapAffectedMinimum),
            ("minThickness", primaryMin), ("maxThickness", primaryMax), ("meanThickness", summary.Mean),
            ("medianThickness", summary.Median), ("stdThickness", summary.Std),
            ("p01Thickness", summary.P01), ("p99Thickness", summary.P99), ("variation", variation),
            ("minAngleDeg", minAngleDeg), ("maxAngleDeg", maxAngleDeg),
            ("minContourPosition", minContourPosition), ("maxContourPosition", maxContourPosition),
            ("outlierFilter", settings.OutlierFilter), ("outlierCount", anomalies.Length),
            ("validSampleRatio", summary.ValidRatio), ("contourCoverage", summary.ValidRatio),
            ("longestValidContinuousLength", longestValidRunUnit),
            ("thicknessUncertainty", uncertainty.TotalUncertainty),
            ("confidenceInterval95", uncertainty.ConfidenceInterval95),
            ("lowerThicknessLimit", lower), ("upperThicknessLimit", upper),
            ("maxThicknessVariation", settings.MaxVariation), ("maxStdThickness", settings.MaxStd),
            ("minValidSampleRatio", settings.MinValidRatio), ("maxInvalidSampleRatio", settings.MaxInvalidRatio),
            ("minContourCoverage", settings.MinCoverage), ("maxGapBetweenContours", settings.MaxGap),
            ("minValidContinuousLength", settings.MinContinuousLength),
            ("maxAdjacentThicknessJump", settings.MaxJump));
        var outputs = new Dictionary<string, VisionValue>(StringComparer.Ordinal)
        {
            ["found"] = VisionValue.Boolean(true),
            ["contained"] = VisionValue.Boolean(result.Contained),
            ["measurementValid"] = VisionValue.Boolean(true),
            ["qualityPassed"] = VisionValue.Boolean(pass),
            ["withinTolerance"] = VisionValue.Boolean(pass),
            ["reason"] = VisionValue.String(reason),
            ["pairingFailureReason"] = VisionValue.String(""),
            ["thicknessMethod"] = VisionValue.String(settings.Method),
            ["unit"] = VisionValue.String(unit),
            ["sampleCount"] = VisionValue.Integer(count),
            ["requestedSamples"] = VisionValue.Integer(result.RequestedSamples),
            ["invalidSamples"] = VisionValue.Integer(result.InvalidSamples),
            ["invalidSampleIndicesJson"] = VisionValue.String(invalidIndicesJson),
            ["invalidIntervalsJson"] = VisionValue.String(invalidIntervalsJson),
            ["samplesTruncated"] = VisionValue.Boolean(false),
            ["coverageComplete"] = VisionValue.Boolean(true),
            ["samplingPlanComplete"] = VisionValue.Boolean(true),
            ["extremaGuaranteed"] = VisionValue.Boolean(false),
            ["minimumExact"] = VisionValue.Boolean(minimumExact),
            ["maximumExact"] = VisionValue.Boolean(false),
            ["extremaBasis"] = VisionValue.String(extremaBasis),
            ["maxUnsampledArcPx"] = VisionValue.Double(maxUnsampledArc),
            ["samplingUncertaintyPx"] = VisionValue.Double(samplingUncertaintyPx),
            ["thinSampleCount"] = VisionValue.Integer(thin),
            ["outOfToleranceSampleCount"] = VisionValue.Integer(outside),
            ["upperFailureCount"] = VisionValue.Integer(upperFailures),
            ["minThickness"] = VisionValue.Double(primaryMin),
            ["maxThickness"] = VisionValue.Double(primaryMax),
            ["meanThickness"] = VisionValue.Double(summary.Mean),
            ["medianThickness"] = VisionValue.Double(summary.Median),
            ["stdThickness"] = VisionValue.Double(summary.Std),
            ["stdDev"] = VisionValue.Double(summary.Std),
            ["thicknessStdDev"] = VisionValue.Double(summary.Std),
            ["p01Thickness"] = VisionValue.Double(summary.P01),
            ["p99Thickness"] = VisionValue.Double(summary.P99),
            ["variation"] = VisionValue.Double(variation),
            ["minAngleDeg"] = VisionValue.Double(minAngleDeg),
            ["maxAngleDeg"] = VisionValue.Double(maxAngleDeg),
            ["minContourPosition"] = VisionValue.Double(minContourPosition),
            ["maxContourPosition"] = VisionValue.Double(maxContourPosition),
            ["minInnerPoint"] = VisionValue.Point(minInnerPoint),
            ["minOuterPoint"] = VisionValue.Point(minOuterPoint),
            ["minLine"] = VisionValue.Line(minLine),
            ["rawMinThickness"] = VisionValue.Double(rawSummary.Min),
            ["rawMaxThickness"] = VisionValue.Double(rawSummary.Max),
            ["rawMeanThickness"] = VisionValue.Double(rawSummary.Mean),
            ["rawStdThickness"] = VisionValue.Double(rawSummary.Std),
            ["outlierCount"] = VisionValue.Integer(anomalies.Length),
            ["anomaliesJson"] = VisionValue.String(anomaliesJson),
            ["innerContourUncertainty"] = VisionValue.Double(uncertainty.InnerContourUncertainty),
            ["outerContourUncertainty"] = VisionValue.Double(uncertainty.OuterContourUncertainty),
            ["samplingUncertainty"] = VisionValue.Double(uncertainty.SamplingUncertainty),
            ["calibrationUncertainty"] = VisionValue.Double(uncertainty.CalibrationUncertainty),
            ["thicknessUncertainty"] = VisionValue.Double(uncertainty.TotalUncertainty),
            ["confidenceInterval95"] = VisionValue.Double(uncertainty.ConfidenceInterval95),
            ["outerContourValid"] = VisionValue.Boolean(result.OuterContourValid),
            ["innerContourValid"] = VisionValue.Boolean(result.InnerContourValid),
            ["nestedValid"] = VisionValue.Boolean(result.NestedValid),
            ["intersectionCount"] = VisionValue.Integer(result.IntersectionCount),
            ["correspondenceScore"] = VisionValue.Double(result.CorrespondenceScore),
            ["gapDetected"] = VisionValue.Boolean(result.GapDetected),
            ["gapSegmentCount"] = VisionValue.Integer(result.GapSegmentCount),
            ["gapIntervalsJson"] = VisionValue.String(gapJson),
            ["samplesJson"] = VisionValue.String(samplesJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var overlays = BuildSuccessOverlays(overlayPrefix, result, samples, rawUnit, geometricallyValid,
            filtered, primaryMin, primaryMax, minLine, maxSample, pass, lower, upper, unit, innerPoints, outerPoints);
        var summaryDict = new Dictionary<string, object?>
        {
            ["found"] = true,
            ["reason"] = reason,
            ["measurementValid"] = true,
            ["qualityPassed"] = pass,
            ["withinTolerance"] = pass,
            ["contained"] = result.Contained,
            ["pairingFailureReason"] = null,
            ["measurementMode"] = settings.LegacyMode,
            ["thicknessMethod"] = settings.Method,
            ["unit"] = unit,
            ["calibrationSource"] = calibrationSource,
            ["sampleCount"] = count,
            ["requestedSamples"] = result.RequestedSamples,
            ["invalidSamples"] = result.InvalidSamples,
            ["invalidSampleIndicesJson"] = invalidIndicesJson,
            ["samplesTruncated"] = false,
            ["sampleStep"] = settings.Step,
            ["maxSamplesPerBoundary"] = settings.Budget,
            ["coverageComplete"] = true,
            ["samplingPlanComplete"] = true,
            ["extremaGuaranteed"] = false,
            ["minimumExact"] = minimumExact,
            ["maximumExact"] = false,
            ["extremaBasis"] = extremaBasis,
            ["maxUnsampledArcPx"] = maxUnsampledArc,
            ["samplingUncertaintyPx"] = samplingUncertaintyPx,
            ["lowerThicknessLimit"] = lower,
            ["upperThicknessLimit"] = upper,
            ["minThickness"] = primaryMin,
            ["maxThickness"] = primaryMax,
            ["meanThickness"] = summary.Mean,
            ["medianThickness"] = summary.Median,
            ["stdThickness"] = summary.Std,
            ["stdDev"] = summary.Std,
            ["thicknessStdDev"] = summary.Std,
            ["p01Thickness"] = summary.P01,
            ["p99Thickness"] = summary.P99,
            ["variation"] = variation,
            ["minAngleDeg"] = minAngleDeg,
            ["maxAngleDeg"] = maxAngleDeg,
            ["minContourPosition"] = minContourPosition,
            ["maxContourPosition"] = maxContourPosition,
            ["rawMinThickness"] = rawSummary.Min,
            ["rawMaxThickness"] = rawSummary.Max,
            ["rawMeanThickness"] = rawSummary.Mean,
            ["rawStdThickness"] = rawSummary.Std,
            ["outlierCount"] = anomalies.Length,
            ["thinSampleCount"] = thin,
            ["outOfToleranceSampleCount"] = outside,
            ["upperFailureCount"] = upperFailures,
            ["outOfToleranceCount"] = outside,
            ["innerContourUncertainty"] = uncertainty.InnerContourUncertainty,
            ["outerContourUncertainty"] = uncertainty.OuterContourUncertainty,
            ["samplingUncertainty"] = uncertainty.SamplingUncertainty,
            ["calibrationUncertainty"] = uncertainty.CalibrationUncertainty,
            ["thicknessUncertainty"] = uncertainty.TotalUncertainty,
            ["confidenceInterval95"] = uncertainty.ConfidenceInterval95,
            ["outerContourValid"] = result.OuterContourValid,
            ["innerContourValid"] = result.InnerContourValid,
            ["nestedValid"] = result.NestedValid,
            ["intersectionCount"] = result.IntersectionCount,
            ["correspondenceScore"] = result.CorrespondenceScore,
            ["gapDetected"] = result.GapDetected,
            ["gapSegmentCount"] = result.GapSegmentCount,
            ["largestContourGapPx"] = result.LargestContourGapPx,
            ["gapAffectedMinimum"] = result.GapAffectedMinimum,
            ["algorithmBackend"] = "jlvision",
            ["diagnostics"] = diag
        };
        return new RegionOutcome
        {
            RegionId = regionId,
            InnerIndex = innerIndex,
            OuterIndex = outerIndex,
            GeometryFound = true,
            QualityPassed = pass,
            Reason = reason,
            ThicknessMethod = settings.Method,
            Unit = unit,
            Contained = result.Contained,
            MinThickness = primaryMin,
            MaxThickness = primaryMax,
            MeanThickness = summary.Mean,
            StdThickness = summary.Std,
            MedianThickness = summary.Median,
            P01Thickness = summary.P01,
            P99Thickness = summary.P99,
            CorrespondenceScore = result.CorrespondenceScore,
            SampleCount = count,
            InvalidSamples = result.InvalidSamples,
            Outputs = outputs,
            Summary = summaryDict,
            Overlays = overlays
        };
    }

    private static string SerializeFailureSamples(
        IReadOnlyList<ContourThicknessMeasurement.Sample> samples, Settings settings, string unit)
        => JsonSerializer.Serialize(samples.Select(sample => new
        {
            sample.Boundary,
            sample.Index,
            sample.ArcLength,
            sample.Weight,
            sample.Inner,
            sample.Outer,
            Thickness = sample.Valid ? sample.Thickness : 0,
            RawThickness = sample.Valid ? sample.Thickness : 0,
            FilteredThickness = sample.Valid ? sample.Thickness : 0,
            sample.AngleDeg,
            sample.ContourPosition,
            sample.Valid,
            sample.InGap,
            Confidence = sample.Valid ? 1d : 0d,
            Unit = unit,
            WithinTolerance = sample.Valid && sample.Thickness >= settings.Lower
                && (settings.Upper == 0 || sample.Thickness <= settings.Upper)
        }));

    private static string SerializeSuccessSamples(
        ContourThicknessMeasurement.Sample[] samples,
        double[] rawUnit,
        ThicknessFilterResult filtered,
        bool[] geometricallyValid,
        double lower,
        double upper,
        string unit)
        => JsonSerializer.Serialize(samples.Select((sample, index) =>
        {
            var effectiveValid = filtered.Valid[index];
            var outlier = filtered.Outlier[index];
            var raw = sample.Valid && double.IsFinite(rawUnit[index]) ? rawUnit[index] : 0;
            var filteredValue = index < filtered.FilteredValues.Count && double.IsFinite(filtered.FilteredValues[index])
                ? filtered.FilteredValues[index] : raw;
            var neighborInvalid = (index > 0 && !filtered.Valid[index - 1])
                || (index + 1 < samples.Length && !filtered.Valid[index + 1]);
            var confidence = !sample.Valid ? 0d : outlier ? 0.3d : neighborInvalid ? 0.7d : 1d;
            return new
            {
                sample.Boundary,
                sample.Index,
                sample.ArcLength,
                sample.Weight,
                sample.Inner,
                sample.Outer,
                Thickness = raw,
                RawThickness = raw,
                FilteredThickness = filteredValue,
                sample.AngleDeg,
                sample.ContourPosition,
                Valid = effectiveValid,
                Outlier = outlier,
                sample.InGap,
                Confidence = confidence,
                Unit = unit,
                WithinTolerance = geometricallyValid[index] && raw >= lower && (upper == 0 || raw <= upper)
            };
        }));

    private static string SerializeGapIntervals(IReadOnlyList<ContourThicknessMeasurement.GapInterval>? intervals)
        => JsonSerializer.Serialize((intervals ?? []).Select(gap => new
        {
            contour = gap.Contour,
            segmentIndex = gap.SegmentIndex,
            arcStart = gap.ArcStart,
            arcEnd = gap.ArcEnd,
            lengthPx = gap.LengthPx
        }));

    private static object[] BuildInvalidRanges(IReadOnlyList<bool> invalid, IReadOnlyList<ContourThicknessMeasurement.Sample> samples)
    {
        var ranges = new List<object>();
        var start = -1;
        for (var i = 0; i <= invalid.Count; i++)
        {
            var isInvalid = i < invalid.Count && invalid[i];
            if (isInvalid && start < 0) start = i;
            if (!isInvalid && start >= 0)
            {
                ranges.Add(new
                {
                    startIndex = start,
                    endIndex = i - 1,
                    startArcLength = start < samples.Count ? samples[start].ArcLength : 0,
                    endArcLength = i - 1 < samples.Count && i - 1 >= 0 ? samples[i - 1].ArcLength : 0
                });
                start = -1;
            }
        }
        return ranges.ToArray();
    }

    private static List<VisionOverlay> BuildSuccessOverlays(
        string prefix,
        ContourThicknessMeasurement.Result result,
        ContourThicknessMeasurement.Sample[] samples,
        double[] rawUnit,
        bool[] geometricallyValid,
        ThicknessFilterResult filtered,
        double primaryMin,
        double primaryMax,
        VisionLine2D minLine,
        ContourThicknessMeasurement.Sample maxSample,
        bool pass,
        double lower,
        double upper,
        string unit,
        VisionPoint2D[] innerPoints,
        VisionPoint2D[] outerPoints)
    {
        var overlays = new List<VisionOverlay>();
        if (innerPoints.Length >= 2)
            overlays.Add(new(prefix + "thickness-inner", VisionOverlayType.Contour, Stroke: "#597ef7",
                Points: innerPoints.Append(innerPoints[0]).Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray()));
        if (outerPoints.Length >= 2)
            overlays.Add(new(prefix + "thickness-outer", VisionOverlayType.Contour, Stroke: "#13c2c2",
                Points: outerPoints.Append(outerPoints[0]).Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray()));
        var validGeometric = new List<(ContourThicknessMeasurement.Sample Sample, int Index)>();
        for (var i = 0; i < samples.Length; i++)
            if (geometricallyValid[i]) validGeometric.Add((samples[i], i));
        if (validGeometric.Count > 0)
        {
            var stride = Math.Max(1, (int)Math.Ceiling(validGeometric.Count / 160d));
            var selected = validGeometric.Where((_, index) => index % stride == 0).ToList();
            selected.AddRange(validGeometric.Where(item => rawUnit[item.Index] < lower).OrderBy(item => rawUnit[item.Index]).Take(40));
            foreach (var (sample, index) in selected.DistinctBy(item => item.Index))
            {
                var failed = rawUnit[index] < lower || upper > 0 && rawUnit[index] > upper;
                overlays.Add(new($"{prefix}thickness-{sample.Boundary}-{sample.Index}", VisionOverlayType.Line,
                    X: sample.Inner.X, Y: sample.Inner.Y, X2: sample.Outer.X, Y2: sample.Outer.Y,
                    Stroke: failed ? "#f5222d" : "#52c41a", StrokeWidth: failed ? 2.5 : 1));
            }
            foreach (var (sample, index) in selected.DistinctBy(item => item.Index))
            {
                var normalized = primaryMax > primaryMin + 1e-12
                    ? Math.Clamp((rawUnit[index] - primaryMin) / (primaryMax - primaryMin), 0, 1)
                    : 0.5;
                overlays.Add(new($"{prefix}thickness-heat-{sample.Boundary}-{sample.Index}", VisionOverlayType.Line,
                    X: sample.Inner.X, Y: sample.Inner.Y, X2: sample.Outer.X, Y2: sample.Outer.Y,
                    Stroke: ThicknessPalette.HeatColor(normalized), StrokeWidth: 1.5));
            }
            overlays.Add(new($"{prefix}thickness-minimum", VisionOverlayType.Line,
                X: minLine.Start.X, Y: minLine.Start.Y, X2: minLine.End.X, Y2: minLine.End.Y,
                Stroke: pass ? "#faad14" : "#f5222d", StrokeWidth: 4,
                Label: $"min={primaryMin:0.###} {unit}"));
            overlays.Add(new($"{prefix}thickness-maximum", VisionOverlayType.Line,
                X: maxSample.Inner.X, Y: maxSample.Inner.Y, X2: maxSample.Outer.X, Y2: maxSample.Outer.Y,
                Stroke: "#fa541c", StrokeWidth: 3, Label: $"max={primaryMax:0.###} {unit}"));
            foreach (var (sample, _) in selected.DistinctBy(item => item.Index))
                overlays.Add(new($"{prefix}thickness-heat-point-{sample.Boundary}-{sample.Index}", VisionOverlayType.Point,
                    X: sample.Inner.X, Y: sample.Inner.Y, Stroke: ThicknessPalette.HeatColor(0.5), StrokeWidth: 1));
        }
        var invalidShown = 0;
        for (var i = 0; i < samples.Length && invalidShown < 64; i++)
        {
            if (samples[i].Valid) continue;
            overlays.Add(new($"{prefix}thickness-invalid-{i}", VisionOverlayType.Point,
                X: samples[i].Inner.X, Y: samples[i].Inner.Y, Stroke: "#fa8c16", StrokeWidth: 3));
            invalidShown++;
        }
        AddGapOverlays(overlays, prefix, result, innerPoints, outerPoints);
        return overlays;
    }

    private static void AddGapOverlays(
        List<VisionOverlay> overlays, string prefix, ContourThicknessMeasurement.Result result,
        VisionPoint2D[] innerPoints, VisionPoint2D[] outerPoints)
    {
        if (result.GapIntervals is null) return;
        var shown = 0;
        foreach (var gap in result.GapIntervals)
        {
            if (shown >= 64) break;
            var points = gap.Contour == "inner" ? innerPoints : outerPoints;
            if (gap.SegmentIndex < 0 || gap.SegmentIndex >= points.Length) continue;
            var a = points[gap.SegmentIndex];
            var b = points[(gap.SegmentIndex + 1) % points.Length];
            overlays.Add(new($"{prefix}thickness-gap-{gap.Contour}-{gap.SegmentIndex}", VisionOverlayType.Line,
                X: a.X, Y: a.Y, X2: b.X, Y2: b.Y, Stroke: "#fa8c16", StrokeWidth: 3, Label: "gap"));
            shown++;
        }
    }

    private static double AngleDeg(VisionPoint2D point, VisionPoint2D center)
    {
        var angle = Math.Atan2(point.Y - center.Y, point.X - center.X) * 180d / Math.PI;
        return angle < 0 ? angle + 360 : angle;
    }

    private static VisionPoint2D Centroid(VisionPoint2D[] points)
    {
        if (points.Length == 0) return default;
        var crossSum = 0d;
        var xSum = 0d;
        var ySum = 0d;
        for (var i = 0; i < points.Length; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Length];
            var cross = a.X * b.Y - b.X * a.Y;
            crossSum += cross;
            xSum += (a.X + b.X) * cross;
            ySum += (a.Y + b.Y) * cross;
        }
        if (Math.Abs(crossSum) <= 1e-12)
        {
            var meanX = 0d;
            var meanY = 0d;
            foreach (var point in points) { meanX += point.X; meanY += point.Y; }
            return new VisionPoint2D(meanX / points.Length, meanY / points.Length);
        }
        return new VisionPoint2D(xSum / (3 * crossSum), ySum / (3 * crossSum));
    }
}
