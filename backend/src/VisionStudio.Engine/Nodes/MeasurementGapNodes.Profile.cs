using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Engine.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ContourToPointsNode : IVisionNodeExecutor
{
    public string Type => "contour.toPoints";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var closed = node.GetBool("closed", true);
        var budget = node.GetInt("maxPoints", 5000);
        if (budget is < 2 or > ToleranceGeometry.MaxPoints) throw new InvalidOperationException("contour.toPoints maxPoints must be 2..20000.");
        var mode = node.GetString("resample", "arcLength");
        var step = node.GetDouble("sampleStep", 2);
        var points = ProfileMath.SelectContour(context, node, closed);
        var sourceContours=context.Require<IReadOnlyList<VisionContour>>("contours");
        var sourceIndex=node.GetInt("index",0);
        var sourceClosed = sourceIndex >= 0 && sourceIndex < sourceContours.Count && sourceContours[sourceIndex].Closed;
        if (points.Length < 2)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));
        var length = Perimeter(points, closed);
        var estimatedCount = mode.ToLowerInvariant() switch
        {
            "everypoint" => points.Length + (closed ? 1 : 0),
            "uniform" => (int)Math.Ceiling(points.Length / (double)Math.Max(1,(int)Math.Ceiling(points.Length / (double)budget))),
            "arclength" => (int)Math.Max(2,Math.Ceiling(length / step) + (closed ? 0 : 1)),
            _ => throw new InvalidOperationException($"contour.toPoints resample mode '{mode}' is not supported (arcLength | uniform | everyPoint).")
        };
        if (!double.IsFinite(estimatedCount) || estimatedCount < 2 || estimatedCount > budget)
        {
            var suggestedStep = mode.Equals("arcLength",StringComparison.OrdinalIgnoreCase) ? length / Math.Max(1,budget-(closed?0:1)) : 0;
            throw new InvalidOperationException($"contour.toPoints stage=pre-sample-budget: estimatedCount={estimatedCount}, maxPoints={budget}, length={length:0.###}, sampleStep={step}, suggestedStep={suggestedStep:0.###}. No points were emitted.");
        }

        double stepUsed;
        var stepRule = "requested";
        var indexStride = 0;
        int[]? sourceIndices = null;
        VisionPoint2D[] samples;
        switch (mode.ToLowerInvariant())
        {
            case "everypoint":
                if (points.Length > budget) throw new InvalidOperationException($"Contour has {points.Length} points; raise maxPoints or use arcLength resampling.");
                samples = closed ? points.Append(points[0]).ToArray() : points;
                length = Perimeter(points, closed);
                stepUsed = 0;
                stepRule = "input-point-spacing";
                sourceIndices = Enumerable.Range(0, points.Length).Concat(closed ? [0] : []).ToArray();
                break;
            case "uniform":
                var stride = Math.Max(1, (int)Math.Ceiling(points.Length / (double)budget));
                var thinned = new List<VisionPoint2D>();
                var thinnedIndices = new List<int>();
                for (var i = 0; i < points.Length; i += stride) { thinned.Add(points[i]); thinnedIndices.Add(i); }
                samples = thinned.Count >= 2 ? thinned.ToArray() : [points[0], points[^1]];
                if (thinned.Count < 2) thinnedIndices = [0, points.Length - 1];
                sourceIndices = thinnedIndices.ToArray();
                indexStride = stride;
                length = Perimeter(points, closed);
                stepUsed = 0;
                stepRule = "index-stride";
                break;
            case "arclength":
                samples = ProfileMath.Resample(points, closed, step, budget);
                length = Perimeter(points, closed);
                // 长度不能整除请求步长时，实际间距由样本数反算：closed=length/L，open=length/(L-1)。
                stepUsed = length / Math.Max(1, closed ? samples.Length : samples.Length - 1);
                stepRule = "actual-uniform-spacing";
                break;
            default:
                throw new InvalidOperationException($"contour.toPoints resample mode '{mode}' is not supported (arcLength | uniform | everyPoint).");
        }

        var sourceIndicesJson = sourceIndices is null ? null : System.Text.Json.JsonSerializer.Serialize(sourceIndices);
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("pointCount", samples.Length),
            ("length", length), ("stepUsed", stepUsed), ("stepRule", stepRule), ("requestedStep", step), ("indexStride", indexStride),
            ("sourceIndexMapped", sourceIndices is not null), ("resample", mode), ("closed", closed),("sourceClosed",sourceClosed),
            ("closurePolicy","closed appends first point only for everyPoint; arcLength excludes duplicate endpoint"),
            ("includesClosingEndpoint",closed && mode.Equals("everyPoint",StringComparison.OrdinalIgnoreCase)),("estimatedCount",estimatedCount),("maxPoints",budget));
        var outputsByMode = new Dictionary<string, VisionValue>
        {
            ["pointList"] = VisionValue.PointList(samples), ["found"] = VisionValue.Boolean(true),
            ["pointCount"] = VisionValue.Integer(samples.Length), ["length"] = VisionValue.Double(length),
            ["sourceClosed"] = VisionValue.Boolean(sourceClosed), ["closurePolicy"] = VisionValue.String("explicit closed parameter overrides source; everyPoint repeats first point, arcLength does not"),
            ["stepUsed"] = VisionValue.Double(stepUsed), ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (sourceIndicesJson is not null) outputsByMode["sourceIndicesJson"] = VisionValue.String(sourceIndicesJson);
        return ValueTask.FromResult(new NodeExecutorResult(
            outputsByMode,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["pointCount"] = samples.Length, ["length"] = length, ["stepUsed"] = stepUsed,
                ["stepRule"] = stepRule, ["indexStride"] = indexStride, ["sourceIndicesJson"] = sourceIndicesJson,
                ["resample"] = mode, ["closed"] = closed, ["unit"] = "px", ["algorithmBackend"] = "managed",
                ["diagnostics"] = diagnostics
            },
            samples.Take(400).Select((p, i) => new VisionOverlay($"profile-{i}", VisionOverlayType.Point, X: p.X, Y: p.Y)).ToArray()));
    }

    private static double Perimeter(VisionPoint2D[] points, bool closed)
    {
        var total = 0.0;
        for (var i = 1; i < points.Length; i++) total += MeasurementMath.Hypot(points[i].X - points[i - 1].X, points[i].Y - points[i - 1].Y);
        if (closed && points.Length > 1) total += MeasurementMath.Hypot(points[0].X - points[^1].X, points[0].Y - points[^1].Y);
        return total;
    }
}

