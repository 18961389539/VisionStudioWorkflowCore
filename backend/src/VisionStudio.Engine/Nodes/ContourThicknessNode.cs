using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed partial class ContourThicknessNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.contourThickness";

    private sealed class Settings
    {
        public string Method { get; init; } = "minimumDistance";
        public string LegacyMode { get; init; } = "shortest";
        public double Step { get; init; } = 2;
        public int Budget { get; init; } = 4096;
        public double Lower { get; init; }
        public double Upper { get; init; }
        public double MaxVariation { get; init; }
        public double MaxStd { get; init; }
        public double MinValidRatio { get; init; }
        public double MaxInvalidRatio { get; init; }
        public double MinCoverage { get; init; }
        public double MaxGap { get; init; }
        public double GapSegmentRatio { get; init; }
        public double MaxJump { get; init; }
        public double MinContinuousLength { get; init; }
        public string OutlierFilter { get; init; } = "none";
        public double OutlierThreshold { get; init; } = 3;
        public int MedianWindow { get; init; } = 5;
        public double InnerUncertaintyPx { get; init; } = 0.5;
        public double OuterUncertaintyPx { get; init; } = 0.5;
        public double CalibrationUncertainty { get; init; }
        public string RegionMode { get; init; } = "single";
        public int MaxRegions { get; init; } = 16;
    }

    private sealed class RegionOutcome
    {
        public int RegionId { get; init; }
        public int InnerIndex { get; init; }
        public int OuterIndex { get; init; }
        public bool GeometryFound { get; init; }
        public bool QualityPassed { get; init; }
        public string Reason { get; init; } = "";
        public string ThicknessMethod { get; init; } = "";
        public string Unit { get; init; } = "px";
        public bool Contained { get; init; }
        public double MinThickness { get; init; } = double.NaN;
        public double MaxThickness { get; init; } = double.NaN;
        public double MeanThickness { get; init; } = double.NaN;
        public double StdThickness { get; init; } = double.NaN;
        public double MedianThickness { get; init; } = double.NaN;
        public double P01Thickness { get; init; } = double.NaN;
        public double P99Thickness { get; init; } = double.NaN;
        public double CorrespondenceScore { get; init; }
        public long SampleCount { get; init; }
        public long InvalidSamples { get; init; }
        public Dictionary<string, VisionValue> Outputs { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, object?> Summary { get; init; } = new();
        public List<VisionOverlay> Overlays { get; init; } = new();
    }

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        var minimum = MeasurementDefinitionValidation.Number(node, catalog, "minThickness");
        var maximum = MeasurementDefinitionValidation.Number(node, catalog, "maxThickness");
        if (maximum > 0 && maximum < minimum)
            throw new InvalidOperationException($"Node '{node.Id}' maxThickness must be zero (unlimited) or at least minThickness.");
        var budget = MeasurementDefinitionValidation.Number(node, catalog, "maxSamplesPerBoundary");
        if (budget != Math.Truncate(budget))
            throw new InvalidOperationException($"Node '{node.Id}' maxSamplesPerBoundary must be an integer.");
        foreach (var name in new[]
                 {
                     "maxThicknessVariation", "maxStdThickness", "maxGapBetweenContours", "gapSegmentRatio",
                     "maxAdjacentThicknessJump", "minValidContinuousLength", "innerUncertaintyPx",
                     "outerUncertaintyPx", "calibrationUncertainty"
                 })
        {
            if (MeasurementDefinitionValidation.Number(node, catalog, name) < 0)
                throw new InvalidOperationException($"Node '{node.Id}' {name} must be non-negative.");
        }
        foreach (var name in new[] { "minValidSampleRatio", "maxInvalidSampleRatio", "minContourCoverage" })
        {
            var value = MeasurementDefinitionValidation.Number(node, catalog, name);
            if (value is < 0 or > 1)
                throw new InvalidOperationException($"Node '{node.Id}' {name} must be within 0..1.");
        }
        ValidateChoice(node, "thicknessMethod", "minimumDistance", "radial", "normal", "minimumDistance", "pairedPoint");
        ValidateChoice(node, "outlierFilter", "none", "none", "mad", "huber", "medianWindow");
        ValidateChoice(node, "regionMode", "single", "single", "allInnerPairs");
    }

    private static void ValidateChoice(NodeDefinition node, string name, string fallback, params string[] allowed)
    {
        if (node.Parameters?.ContainsKey(name) != true) return;
        var value = node.GetString(name, fallback).Trim();
        if (!allowed.Contains(value, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Node '{node.Id}' parameter '{name}' must be one of [{string.Join(", ", allowed)}].");
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var legacyMode = SubpixelEdgeCore.ChoiceParameter(node, "measurementMode", "shortest", "shortest", "innernormal");
        string method;
        if (node.Parameters?.ContainsKey("thicknessMethod") == true)
        {
            var requested = node.GetString("thicknessMethod", "minimumDistance");
            var normalized = ContourThicknessMeasurement.NormalizeMethod(requested);
            if (normalized is not ("minimumDistance" or "normal" or "radial" or "pairedPoint"))
                throw new InvalidOperationException("Parameter 'thicknessMethod' must be one of [radial, normal, minimumDistance, pairedPoint].");
            method = normalized;
        }
        else method = legacyMode == "shortest" ? "minimumDistance" : "normal";

        var step = SubpixelEdgeCore.RequireFiniteParameter(node, "sampleStep", 2);
        var budgetValue = SubpixelEdgeCore.RequireFiniteParameter(node, "maxSamplesPerBoundary", 4096);
        var lower = SubpixelEdgeCore.RequireFiniteParameter(node, "minThickness", 0);
        var upper = SubpixelEdgeCore.RequireFiniteParameter(node, "maxThickness", 0);
        if (step is < .1 or > 1_000_000) throw new InvalidOperationException("Thickness sampleStep must be within 0.1..1000000 px.");
        if (budgetValue is < 8 or > 4096 || budgetValue != Math.Truncate(budgetValue))
            throw new InvalidOperationException("Thickness maxSamplesPerBoundary must be an integer within 8..4096.");
        if (lower < 0 || upper < 0 || upper > 0 && upper < lower)
            throw new InvalidOperationException("Thickness limits must satisfy 0 <= minThickness <= maxThickness; maxThickness=0 disables the upper limit.");

        double NonNegative(string name, double fallback)
        {
            var value = SubpixelEdgeCore.RequireFiniteParameter(node, name, fallback);
            if (value < 0) throw new InvalidOperationException($"Thickness {name} must be finite and >= 0.");
            return value;
        }
        double Ratio(string name, double fallback)
        {
            var value = SubpixelEdgeCore.RequireFiniteParameter(node, name, fallback);
            if (value is < 0 or > 1) throw new InvalidOperationException($"Thickness {name} must be within 0..1.");
            return value;
        }
        var maxVariation = NonNegative("maxThicknessVariation", 0);
        var maxStd = NonNegative("maxStdThickness", 0);
        var minValidRatio = Ratio("minValidSampleRatio", 0);
        var maxInvalidRatio = Ratio("maxInvalidSampleRatio", 0);
        var minCoverage = Ratio("minContourCoverage", 0);
        var maxGap = NonNegative("maxGapBetweenContours", 0);
        var gapSegmentRatio = NonNegative("gapSegmentRatio", 0);
        var maxJump = NonNegative("maxAdjacentThicknessJump", 0);
        var minContinuousLength = NonNegative("minValidContinuousLength", 0);
        var outlierFilterRaw = node.GetString("outlierFilter", "none").Trim().ToLowerInvariant();
        var outlierFilter = outlierFilterRaw switch
        {
            "" or "none" => "none",
            "mad" => "mad",
            "huber" => "huber",
            "medianwindow" or "median" => "medianWindow",
            _ => throw new InvalidOperationException("Parameter 'outlierFilter' must be one of [none, mad, huber, medianWindow].")
        };
        var outlierThreshold = NonNegative("outlierThreshold", 3);
        var medianWindowValue = SubpixelEdgeCore.RequireFiniteParameter(node, "medianWindowSize", 5);
        if (medianWindowValue is < 3 or > 101 || medianWindowValue != Math.Truncate(medianWindowValue))
            throw new InvalidOperationException("Thickness medianWindowSize must be an integer within 3..101.");
        var innerUncertaintyPx = NonNegative("innerUncertaintyPx", 0.5);
        var outerUncertaintyPx = NonNegative("outerUncertaintyPx", 0.5);
        var calibrationUncertainty = NonNegative("calibrationUncertainty", 0);
        var regionModeRaw = node.GetString("regionMode", "single").Trim().ToLowerInvariant();
        var regionMode = regionModeRaw switch
        {
            "" or "single" => "single",
            "allinnerpairs" or "all-inner-pairs" => "allInnerPairs",
            _ => throw new InvalidOperationException("Parameter 'regionMode' must be one of [single, allInnerPairs].")
        };
        var maxRegionsValue = SubpixelEdgeCore.RequireFiniteParameter(node, "maxRegions", 16);
        if (maxRegionsValue is < 1 or > 64 || maxRegionsValue != Math.Truncate(maxRegionsValue))
            throw new InvalidOperationException("Thickness maxRegions must be an integer within 1..64.");

        var settings = new Settings
        {
            Method = method,
            LegacyMode = legacyMode,
            Step = step,
            Budget = (int)budgetValue,
            Lower = lower,
            Upper = upper,
            MaxVariation = maxVariation,
            MaxStd = maxStd,
            MinValidRatio = minValidRatio,
            MaxInvalidRatio = maxInvalidRatio,
            MinCoverage = minCoverage,
            MaxGap = maxGap,
            GapSegmentRatio = gapSegmentRatio,
            MaxJump = maxJump,
            MinContinuousLength = minContinuousLength,
            OutlierFilter = outlierFilter,
            OutlierThreshold = outlierThreshold,
            MedianWindow = (int)medianWindowValue,
            InnerUncertaintyPx = innerUncertaintyPx,
            OuterUncertaintyPx = outerUncertaintyPx,
            CalibrationUncertainty = calibrationUncertainty,
            RegionMode = regionMode,
            MaxRegions = (int)maxRegionsValue
        };

        VisionTransform2D? calibration = null;
        var unit = "px";
        var calibrationSource = "pixel-uncalibrated";
        if (context.TryGetValue("calibration", out var calibrationValue))
        {
            calibration = calibrationValue.Require<VisionTransform2D>("calibration");
            ThicknessCalibration.Validate(calibration, "measure.contourThickness.calibration");
            unit = calibration.TargetUnit;
            calibrationSource = $"transform:{calibration.SourceFrame}->{calibration.TargetFrame}";
        }

        var innerContours = context.Require<IReadOnlyList<VisionContour>>("innerContours");
        var outerContours = context.Require<IReadOnlyList<VisionContour>>("outerContours");
        if (innerContours.Count > 2000 || outerContours.Count > 2000)
            throw new InvalidOperationException("Contour index must be 0..1999 and list budget is 2000 contours.");
        var innerIndex = node.GetInt("innerIndex", 0);
        var outerIndex = node.GetInt("outerIndex", 0);
        if (innerIndex is < 0 or > 1999 || outerIndex is < 0 or > 1999)
            throw new InvalidOperationException("Contour index must be 0..1999 and list budget is 2000 contours.");

        var pairs = new List<(int Inner, int Outer)>();
        var regionsTruncated = false;
        if (regionMode == "allInnerPairs")
        {
            var count = innerContours.Count;
            if (count > settings.MaxRegions)
            {
                regionsTruncated = true;
                count = settings.MaxRegions;
            }
            for (var i = 0; i < count; i++)
            {
                var outerForRegion = outerContours.Count == innerContours.Count ? i : outerIndex;
                pairs.Add((i, outerForRegion));
            }
        }
        else pairs.Add((innerIndex, outerIndex));

        var outcomes = new List<RegionOutcome>(pairs.Count);
        foreach (var (innerPairIndex, outerPairIndex) in pairs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prefix = regionMode == "allInnerPairs" ? $"r{innerPairIndex}-" : "";
            outcomes.Add(EvaluatePair(
                innerContours, outerContours, innerPairIndex, outerPairIndex,
                settings, calibration, unit, calibrationSource, prefix, innerPairIndex, cancellationToken));
        }

        if (outcomes.Count == 0)
        {
            var empty = MissingOutcome(0, innerIndex, outerIndex, "missing-or-insufficient-contour",
                false, settings, unit, calibrationSource, new ContourThicknessMeasurement.Result(
                    "missing-or-insufficient-contour", false, [], 0, 0, 0, null), "", cancellationToken);
            outcomes.Add(empty);
        }

        var ordered = outcomes
            .OrderBy(outcome => outcome.GeometryFound ? 0 : 1)
            .ThenBy(outcome => double.IsFinite(outcome.MinThickness) ? outcome.MinThickness : double.PositiveInfinity)
            .ThenBy(outcome => outcome.RegionId)
            .ToList();
        var regionsJson = SerializeRegions(ordered);
        var regionsTruncatedFlag = regionsTruncated;

        if (regionMode == "single")
        {
            var only = outcomes[0];
            var outputs = new Dictionary<string, VisionValue>(only.Outputs, StringComparer.Ordinal);
            var summary = new Dictionary<string, object?>(only.Summary);
            outputs["regionCount"] = VisionValue.Integer(1);
            outputs["regionsTruncated"] = VisionValue.Boolean(false);
            outputs["regionsJson"] = VisionValue.String(regionsJson);
            outputs["regionMode"] = VisionValue.String(regionMode);
            summary["regionCount"] = 1;
            summary["regionsTruncated"] = false;
            summary["regionsJson"] = regionsJson;
            summary["regionMode"] = regionMode;
            cancellationToken.ThrowIfCancellationRequested();
            if (context.TryGetValue("image", out _))
                outputs["image"] = VisionValue.Image(context.RequireImage("image").CloneOwned());
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, only.Overlays));
        }

        var allFound = outcomes.All(outcome => outcome.GeometryFound);
        var allPassed = allFound && outcomes.All(outcome => outcome.QualityPassed);
        var worst = ordered[0];
        var mergedOutputs = new Dictionary<string, VisionValue>(StringComparer.Ordinal);
        var mergedSummary = new Dictionary<string, object?>();
        var mergedOverlays = new List<VisionOverlay>();
        foreach (var outcome in outcomes) mergedOverlays.AddRange(outcome.Overlays);
        if (allFound)
        {
            foreach (var pair in worst.Outputs) mergedOutputs[pair.Key] = pair.Value;
            foreach (var pair in worst.Summary) mergedSummary[pair.Key] = pair.Value;
            var reason = outcomes.Select(outcome => outcome.Reason)
                .FirstOrDefault(value => !string.Equals(value, "ok", StringComparison.Ordinal)) ?? "ok";
            mergedOutputs["found"] = VisionValue.Boolean(true);
            mergedOutputs["measurementValid"] = VisionValue.Boolean(true);
            mergedOutputs["qualityPassed"] = VisionValue.Boolean(allPassed);
            mergedOutputs["withinTolerance"] = VisionValue.Boolean(allPassed);
            mergedOutputs["reason"] = VisionValue.String(reason);
            mergedSummary["found"] = true;
            mergedSummary["measurementValid"] = true;
            mergedSummary["qualityPassed"] = allPassed;
            mergedSummary["withinTolerance"] = allPassed;
            mergedSummary["reason"] = reason;
        }
        else
        {
            var failed = outcomes.First(outcome => !outcome.GeometryFound);
            foreach (var pair in failed.Outputs) mergedOutputs[pair.Key] = pair.Value;
            foreach (var pair in failed.Summary) mergedSummary[pair.Key] = pair.Value;
            mergedOutputs["found"] = VisionValue.Boolean(false);
            mergedOutputs["measurementValid"] = VisionValue.Boolean(false);
            mergedOutputs["qualityPassed"] = VisionValue.Boolean(false);
            mergedOutputs["withinTolerance"] = VisionValue.Boolean(false);
            mergedOutputs["reason"] = VisionValue.String(failed.Reason);
            mergedSummary["found"] = false;
            mergedSummary["measurementValid"] = false;
            mergedSummary["qualityPassed"] = false;
            mergedSummary["withinTolerance"] = false;
            mergedSummary["reason"] = failed.Reason;
        }
        mergedOutputs["regionCount"] = VisionValue.Integer(outcomes.Count);
        mergedOutputs["regionsTruncated"] = VisionValue.Boolean(regionsTruncatedFlag);
        mergedOutputs["regionsJson"] = VisionValue.String(regionsJson);
        mergedOutputs["regionMode"] = VisionValue.String(regionMode);
        mergedOutputs["failedRegionCount"] = VisionValue.Integer(outcomes.Count(outcome => !outcome.GeometryFound));
        mergedOutputs["worstRegionId"] = VisionValue.Integer(worst.RegionId);
        mergedSummary["regionCount"] = outcomes.Count;
        mergedSummary["regionsTruncated"] = regionsTruncatedFlag;
        mergedSummary["regionsJson"] = regionsJson;
        mergedSummary["regionMode"] = regionMode;
        mergedSummary["failedRegionCount"] = outcomes.Count(outcome => !outcome.GeometryFound);
        mergedSummary["worstRegionId"] = worst.RegionId;
        cancellationToken.ThrowIfCancellationRequested();
        if (context.TryGetValue("image", out _))
            mergedOutputs["image"] = VisionValue.Image(context.RequireImage("image").CloneOwned());
        return ValueTask.FromResult(new NodeExecutorResult(mergedOutputs, mergedSummary, mergedOverlays));
    }

    private static string SerializeRegions(IEnumerable<RegionOutcome> outcomes)
        => JsonSerializer.Serialize(outcomes.Select(outcome => new
        {
            regionId = outcome.RegionId,
            innerIndex = outcome.InnerIndex,
            outerIndex = outcome.OuterIndex,
            found = outcome.GeometryFound,
            qualityPassed = outcome.QualityPassed,
            reason = outcome.Reason,
            minThickness = FiniteOrNull(outcome.MinThickness),
            maxThickness = FiniteOrNull(outcome.MaxThickness),
            meanThickness = FiniteOrNull(outcome.MeanThickness),
            stdThickness = FiniteOrNull(outcome.StdThickness),
            medianThickness = FiniteOrNull(outcome.MedianThickness),
            p01Thickness = FiniteOrNull(outcome.P01Thickness),
            p99Thickness = FiniteOrNull(outcome.P99Thickness),
            correspondenceScore = outcome.CorrespondenceScore,
            sampleCount = outcome.SampleCount,
            invalidSamples = outcome.InvalidSamples,
            thicknessMethod = outcome.ThicknessMethod,
            unit = outcome.Unit
        }));

    private static double? FiniteOrNull(double value) => double.IsFinite(value) ? value : null;

    private RegionOutcome EvaluatePair(
        IReadOnlyList<VisionContour> innerContours,
        IReadOnlyList<VisionContour> outerContours,
        int innerIndex,
        int outerIndex,
        Settings settings,
        VisionTransform2D? calibration,
        string unit,
        string calibrationSource,
        string overlayPrefix,
        int regionId,
        CancellationToken cancellationToken)
    {
        var innerContour = SelectContour(innerContours, innerIndex);
        var outerContour = SelectContour(outerContours, outerIndex);
        var inner = innerContour is null ? Array.Empty<VisionPoint2D>() : ToleranceGeometry.Points(innerContour.Points);
        var outer = outerContour is null ? Array.Empty<VisionPoint2D>() : ToleranceGeometry.Points(outerContour.Points);
        ContourThicknessMeasurement.Result result;
        if (innerContour is null || outerContour is null || inner.Length < 3 || outer.Length < 3)
        {
            result = new ContourThicknessMeasurement.Result("missing-or-insufficient-contour", false, [], 0, 0, 0, null,
                InnerContourValid: innerContour?.Closed == true && inner.Length >= 3,
                OuterContourValid: outerContour?.Closed == true && outer.Length >= 3,
                NestedValid: false);
        }
        else if (!innerContour.Closed || !outerContour.Closed)
        {
            result = new ContourThicknessMeasurement.Result("open-contour", false, [], 0, 0, 0, null,
                InnerContourValid: false, OuterContourValid: false, NestedValid: false);
        }
        else
        {
            result = ContourThicknessMeasurement.Measure(inner, outer, new ContourThicknessMeasurement.Options
            {
                Method = settings.Method,
                Step = settings.Step,
                Budget = settings.Budget,
                GapSegmentRatio = settings.GapSegmentRatio,
                AllowInvalidSamples = settings.MaxInvalidRatio > 0,
                InnerClosed = true,
                OuterClosed = true
            }, cancellationToken);
        }

        var pairingFailure = result.Reason is "shortest-pairing-failed" or "normal-pairing-failed"
            or "radial-pairing-failed" or "paired-point-pairing-failed";
        var geometryFound = result.Reason == "ok";
        if (!geometryFound)
        {
            var outcome = MissingOutcome(regionId, innerIndex, outerIndex, result.Reason, pairingFailure,
                settings, unit, calibrationSource, result, overlayPrefix, cancellationToken, inner, outer);
            return outcome;
        }

        return BuildSuccessOutcome(regionId, innerIndex, outerIndex, settings, calibration, unit,
            calibrationSource, result, overlayPrefix, inner, outer, cancellationToken);
    }

    private static VisionContour? SelectContour(IReadOnlyList<VisionContour> contours, int index)
    {
        if (index is < 0 or > 1999 || contours.Count > 2000)
            throw new InvalidOperationException("Contour index must be 0..1999 and list budget is 2000 contours.");
        if (index >= contours.Count) return null;
        var contour = contours[index];
        if (contour?.Points is null) throw new InvalidOperationException("Contour and its points must be non-null.");
        return contour;
    }

    private RegionOutcome MissingOutcome(
        int regionId, int innerIndex, int outerIndex, string reason, bool pairingFailure,
        Settings settings, string unit, string calibrationSource,
        ContourThicknessMeasurement.Result result, string overlayPrefix,
        CancellationToken cancellationToken, VisionPoint2D[]? innerPoints = null, VisionPoint2D[]? outerPoints = null)
    {
        var visibleSamples = pairingFailure ? result.Samples.ToArray() : Array.Empty<ContourThicknessMeasurement.Sample>();
        var invalidIndicesJson = JsonSerializer.Serialize(result.InvalidIndices ?? []);
        var gapJson = SerializeGapIntervals(result.GapIntervals);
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
            invalidSampleRanges = BuildInvalidRanges(visibleSamples.Select(sample => !sample.Valid).ToArray(), visibleSamples)
        });
        var maxUnsampledArc = visibleSamples.Length > 0 ? visibleSamples.Max(sample => sample.Weight) : 0;
        var samplingUncertainty = maxUnsampledArc / 2;
        var samplesJson = SerializeFailureSamples(visibleSamples, settings, unit);
        var diag = CoordinateValidation.Diagnostics(Type,
            ("found", false), ("reason", reason), ("measurementValid", false), ("qualityPassed", false),
            ("contained", result.Contained), ("thicknessMethod", settings.Method), ("unit", unit),
            ("calibrationSource", calibrationSource), ("sampleStep", settings.Step),
            ("maxSamplesPerBoundary", settings.Budget), ("sampleCount", visibleSamples.Length),
            ("requestedSamples", result.RequestedSamples), ("invalidSamples", result.InvalidSamples),
            ("invalidSampleIndices", invalidIndicesJson), ("samplesTruncated", false),
            ("outerContourValid", result.OuterContourValid), ("innerContourValid", result.InnerContourValid),
            ("nestedValid", result.NestedValid), ("intersectionCount", result.IntersectionCount),
            ("correspondenceScore", result.CorrespondenceScore), ("gapDetected", result.GapDetected),
            ("gapSegmentCount", result.GapSegmentCount), ("largestContourGapPx", result.LargestContourGapPx),
            ("maxUnsampledArcPx", maxUnsampledArc), ("samplingUncertaintyPx", samplingUncertainty),
            ("pairingFailureReason", pairingFailure ? reason : null));
        var outputs = new Dictionary<string, VisionValue>(StringComparer.Ordinal)
        {
            ["found"] = VisionValue.Boolean(false),
            ["contained"] = VisionValue.Boolean(result.Contained),
            ["measurementValid"] = VisionValue.Boolean(false),
            ["qualityPassed"] = VisionValue.Boolean(false),
            ["withinTolerance"] = VisionValue.Boolean(false),
            ["reason"] = VisionValue.String(reason),
            ["thicknessMethod"] = VisionValue.String(settings.Method),
            ["unit"] = VisionValue.String(unit),
            ["pairingFailureReason"] = VisionValue.String(pairingFailure ? reason : ""),
            ["sampleCount"] = VisionValue.Integer(visibleSamples.Length),
            ["requestedSamples"] = VisionValue.Integer(result.RequestedSamples),
            ["invalidSamples"] = VisionValue.Integer(result.InvalidSamples),
            ["invalidSampleIndicesJson"] = VisionValue.String(invalidIndicesJson),
            ["invalidIntervalsJson"] = VisionValue.String(invalidIntervalsJson),
            ["samplesTruncated"] = VisionValue.Boolean(false),
            ["coverageComplete"] = VisionValue.Boolean(false),
            ["samplingPlanComplete"] = VisionValue.Boolean(false),
            ["extremaGuaranteed"] = VisionValue.Boolean(false),
            ["minimumExact"] = VisionValue.Boolean(false),
            ["maximumExact"] = VisionValue.Boolean(false),
            ["extremaBasis"] = VisionValue.String(""),
            ["maxUnsampledArcPx"] = VisionValue.Double(maxUnsampledArc),
            ["samplingUncertaintyPx"] = VisionValue.Double(samplingUncertainty),
            ["thinSampleCount"] = VisionValue.Integer(0),
            ["outOfToleranceSampleCount"] = VisionValue.Integer(0),
            ["upperFailureCount"] = VisionValue.Integer(0),
            ["samplesJson"] = VisionValue.String(samplesJson),
            ["outerContourValid"] = VisionValue.Boolean(result.OuterContourValid),
            ["innerContourValid"] = VisionValue.Boolean(result.InnerContourValid),
            ["nestedValid"] = VisionValue.Boolean(result.NestedValid),
            ["intersectionCount"] = VisionValue.Integer(result.IntersectionCount),
            ["correspondenceScore"] = VisionValue.Double(result.CorrespondenceScore),
            ["gapDetected"] = VisionValue.Boolean(result.GapDetected),
            ["gapSegmentCount"] = VisionValue.Integer(result.GapSegmentCount),
            ["gapIntervalsJson"] = VisionValue.String(gapJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var overlays = new List<VisionOverlay>();
        if (innerPoints is { Length: >= 2 })
            overlays.Add(new(overlayPrefix + "thickness-inner", VisionOverlayType.Contour, Stroke: "#597ef7",
                Points: innerPoints.Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray()));
        if (outerPoints is { Length: >= 2 })
            overlays.Add(new(overlayPrefix + "thickness-outer", VisionOverlayType.Contour, Stroke: "#13c2c2",
                Points: outerPoints.Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray()));
        AddGapOverlays(overlays, overlayPrefix, result, innerPoints ?? [], outerPoints ?? []);
        var summary = new Dictionary<string, object?>
        {
            ["found"] = false,
            ["reason"] = reason,
            ["measurementValid"] = false,
            ["qualityPassed"] = false,
            ["withinTolerance"] = false,
            ["contained"] = result.Contained,
            ["pairingFailureReason"] = pairingFailure ? reason : null,
            ["measurementMode"] = settings.LegacyMode,
            ["thicknessMethod"] = settings.Method,
            ["sampleCount"] = visibleSamples.Length,
            ["requestedSamples"] = result.RequestedSamples,
            ["invalidSamples"] = result.InvalidSamples,
            ["invalidSampleIndicesJson"] = invalidIndicesJson,
            ["samplesTruncated"] = false,
            ["sampleStep"] = settings.Step,
            ["maxSamplesPerBoundary"] = settings.Budget,
            ["coverageComplete"] = false,
            ["samplingPlanComplete"] = false,
            ["extremaGuaranteed"] = false,
            ["minimumExact"] = false,
            ["maximumExact"] = false,
            ["extremaBasis"] = "",
            ["maxUnsampledArcPx"] = maxUnsampledArc,
            ["samplingUncertaintyPx"] = samplingUncertainty,
            ["lowerThicknessLimit"] = settings.Lower,
            ["upperThicknessLimit"] = settings.Upper,
            ["unit"] = unit,
            ["algorithmBackend"] = "jlvision",
            ["outerContourValid"] = result.OuterContourValid,
            ["innerContourValid"] = result.InnerContourValid,
            ["nestedValid"] = result.NestedValid,
            ["intersectionCount"] = result.IntersectionCount,
            ["correspondenceScore"] = result.CorrespondenceScore,
            ["gapDetected"] = result.GapDetected,
            ["gapSegmentCount"] = result.GapSegmentCount,
            ["calibrationSource"] = calibrationSource,
            ["diagnostics"] = diag
        };
        return new RegionOutcome
        {
            RegionId = regionId,
            InnerIndex = innerIndex,
            OuterIndex = outerIndex,
            GeometryFound = false,
            QualityPassed = false,
            Reason = reason,
            ThicknessMethod = settings.Method,
            Unit = unit,
            Contained = result.Contained,
            CorrespondenceScore = result.CorrespondenceScore,
            SampleCount = visibleSamples.Length,
            InvalidSamples = result.InvalidSamples,
            Outputs = outputs,
            Summary = summary,
            Overlays = overlays
        };
    }
}
