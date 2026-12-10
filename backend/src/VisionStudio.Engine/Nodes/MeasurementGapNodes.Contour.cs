using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Algorithms;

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