public sealed class ArcFitNode : IVisionNodeExecutor
{
    public string Type => "measure.arcFit";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var coverageLimit = node.GetDouble("minCoverageDeg", 20);
        if (!double.IsFinite(coverageLimit) || coverageLimit is < 0 or > 359) throw new InvalidOperationException("measure.arcFit minCoverageDeg must be 0..359.");
        var maxDeviation = node.GetDouble("maxDeviation", 0);
        if (!double.IsFinite(maxDeviation) || maxDeviation < 0) throw new InvalidOperationException("measure.arcFit maxDeviation must be finite and >= 0 (0 disables the gate).");
        var fitModel = (node.GetString("fitModel", "arcGap") ?? "arcGap").Trim().ToLowerInvariant();
        if (fitModel is not ("arcgap" or "fullcircle"))
            throw new InvalidOperationException("measure.arcFit fitModel must be arcGap or fullCircle.");
        var fullCircle = fitModel == "fullcircle";
        var robustFit = node.GetBool("robustFit", false);
        var minInlierRatio = node.GetDouble("minInlierRatio", 0.6);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is <= 0 or > 1)
            throw new InvalidOperationException("measure.arcFit minInlierRatio must be within (0,1].");

        var points = ProfileMath.SelectContour(context, node, false);
        if (points.Distinct().Count() < 4)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));
        var sourcePointCount = points.Length;
        var rejectedPointIndices = new List<int>();
        if (robustFit)
        {
            // 径向 MAD 迭代剔除：噪声弧/短弧里单个毛刺会把代数圆拉偏，先稳健化再拟合。
            var working = points.Select((point, index) => (Point: point, Index: index)).ToList();
            for (var iteration = 0; iteration < 3 && working.Count >= 4; iteration++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fit = JLVisionPointFitting.Circle(working.Select(item => item.Point).ToArray());
                var fitRadii = working.Select(item => MeasurementMath.Hypot(item.Point.X - fit.X, item.Point.Y - fit.Y)).ToArray();
                var median = Median(fitRadii);
                var mad = Median(fitRadii.Select(radius => Math.Abs(radius - median)).ToArray());
                var limit = Math.Max(1e-6, 3 * 1.4826 * mad);
                var inliers = working.Where((item, index) => Math.Abs(fitRadii[index] - median) <= limit).ToList();
                if (inliers.Count == working.Count) break;
                foreach (var removed in working.Where(item => !inliers.Contains(item))) rejectedPointIndices.Add(removed.Index);
                working = inliers;
            }
            if (working.Count < 4)
                return ValueTask.FromResult(ToleranceGeometry.Missing(working.Count, "robust-fit-insufficient-inliers", nodeType: Type));
            var inlierRatio = working.Count / (double)sourcePointCount;
            if (inlierRatio + 1e-9 < minInlierRatio)
                return ValueTask.FromResult(ToleranceGeometry.Missing(working.Count, "robust-fit-inlier-ratio-below-limit", new()
                {
                    ["inlierCount"] = VisionValue.Integer(working.Count), ["sourcePointCount"] = VisionValue.Integer(sourcePointCount),
                    ["inlierRatio"] = VisionValue.Double(inlierRatio), ["minInlierRatio"] = VisionValue.Double(minInlierRatio)
                }, nodeType: Type));
            points = working.Select(item => item.Point).ToArray();
        }

        var circle = JLVisionPointFitting.Circle(points);
        ToleranceGeometry.Finite(circle.X, circle.Y, circle.Radius);
        // Canonical angular ordering makes fitting and endpoints independent of input order.
        var ordered = points.Select((Point, Index) => new
            {
                Point, Index,
                Angle = Math.Atan2(Point.Y - circle.Y, Point.X - circle.X) * 180 / Math.PI
            })
            .OrderBy(item => item.Angle).ToArray();
        var angles = ordered.Select(item => item.Angle).ToArray();
        var internalGaps = angles.Skip(1).Select((angle, i) => angle - angles[i]).OrderBy(value => value).ToArray();
        var typicalGap = internalGaps.Length == 0 ? 0 : internalGaps[internalGaps.Length / 2];
        var discontinuityLimit = Math.Max(2, typicalGap * 6);
        // 分段诊断：把角度排序后的连续簇列出来；多段输入在 arcGap 模式下明确失败。
        var segmentInfos = new List<object>();
        var segmentStart = 0;
        for (var i = 1; i <= angles.Length; i++)
        {
            if (i < angles.Length && angles[i] - angles[i - 1] <= discontinuityLimit) continue;
            segmentInfos.Add(new
            {
                index = segmentInfos.Count,
                startAngleDeg = Math.Round(((angles[segmentStart] % 360) + 360) % 360, 4),
                endAngleDeg = Math.Round(((angles[i - 1] % 360) + 360) % 360, 4),
                pointCount = i - segmentStart,
                sweepDeg = Math.Round(angles[i - 1] - angles[segmentStart], 4)
            });
            segmentStart = i;
        }
        var wrapGap = angles[0] + 360 - angles[^1];
        var segmentsJson = JsonSerializer.Serialize(segmentInfos);
        if (!fullCircle && segmentInfos.Count > 1)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "multiple-arcs-or-discontinuous-input", new()
            {
                ["segmentCount"] = VisionValue.Integer(segmentInfos.Count),
                ["segmentsJson"] = VisionValue.String(segmentsJson),
                ["discontinuityLimitDeg"] = VisionValue.Double(discontinuityLimit)
            }, nodeType: Type));
        double sweep; double gap = 0; double gapStart = 0; double gapEnd = 0;
        if (fullCircle)
        {
            sweep = 360;
        }
        else
        {
            gap = wrapGap; gapEnd = angles[0]; gapStart = angles[^1];
            for (var i = 1; i < angles.Length; i++)
            {
                var candidate = angles[i] - angles[i - 1];
                if (candidate > gap) { gap = candidate; gapStart = angles[i - 1]; gapEnd = angles[i]; }
            }
            sweep = 360 - gap;
            if (sweep + 1e-9 < coverageLimit)
                return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-arc-coverage",
                    new() { ["coverageDeg"] = VisionValue.Double(sweep), ["segmentsJson"] = VisionValue.String(segmentsJson) }, nodeType: Type));
        }

        // 弧段端点是"缺口两侧"的角度，正好是采样点的首/末角；整圆模型不使用缺口推断。
        var startItem = fullCircle ? ordered[0] : ordered.First(item => item.Angle == gapEnd);
        var endItem = fullCircle ? ordered[^1] : ordered.First(item => item.Angle == gapStart);
        var startAngle = ((startItem.Angle % 360) + 360) % 360;
        var endAngle = ((endItem.Angle % 360) + 360) % 360;
        var radii = points.Select(p => MeasurementMath.Hypot(p.X - circle.X, p.Y - circle.Y)).ToArray();
        var minimum = radii.Min(); var maximum = radii.Max();
        var rms = Math.Sqrt(radii.Average(r => (r - circle.Radius) * (r - circle.Radius)));
        // 短弧的可观测性：弧越短，矢高越小，同样的残差会被放大成越大的半径不确定度。
        // conditionNumber = 1/(1-cos(sweep/2))，radiusUncertainty 用 rms 乘同一放大倍率。
        var halfSweepRad = Math.Max(1e-9, sweep / 2 * Math.PI / 180);
        var leverAmplification = Math.Max(1e-9, 1 - Math.Cos(halfSweepRad));
        var conditionNumber = 1 / leverAmplification;
        var radiusUncertainty = rms / leverAmplification;
        var maxConditionNumber = node.GetDouble("maxConditionNumber", 0);
        var maxRadiusUncertainty = node.GetDouble("maxRadiusUncertainty", 0);
        if (!double.IsFinite(maxConditionNumber) || maxConditionNumber < 0 ||
            !double.IsFinite(maxRadiusUncertainty) || maxRadiusUncertainty < 0)
            throw new InvalidOperationException(
                "measure.arcFit maxConditionNumber and maxRadiusUncertainty must be finite and >= 0 (0 disables).");
        var observabilityOk =
            (maxConditionNumber <= 0 || conditionNumber <= maxConditionNumber) &&
            (maxRadiusUncertainty <= 0 || radiusUncertainty <= maxRadiusUncertainty);
        if (!observabilityOk)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "arc-observability-weak", new()
            {
                ["coverageDeg"] = VisionValue.Double(sweep),
                ["conditionNumber"] = VisionValue.Double(conditionNumber),
                ["radiusUncertainty"] = VisionValue.Double(radiusUncertainty),
                ["rms"] = VisionValue.Double(rms)
            }, nodeType: Type));
        var deviation = maximum - minimum;
        var within = maxDeviation <= 0 || deviation <= maxDeviation;
        var chord = MeasurementMath.Hypot(
            startItem.Point.X - endItem.Point.X,
            startItem.Point.Y - endItem.Point.Y);
        var arcLength = sweep * Math.PI / 180 * circle.Radius;
        var rejectedPointIndicesJson = JsonSerializer.Serialize(rejectedPointIndices);
        // 拟合点集有界输出，便于现场核对哪些点参与了拟合。
        var fitPointsTruncated = ordered.Length > 2000;
        var fitPointsJson = JsonSerializer.Serialize(ordered.Take(2000).Select(item => new { x = item.Point.X, y = item.Point.Y }));
        const string radiusUncertaintyKind = "geometric-sensitivity";

        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", points.Length),
            ("sourcePointCount", sourcePointCount), ("fitModel", fitModel), ("radius", circle.Radius),
            ("sweepDeg", sweep), ("coverageDeg", sweep), ("arcLength", arcLength),
            ("chordLength", chord), ("deviation", deviation), ("rms", rms), ("conditionNumber", conditionNumber),
            ("radiusUncertainty", radiusUncertainty), ("radiusUncertaintyKind", radiusUncertaintyKind),
            ("observabilityOk", observabilityOk), ("withinTolerance", within),
            ("angleRange", "[0,360)"), ("sweepDirection", "increasing-angle-from-start-to-end"),
            ("startPointIndex", startItem.Index), ("endPointIndex", endItem.Index),
            ("segmentCount", segmentInfos.Count), ("segmentsJson", segmentsJson),
            ("discontinuityLimitDeg", discontinuityLimit), ("gapDeg", gap),
            ("robustFit", robustFit), ("rejectedPointCount", rejectedPointIndices.Count),
            ("rejectedPointIndicesJson", rejectedPointIndicesJson), ("fitPointsTruncated", fitPointsTruncated));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(points.Length),
                ["coverageDeg"] = VisionValue.Double(sweep), ["circle"] = VisionValue.Circle(circle),
                ["center"] = VisionValue.Point(new VisionPoint2D(circle.X, circle.Y)), ["radius"] = VisionValue.Double(circle.Radius),
                ["startAngleDeg"] = VisionValue.Double(startAngle), ["endAngleDeg"] = VisionValue.Double(endAngle),
                ["angleRange"] = VisionValue.String("[0,360)"),
                ["sweepDirection"] = VisionValue.String("increasing-angle-from-start-to-end"),
                ["startPointIndex"] = VisionValue.Integer(startItem.Index), ["endPointIndex"] = VisionValue.Integer(endItem.Index),
                ["startPoint"] = VisionValue.Point(startItem.Point), ["endPoint"] = VisionValue.Point(endItem.Point),
                ["sweepDeg"] = VisionValue.Double(sweep), ["arcLength"] = VisionValue.Double(arcLength),
                ["chordLength"] = VisionValue.Double(chord), ["minRadius"] = VisionValue.Double(minimum),
                ["maxRadius"] = VisionValue.Double(maximum), ["deviation"] = VisionValue.Double(deviation),
                ["rms"] = VisionValue.Double(rms), ["conditionNumber"] = VisionValue.Double(conditionNumber),
                ["radiusUncertainty"] = VisionValue.Double(radiusUncertainty),
                ["radiusUncertaintyKind"] = VisionValue.String(radiusUncertaintyKind),
                ["fitModel"] = VisionValue.String(fitModel),
                ["segmentCount"] = VisionValue.Integer(segmentInfos.Count),
                ["segmentsJson"] = VisionValue.String(segmentsJson),
                ["rejectedPointCount"] = VisionValue.Integer(rejectedPointIndices.Count),
                ["rejectedPointIndicesJson"] = VisionValue.String(rejectedPointIndicesJson),
                ["fitPointCount"] = VisionValue.Integer(Math.Min(ordered.Length, 2000)),
                ["fitPointsJson"] = VisionValue.String(fitPointsJson),
                ["observabilityOk"] = VisionValue.Boolean(observabilityOk),
                ["withinTolerance"] = VisionValue.Boolean(within),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["radius"] = circle.Radius, ["sweepDeg"] = sweep, ["arcLength"] = arcLength,
                ["chordLength"] = chord, ["deviation"] = deviation, ["rms"] = rms, ["sampleCount"] = points.Length,
                ["fitModel"] = fitModel, ["segmentCount"] = segmentInfos.Count,
                ["radiusUncertaintyKind"] = radiusUncertaintyKind,
                ["rejectedPointCount"] = rejectedPointIndices.Count,
                ["angleRange"] = "[0,360)", ["sweepDirection"] = "increasing-angle-from-start-to-end",
                ["startPointIndex"] = startItem.Index, ["endPointIndex"] = endItem.Index,
                ["conditionNumber"] = conditionNumber, ["radiusUncertainty"] = radiusUncertainty,
                ["observabilityOk"] = observabilityOk,
                ["withinTolerance"] = within, ["maxDeviation"] = maxDeviation, ["unit"] = "px",
                ["algorithmBackend"] = "jlvision", ["diagnostics"] = diagnostics
            },
            [new("arc-fit", VisionOverlayType.Circle, X: circle.X, Y: circle.Y, Radius: circle.Radius, Label: $"R{circle.Radius:0.###} @ {sweep:0.#} deg")]));
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        return copy.Length % 2 == 1 ? copy[copy.Length / 2] : (copy[copy.Length / 2 - 1] + copy[copy.Length / 2]) / 2;
    }
}

public sealed class MinimumZoneCircleNode : IVisionNodeExecutor
{
    public string Type => "measure.mzCircle";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var mode = node.GetString("mode", "minZone").ToLowerInvariant();
        if (mode is not ("minzone" or "minimumcircumscribed" or "maximuminscribed"))
            throw new InvalidOperationException($"measure.mzCircle mode '{mode}' is not supported (minZone | minimumCircumscribed | maximumInscribed).");
        var precision = node.GetDouble("precision", .0001);
        var maxIterations = node.GetInt("maxIterations", 400);
        if (!double.IsFinite(precision) || precision is < 1e-6 or > 1) throw new InvalidOperationException("measure.mzCircle precision must be within 1e-6..1 px.");
        if (maxIterations is < 10 or > 10000) throw new InvalidOperationException("measure.mzCircle maxIterations must be within 10..10000.");
        var maxZone = node.GetDouble("maxZoneWidth", 0);
        if (!double.IsFinite(maxZone) || maxZone < 0) throw new InvalidOperationException("measure.mzCircle maxZoneWidth must be finite and >= 0 (0 disables the gate).");
        var minCoverageDeg = node.GetDouble("minCoverageDeg", 0);
        if (!double.IsFinite(minCoverageDeg) || minCoverageDeg is < 0 or > 360)
            throw new InvalidOperationException("measure.mzCircle minCoverageDeg must be within 0..360 (0 disables).");
        var nominalRadius = node.GetDouble("nominalRadius", 0);
        var radiusTolerance = node.GetDouble("radiusTolerance", 0);
        if (!double.IsFinite(nominalRadius) || nominalRadius < 0) throw new InvalidOperationException("measure.mzCircle nominalRadius must be finite and >= 0 (0 keeps the zone-width gate).");
        if (!double.IsFinite(radiusTolerance) || radiusTolerance < 0) throw new InvalidOperationException("measure.mzCircle radiusTolerance must be finite and >= 0.");
        if (nominalRadius > 0 && radiusTolerance <= 0) throw new InvalidOperationException("measure.mzCircle radiusTolerance must be > 0 when nominalRadius is set.");

