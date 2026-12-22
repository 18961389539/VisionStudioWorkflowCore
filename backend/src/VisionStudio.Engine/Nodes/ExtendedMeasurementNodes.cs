using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed class CircleSpacingNode : IVisionNodeExecutor
{
    public string Type => "measure.circleSpacing";
    private const int MaxCircles = 256;

    private readonly record struct CircleEntry(VisionCircle Circle, int InputIndex);

    private sealed record PairGeometry(
        double CenterDistance, double EdgeDistance, bool GapValid, double? Gap, double GapUncertainty,
        string Relation, bool Contained, bool DisksIntersect, bool BoundariesIntersect, bool Overlapping,
        bool HasPointCircle, bool PointCircleAllowed, double EffectiveTolerance,
        double ExternalGap, double InternalGap, bool InternalTangent,
        double TangentBandLow, double TangentBandHigh, double? GapConfidenceLower, double? GapConfidenceUpper,
        double CenterDistanceUncertainty, double DirectionAngleDeg, double DirectionDeg360,
        double DirectionUnitX, double DirectionUnitY, bool DirectionDefined);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        // 相切判据必须是可解释的长度公差：1e-9 px 远小于拟合/标定不确定度，
        // 会让本应相切的结果因数值噪声跳到 overlapping/separate。
        var tolerance = node.GetDouble("relationTolerancePx", 1e-6);
        if (!double.IsFinite(tolerance) || tolerance is < 0 or > 1)
            throw new InvalidOperationException("measure.circleSpacing relationTolerancePx must be finite within 0..1 px.");
        // 拟合不确定度必须参与相切/间隙判定：半径与圆心的拟合误差直接传播到间隙。
        var centerUncertainty = node.GetDouble("centerUncertaintyPx", 0);
        var radiusUncertainty = node.GetDouble("radiusUncertaintyPx", 0);
        if (!double.IsFinite(centerUncertainty) || centerUncertainty < 0
            || !double.IsFinite(radiusUncertainty) || radiusUncertainty < 0)
            throw new InvalidOperationException("measure.circleSpacing centerUncertaintyPx/radiusUncertaintyPx must be finite and >= 0.");
        var zeroRadiusPolicy = (node.GetString("zeroRadiusPolicy", "reject") ?? "reject").Trim().ToLowerInvariant();
        if (zeroRadiusPolicy is not ("allowpointcircle" or "reject"))
            throw new InvalidOperationException("measure.circleSpacing zeroRadiusPolicy must be allowPointCircle or reject.");

        var spacingModeRaw = (node.GetString("spacingMode", "auto") ?? "auto").Trim().ToLowerInvariant();
        if (spacingModeRaw is not ("auto" or "pair" or "nearest" or "index" or "adjacent"))
            throw new InvalidOperationException("measure.circleSpacing spacingMode must be auto, pair, nearest, index or adjacent.");
        var sortByRaw = (node.GetString("sortBy", "input") ?? "input").Trim().ToLowerInvariant();
        if (sortByRaw is not ("input" or "x" or "y" or "radius" or "axis"))
            throw new InvalidOperationException("measure.circleSpacing sortBy must be input, x, y, radius or axis.");
        var sortDescending = node.GetBool("sortDescending", false);
        var arrayDirectionDeg = node.GetDouble("arrayDirectionDeg", 0);
        if (!double.IsFinite(arrayDirectionDeg))
            throw new InvalidOperationException("measure.circleSpacing arrayDirectionDeg must be finite.");
        var indexA = node.GetInt("indexA", 0);
        var indexB = node.GetInt("indexB", 1);
        if (indexA is < 0 or > 1000000 || indexB is < 0 or > 1000000)
            throw new InvalidOperationException("measure.circleSpacing indexA/indexB must be non-negative integers within 0..1000000.");

        var fromJson = context.TryGetValue("circlesJson", out var circlesJsonValue);
        List<CircleEntry> entries;
        if (fromJson)
        {
            entries = ParseCirclesJson(circlesJsonValue.Require<string>("circlesJson"));
        }
        else
        {
            var hasA = context.TryGetValue("circleA", out var circleAValue);
            var hasB = context.TryGetValue("circleB", out var circleBValue);
            if (!hasA && !hasB)
                throw new InvalidOperationException("measure.circleSpacing requires at least 2 circles: connect circleA and circleB, or circlesJson with at least 2 entries.");
            if (!hasA || !hasB)
                throw new InvalidOperationException("measure.circleSpacing requires at least 2 circles: both circleA and circleB must be connected (one is missing).");
            var legacyA = circleAValue.Require<VisionCircle>("circleA");
            var legacyB = circleBValue.Require<VisionCircle>("circleB");
            ValidateCircle(legacyA, "circleA");
            ValidateCircle(legacyB, "circleB");
            entries = new List<CircleEntry> { new(legacyA, 0), new(legacyB, 1) };
        }
        if (entries.Count < 2)
            throw new InvalidOperationException($"measure.circleSpacing requires at least 2 circles (got {entries.Count}).");
        if (entries.Count > MaxCircles)
            throw new InvalidOperationException($"measure.circleSpacing supports at most {MaxCircles} circles (got {entries.Count}).");

        var ordered = SortEntries(entries, sortByRaw, sortDescending, arrayDirectionDeg);
        var circleCount = ordered.Count;
        var allPairs = new List<(int IndexA, int IndexB, PairGeometry Geometry)>();
        for (var i = 0; i < circleCount; i++)
        for (var j = i + 1; j < circleCount; j++)
            allPairs.Add((i, j, ComputePair(ordered[i].Circle, ordered[j].Circle,
                tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy)));

        var adjacentPairs = new List<(int IndexA, int IndexB, PairGeometry Geometry)>();
        for (var i = 0; i + 1 < circleCount; i++)
            adjacentPairs.Add((i, i + 1, ComputePair(ordered[i].Circle, ordered[i + 1].Circle,
                tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy)));

        var resolvedSpacingMode = spacingModeRaw == "auto" ? (fromJson ? "nearest" : "pair") : spacingModeRaw;
        int selectedIndexA, selectedIndexB;
        string selectionRule;
        if (resolvedSpacingMode == "nearest")
        {
            var best = allPairs.OrderBy(pair => pair.Geometry.CenterDistance).ThenBy(pair => pair.IndexA).ThenBy(pair => pair.IndexB).First();
            selectedIndexA = best.IndexA;
            selectedIndexB = best.IndexB;
            selectionRule = "nearest-center-distance";
        }
        else if (resolvedSpacingMode == "adjacent")
        {
            if (indexA >= circleCount - 1)
                throw new InvalidOperationException(
                    $"measure.circleSpacing adjacent mode requires 0 <= indexA < circleCount - 1 (circleCount={circleCount}, indexA={indexA}).");
            selectedIndexA = indexA;
            selectedIndexB = indexA + 1;
            selectionRule = "adjacent-index";
        }
        else
        {
            if (indexA >= circleCount || indexB >= circleCount)
                throw new InvalidOperationException(
                    $"measure.circleSpacing specified index out of range (circleCount={circleCount}, indexA={indexA}, indexB={indexB}).");
            if (indexA == indexB)
                throw new InvalidOperationException($"measure.circleSpacing indexA and indexB must be distinct (both {indexA}).");
            selectedIndexA = indexA;
            selectedIndexB = indexB;
            selectionRule = resolvedSpacingMode == "pair" ? "pair-indices" : "specified-index";
        }

        var selectedEntryA = ordered[selectedIndexA];
        var selectedEntryB = ordered[selectedIndexB];
        var selected = ComputePair(selectedEntryA.Circle, selectedEntryB.Circle,
            tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy);
        var a = selectedEntryA.Circle;
        var b = selectedEntryB.Circle;
        var centers = selected.CenterDistance;
        if (!double.IsFinite(centers)) throw new InvalidOperationException("measure.circleSpacing produced non-finite output.");
        var gap = selected.Gap;
        var gapValid = selected.GapValid;
        var gapUncertainty = selected.GapUncertainty;
        var effectiveTolerance = selected.EffectiveTolerance;
        var externalGap = selected.ExternalGap;
        var internalGap = selected.InternalGap;
        var internalTangent = selected.InternalTangent;
        var boundariesIntersect = selected.BoundariesIntersect;
        var contained = selected.Contained;
        var disksIntersect = selected.DisksIntersect;
        var relation = selected.Relation;
        var hasPointCircle = selected.HasPointCircle;
        var pointCircleAllowed = selected.PointCircleAllowed;
        var gapConfidenceLower = selected.GapConfidenceLower;
        var gapConfidenceUpper = selected.GapConfidenceUpper;
        var tangentBandLow = selected.TangentBandLow;
        var tangentBandHigh = selected.TangentBandHigh;
        var centerDistanceUncertainty = selected.CenterDistanceUncertainty;

        // 门限独立的可选间隙/中心距判定：几何关系始终输出，公差语义不污染 gap 的物理含义。
        var minGap = node.GetDouble("minGap", 0);
        var maxGap = node.GetDouble("maxGap", 0);
        var maxCenterDistance = node.GetDouble("maxCenterDistance", 0);
        if (!double.IsFinite(minGap) || minGap < 0 || !double.IsFinite(maxGap) || maxGap < 0 ||
            !double.IsFinite(maxCenterDistance) || maxCenterDistance < 0)
            throw new InvalidOperationException("measure.circleSpacing minGap/maxGap/maxCenterDistance must be finite and >= 0 (0 disables each).");
        if (maxGap > 0 && minGap > maxGap)
            throw new InvalidOperationException("measure.circleSpacing minGap must not exceed maxGap.");
        var toleranceEnabled = minGap > 0 || maxGap > 0 || maxCenterDistance > 0;
        var gapGatesEnabled = minGap > 0 || maxGap > 0;
        var withinTolerance = false;
        var denseResampleRequired = false;
        string toleranceReason;
        if (!toleranceEnabled) toleranceReason = "not-evaluated";
        else if (maxCenterDistance > 0 && centers > maxCenterDistance + 1e-9) toleranceReason = "center-distance-exceeded";
        // 内含/相切时 gap 无物理意义，配置了间隙门限就必须显式失败，不能把缺失值当合格。
        else if (gapGatesEnabled && gap is null) toleranceReason = "gap-undefined";
        else if (minGap > 0 && gap is { } gMin && gMin < minGap - 1e-9) toleranceReason = "gap-below-minimum";
        else if (maxGap > 0 && gap is { } gMax && gMax > maxGap + 1e-9) toleranceReason = "gap-above-maximum";
        else
        {
            // 原始值在限内但不确定度区间越限：不能直接放行，要求提高拟合质量/复测。
            var centerUncertaintyExceeded = maxCenterDistance > 0 && centers + centerDistanceUncertainty > maxCenterDistance + 1e-9;
            var minGapUncertaintyExceeded = minGap > 0 && gapConfidenceLower is { } low && low < minGap - 1e-9;
            var maxGapUncertaintyExceeded = maxGap > 0 && gapConfidenceUpper is { } high && high > maxGap + 1e-9;
            if (centerUncertaintyExceeded || minGapUncertaintyExceeded || maxGapUncertaintyExceeded)
            {
                denseResampleRequired = true;
                toleranceReason = "uncertainty-exceeds-limits";
            }
            else { withinTolerance = true; toleranceReason = "ok"; }
        }
        var evaluationState = !toleranceEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";

        // 批量统计：全部无序圆对的最大/最小圆心距与边缘距离。
        var pairCenterDistances = allPairs.Select(pair => pair.Geometry.CenterDistance).ToArray();
        var pairEdgeDistances = allPairs.Select(pair => pair.Geometry.EdgeDistance).ToArray();
        var minPairCenterDistance = pairCenterDistances.Min();
        var maxPairCenterDistance = pairCenterDistances.Max();
        var minPairEdgeDistance = pairEdgeDistances.Min();
        var maxPairEdgeDistance = pairEdgeDistances.Max();
        var validGapValues = allPairs.Where(pair => pair.Geometry.GapValid && pair.Geometry.Gap.HasValue)
            .Select(pair => pair.Geometry.Gap!.Value).ToArray();
        // 阵列节距统计：按排序后相邻圆对计算圆心节距与边缘节距。
        var adjacencyCenterPitches = adjacentPairs.Select(pair => pair.Geometry.CenterDistance).ToArray();
        var adjacencyEdgePitches = adjacentPairs.Select(pair => pair.Geometry.EdgeDistance).ToArray();
        var centerPitchStats = ComputeStats(adjacencyCenterPitches);
        var edgePitchStats = ComputeStats(adjacencyEdgePitches);
        var arrayPitchCv = centerPitchStats.Mean > 1e-12 ? centerPitchStats.StdDev / centerPitchStats.Mean : 0;
        var directionSumX = 0d; var directionSumY = 0d; var directionCount = 0;
        foreach (var pair in adjacentPairs)
        {
            if (!pair.Geometry.DirectionDefined) continue;
            directionSumX += pair.Geometry.DirectionUnitX;
            directionSumY += pair.Geometry.DirectionUnitY;
            directionCount++;
        }
        var arrayDirectionCoherence = directionCount > 0 ? MeasurementMath.Hypot(directionSumX, directionSumY) / directionCount : 0;
        var arrayDirectionDefined = directionCount > 0 && arrayDirectionCoherence > 1e-9;
        var arrayDirectionDegValue = arrayDirectionDefined
            ? NormalizeAngle360(Math.Atan2(directionSumY, directionSumX) * 180 / Math.PI) : 0;

        var sortedIndicesJson = JsonSerializer.Serialize(ordered.Select(entry => entry.InputIndex).ToArray());
        var orderedCirclesJson = JsonSerializer.Serialize(ordered.Select((entry, index) => new
        {
            index,
            inputIndex = entry.InputIndex,
            x = Math.Round(entry.Circle.X, 6),
            y = Math.Round(entry.Circle.Y, 6),
            radius = Math.Round(entry.Circle.Radius, 6)
        }).ToArray());
        var pairsJson = JsonSerializer.Serialize(allPairs.Select(pair => PairRow(pair.IndexA, pair.IndexB, ordered, pair.Geometry)).ToArray());
        var adjacentPairsJson = JsonSerializer.Serialize(adjacentPairs.Select(pair => PairRow(pair.IndexA, pair.IndexB, ordered, pair.Geometry)).ToArray());
        var nearestNeighbors = BuildNearestNeighbors(ordered, tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy);
        var nearestNeighborsJson = JsonSerializer.Serialize(nearestNeighbors);

        var diag = CoordinateValidation.Diagnostics(Type, ("centerDistance", centers), ("gap", gap), ("gapValid", gapValid),
            ("edgeDistance", selected.EdgeDistance), ("relation", relation),
            ("contained", contained), ("disksIntersect", disksIntersect), ("boundariesIntersect", boundariesIntersect),
            ("internalTangent", internalTangent), ("relationTolerancePx", tolerance),
            ("centerUncertaintyPx", centerUncertainty), ("radiusUncertaintyPx", radiusUncertainty),
            ("gapUncertaintyPx", gapUncertainty), ("effectiveRelationTolerancePx", effectiveTolerance),
            ("tangentBandLow", tangentBandLow), ("tangentBandHigh", tangentBandHigh),
            ("gapConfidenceLower", gapConfidenceLower), ("gapConfidenceUpper", gapConfidenceUpper),
            ("centerDistanceUncertaintyPx", centerDistanceUncertainty),
            ("denseResampleRequired", denseResampleRequired),
            ("externalGap", externalGap), ("internalGap", internalGap), ("radiusA", a.Radius), ("radiusB", b.Radius),
            ("minGap", minGap), ("maxGap", maxGap), ("maxCenterDistance", maxCenterDistance),
            ("toleranceEnabled", toleranceEnabled), ("withinTolerance", withinTolerance),
            ("hasPointCircle", hasPointCircle), ("zeroRadiusPolicy", zeroRadiusPolicy),
            ("pointCircleAllowed", pointCircleAllowed),
            ("gapDefinition", "centerDistance - radiusA - radiusB; only for non-contained, non-intersecting circles (allowed point circles included)"),
            ("spacingMode", resolvedSpacingMode), ("selectionRule", selectionRule),
            ("sortBy", sortByRaw), ("sortDescending", sortDescending), ("circleCount", circleCount),
            ("pairCount", allPairs.Count), ("indexA", selectedIndexA), ("indexB", selectedIndexB),
            ("inputIndexA", selectedEntryA.InputIndex), ("inputIndexB", selectedEntryB.InputIndex),
            ("directionAngleDeg", selected.DirectionAngleDeg), ("directionDeg360", selected.DirectionDeg360),
            ("minPairCenterDistance", minPairCenterDistance), ("maxPairCenterDistance", maxPairCenterDistance),
            ("minPairEdgeDistance", minPairEdgeDistance), ("maxPairEdgeDistance", maxPairEdgeDistance),
            ("validGapPairCount", validGapValues.Length),
            ("arrayPitchCount", adjacentPairs.Count), ("arrayPitchMean", centerPitchStats.Mean),
            ("arrayPitchMin", centerPitchStats.Min), ("arrayPitchMax", centerPitchStats.Max),
            ("arrayPitchStdDev", centerPitchStats.StdDev), ("arrayPitchRange", centerPitchStats.Range),
            ("arrayDirectionDeg", arrayDirectionDegValue), ("arrayDirectionDefined", arrayDirectionDefined),
            ("arrayDirectionCoherence", arrayDirectionCoherence),
            ("reason", toleranceReason), ("evaluationState", evaluationState));

        var outputs = new Dictionary<string, VisionValue> {
            ["centerDistance"] = VisionValue.Double(centers),
            ["edgeDistance"] = VisionValue.Double(selected.EdgeDistance),
            ["centerPitch"] = VisionValue.Double(centers),
            ["edgePitch"] = VisionValue.Double(selected.EdgeDistance),
            ["gapValid"] = VisionValue.Boolean(gapValid),
            ["hasPointCircle"] = VisionValue.Boolean(hasPointCircle),
            ["zeroRadiusPolicy"] = VisionValue.String(zeroRadiusPolicy == "allowpointcircle" ? "allowPointCircle" : "reject"),
            ["pointCircleAllowed"] = VisionValue.Boolean(pointCircleAllowed),
            ["gapDefinition"] = VisionValue.String("centerDistance - radiusA - radiusB; only for non-contained, non-intersecting circles (allowed point circles included)"),
            ["relation"] = VisionValue.String(relation), ["overlapping"] = VisionValue.Boolean(disksIntersect && !boundariesIntersect),
            ["disksIntersect"] = VisionValue.Boolean(disksIntersect), ["boundariesIntersect"] = VisionValue.Boolean(boundariesIntersect),
            ["contained"] = VisionValue.Boolean(contained),
            ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled), ["withinTolerance"] = VisionValue.Boolean(withinTolerance),
            ["reason"] = VisionValue.String(toleranceReason), ["evaluationState"] = VisionValue.String(evaluationState),
            ["centerUncertaintyPx"] = VisionValue.Double(centerUncertainty),
            ["radiusUncertaintyPx"] = VisionValue.Double(radiusUncertainty),
            ["gapUncertaintyPx"] = VisionValue.Double(gapUncertainty),
            ["effectiveRelationTolerancePx"] = VisionValue.Double(effectiveTolerance),
            ["tangentBandLow"] = VisionValue.Double(tangentBandLow),
            ["tangentBandHigh"] = VisionValue.Double(tangentBandHigh),
            ["denseResampleRequired"] = VisionValue.Boolean(denseResampleRequired),
            ["directionAngleDeg"] = VisionValue.Double(selected.DirectionAngleDeg),
            ["directionDeg360"] = VisionValue.Double(selected.DirectionDeg360),
            ["directionUnitX"] = VisionValue.Double(selected.DirectionUnitX),
            ["directionUnitY"] = VisionValue.Double(selected.DirectionUnitY),
            ["directionDefined"] = VisionValue.Boolean(selected.DirectionDefined),
            ["spacingMode"] = VisionValue.String(resolvedSpacingMode),
            ["selectionRule"] = VisionValue.String(selectionRule),
            ["sortBy"] = VisionValue.String(sortByRaw), ["sortDescending"] = VisionValue.Boolean(sortDescending),
            ["circleCount"] = VisionValue.Integer(circleCount), ["pairCount"] = VisionValue.Integer(allPairs.Count),
            ["indexA"] = VisionValue.Integer(selectedIndexA), ["indexB"] = VisionValue.Integer(selectedIndexB),
            ["inputIndexA"] = VisionValue.Integer(selectedEntryA.InputIndex), ["inputIndexB"] = VisionValue.Integer(selectedEntryB.InputIndex),
            ["sortedIndicesJson"] = VisionValue.String(sortedIndicesJson),
            ["orderedCirclesJson"] = VisionValue.String(orderedCirclesJson),
            ["pairsJson"] = VisionValue.String(pairsJson),
            ["adjacentPairsJson"] = VisionValue.String(adjacentPairsJson),
            ["nearestNeighborsJson"] = VisionValue.String(nearestNeighborsJson),
            ["minPairCenterDistance"] = VisionValue.Double(minPairCenterDistance),
            ["maxPairCenterDistance"] = VisionValue.Double(maxPairCenterDistance),
            ["minPairEdgeDistance"] = VisionValue.Double(minPairEdgeDistance),
            ["maxPairEdgeDistance"] = VisionValue.Double(maxPairEdgeDistance),
            ["minSpacing"] = VisionValue.Double(minPairCenterDistance),
            ["maxSpacing"] = VisionValue.Double(maxPairCenterDistance),
            ["validGapPairCount"] = VisionValue.Integer(validGapValues.Length),
            ["arrayPitchCount"] = VisionValue.Integer(adjacentPairs.Count),
            ["arrayPitchMean"] = VisionValue.Double(centerPitchStats.Mean),
            ["arrayPitchMin"] = VisionValue.Double(centerPitchStats.Min),
            ["arrayPitchMax"] = VisionValue.Double(centerPitchStats.Max),
            ["arrayPitchStdDev"] = VisionValue.Double(centerPitchStats.StdDev),
            ["arrayPitchRange"] = VisionValue.Double(centerPitchStats.Range),
            ["arrayEdgePitchMean"] = VisionValue.Double(edgePitchStats.Mean),
            ["arrayEdgePitchMin"] = VisionValue.Double(edgePitchStats.Min),
            ["arrayEdgePitchMax"] = VisionValue.Double(edgePitchStats.Max),
            ["arrayEdgePitchStdDev"] = VisionValue.Double(edgePitchStats.StdDev),
            ["arrayEdgePitchRange"] = VisionValue.Double(edgePitchStats.Range),
            ["arrayPitchCoefficientOfVariation"] = VisionValue.Double(arrayPitchCv),
            ["arrayDirectionDeg"] = VisionValue.Double(arrayDirectionDegValue),
            ["arrayDirectionCoherence"] = VisionValue.Double(arrayDirectionCoherence),
            ["arrayDirectionDefined"] = VisionValue.Boolean(arrayDirectionDefined),
            ["diagnostics"] = VisionValue.String(diag) };
        if (validGapValues.Length > 0)
        {
            outputs["minPairGap"] = VisionValue.Double(validGapValues.Min());
            outputs["maxPairGap"] = VisionValue.Double(validGapValues.Max());
        }
        if (gap is { } validGap)
        {
            outputs["gap"] = VisionValue.Double(validGap);
            outputs["measurement"] = VisionValue.Measurement(new VisionMeasurement(validGap, "px", "minimumCircumferenceGap"));
            outputs["gapConfidenceLower"] = VisionValue.Double(gapConfidenceLower!.Value);
            outputs["gapConfidenceUpper"] = VisionValue.Double(gapConfidenceUpper!.Value);
        }
        var overlays = new List<VisionOverlay>
        {
            new("circle-centers", VisionOverlayType.Line, X: a.X, Y: a.Y, X2: b.X, Y2: b.Y, Stroke: "#722ed1", StrokeWidth: 1.5)
        };
        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?> { ["centerDistance"] = centers, ["edgeDistance"] = selected.EdgeDistance,
                ["gap"] = gap, ["gapValid"] = gapValid,
                ["hasPointCircle"] = hasPointCircle, ["zeroRadiusPolicy"] = zeroRadiusPolicy, ["pointCircleAllowed"] = pointCircleAllowed,
                ["overlapping"] = disksIntersect && !boundariesIntersect, ["disksIntersect"] = disksIntersect,
                ["boundariesIntersect"] = boundariesIntersect, ["contained"] = contained, ["relation"] = relation,
                ["minGap"] = minGap, ["maxGap"] = maxGap, ["maxCenterDistance"] = maxCenterDistance,
                ["toleranceEnabled"] = toleranceEnabled, ["withinTolerance"] = withinTolerance,
                ["centerUncertaintyPx"] = centerUncertainty, ["radiusUncertaintyPx"] = radiusUncertainty,
                ["gapUncertaintyPx"] = gapUncertainty, ["effectiveRelationTolerancePx"] = effectiveTolerance,
                ["gapConfidenceLower"] = gapConfidenceLower, ["gapConfidenceUpper"] = gapConfidenceUpper,
                ["denseResampleRequired"] = denseResampleRequired,
                ["directionAngleDeg"] = selected.DirectionAngleDeg, ["directionDeg360"] = selected.DirectionDeg360,
                ["spacingMode"] = resolvedSpacingMode, ["selectionRule"] = selectionRule,
                ["sortBy"] = sortByRaw, ["circleCount"] = circleCount, ["pairCount"] = allPairs.Count,
                ["indexA"] = selectedIndexA, ["indexB"] = selectedIndexB,
                ["inputIndexA"] = selectedEntryA.InputIndex, ["inputIndexB"] = selectedEntryB.InputIndex,
                ["minPairCenterDistance"] = minPairCenterDistance, ["maxPairCenterDistance"] = maxPairCenterDistance,
                ["minPairEdgeDistance"] = minPairEdgeDistance, ["maxPairEdgeDistance"] = maxPairEdgeDistance,
                ["arrayPitchCount"] = adjacentPairs.Count, ["arrayPitchMean"] = centerPitchStats.Mean,
                ["arrayPitchMin"] = centerPitchStats.Min, ["arrayPitchMax"] = centerPitchStats.Max,
                ["arrayPitchStdDev"] = centerPitchStats.StdDev, ["arrayPitchRange"] = centerPitchStats.Range,
                ["arrayDirectionDeg"] = arrayDirectionDegValue,
                ["reason"] = toleranceReason, ["evaluationState"] = evaluationState, ["diagnostics"] = diag },
            overlays));
    }

    private static void ValidateCircle(VisionCircle circle, string label)
    {
        if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y))
            throw new InvalidOperationException("Circle centers must be finite.");
        if (!double.IsFinite(circle.Radius) || circle.Radius < 0)
            throw new InvalidOperationException("Circle radii must be finite and non-negative.");
    }

    private static List<CircleEntry> ParseCirclesJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("measure.circleSpacing circlesJson must be a JSON array of at least 2 circles.");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"measure.circleSpacing circlesJson is not valid JSON: {ex.Message}");
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("measure.circleSpacing circlesJson must be a JSON array of circles ({x,y,r} or [x,y,r]).");
            var entries = new List<CircleEntry>();
            var inputIndex = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                double x, y, radius;
                if (element.ValueKind == JsonValueKind.Object)
                {
                    x = ReadNumber(element, "x", inputIndex);
                    y = ReadNumber(element, "y", inputIndex);
                    radius = TryReadNumber(element, "r", out var rValue)
                        ? rValue
                        : TryReadNumber(element, "radius", out var radiusValue)
                            ? radiusValue
                            : throw new InvalidOperationException($"measure.circleSpacing circlesJson[{inputIndex}] must contain numeric x, y and r/radius.");
                }
                else if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() >= 3)
                {
                    x = element[0].GetDouble();
                    y = element[1].GetDouble();
                    radius = element[2].GetDouble();
                }
                else
                {
                    throw new InvalidOperationException($"measure.circleSpacing circlesJson[{inputIndex}] must be an object {{x,y,r}} or array [x,y,r].");
                }
                ValidateCircle(new VisionCircle(x, y, radius), $"circlesJson[{inputIndex}]");
                entries.Add(new CircleEntry(new VisionCircle(x, y, radius), inputIndex));
                inputIndex++;
            }
            if (entries.Count < 2)
                throw new InvalidOperationException($"measure.circleSpacing circlesJson requires at least 2 circles (got {entries.Count}).");
            if (entries.Count > MaxCircles)
                throw new InvalidOperationException($"measure.circleSpacing supports at most {MaxCircles} circles (got {entries.Count}).");
            return entries;
        }
    }

    private static double ReadNumber(JsonElement element, string name, int index)
    {
        if (!TryReadNumber(element, name, out var value))
            throw new InvalidOperationException($"measure.circleSpacing circlesJson[{index}] must contain numeric x, y and r/radius.");
        return value;
    }

    private static bool TryReadNumber(JsonElement element, string name, out double value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind != JsonValueKind.Number)
                throw new InvalidOperationException($"measure.circleSpacing circlesJson property '{name}' must be numeric.");
            value = property.Value.GetDouble();
            return true;
        }
        value = 0;
        return false;
    }

    private static List<CircleEntry> SortEntries(
        List<CircleEntry> entries, string sortBy, bool descending, double arrayDirectionDeg)
    {
        var radians = arrayDirectionDeg * Math.PI / 180;
        var ux = Math.Cos(radians);
        var uy = Math.Sin(radians);
        IEnumerable<CircleEntry> sorted = sortBy switch
        {
            "x" => entries.OrderBy(entry => entry.Circle.X).ThenBy(entry => entry.Circle.Y).ThenBy(entry => entry.InputIndex),
            "y" => entries.OrderBy(entry => entry.Circle.Y).ThenBy(entry => entry.Circle.X).ThenBy(entry => entry.InputIndex),
            "radius" => entries.OrderBy(entry => entry.Circle.Radius).ThenBy(entry => entry.InputIndex),
            "axis" => entries.OrderBy(entry => entry.Circle.X * ux + entry.Circle.Y * uy)
                .ThenBy(entry => entry.Circle.Y).ThenBy(entry => entry.InputIndex),
            _ => entries.OrderBy(entry => entry.InputIndex)
        };
        var list = sorted.ToList();
        if (descending) list.Reverse();
        return list;
    }

    private static PairGeometry ComputePair(
        VisionCircle first, VisionCircle second, double tolerance,
        double centerUncertainty, double radiusUncertainty, string zeroRadiusPolicy)
    {
        var centerDistance = MeasurementMath.Hypot(first.X - second.X, first.Y - second.Y);
        if (!double.IsFinite(centerDistance))
            throw new InvalidOperationException("measure.circleSpacing produced non-finite output.");
        var radiusDifference = Math.Abs(first.Radius - second.Radius);
        var gapUncertainty = Math.Sqrt(2) * centerUncertainty + Math.Sqrt(2) * radiusUncertainty;
        var effectiveTolerance = tolerance + gapUncertainty;
        var externalGap = Math.Abs(centerDistance - (first.Radius + second.Radius));
        var internalGap = Math.Abs(centerDistance - radiusDifference);
        var internalTangent = radiusDifference > 0 && internalGap <= effectiveTolerance;
        var boundariesIntersect = externalGap <= effectiveTolerance || internalTangent;
        var contained = !boundariesIntersect && centerDistance < radiusDifference;
        var disksIntersect = centerDistance <= first.Radius + second.Radius;
        var hasPointCircle = first.Radius == 0 || second.Radius == 0;
        var pointCircleAllowed = !hasPointCircle || zeroRadiusPolicy == "allowpointcircle";
        var gapValid = pointCircleAllowed && !contained && !boundariesIntersect;
        double? gap = gapValid ? centerDistance - first.Radius - second.Radius : null;
        double? gapConfidenceLower = gap is { } gapVal ? gapVal - gapUncertainty : null;
        double? gapConfidenceUpper = gap is { } gapVal2 ? gapVal2 + gapUncertainty : null;
        var relation = boundariesIntersect ? "tangent" : contained ? "contained" : disksIntersect ? "overlapping" : "separate";
        var dx = second.X - first.X;
        var dy = second.Y - first.Y;
        var directionAngle = Math.Atan2(dy, dx) * 180 / Math.PI;
        var directionDefined = centerDistance > 1e-12;
        var directionUnitX = directionDefined ? dx / centerDistance : 0;
        var directionUnitY = directionDefined ? dy / centerDistance : 0;
        return new PairGeometry(
            centerDistance, centerDistance - first.Radius - second.Radius, gapValid, gap, gapUncertainty,
            relation, contained, disksIntersect, boundariesIntersect, disksIntersect && !boundariesIntersect,
            hasPointCircle, pointCircleAllowed, effectiveTolerance,
            externalGap, internalGap, internalTangent,
            externalGap - gapUncertainty, externalGap + gapUncertainty, gapConfidenceLower, gapConfidenceUpper,
            Math.Sqrt(2) * centerUncertainty, directionAngle, NormalizeAngle360(directionAngle),
            directionUnitX, directionUnitY, directionDefined);
    }

    private static double NormalizeAngle360(double angle)
    {
        var value = angle % 360;
        return value < 0 ? value + 360 : value;
    }

    private static (double Mean, double Min, double Max, double StdDev, double Range) ComputeStats(double[] values)
    {
        if (values.Length == 0) return (0, 0, 0, 0, 0);
        var mean = values.Average();
        var min = values.Min();
        var max = values.Max();
        var stdDev = Math.Sqrt(values.Select(value => (value - mean) * (value - mean)).Average());
        return (mean, min, max, stdDev, max - min);
    }

    private static object PairRow(int indexA, int indexB, List<CircleEntry> ordered, PairGeometry geometry)
        => new
        {
            indexA, indexB,
            inputIndexA = ordered[indexA].InputIndex,
            inputIndexB = ordered[indexB].InputIndex,
            centerDistance = Math.Round(geometry.CenterDistance, 6),
            edgeDistance = Math.Round(geometry.EdgeDistance, 6),
            gap = geometry.Gap is { } gap ? Math.Round(gap, 6) : (double?)null,
            gapValid = geometry.GapValid,
            relation = geometry.Relation,
            directionAngleDeg = Math.Round(geometry.DirectionAngleDeg, 6),
            directionDeg360 = Math.Round(geometry.DirectionDeg360, 6)
        };

    private static object[] BuildNearestNeighbors(
        List<CircleEntry> ordered, double tolerance, double centerUncertainty, double radiusUncertainty, string zeroRadiusPolicy)
    {
        var rows = new List<object>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var bestIndex = -1;
            var bestDistance = double.MaxValue;
            PairGeometry? bestGeometry = null;
            for (var j = 0; j < ordered.Count; j++)
            {
                if (i == j) continue;
                var geometry = ComputePair(ordered[i].Circle, ordered[j].Circle,
                    tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy);
                if (geometry.CenterDistance < bestDistance - 1e-12
                    || geometry.CenterDistance <= bestDistance + 1e-12 && bestIndex >= 0 && j < bestIndex)
                {
                    bestDistance = geometry.CenterDistance;
                    bestIndex = j;
                    bestGeometry = geometry;
                }
            }
            if (bestGeometry is null) continue;
            rows.Add(new
            {
                index = i, inputIndex = ordered[i].InputIndex,
                nearestIndex = bestIndex, nearestInputIndex = ordered[bestIndex].InputIndex,
                centerDistance = Math.Round(bestGeometry.CenterDistance, 6),
                edgeDistance = Math.Round(bestGeometry.EdgeDistance, 6),
                gapValid = bestGeometry.GapValid,
                gap = bestGeometry.Gap is { } gap ? Math.Round(gap, 6) : (double?)null,
                relation = bestGeometry.Relation,
                directionAngleDeg = Math.Round(bestGeometry.DirectionAngleDeg, 6),
                directionDeg360 = Math.Round(bestGeometry.DirectionDeg360, 6)
            });
        }
        return rows.ToArray();
    }
}
