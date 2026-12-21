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
        var targetPointCount = node.GetInt("targetPointCount", 64);
        var orientationMode = node.GetString("orientationMode", "preserve").Trim().ToLowerInvariant();
        if (orientationMode is not ("preserve" or "canonical" or "cw" or "ccw"))
            throw new InvalidOperationException("contour.toPoints orientationMode must be preserve, canonical, cw or ccw.");

        var points = ProfileMath.SelectContour(context, node, closed);
        var sourceContours = context.Require<IReadOnlyList<VisionContour>>("contours");
        var sourceIndex = node.GetInt("index", 0);
        var selectedContour = sourceIndex >= 0 && sourceIndex < sourceContours.Count ? sourceContours[sourceIndex] : null;
        var sourceClosed = selectedContour?.Closed ?? false;
        var contourId = selectedContour?.ContourId ?? $"contour-{sourceIndex}";
        var isHole = selectedContour?.IsHole ?? false;
        var coordinateFrame = string.IsNullOrWhiteSpace(selectedContour?.CoordinateFrame) ? "image" : selectedContour!.CoordinateFrame!;
        var unit = string.IsNullOrWhiteSpace(selectedContour?.Unit) ? "px" : selectedContour!.Unit;
        var sourcePrecision = string.IsNullOrWhiteSpace(selectedContour?.PixelOrSubpixel) ? ContourPrecision.Pixel : selectedContour!.PixelOrSubpixel;

        if (points.Length < 2)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));

        var currentOrientation = ContourCanonicalizer.ComputeOrientation(points, closed, isOrdered: true, coordinateFrame);
        if (closed && orientationMode != "preserve" && currentOrientation != ContourOrientation.None)
        {
            var desired = orientationMode == "canonical"
                ? ContourCanonicalizer.ExpectedOrientation(closed, isHole)
                : orientationMode;
            if (currentOrientation != desired)
            {
                points = points.Reverse().ToArray();
                currentOrientation = desired;
            }
        }

        var length = Perimeter(points, closed);
        var lowerMode = mode.Trim().ToLowerInvariant();
        if (lowerMode == "bycount" && (targetPointCount < 2 || targetPointCount > budget))
            throw new InvalidOperationException($"contour.toPoints targetPointCount={targetPointCount} must be within 2..maxPoints({budget}).");

        var estimatedCount = lowerMode switch
        {
            "everypoint" => points.Length + (closed ? 1 : 0),
            "uniform" => (int)Math.Ceiling(points.Length / (double)Math.Max(1, (int)Math.Ceiling(points.Length / (double)budget))),
            "bycount" => targetPointCount,
            "arclength" => (int)Math.Max(2, Math.Ceiling(length / step) + (closed ? 0 : 1)),
            _ => throw new InvalidOperationException($"contour.toPoints resample mode '{mode}' is not supported (arcLength | byCount | uniform | everyPoint).")
        };
        if (!double.IsFinite(estimatedCount) || estimatedCount < 2 || estimatedCount > budget)
        {
            var suggestedStep = lowerMode == "arclength" ? length / Math.Max(1, budget - (closed ? 0 : 1)) : 0;
            throw new InvalidOperationException($"contour.toPoints stage=pre-sample-budget: estimatedCount={estimatedCount}, maxPoints={budget}, length={length:0.###}, sampleStep={step}, suggestedStep={suggestedStep:0.###}. No points were emitted.");
        }

        double stepUsed;
        var stepRule = "requested";
        var indexStride = 0;
        int[]? sourceIndices = null;
        VisionPoint2D[] samples;
        switch (lowerMode)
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
            case "bycount":
                if (length <= 1e-12)
                    throw new InvalidOperationException("contour.toPoints byCount requires positive contour length.");
                var countStep = length / Math.Max(1, closed ? targetPointCount : targetPointCount - 1);
                samples = ResampleExactCount(points, closed, targetPointCount, length);
                stepUsed = countStep;
                stepRule = "target-point-count";
                break;
            case "arclength":
                samples = ProfileMath.Resample(points, closed, step, budget);
                length = Perimeter(points, closed);
                // 长度不能整除请求步长时，实际间距由样本数反算：closed=length/L，open=length/(L-1)。
                stepUsed = length / Math.Max(1, closed ? samples.Length : samples.Length - 1);
                stepRule = "actual-uniform-spacing";
                break;
            default:
                throw new InvalidOperationException($"contour.toPoints resample mode '{mode}' is not supported (arcLength | byCount | uniform | everyPoint).");
        }

        var arcLengths = ComputeArcLengths(samples);
        var curvatures = ComputeCurvatures(samples, closed);
        var effectivePrecision = (lowerMode is "arclength" or "bycount") ? ContourPrecision.Subpixel : sourcePrecision;
        var sourceIndicesJson = sourceIndices is null ? null : System.Text.Json.JsonSerializer.Serialize(sourceIndices);
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("pointCount", samples.Length),
            ("length", length), ("arcLength", length), ("stepUsed", stepUsed), ("samplingSpacing", stepUsed),
            ("stepRule", stepRule), ("requestedStep", step), ("indexStride", indexStride),
            ("sourceIndexMapped", sourceIndices is not null), ("resample", mode), ("resamplingMode", mode),
            ("orientationMode", orientationMode), ("orientation", currentOrientation),
            ("contourId", contourId), ("isHole", isHole), ("coordinateFrame", coordinateFrame), ("unit", unit),
            ("pixelOrSubpixel", effectivePrecision),
            ("closed", closed), ("sourceClosed", sourceClosed),
            ("closurePolicy", "closed appends first point only for everyPoint; arcLength/byCount exclude duplicate endpoint"),
            ("includesClosingEndpoint", closed && lowerMode == "everypoint"), ("estimatedCount", estimatedCount), ("maxPoints", budget));
        var outputsByMode = new Dictionary<string, VisionValue>
        {
            ["pointList"] = VisionValue.PointList(samples),
            ["found"] = VisionValue.Boolean(true),
            ["pointCount"] = VisionValue.Integer(samples.Length),
            ["length"] = VisionValue.Double(length),
            ["arcLength"] = VisionValue.Double(length),
            ["stepUsed"] = VisionValue.Double(stepUsed),
            ["resamplingMode"] = VisionValue.String(mode),
            ["samplingSpacing"] = VisionValue.Double(stepUsed),
            ["arcLengths"] = VisionValue.NumberList(arcLengths),
            ["curvatures"] = VisionValue.NumberList(curvatures),
            ["contourId"] = VisionValue.String(contourId),
            ["isHole"] = VisionValue.Boolean(isHole),
            ["coordinateFrame"] = VisionValue.String(coordinateFrame),
            ["unit"] = VisionValue.String(unit),
            ["pixelOrSubpixel"] = VisionValue.String(effectivePrecision),
            ["orientation"] = VisionValue.String(currentOrientation),
            ["sourceClosed"] = VisionValue.Boolean(sourceClosed),
            ["closurePolicy"] = VisionValue.String("explicit closed parameter overrides source; everyPoint repeats first point, arcLength/byCount do not"),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (sourceIndicesJson is not null) outputsByMode["sourceIndicesJson"] = VisionValue.String(sourceIndicesJson);
        return ValueTask.FromResult(new NodeExecutorResult(
            outputsByMode,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["pointCount"] = samples.Length, ["length"] = length, ["arcLength"] = length,
                ["stepUsed"] = stepUsed, ["samplingSpacing"] = stepUsed, ["resamplingMode"] = mode,
                ["stepRule"] = stepRule, ["indexStride"] = indexStride, ["sourceIndicesJson"] = sourceIndicesJson,
                ["resample"] = mode, ["closed"] = closed, ["contourId"] = contourId, ["isHole"] = isHole,
                ["coordinateFrame"] = coordinateFrame, ["unit"] = unit, ["pixelOrSubpixel"] = effectivePrecision,
                ["orientation"] = currentOrientation, ["algorithmBackend"] = "managed",
                ["diagnostics"] = diagnostics
            },
            samples.Take(400).Select((p, i) => new VisionOverlay($"profile-{i}", VisionOverlayType.Point, X: p.X, Y: p.Y)).ToArray()));
    }

    private static VisionPoint2D[] ResampleExactCount(VisionPoint2D[] points, bool closed, int targetCount, double totalLength)
    {
        var segPoints = closed ? points.Append(points[0]).ToArray() : points;
        var cumulative = new double[segPoints.Length];
        for (var i = 1; i < segPoints.Length; i++)
            cumulative[i] = cumulative[i - 1] + MeasurementMath.Hypot(segPoints[i].X - segPoints[i - 1].X, segPoints[i].Y - segPoints[i - 1].Y);

        var result = new VisionPoint2D[targetCount];
        var segIdx = 0;
        var denom = closed ? targetCount : Math.Max(1, targetCount - 1);
        for (var i = 0; i < targetCount; i++)
        {
            var s = totalLength * i / denom;
            while (segIdx + 1 < cumulative.Length - 1 && cumulative[segIdx + 1] < s)
                segIdx++;
            var segLen = cumulative[segIdx + 1] - cumulative[segIdx];
            var t = segLen > 1e-12 ? Math.Clamp((s - cumulative[segIdx]) / segLen, 0d, 1d) : 0d;
            var a = segPoints[segIdx];
            var b = segPoints[segIdx + 1];
            result[i] = new VisionPoint2D(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y));
        }
        return result;
    }

    private static double[] ComputeArcLengths(VisionPoint2D[] samples)
    {
        var arc = new double[samples.Length];
        for (var i = 1; i < samples.Length; i++)
            arc[i] = arc[i - 1] + MeasurementMath.Hypot(samples[i].X - samples[i - 1].X, samples[i].Y - samples[i - 1].Y);
        return arc;
    }

    private static double[] ComputeCurvatures(VisionPoint2D[] samples, bool closed)
    {
        var n = samples.Length;
        var curvatures = new double[n];
        if (n < 3) return curvatures;
        var ringCount = closed && n > 3 &&
                        Math.Abs(samples[0].X - samples[^1].X) < 1e-9 &&
                        Math.Abs(samples[0].Y - samples[^1].Y) < 1e-9
            ? n - 1
            : n;

        for (var i = 0; i < n; i++)
        {
            if (!closed && (i == 0 || i == n - 1))
            {
                curvatures[i] = 0d;
                continue;
            }
            var prevIdx = (i - 1 + ringCount) % ringCount;
            var curIdx = i % ringCount;
            var nextIdx = (i + 1) % ringCount;
            var p0 = samples[prevIdx];
            var p1 = samples[curIdx];
            var p2 = samples[nextIdx];
            var a = MeasurementMath.Hypot(p1.X - p0.X, p1.Y - p0.Y);
            var b = MeasurementMath.Hypot(p2.X - p1.X, p2.Y - p1.Y);
            var c = MeasurementMath.Hypot(p2.X - p0.X, p2.Y - p0.Y);
            var denom = a * b * c;
            if (denom <= 1e-12) continue;
            var twiceArea = (p1.X - p0.X) * (p2.Y - p0.Y) - (p1.Y - p0.Y) * (p2.X - p0.X);
            curvatures[i] = (2d * twiceArea) / denom;
        }
        return curvatures;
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
        var smoothingWindow = node.GetInt("smoothingWindow", 0);
        if (smoothingWindow is < 0 or > 200)
            throw new InvalidOperationException("measure.curvature smoothingWindow must be within 0..200 (0 disables smoothing).");
        var smoothingPasses = node.GetInt("smoothingPasses", 1);
        if (smoothingPasses is < 0 or > 10)
            throw new InvalidOperationException("measure.curvature smoothingPasses must be within 0..10.");
        var robustMethod = (node.GetString("robustMethod", "none") ?? "none").Trim().ToLowerInvariant();
        if (robustMethod is not ("none" or "trimmed"))
            throw new InvalidOperationException("measure.curvature robustMethod must be none or trimmed.");
        var medianWindow = node.GetInt("medianWindow", 0);
        if (medianWindow != 0 && (medianWindow < 3 || medianWindow > 99 || medianWindow % 2 == 0))
            throw new InvalidOperationException("measure.curvature medianWindow must be 0 (off) or an odd integer within 3..99.");
        var cornerProtection = node.GetBool("cornerProtection", false);
        var cornerAngleDeg = node.GetDouble("cornerAngleDeg", 45);
        if (!double.IsFinite(cornerAngleDeg) || cornerAngleDeg is < 0 or > 180)
            throw new InvalidOperationException("measure.curvature cornerAngleDeg must be finite within 0..180.");
        if (smoothingWindow > 0 && smoothingPasses == 0)
            throw new InvalidOperationException("measure.curvature smoothingPasses must be >= 1 when smoothingWindow > 0.");

        var points = ProfileMath.SelectContour(context, node, closed);
        var originalPointCount = points.Length;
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
        var cornerProtectedMask = new bool[count];
        if (cornerProtection && count >= 3)
        {
            for (var i = 0; i < count; i++)
            {
                var previousIndex = closed ? (i - 1 + count) % count : i - 1;
                var nextIndex = closed ? (i + 1) % count : i + 1;
                if (previousIndex < 0 || nextIndex >= count) continue;
                var ax = points[i].X - points[previousIndex].X;
                var ay = points[i].Y - points[previousIndex].Y;
                var bx = points[nextIndex].X - points[i].X;
                var by = points[nextIndex].Y - points[i].Y;
                var norm = Math.Sqrt((ax * ax + ay * ay) * (bx * bx + by * by));
                if (norm < 1e-12) continue;
                var cos = Math.Clamp((ax * bx + ay * by) / norm, -1, 1);
                var angle = Math.Acos(cos) * 180 / Math.PI;
                if (angle >= cornerAngleDeg) cornerProtectedMask[i] = true;
            }
        }
        var cornerProtectedCount = cornerProtectedMask.Count(flag => flag);

        var smoothingApplied = false;
        var smoothingMethod = "none";
        if (smoothingWindow > 0 && smoothingPasses > 0 && count >= 3)
        {
            smoothingMethod = "gaussian-moving-average";
            var sigma = Math.Max(1.0, smoothingWindow / 2.0);
            var weights = new double[2 * smoothingWindow + 1];
            for (var k = -smoothingWindow; k <= smoothingWindow; k++)
                weights[k + smoothingWindow] = Math.Exp(-0.5 * (k / sigma) * (k / sigma));
            var source = points;
            for (var pass = 0; pass < smoothingPasses; pass++)
            {
                var smoothed = new VisionPoint2D[count];
                for (var i = 0; i < count; i++)
                {
                    if (cornerProtectedMask[i]) { smoothed[i] = points[i]; continue; }
                    double sumX = 0, sumY = 0, weightSum = 0;
                    for (var k = -smoothingWindow; k <= smoothingWindow; k++)
                    {
                        var index = i + k;
                        if (closed) index = ((index % count) + count) % count;
                        else if (index < 0 || index >= count) continue;
                        var weight = weights[k + smoothingWindow];
                        sumX += source[index].X * weight;
                        sumY += source[index].Y * weight;
                        weightSum += weight;
                    }
                    smoothed[i] = weightSum > 0 ? new VisionPoint2D(sumX / weightSum, sumY / weightSum) : points[i];
                }
                source = smoothed;
            }
            points = source;
            smoothingApplied = true;
        }

        var radii = new double[count];
        var signedCurvatures = new double[count];
        var fitted = 0;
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
            radii[i] = double.NaN;
            signedCurvatures[i] = double.NaN;
            if (buffer.Count < 3) continue;
            var fitOk = robustMethod == "trimmed" && !(cornerProtection && cornerProtectedMask[i]) && buffer.Count >= 5
                ? TryFitCircleRobust(buffer, out var circle)
                : ProfileMath.TryFitCircle(buffer, out circle);
            if (!fitOk) continue;
            radii[i] = circle.Radius;
            var sign = LocalTurnSign(points, i, count, closed, buffer);
            signedCurvatures[i] = sign == 0 ? 0 : sign / circle.Radius;
            fitted++;
        }

        var medianFilterApplied = false;
        if (medianWindow > 0)
        {
            var half = (medianWindow - 1) / 2;
            var filteredCurvature = (double[])signedCurvatures.Clone();
            for (var i = 0; i < count; i++)
            {
                if (!double.IsFinite(signedCurvatures[i])) continue;
                var samples = new List<double>(medianWindow);
                for (var k = -half; k <= half; k++)
                {
                    var index = i + k;
                    if (closed) index = ((index % count) + count) % count;
                    else if (index < 0 || index >= count) continue;
                    if (double.IsFinite(signedCurvatures[index])) samples.Add(signedCurvatures[index]);
                }
                if (samples.Count == 0) continue;
                samples.Sort();
                var median = samples[samples.Count / 2];
                filteredCurvature[i] = median;
            }
            signedCurvatures = filteredCurvature;
            for (var i = 0; i < count; i++)
                radii[i] = double.IsFinite(signedCurvatures[i]) && Math.Abs(signedCurvatures[i]) > 1e-12
                    ? 1 / Math.Abs(signedCurvatures[i]) : double.NaN;
            medianFilterApplied = true;
        }

        var finite = radii.Select((r, i) => (r, i)).Where(v => double.IsFinite(v.r)).ToArray();
        if (finite.Length < 3)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "degenerate-curvature", nodeType: Type));

        fitted = finite.Length;
        var minEntry = finite.MinBy(v => v.r);
        var meanCurvature = finite.Average(v => 1 / v.r);
        var meanSignedCurvature = finite.Average(v => signedCurvatures[v.i]);
        var meanRadius = finite.Average(v => v.r);
        var maxRadius = finite.Max(v => v.r);
        var maxSignedCurvature = finite.Max(v => signedCurvatures[v.i]);
        var minSignedCurvature = finite.Min(v => signedCurvatures[v.i]);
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
        var spacingCount = closed ? count : count - 1;
        var spacingValues = new double[Math.Max(0, spacingCount)];
        for (var index = 0; index < spacingValues.Length; index++)
        {
            var next = (index + 1) % count;
            spacingValues[index] = MeasurementMath.Hypot(points[next].X - points[index].X, points[next].Y - points[index].Y);
        }
        var spacingMean = spacingValues.Length > 0 ? spacingValues.Average() : 0;
        var spacingMin = spacingValues.Length > 0 ? spacingValues.Min() : 0;
        var spacingMax = spacingValues.Length > 0 ? spacingValues.Max() : 0;
        var spacingStdDev = spacingValues.Length > 0
            ? Math.Sqrt(spacingValues.Average(value => (value - spacingMean) * (value - spacingMean))) : 0;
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

        var maxCurvatureIndex = minEntry.i;
        var maxCurvatureSigned = signedCurvatures[maxCurvatureIndex];
        var maxCurvatureSign = Math.Abs(maxCurvatureSigned) <= 1e-15 ? 0 : Math.Sign(maxCurvatureSigned);
        var signedConvention = "positive = clockwise turn in image coordinates (y down); signedCurvature = sign / radius";
        var curvatureCurve = finite.Select(v => new VisionPoint2D(arcLengths[v.i], signedCurvatures[v.i])).ToArray();
        var radiusCurve = finite.Select(v => new VisionPoint2D(arcLengths[v.i], v.r)).ToArray();
        var curvatureCurveJson = JsonSerializer.Serialize(Enumerable.Range(0, count).Select(index =>
        {
            var valid = double.IsFinite(radii[index]);
            var signedCurvature = valid ? signedCurvatures[index] : (double?)null;
            return new
            {
                index,
                x = Math.Round(points[index].X, 6),
                y = Math.Round(points[index].Y, 6),
                arcLength = Math.Round(arcLengths[index], 6),
                valid,
                radius = valid ? (double?)Math.Round(radii[index], 6) : null,
                signedRadius = valid ? (double?)Math.Round((signedCurvature!.Value >= 0 ? 1 : -1) * radii[index], 6) : null,
                curvature = valid ? (double?)Math.Round(1 / radii[index], 8) : null,
                signedCurvature = signedCurvature is { } signed ? (double?)Math.Round(signed, 8) : null,
                cornerProtected = cornerProtectedMask[index]
            };
        }).ToArray());

        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", count),
            ("originalPointCount", originalPointCount), ("minRadius", minEntry.r), ("minRadiusIndex", minEntry.i),
            ("meanCurvature", meanCurvature), ("meanSignedCurvature", meanSignedCurvature),
            ("maxCurvatureSigned", maxSignedCurvature), ("minCurvatureSigned", minSignedCurvature),
            ("cornerCount", corners.Count), ("cornerSuppressedCount", suppressedCorners),
            ("minCornerSpacingPx", minSpacingPx), ("neighborhoodSuppression", "arcLength"),
            ("window", window), ("cornerRadius", cornerRadius),
            ("windowMode", windowMode), ("windowLength", windowLengthPx), ("actualWindowLength", actualWindowLength),
            ("windowLengthCv", windowLengthCv), ("windowUniformityOk", windowUniformityOk), ("resampleStepPx", resampleStepPx),
            ("resamplingApplied", windowLengthPx > 0), ("requestedWindowCount", count), ("fittedWindowCount", fitted),
            ("windowLengthSampleCount", windowLengths.Count),
            ("invalidWindowCount", invalidWindowCount), ("invalidWindowRatio", invalidWindowRatio),
            ("invalidWindowIndicesJson", JsonSerializer.Serialize(invalidWindowIndices)),
            ("smoothingWindow", smoothingWindow), ("smoothingPasses", smoothingPasses),
            ("smoothingApplied", smoothingApplied), ("smoothingMethod", smoothingMethod),
            ("robustMethod", robustMethod), ("medianWindow", medianWindow), ("medianFilterApplied", medianFilterApplied),
            ("cornerProtection", cornerProtection), ("cornerAngleDeg", cornerAngleDeg), ("cornerProtectedCount", cornerProtectedCount),
            ("meanSampleSpacing", meanArcStep), ("minSampleSpacing", spacingMin), ("maxSampleSpacing", spacingMax),
            ("sampleSpacingStdDev", spacingStdDev), ("totalArcLength", totalArcLength),
            ("toleranceEnabled", toleranceEnabled), ("reason", reason),
            ("evaluationState", evaluationState), ("withinTolerance", within));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(count),
                ["originalPointCount"] = VisionValue.Integer(originalPointCount),
                ["minRadius"] = VisionValue.Double(minEntry.r), ["minRadiusPoint"] = VisionValue.Point(points[minEntry.i]),
                ["maxCurvature"] = VisionValue.Double(1 / minEntry.r), ["meanCurvature"] = VisionValue.Double(meanCurvature),
                ["meanSignedCurvature"] = VisionValue.Double(meanSignedCurvature),
                ["meanAbsoluteCurvature"] = VisionValue.Double(meanCurvature),
                ["localCurvatureMax"] = VisionValue.Double(1 / minEntry.r),
                ["localCurvatureMin"] = VisionValue.Double(finite.Min(v => 1 / v.r)),
                ["maxLocalCurvature"] = VisionValue.Double(1 / minEntry.r),
                ["maxSignedCurvature"] = VisionValue.Double(maxSignedCurvature),
                ["minSignedCurvature"] = VisionValue.Double(minSignedCurvature),
                ["maxCurvaturePoint"] = VisionValue.Point(points[maxCurvatureIndex]),
                ["maxCurvatureIndex"] = VisionValue.Integer(maxCurvatureIndex),
                ["maxCurvatureArcLength"] = VisionValue.Double(arcLengths[maxCurvatureIndex]),
                ["maxCurvatureSigned"] = VisionValue.Double(maxCurvatureSigned),
                ["maxCurvatureSign"] = VisionValue.Integer(maxCurvatureSign),
                ["signedRadiusAtMaxCurvature"] = VisionValue.Double(maxCurvatureSign < 0 ? -minEntry.r : minEntry.r),
                ["meanRadius"] = VisionValue.Double(meanRadius), ["maxRadius"] = VisionValue.Double(maxRadius),
                ["curvatureSignConvention"] = VisionValue.String(signedConvention),
                ["curvatureCurve"] = VisionValue.PointList(curvatureCurve),
                ["radiusCurve"] = VisionValue.PointList(radiusCurve),
                ["curvatureCurvePointCount"] = VisionValue.Integer(finite.Length),
                ["curvatureCurveJson"] = VisionValue.String(curvatureCurveJson),
                ["curvatureCurveDefinition"] = VisionValue.String("X=arcLength; Y=signedCurvature; radiusCurve uses Y=radius"),
                ["cornerCount"] = VisionValue.Integer(corners.Count),
                ["cornerJson"] = VisionValue.String(JsonSerializer.Serialize(corners.Select(c => new
                {
                    index = c.Index, radius = Math.Round(c.Radius, 6), x = Math.Round(c.Point.X, 6), y = Math.Round(c.Point.Y, 6),
                    arcLength = Math.Round(arcLengths[c.Index], 6),
                    salience = Math.Round(c.Salience, 6), turnSign = c.TurnSign,
                    cornerProtected = cornerProtectedMask[c.Index]
                }))),
                ["cornerSuppressedCount"] = VisionValue.Integer(suppressedCorners),
                ["minCornerSpacingPx"] = VisionValue.Double(minSpacingPx),
                ["withinTolerance"] = VisionValue.Boolean(within), ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled),
                ["windowMode"] = VisionValue.String(windowMode), ["windowLength"] = VisionValue.Double(windowLengthPx),
                ["actualWindowLength"] = VisionValue.Double(actualWindowLength), ["windowLengthCv"] = VisionValue.Double(windowLengthCv),
                ["windowUniformityOk"] = VisionValue.Boolean(windowUniformityOk),
                ["fittingWindow"] = VisionValue.Integer(window),
                ["requestedWindowCount"] = VisionValue.Integer(count), ["fittedWindowCount"] = VisionValue.Integer(fitted),
                ["invalidWindowCount"] = VisionValue.Integer(invalidWindowCount),
                ["invalidWindowRatio"] = VisionValue.Double(invalidWindowRatio),
                ["invalidWindowIndicesJson"] = VisionValue.String(JsonSerializer.Serialize(invalidWindowIndices)),
                ["resampleStepPx"] = VisionValue.Double(resampleStepPx),
                ["resamplingApplied"] = VisionValue.Boolean(windowLengthPx > 0),
                ["meanSampleSpacing"] = VisionValue.Double(meanArcStep),
                ["minSampleSpacing"] = VisionValue.Double(spacingMin),
                ["maxSampleSpacing"] = VisionValue.Double(spacingMax),
                ["sampleSpacingStdDev"] = VisionValue.Double(spacingStdDev),
                ["totalArcLength"] = VisionValue.Double(totalArcLength),
                ["smoothingWindow"] = VisionValue.Integer(smoothingWindow),
                ["smoothingPasses"] = VisionValue.Integer(smoothingPasses),
                ["smoothingApplied"] = VisionValue.Boolean(smoothingApplied),
                ["smoothingMethod"] = VisionValue.String(smoothingMethod),
                ["robustMethod"] = VisionValue.String(robustMethod),
                ["medianWindow"] = VisionValue.Integer(medianWindow),
                ["medianFilterApplied"] = VisionValue.Boolean(medianFilterApplied),
                ["cornerProtection"] = VisionValue.Boolean(cornerProtection),
                ["cornerAngleDeg"] = VisionValue.Double(cornerAngleDeg),
                ["cornerProtectedCount"] = VisionValue.Integer(cornerProtectedCount),
                ["reason"] = VisionValue.String(reason),
                ["evaluationState"] = VisionValue.String(evaluationState), ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["minRadius"] = minEntry.r, ["maxCurvature"] = 1 / minEntry.r,
                ["meanCurvature"] = meanCurvature, ["meanSignedCurvature"] = meanSignedCurvature,
                ["maxCurvatureSigned"] = maxSignedCurvature, ["minSignedCurvature"] = minSignedCurvature,
                ["maxCurvaturePoint"] = points[maxCurvatureIndex], ["maxCurvatureIndex"] = maxCurvatureIndex,
                ["maxCurvatureSign"] = maxCurvatureSign, ["meanRadius"] = meanRadius, ["maxRadius"] = maxRadius,
                ["cornerCount"] = corners.Count,
                ["cornerSuppressedCount"] = suppressedCorners, ["minCornerSpacingPx"] = minSpacingPx, ["sampleCount"] = count,
                ["originalPointCount"] = originalPointCount,
                ["windowMode"] = windowMode, ["windowLength"] = windowLengthPx, ["actualWindowLength"] = actualWindowLength,
                ["windowLengthCv"] = windowLengthCv, ["windowUniformityOk"] = windowUniformityOk,
                ["resampleStepPx"] = resampleStepPx, ["resamplingApplied"] = windowLengthPx > 0,
                ["meanSampleSpacing"] = meanArcStep, ["minSampleSpacing"] = spacingMin,
                ["maxSampleSpacing"] = spacingMax, ["sampleSpacingStdDev"] = spacingStdDev,
                ["smoothingWindow"] = smoothingWindow, ["smoothingPasses"] = smoothingPasses,
                ["smoothingApplied"] = smoothingApplied, ["smoothingMethod"] = smoothingMethod,
                ["robustMethod"] = robustMethod, ["medianWindow"] = medianWindow,
                ["medianFilterApplied"] = medianFilterApplied, ["cornerProtection"] = cornerProtection,
                ["cornerAngleDeg"] = cornerAngleDeg, ["cornerProtectedCount"] = cornerProtectedCount,
                ["withinTolerance"] = within, ["toleranceEnabled"] = toleranceEnabled,
                ["evaluationState"] = evaluationState, ["unit"] = "px", ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            },
            corners.Select((c, i) => new VisionOverlay($"corner-{i}", VisionOverlayType.Point, X: c.Point.X, Y: c.Point.Y,
                Label: $"R{c.Radius:0.###}")).ToArray()));
    }

    private static int LocalTurnSign(
        VisionPoint2D[] points, int index, int count, bool closed, List<VisionPoint2D> buffer)
    {
        var previousIndex = closed ? (index - 1 + count) % count : index - 1;
        var nextIndex = closed ? (index + 1) % count : index + 1;
        if (previousIndex >= 0 && nextIndex < count)
        {
            var ax = points[index].X - points[previousIndex].X;
            var ay = points[index].Y - points[previousIndex].Y;
            var bx = points[nextIndex].X - points[index].X;
            var by = points[nextIndex].Y - points[index].Y;
            var cross = ax * by - ay * bx;
            if (Math.Abs(cross) > 1e-12) return Math.Sign(cross);
        }
        if (buffer.Count >= 3)
        {
            var left = buffer[0]; var middle = buffer[buffer.Count / 2]; var right = buffer[^1];
            var cross = (middle.X - left.X) * (right.Y - middle.Y) - (middle.Y - left.Y) * (right.X - middle.X);
            if (Math.Abs(cross) > 1e-12) return Math.Sign(cross);
        }
        return 0;
    }

    private static bool TryFitCircleRobust(List<VisionPoint2D> buffer, out VisionCircle circle)
    {
        if (!ProfileMath.TryFitCircle(buffer, out var initial))
        {
            circle = default;
            return false;
        }
        circle = initial;
        if (buffer.Count < 5) return true;
        var residuals = buffer.Select(point => Math.Abs(MeasurementMath.Hypot(point.X - initial.X, point.Y - initial.Y) - initial.Radius)).ToArray();
        var dropCount = Math.Max(1, buffer.Count / 5);
        var keepCount = buffer.Count - dropCount;
        if (keepCount < 3) return true;
        var keepIndices = Enumerable.Range(0, buffer.Count).OrderByDescending(i => residuals[i]).ThenBy(i => i).Skip(dropCount).ToArray();
        var trimmed = keepIndices.OrderBy(i => i).Select(i => buffer[i]).ToList();
        if (ProfileMath.TryFitCircle(trimmed, out var refined)) circle = refined;
        return true;
    }
}