        var points = ProfileMath.SelectContour(context, node, true);
        if (points.Length < 5) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));
        var lsq = JLVisionPointFitting.Circle(points);

        (double Cx, double Cy, double Radius, double Width) Evaluate(double cx, double cy)
        {
            var min = double.MaxValue; var max = double.MinValue;
            foreach (var p in points)
            {
                var r = MeasurementMath.Hypot(p.X - cx, p.Y - cy);
                if (r < min) min = r;
                if (r > max) max = r;
            }
            var radius = mode switch
            {
                "minimumcircumscribed" => max,
                "maximuminscribed" => min,
                _ => (max + min) / 2
            };
            return (cx, cy, radius, max - min);
        }

        double Cost(double cx, double cy)
        {
            var e = Evaluate(cx, cy);
            return mode switch
            {
                "minimumcircumscribed" => e.Radius,
                "maximuminscribed" => -e.Radius,
                _ => e.Width
            };
        }

        // 确定性模式搜索：8 方向试探 + 步长减半。目标函数关于圆心分段光滑（max/min 切换处有拐点），
        // 坐标下降足够且不依赖点序；但单起点可能停在局部最优，因此用多个确定性起点交叉验证。
        (double Cx, double Cy, double Cost, int Steps, bool Exhausted) Search(double startX, double startY)
        {
            var cx = startX; var cy = startY;
            var cost = Cost(cx, cy);
            var step = Math.Max(precision, lsq.Radius * .05);
            var steps = 0;
            while (step > precision && steps < maxIterations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var improved = false;
                for (var k = 0; k < 8; k++)
                {
                    var angle = k * Math.PI / 4;
                    var candidateX = cx + step * Math.Cos(angle); var candidateY = cy + step * Math.Sin(angle);
                    var candidateCost = Cost(candidateX, candidateY);
                    if (candidateCost < cost - 1e-12) { cx = candidateX; cy = candidateY; cost = candidateCost; improved = true; }
                }
                steps++;
                if (!improved) step *= .5;
            }
            return (cx, cy, cost, steps, steps >= maxIterations && step > precision);
        }

        var probe = Math.Max(precision, lsq.Radius * .05);
        var starts = new (double X, double Y)[] { (lsq.X, lsq.Y), (lsq.X + probe, lsq.Y), (lsq.X - probe, lsq.Y), (lsq.X, lsq.Y + probe), (lsq.X, lsq.Y - probe) };
        var runs = new (double Cx, double Cy, double Cost, int Steps, bool Exhausted)[starts.Length];
        for (var index = 0; index < starts.Length; index++) runs[index] = Search(starts[index].X, starts[index].Y);
        var best = runs.OrderBy(run => run.Cost).First();
        var worstCost = runs.Max(run => run.Cost);
        var optimalityGap = worstCost - best.Cost;
        // 模式搜索的终止精度是 precision，允许 4 倍余量吸收分段函数折点处的误差。
        var convergenceTolerance = Math.Max(precision * 4, 1e-9);
        var converged = !best.Exhausted && optimalityGap <= convergenceTolerance;
        var iterations = runs.Sum(run => run.Steps);

        var final = Evaluate(best.Cx, best.Cy);
        var shift = MeasurementMath.Hypot(final.Cx - lsq.X, final.Cy - lsq.Y);
        // 极限圆的接触点：内/外边界各自由哪些点决定，直接决定复核时该看哪里。
        var radialDistances = points.Select(point => MeasurementMath.Hypot(point.X - final.Cx, point.Y - final.Cy)).ToArray();
        var innerRadius = radialDistances.Min();
        var outerRadius = radialDistances.Max();
        // 数值搜索不会让多于一个点精确落在极值半径上，因此“接触”按区宽/精度容差定义。
        var contactTolerance = Math.Max(Math.Max(precision, 1e-6), final.Width * 0.05);
        var innerContacts = Enumerable.Range(0, points.Length)
            .Where(index => radialDistances[index] - innerRadius <= contactTolerance)
            .Select(index => new { index, x = Math.Round(points[index].X, 6), y = Math.Round(points[index].Y, 6), radius = Math.Round(radialDistances[index], 6) })
            .ToArray();
        var outerContacts = Enumerable.Range(0, points.Length)
            .Where(index => outerRadius - radialDistances[index] <= contactTolerance)
            .Select(index => new { index, x = Math.Round(points[index].X, 6), y = Math.Round(points[index].Y, 6), radius = Math.Round(radialDistances[index], 6) })
            .ToArray();
        var contactsJson = JsonSerializer.Serialize(new
        {
            definingSet = mode switch
            {
                "minimumcircumscribed" => "outer",
                "maximuminscribed" => "inner",
                _ => "both"
            },
            inner = innerContacts,
            outer = outerContacts
        });
        var radiusMode = mode is "minimumcircumscribed" or "maximuminscribed";
        // 图纸公差在三种模式下约束的对象不同：minZone 约束径向区宽，外接/内切圆约束半径。
        // 未给名义半径时回退到 maxZoneWidth，保证既有工作流行为不变。
        var gateMetric = radiusMode
            ? nominalRadius > 0 ? "radius" : maxZone > 0 ? "zoneWidth" : "none"
            : maxZone > 0 ? "zoneWidth" : "none";
        double? gateValue = gateMetric switch { "radius" => final.Radius, "zoneWidth" => final.Width, _ => null };
        double? gateLimit = gateMetric == "radius" ? radiusTolerance : gateMetric == "zoneWidth" ? maxZone : null;
        var gateDeviation = gateMetric == "radius" ? final.Radius - nominalRadius : (double?)null;
        var within = gateMetric switch
        {
            "radius" => Math.Abs(final.Radius - nominalRadius) <= radiusTolerance + 1e-9,
            "zoneWidth" => final.Width <= maxZone + 1e-9,
            _ => false
        };
        // 接触点验证：极限圆必须由足够多的边界点支撑；短弧即便数学上收敛也不能宣称最小区域。
        var contactVerificationOk = mode switch
        {
            "minimumcircumscribed" => outerContacts.Length >= 2,
            "maximuminscribed" => innerContacts.Length >= 2,
            _ => innerContacts.Length >= 2 && outerContacts.Length >= 2
        };
        var pointAngles = points.Select(point => ((Math.Atan2(point.Y - final.Cy, point.X - final.Cx) * 180 / Math.PI) % 360 + 360) % 360).Order().ToArray();
        var largestAngleGap = pointAngles.Length > 1 ? pointAngles[0] + 360 - pointAngles[^1] : 360;
        for (var index = 1; index < pointAngles.Length; index++) largestAngleGap = Math.Max(largestAngleGap, pointAngles[index] - pointAngles[index - 1]);
        var angleCoverageDeg = pointAngles.Length > 1 ? Math.Max(0, 360 - largestAngleGap) : 0;
        var coverageOk = minCoverageDeg <= 0 || angleCoverageDeg + 1e-9 >= minCoverageDeg;
        var evaluationState = gateMetric == "none" ? "not-evaluated" : within ? "pass" : "fail";
        var found = converged && contactVerificationOk && coverageOk;
        var reason = !converged ? "not-converged"
            : !contactVerificationOk ? "contact-verification-insufficient"
            : !coverageOk ? "insufficient-angular-coverage"
            : evaluationState == "not-evaluated" ? "not-evaluated" : within ? "ok" : "tolerance-exceeded";
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", found), ("reason", reason), ("mode", mode),
            ("radius", final.Radius), ("zoneWidth", final.Width), ("lsqRadius", lsq.Radius), ("centerShift", shift),
            ("iterations", iterations), ("startCount", starts.Length), ("converged", converged), ("optimalityGap", optimalityGap),
            ("convergenceTolerance", convergenceTolerance), ("sampleCount", points.Length),
            ("gateMetric", gateMetric), ("gateValue", gateValue), ("gateLimit", gateLimit), ("withinTolerance", within),
            ("evaluationState", evaluationState), ("innerContactCount", innerContacts.Length), ("outerContactCount", outerContacts.Length),
            ("contactVerificationOk", contactVerificationOk), ("angleCoverageDeg", angleCoverageDeg), ("minCoverageDeg", minCoverageDeg),
            ("coverageOk", coverageOk), ("optimalityBasis", "multi-start deterministic pattern search; not a global-optimum proof"),
            ("globalOptimalityProven", false));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(found), ["sampleCount"] = VisionValue.Integer(points.Length),
                ["circle"] = VisionValue.Circle(new VisionCircle(final.Cx, final.Cy, final.Radius)),
                ["center"] = VisionValue.Point(new VisionPoint2D(final.Cx, final.Cy)), ["radius"] = VisionValue.Double(final.Radius),
                ["zoneWidth"] = VisionValue.Double(final.Width), ["lsqRadius"] = VisionValue.Double(lsq.Radius),
                ["centerShift"] = VisionValue.Double(shift), ["iterations"] = VisionValue.Integer(iterations),
                ["contactVerificationOk"] = VisionValue.Boolean(contactVerificationOk),
                ["angleCoverageDeg"] = VisionValue.Double(angleCoverageDeg),
                ["coverageOk"] = VisionValue.Boolean(coverageOk),
                ["globalOptimalityProven"] = VisionValue.Boolean(false),
                ["optimalityBasis"] = VisionValue.String("multi-start deterministic pattern search; not a global-optimum proof"),
                ["converged"] = VisionValue.Boolean(converged), ["optimalityGap"] = VisionValue.Double(optimalityGap),
                ["startCount"] = VisionValue.Integer(starts.Length),
                ["gateMetric"] = VisionValue.String(gateMetric), ["evaluationState"] = VisionValue.String(evaluationState),
                ["reason"] = VisionValue.String(reason),
                ["contactsJson"] = VisionValue.String(contactsJson),
                ["innerContactCount"] = VisionValue.Integer(innerContacts.Length), ["outerContactCount"] = VisionValue.Integer(outerContacts.Length),
                ["withinTolerance"] = VisionValue.Boolean(within), ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["found"] = found, ["reason"] = reason, ["mode"] = mode, ["radius"] = final.Radius, ["zoneWidth"] = final.Width,
                ["lsqRadius"] = lsq.Radius, ["centerShift"] = shift, ["iterations"] = iterations, ["startCount"] = starts.Length,
                ["converged"] = converged, ["optimalityGap"] = optimalityGap, ["convergenceTolerance"] = convergenceTolerance,
                ["sampleCount"] = points.Length, ["withinTolerance"] = within, ["evaluationState"] = evaluationState,
                ["gateMetric"] = gateMetric, ["maxZoneWidth"] = maxZone, ["nominalRadius"] = nominalRadius, ["radiusTolerance"] = radiusTolerance,
                ["innerContactCount"] = innerContacts.Length, ["outerContactCount"] = outerContacts.Length,
                ["contactsJson"] = contactsJson,
                ["unit"] = "px", ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            },
            BuildContactOverlays(points, radialDistances, innerRadius, outerRadius, final, lsq)));
    }

    /// <summary>极限圆 + 内/外接触点 + 最小二乘圆心：接触点用颜色区分，避免只看到标量区宽。</summary>
    private static List<VisionOverlay> BuildContactOverlays(
        VisionPoint2D[] points, double[] radii, double innerRadius, double outerRadius,
        (double Cx, double Cy, double Radius, double Width) final, VisionCircle lsq)
    {
        var overlays = new List<VisionOverlay>
        {
            new("mz-circle", VisionOverlayType.Circle, X: final.Cx, Y: final.Cy, Radius: final.Radius, Label: $"zone {final.Width:0.####}"),
            new("mz-lsq-center", VisionOverlayType.Point, X: lsq.X, Y: lsq.Y, Label: "least-squares centre", Stroke: "#8c8c8c")
        };
        for (var index = 0; index < points.Length; index++)
        {
            if (Math.Abs(radii[index] - innerRadius) <= 1e-9)
                overlays.Add(new VisionOverlay($"mz-contact-inner-{index}", VisionOverlayType.Point,
                    X: points[index].X, Y: points[index].Y, Stroke: "#1677ff", StrokeWidth: 3, Label: "inner"));
            if (Math.Abs(radii[index] - outerRadius) <= 1e-9)
                overlays.Add(new VisionOverlay($"mz-contact-outer-{index}", VisionOverlayType.Point,
                    X: points[index].X, Y: points[index].Y, Stroke: "#f5222d", StrokeWidth: 3, Label: "outer"));
        }
        return overlays;
    }
}

