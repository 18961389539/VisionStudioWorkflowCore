using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 最佳拟合对齐与固定半径拟合的算法核心（2026-10-28）。
/// 两者都是纯 managed 二维闭式解：不迭代随机初值、不依赖 SVD，同样输入必得同样输出，
/// 这是计量节点能被复现的前提。
/// </summary>

public sealed class BestFitAlignNode : IVisionNodeExecutor
{
    public string Type => "measure.bestFitAlign";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var measuredRaw = context.Require<IReadOnlyList<VisionPoint2D>>("measured");
        var referenceRaw = context.Require<IReadOnlyList<VisionPoint2D>>("reference");
        BestFitMath.ValidatePoints(measuredRaw, Type, "measured");
        BestFitMath.ValidatePoints(referenceRaw, Type, "reference");

        var fitMode = (node.GetString("fitMode", "rigid") ?? "rigid").Trim().ToLowerInvariant();
        if (fitMode is not ("rigid" or "similarity"))
            throw new InvalidOperationException("measure.bestFitAlign fitMode must be rigid or similarity.");
        var allowScale = fitMode == "similarity";

        // 相似拟合能解尺度，但“残差小”不能掩盖尺寸件被缩放：必须能独立给尺度公差/区间。
        var scaleTolerance = node.GetDouble("scaleTolerance", 0);
        var minScale = node.GetDouble("minScale", 0);
        var maxScale = node.GetDouble("maxScale", 0);
        if (!double.IsFinite(scaleTolerance) || scaleTolerance < 0 || scaleTolerance > 1 ||
            !double.IsFinite(minScale) || minScale < 0 || minScale > 1000 ||
            !double.IsFinite(maxScale) || maxScale < 0 || maxScale > 1000 ||
            (maxScale > 0 && minScale > maxScale))
            throw new InvalidOperationException(
                "measure.bestFitAlign scaleTolerance must be 0..1 and minScale/maxScale must satisfy 0 <= minScale <= maxScale (0 disables).");

        var trim = node.GetDouble("trimFraction", 0.1);
        if (!double.IsFinite(trim) || trim is < 0 or > 0.45)
            throw new InvalidOperationException("measure.bestFitAlign trimFraction must be within 0..0.45.");

        var maxIterations = node.GetInt("maxIterations", 40);
        if (maxIterations is < 1 or > 200)
            throw new InvalidOperationException("measure.bestFitAlign maxIterations must be within 1..200.");

        var tolerance = node.GetDouble("tolerancePx", 0.0001);
        if (!double.IsFinite(tolerance) || tolerance is <= 0 or > 10)
            throw new InvalidOperationException("measure.bestFitAlign tolerancePx must be within (0, 10].");

        var maxPoints = node.GetInt("maxPoints", 600);
        if (maxPoints is < 60 or > 1500)
            throw new InvalidOperationException("measure.bestFitAlign maxPoints must be within 60..1500.");

        var initialRotation = node.GetDouble("initialRotationDeg", 0);
        if (!double.IsFinite(initialRotation) || initialRotation is < -180 or > 180)
            throw new InvalidOperationException("measure.bestFitAlign initialRotationDeg must be within -180..180.");

        var closed = node.GetBool("closedReference", true);
        var autoRotation = node.GetBool("autoInitialRotation", true);
        // 残差门与双向评估：单向距离对"实测缺特征"天然不敏感，必须反向再查一遍。
        var maxRmsError = node.GetDouble("maxRmsError", 0);
        var maxMeanError = node.GetDouble("maxMeanError", 0);
        var maxPointError = node.GetDouble("maxPointError", 0);
        if (!double.IsFinite(maxRmsError) || maxRmsError < 0 || !double.IsFinite(maxMeanError) || maxMeanError < 0
            || !double.IsFinite(maxPointError) || maxPointError < 0)
            throw new InvalidOperationException("measure.bestFitAlign maxRmsError/maxMeanError/maxPointError must be finite and >= 0 (0 disables).");
        var residualGateEnabled = maxRmsError > 0 || maxMeanError > 0 || maxPointError > 0;
        var maxNearestEvaluations = node.GetDouble("maxNearestEvaluations", 50_000_000);
        if (!double.IsFinite(maxNearestEvaluations) || maxNearestEvaluations is < 1000 or > 2_000_000_000)
            throw new InvalidOperationException("measure.bestFitAlign maxNearestEvaluations must be within 1000..2000000000.");
        var timeBudgetMs = node.GetDouble("timeBudgetMs", 0);
        if (!double.IsFinite(timeBudgetMs) || timeBudgetMs is < 0 or > 600_000)
            throw new InvalidOperationException("measure.bestFitAlign timeBudgetMs must be within 0..600000 (0 disables).");

