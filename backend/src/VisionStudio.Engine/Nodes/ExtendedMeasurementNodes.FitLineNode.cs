using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed partial class FitLineNode : IVisionNodeExecutor
{
    public string Type => "measure.fitLine";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var maxRms = node.GetDouble("maxRmsError", 0);
        if (!double.IsFinite(maxRms) || maxRms < 0) throw new InvalidOperationException("measure.fitLine maxRmsError must be finite and >= 0 (0 disables the gate).");
        var minInlierCount = node.GetInt("minInlierCount", 0);
        if (minInlierCount < 0) throw new InvalidOperationException("measure.fitLine minInlierCount must be >= 0 (0 disables the gate).");
        var minInlierRatio = node.GetDouble("minInlierRatio", 0);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is < 0 or > 1) throw new InvalidOperationException("measure.fitLine minInlierRatio must be within 0..1 (0 disables the gate).");
        var minSpan = node.GetDouble("minSpan", 0);
        if (!double.IsFinite(minSpan) || minSpan < 0) throw new InvalidOperationException("measure.fitLine minSpan must be finite and >= 0 (0 disables the gate).");
        var maxError = node.GetDouble("maxError", 0);
        if (!double.IsFinite(maxError) || maxError < 0) throw new InvalidOperationException("measure.fitLine maxError must be finite and >= 0 (0 disables the gate).");
        var maxOutlierRatio = node.GetDouble("maxOutlierRatio", 0);
        if (!double.IsFinite(maxOutlierRatio) || maxOutlierRatio is < 0 or > 1) throw new InvalidOperationException("measure.fitLine maxOutlierRatio must be within 0..1 (0 disables the gate).");
        var minDirectionConfidence = node.GetDouble("minDirectionConfidence", 0);
        if (!double.IsFinite(minDirectionConfidence) || minDirectionConfidence is < 0 or > 1) throw new InvalidOperationException("measure.fitLine minDirectionConfidence must be within 0..1 (0 disables the gate).");
        var maxConditionNumber = node.GetDouble("maxConditionNumber", 0);
        if (!double.IsFinite(maxConditionNumber) || maxConditionNumber < 0) throw new InvalidOperationException("measure.fitLine maxConditionNumber must be finite and >= 0 (0 disables the gate).");
        var fitMethod = LineFittingMethods.NormalizeMethod(node.GetString("fitMethod", "tukey"));

        var legacyThresholdParameter = node.GetDouble("seedInlierThresholdPx", 0);
        if (!double.IsFinite(legacyThresholdParameter) || legacyThresholdParameter is < 0 or > 100)
            throw new InvalidOperationException("measure.fitLine seedInlierThresholdPx must be within 0..100 (0 derives it automatically).");
        var thresholdParameter = node.GetDouble("seedInlierThreshold", 0);
        if (!double.IsFinite(thresholdParameter) || thresholdParameter is < 0 or > 1e9)
            throw new InvalidOperationException("measure.fitLine seedInlierThreshold must be finite and within 0..1e9 (0 derives it automatically).");
        var residualUnitRaw = (node.GetString("residualUnit", "auto") ?? "auto").Trim();
        if (residualUnitRaw.Length == 0) residualUnitRaw = "auto";
        if (residualUnitRaw.Length > 32) throw new InvalidOperationException("measure.fitLine residualUnit must be at most 32 characters.");
        var maxIterations = node.GetInt("maxIterations", 0);
        if (maxIterations is < 0 or > 100000) throw new InvalidOperationException("measure.fitLine maxIterations must be within 0..100000 (0 = automatic).");
        var ransacConfidence = node.GetDouble("ransacConfidence", 0.99);
        if (!double.IsFinite(ransacConfidence) || ransacConfidence is < 0.5 or > 0.999999)
            throw new InvalidOperationException("measure.fitLine ransacConfidence must be within 0.5..0.999999.");
        var randomSeed = node.GetInt("randomSeed", 0);
        if (randomSeed < 0) throw new InvalidOperationException("measure.fitLine randomSeed must be >= 0.");
        var duplicatePointPolicy = (node.GetString("duplicatePointPolicy", "report") ?? "report").Trim().ToLowerInvariant();
        if (duplicatePointPolicy is not ("report" or "dedupe"))
            throw new InvalidOperationException("measure.fitLine duplicatePointPolicy must be report or dedupe.");
        var maxEvidencePoints = node.GetInt("maxEvidencePoints", 256);
        if (maxEvidencePoints is < 1 or > 512)
            throw new InvalidOperationException("measure.fitLine maxEvidencePoints must be within 1..512.");
        var nearCoincidentTolerance = node.GetDouble("nearCoincidentTolerance", 1e-6);
        if (!double.IsFinite(nearCoincidentTolerance) || nearCoincidentTolerance is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitLine nearCoincidentTolerance must be finite within 0..1000000 (0 disables near-coincident pair counting).");

        // 7.1 multi-line interference extraction/selection.
        var maxLines = node.GetInt("maxLines", 1);
        if (maxLines is < 1 or > 20) throw new InvalidOperationException("measure.fitLine maxLines must be within 1..20.");
        var expectedAngleDeg = OptionalDouble(node, "expectedAngleDeg");
        var angleToleranceDeg = node.GetDouble("angleToleranceDeg", 0);
        if (!double.IsFinite(angleToleranceDeg) || angleToleranceDeg is < 0 or > 180)
            throw new InvalidOperationException("measure.fitLine angleToleranceDeg must be within 0..180.");
        if (angleToleranceDeg > 0 && expectedAngleDeg is null)
            throw new InvalidOperationException("measure.fitLine angleToleranceDeg requires expectedAngleDeg.");
        var expectedPosition = OptionalDouble(node, "expectedPosition");
        var minimumLineSeparation = node.GetDouble("minimumLineSeparation", 0);
        if (!double.IsFinite(minimumLineSeparation) || minimumLineSeparation is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitLine minimumLineSeparation must be finite and >= 0 (0 disables).");
        var lineSelection = NormalizeLineSelection(node.GetString("lineSelection", "maxSupport"));

        // 7.2 direction continuity policy. directionMode is the catalog parameter; directionPolicy is accepted
        // as a silent runtime alias for callers using the wording from the enhancement request.
        var directionPolicyRaw = node.GetString("directionMode", "legacy");
        if (node.Parameters?.TryGetValue("directionPolicy", out var directionPolicyAlias) == true)
        {
            var aliasText = directionPolicyAlias.ValueKind == JsonValueKind.String ? directionPolicyAlias.GetString() : null;
            if (!string.IsNullOrWhiteSpace(aliasText)) directionPolicyRaw = aliasText;
        }
        var directionPolicy = NormalizeDirectionPolicy(directionPolicyRaw);
        VisionPoint2D? directionReferenceVector = directionPolicy is "referenceDirection" or "previousDirection" or "normalVector"
            ? ResolveDirectionReference(context, node, directionPolicy)
            : null;

        // Optional PointList input (edge points, contour samples, caliper arrays); point1..point12 stays supported.
        var hasPointList = context.TryGetValue("points", out var pointListValue);
        var hasIndividualPoints = context.Inputs.Keys.Any(name =>
            name.StartsWith("point", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(5), out var slot) && slot is >= 1 and <= 12
            && name.Equals($"point{slot}", StringComparison.OrdinalIgnoreCase));
        if (hasPointList && hasIndividualPoints)
            throw new InvalidOperationException("measure.fitLine accepts either the points PointList or point1..point12 inputs, not both.");
        var defaultPointSource = hasPointList ? "points" : "point1..12";
        var meta = UnifiedGeometryFitHelper.ResolveMetadata(context, node, defaultPointSource, minInlierCount);
        var effectiveMinValidPoints = meta.MinValidPoints > 0 ? meta.MinValidPoints : minInlierCount;
        var effectiveMaxResidualLimit = meta.MaxResidualLimit > 0 ? meta.MaxResidualLimit : maxRms;
        var effectiveMaxOutlierRatio = meta.MaxOutlierRatio > 0 ? meta.MaxOutlierRatio : maxOutlierRatio;

        (int SourceIndex, VisionPoint2D Point)[] pointEntries;
        if (hasPointList)
        {
            var list = pointListValue.Require<IReadOnlyList<VisionPoint2D>>("points");
            var entries = new List<(int SourceIndex, VisionPoint2D Point)>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!double.IsFinite(list[i].X) || !double.IsFinite(list[i].Y))
                    return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                        "line", fitMethod, list.Count, "non-finite-points", true, "non-finite-coordinates", meta));
                entries.Add((i + 1, list[i]));
            }
            pointEntries = entries.ToArray();
        }
        else pointEntries = MultiPointFit.ReadEntries(context, cancellationToken, minimumCount: 0);
        if (pointEntries.Length < 2)
            return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                "line", fitMethod, pointEntries.Length, "insufficient-points", false, "none", meta));
        var points = pointEntries.Select(entry => entry.Point).ToArray();
        var nearCoincidentStats = AnalyzeNearCoincident(points, nearCoincidentTolerance, cancellationToken);
        var nearCoincidentPairs = nearCoincidentStats.PairCount;
        var nearCoincidentPoints = nearCoincidentStats.PointCount;
        var nearCoincident = nearCoincidentPairs > 0;
        var minPointSeparation = double.IsFinite(nearCoincidentStats.MinDistance) ? nearCoincidentStats.MinDistance : 0d;

        double[]? inputWeights = null;
        if (context.TryGetValue("weights", out var weightsValue))
        {
            var list = weightsValue.Require<IReadOnlyList<double>>("weights");
            if (list.Count != points.Length)
                throw new InvalidOperationException($"measure.fitLine weights count {list.Count} must match point count {points.Length}.");
            for (var i = 0; i < list.Count; i++)
            {
                if (!double.IsFinite(list[i]) || list[i] <= 0)
                    throw new InvalidOperationException("measure.fitLine weights must be finite and > 0.");
            }
            inputWeights = list.ToArray();
        }

        // 重复点会隐式增加权重：默认只报告，选择 dedupe 时按坐标去重后再拟合（权重按位置累加）。
        var distinctPoints = points.Distinct().ToArray();
        var duplicatePointCount = points.Length - distinctPoints.Length;
        VisionPoint2D[] fitPoints;
        double[]? fitWeights;
        if (duplicatePointPolicy == "dedupe")
        {
            var unique = new List<VisionPoint2D>();
            var sums = new List<double>();
            var indexByPoint = new Dictionary<VisionPoint2D, int>();
            for (var i = 0; i < points.Length; i++)
            {
                if (indexByPoint.TryGetValue(points[i], out var existing)) sums[existing] += inputWeights?[i] ?? 1;
                else
                {
                    indexByPoint[points[i]] = unique.Count;
                    unique.Add(points[i]);
                    sums.Add(inputWeights?[i] ?? 1);
                }
            }
            fitPoints = unique.ToArray();
            fitWeights = inputWeights is null ? null : sums.ToArray();
        }
        else
        {
            fitPoints = points;
            fitWeights = inputWeights;
        }
        if (fitPoints.Length < 2)
            return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                "line", fitMethod, points.Length, "coincident-points", true, "fewer-than-two-distinct-points", meta));

        // 阈值解析：新参数 seedInlierThreshold 优先；旧参数 seedInlierThresholdPx 继续兼容；
        // 都未设置时从点坐标噪声自动估计（单位无关），完全共线时回退旧的 2 默认值。
        string ResolveUnit(string fallback) => residualUnitRaw.Equals("auto", StringComparison.OrdinalIgnoreCase) ? fallback : residualUnitRaw;
        double seedThreshold;
        string seedThresholdSource;
        string residualUnit;
        if (thresholdParameter > 0)
        {
            seedThreshold = thresholdParameter;
            seedThresholdSource = "parameter";
            residualUnit = ResolveUnit("unitless");
        }
        else if (legacyThresholdParameter > 0)
        {
            seedThreshold = legacyThresholdParameter;
            seedThresholdSource = "parameter";
            residualUnit = "px";
        }
        else if (maxRms > 0)
        {
            seedThresholdSource = "maxRmsError";
            residualUnit = ResolveUnit("px");
            seedThreshold = string.Equals(residualUnit, "px", StringComparison.OrdinalIgnoreCase) ? Math.Max(maxRms, 0.75) : maxRms;
        }
        else
        {
            var estimated = LineFittingMethods.EstimateResidualThreshold(fitPoints, cancellationToken);
            if (estimated is > 0)
            {
                seedThreshold = estimated.Value;
                seedThresholdSource = "auto";
                residualUnit = ResolveUnit("unitless");
            }
            else
            {
                seedThreshold = 2;
                seedThresholdSource = "default";
                residualUnit = ResolveUnit("px");
            }
        }

        if (maxLines > 1 && thresholdParameter <= 0 && legacyThresholdParameter <= 0 && maxRms <= 0 && fitPoints.Length >= 2)
        {
            // Auto threshold on a mixed multi-line point set can be inflated by the inter-line gap;
            // cap it by 2% of the point-set diagonal so parallel edges remain separate consensus sets.
            var minX = fitPoints.Min(p => p.X); var maxX = fitPoints.Max(p => p.X);
            var minY = fitPoints.Min(p => p.Y); var maxY = fitPoints.Max(p => p.Y);
            var diagonal = Math.Sqrt((maxX - minX) * (maxX - minX) + (maxY - minY) * (maxY - minY));
            var multiLineCap = Math.Max(0.25, 0.02 * diagonal);
            if (seedThreshold > multiLineCap)
            {
                seedThreshold = multiLineCap;
                seedThresholdSource = "auto-multiline-cap";
            }
        }

        var useLegacyPath = VisionAlgorithmRuntime.SupportsJLVision
            && fitMethod == "tukey" && fitWeights is null && maxLines == 1;
        LineFittingMethods.Result fitResult;
        MultiLineSelection? multiLineSelection = null;
        if (maxLines > 1)
        {
            var selection = SelectMultipleLines(fitPoints, fitWeights, fitMethod, seedThreshold, maxLines,
                maxIterations, ransacConfidence, randomSeed, expectedAngleDeg, angleToleranceDeg, expectedPosition,
                minimumLineSeparation, lineSelection, cancellationToken);
            if (selection.Candidates.Count == 0)
                throw new InvalidOperationException("measure.fitLine could not extract any line candidate from the input points.");
            fitResult = selection.Selected;
            multiLineSelection = selection;
            useLegacyPath = false;
        }
        else if (useLegacyPath)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var detail = MultiPointFit.LineFitDetailed(fitPoints, cancellationToken, seedThreshold);
            stopwatch.Stop();
            var ldx = detail.Line.End.X - detail.Line.Start.X;
            var ldy = detail.Line.End.Y - detail.Line.Start.Y;
            var llen = double.Hypot(ldx, ldy);
            if (!double.IsFinite(llen) || llen < 1e-12) throw new InvalidOperationException("JLVision line fit is degenerate.");
            fitResult = LineFittingMethods.BuildResult(fitPoints, null, detail.Line.Start.X, detail.Line.Start.Y, ldx / llen, ldy / llen,
                detail.InlierLimit, "tukey", detail.Iterations, stopwatch.Elapsed.TotalMilliseconds,
                fixedMask: detail.InlierMask, fixedLine: detail.Line, cancellationToken: cancellationToken);
        }
        else
        {
            if (!LineFittingMethods.TryFit(fitPoints, new LineFittingMethods.Options(
                fitMethod, seedThreshold, fitWeights, maxIterations, ransacConfidence, randomSeed),
                out var triedResult, out var lineFailureReason, out var lineDegenerate, cancellationToken))
            {
                return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                    "line", fitMethod, points.Length, lineFailureReason, lineDegenerate,
                    lineDegenerate ? lineFailureReason : "none", meta));
            }
            fitResult = triedResult!;
        }
        var line = fitResult.Line;
        if (!double.IsFinite(fitResult.RmsError) || !double.IsFinite(fitResult.MaxError))
            return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                "line", fitMethod, points.Length, "non-finite-result", true, "non-finite-residuals", meta));
        var allPointRms = MultiPointFit.AllPointRms(fitPoints, line, cancellationToken);

        var outliers = fitPoints.Length - fitResult.InlierCount;
        var inlierRatio = fitPoints.Length == 0 ? 0 : (double)fitResult.InlierCount / fitPoints.Length;
        var outlierRatio = fitPoints.Length == 0 ? 0 : (double)outliers / fitPoints.Length;
        var (found, reason, gatesEnabled) = MultiPointFit.EvaluateGates(fitResult.RmsError, fitResult.InlierCount, fitPoints.Length, effectiveMaxResidualLimit, effectiveMinValidPoints, minInlierRatio);
        var geometryGatesEnabled = minSpan > 0 || maxError > 0 || effectiveMaxOutlierRatio > 0 || minDirectionConfidence > 0 || maxConditionNumber > 0
            || expectedAngleDeg.HasValue && angleToleranceDeg > 0;
        if (found && multiLineSelection is { ExpectedAngleMatched: false })
        {
            found = false; reason = "no-line-matches-expected-angle";
        }
        else if (found)
        {
            if (maxError > 0 && fitResult.MaxError > maxError + 1e-12) { found = false; reason = "max-error-exceeded"; }
            else if (effectiveMaxOutlierRatio > 0 && outlierRatio > effectiveMaxOutlierRatio + 1e-12) { found = false; reason = "outlier-ratio-exceeded"; }
            else if (minSpan > 0 && fitResult.SupportSpan < minSpan - 1e-9) { found = false; reason = "span-insufficient"; }
            else if (maxConditionNumber > 0 && fitResult.ConditionNumber > maxConditionNumber) { found = false; reason = "condition-number-exceeded"; }
            else if (minDirectionConfidence > 0 && fitResult.Confidence < minDirectionConfidence - 1e-12) { found = false; reason = "direction-confidence-insufficient"; }
        }
        gatesEnabled = gatesEnabled || geometryGatesEnabled;

        // 7.2 方向连续性：先按策略定向，再显式化 angle/angleMod180/directionSign 与法向量。
        var directionResolution = ApplyDirectionPolicy(line, directionPolicy, directionReferenceVector);
        line = directionResolution.Line;
        fitResult = fitResult with { Line = line };
        var angleMod180 = VisionTransform2D.NormalizeAngleDeg(line.AngleDeg) % 180;
        if (angleMod180 < 0) angleMod180 += 180;
        // 极性按输入点序（首点→末点）在最终定向方向上的投影判定；legacy 策略下与旧行为一致。
        var dx = line.End.X - line.Start.X; var dy = line.End.Y - line.Start.Y;
        var length = double.Hypot(dx, dy);
        if (!(length > 1e-12) || !double.IsFinite(length)) throw new InvalidOperationException("measure.fitLine produced a degenerate line.");
        var axial = ((points[^1].X - points[0].X) * dx + (points[^1].Y - points[0].Y) * dy) / length;
        var directionSign = axial >= 0 ? 1 : -1;
        var lineOffset = CanonicalLineOffset(line);
        var endpointSource = useLegacyPath ? "legacy-jlvision-line"
            : maxLines > 1 ? "multi-line-inlier-projection-extent" : "inlier-projection-extent";
        var evaluationState = !gatesEnabled ? "not-evaluated" : found ? "pass" : "fail";
        var morphology = AnalyzeResidualMorphology(fitPoints, line, fitResult, maxEvidencePoints, cancellationToken);

        // Source indices are one-based input slot numbers (point1..point12) or one-based PointList positions.
        var evidenceClassificationThreshold = useLegacyPath ? seedThreshold : fitResult.InlierLimit;
        var evidence = new List<object>(pointEntries.Length);
        var evidenceInlierFlags = new bool[pointEntries.Length];
        var inlierSources = new List<int>();
        var outlierSources = new List<int>();
        var maxResidualValue = -1d;
        var maxResidualPoint = pointEntries[0].Point;
        var maxResidualSource = pointEntries[0].SourceIndex;
        for (var i = 0; i < pointEntries.Length; i++)
        {
            var entry = pointEntries[i];
            var sourceIndex = entry.SourceIndex;
            var point = entry.Point;
            var residual = Math.Abs((point.X - line.Start.X) * dy - (point.Y - line.Start.Y) * dx) / length;
            var isInlier = residual <= evidenceClassificationThreshold;
            evidenceInlierFlags[i] = isInlier;
            if (residual > maxResidualValue)
            {
                maxResidualValue = residual;
                maxResidualPoint = point;
                maxResidualSource = sourceIndex;
            }
            (isInlier ? inlierSources : outlierSources).Add(sourceIndex);
            evidence.Add(new
            {
                sourceIndex,
                sourcePort = hasPointList ? $"points[{sourceIndex - 1}]" : $"point{sourceIndex}",
                residual,
                isInlier
            });
        }
        var inlierSourcesJson = System.Text.Json.JsonSerializer.Serialize(inlierSources.Take(maxEvidencePoints).ToArray());
        var outlierSourcesJson = System.Text.Json.JsonSerializer.Serialize(outlierSources.Take(maxEvidencePoints).ToArray());
        var pointResidualsJson = System.Text.Json.JsonSerializer.Serialize(evidence.Take(maxEvidencePoints).ToArray());
        var evidenceTruncated = points.Length > maxEvidencePoints;
        var covarianceJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            method = fitResult.Method,
            unit = residualUnit,
            parameterization = "offsetAtWeightedCentroid,slope",
            sigma = fitResult.Sigma,
            offsetVariance = fitResult.OffsetVariance,
            slopeVariance = fitResult.SlopeVariance,
            offsetSlopeCovariance = fitResult.OffsetSlopeCovariance,
            covariance = new[]
            {
                new[] { fitResult.OffsetVariance, fitResult.OffsetSlopeCovariance },
                new[] { fitResult.OffsetSlopeCovariance, fitResult.SlopeVariance }
            },
            angleStdDevDeg = fitResult.AngleStdDevDeg,
            directionStdDevRad = fitResult.DirectionStdDevRad,
            lineOffsetStdDev = fitResult.LineOffsetStdDev,
            positionStdDev = fitResult.PositionStdDev,
            effectivePointCount = fitResult.EffectivePointCount,
            supportSpan = fitResult.SupportSpan,
            conditionNumber = fitResult.ConditionNumber
        });
        var lineCandidatesJson = multiLineSelection is null ? "[]" : System.Text.Json.JsonSerializer.Serialize(
            multiLineSelection.Candidates.Select(candidate => new
            {
                index = candidate.Index,
                selected = candidate.Selected,
                eligibleByExpectedAngle = candidate.Eligible,
                x1 = Math.Round(candidate.Result.Line.Start.X, 6),
                y1 = Math.Round(candidate.Result.Line.Start.Y, 6),
                x2 = Math.Round(candidate.Result.Line.End.X, 6),
                y2 = Math.Round(candidate.Result.Line.End.Y, 6),
                angleDeg = Math.Round(candidate.Result.Line.AngleDeg, 6),
                angleMod180 = Math.Round(candidate.AngleMod180, 6),
                signedOffset = Math.Round(candidate.SignedOffset, 6),
                angleErrorDeg = Math.Round(candidate.AngleErrorDeg, 6),
                positionError = Math.Round(candidate.PositionError, 6),
                lineScore = candidate.Score,
                inlierCount = candidate.Result.InlierCount,
                outlierCount = candidate.Result.PointCount - candidate.Result.InlierCount,
                pointCount = candidate.Result.PointCount,
                inlierRatio = Math.Round((double)candidate.Result.InlierCount / Math.Max(1, candidate.Result.PointCount), 6),
                rmsError = Math.Round(candidate.Result.RmsError, 6),
                maxError = Math.Round(candidate.Result.MaxError, 6),
                supportSpan = Math.Round(candidate.Result.SupportSpan, 6),
                confidence = Math.Round(candidate.Result.Confidence, 6),
                conditionNumber = Math.Round(candidate.Result.ConditionNumber, 6)
            }).ToArray());
        var selectedLineScore = multiLineSelection?.Candidates.FirstOrDefault(c => c.Selected)?.Score ?? 0d;

        var diag = CoordinateValidation.Diagnostics(Type,
            ("pointCount", points.Length), ("inlierCount", fitResult.InlierCount), ("outlierCount", outliers),
            ("inlierRatio", inlierRatio), ("outlierRatio", outlierRatio),
            ("rmsError", fitResult.RmsError), ("maxError", fitResult.MaxError), ("allPointRmsError", allPointRms),
            ("maxRmsError", maxRms), ("minInlierCount", minInlierCount), ("minInlierRatio", minInlierRatio),
            ("minSpan", minSpan), ("maxErrorGate", maxError), ("maxOutlierRatio", maxOutlierRatio),
            ("minDirectionConfidence", minDirectionConfidence), ("maxConditionNumber", maxConditionNumber),
            ("gatesEnabled", gatesEnabled), ("found", found), ("reason", reason), ("evaluationState", evaluationState),
            ("fitMethod", fitResult.Method),
            ("seedInlierThresholdPx", seedThreshold), ("seedInlierThreshold", seedThreshold), ("residualUnit", residualUnit),
            ("seedThresholdSource", seedThresholdSource),
            ("duplicatePointPolicy", duplicatePointPolicy), ("duplicatePointCount", duplicatePointCount),
            ("fitPointCount", fitPoints.Length),
            ("nearCoincident", nearCoincident), ("nearCoincidentTolerance", nearCoincidentTolerance),
            ("nearCoincidentPairCount", nearCoincidentPairs), ("nearCoincidentPointCount", nearCoincidentPoints),
            ("minPointSeparation", minPointSeparation),
            ("startPointX", line.Start.X), ("startPointY", line.Start.Y),
            ("endPointX", line.End.X), ("endPointY", line.End.Y), ("endpointSource", endpointSource),
            ("evidenceClassificationThresholdPx", seedThreshold),
            ("evidenceClassificationThreshold", evidenceClassificationThreshold), ("evidenceClassificationUnit", residualUnit),
            ("sourceIndexBase", 1),
            ("maxEvidencePoints", maxEvidencePoints), ("evidenceTruncated", evidenceTruncated),
            ("inlierSourceIndicesTruncated", inlierSources.Count > maxEvidencePoints),
            ("outlierSourceIndicesTruncated", outlierSources.Count > maxEvidencePoints),
            ("length", line.Length), ("angleDeg", line.AngleDeg), ("angleMod180", angleMod180), ("directionSign", directionSign),
            ("polarityKnown", true),
            ("angleStdDevDeg", fitResult.AngleStdDevDeg), ("lineOffsetStdDev", fitResult.LineOffsetStdDev),
            ("directionStdDevRad", fitResult.DirectionStdDevRad), ("positionStdDev", fitResult.PositionStdDev),
            ("confidence", fitResult.Confidence), ("effectivePointCount", fitResult.EffectivePointCount),
            ("supportSpan", fitResult.SupportSpan), ("supportMaxGap", fitResult.SupportMaxGap), ("normalSpread", fitResult.NormalSpread),
            ("conditionNumber", fitResult.ConditionNumber), ("fitIterations", fitResult.Iterations), ("fitElapsedMs", fitResult.ElapsedMs),
            ("maxResidualSourceIndex", maxResidualSource), ("maxResidual", maxResidualValue),
            ("maxLines", maxLines), ("lineSelection", lineSelection),
            ("lineCount", multiLineSelection?.Candidates.Count ?? 1), ("selectedLineIndex", multiLineSelection?.SelectedIndex ?? 0),
            ("expectedAngleDeg", expectedAngleDeg), ("angleToleranceDeg", angleToleranceDeg),
            ("expectedPosition", expectedPosition), ("minimumLineSeparation", minimumLineSeparation),
            ("expectedAngleMatched", multiLineSelection?.ExpectedAngleMatched ?? true),
            ("lineOffset", lineOffset),
            ("directionPolicy", directionPolicy), ("directionAngleDeg", directionResolution.DirectionAngleDeg),
            ("directionVectorX", directionResolution.Ux), ("directionVectorY", directionResolution.Uy),
            ("normalVectorX", directionResolution.Nx), ("normalVectorY", directionResolution.Ny),
            ("directionFlipped", directionResolution.Flipped), ("directionReferenceUsed", directionResolution.ReferenceUsed),
            ("residualPattern", morphology.Pattern), ("residualPatternSubtype", morphology.Subtype),
            ("residualPatternConfidence", morphology.Confidence), ("residualBimodality", morphology.Bimodality),
            ("residualCurvatureR2", morphology.CurvatureR2), ("residualNoiseSigma", morphology.NoiseSigma),
            ("residualMaxAdjacentJump", morphology.MaxAdjacentJump), ("residualLocalAnomalyCount", morphology.LocalAnomalyCount));

        var overlays = new List<VisionOverlay>();
        var ux = dx / length; var uy = dy / length;
        var nx = -uy; var ny = ux;
        overlays.Add(new("fitline-fit", VisionOverlayType.Line, X: line.Start.X, Y: line.Start.Y, X2: line.End.X, Y2: line.End.Y,
            Stroke: "#1677ff", StrokeWidth: 2.5, Label: "fit"));
        overlays.Add(new("fitline-support-span", VisionOverlayType.Line, X: line.Start.X, Y: line.Start.Y, X2: line.End.X, Y2: line.End.Y,
            Stroke: "#13c2c2", StrokeWidth: 1.5, Label: "support"));
        VisionOverlayPoint[] Band(double halfWidth) =>
        [
            new(line.Start.X + nx * halfWidth, line.Start.Y + ny * halfWidth),
            new(line.End.X + nx * halfWidth, line.End.Y + ny * halfWidth),
            new(line.End.X - nx * halfWidth, line.End.Y - ny * halfWidth),
            new(line.Start.X - nx * halfWidth, line.Start.Y - ny * halfWidth)
        ];
        overlays.Add(new("fitline-error-band", VisionOverlayType.Polygon, Points: Band(Math.Max(0, fitResult.RmsError)),
            Stroke: "#91d5ff", StrokeWidth: 1, Fill: "rgba(145, 213, 255, 0.18)", Label: "rms-band"));
        overlays.Add(new("fitline-confidence-band", VisionOverlayType.Polygon, Points: Band(1.96 * Math.Max(0, fitResult.LineOffsetStdDev)),
            Stroke: "#b37feb", StrokeWidth: 1, Fill: "rgba(179, 127, 235, 0.12)", Label: "95%-ci"));
        var overlayCount = Math.Min(pointEntries.Length, maxEvidencePoints);
        for (var i = 0; i < overlayCount; i++)
        {
            var entry = pointEntries[i];
            var isInlier = evidenceInlierFlags[i];
            overlays.Add(new($"fitline-{(isInlier ? "inlier" : "outlier")}-{entry.SourceIndex}", VisionOverlayType.Point,
                X: entry.Point.X, Y: entry.Point.Y,
                Stroke: isInlier ? "#52c41a" : "#f5222d", StrokeWidth: isInlier ? 2 : 3, Label: $"#{entry.SourceIndex}"));
        }
        overlays.Add(new("fitline-max-residual", VisionOverlayType.Point, X: maxResidualPoint.X, Y: maxResidualPoint.Y,
            Stroke: "#fa8c16", StrokeWidth: 3, Label: "max-residual"));
        if (multiLineSelection is not null)
        {
            foreach (var candidate in multiLineSelection.Candidates)
            {
                if (candidate.Selected) continue;
                overlays.Add(new VisionOverlay($"fitline-candidate-{candidate.Index}", VisionOverlayType.Line,
                    X: candidate.Result.Line.Start.X, Y: candidate.Result.Line.Start.Y,
                    X2: candidate.Result.Line.End.X, Y2: candidate.Result.Line.End.Y,
                    Stroke: "#597ef7", StrokeWidth: 1.5, Label: $"candidate {candidate.Index}"));
            }
        }

        var outputs = new Dictionary<string, VisionValue>
        {
            ["line"] = VisionValue.Line(line), ["length"] = VisionValue.Double(line.Length), ["angle"] = VisionValue.Double(line.AngleDeg),
            ["angleMod180"] = VisionValue.Double(angleMod180), ["directionSign"] = VisionValue.Integer(directionSign), ["polarityKnown"] = VisionValue.Boolean(true),
            ["rmsError"] = VisionValue.Double(fitResult.RmsError), ["maxError"] = VisionValue.Double(fitResult.MaxError), ["allPointRmsError"] = VisionValue.Double(allPointRms),
            ["inlierCount"] = VisionValue.Integer(fitResult.InlierCount), ["pointCount"] = VisionValue.Integer(points.Length), ["outlierCount"] = VisionValue.Integer(outliers),
            ["inlierRatio"] = VisionValue.Double(inlierRatio), ["outlierRatio"] = VisionValue.Double(outlierRatio),
            ["nearCoincident"] = VisionValue.Boolean(nearCoincident),
            ["nearCoincidentPairCount"] = VisionValue.Integer(nearCoincidentPairs),
            ["nearCoincidentPointCount"] = VisionValue.Integer(nearCoincidentPoints),
            ["nearCoincidentTolerance"] = VisionValue.Double(nearCoincidentTolerance),
            ["minPointSeparation"] = VisionValue.Double(minPointSeparation),
            ["startPoint"] = VisionValue.Point(line.Start), ["endPoint"] = VisionValue.Point(line.End),
            ["endpointSource"] = VisionValue.String(endpointSource),
            ["found"] = VisionValue.Boolean(found), ["reason"] = VisionValue.String(reason),
            ["duplicatePointCount"] = VisionValue.Integer(duplicatePointCount), ["fitPointCount"] = VisionValue.Integer(fitPoints.Length),
            ["duplicatePointPolicy"] = VisionValue.String(duplicatePointPolicy),
            ["inlierSourceIndicesJson"] = VisionValue.String(inlierSourcesJson),
            ["outlierSourceIndicesJson"] = VisionValue.String(outlierSourcesJson),
            ["pointResidualsJson"] = VisionValue.String(pointResidualsJson),
            ["evidenceTruncated"] = VisionValue.Boolean(evidenceTruncated),
            ["evidenceClassificationThresholdPx"] = VisionValue.Double(seedThreshold),
            ["evidenceClassificationThreshold"] = VisionValue.Double(evidenceClassificationThreshold),
            ["evidenceClassificationUnit"] = VisionValue.String(residualUnit),
            ["maxEvidencePoints"] = VisionValue.Integer(maxEvidencePoints),
            ["fitMethod"] = VisionValue.String(fitResult.Method),
            ["residualUnit"] = VisionValue.String(residualUnit),
            ["seedInlierThreshold"] = VisionValue.Double(seedThreshold),
            ["angleStdDev"] = VisionValue.Double(fitResult.AngleStdDevDeg),
            ["lineOffsetStdDev"] = VisionValue.Double(fitResult.LineOffsetStdDev),
            ["directionStdDev"] = VisionValue.Double(fitResult.DirectionStdDevRad),
            ["positionStdDev"] = VisionValue.Double(fitResult.PositionStdDev),
            ["confidence"] = VisionValue.Double(fitResult.Confidence),
            ["covarianceJson"] = VisionValue.String(covarianceJson),
            ["effectivePointCount"] = VisionValue.Double(fitResult.EffectivePointCount),
            ["supportSpan"] = VisionValue.Double(fitResult.SupportSpan),
            ["conditionNumber"] = VisionValue.Double(fitResult.ConditionNumber),
            ["fitIterations"] = VisionValue.Integer(fitResult.Iterations),
            ["fitElapsedMs"] = VisionValue.Double(fitResult.ElapsedMs),
            ["maxLines"] = VisionValue.Integer(maxLines), ["lineSelection"] = VisionValue.String(lineSelection),
            ["lineCount"] = VisionValue.Integer(multiLineSelection?.Candidates.Count ?? 1),
            ["selectedLineIndex"] = VisionValue.Integer(multiLineSelection?.SelectedIndex ?? 0),
            ["lineCandidatesJson"] = VisionValue.String(lineCandidatesJson),
            ["expectedAngleDeg"] = VisionValue.Double(expectedAngleDeg ?? 0d),
            ["angleToleranceDeg"] = VisionValue.Double(angleToleranceDeg),
            ["expectedPosition"] = VisionValue.Double(expectedPosition ?? 0d),
            ["minimumLineSeparation"] = VisionValue.Double(minimumLineSeparation),
            ["expectedAngleMatched"] = VisionValue.Boolean(multiLineSelection?.ExpectedAngleMatched ?? true),
            ["selectedLineScore"] = VisionValue.Double(selectedLineScore),
            ["lineOffset"] = VisionValue.Double(lineOffset),
            ["directionPolicy"] = VisionValue.String(directionPolicy),
            ["directionAngleDeg"] = VisionValue.Double(directionResolution.DirectionAngleDeg),
            ["directionVectorX"] = VisionValue.Double(directionResolution.Ux),
            ["directionVectorY"] = VisionValue.Double(directionResolution.Uy),
            ["normalVectorX"] = VisionValue.Double(directionResolution.Nx),
            ["normalVectorY"] = VisionValue.Double(directionResolution.Ny),
            ["directionFlipped"] = VisionValue.Boolean(directionResolution.Flipped),
            ["directionReferenceUsed"] = VisionValue.Boolean(directionResolution.ReferenceUsed),
            ["residualPattern"] = VisionValue.String(morphology.Pattern),
            ["residualMorphology"] = VisionValue.String(morphology.Pattern),
            ["residualShape"] = VisionValue.String(morphology.Pattern),
            ["residualPatternSubtype"] = VisionValue.String(morphology.Subtype),
            ["residualPatternConfidence"] = VisionValue.Double(morphology.Confidence),
            ["residualBimodality"] = VisionValue.Double(morphology.Bimodality),
            ["residualCurvatureR2"] = VisionValue.Double(morphology.CurvatureR2),
            ["residualMaxAdjacentJump"] = VisionValue.Double(morphology.MaxAdjacentJump),
            ["residualLocalAnomalyCount"] = VisionValue.Integer(morphology.LocalAnomalyCount),
            ["residualNoiseSigma"] = VisionValue.Double(morphology.NoiseSigma),
            ["residualAnalysisJson"] = VisionValue.String(morphology.Json),
            ["evaluationState"] = VisionValue.String(evaluationState), ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["pointCount"] = points.Length, ["length"] = line.Length, ["angleDeg"] = line.AngleDeg,
            ["angleMod180"] = Math.Round(angleMod180, 6), ["directionSign"] = directionSign,
            ["fitMethod"] = fitResult.Method,
            ["seedInlierThresholdPx"] = Math.Round(seedThreshold, 6), ["seedInlierThreshold"] = Math.Round(seedThreshold, 6),
            ["seedThresholdSource"] = seedThresholdSource, ["residualUnit"] = residualUnit,
            ["duplicatePointPolicy"] = duplicatePointPolicy, ["duplicatePointCount"] = duplicatePointCount, ["fitPointCount"] = fitPoints.Length,
            ["inlierSourceIndicesJson"] = inlierSourcesJson, ["outlierSourceIndicesJson"] = outlierSourcesJson,
            ["pointResidualsJson"] = pointResidualsJson, ["evidenceTruncated"] = evidenceTruncated,
            ["maxEvidencePoints"] = maxEvidencePoints,
            ["rmsError"] = Math.Round(fitResult.RmsError, 4), ["maxError"] = Math.Round(fitResult.MaxError, 4), ["allPointRmsError"] = Math.Round(allPointRms, 4),
            ["inlierCount"] = fitResult.InlierCount, ["inlierRatio"] = Math.Round(inlierRatio, 6),
            ["outlierRatio"] = Math.Round(outlierRatio, 6),
            ["nearCoincident"] = nearCoincident, ["nearCoincidentPairCount"] = nearCoincidentPairs,
            ["nearCoincidentPointCount"] = nearCoincidentPoints,
            ["minPointSeparation"] = Math.Round(minPointSeparation, 6),
            ["endpointSource"] = endpointSource,
            ["angleStdDev"] = Math.Round(fitResult.AngleStdDevDeg, 6), ["lineOffsetStdDev"] = Math.Round(fitResult.LineOffsetStdDev, 6),
            ["directionStdDev"] = Math.Round(fitResult.DirectionStdDevRad, 6), ["positionStdDev"] = Math.Round(fitResult.PositionStdDev, 6),
            ["confidence"] = Math.Round(fitResult.Confidence, 6), ["effectivePointCount"] = Math.Round(fitResult.EffectivePointCount, 6),
            ["supportSpan"] = Math.Round(fitResult.SupportSpan, 6), ["conditionNumber"] = Math.Round(fitResult.ConditionNumber, 6),
            ["fitIterations"] = fitResult.Iterations, ["fitElapsedMs"] = Math.Round(fitResult.ElapsedMs, 3),
            ["maxLines"] = maxLines, ["lineSelection"] = lineSelection,
            ["lineCount"] = multiLineSelection?.Candidates.Count ?? 1,
            ["selectedLineIndex"] = multiLineSelection?.SelectedIndex ?? 0,
            ["expectedAngleMatched"] = multiLineSelection?.ExpectedAngleMatched ?? true,
            ["lineOffset"] = Math.Round(lineOffset, 6),
            ["directionPolicy"] = directionPolicy,
            ["directionAngleDeg"] = Math.Round(directionResolution.DirectionAngleDeg, 6),
            ["directionFlipped"] = directionResolution.Flipped,
            ["residualPattern"] = morphology.Pattern, ["residualPatternSubtype"] = morphology.Subtype,
            ["residualPatternConfidence"] = morphology.Confidence, ["residualBimodality"] = morphology.Bimodality,
            ["residualCurvatureR2"] = morphology.CurvatureR2,
            ["found"] = found, ["reason"] = reason, ["evaluationState"] = evaluationState, ["diagnostics"] = diag
        };

        var unified = new UnifiedGeometryFitResult(
            GeometryType: "line",
            Found: found,
            Center: new UnifiedGeometryPoint(0.5 * (line.Start.X + line.End.X), 0.5 * (line.Start.Y + line.End.Y)),
            Radius: null,
            SemiMajor: null,
            SemiMinor: null,
            Angle: line.AngleDeg,
            Length: line.Length,
            StartPoint: new UnifiedGeometryPoint(line.Start.X, line.Start.Y),
            EndPoint: new UnifiedGeometryPoint(line.End.X, line.End.Y),
            Residual: fitResult.RmsError,
            MaxResidual: fitResult.MaxError,
            InlierRatio: inlierRatio,
            OutlierRatio: outlierRatio,
            Confidence: fitResult.Confidence,
            Uncertainty: new UnifiedGeometryUncertainty(
                fitResult.PositionStdDev,
                fitResult.PositionStdDev,
                Angle: fitResult.AngleStdDevDeg,
                Offset: fitResult.LineOffsetStdDev),
            PointCount: points.Length,
            InlierCount: fitResult.InlierCount,
            OutlierCount: outliers,
            MinValidPoints: effectiveMinValidPoints,
            MaxResidualLimit: effectiveMaxResidualLimit,
            FitMethod: fitResult.Method,
            IsDegenerate: false,
            DegenerateReason: "none",
            FailureReason: found ? "none" : reason,
            CoordinateSystem: meta.CoordinateSystem,
            CalibrationVersion: meta.CalibrationVersion,
            PointSource: meta.PointSource,
            RoiCropped: meta.RoiCropped);
        UnifiedGeometryFitHelper.ApplyToOutputsAndSummary(outputs, summary, unified);

        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
    }

    /// <summary>
    /// 近重合点检查：用网格统计间距 ≤ tolerance 的点对与涉及点数，并用平面扫描求最近点对距离。
    /// tolerance=0 只关闭网格配对统计（精确重复点仍由 duplicatePointCount 单独报告）。
    /// </summary>
    private static (double MinDistance, int PairCount, int PointCount) AnalyzeNearCoincident(
        VisionPoint2D[] points, double tolerance, CancellationToken cancellationToken)
    {
        var n = points.Length;
        if (n < 2) return (double.PositiveInfinity, 0, 0);
        var pairCount = 0;
        var involved = new bool[n];
        if (tolerance > 0)
        {
            var cells = new Dictionary<(long X, long Y), List<int>>();
            for (var i = 0; i < n; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var scaledX = points[i].X / tolerance;
                var scaledY = points[i].Y / tolerance;
                if (!double.IsFinite(scaledX) || !double.IsFinite(scaledY) ||
                    Math.Abs(scaledX) > 1e15 || Math.Abs(scaledY) > 1e15) continue;
                var cellX = (long)Math.Floor(scaledX);
                var cellY = (long)Math.Floor(scaledY);
                for (var dx = -1; dx <= 1; dx++)
                for (var dy = -1; dy <= 1; dy++)
                {
                    if (!cells.TryGetValue((cellX + dx, cellY + dy), out var bucket)) continue;
                    foreach (var j in bucket)
                    {
                        if (DistanceSquared(points[i], points[j]) > tolerance * tolerance) continue;
                        pairCount++;
                        involved[i] = true;
                        involved[j] = true;
                    }
                }
                if (!cells.TryGetValue((cellX, cellY), out var own)) cells[(cellX, cellY)] = own = new List<int>();
                own.Add(i);
            }
        }
        var pointCount = 0;
        for (var i = 0; i < involved.Length; i++)
            if (involved[i]) pointCount++;

        var order = Enumerable.Range(0, n).OrderBy(i => points[i].X).ThenBy(i => points[i].Y).ToArray();
        var bestSquared = DistanceSquared(points[order[0]], points[order[1]]);
        var active = new SortedSet<(double Y, int Index)>();
        var left = 0;
        for (var right = 0; right < n; right++)
        {
            if ((right & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var current = points[order[right]];
            var limit = Math.Sqrt(bestSquared);
            while (left < right && current.X - points[order[left]].X > limit)
            {
                active.Remove((points[order[left]].Y, order[left]));
                left++;
            }
            foreach (var item in active.GetViewBetween((current.Y - limit, int.MinValue), (current.Y + limit, int.MaxValue)))
            {
                var d2 = DistanceSquared(current, points[item.Index]);
                if (d2 < bestSquared) bestSquared = d2;
            }
            active.Add((current.Y, order[right]));
        }
        return (Math.Sqrt(bestSquared), pairCount, pointCount);
    }

    private static double DistanceSquared(VisionPoint2D a, VisionPoint2D b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }
}
