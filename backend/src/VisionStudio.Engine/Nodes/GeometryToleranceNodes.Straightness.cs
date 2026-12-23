using System.Text.Json;
using JLVisionLib;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class StraightnessNode : IVisionNodeExecutor
{
    public string Type => "measure.straightness";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var maxDeviation = node.GetDouble("maxDeviation", 0);
        if (!double.IsFinite(maxDeviation) || maxDeviation < 0)
            throw new InvalidOperationException("measure.straightness maxDeviation must be finite and >= 0 (0 disables the tolerance).");
        var evaluationMode = node.GetString("evaluationMode", "leastSquares").Trim().ToLowerInvariant();
        if (evaluationMode is not ("leastsquares" or "minimumzone"))
            throw new InvalidOperationException("measure.straightness evaluationMode must be leastSquares or minimumZone.");
        var singleEdgeDeclared = node.GetBool("singleEdgeDeclared", false);
        var points = ToleranceGeometry.Select(context, node);
        if (points.Distinct().Count() < 3) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));
        var line = JLVisionPointFitting.Line(points); var fit = ToleranceGeometry.Line(line);
        var errors = points.Select(p => (p.X - line.Start.X) * -fit.Y + (p.Y - line.Start.Y) * fit.X).ToArray();
        var lsDeviation = errors.Max() - errors.Min();
        var rms = Math.Sqrt(errors.Average(v => v * v)); var maxAbs = errors.Max(Math.Abs);
        var length = MeasurementMath.Hypot(line.End.X - line.Start.X, line.End.Y - line.Start.Y);
        if (length < 1e-12) throw new InvalidOperationException("measure.straightness fitted line is degenerate.");
        var angleDeg = Math.Atan2(line.End.Y - line.Start.Y, line.End.X - line.Start.X) * 180 / Math.PI;

        // 最小二乘峰峰值不是最小包容带：误差方向/弯曲形态不同会让 LS 结果偏大。
        var maxZoneEvaluations = node.GetInt("maxZoneEvaluations", 4_000_000);
        if (maxZoneEvaluations is < 1000 or > 500_000_000)
            throw new InvalidOperationException("measure.straightness maxZoneEvaluations must be within 1000..500000000.");
        var minimumZoneDeviation = MinimumZoneWidth(points, cancellationToken, maxZoneEvaluations, out var zoneEvaluations);

        // 闭合粗带或两条边同时进点集时，LS 会给出数值稳定但物理错误的“直线度”。
        var spacing = 0d;
        var pathLength = 0d;
        for (var index = 1; index < points.Length; index++)
        {
            var step = MeasurementMath.Hypot(points[index].X - points[index - 1].X, points[index].Y - points[index - 1].Y);
            spacing += step;
            pathLength += step;
        }
        spacing = points.Length > 1 ? spacing / (points.Length - 1) : 0;
        var closureGap = MeasurementMath.Hypot(points[0].X - points[^1].X, points[0].Y - points[^1].Y);
        // 闭合必须相对整条路径长度判断；一条直线点集的首尾距离等于直线长度，不能被误判为闭合。
        var closedInput = points.Length >= 4 && closureGap <= Math.Max(2 * spacing, 0.05 * pathLength) + 1e-9;

        // 有符号残差的双峰性：两组点分居拟合线两侧，且各自占比可观，即疑似量到了粗带的两条边。
        var positive = errors.Where(value => value > 0).ToArray();
        var negative = errors.Where(value => value < 0).ToArray();
        var doubleEdgeSeparation = positive.Length > 0 && negative.Length > 0 ? positive.Min() - negative.Max() : 0;
        // 锯齿状采样（逐点交替在拟合线两侧）是单条轮廓的高频噪声，不是粗带的两条边：
        // 用符号翻转率把“长行程两侧”与“逐点交替”分开。
        var signChanges = 0;
        for (var index = 1; index < errors.Length; index++)
            if (Math.Sign(errors[index]) != Math.Sign(errors[index - 1])) signChanges++;
        var alternationRatio = errors.Length > 1 ? signChanges / (double)(errors.Length - 1) : 0;
        var suspectedDoubleEdge = points.Length >= 6
                                  && lsDeviation > 1e-6 * length
                                  && alternationRatio <= 0.2
                                  && positive.Length >= Math.Max(3, points.Length / 5)
                                  && negative.Length >= Math.Max(3, points.Length / 5)
                                  && doubleEdgeSeparation > 0.6 * lsDeviation;
        if ((closedInput || suspectedDoubleEdge) && !singleEdgeDeclared)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "suspected-closed-or-double-edge", new()
            {
                ["closureGap"] = VisionValue.Double(closureGap),
                ["closedInput"] = VisionValue.Boolean(closedInput),
                ["suspectedDoubleEdge"] = VisionValue.Boolean(suspectedDoubleEdge)
            }, nodeType: Type));

        var deviation = evaluationMode == "minimumzone" ? minimumZoneDeviation : lsDeviation;
        var within = maxDeviation <= 0 || deviation <= maxDeviation;
        var relativeDeviation = length > 1e-12 ? deviation / length : 0;
        var peakPositive = errors.Max();
        var peakNegative = errors.Min();
        // 极值索引让现场能回到原始轮廓定位最大偏离点；符号保留偏离方向。
        var peakPositiveIndex = Array.IndexOf(errors, peakPositive);
        var peakNegativeIndex = Array.IndexOf(errors, peakNegative);
        cancellationToken.ThrowIfCancellationRequested();
        var diag = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", points.Length),
            ("fitMethod", evaluationMode == "minimumzone" ? "minimumZone" : "leastSquares"),
            ("deviation", deviation), ("lsDeviation", lsDeviation), ("minimumZoneDeviation", minimumZoneDeviation),
            ("rms", rms), ("maxAbsError", maxAbs),
            ("relativeDeviation", relativeDeviation), ("peakPositive", peakPositive), ("peakNegative", peakNegative),
            ("peakPositiveIndex", peakPositiveIndex), ("peakNegativeIndex", peakNegativeIndex),
            ("length", length), ("angleDeg", angleDeg), ("closureGap", closureGap), ("closedInput", closedInput),
            ("suspectedDoubleEdge", suspectedDoubleEdge), ("singleEdgeDeclared", singleEdgeDeclared),
            ("residualAlternationRatio", alternationRatio),
            ("maxDeviation", maxDeviation), ("withinTolerance", within),
            ("zoneEvaluations", zoneEvaluations), ("maxZoneEvaluations", maxZoneEvaluations));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(points.Length), ["line"] = VisionValue.Line(line),
            ["fitMethod"] = VisionValue.String(evaluationMode == "minimumzone" ? "minimumZone" : "leastSquares"),
            ["deviation"] = VisionValue.Double(deviation), ["lsDeviation"] = VisionValue.Double(lsDeviation),
            ["minimumZoneDeviation"] = VisionValue.Double(minimumZoneDeviation),
            ["rms"] = VisionValue.Double(rms), ["maxAbsError"] = VisionValue.Double(maxAbs),
            ["maxPositiveError"] = VisionValue.Double(peakPositive), ["maxNegativeError"] = VisionValue.Double(peakNegative),
            ["maxPositiveIndex"] = VisionValue.Integer(peakPositiveIndex), ["maxNegativeIndex"] = VisionValue.Integer(peakNegativeIndex),
            ["relativeDeviation"] = VisionValue.Double(relativeDeviation),
            ["length"] = VisionValue.Double(length), ["angleDeg"] = VisionValue.Double(angleDeg),
            ["closureGap"] = VisionValue.Double(closureGap), ["closedInput"] = VisionValue.Boolean(closedInput),
            ["suspectedDoubleEdge"] = VisionValue.Boolean(suspectedDoubleEdge),
            ["zoneEvaluations"] = VisionValue.Integer(zoneEvaluations),
            ["withinTolerance"] = VisionValue.Boolean(within), ["diagnostics"] = VisionValue.String(diag)
        },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["deviation"] = deviation, ["lsDeviation"] = lsDeviation,
                ["minimumZoneDeviation"] = minimumZoneDeviation, ["rms"] = rms, ["maxAbsError"] = maxAbs,
                ["relativeDeviation"] = relativeDeviation, ["peakPositive"] = peakPositive, ["peakNegative"] = peakNegative,
                ["peakPositiveIndex"] = peakPositiveIndex, ["peakNegativeIndex"] = peakNegativeIndex,
                ["length"] = length, ["angleDeg"] = angleDeg, ["sampleCount"] = points.Length,
                ["fitMethod"] = evaluationMode == "minimumzone" ? "minimumZone" : "leastSquares",
                ["closureGap"] = closureGap, ["closedInput"] = closedInput,
                ["suspectedDoubleEdge"] = suspectedDoubleEdge, ["singleEdgeDeclared"] = singleEdgeDeclared,
                ["withinTolerance"] = within, ["maxDeviation"] = maxDeviation, ["unit"] = "px",
                ["algorithmBackend"] = "jlvision", ["diagnostics"] = diag
            }, BuildResidualOverlays(points, errors, line, fit.X, fit.Y)));
    }

    /// <summary>拟合线 + 每条残差从实测点指向垂足；正残差红、负残差蓝，方向可直接复核。</summary>
    private static List<VisionOverlay> BuildResidualOverlays(
        VisionPoint2D[] points, double[] errors, VisionLine2D line, double ux, double uy)
    {
        var overlays = new List<VisionOverlay> { ToleranceGeometry.Segment("straightness-fit", line) };
        var stride = Math.Max(1, points.Length / 200);
        for (var index = 0; index < points.Length; index += stride)
        {
            var point = points[index];
            var along = (point.X - line.Start.X) * ux + (point.Y - line.Start.Y) * uy;
            overlays.Add(new VisionOverlay(
                $"straightness-residual-{index}", VisionOverlayType.Line,
                X: point.X, Y: point.Y, X2: line.Start.X + along * ux, Y2: line.Start.Y + along * uy,
                Stroke: errors[index] >= 0 ? "#f5222d" : "#1677ff", StrokeWidth: 1));
        }
        return overlays;
    }

    /// <summary>最小包容带宽度：最优方向必与凸包某条边平行，逐边投影取最小宽度。带工作量预算与取消。</summary>
    private static double MinimumZoneWidth(VisionPoint2D[] points, CancellationToken cancellationToken,
        int maxEvaluations, out long evaluations)
    {
        var hull = ConvexHull(points);
        if (hull.Count < 3) { evaluations = 0; return 0; }
        var estimated = (long)hull.Count * points.Length;
        if (estimated > maxEvaluations)
            throw new InvalidOperationException(
                $"measure.straightness stage=zone-evaluation-budget: hullPointCount={hull.Count}, pointCount={points.Length}, evaluations={estimated}, maxZoneEvaluations={maxEvaluations}. Thin the contour or raise the budget.");
        // 大坐标先去原点：投影只依赖相对位置，避免 point.X*dy 的大乘积丢精度。
        var origin = points[0];
        evaluations = 0;
        var best = double.MaxValue;
        for (var index = 0; index < hull.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var a = hull[index];
            var b = hull[(index + 1) % hull.Count];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var norm = MeasurementMath.Hypot(dx, dy);
            if (norm < 1e-12) continue;
            // 边方向的法向 (dy, -dx) 上投影，宽度即 max-min。
            var minimum = double.MaxValue;
            var maximum = double.MinValue;
            for (var pointIndex = 0; pointIndex < points.Length; pointIndex++)
            {
                if ((pointIndex & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                var point = points[pointIndex];
                var projection = ((point.X - origin.X) * dy - (point.Y - origin.Y) * dx) / norm;
                if (projection < minimum) minimum = projection;
                if (projection > maximum) maximum = projection;
                evaluations++;
            }
            best = Math.Min(best, maximum - minimum);
        }
        if (!double.IsFinite(best))
            throw new InvalidOperationException("measure.straightness minimum-zone width is non-finite; check coordinate magnitude.");
        return best;
    }

    private static List<VisionPoint2D> ConvexHull(VisionPoint2D[] points)
    {
        var ordered = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (ordered.Length < 3) return [.. ordered];
        var hull = new List<VisionPoint2D>();
        static double Cross(VisionPoint2D o, VisionPoint2D a, VisionPoint2D b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        foreach (var point in ordered)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }
        var lowerCount = hull.Count + 1;
        for (var index = ordered.Length - 2; index >= 0; index--)
        {
            var point = ordered[index];
            while (hull.Count >= lowerCount && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }
        hull.RemoveAt(hull.Count - 1);
        return hull;
    }
}

internal static class LineOrientationQuality
{
    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, string type, bool perpendicular, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var a = ToleranceGeometry.Line(context, "a"); var b = ToleranceGeometry.Line(context, "b");
        var dotSigned = Math.Clamp(a.X * b.X + a.Y * b.Y, -1, 1); var crossSigned = Math.Clamp(a.X * b.Y - a.Y * b.X, -1, 1);
        // rawAngleDeg 保留 A→B 的有向角（-180..180]；signedAngleError 折叠到 (-90, 90]，
        // 让 +θ 与 -θ、90° 与 -90° 可以区分，同时 angleError 保持无向供公差判定。
        var rawAngle = Math.Atan2(crossSigned, dotSigned) * 180 / Math.PI;
        var signedError = WrapHalfTurn(perpendicular ? rawAngle - 90 : rawAngle);
        // measuredAngleDeg 保持两线无向夹角 [0,90]；angleError 才是相对 0°/90° 的偏差。
        var angle = Math.Atan2(Math.Abs(crossSigned), Math.Abs(dotSigned)) * 180 / Math.PI;
        var error = Math.Abs(signedError);
        // 评价长度与 B 的表示范围解耦：改变 B 端点不应改变角度误差，只改变显式评价长度下的漂移量。
        var configuredEvaluationLength = node.GetDouble("evaluationLength", 0);
        if (!double.IsFinite(configuredEvaluationLength) || configuredEvaluationLength < 0)
            throw new InvalidOperationException($"{type} evaluationLength must be finite and >= 0 (0 uses the measured B length).");
        var evaluationLength = configuredEvaluationLength > 0 ? configuredEvaluationLength : b.Length;
        var deviation = evaluationLength * (perpendicular ? Math.Abs(dotSigned) : Math.Abs(crossSigned));
        if (!double.IsFinite(rawAngle) || !double.IsFinite(signedError) || !double.IsFinite(error) || !double.IsFinite(deviation)) throw new InvalidOperationException($"{type} produced non-finite output.");
        var limit = node.GetDouble("maxAngleErrorDeg", 0);
        if (!double.IsFinite(limit) || limit < 0 || limit > 90)
            throw new InvalidOperationException($"{type} maxAngleErrorDeg must be in [0, 90].");
        // 0 不再等同于“关闭”：用 toleranceEnabled 显式区分“没设公差”和“零公差”。
        var toleranceEnabled = node.GetBool("toleranceEnabled", limit > 0);
        var within = !toleranceEnabled || Math.Abs(error) <= limit + 1e-12;
        // orientationDeviation 是 B 端点相对 A 方向的漂移量，随 B 长度线性变化；
        // zoneWidth 只是同一漂移在“评价长度 = B 全长”口径下的写法，绝不是含形状误差的 GD&T 公差带。
        var orientationDeviation = deviation;
        var zoneWidth = orientationDeviation;
        // 未显式给出评价长度时沿用旧口径名称，显式长度才宣称按评价长度计算。
        var zoneWidthBasis = configuredEvaluationLength > 0 ? "evaluationLength*sin(angleError)" : "endpointSpread";
        var diag = CoordinateValidation.Diagnostics(type, ("measuredAngleDeg", angle), ("angleErrorDeg", error),
            ("rawAngleDeg", rawAngle), ("signedAngleError", signedError),
            ("orientationDeviation", orientationDeviation), ("deviation", deviation), ("evaluationLength", evaluationLength),
            ("evaluationLengthSource", configuredEvaluationLength > 0 ? "parameter" : "measured-b"),
            ("datumPlane", "line-a"), ("evaluationPlane", "line-b"), ("coordinateFrame", "image"),
            ("zoneWidth", zoneWidth), ("zoneWidthBasis", zoneWidthBasis), ("measuredLength", b.Length),
            ("maxAngleErrorDeg", limit), ("toleranceEnabled", toleranceEnabled), ("withinTolerance", within),
            ("perpendicular", perpendicular));
        return new(new Dictionary<string, VisionValue>
            {
                ["angleError"] = VisionValue.Double(error), ["rawAngleDeg"] = VisionValue.Double(rawAngle),
                ["signedAngleError"] = VisionValue.Double(signedError), ["deviation"] = VisionValue.Double(deviation),
                ["orientationDeviation"] = VisionValue.Double(orientationDeviation),
                ["evaluationLength"] = VisionValue.Double(evaluationLength),
                ["evaluationLengthSource"] = VisionValue.String(configuredEvaluationLength > 0 ? "parameter" : "measured-b"),
                ["datumPlane"] = VisionValue.String("line-a"), ["evaluationPlane"] = VisionValue.String("line-b"),
                ["coordinateFrame"] = VisionValue.String("image"),
                ["zoneWidth"] = VisionValue.Double(zoneWidth),
                ["zoneWidthBasis"] = VisionValue.String(zoneWidthBasis),
                ["measuredLength"] = VisionValue.Double(b.Length), ["measuredAngleDeg"] = VisionValue.Double(angle),
                ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled),
                ["withinTolerance"] = VisionValue.Boolean(within), ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["angleError"] = error, ["rawAngleDeg"] = rawAngle, ["signedAngleError"] = signedError,
                ["deviation"] = deviation, ["orientationDeviation"] = orientationDeviation,
                ["evaluationLength"] = evaluationLength,
                ["evaluationLengthSource"] = configuredEvaluationLength > 0 ? "parameter" : "measured-b",
                ["datumPlane"] = "line-a", ["evaluationPlane"] = "line-b", ["coordinateFrame"] = "image",
                ["zoneWidth"] = zoneWidth, ["zoneWidthBasis"] = zoneWidthBasis,
                ["measuredLength"] = b.Length, ["unit"] = "px", ["angleUnit"] = "deg", ["toleranceEnabled"] = toleranceEnabled,
                ["withinTolerance"] = within, ["diagnostics"] = diag
            }, [ToleranceGeometry.Segment("datum-a", a.Line, "A"), ToleranceGeometry.Segment("measured-b", b.Line, "B")]);
    }

    /// <summary>把角度折叠到 (-90, 90]，保留偏离方向但消除直线的 180° 极性歧义。</summary>
    private static double WrapHalfTurn(double degrees)
    {
        var wrapped = degrees % 180;
        if (wrapped > 90) wrapped -= 180;
        else if (wrapped <= -90) wrapped += 180;
        return wrapped;
    }
}
public sealed class ParallelismNode : IVisionNodeExecutor
{
    public string Type => "measure.parallelism";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        // parallel / perpendicular 共用同一套角度误差计算：差别只在参考角是 0° 还是 90°。
        var mode = (node.GetString("mode", "parallel") ?? "parallel").Trim().ToLowerInvariant();
        if (mode is not ("parallel" or "perpendicular"))
            throw new InvalidOperationException("measure.parallelism mode must be parallel or perpendicular.");
        var limit = node.GetDouble("maxAngleErrorDeg", 0);
        if (!double.IsFinite(limit) || limit < 0 || limit > 90)
            throw new InvalidOperationException("measure.parallelism maxAngleErrorDeg must be finite in [0, 90].");
        _ = context.Require<VisionLine2D>("a");
        _ = context.Require<VisionLine2D>("b");
        var result = LineOrientationQuality.Execute(context, node, Type, mode == "perpendicular", cancellationToken);
        if (!result.Outputs.ContainsKey("diagnostics"))
            throw new InvalidOperationException("measure.parallelism diagnostics missing.");
        return ValueTask.FromResult(result);
    }
}

