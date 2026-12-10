using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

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