public sealed class ContourCurvatureNode : IVisionNodeExecutor
{
    public string Type => "measure.curvature";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var window = node.GetInt("fittingWindow", 5);
        if (window is < 1 or > 200) throw new InvalidOperationException("measure.curvature fittingWindow must be within 1..200.");
        var cornerRadius = node.GetDouble("cornerRadius", 0);
        if (!double.IsFinite(cornerRadius) || cornerRadius < 0) throw new InvalidOperationException("measure.curvature cornerRadius must be finite and >= 0 (0 disables corner counting).");
        var minCornerSpacing = node.GetDouble("minCornerSpacing", 0);
        if (!double.IsFinite(minCornerSpacing) || minCornerSpacing < 0)
            throw new InvalidOperationException("measure.curvature minCornerSpacing must be finite and >= 0 (0 derives it from the fitting window).");
        var minRadiusLimit = node.GetDouble("minRadius", 0);
        var maxCurvatureLimit = node.GetDouble("maxCurvature", 0);
        if (!double.IsFinite(minRadiusLimit) || minRadiusLimit < 0 || !double.IsFinite(maxCurvatureLimit) || maxCurvatureLimit < 0)
            throw new InvalidOperationException("measure.curvature radius/curvature limits must be finite and >= 0.");
        var toleranceEnabled = minRadiusLimit > 0 || maxCurvatureLimit > 0;
        if (minRadiusLimit > 0 && maxCurvatureLimit > 0)
            throw new InvalidOperationException("Enable only one of minRadius or maxCurvature.");
        var closed = node.GetBool("closed", true);
        var windowLengthPx = node.GetDouble("windowLength", 0);
        if (!double.IsFinite(windowLengthPx) || windowLengthPx < 0)
            throw new InvalidOperationException("measure.curvature windowLength must be finite and >= 0 (0 keeps the point-count window).");

        var points = ProfileMath.SelectContour(context, node, closed);
        var windowMode = "points";
        var resampleStepPx = 0.0;
        if (windowLengthPx > 0)
        {
            // 弧长窗口：先按弧长重采样，使 2*window+1 个点恰好跨过 windowLength，
            // 避免“同样点数在稀疏段代表更长物理跨度”导致的系统性曲率偏差。
            resampleStepPx = windowLengthPx / (2 * window + 1);
            points = ProfileMath.Resample(points, closed, resampleStepPx, 100000);
            windowMode = "arcLength";
        }
        var minimumNeeded = 2 * window + 3;
        if (points.Length < minimumNeeded)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));

        var count = points.Length;
        var radii = new double[count];
        double sumCurvature = 0; var fitted = 0;
        var buffer = new List<VisionPoint2D>(minimumNeeded);
        var windowLengths = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            buffer.Clear();
            for (var k = -window; k <= window; k++)
            {
                var index = i + k;
                if (closed) index = ((index % count) + count) % count;
                else if (index < 0 || index >= count) { buffer.Clear(); break; }
                buffer.Add(points[index]);
            }
            // 开放轮廓两端只有部分窗口；这些点仍可给曲率，但不能参与窗口长度一致性统计。
            if (buffer.Count == 2 * window + 1)
            {
                var span = 0d;
                for (var k = 1; k < buffer.Count; k++)
                    span += MeasurementMath.Hypot(buffer[k].X - buffer[k - 1].X, buffer[k].Y - buffer[k - 1].Y);
                windowLengths.Add(span);
            }
            if (buffer.Count < 3) { radii[i] = double.NaN; continue; }
            if (!ProfileMath.TryFitCircle(buffer, out var circle)) { radii[i] = double.NaN; continue; }
            radii[i] = circle.Radius; sumCurvature += 1 / circle.Radius; fitted++;
        }
        var finite = radii.Select((r, i) => (r, i)).Where(v => double.IsFinite(v.r)).ToArray();
        if (finite.Length < 3)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "degenerate-curvature", nodeType: Type));

        var minEntry = finite.MinBy(v => v.r);
        var meanCurvature = sumCurvature / fitted;
        var actualWindowLength = windowLengths.Count > 0 ? windowLengths.Average() : 0;
        var windowLengthCv = 0d;
        if (windowLengths.Count > 1 && actualWindowLength > 1e-12)
        {
            var variance = windowLengths.Average(value => (value - actualWindowLength) * (value - actualWindowLength));
            windowLengthCv = Math.Sqrt(variance) / actualWindowLength;
        }
        // 窗口一致性必须有足够样本支撑：只剩一两个完整窗口时 CV 恒接近 0，不能当作均匀。
        var windowUniformityOk = windowLengths.Count >= 2
            && (windowMode == "arcLength" ? windowLengthCv <= 0.05 : windowLengthCv <= 0.25);
        var arcLengths = new double[count];
        for (var index = 1; index < count; index++)
            arcLengths[index] = arcLengths[index - 1]
                + MeasurementMath.Hypot(points[index].X - points[index - 1].X, points[index].Y - points[index - 1].Y);
        var totalArcLength = arcLengths[^1] + (closed
            ? MeasurementMath.Hypot(points[0].X - points[^1].X, points[0].Y - points[^1].Y)
            : 0);
        var meanArcStep = count > 1 ? totalArcLength / (closed ? count : count - 1) : 0;
        // 索引距离会随采样密度变化：改按弧长抑制，并允许显式配置最小角点间距。
        var minSpacingPx = minCornerSpacing > 0 ? minCornerSpacing : 2 * window * meanArcStep;
        double ArcGap(int a, int b)
        {
            var difference = Math.Abs(arcLengths[a] - arcLengths[b]);
            return closed ? Math.Min(difference, totalArcLength - difference) : difference;
        }
        var corners = new List<(int Index, double Radius, VisionPoint2D Point, double Salience, int TurnSign)>();
        var suppressedCorners = 0;
        if (cornerRadius > 0)
        {
            var candidates = new List<(int Index, double Radius, VisionPoint2D Point, double Salience, int TurnSign)>();
            for (var i = 0; i < count; i++)
            {
                if (!double.IsFinite(radii[i]) || radii[i] > cornerRadius) continue;
                var isMinimum = true;
                for (var k = -window; k <= window && isMinimum; k++)
                {
                    var index = i + k;
                    if (closed) index = ((index % count) + count) % count;
                    else if (index < 0 || index >= count) continue;
                    if (index != i && double.IsFinite(radii[index]) && radii[index] < radii[i]) isMinimum = false;
                }
                if (!isMinimum) continue;
                var leftIndex = closed ? ((i - window) % count + count) % count : Math.Max(0, i - window);
                var rightIndex = closed ? (i + window) % count : Math.Min(count - 1, i + window);
                var left = points[leftIndex];
                var right = points[rightIndex];
                var turn = (points[i].X - left.X) * (right.Y - points[i].Y)
                    - (points[i].Y - left.Y) * (right.X - points[i].X);
                var turnSign = Math.Abs(turn) <= 1e-12 ? 0 : Math.Sign(turn);
                var salience = cornerRadius > 1e-12 ? Math.Clamp((cornerRadius - radii[i]) / cornerRadius, 0, 1) : 0;
                candidates.Add((i, radii[i], points[i], salience, turnSign));
            }
            foreach (var candidate in candidates)
            {
                if (corners.Count > 0 && ArcGap(candidate.Index, corners[^1].Index) < minSpacingPx)
                {
                    suppressedCorners++;
                    continue;
                }
                corners.Add(candidate);
            }
            // 闭合轮廓首尾角点也属于同一段圆角：环绕距离过近时保留更显著的一个。
            if (closed && corners.Count > 1 && ArcGap(corners[0].Index, corners[^1].Index) < minSpacingPx)
            {
                if (corners[0].Salience >= corners[^1].Salience) corners.RemoveAt(corners.Count - 1);
                else corners.RemoveAt(0);
                suppressedCorners++;
            }
        }

        var limitPassed = minRadiusLimit > 0 ? minEntry.r >= minRadiusLimit : 1 / minEntry.r <= maxCurvatureLimit;
        var within = toleranceEnabled && windowUniformityOk && limitPassed;
        var reason = !toleranceEnabled ? "tolerance-disabled"
            : !windowUniformityOk ? "window-non-uniform"
            : !limitPassed ? "radius-or-curvature-exceeded"
            : "ok";
        var evaluationState = !toleranceEnabled ? "not-evaluated" : reason == "window-non-uniform" ? "insufficient-evidence" : within ? "pass" : "fail";
        var invalidWindowIndices = Enumerable.Range(0, count).Where(i => !double.IsFinite(radii[i])).Take(256).ToArray();
        var invalidWindowCount = count - fitted;
        var invalidWindowRatio = count > 0 ? invalidWindowCount / (double)count : 0;

        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", count),
            ("minRadius", minEntry.r), ("minRadiusIndex", minEntry.i), ("meanCurvature", meanCurvature),
            ("cornerCount", corners.Count), ("cornerSuppressedCount", suppressedCorners),
            ("minCornerSpacingPx", minSpacingPx), ("neighborhoodSuppression", "arcLength"),
            ("window", window), ("cornerRadius", cornerRadius),
            ("windowMode", windowMode), ("windowLength", windowLengthPx), ("actualWindowLength", actualWindowLength),
            ("windowLengthCv", windowLengthCv), ("windowUniformityOk", windowUniformityOk), ("resampleStepPx", resampleStepPx),
            ("requestedWindowCount", count), ("fittedWindowCount", fitted), ("windowLengthSampleCount", windowLengths.Count),
            ("invalidWindowCount", invalidWindowCount), ("invalidWindowRatio", invalidWindowRatio),
            ("invalidWindowIndicesJson", JsonSerializer.Serialize(invalidWindowIndices)),
            ("toleranceEnabled", toleranceEnabled), ("reason", reason),
            ("evaluationState", evaluationState), ("withinTolerance", within));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(count),
                ["minRadius"] = VisionValue.Double(minEntry.r), ["minRadiusPoint"] = VisionValue.Point(points[minEntry.i]),
                ["maxCurvature"] = VisionValue.Double(1 / minEntry.r), ["meanCurvature"] = VisionValue.Double(meanCurvature),
                ["cornerCount"] = VisionValue.Integer(corners.Count),
                ["cornerJson"] = VisionValue.String(JsonSerializer.Serialize(corners.Select(c => new
                {
                    index = c.Index, radius = Math.Round(c.Radius, 6), x = Math.Round(c.Point.X, 6), y = Math.Round(c.Point.Y, 6),
                    arcLength = Math.Round(arcLengths[c.Index], 6),
                    salience = Math.Round(c.Salience, 6), turnSign = c.TurnSign
                }))),
                ["cornerSuppressedCount"] = VisionValue.Integer(suppressedCorners),
                ["minCornerSpacingPx"] = VisionValue.Double(minSpacingPx),
                ["withinTolerance"] = VisionValue.Boolean(within), ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled),
                ["windowMode"] = VisionValue.String(windowMode), ["windowLength"] = VisionValue.Double(windowLengthPx),
                ["actualWindowLength"] = VisionValue.Double(actualWindowLength), ["windowLengthCv"] = VisionValue.Double(windowLengthCv),
                ["windowUniformityOk"] = VisionValue.Boolean(windowUniformityOk),
                ["requestedWindowCount"] = VisionValue.Integer(count), ["fittedWindowCount"] = VisionValue.Integer(fitted),
                ["invalidWindowCount"] = VisionValue.Integer(invalidWindowCount),
                ["invalidWindowRatio"] = VisionValue.Double(invalidWindowRatio),
                ["invalidWindowIndicesJson"] = VisionValue.String(JsonSerializer.Serialize(invalidWindowIndices)),
                ["reason"] = VisionValue.String(reason),
                ["evaluationState"] = VisionValue.String(evaluationState), ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["minRadius"] = minEntry.r, ["maxCurvature"] = 1 / minEntry.r,
                ["meanCurvature"] = meanCurvature, ["cornerCount"] = corners.Count,
                ["cornerSuppressedCount"] = suppressedCorners, ["minCornerSpacingPx"] = minSpacingPx, ["sampleCount"] = count,
                ["windowMode"] = windowMode, ["windowLength"] = windowLengthPx, ["actualWindowLength"] = actualWindowLength,
                ["windowLengthCv"] = windowLengthCv, ["windowUniformityOk"] = windowUniformityOk,
                ["resampleStepPx"] = resampleStepPx,
                ["withinTolerance"] = within, ["toleranceEnabled"] = toleranceEnabled,
                ["evaluationState"] = evaluationState, ["unit"] = "px", ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            },
            corners.Select((c, i) => new VisionOverlay($"corner-{i}", VisionOverlayType.Point, X: c.Point.X, Y: c.Point.Y,
                Label: $"R{c.Radius:0.###}")).ToArray()));
    }
}

