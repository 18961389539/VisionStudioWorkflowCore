using System.Text.Json;
using VisionStudio.Engine.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ContourThicknessNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.contourThickness";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        var minimum = MeasurementDefinitionValidation.Number(node, catalog, "minThickness");
        var maximum = MeasurementDefinitionValidation.Number(node, catalog, "maxThickness");
        if (maximum > 0 && maximum < minimum)
            throw new InvalidOperationException($"Node '{node.Id}' maxThickness must be zero (unlimited) or at least minThickness.");
        var budget = MeasurementDefinitionValidation.Number(node, catalog, "maxSamplesPerBoundary");
        if (budget != Math.Truncate(budget))
            throw new InvalidOperationException($"Node '{node.Id}' maxSamplesPerBoundary must be an integer.");
    }


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var mode = SubpixelEdgeCore.ChoiceParameter(node, "measurementMode", "shortest", "shortest", "innernormal");
        var step = SubpixelEdgeCore.RequireFiniteParameter(node, "sampleStep", 2);
        var budgetValue = SubpixelEdgeCore.RequireFiniteParameter(node, "maxSamplesPerBoundary", 4096);
        var lower = SubpixelEdgeCore.RequireFiniteParameter(node, "minThickness", 0);
        var upper = SubpixelEdgeCore.RequireFiniteParameter(node, "maxThickness", 0);
        if (step is < .1 or > 1_000_000) throw new InvalidOperationException("Thickness sampleStep must be within 0.1..1000000 px.");
        if (budgetValue is < 8 or > 4096 || budgetValue != Math.Truncate(budgetValue))
            throw new InvalidOperationException("Thickness maxSamplesPerBoundary must be an integer within 8..4096.");
        if (lower < 0 || upper < 0 || upper > 0 && upper < lower)
            throw new InvalidOperationException("Thickness limits must satisfy 0 <= minThickness <= maxThickness; maxThickness=0 disables the upper limit.");
        var innerContour = Select("innerContours", "innerIndex");
        var outerContour = Select("outerContours", "outerIndex");
        var inner = innerContour is null ? [] : ToleranceGeometry.Points(innerContour.Points);
        var outer = outerContour is null ? [] : ToleranceGeometry.Points(outerContour.Points);
        var result = inner.Length < 3 || outer.Length < 3
            ? new ContourThicknessMeasurement.Result("missing-or-insufficient-contour", false, [], 0, 0, 0, null)
            : innerContour!.Closed && outerContour!.Closed
                ? ContourThicknessMeasurement.Measure(inner, outer, mode, step, (int)budgetValue, cancellationToken)
                : new ContourThicknessMeasurement.Result("open-contour", false, [], 0, 0, 0, null);
        var found = result.Reason == "ok";
        var pairingFailure = result.Reason is "shortest-pairing-failed" or "normal-pairing-failed";
        // 配对失败仍保留已成功的有界部分样本：失败原因需要可复核，而不是只剩一个计数。
        var visibleSamples = found || pairingFailure
            ? result.Samples.Take(256).ToArray()
            : Array.Empty<ContourThicknessMeasurement.Sample>();
        var samplesTruncated = (found || pairingFailure) && result.Samples.Count > visibleSamples.Length;
        var invalidIndicesJson = JsonSerializer.Serialize(result.InvalidIndices ?? []);
        var samplingPlanComplete = found;
        // 最小厚度来自 DistanceCcMinPoints 的全局精确解；最大厚度只来自离散采样，不能宣称极值已保证。
        var minimumExact = found;
        var maximumExact = false;
        var extremaGuaranteed = false;
        var extremaBasis = "minimum=exact-global-distance; maximum=discrete-samples-only";
        var maxUnsampledArc = visibleSamples.Length > 0 ? visibleSamples.Max(sample => sample.Weight) : 0;
        var samplingUncertainty = maxUnsampledArc / 2;
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(found), ["contained"] = VisionValue.Boolean(result.Contained),
            ["measurementValid"] = VisionValue.Boolean(found), ["reason"] = VisionValue.String(result.Reason),
            ["pairingFailureReason"] = VisionValue.String(pairingFailure ? result.Reason : ""),
            ["sampleCount"] = VisionValue.Integer(visibleSamples.Length),
            ["requestedSamples"] = VisionValue.Integer(result.RequestedSamples),
            ["invalidSamples"] = VisionValue.Integer(result.InvalidSamples),
            ["invalidSampleIndicesJson"] = VisionValue.String(invalidIndicesJson),
            ["samplesTruncated"] = VisionValue.Boolean(samplesTruncated),
            ["withinTolerance"] = VisionValue.Boolean(false),
            ["coverageComplete"] = VisionValue.Boolean(samplingPlanComplete),
            ["samplingPlanComplete"] = VisionValue.Boolean(samplingPlanComplete),
            ["extremaGuaranteed"] = VisionValue.Boolean(extremaGuaranteed),
            ["minimumExact"] = VisionValue.Boolean(minimumExact),
            ["maximumExact"] = VisionValue.Boolean(maximumExact),
            ["extremaBasis"] = VisionValue.String(extremaBasis),
            ["maxUnsampledArcPx"] = VisionValue.Double(maxUnsampledArc),
            ["samplingUncertaintyPx"] = VisionValue.Double(samplingUncertainty),
            ["thinSampleCount"] = VisionValue.Integer(0),
            ["outOfToleranceSampleCount"] = VisionValue.Integer(0),
            ["upperFailureCount"] = VisionValue.Integer(0),
            ["samplesJson"] = VisionValue.String(JsonSerializer.Serialize(visibleSamples.Select(sample => new
            {
                sample.Boundary, sample.Index, sample.ArcLength, sample.Weight, sample.Inner, sample.Outer, sample.Thickness,
                WithinTolerance = sample.Thickness >= lower && (upper == 0 || sample.Thickness <= upper)
            })))
        };
        var summary = new Dictionary<string, object?>
        {
            ["found"] = found, ["reason"] = result.Reason, ["measurementValid"] = found, ["contained"] = result.Contained,
            ["pairingFailureReason"] = pairingFailure ? result.Reason : null,
            ["measurementMode"] = mode, ["sampleCount"] = visibleSamples.Length,
            ["requestedSamples"] = result.RequestedSamples, ["invalidSamples"] = result.InvalidSamples,
            ["invalidSampleIndicesJson"] = invalidIndicesJson, ["samplesTruncated"] = samplesTruncated,
            ["sampleStep"] = step, ["maxSamplesPerBoundary"] = budgetValue,
            ["coverageComplete"] = samplingPlanComplete, ["samplingPlanComplete"] = samplingPlanComplete,
            ["extremaGuaranteed"] = extremaGuaranteed, ["minimumExact"] = minimumExact,
            ["maximumExact"] = maximumExact, ["extremaBasis"] = extremaBasis,
            ["maxUnsampledArcPx"] = maxUnsampledArc,
            ["samplingUncertaintyPx"] = samplingUncertainty,
            ["lowerThicknessLimit"] = lower, ["upperThicknessLimit"] = upper,
            ["unit"] = "px", ["algorithmBackend"] = "jlvision"
        };
        var overlays = new List<VisionOverlay>();
        AddBoundary(inner, "thickness-inner", "#597ef7", innerContour?.Closed == true);
        AddBoundary(outer, "thickness-outer", "#13c2c2", outerContour?.Closed == true);
        if (found)
        {
            var totalWeight = result.Samples.Sum(sample => sample.Weight);
            var mean = result.Samples.Sum(sample => sample.Thickness * sample.Weight) / totalWeight;
            var deviation = Math.Sqrt(result.Samples.Sum(sample => sample.Weight * Math.Pow(sample.Thickness - mean, 2)) / totalWeight);
            var maximum = result.Samples.Max(sample => sample.Thickness);
            var thin = result.Samples.Count(sample => sample.Thickness < lower);
            var outside = result.Samples.Count(sample => sample.Thickness < lower || upper > 0 && sample.Thickness > upper);
            var upperFailures = result.Samples.Count(sample => upper > 0 && sample.Thickness > upper);
            var pass = found && result.Minimum >= lower && (upper == 0 || maximum <= upper);
            var minimumLine = result.MinimumLine!.Value;
            outputs["minThickness"] = VisionValue.Double(result.Minimum);
            outputs["maxThickness"] = VisionValue.Double(maximum);
            outputs["meanThickness"] = VisionValue.Double(mean);
            outputs["stdDev"] = VisionValue.Double(deviation);
            outputs["variation"] = VisionValue.Double(maximum - result.Minimum);
            outputs["withinTolerance"] = VisionValue.Boolean(pass);
            outputs["thinSampleCount"] = VisionValue.Integer(thin);
            outputs["outOfToleranceSampleCount"] = VisionValue.Integer(outside);
            outputs["upperFailureCount"] = VisionValue.Integer(upperFailures);
            outputs["minInnerPoint"] = VisionValue.Point(minimumLine.Start);
            outputs["minOuterPoint"] = VisionValue.Point(minimumLine.End);
            outputs["minLine"] = VisionValue.Line(minimumLine);
            summary["minThickness"] = result.Minimum; summary["maxThickness"] = maximum;
            summary["meanThickness"] = mean; summary["stdDev"] = deviation;
            summary["withinTolerance"] = pass; summary["thinSampleCount"] = thin;
            summary["outOfToleranceSampleCount"] = outside;
            summary["upperFailureCount"] = upperFailures;
            summary["outOfToleranceCount"] = outside;
            // Spread the preview across the perimeter; always include the minimum line.
            var stride = Math.Max(1, (int)Math.Ceiling(result.Samples.Count / 160d));
            var selected = result.Samples.Where((_, index) => index % stride == 0).ToList();
            selected.AddRange(result.Samples.Where(sample => sample.Thickness < lower).OrderBy(sample => sample.Thickness).Take(40));
            foreach (var sample in selected.Distinct())
            {
                var failed = sample.Thickness < lower || upper > 0 && sample.Thickness > upper;
                overlays.Add(new($"thickness-{sample.Boundary}-{sample.Index}", VisionOverlayType.Line,
                    X: sample.Inner.X, Y: sample.Inner.Y, X2: sample.Outer.X, Y2: sample.Outer.Y,
                    Stroke: failed ? "#f5222d" : "#52c41a", StrokeWidth: failed ? 2.5 : 1));
            }
            overlays.Add(new("thickness-minimum", VisionOverlayType.Line,
                X: minimumLine.Start.X, Y: minimumLine.Start.Y, X2: minimumLine.End.X, Y2: minimumLine.End.Y,
                Stroke: pass ? "#faad14" : "#f5222d", StrokeWidth: 4, Label: $"min={result.Minimum:0.###} px"));
            summary["overlaySamples"] = selected.Distinct().Count();
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (context.TryGetValue("image", out _)) outputs["image"] = VisionValue.Image(context.RequireImage("image").CloneOwned());
        var diag = CoordinateValidation.Diagnostics(Type,
            ("found", found), ("reason", result.Reason), ("measurementValid", found), ("contained", result.Contained),
            ("measurementMode", mode), ("sampleCount", visibleSamples.Length),
            ("requestedSamples", result.RequestedSamples), ("invalidSamples", result.InvalidSamples),
            ("sampleStep", step), ("maxSamplesPerBoundary", budgetValue),
            ("coverageComplete", samplingPlanComplete), ("samplingPlanComplete", samplingPlanComplete),
            ("extremaGuaranteed", extremaGuaranteed), ("minimumExact", minimumExact), ("maximumExact", maximumExact),
            ("maxUnsampledArcPx", maxUnsampledArc), ("invalidSampleIndices", invalidIndicesJson),
            ("samplesTruncated", samplesTruncated), ("pairingFailureReason", pairingFailure ? result.Reason : null),
            ("samplingUncertaintyPx", samplingUncertainty), ("adaptiveSubdivision", mode == "innernormal"),
            ("minThickness", lower), ("maxThickness", upper));
        outputs["diagnostics"] = VisionValue.String(diag);
        summary["diagnostics"] = diag;
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));

        VisionContour? Select(string port, string parameter)
        {
            var contours = context.Require<IReadOnlyList<VisionContour>>(port);
            var index = node.GetInt(parameter, 0);
            if (index is < 0 or > 1999 || contours.Count > 2000) throw new InvalidOperationException("Contour index must be 0..1999 and list budget is 2000 contours.");
            if (index >= contours.Count) return null;
            var contour = contours[index];
            if (contour?.Points is null) throw new InvalidOperationException("Contour and its points must be non-null.");
            return contour;
        }
        void AddBoundary(VisionPoint2D[] points, string id, string color, bool closed)
        {
            if (points.Length >= 2) overlays.Add(new(id, VisionOverlayType.Contour, Stroke: color,
                Points: (closed ? points.Append(points[0]) : points).Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray()));
        }
    }
}
