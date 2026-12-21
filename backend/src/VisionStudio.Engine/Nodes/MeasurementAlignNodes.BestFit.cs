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
        if (fitMode is not ("rigid" or "similarity" or "affine"))
            throw new InvalidOperationException("measure.bestFitAlign fitMode must be rigid, similarity or affine.");
        var allowScale = fitMode is "similarity" or "affine";
        var allowMirror = node.GetBool("allowMirror", false);
        var alignmentMode = (node.GetString("alignmentMode", "contourICP") ?? "contourICP").Trim().ToLowerInvariant();
        if (alignmentMode is not ("contouricp" or "pointseticp" or "procrustes"))
            throw new InvalidOperationException("measure.bestFitAlign alignmentMode must be contourICP, pointSetICP or procrustes.");
        var matchMode = alignmentMode switch
        {
            "pointseticp" => BestFitMath.BestFitMatchMode.PointSetIcp,
            "procrustes" => BestFitMath.BestFitMatchMode.Procrustes,
            _ => BestFitMath.BestFitMatchMode.ContourIcp
        };
        alignmentMode = matchMode switch
        {
            BestFitMath.BestFitMatchMode.PointSetIcp => "pointSetICP",
            BestFitMath.BestFitMatchMode.Procrustes => "procrustes",
            _ => "contourICP"
        };
        var outlierMethod = (node.GetString("outlierMethod", "trim") ?? "trim").Trim().ToLowerInvariant();
        if (outlierMethod is not ("trim" or "mad" or "none"))
            throw new InvalidOperationException("measure.bestFitAlign outlierMethod must be trim, mad or none.");
        var outlierMadScale = node.GetDouble("outlierMadScale", 3.0);
        if (!double.IsFinite(outlierMadScale) || outlierMadScale is < 0.1 or > 100)
            throw new InvalidOperationException("measure.bestFitAlign outlierMadScale must be within 0.1..100.");
        var datumWeight = node.GetDouble("datumWeight", 1.0);
        if (!double.IsFinite(datumWeight) || datumWeight is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.bestFitAlign datumWeight must be finite within 0..1000000.");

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

        double[]? rawWeights = null;
        if (context.TryGetValue("weights", out var weightsValue))
        {
            var weightList = weightsValue.Require<IReadOnlyList<double>>("weights");
            if (weightList.Count != measuredRaw.Count)
                throw new InvalidOperationException(
                    $"measure.bestFitAlign weights length ({weightList.Count}) must match the number of measured points ({measuredRaw.Count}).");
            rawWeights = new double[weightList.Count];
            for (var index = 0; index < weightList.Count; index++)
            {
                var weight = weightList[index];
                if (!double.IsFinite(weight) || weight < 0)
                    throw new InvalidOperationException("measure.bestFitAlign weights must be finite and >= 0.");
                rawWeights[index] = weight;
            }
            if (rawWeights.Count(weight => weight > 0) < 3)
                throw new InvalidOperationException("measure.bestFitAlign weights must contain at least 3 positive weights.");
        }

        VisionPoint2D[] datumMeasured = [];
        VisionPoint2D[] datumReference = [];
        var hasDatumMeasured = context.TryGetValue("datumMeasured", out var datumMeasuredValue);
        var hasDatumReference = context.TryGetValue("datumReference", out var datumReferenceValue);
        if (hasDatumMeasured != hasDatumReference)
            throw new InvalidOperationException(
                "measure.bestFitAlign datumMeasured and datumReference inputs must be provided together.");
        if (hasDatumMeasured)
        {
            var measuredList = datumMeasuredValue.Require<IReadOnlyList<VisionPoint2D>>("datumMeasured");
            var referenceList = datumReferenceValue.Require<IReadOnlyList<VisionPoint2D>>("datumReference");
            BestFitMath.ValidatePoints(measuredList, Type, "datumMeasured");
            BestFitMath.ValidatePoints(referenceList, Type, "datumReference");
            if (measuredList.Count != referenceList.Count)
                throw new InvalidOperationException(
                    $"measure.bestFitAlign datumMeasured ({measuredList.Count}) and datumReference ({referenceList.Count}) must have the same length.");
            if (measuredList.Count == 0)
                throw new InvalidOperationException("measure.bestFitAlign datum point pairs must not be empty when provided.");
            if (datumWeight <= 0)
                throw new InvalidOperationException("measure.bestFitAlign datumWeight must be > 0 when datum point pairs are provided.");
            datumMeasured = measuredList.ToArray();
            datumReference = referenceList.ToArray();
        }

        if (measuredRaw.Count < 3 || referenceRaw.Count < 3)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(
                $"best-fit needs at least 3 points on both sides (measured={measuredRaw.Count}, reference={referenceRaw.Count})",
                measuredRaw.Count, referenceRaw.Count, timer));
        }

        VisionPoint2D[] measured;
        VisionPoint2D[] reference;
        int[] measuredIndices;
        if (matchMode == BestFitMath.BestFitMatchMode.Procrustes)
        {
            if (measuredRaw.Count != referenceRaw.Count)
                throw new InvalidOperationException(
                    $"measure.bestFitAlign procrustes mode requires equal point counts (measured={measuredRaw.Count}, reference={referenceRaw.Count}).");
            (measured, reference, measuredIndices) = BestFitMath.ThinPaired(measuredRaw, referenceRaw, maxPoints);
        }
        else if (matchMode == BestFitMath.BestFitMatchMode.PointSetIcp)
        {
            (measured, measuredIndices) = BestFitMath.ThinByIndex(measuredRaw, maxPoints);
            (reference, _) = BestFitMath.ThinByIndex(referenceRaw, maxPoints);
        }
        else
        {
            (measured, measuredIndices) = BestFitMath.ThinByArcLength(measuredRaw, maxPoints, closed);
            // 参考轮廓与实测轮廓使用相同密度：不同密度会让最近段对应在相邻弦之间跳动，ICP 无法收敛。
            (reference, _) = BestFitMath.ThinByArcLength(referenceRaw, maxPoints, closed);
        }

        var sampleWeights = new double[measured.Length];
        if (rawWeights is null)
        {
            Array.Fill(sampleWeights, 1d);
        }
        else
        {
            double positiveWeightSum = 0;
            var positiveWeightCount = 0;
            foreach (var weight in rawWeights)
            {
                if (weight <= 0) continue;
                positiveWeightSum += weight;
                positiveWeightCount++;
            }
            var meanWeight = positiveWeightSum / positiveWeightCount;
            for (var index = 0; index < measured.Length; index++)
                sampleWeights[index] = rawWeights[measuredIndices[index]] / meanWeight;
            if (sampleWeights.Count(weight => weight > 0) < 3)
                throw new InvalidOperationException(
                    "measure.bestFitAlign requires at least 3 sampled measured points with positive weight.");
        }
        var weightedFit = rawWeights is not null;
        var weightedPointCount = rawWeights?.Count(weight => weight > 0) ?? 0;
        var weightSum = rawWeights?.Where(weight => weight > 0).Sum() ?? 0;

        // 初值：质心对齐 + 可选整圈粗搜，然后跑 trimmed ICP 精修；procrustes 直接按有序对应闭式求解。
        BestFitMath.Affine current;
        int iterations;
        bool converged;
        if (matchMode == BestFitMath.BestFitMatchMode.Procrustes)
        {
            var sourceList = new List<VisionPoint2D>(measured.Length + datumMeasured.Length);
            var targetList = new List<VisionPoint2D>(measured.Length + datumMeasured.Length);
            var weightList = new List<double>(measured.Length + datumMeasured.Length);
            for (var index = 0; index < measured.Length; index++)
            {
                if (sampleWeights[index] <= 0) continue;
                sourceList.Add(measured[index]);
                targetList.Add(reference[index]);
                weightList.Add(sampleWeights[index]);
            }
            for (var index = 0; index < datumMeasured.Length; index++)
            {
                sourceList.Add(datumMeasured[index]);
                targetList.Add(datumReference[index]);
                weightList.Add(datumWeight);
            }
            current = BestFitMath.SolveWeighted(sourceList.ToArray(), targetList.ToArray(), weightList.ToArray(), fitMode, allowMirror);
            iterations = 1;
            converged = true;
        }
        else
        {
            var sourceCentre = BestFitMath.Centroid(measured, sampleWeights);
            var targetCentre = BestFitMath.Centroid(reference);
            var start = BestFitMath.StartTransform(sourceCentre, targetCentre, initialRotation);
            if (autoRotation)
                start = BestFitMath.BestStart(measured, reference, closed, sourceCentre, targetCentre, start,
                    allowMirror, matchMode);
            (current, iterations, converged) = BestFitMath.Refine(
                measured, sampleWeights, reference, closed,
                datumMeasured, datumReference, datumWeight,
                start, maxIterations, trim, tolerance,
                fitMode, allowMirror, outlierMethod, outlierMadScale, matchMode, cancellationToken);
        }

        // 最终残差用全部采样点（含被剪掉的），才能如实反映毛刺。
        var alignedThinned = new VisionPoint2D[measured.Length];
        for (var index = 0; index < measured.Length; index++) alignedThinned[index] = current.Apply(measured[index]);
        var residualSquares = 0d;
        var residualSum = 0d;
        var residualMax = 0d;
        var residualDistances = new double[measured.Length];
        var weightedResidualSquares = 0d;
        var weightedResidualWeight = 0d;
        var maxDeviationIndex = -1;
        var hotspots = new List<(int SourceIndex, VisionPoint2D Point, double Distance)>(measured.Length);
        for (var index = 0; index < measured.Length; index++)
        {
            var point = alignedThinned[index];
            double distance;
            if (matchMode == BestFitMath.BestFitMatchMode.Procrustes)
                distance = double.Hypot(point.X - reference[index].X, point.Y - reference[index].Y);
            else if (matchMode == BestFitMath.BestFitMatchMode.PointSetIcp)
                distance = BestFitMath.NearestPoint(reference, point).Distance;
            else
                distance = BestFitMath.NearestOnPolyline(reference, closed, point).Distance;
            residualDistances[index] = distance;
            residualSquares += distance * distance;
            residualSum += distance;
            if (distance > residualMax)
            {
                residualMax = distance;
                maxDeviationIndex = index;
            }
            if (sampleWeights[index] > 0)
            {
                weightedResidualSquares += sampleWeights[index] * distance * distance;
                weightedResidualWeight += sampleWeights[index];
            }
            hotspots.Add((measuredIndices[index], point, distance));
        }
        var weightedRms = weightedResidualWeight > 0
            ? Math.Sqrt(weightedResidualSquares / weightedResidualWeight) : 0;
        var maxDeviationPoint = maxDeviationIndex >= 0
            ? alignedThinned[maxDeviationIndex]
            : new VisionPoint2D(0, 0);
        var maxDeviationSourceIndex = maxDeviationIndex >= 0 ? measuredIndices[maxDeviationIndex] : -1;
        var outlierCutoff = BestFitMath.ComputeOutlierCutoff(
            residualDistances, outlierMethod, trim, outlierMadScale);
        var inlierFlags = residualDistances.Select(distance => distance <= outlierCutoff + 1e-12).ToArray();
        var inliers = inlierFlags.Count(flag => flag);
        var outlierCount = measured.Length - inliers;
        var inlierRatio = measured.Length > 0 ? inliers / (double)measured.Length : 0;
        var residualsJson = JsonSerializer.Serialize(Enumerable.Range(0, measured.Length).Select(index => new
        {
            sourceIndex = measuredIndices[index],
            x = Math.Round(alignedThinned[index].X, 6),
            y = Math.Round(alignedThinned[index].Y, 6),
            distance = Math.Round(residualDistances[index], 6),
            weight = Math.Round(sampleWeights[index], 6),
            inlier = inlierFlags[index]
        }));
        var outlierIndicesJson = JsonSerializer.Serialize(Enumerable.Range(0, measured.Length)
            .Where(index => !inlierFlags[index]).Select(index => measuredIndices[index]).ToArray());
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
        // 反向残差：理论轮廓点到"实测对齐后折线/点集"的距离，识别实测侧缺失/遮挡的特征。
        var reverseSquares = 0d; var reverseSum = 0d; var reverseMax = 0d;
        if (matchMode == BestFitMath.BestFitMatchMode.Procrustes)
        {
            reverseSquares = residualSquares; reverseSum = residualSum; reverseMax = residualMax;
        }
        else
        {
            for (var index = 0; index < reference.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var distance = matchMode == BestFitMath.BestFitMatchMode.PointSetIcp
                    ? BestFitMath.NearestPoint(alignedThinned, reference[index]).Distance
                    : BestFitMath.NearestOnPolyline(alignedThinned, closed, reference[index]).Distance;
                reverseSquares += distance * distance;
                reverseSum += distance;
                if (distance > reverseMax) reverseMax = distance;
            }
        }
        var reverseRms = reference.Length > 0 ? Math.Sqrt(reverseSquares / reference.Length) : 0;
        var reverseMean = reference.Length > 0 ? reverseSum / reference.Length : 0;
        var symmetricRms = measured.Length + reference.Length > 0
            ? Math.Sqrt((residualSquares + reverseSquares) / (measured.Length + reference.Length)) : 0;
        var symmetricMax = Math.Max(residualMax, reverseMax);
        var datumSquares = 0d; var datumMax = 0d;
        for (var index = 0; index < datumMeasured.Length; index++)
        {
            var mapped = current.Apply(datumMeasured[index]);
            var distance = double.Hypot(mapped.X - datumReference[index].X, mapped.Y - datumReference[index].Y);
            datumSquares += distance * distance;
            if (distance > datumMax) datumMax = distance;
        }
        var datumRms = datumMeasured.Length > 0 ? Math.Sqrt(datumSquares / datumMeasured.Length) : 0;
        var datumApplied = datumMeasured.Length > 0;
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
        var determinant = current.Determinant;
        var mirrorApplied = determinant < 0;
        var mirrorNotAllowed = mirrorApplied && !allowMirror;
        var scaleX = current.ScaleX;
        var scaleY = current.ScaleY;
        var shear = current.Shear;
        var finiteTransform = double.IsFinite(rms) && double.IsFinite(reverseRms) && double.IsFinite(residualMax)
            && double.IsFinite(current.A) && double.IsFinite(current.B) && double.IsFinite(current.C)
            && double.IsFinite(current.D) && double.IsFinite(current.Tx) && double.IsFinite(current.Ty);
        var found = converged && scaleWithinTolerance && residualWithinTolerance && !mirrorNotAllowed
            && !evaluationBudgetExceeded && !timeBudgetExceeded && finiteTransform;
        var reason = found ? "ok"
            : evaluationBudgetExceeded ? "nearest-evaluation-budget-exceeded"
            : timeBudgetExceeded ? "time-budget-exceeded"
            : mirrorNotAllowed ? "mirror-not-allowed"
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
            ["fitMode"] = fitMode, ["alignmentMode"] = alignmentMode, ["allowMirror"] = allowMirror,
            ["mirrorApplied"] = mirrorApplied, ["determinant"] = determinant,
            ["outlierMethod"] = outlierMethod, ["outlierMadScale"] = outlierMadScale,
            ["trimFraction"] = trim, ["maxIterations"] = maxIterations,
            ["maxPoints"] = maxPoints, ["initialRotationDeg"] = initialRotation,
            ["autoInitialRotation"] = autoRotation, ["closedReference"] = closed,
            ["rotationDeg"] = current.RotationDeg, ["deltaX"] = current.Tx, ["deltaY"] = current.Ty,
            ["scale"] = current.Scale, ["scaleX"] = scaleX, ["scaleY"] = scaleY, ["shear"] = shear,
            ["scaleDeviation"] = scaleDeviation,
            ["scaleGateEnabled"] = scaleGateEnabled, ["scaleWithinTolerance"] = scaleWithinTolerance,
            ["rigidScaleEnforced"] = fitMode == "rigid", ["scaleTolerance"] = scaleTolerance,
            ["minScale"] = minScale, ["maxScale"] = maxScale,
            ["weightedFit"] = weightedFit, ["weightedPointCount"] = weightedPointCount, ["weightSum"] = weightSum,
            ["datumApplied"] = datumApplied, ["datumCount"] = datumMeasured.Length,
            ["datumWeight"] = datumWeight, ["datumRmsError"] = datumRms, ["datumMaxError"] = datumMax,
            ["rmsError"] = rms, ["maxError"] = residualMax, ["meanError"] = mean,
            ["weightedRmsError"] = weightedRms,
            ["maxDeviationSourceIndex"] = maxDeviationSourceIndex,
            ["maxDeviationDistance"] = residualMax,
            ["maxDeviationX"] = maxDeviationPoint.X, ["maxDeviationY"] = maxDeviationPoint.Y,
            ["reverseRmsError"] = reverseRms, ["reverseMaxError"] = reverseMax, ["reverseMeanError"] = reverseMean,
            ["symmetricRmsError"] = symmetricRms, ["symmetricMaxError"] = symmetricMax, ["symmetricMeanError"] = symmetricMean,
            ["residualGateEnabled"] = residualGateEnabled, ["residualWithinTolerance"] = residualWithinTolerance,
            ["maxRmsError"] = maxRmsError, ["maxMeanError"] = maxMeanError, ["maxPointError"] = maxPointError,
            ["nearestEvaluations"] = nearestEvaluations, ["maxNearestEvaluations"] = maxNearestEvaluations,
            ["evaluationBudgetExceeded"] = evaluationBudgetExceeded, ["timeBudgetMs"] = timeBudgetMs,
            ["timeBudgetExceeded"] = timeBudgetExceeded,
            ["inlierCount"] = inliers, ["outlierCount"] = outlierCount, ["inlierRatio"] = inlierRatio,
            ["outlierThresholdPx"] = outlierCutoff,
            ["pointCount"] = measuredRaw.Count, ["iterations"] = iterations,
            ["converged"] = converged,
            ["thinningMethod"] = matchMode == BestFitMath.BestFitMatchMode.PointSetIcp ? "index" : "arcLength",
            ["residualHotspotsJson"] = residualHotspotsJson,
            ["found"] = found, ["reason"] = reason,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["algorithmBackend"] = "managed"
        };
        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("fitMode", fitMode), ("alignmentMode", alignmentMode), ("allowMirror", allowMirror),
            ("mirrorApplied", mirrorApplied), ("determinant", determinant),
            ("outlierMethod", outlierMethod), ("outlierMadScale", outlierMadScale),
            ("trimFraction", trim), ("iterations", iterations), ("converged", converged),
            ("maxPoints", maxPoints), ("measuredPoints", measuredRaw.Count), ("referencePoints", referenceRaw.Count),
            ("rotationDeg", current.RotationDeg), ("deltaX", current.Tx), ("deltaY", current.Ty),
            ("scale", current.Scale), ("scaleX", scaleX), ("scaleY", scaleY), ("shear", shear),
            ("scaleDeviation", scaleDeviation),
            ("scaleGateEnabled", scaleGateEnabled), ("scaleWithinTolerance", scaleWithinTolerance),
            ("scaleTolerance", scaleTolerance), ("minScale", minScale), ("maxScale", maxScale),
            ("weightedFit", weightedFit), ("weightedPointCount", weightedPointCount), ("weightSum", weightSum),
            ("datumApplied", datumApplied), ("datumCount", datumMeasured.Length), ("datumWeight", datumWeight),
            ("datumRmsError", datumRms), ("datumMaxError", datumMax),
            ("rmsError", rms), ("maxError", residualMax), ("meanError", mean), ("weightedRmsError", weightedRms),
            ("maxDeviationSourceIndex", maxDeviationSourceIndex),
            ("reverseRmsError", reverseRms), ("reverseMaxError", reverseMax),
            ("symmetricRmsError", symmetricRms), ("symmetricMaxError", symmetricMax),
            ("residualGateEnabled", residualGateEnabled), ("residualWithinTolerance", residualWithinTolerance),
            ("maxRmsError", maxRmsError), ("maxMeanError", maxMeanError), ("maxPointError", maxPointError),
            ("nearestEvaluations", nearestEvaluations), ("maxNearestEvaluations", maxNearestEvaluations),
            ("evaluationBudgetExceeded", evaluationBudgetExceeded), ("timeBudgetMs", timeBudgetMs),
            ("timeBudgetExceeded", timeBudgetExceeded), ("reason", reason),
            ("inlierCount", inliers), ("outlierCount", outlierCount), ("inlierRatio", inlierRatio),
            ("outlierThresholdPx", outlierCutoff),
            ("thinningMethod", matchMode == BestFitMath.BestFitMatchMode.PointSetIcp ? "index" : "arcLength"),
            ("residualHotspotCount", Math.Min(10, hotspots.Count)),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        summary["diagnostics"] = diagnostics;

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["transform"] = VisionValue.Transform(transform),
                ["alignedPoints"] = VisionValue.PointList(alignedPoints),
                ["fitMode"] = VisionValue.String(fitMode),
                ["alignmentMode"] = VisionValue.String(alignmentMode),
                ["allowMirror"] = VisionValue.Boolean(allowMirror),
                ["mirrorApplied"] = VisionValue.Boolean(mirrorApplied),
                ["determinant"] = VisionValue.Double(determinant),
                ["rotationDeg"] = VisionValue.Double(current.RotationDeg),
                ["deltaX"] = VisionValue.Double(current.Tx),
                ["deltaY"] = VisionValue.Double(current.Ty),
                ["scale"] = VisionValue.Double(current.Scale),
                ["scaleX"] = VisionValue.Double(scaleX),
                ["scaleY"] = VisionValue.Double(scaleY),
                ["shear"] = VisionValue.Double(shear),
                ["scaleDeviation"] = VisionValue.Double(scaleDeviation),
                ["scaleGateEnabled"] = VisionValue.Boolean(scaleGateEnabled),
                ["scaleWithinTolerance"] = VisionValue.Boolean(scaleWithinTolerance),
                ["rigidScaleEnforced"] = VisionValue.Boolean(fitMode == "rigid"),
                ["weightedFit"] = VisionValue.Boolean(weightedFit),
                ["weightedPointCount"] = VisionValue.Integer(weightedPointCount),
                ["weightSum"] = VisionValue.Double(weightSum),
                ["datumApplied"] = VisionValue.Boolean(datumApplied),
                ["datumCount"] = VisionValue.Integer(datumMeasured.Length),
                ["datumWeight"] = VisionValue.Double(datumWeight),
                ["datumRmsError"] = VisionValue.Double(datumRms),
                ["datumMaxError"] = VisionValue.Double(datumMax),
                ["reason"] = VisionValue.String(reason),
                ["rmsError"] = VisionValue.Double(rms),
                ["weightedRmsError"] = VisionValue.Double(weightedRms),
                ["maxError"] = VisionValue.Double(residualMax),
                ["meanError"] = VisionValue.Double(mean),
                ["maxDeviationPoint"] = VisionValue.Point(maxDeviationPoint),
                ["maxDeviationSourceIndex"] = VisionValue.Integer(maxDeviationSourceIndex),
                ["maxDeviationDistance"] = VisionValue.Double(residualMax),
                ["residualsJson"] = VisionValue.String(residualsJson),
                ["outlierIndicesJson"] = VisionValue.String(outlierIndicesJson),
                ["outlierMethod"] = VisionValue.String(outlierMethod),
                ["outlierThresholdPx"] = VisionValue.Double(outlierCutoff),
                ["outlierCount"] = VisionValue.Integer(outlierCount),
                ["inlierRatio"] = VisionValue.Double(inlierRatio),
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
                ["thinningMethod"] = VisionValue.String(
                    matchMode == BestFitMath.BestFitMatchMode.PointSetIcp ? "index" : "arcLength"),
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