public sealed class ContourDeviationNode : IVisionNodeExecutor
{
    public string Type => "measure.contourDeviation";
    // 明细契约 v2：索引/方向/弧长/实际步长/无符号与有符号距离/参考线段号，单条记录为固定小对象。
    private sealed record DistanceSample(int Index, string Direction, VisionPoint2D Point, double ArcLength,
        double SamplingStep, double Distance, double? SignedDistance, int ReferenceSegmentIndex);
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var closed = node.GetBool("closed", true); var symmetric = node.GetBool("symmetric", true); var step = node.GetDouble("sampleStep", 2); var budget = node.GetInt("maxSamples", 2000);
        var maxDeviation = node.GetDouble("maxDeviation", 0);
        var maxPairEvaluations = node.GetInt("maxPairEvaluations", 50_000_000);
        if (!double.IsFinite(step) || step is < .01 or > 10000 || budget is < 2 or > 10000) throw new InvalidOperationException("Deviation step must be 0.01..10000 px and sample budget 2..10000 per direction.");
        if (!double.IsFinite(maxDeviation) || maxDeviation < 0) throw new InvalidOperationException("measure.contourDeviation maxDeviation must be finite and >= 0 (0 disables the tolerance).");
        if (maxPairEvaluations is < 1 or > 2_000_000_000) throw new InvalidOperationException("measure.contourDeviation maxPairEvaluations must be within 1..2000000000.");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var remainingComparisons = (long)maxPairEvaluations;
        var signedComparisonCount = 0L;
        var phaseComparisonCount = 0L;
        var signedDistanceDegraded = false;
        var phaseCheckSkipped = false;
        var points = ToleranceGeometry.Select(context, node, closed: closed); var reference = ToleranceGeometry.Select(context, node, "referenceContours", "referenceIndex", closed);
        if (points.Distinct().Count() < 2 || reference.Distinct().Count() < 2)
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "insufficient-points",
                new()
                {
                    ["samplesJson"] = VisionValue.String("[]"),
                    // 即使采样失败，明细契约版本与有符号距离能力也必须可读，避免下游按端口存在性分支时漂移。
                    ["samplesJsonSchemaVersion"] = VisionValue.Integer(2),
                    ["signedDistanceAvailable"] = VisionValue.Boolean(false),
                    ["withinTolerance"] = VisionValue.Boolean(false)
                }, nodeType: Type));
        var samples = new List<DistanceSample>();
        var primaryQuery = Resample(points, closed, step, budget, cancellationToken, out var primaryStep);
        double reverseStep = 0;
        var reverseQuery = symmetric ? Resample(reference, closed, step, budget, cancellationToken, out reverseStep) : [];
        var forward = Distances(primaryQuery, reference, "current-to-reference", primaryStep);
        var reverse = symmetric ? Distances(reverseQuery, points, "reference-to-current", reverseStep) : [];
        var all = forward.Concat(reverse).ToArray(); var maximum = all.Max(); var mean = all.Average(); var rms = Math.Sqrt(all.Average(v => v * v));

        // 采样误差上界：两点之间可能漏掉的峰不会超过半个采样间距。
        var maxAdjacentSampleDistance = 0d;
        for (var index = 1; index < primaryQuery.Length; index++)
            maxAdjacentSampleDistance = Math.Max(maxAdjacentSampleDistance,
                MeasurementMath.Hypot(primaryQuery[index].X - primaryQuery[index - 1].X, primaryQuery[index].Y - primaryQuery[index - 1].Y));
        if (closed && primaryQuery.Length > 1)
            maxAdjacentSampleDistance = Math.Max(maxAdjacentSampleDistance,
                MeasurementMath.Hypot(primaryQuery[0].X - primaryQuery[^1].X, primaryQuery[0].Y - primaryQuery[^1].Y));
        var samplingErrorBoundPx = maxAdjacentSampleDistance / 2;
        var deviationUpperBoundPx = maximum + samplingErrorBoundPx;
        var gateEnabled = maxDeviation > 0;
        var denseResampleRequired = gateEnabled && maximum <= maxDeviation && deviationUpperBoundPx > maxDeviation;
        var within = gateEnabled && maximum <= maxDeviation && !denseResampleRequired;
        var reason = !gateEnabled ? "tolerance-disabled"
            : maximum > maxDeviation ? "deviation-exceeded"
            : denseResampleRequired ? "dense-resample-required"
            : "ok";

        // 闭合轮廓的起点会改变重采样相位：多起点极差就是相位敏感性，过大时只能用于筛查。
        // 每次相位复测都是一次 query×reference 全比较，必须在预算内执行；超预算时明确降级。
        var phaseStartCount = closed ? 3 : 1;
        var phaseMaxima = new double[phaseStartCount];
        phaseMaxima[0] = maximum;
        for (var start = 1; start < phaseStartCount; start++)
        {
            var phasePairs = (long)primaryQuery.Length * reference.Length;
            if (phasePairs > remainingComparisons)
            {
                phaseCheckSkipped = true;
                break;
            }
            remainingComparisons -= phasePairs;
            phaseComparisonCount += phasePairs;
            var rotated = Rotate(points, points.Length * start / phaseStartCount);
            var rotatedQuery = Resample(rotated, closed, step, budget, cancellationToken, out _);
            phaseMaxima[start] = Distances(rotatedQuery, reference, "phase-start", primaryStep, record: false).Max();
        }
        var phaseDeviationSpreadPx = phaseMaxima.Max() - phaseMaxima.Min();
        var screeningOnly = closed && phaseDeviationSpreadPx > Math.Max(0.1 * maximum, 1e-9);
        if (screeningOnly)
        {
            // 相位敏感结果只能用于筛查，不能作为公差放行依据。
            within = false;
            reason = "screening-only-phase-sensitive";
        }
        else if (phaseCheckSkipped && gateEnabled)
        {
            // 相位复测未完成时不能宣称结果与起点无关；放行判定直接降级。
            within = false;
            reason = "phase-check-skipped-budget";
        }

        var sampleRecords = samples.Select(sample => new
        {
            schemaVersion = 2,
            index = sample.Index,
            direction = sample.Direction,
            x = Math.Round(sample.Point.X, 6),
            y = Math.Round(sample.Point.Y, 6),
            arcLength = Math.Round(sample.ArcLength, 6),
            samplingStep = Math.Round(sample.SamplingStep, 6),
            distance = Math.Round(sample.Distance, 6),
            signedDistance = sample.SignedDistance is { } signed ? Math.Round(signed, 6) : (double?)null,
            referenceSegmentIndex = sample.ReferenceSegmentIndex
        }).ToArray();
        var signedDistanceAvailable = samples.All(sample => sample.SignedDistance is not null);
        var outputs = new Dictionary<string, VisionValue> { ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(all.Length),
            ["samplesJson"] = VisionValue.String(JsonSerializer.Serialize(sampleRecords)),
            ["samplesJsonSchemaVersion"] = VisionValue.Integer(2), ["signedDistanceAvailable"] = VisionValue.Boolean(signedDistanceAvailable),
            ["deviation"] = VisionValue.Double(maximum), ["mean"] = VisionValue.Double(mean), ["rms"] = VisionValue.Double(rms), ["forwardMax"] = VisionValue.Double(forward.Max()) };
        if (symmetric) outputs["reverseMax"] = VisionValue.Double(reverse.Max());
        outputs["withinTolerance"] = VisionValue.Boolean(within);
        outputs["samplingErrorBoundPx"] = VisionValue.Double(samplingErrorBoundPx);
        outputs["deviationUpperBoundPx"] = VisionValue.Double(deviationUpperBoundPx);
        outputs["denseResampleRequired"] = VisionValue.Boolean(denseResampleRequired);
        outputs["maxAdjacentSampleDistancePx"] = VisionValue.Double(maxAdjacentSampleDistance);
        outputs["phaseStartCount"] = VisionValue.Integer(phaseStartCount);
        outputs["phaseDeviationSpreadPx"] = VisionValue.Double(phaseDeviationSpreadPx);
        outputs["screeningOnly"] = VisionValue.Boolean(screeningOnly);
        outputs["reason"] = VisionValue.String(reason);
        timer.Stop();
        outputs["comparisonBudget"] = VisionValue.Integer(maxPairEvaluations);
        outputs["comparisonsUsed"] = VisionValue.Integer((int)Math.Min(int.MaxValue, signedComparisonCount + phaseComparisonCount));
        outputs["signedComparisonCount"] = VisionValue.Integer((int)Math.Min(int.MaxValue, signedComparisonCount));
        outputs["phaseComparisonCount"] = VisionValue.Integer((int)Math.Min(int.MaxValue, phaseComparisonCount));
        outputs["signedDistanceDegraded"] = VisionValue.Boolean(signedDistanceDegraded);
        outputs["phaseCheckSkipped"] = VisionValue.Boolean(phaseCheckSkipped);
        outputs["elapsedMs"] = VisionValue.Double(timer.Elapsed.TotalMilliseconds);
        var degradationReason = signedDistanceDegraded && phaseCheckSkipped ? "signed-and-phase-budget-exceeded"
            : signedDistanceDegraded ? "signed-distance-budget-exceeded"
            : phaseCheckSkipped ? "phase-check-budget-exceeded"
            : "none";
        outputs["degradationReason"] = VisionValue.String(degradationReason);
        var diag = CoordinateValidation.Diagnostics(Type, ("found", true), ("deviation", maximum), ("mean", mean), ("maxDeviation", maxDeviation), ("withinTolerance", within), ("rms", rms),
            ("sampleCount", all.Length), ("symmetric", symmetric), ("sampleStep", step),
            ("samplesJsonSchemaVersion", 2), ("signedDistanceAvailable", signedDistanceAvailable),
            ("samplingErrorBoundPx", samplingErrorBoundPx), ("deviationUpperBoundPx", deviationUpperBoundPx),
            ("maxAdjacentSampleDistancePx", maxAdjacentSampleDistance), ("denseResampleRequired", denseResampleRequired),
            ("phaseStartCount", phaseStartCount), ("phaseDeviationSpreadPx", phaseDeviationSpreadPx),
            ("screeningOnly", screeningOnly), ("reason", reason),
            ("comparisonBudget", maxPairEvaluations),
            ("comparisonsUsed", signedComparisonCount + phaseComparisonCount),
            ("signedComparisonCount", signedComparisonCount), ("phaseComparisonCount", phaseComparisonCount),
            ("signedDistanceDegraded", signedDistanceDegraded), ("phaseCheckSkipped", phaseCheckSkipped),
            ("degradationReason", degradationReason), ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        outputs["diagnostics"] = VisionValue.String(diag);
        return ValueTask.FromResult(new NodeExecutorResult(outputs, new Dictionary<string, object?> { ["found"] = true, ["deviation"] = maximum, ["mean"] = mean, ["rms"] = rms, ["sampleCount"] = all.Length, ["symmetric"] = symmetric, ["sampleStep"] = step, ["maxDeviation"] = maxDeviation, ["withinTolerance"] = within,
            ["samplingErrorBoundPx"] = samplingErrorBoundPx, ["deviationUpperBoundPx"] = deviationUpperBoundPx,
            ["denseResampleRequired"] = denseResampleRequired, ["phaseDeviationSpreadPx"] = phaseDeviationSpreadPx,
            ["screeningOnly"] = screeningOnly, ["reason"] = reason,
            ["comparisonBudget"] = maxPairEvaluations,
            ["comparisonsUsed"] = signedComparisonCount + phaseComparisonCount,
            ["signedDistanceDegraded"] = signedDistanceDegraded, ["phaseCheckSkipped"] = phaseCheckSkipped,
            ["degradationReason"] = degradationReason, ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["samplesJsonSchemaVersion"] = 2, ["signedDistanceAvailable"] = signedDistanceAvailable,
            ["unit"] = "px", ["algorithmBackend"] = "jlvision", ["diagnostics"] = diag },
            samples.OrderByDescending(s => s.Distance).Take(200).Select((s, i) => new VisionOverlay($"deviation-{i}", VisionOverlayType.Point, X: s.Point.X, Y: s.Point.Y, Label: $"{s.Distance:0.###}")).ToArray()));

        double[] Distances(VisionPoint2D[] query, VisionPoint2D[] target, string direction, double samplingStep, bool record = true)
        {
            using var queryCurve = ToleranceGeometryJl.Curve(query, false); using var targetCurve = ToleranceGeometryJl.Curve(target, closed);
            using var distances = queryCurve.DistanceContoursXld(targetCurve, "point_to_segment"); using var attribute = distances.GetContourAttribXld("distance");
            if (attribute.Length != query.Length) throw new InvalidOperationException("JLVision contour distance sample count mismatch.");
            // 有符号距离/线段号需要额外的最近段搜索；超过剩余比较预算时降级为仅无符号并显式标记。
            var pairs = (long)query.Length * target.Length;
            var signedAvailable = record && pairs <= remainingComparisons;
            if (signedAvailable)
            {
                remainingComparisons -= pairs;
                signedComparisonCount += pairs;
            }
            else if (record) signedDistanceDegraded = true;
            var values = new double[query.Length];
            for (var i = 0; i < values.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested(); values[i] = attribute[i].D;
                if (!double.IsFinite(values[i]) || values[i] < 0) throw new InvalidOperationException("JLVision produced invalid contour distances.");
                if (!record) continue;
                double? signed = null; var segmentIndex = -1;
                if (signedAvailable)
                {
                    var nearest = NearestSignedDistance(query[i], target, closed);
                    signed = nearest.SignedDistance;
                    segmentIndex = nearest.SegmentIndex;
                }
                samples.Add(new(i, direction, query[i], i * samplingStep, samplingStep, values[i], signed, segmentIndex));
            }
            return values;
        }
    }

    private static VisionPoint2D[] Rotate(VisionPoint2D[] source, int offset)
    {
        if (source.Length == 0) return source;
        offset = ((offset % source.Length) + source.Length) % source.Length;
        if (offset == 0) return source;
        var result = new VisionPoint2D[source.Length];
        for (var index = 0; index < source.Length; index++) result[index] = source[(index + offset) % source.Length];
        return result;
    }
    private static VisionPoint2D[] Resample(VisionPoint2D[] points, bool closed, double step, int budget, CancellationToken token,
        out double actualStep)
    {
        var path = closed ? points.Append(points[0]).ToArray() : points;
        var cumulative = new double[path.Length];
        for (var i = 1; i < path.Length; i++) cumulative[i] = cumulative[i - 1] + MeasurementMath.Hypot(path[i].X - path[i - 1].X, path[i].Y - path[i - 1].Y);
        var length = cumulative[^1];
        if (!double.IsFinite(length) || length <= 1e-12)
            throw new InvalidOperationException("measure.contourDeviation requires a non-degenerate polyline (non-zero length).");
        var intervals = Math.Max(1, Math.Ceiling(length / step)); var count = Math.Max(2, intervals + (closed ? 0 : 1));
        if (count > budget) throw new InvalidOperationException($"Contour deviation sample budget exceeded ({budget}); increase sampleStep or budget.");
        actualStep = length / (closed ? count : count - 1);
        var result = new VisionPoint2D[(int)count]; var segment = 1;
        for (var i = 0; i < result.Length; i++)
        {
            token.ThrowIfCancellationRequested(); var distance = length * i / (closed ? result.Length : result.Length - 1);
            while (segment < path.Length - 1 && cumulative[segment] < distance) segment++;
            var segmentLength = cumulative[segment] - cumulative[segment - 1];
            var fraction = segmentLength > 1e-12 ? (distance - cumulative[segment - 1]) / segmentLength : 0;
            result[i] = new(path[segment - 1].X + fraction * (path[segment].X - path[segment - 1].X), path[segment - 1].Y + fraction * (path[segment].Y - path[segment - 1].Y));
        }
        return result;
    }

    /// <summary>最近参考线段的投影参数与有符号距离；符号按参考方向（左正右负）定义。</summary>
    private static (double SignedDistance, int SegmentIndex) NearestSignedDistance(
        VisionPoint2D point, VisionPoint2D[] target, bool closedTarget)
    {
        var count = target.Length;
        var segments = closedTarget ? count : count - 1;
        var bestDistance = double.MaxValue;
        var bestSigned = 0d;
        var bestSegment = -1;
        for (var index = 0; index < segments; index++)
        {
            var start = target[index];
            var end = target[(index + 1) % count];
            var ex = end.X - start.X;
            var ey = end.Y - start.Y;
            var lengthSquared = ex * ex + ey * ey;
            var t = lengthSquared > 1e-18
                ? Math.Clamp(((point.X - start.X) * ex + (point.Y - start.Y) * ey) / lengthSquared, 0, 1)
                : 0d;
            var qx = start.X + t * ex;
            var qy = start.Y + t * ey;
            var distance = MeasurementMath.Hypot(point.X - qx, point.Y - qy);
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            bestSegment = index;
            var cross = (point.X - start.X) * ey - (point.Y - start.Y) * ex;
            bestSigned = cross switch
            {
                > 1e-12 => distance,
                < -1e-12 => -distance,
                _ => 0d
            };
        }
        return (bestSigned, bestSegment);
    }
}