public sealed class ProfileFilterNode : IVisionNodeExecutor
{
    public string Type => "measure.profileFilter";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var step = node.GetDouble("sampleStep", 1);
        if (!double.IsFinite(step) || step is <= 0 or > 10000) throw new InvalidOperationException("measure.profileFilter sampleStep must be within 0.01..10000 px.");
        var cutoffParam = node.GetDouble("cutoffWavelength", 0);
        if (!double.IsFinite(cutoffParam) || cutoffParam < 0) throw new InvalidOperationException("measure.profileFilter cutoffWavelength must be finite and >= 0 (0 derives length/5).");
        var unit = node.GetString("unit", "px").Trim();
        if (unit.Length is < 1 or > 16) throw new InvalidOperationException("measure.profileFilter unit must be 1..16 characters (label only).");
        var calibrationScale = node.GetDouble("calibrationScale", 1);
        if (!double.IsFinite(calibrationScale) || calibrationScale <= 0)
            throw new InvalidOperationException("measure.profileFilter calibrationScale must be finite and > 0 (physical units per pixel).");
        var cutoffPhysical = node.GetDouble("cutoffPhysical", 0);
        if (!double.IsFinite(cutoffPhysical) || cutoffPhysical < 0)
            throw new InvalidOperationException("measure.profileFilter cutoffPhysical must be finite and >= 0 (0=off).");
        var calibrated = !unit.Equals("px", StringComparison.OrdinalIgnoreCase);
        if (!calibrated && cutoffPhysical > 0)
            throw new InvalidOperationException("measure.profileFilter cutoffPhysical requires a non-px unit and calibrationScale.");
        var endEffect = node.GetString("endEffect", "reflect").ToLowerInvariant();
        if (endEffect is not ("reflect" or "discard")) throw new InvalidOperationException($"measure.profileFilter endEffect '{endEffect}' is not supported (reflect | discard).");
        var closed = node.GetBool("closed", false);
        var minUsableLength = node.GetDouble("minUsableLength", 0);
        var minRetainedPoints = node.GetInt("minRetainedPoints", 0);
        var allowTruncatedKernel = node.GetBool("allowTruncatedKernel", false);
        var reflectTruncationPolicy = (node.GetString("reflectTruncationPolicy", "report") ?? "report").Trim().ToLowerInvariant();
        if (reflectTruncationPolicy is not ("report" or "fail"))
            throw new InvalidOperationException("measure.profileFilter reflectTruncationPolicy must be report or fail.");
        if (!double.IsFinite(minUsableLength) || minUsableLength < 0 || minRetainedPoints is < 0 or > 10000000)
            throw new InvalidOperationException("measure.profileFilter minUsableLength/minRetainedPoints must be >= 0 (0 disables each).");