        if (measuredRaw.Count < 3 || referenceRaw.Count < 3)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(
                $"best-fit needs at least 3 points on both sides (measured={measuredRaw.Count}, reference={referenceRaw.Count})",
                measuredRaw.Count, referenceRaw.Count, timer));
        }

        var (measured, measuredIndices) = BestFitMath.ThinByArcLength(measuredRaw, maxPoints, closed);
        // 参考轮廓与实测轮廓使用相同密度：不同密度会让最近段对应在相邻弦之间跳动，ICP 无法收敛。
        var (reference, _) = BestFitMath.ThinByArcLength(referenceRaw, maxPoints, closed);

        // 初值：质心对齐 + 可选整圈粗搜，然后跑 trimmed ICP 精修。
        var sourceCentre = BestFitMath.Centroid(measured);
        var targetCentre = BestFitMath.Centroid(reference);
        var start = BestFitMath.StartTransform(sourceCentre, targetCentre, initialRotation);
        if (autoRotation)
            start = BestFitMath.BestStart(measured, reference, closed, sourceCentre, targetCentre, start);

        var (current, iterations, converged) = BestFitMath.Refine(
            measured, reference, closed, start, maxIterations, trim, tolerance, allowScale, cancellationToken);

        // 最终残差用全部采样点（含被剪掉的），才能如实反映毛刺。
        var residualSquares = 0d;
        var residualSum = 0d;
        var residualMax = 0d;
        var inliers = 0;
        var hotspots = new List<(int SourceIndex, VisionPoint2D Point, double Distance)>(measured.Length);
        for (var index = 0; index < measured.Length; index++)
        {
            var point = current.Apply(measured[index]);
            var (distance, _) = BestFitMath.NearestOnPolyline(reference, closed, point);
            residualSquares += distance * distance;
            residualSum += distance;
            if (distance > residualMax) residualMax = distance;
            if (distance <= tolerance * 1000) inliers++;
            hotspots.Add((measuredIndices[index], point, distance));
        }
        // 残差热点按距离降序取前 10 个：现场可直接回到原始轮廓的对应段复查，而不是只看到 RMS。
        var residualHotspotsJson = JsonSerializer.Serialize(hotspots
            .OrderByDescending(item => item.Distance)
            .Take(10)
            .Select(item => new
            {
                sourceIndex = item.SourceIndex,
                x = Math.Round(item.Point.X, 6),
                y = Math.Round(item.Point.Y, 6),
                distance = Math.Round(item.Distance, 6)
            }));
        var rms = measured.Length > 0 ? Math.Sqrt(residualSquares / measured.Length) : 0;
        var mean = measured.Length > 0 ? residualSum / measured.Length : 0;
        // 反向残差：理论轮廓点到"实测对齐后折线"的距离，识别实测侧缺失/遮挡的特征。
        var alignedThinned = new VisionPoint2D[measured.Length];
        for (var index = 0; index < measured.Length; index++) alignedThinned[index] = current.Apply(measured[index]);
        var reverseSquares = 0d; var reverseSum = 0d; var reverseMax = 0d;
        for (var index = 0; index < reference.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (distance, _) = BestFitMath.NearestOnPolyline(alignedThinned, closed, reference[index]);
            reverseSquares += distance * distance;
            reverseSum += distance;
            if (distance > reverseMax) reverseMax = distance;
        }
        var reverseRms = reference.Length > 0 ? Math.Sqrt(reverseSquares / reference.Length) : 0;
        var reverseMean = reference.Length > 0 ? reverseSum / reference.Length : 0;
        var symmetricRms = measured.Length + reference.Length > 0
            ? Math.Sqrt((residualSquares + reverseSquares) / (measured.Length + reference.Length)) : 0;
        var symmetricMax = Math.Max(residualMax, reverseMax);
        // 最近段比较次数按 ICP 主循环估算；超过预算时明确标记为不可用于 GD&T 放行。
        var nearestEvaluations = (double)((long)measured.Length * reference.Length * Math.Max(1, iterations)
            + (long)(measured.Length + reference.Length) * reference.Length);
        var evaluationBudgetExceeded = nearestEvaluations > maxNearestEvaluations;
        var timeBudgetExceeded = timeBudgetMs > 0 && timer.Elapsed.TotalMilliseconds > timeBudgetMs;
        var symmetricMean = (mean + reverseMean) / 2;
        var residualWithinTolerance = (maxRmsError <= 0 || symmetricRms <= maxRmsError)
            && (maxMeanError <= 0 || symmetricMean <= maxMeanError)
            && (maxPointError <= 0 || symmetricMax <= maxPointError);
        var scaleDeviation = current.Scale - 1;
        var scaleGateEnabled = !allowScale || scaleTolerance > 0 || minScale > 0 || maxScale > 0;
        var scaleWithinTolerance = !allowScale
            ? Math.Abs(scaleDeviation) <= 1e-9
            : (scaleTolerance <= 0 || Math.Abs(scaleDeviation) <= scaleTolerance + 1e-12)
              && (minScale <= 0 || current.Scale >= minScale - 1e-12)
              && (maxScale <= 0 || current.Scale <= maxScale + 1e-12);
        var finiteTransform = double.IsFinite(rms) && double.IsFinite(reverseRms) && double.IsFinite(residualMax)
            && double.IsFinite(current.A) && double.IsFinite(current.B) && double.IsFinite(current.C)
            && double.IsFinite(current.D) && double.IsFinite(current.Tx) && double.IsFinite(current.Ty);
        var found = converged && scaleWithinTolerance && residualWithinTolerance
            && !evaluationBudgetExceeded && !timeBudgetExceeded && finiteTransform;
        var reason = found ? "ok"
            : evaluationBudgetExceeded ? "nearest-evaluation-budget-exceeded"
            : timeBudgetExceeded ? "time-budget-exceeded"
            : !scaleWithinTolerance ? allowScale ? "scale-outside-tolerance" : "rigid-scale-violated"
            : !residualWithinTolerance ? "residual-gate-exceeded"
            : "not-converged-or-non-finite";

        var alignedPoints = new VisionPoint2D[measuredRaw.Count];
        for (var index = 0; index < measuredRaw.Count; index++)
            alignedPoints[index] = current.Apply(measuredRaw[index]);

        var transform = new VisionTransform2D(
            "image", "reference", "px",
            current.A, current.B, current.Tx,
            current.C, current.D, current.Ty,
            0, 0, 1);
        timer.Stop();

        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["fitMode"] = fitMode, ["trimFraction"] = trim, ["maxIterations"] = maxIterations,
            ["maxPoints"] = maxPoints, ["initialRotationDeg"] = initialRotation,
            ["autoInitialRotation"] = autoRotation, ["closedReference"] = closed,
            ["rotationDeg"] = current.RotationDeg, ["deltaX"] = current.Tx, ["deltaY"] = current.Ty,
            ["scale"] = current.Scale, ["scaleDeviation"] = scaleDeviation,
            ["scaleGateEnabled"] = scaleGateEnabled, ["scaleWithinTolerance"] = scaleWithinTolerance,
            ["rigidScaleEnforced"] = !allowScale, ["scaleTolerance"] = scaleTolerance,
            ["minScale"] = minScale, ["maxScale"] = maxScale,
            ["rmsError"] = rms, ["maxError"] = residualMax, ["meanError"] = mean,
            ["reverseRmsError"] = reverseRms, ["reverseMaxError"] = reverseMax, ["reverseMeanError"] = reverseMean,
            ["symmetricRmsError"] = symmetricRms, ["symmetricMaxError"] = symmetricMax, ["symmetricMeanError"] = symmetricMean,
            ["residualGateEnabled"] = residualGateEnabled, ["residualWithinTolerance"] = residualWithinTolerance,
            ["maxRmsError"] = maxRmsError, ["maxMeanError"] = maxMeanError, ["maxPointError"] = maxPointError,
            ["nearestEvaluations"] = nearestEvaluations, ["maxNearestEvaluations"] = maxNearestEvaluations,
            ["evaluationBudgetExceeded"] = evaluationBudgetExceeded, ["timeBudgetMs"] = timeBudgetMs,
            ["timeBudgetExceeded"] = timeBudgetExceeded,
            ["inlierCount"] = inliers, ["pointCount"] = measuredRaw.Count, ["iterations"] = iterations,
            ["converged"] = converged,
            ["thinningMethod"] = "arcLength", ["residualHotspotsJson"] = residualHotspotsJson,
            ["found"] = found, ["reason"] = reason,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["algorithmBackend"] = "managed"
        };
        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("fitMode", fitMode), ("trimFraction", trim), ("iterations", iterations), ("converged", converged),
            ("maxPoints", maxPoints), ("measuredPoints", measuredRaw.Count), ("referencePoints", referenceRaw.Count),
            ("rotationDeg", current.RotationDeg), ("deltaX", current.Tx), ("deltaY", current.Ty),
            ("scale", current.Scale), ("scaleDeviation", scaleDeviation),
            ("scaleGateEnabled", scaleGateEnabled), ("scaleWithinTolerance", scaleWithinTolerance),
            ("scaleTolerance", scaleTolerance), ("minScale", minScale), ("maxScale", maxScale),
            ("rmsError", rms), ("maxError", residualMax), ("meanError", mean),
            ("reverseRmsError", reverseRms), ("reverseMaxError", reverseMax),
            ("symmetricRmsError", symmetricRms), ("symmetricMaxError", symmetricMax),
            ("residualGateEnabled", residualGateEnabled), ("residualWithinTolerance", residualWithinTolerance),
            ("maxRmsError", maxRmsError), ("maxMeanError", maxMeanError), ("maxPointError", maxPointError),
            ("nearestEvaluations", nearestEvaluations), ("maxNearestEvaluations", maxNearestEvaluations),
            ("evaluationBudgetExceeded", evaluationBudgetExceeded), ("timeBudgetMs", timeBudgetMs),
            ("timeBudgetExceeded", timeBudgetExceeded), ("reason", reason),
            ("inlierCount", inliers), ("thinningMethod", "arcLength"),
            ("residualHotspotCount", Math.Min(10, hotspots.Count)),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        summary["diagnostics"] = diagnostics;

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["transform"] = VisionValue.Transform(transform),
                ["alignedPoints"] = VisionValue.PointList(alignedPoints),
                ["rotationDeg"] = VisionValue.Double(current.RotationDeg),
                ["deltaX"] = VisionValue.Double(current.Tx),
                ["deltaY"] = VisionValue.Double(current.Ty),
                ["scale"] = VisionValue.Double(current.Scale),
                ["scaleDeviation"] = VisionValue.Double(scaleDeviation),
                ["scaleGateEnabled"] = VisionValue.Boolean(scaleGateEnabled),
                ["scaleWithinTolerance"] = VisionValue.Boolean(scaleWithinTolerance),
                ["rigidScaleEnforced"] = VisionValue.Boolean(!allowScale),
                ["reason"] = VisionValue.String(reason),
                ["rmsError"] = VisionValue.Double(rms),
                ["maxError"] = VisionValue.Double(residualMax),
                ["meanError"] = VisionValue.Double(mean),
                ["reverseRmsError"] = VisionValue.Double(reverseRms),
                ["reverseMaxError"] = VisionValue.Double(reverseMax),
                ["reverseMeanError"] = VisionValue.Double(reverseMean),
                ["symmetricRmsError"] = VisionValue.Double(symmetricRms),
                ["symmetricMaxError"] = VisionValue.Double(symmetricMax),
                ["symmetricMeanError"] = VisionValue.Double(symmetricMean),
                ["residualGateEnabled"] = VisionValue.Boolean(residualGateEnabled),
                ["residualWithinTolerance"] = VisionValue.Boolean(residualWithinTolerance),
                ["nearestEvaluations"] = VisionValue.Double(nearestEvaluations),
                ["maxNearestEvaluations"] = VisionValue.Double(maxNearestEvaluations),
                ["evaluationBudgetExceeded"] = VisionValue.Boolean(evaluationBudgetExceeded),
                ["timeBudgetExceeded"] = VisionValue.Boolean(timeBudgetExceeded),
                ["thinningMethod"] = VisionValue.String("arcLength"),
                ["residualHotspotsJson"] = VisionValue.String(residualHotspotsJson),
                ["inlierCount"] = VisionValue.Integer(inliers),
                ["pointCount"] = VisionValue.Integer(measuredRaw.Count),
                ["iterations"] = VisionValue.Integer(iterations),
                ["found"] = VisionValue.Boolean(found),
                ["converged"] = VisionValue.Boolean(converged),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            summary));
    }

    private static NodeExecutorResult Missing(string reason, int measuredCount, int referenceCount, Stopwatch timer)
    {
        var diagnostics = CoordinateValidation.Diagnostics(
            "measure.bestFitAlign", ("found", false), ("reason", reason),
            ("measuredPoints", measuredCount), ("referencePoints", referenceCount),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = VisionValue.Boolean(false),
                ["pointCount"] = VisionValue.Integer(measuredCount),
                ["inlierCount"] = VisionValue.Integer(0),
                ["iterations"] = VisionValue.Integer(0),
                ["converged"] = VisionValue.Boolean(false),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["reason"] = reason,
                ["measuredPoints"] = measuredCount, ["referencePoints"] = referenceCount,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            });
    }
}

/// <summary>
/// 固定半径拟合（measure.fitCircleFixedRadius）：半径已知，只解圆心。
/// 用 Späth 定点迭代最小化 Σ(‖p−c‖−R)²，半径全程不参与优化。
/// </summary>