        var points = ProfileMath.SelectContour(context, node, closed);
        if (points.Length < 3) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));

        var (inputU, inputZ, origin, ux, uy, inputGap) = ProfileMath.ProjectWithGap(points);
        if (ProfileMath.CheckInputGap(node, inputGap, points.Length, step, inputU) is { } gapFailure) return ValueTask.FromResult(gapFailure);
        var (u, z) = ProfileMath.Uniformize(inputU, inputZ, step, ToleranceGeometry.MaxPoints);
        var length = u[^1] - u[0];
        var actualStep = length / (u.Length - 1);
        // 物理截止优先；否则显式像素截止；最后才按评价长度 /5 自动推导，并输出推导输入。
        var cutoff = cutoffPhysical > 0 ? cutoffPhysical / calibrationScale
            : cutoffParam > 0 ? cutoffParam
            : length / 5;
        var cutoffSource = cutoffPhysical > 0 ? "physical" : cutoffParam > 0 ? "pixel-parameter" : "auto-length/5";
        var cutoffDerivationInput = cutoffPhysical > 0 ? cutoffPhysical : cutoffParam > 0 ? cutoffParam : length;
        if (cutoff <= actualStep * 2) throw new InvalidOperationException("measure.profileFilter cutoffWavelength must exceed two sample steps. Lower sampleStep or raise the cutoff.");
        var reflect = endEffect == "reflect";
        var requestedRadius = ProfileMath.GaussianRadius(cutoff, actualStep);
        if (!reflect && requestedRadius > (u.Length - 2) / 2)
            return ValueTask.FromResult(ToleranceGeometry.Missing(u.Length, "insufficient-gaussian-support", nodeType: Type));
        var mean = ProfileMath.Gaussian(z, cutoff, actualStep, reflect, cancellationToken, out var edge);
        var start = reflect ? 0 : edge;
        var end = reflect ? u.Length : u.Length - edge;
        var removed = u.Length - (end - start);
        var usableLength = u[end - 1] - u[start];
        var kernelTruncated = edge < requestedRadius;
        var retainedPointCount = end - start;
        var droppedHeadLength = u[start] - u[0];
        var droppedTailLength = u[^1] - u[end - 1];
        var usableLengthRatio = length > 1e-12 ? usableLength / length : 0;
        // discard 模式下核被截断意味着边缘支撑不足：默认拒绝，只有显式声明才允许。
        // reflect 模式的核截断此前被静默接受；默认至少显式报告，可配置为失败。
        if (reflect && kernelTruncated && reflectTruncationPolicy == "fail" && !allowTruncatedKernel)
            return ValueTask.FromResult(ToleranceGeometry.Missing(retainedPointCount, "kernel-truncated-reflect", new()
            {
                ["requestedKernelRadius"] = VisionValue.Integer(requestedRadius),
                ["effectiveKernelRadius"] = VisionValue.Integer(edge),
                ["reflectTruncationPolicy"] = VisionValue.String(reflectTruncationPolicy)
            }, nodeType: Type));
        if (!reflect && kernelTruncated && !allowTruncatedKernel)
            return ValueTask.FromResult(ToleranceGeometry.Missing(retainedPointCount, "kernel-truncated", new()
            {
                ["usableLength"] = VisionValue.Double(usableLength),
                ["kernelTruncated"] = VisionValue.Boolean(true),
                ["requestedKernelRadius"] = VisionValue.Integer(requestedRadius),
                ["effectiveKernelRadius"] = VisionValue.Integer(edge)
            }, nodeType: Type));
        if ((minUsableLength > 0 && usableLength < minUsableLength - 1e-9) ||
            (minRetainedPoints > 0 && retainedPointCount < minRetainedPoints))
            return ValueTask.FromResult(ToleranceGeometry.Missing(retainedPointCount, "insufficient-usable-length", new()
            {
                ["usableLength"] = VisionValue.Double(usableLength),
                ["usableLengthRatio"] = VisionValue.Double(usableLengthRatio),
                ["minUsableLength"] = VisionValue.Double(minUsableLength),
                ["minRetainedPoints"] = VisionValue.Integer(minRetainedPoints)
            }, nodeType: Type));

        var waviness = new VisionPoint2D[end - start];
        var residual = new VisionPoint2D[end - start];
        var residualPeak = 0.0; var wavinessPeak = 0.0; var sumSquares = 0.0;
        for (var i = start; i < end; i++)
        {
            var deviation = z[i] - mean[i];
            waviness[i - start] = ProfileMath.Unproject(origin, ux, uy, u[i], mean[i]);
            residual[i - start] = ProfileMath.Unproject(origin, ux, uy, u[i], deviation);
            residualPeak = Math.Max(residualPeak, Math.Abs(deviation));
            wavinessPeak = Math.Max(wavinessPeak, Math.Abs(mean[i]));
            sumSquares += deviation * deviation;
        }
        // 幅值单独出标量：PointList 是像素坐标（含主轴倾角），直接量 Y 会混入线性趋势
        var residualRms = end > start ? Math.Sqrt(sumSquares / (end - start)) : 0;
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", residual.Length),
            ("cutoff", cutoff), ("length", length), ("removedPointCount", removed), ("endEffect", endEffect),
            ("actualSampleStep", actualStep), ("maxObservedInputGap", inputGap),
            ("usableLength", usableLength), ("kernelTruncated", kernelTruncated), ("unit", unit),
            ("cutoffSource", cutoffSource), ("cutoffDerivationInput", cutoffDerivationInput),
            ("calibrationScale", calibrationScale), ("unitConversionSource", calibrated ? "calibrationScale" : "pixel"),
            ("retainedPointCount", retainedPointCount), ("droppedHeadLength", droppedHeadLength),
            ("droppedTailLength", droppedTailLength), ("usableLengthRatio", usableLengthRatio),
            ("minUsableLength", minUsableLength), ("minRetainedPoints", minRetainedPoints),
            ("residualPeak", residualPeak), ("wavinessPeak", wavinessPeak));
        var filterOutputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(residual.Length),
                ["cutoff"] = VisionValue.Double(cutoff), ["waviness"] = VisionValue.PointList(waviness),
                ["residual"] = VisionValue.PointList(residual), ["length"] = VisionValue.Double(length),
                ["residualPeak"] = VisionValue.Double(residualPeak), ["wavinessPeak"] = VisionValue.Double(wavinessPeak),
                ["residualRms"] = VisionValue.Double(residualRms),
                ["actualSampleStep"] = VisionValue.Double(actualStep), ["maxObservedInputGap"] = VisionValue.Double(inputGap),
                ["usableLength"] = VisionValue.Double(usableLength), ["kernelTruncated"] = VisionValue.Boolean(kernelTruncated),
                ["retainedPointCount"] = VisionValue.Integer(retainedPointCount),
                ["droppedHeadLength"] = VisionValue.Double(droppedHeadLength),
                ["droppedTailLength"] = VisionValue.Double(droppedTailLength),
                ["usableLengthRatio"] = VisionValue.Double(usableLengthRatio),
                ["removedPointCount"] = VisionValue.Integer(removed),
                ["unit"] = VisionValue.String(unit), ["cutoffSource"] = VisionValue.String(cutoffSource),
                ["cutoffDerivationInput"] = VisionValue.Double(cutoffDerivationInput),
                ["autoCutoffInputLength"] = VisionValue.Double(length),
                ["calibrationScale"] = VisionValue.Double(calibrationScale),
                ["unitConversionSource"] = VisionValue.String(calibrated ? "calibrationScale" : "pixel"),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
        if (calibrated)
        {
            // 像素幅值不能直接与物理图纸公差比较：标定后同时给出物理量，供下游判定直接引用。
            filterOutputs["cutoffPhysical"] = VisionValue.Double(cutoff * calibrationScale);
            filterOutputs["residualPeakPhysical"] = VisionValue.Double(residualPeak * calibrationScale);
            filterOutputs["residualRmsPhysical"] = VisionValue.Double(residualRms * calibrationScale);
            filterOutputs["wavinessPeakPhysical"] = VisionValue.Double(wavinessPeak * calibrationScale);
            filterOutputs["usableLengthPhysical"] = VisionValue.Double(usableLength * calibrationScale);
            filterOutputs["actualSampleStepPhysical"] = VisionValue.Double(actualStep * calibrationScale);
            filterOutputs["physicalUnit"] = VisionValue.String(unit);
        }
        return ValueTask.FromResult(new NodeExecutorResult(filterOutputs,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["cutoff"] = cutoff, ["length"] = length, ["sampleCount"] = residual.Length,
                ["removedPointCount"] = removed, ["endEffect"] = endEffect, ["residualPeak"] = residualPeak,
                ["actualSampleStep"] = actualStep, ["maxObservedInputGap"] = inputGap,
                ["usableLength"] = usableLength, ["kernelTruncated"] = kernelTruncated,
                ["wavinessPeak"] = wavinessPeak, ["residualRms"] = residualRms, ["unit"] = unit,
                ["cutoffSource"] = cutoffSource, ["cutoffDerivationInput"] = cutoffDerivationInput,
                ["calibrationScale"] = calibrationScale, ["unitConversionSource"] = calibrated ? "calibrationScale" : "pixel",
                ["residualPeakPhysical"] = calibrated ? residualPeak * calibrationScale : (double?)null,
                ["residualRmsPhysical"] = calibrated ? residualRms * calibrationScale : (double?)null,
                ["wavinessPeakPhysical"] = calibrated ? wavinessPeak * calibrationScale : (double?)null,
                ["usableLengthPhysical"] = calibrated ? usableLength * calibrationScale : (double?)null,
                ["physicalUnit"] = calibrated ? unit : "px",
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));
    }
}

public sealed class ProfileRoughnessNode : IVisionNodeExecutor
{
    public string Type => "measure.roughness";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var step = node.GetDouble("sampleStep", 1);
        if (!double.IsFinite(step) || step is <= 0 or > 10000) throw new InvalidOperationException("measure.roughness sampleStep must be within 0.01..10000 px.");
        var cutoffParam = node.GetDouble("cutoffWavelength", 0);
        if (!double.IsFinite(cutoffParam) || cutoffParam < 0) throw new InvalidOperationException("measure.roughness cutoffWavelength must be finite and >= 0 (0 derives length/5).");
        var evaluationParam = node.GetDouble("evaluationLength", 0);
        if (!double.IsFinite(evaluationParam) || evaluationParam < 0) throw new InvalidOperationException("measure.roughness evaluationLength must be finite and >= 0 (0 uses the whole profile).");
        var unit = node.GetString("unit", "px").Trim();
        if (unit.Length is < 1 or > 16) throw new InvalidOperationException("measure.roughness unit must be 1..16 characters (label only).");
        var calibrationScale = node.GetDouble("calibrationScale", 1);
        if (!double.IsFinite(calibrationScale) || calibrationScale <= 0)
            throw new InvalidOperationException("measure.roughness calibrationScale must be finite and > 0 (physical units per pixel).");
        var cutoffPhysical = node.GetDouble("cutoffPhysical", 0);
        var evaluationPhysical = node.GetDouble("evaluationLengthPhysical", 0);
        if (!double.IsFinite(cutoffPhysical) || cutoffPhysical < 0 || !double.IsFinite(evaluationPhysical) || evaluationPhysical < 0)
            throw new InvalidOperationException("measure.roughness physical cutoff/evaluation length must be finite and >= 0 (0=off).");
        if (unit.Equals("px", StringComparison.OrdinalIgnoreCase) && (cutoffPhysical > 0 || evaluationPhysical > 0))
            throw new InvalidOperationException("measure.roughness physical cutoff/evaluation length requires a non-px unit and calibrationScale.");
        var calibrated = !unit.Equals("px", StringComparison.OrdinalIgnoreCase);
        var maxRa = node.GetDouble("maxRa", 0);
        if (!double.IsFinite(maxRa) || maxRa < 0) throw new InvalidOperationException("measure.roughness maxRa must be finite and >= 0 (0 disables the gate).");
        var maxRz = node.GetDouble("maxRz", 0);
        if (!double.IsFinite(maxRz) || maxRz < 0) throw new InvalidOperationException("measure.roughness maxRz must be finite and >= 0 (0 disables the gate).");
        var evaluationStartPx = node.GetDouble("evaluationStartPx", -1);
        if (!double.IsFinite(evaluationStartPx)) throw new InvalidOperationException("measure.roughness evaluationStartPx must be finite (-1 uses the trailing window).");
        var endEffect = node.GetString("endEffect", "reflect").Trim().ToLowerInvariant();
        if (endEffect is not ("reflect" or "discard"))
            throw new InvalidOperationException("measure.roughness endEffect must be reflect or discard.");

        VisionPoint2D[] points;
        if (context.TryGetValue("pointList", out var wired))
        {
            var list = wired.Require<IReadOnlyList<VisionPoint2D>>("pointList");
            if (list.Count > ToleranceGeometry.MaxPoints) throw new InvalidOperationException("Point list exceeds the 20000-point budget.");
            points = ToleranceGeometry.Points(list.ToArray(), closed: false);
        }
        else
        {
            points = ProfileMath.SelectContour(context, node, false);
        }
        if (points.Length < 4) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));

        var (inputU, inputZ, _, _, _, inputGap) = ProfileMath.ProjectWithGap(points);
        if (ProfileMath.CheckInputGap(node, inputGap, points.Length, step, inputU) is { } gapFailure) return ValueTask.FromResult(gapFailure);
        var (u, z) = ProfileMath.Uniformize(inputU, inputZ, step, ToleranceGeometry.MaxPoints);
        var length = u[^1] - u[0];
        var actualStep = length / (u.Length - 1);
        // 物理截止优先：锁定在配方里的物理波长不随视野/分辨率变化，像素参数保持只读兼容。
        var cutoff = cutoffPhysical > 0 ? cutoffPhysical / calibrationScale
            : cutoffParam > 0 ? cutoffParam
            : length / 5;
        var cutoffSource = cutoffPhysical > 0 ? "physical" : cutoffParam > 0 ? "pixel-parameter" : "auto-length/5";
        var cutoffDerivationInput = cutoffPhysical > 0 ? cutoffPhysical : cutoffParam > 0 ? cutoffParam : length;
        if (cutoff <= actualStep * 2) throw new InvalidOperationException("measure.roughness cutoffWavelength must exceed two sample steps. Lower sampleStep or raise the cutoff.");
        var reflect = endEffect == "reflect";
        var requestedRadius = ProfileMath.GaussianRadius(cutoff, actualStep);
        if (!reflect && requestedRadius > (u.Length - 3) / 2)
            return ValueTask.FromResult(ToleranceGeometry.Missing(u.Length, "insufficient-gaussian-support", nodeType: Type));
        var start = reflect ? 0 : requestedRadius;
        var end = reflect ? u.Length : u.Length - requestedRadius;
        var available = u[end - 1] - u[start];
        var evaluationPx = evaluationPhysical > 0 ? evaluationPhysical / calibrationScale : evaluationParam;
        var requestedLength = evaluationPx > 0 ? Math.Min(evaluationPx, available) : available;
        var wantedSamples = (int)Math.Floor(requestedLength / actualStep + 1e-9) + 1;
        // 默认取尾部窗口；显式 evaluationStartPx 固定起点，便于对多个窗口做可比复测。
        var windowStart = end - Math.Min(end - start, wantedSamples);
        var evaluationStartTruncated = false;
        if (evaluationStartPx >= 0)
        {
            var candidate = start + (int)Math.Round((evaluationStartPx - u[start]) / Math.Max(actualStep, 1e-12));
            evaluationStartTruncated = candidate < start;
            windowStart = Math.Clamp(candidate, start, Math.Max(start, end - 3));
        }
        var windowEnd = Math.Min(end, windowStart + Math.Max(3, wantedSamples));
        var keep = windowEnd - windowStart;
        if (keep < 3)
            return ValueTask.FromResult(ToleranceGeometry.Missing(keep, "insufficient-evaluation-samples", nodeType: Type));

        var mean = ProfileMath.Gaussian(z, cutoff, actualStep, reflect, cancellationToken, out var edge);
        var kernelTruncated = edge < requestedRadius;
        var evaluated = u[windowEnd - 1] - u[windowStart];
        var window = new double[keep];
        for (var i = 0; i < keep; i++)
        {
            var sample = windowStart + i;
            window[i] = z[sample] - mean[sample];
        }
        var ra = window.Average(Math.Abs);
        var rq = Math.Sqrt(window.Average(v => v * v));
        var rp = window.Max();
        var rv = -window.Min();
        var rmax = rp + rv;
        var segments = 5;
        var per = Math.Max(1, window.Length / segments);
        var rzValues = new List<double>();
        for (var s = 0; s < segments; s++)
        {
            var from = s * per; var to = s == segments - 1 ? window.Length : Math.Min(window.Length, from + per);
            if (to - from < 2) break;
            var slice = window[from..to];
            rzValues.Add(slice.Max() + -slice.Min());
        }
        // 标准 Rz 是 5 个取样长度的峰谷均值；取样长度不足时只能给出整个评价窗口的极差，
        // 不能把两个不同定义的数都叫 rz 并直接拿标准限值判定。
        var rzWholeWindow = rmax;
        var rzValidForRating = rzValues.Count >= 3;
        var rz = rzValidForRating ? rzValues.Average() : 0;
        var crossings = 0;
        for (var i = 1; i < window.Length; i++) if (Math.Sign(window[i]) != Math.Sign(window[i - 1])) crossings++;
        var raOk = maxRa <= 0 || ra <= maxRa;
        var rzOk = maxRz <= 0 || rzValidForRating && rz <= maxRz;
        var within = raOk && rzOk;
        var gateEnabled = maxRa > 0 || maxRz > 0;
        var reason = !gateEnabled ? "tolerance-disabled" : raOk && rzOk ? "ok" : !raOk ? "ra-exceeded" : "rz-not-ratable-or-exceeded";
        // 横向采样率声明：每个截止波长只有少数几个采样点时，峰谷幅值会被系统性低估（混叠）。
        // 已强制 cutoff > 2*step（Nyquist 下限），但 2~5 点/波长仍属欠采样风险区。
        var samplesPerCutoff = cutoff / Math.Max(actualStep, 1e-12);
        var nyquistOk = samplesPerCutoff > 2;
        var undersampledRisk = nyquistOk && samplesPerCutoff < 5;
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", window.Length),
            ("cutoff", cutoff), ("evaluationLength", evaluated), ("ra", ra), ("rq", rq), ("rz", rz),
            ("rzWholeWindow", rzWholeWindow), ("rzValidForRating", rzValidForRating), ("rmax", rmax),
            ("samplingLengths", rzValues.Count), ("withinTolerance", within), ("gateEnabled", gateEnabled),
            ("raGateEnabled", maxRa > 0), ("rzGateEnabled", maxRz > 0),
            ("evaluationStartIndex", windowStart), ("evaluationEndIndex", windowEnd - 1),
            ("evaluationStartU", u[windowStart]), ("evaluationEndU", u[windowEnd - 1]),
            ("availableStartU", u[start]), ("evaluationStartTruncated", evaluationStartTruncated),
            ("actualSampleStep", actualStep), ("maxObservedInputGap", inputGap), ("endEffect", endEffect),
            ("kernelTruncated", kernelTruncated), ("unit", unit), ("measurementKind", calibrated ? "calibratedPhysical" : "pixelReadOnly"),
            ("calibrationScale", calibrationScale), ("calibrationSource", calibrated ? "parameter" : "pixel-default"),
            ("cutoffSource", cutoffSource), ("cutoffDerivationInput", cutoffDerivationInput),
            ("cutoffPhysical", calibrated ? cutoff * calibrationScale : null),
            ("evaluationLengthPhysical", calibrated ? evaluated * calibrationScale : null),
            ("samplesPerCutoff", samplesPerCutoff), ("nyquistOk", nyquistOk),
            ("nyquistDefinition", "cutoff must exceed 2 sample intervals; >=5 recommended for reliable amplitude"),
            ("undersampledRisk", undersampledRisk),
            ("amplitudeBiasRisk", undersampledRisk ? "Ra/Rz may be underestimated" : "none-declared"));
        var roughnessOutputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(window.Length),
                ["evaluationLength"] = VisionValue.Double(evaluated), ["cutoff"] = VisionValue.Double(cutoff),
                ["ra"] = VisionValue.Double(ra), ["rq"] = VisionValue.Double(rq), ["rz"] = VisionValue.Double(rz),
                ["rp"] = VisionValue.Double(rp), ["rv"] = VisionValue.Double(rv), ["rmax"] = VisionValue.Double(rmax),
                ["zeroCrossings"] = VisionValue.Integer(crossings), ["withinTolerance"] = VisionValue.Boolean(within),
                ["rzWholeWindow"] = VisionValue.Double(rzWholeWindow), ["rzValidForRating"] = VisionValue.Boolean(rzValidForRating),
                ["reason"] = VisionValue.String(reason),
                ["evaluationStartIndex"] = VisionValue.Integer(windowStart), ["evaluationEndIndex"] = VisionValue.Integer(windowEnd - 1),
                ["evaluationStartU"] = VisionValue.Double(u[windowStart]), ["evaluationEndU"] = VisionValue.Double(u[windowEnd - 1]),
                ["availableStartU"] = VisionValue.Double(u[start]),
                ["evaluationStartRequestedPx"] = VisionValue.Double(evaluationStartPx),
                ["evaluationStartTruncated"] = VisionValue.Boolean(evaluationStartTruncated),
                ["evaluationSpanRequested"] = VisionValue.Double(requestedLength),
                ["actualSampleStep"] = VisionValue.Double(actualStep), ["maxObservedInputGap"] = VisionValue.Double(inputGap),
                ["rzSamplingLengths"] = VisionValue.Integer(rzValues.Count), ["kernelTruncated"] = VisionValue.Boolean(kernelTruncated),
                ["gateEnabled"] = VisionValue.Boolean(gateEnabled), ["unit"] = VisionValue.String(unit),
                ["samplesPerCutoff"] = VisionValue.Double(samplesPerCutoff), ["nyquistOk"] = VisionValue.Boolean(nyquistOk),
                ["undersampledRisk"] = VisionValue.Boolean(undersampledRisk),
                ["measurementKind"] = VisionValue.String(calibrated ? "calibratedPhysical" : "pixelReadOnly"),
                ["calibrationScale"] = VisionValue.Double(calibrationScale), ["cutoffSource"] = VisionValue.String(cutoffSource),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
        if (calibrated)
        {
            roughnessOutputs["raPhysical"] = VisionValue.Double(ra * calibrationScale);
            roughnessOutputs["rqPhysical"] = VisionValue.Double(rq * calibrationScale);
            roughnessOutputs["rzPhysical"] = VisionValue.Double(rz * calibrationScale);
            roughnessOutputs["rpPhysical"] = VisionValue.Double(rp * calibrationScale);
            roughnessOutputs["rvPhysical"] = VisionValue.Double(rv * calibrationScale);
            roughnessOutputs["rmaxPhysical"] = VisionValue.Double(rmax * calibrationScale);
            roughnessOutputs["cutoffPhysical"] = VisionValue.Double(cutoff * calibrationScale);
            roughnessOutputs["evaluationLengthPhysical"] = VisionValue.Double(evaluated * calibrationScale);
        }
        return ValueTask.FromResult(new NodeExecutorResult(roughnessOutputs,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["ra"] = ra, ["rq"] = rq, ["rz"] = rz, ["rp"] = rp, ["rv"] = rv, ["rmax"] = rmax,
                ["rzWholeWindow"] = rzWholeWindow, ["rzValidForRating"] = rzValidForRating,
                ["reason"] = reason, ["maxRa"] = maxRa, ["maxRz"] = maxRz,
                ["evaluationStartIndex"] = windowStart, ["evaluationEndIndex"] = windowEnd - 1,
                ["evaluationStartU"] = u[windowStart], ["evaluationEndU"] = u[windowEnd - 1],
                ["availableStartU"] = u[start], ["evaluationStartRequestedPx"] = evaluationStartPx,
                ["evaluationStartTruncated"] = evaluationStartTruncated, ["evaluationSpanRequested"] = requestedLength,
                ["cutoff"] = cutoff, ["evaluationLength"] = evaluated, ["sampleCount"] = window.Length,
                ["actualSampleStep"] = actualStep, ["maxObservedInputGap"] = inputGap, ["endEffect"] = endEffect,
                ["rzSamplingLengths"] = rzValues.Count, ["kernelTruncated"] = kernelTruncated,
                ["gateEnabled"] = gateEnabled, ["measurementKind"] = calibrated ? "calibratedPhysical" : "pixelReadOnly",
                ["zeroCrossings"] = crossings, ["withinTolerance"] = within, ["maxRa"] = maxRa,
                ["samplesPerCutoff"] = samplesPerCutoff, ["nyquistOk"] = nyquistOk,
                ["undersampledRisk"] = undersampledRisk,
                ["unit"] = unit, ["calibrationScale"] = calibrationScale, ["cutoffSource"] = cutoffSource,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));
    }
}

public sealed class ContourDistanceNode : IVisionNodeExecutor
{
    public string Type => "measure.contourDistance";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var mode = node.GetString("mode", "gap").ToLowerInvariant();
        if (mode is not ("gap" or "deviation")) throw new InvalidOperationException($"measure.contourDistance mode '{mode}' is not supported (gap | deviation).");
        var step = node.GetDouble("sampleStep", 2);
        if (!double.IsFinite(step) || step is <= 0 or > 10000) throw new InvalidOperationException("measure.contourDistance sampleStep must be within 0.01..10000 px.");
        var budget = node.GetInt("maxSamples", 1500);
        if (budget is < 2 or > 4000) throw new InvalidOperationException("measure.contourDistance maxSamples must be within 2..4000.");
        var limit = node.GetDouble("limit", 0);
        if (!double.IsFinite(limit) || limit < 0) throw new InvalidOperationException("measure.contourDistance limit must be finite and >= 0 (0 disables the gate).");
        var closed = node.GetBool("closed", true);
        var direction = node.GetString("direction", "aToB").Trim().ToLowerInvariant();
        if (direction is not ("atob" or "btoa" or "symmetric"))
            throw new InvalidOperationException("measure.contourDistance direction must be aToB, bToA or symmetric.");

        var a = ProfileMath.SelectContour(context, node, closed);
        var b = ProfileMath.SelectContour(context, node, closed, "referenceContours", "referenceIndex");
        if (a.Length < 2 || b.Length < 2)
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "insufficient-points", nodeType: Type));

        var timer = Stopwatch.StartNew();
        var sa = ProfileMath.Resample(a, closed, step, budget);
        var sb = ProfileMath.Resample(b, closed, step, budget);
        var forward = Sweep(sa, b);
        // 单向模式不承担反向全量扫描；symmetric/bToA 才需要。
        var backward = direction == "atob" ? new SweepResult(0, 0, 0, default!, default!) : Sweep(sb, a);
        var targetSegments = closed ? b.Length : b.Length - 1;
        var reverseSegments = closed ? a.Length : a.Length - 1;
        var segmentComparisons = (long)sa.Length * targetSegments
            + (direction == "atob" ? 0 : (long)sb.Length * reverseSegments);

        var directedAToB = forward.Max;
        var directedBToA = backward.Max;
        var symmetricDistance = Math.Max(directedAToB, directedBToA);
        var symmetricGap = Math.Min(forward.Min, backward.Min);
        var reported = direction switch
        {
            "btoa" => mode == "gap" ? backward.Min : backward.Max,
            "symmetric" => mode == "gap" ? symmetricGap : symmetricDistance,
            _ => mode == "gap" ? forward.Min : forward.Max
        };
        var reportedMinimum = direction == "btoa" ? backward.Min : direction == "symmetric" ? symmetricGap : forward.Min;
        var reportedMaximum = direction == "btoa" ? backward.Max : direction == "symmetric" ? symmetricDistance : forward.Max;
        var reportedMean = direction == "btoa" ? backward.Mean : direction == "symmetric" ? (forward.Mean + backward.Mean) / 2 : forward.Mean;
        var closest = direction == "btoa" ? backward
            : direction == "symmetric" ? (forward.Min <= backward.Min ? forward : backward)
            : forward;
        var farthest = direction == "btoa" ? backward
            : direction == "symmetric" ? (forward.Max >= backward.Max ? forward : backward)
            : forward;

        // A source sample is at most half a grid step from any omitted source point.
        var minSamplingErrorBoundPx = step / 2;
        var maxSamplingErrorBoundPx = step;
        // 采样可能漏掉峰/窄间隙：阈值附近必须按保守上界评价，或明确要求加密复测。
        var conservativeDistance = reported + maxSamplingErrorBoundPx;
        var gateEnabled = limit > 0;
        var denseResampleRequired = gateEnabled && reported <= limit && conservativeDistance > limit;
        var within = gateEnabled && conservativeDistance <= limit;
        var reason = !gateEnabled ? "tolerance-disabled"
            : reported > limit ? "distance-exceeded"
            : denseResampleRequired ? "dense-resample-required"
            : "ok";
        timer.Stop();
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true),
            ("sampleCount", sa.Length + sb.Length), ("mode", mode), ("direction", direction),
            ("conservativeDistance", conservativeDistance), ("gateEnabled", gateEnabled),
            ("denseResampleRequired", denseResampleRequired), ("reason", reason),
            ("segmentComparisons", segmentComparisons), ("elapsedMs", timer.Elapsed.TotalMilliseconds),
            ("directedAToB", directedAToB), ("directedBToA", directedBToA),
            ("symmetricDistance", symmetricDistance), ("symmetricGap", symmetricGap),
            ("minDistance", reportedMinimum), ("maxDistance", reportedMaximum), ("meanDistance", reportedMean),
            ("withinTolerance", within),
            ("minSamplingErrorBoundPx", minSamplingErrorBoundPx), ("maxSamplingErrorBoundPx", maxSamplingErrorBoundPx),
            ("closestReferenceSegmentIndex", closest.Closest.TargetSegment), ("closestProjectionT", closest.Closest.ProjectionT),
            ("closestArcLengthA", closest.Closest.SourceArcLength), ("closestArcLengthB", closest.Closest.TargetArcLength),
            ("farthestDistance", farthest.Farthest.Distance), ("farthestReferenceSegmentIndex", farthest.Farthest.TargetSegment),
            ("farthestProjectionT", farthest.Farthest.ProjectionT),
            ("distanceDefinition", "source-samples-to-reference-segment-projection"));
        var outputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(sa.Length + sb.Length),
                ["distance"] = VisionValue.Double(reported), ["minDistance"] = VisionValue.Double(reportedMinimum),
                ["maxDistance"] = VisionValue.Double(reportedMaximum), ["meanDistance"] = VisionValue.Double(reportedMean),
                ["direction"] = VisionValue.String(direction),
                ["directedAToB"] = VisionValue.Double(directedAToB), ["directedBToA"] = VisionValue.Double(directedBToA),
                ["symmetricDistance"] = VisionValue.Double(symmetricDistance), ["symmetricGap"] = VisionValue.Double(symmetricGap),
                ["closestPointA"] = VisionValue.Point(closest.Closest.SourcePoint), ["closestPointB"] = VisionValue.Point(closest.Closest.Projection),
                ["closestReferenceSegmentIndex"] = VisionValue.Integer(closest.Closest.TargetSegment),
                ["closestProjectionT"] = VisionValue.Double(closest.Closest.ProjectionT),
                ["closestArcLengthA"] = VisionValue.Double(closest.Closest.SourceArcLength),
                ["closestArcLengthB"] = VisionValue.Double(closest.Closest.TargetArcLength),
                ["farthestPointA"] = VisionValue.Point(farthest.Farthest.SourcePoint),
                ["farthestPointB"] = VisionValue.Point(farthest.Farthest.Projection),
                ["farthestDistance"] = VisionValue.Double(farthest.Farthest.Distance),
                ["farthestReferenceSegmentIndex"] = VisionValue.Integer(farthest.Farthest.TargetSegment),
                ["farthestProjectionT"] = VisionValue.Double(farthest.Farthest.ProjectionT),
                ["farthestArcLengthA"] = VisionValue.Double(farthest.Farthest.SourceArcLength),
                ["farthestArcLengthB"] = VisionValue.Double(farthest.Farthest.TargetArcLength),
                ["minSamplingErrorBoundPx"] = VisionValue.Double(minSamplingErrorBoundPx),
                ["maxSamplingErrorBoundPx"] = VisionValue.Double(maxSamplingErrorBoundPx),
                ["conservativeDistance"] = VisionValue.Double(conservativeDistance),
                ["denseResampleRequired"] = VisionValue.Boolean(denseResampleRequired),
                ["reason"] = VisionValue.String(reason),
                ["segmentComparisons"] = VisionValue.Integer(segmentComparisons),
                ["withinTolerance"] = VisionValue.Boolean(within), ["diagnostics"] = VisionValue.String(diagnostics)
            };
        return ValueTask.FromResult(new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["distance"] = reported, ["minDistance"] = reportedMinimum, ["maxDistance"] = reportedMaximum,
                ["meanDistance"] = reportedMean, ["mode"] = mode, ["direction"] = direction,
                ["directedAToB"] = directedAToB, ["directedBToA"] = directedBToA,
                ["symmetricDistance"] = symmetricDistance, ["symmetricGap"] = symmetricGap,
                ["sampleCount"] = sa.Length + sb.Length,
                ["farthestDistance"] = farthest.Farthest.Distance,
                ["conservativeDistance"] = conservativeDistance, ["denseResampleRequired"] = denseResampleRequired,
                ["segmentComparisons"] = segmentComparisons, ["reason"] = reason,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["withinTolerance"] = within, ["limit"] = limit, ["unit"] = "px",
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            },
            [ToleranceGeometry.Segment("closest-gap", new VisionLine2D(closest.Closest.SourcePoint, closest.Closest.Projection), $"{reportedMinimum:0.###}"),
             ToleranceGeometry.Segment("farthest-gap", new VisionLine2D(farthest.Farthest.SourcePoint, farthest.Farthest.Projection), $"max {farthest.Farthest.Distance:0.###}")]));

        SweepResult Sweep(VisionPoint2D[] source, VisionPoint2D[] target)
        {
            var segments = closed ? target.Length : target.Length - 1;
            var targetCumulative = new double[target.Length + 1];
            for (var index = 0; index < segments; index++)
            {
                var start = target[index]; var end = target[(index + 1) % target.Length];
                targetCumulative[index + 1] = targetCumulative[index]
                    + MeasurementMath.Hypot(end.X - start.X, end.Y - start.Y);
            }
            var sourceCumulative = new double[source.Length];
            for (var index = 1; index < source.Length; index++)
                sourceCumulative[index] = sourceCumulative[index - 1]
                    + MeasurementMath.Hypot(source[index].X - source[index - 1].X, source[index].Y - source[index - 1].Y);
            var minimum = double.MaxValue; var maximum = 0.0; var total = 0.0;
            SweepHit? closestHit = null; SweepHit? farthestHit = null;
            // Distance is sample-to-segment projection, never sample-to-sample. Only the source
            // sampling introduces an approximation; the target retains every segment.
            for (var sourceIndex = 0; sourceIndex < source.Length; sourceIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var p = source[sourceIndex];
                var direct = double.MaxValue; VisionPoint2D best = default;
                var bestSegment = -1; var bestT = 0d;
                for (var j = 0; j < segments; j++)
                {
                    var q = target[j]; var end = target[(j + 1) % target.Length];
                    var ex = end.X - q.X; var ey = end.Y - q.Y;
                    var length2 = ex * ex + ey * ey;
                    var t = length2 > 0 ? Math.Clamp(((p.X - q.X) * ex + (p.Y - q.Y) * ey) / length2, 0, 1) : 0;
                    var projection = new VisionPoint2D(q.X + t * ex, q.Y + t * ey);
                    var distance = MeasurementMath.Hypot(p.X - projection.X, p.Y - projection.Y);
                    if (distance < direct) { direct = distance; best = projection; bestSegment = j; bestT = t; }
                }
                var targetArcLength = targetCumulative[bestSegment]
                    + bestT * (targetCumulative[bestSegment + 1] - targetCumulative[bestSegment]);
                var hit = new SweepHit(direct, sourceIndex, bestSegment, bestT, p, best, sourceCumulative[sourceIndex], targetArcLength);
                if (direct < minimum) { minimum = direct; closestHit = hit; }
                if (direct > maximum) { maximum = direct; farthestHit = hit; }
                total += direct;
            }
            return new SweepResult(minimum, maximum, total / source.Length, closestHit!, farthestHit!);
        }
    }

    private sealed record SweepHit(double Distance, int SourceIndex, int TargetSegment, double ProjectionT,
        VisionPoint2D SourcePoint, VisionPoint2D Projection, double SourceArcLength, double TargetArcLength);

    private sealed record SweepResult(double Min, double Max, double Mean, SweepHit Closest, SweepHit Farthest);
}

