using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 5A-2 · contour.filter：按面积/圆度/位置窗口/层级筛选轮廓列表。
/// 与 measure.blobs 的内置筛选分工：本节点只筛选，不提取；输入必须是轮廓列表。
/// </summary>
public sealed class ContourFilterNode : IVisionNodeExecutor
{
    public string Type => "contour.filter";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);

        var combineMode = node.GetString("combineMode", "and").Trim().ToLowerInvariant();
        if (combineMode is not ("and" or "or"))
            throw new InvalidOperationException("contour.filter combineMode must be and or or.");
        var negate = node.GetBool("negate", false);

        var minArea = node.GetDouble("minArea", 0);
        var maxArea = node.GetDouble("maxArea", 0);
        var minPerimeter = node.GetDouble("minPerimeter", 0);
        var maxPerimeter = node.GetDouble("maxPerimeter", 0);
        var minBboxWidth = node.GetDouble("minBboxWidth", 0);
        var maxBboxWidth = node.GetDouble("maxBboxWidth", 0);
        var minBboxHeight = node.GetDouble("minBboxHeight", 0);
        var maxBboxHeight = node.GetDouble("maxBboxHeight", 0);
        var minCircularity = node.GetDouble("minCircularity", 0);
        var maxCircularity = node.GetDouble("maxCircularity", 1);
        var minRectangularity = node.GetDouble("minRectangularity", 0);
        var maxRectangularity = node.GetDouble("maxRectangularity", 1);
        var minAspectRatio = node.GetDouble("minAspectRatio", 0);
        var maxAspectRatio = node.GetDouble("maxAspectRatio", 0);
        var minConvexity = node.GetDouble("minConvexity", 0);
        var maxConvexity = node.GetDouble("maxConvexity", 1);
        var minAngleDeg = node.GetDouble("minAngleDeg", -180);
        var maxAngleDeg = node.GetDouble("maxAngleDeg", 180);

        var hierarchy = node.GetString("hierarchy", "any").Trim().ToLowerInvariant();
        var closedFilter = node.GetString("closedFilter", "any").Trim().ToLowerInvariant();
        var minHoleCount = node.GetInt("minHoleCount", 0);
        var maxHoleCount = node.GetInt("maxHoleCount", -1);

        var windowX = node.GetDouble("windowX", -1);
        var windowY = node.GetDouble("windowY", -1);
        var windowWidth = node.GetDouble("windowWidth", 0);
        var windowHeight = node.GetDouble("windowHeight", 0);
        var windowEnabled = node.GetBool("windowEnabled", false);

        var sortBy = node.GetString("sortBy", "none").Trim();
        var sortOrder = node.GetString("sortOrder", "desc").Trim().ToLowerInvariant();
        var maxCountRaw = node.GetInt("maxCount", 200);
        var failOnTruncate = node.GetBool("failOnTruncate", false);

        if (!double.IsFinite(minArea) || minArea < 0 || !double.IsFinite(maxArea) || maxArea < 0)
            throw new InvalidOperationException("contour.filter area bounds must be finite and nonnegative.");
        if (minArea > maxArea && maxArea > 0)
            throw new InvalidOperationException("contour.filter minArea must be <= maxArea when maxArea is set.");
        if (!double.IsFinite(minPerimeter) || minPerimeter < 0 || !double.IsFinite(maxPerimeter) || maxPerimeter < 0)
            throw new InvalidOperationException("contour.filter perimeter bounds must be finite and nonnegative.");
        if (minPerimeter > maxPerimeter && maxPerimeter > 0)
            throw new InvalidOperationException("contour.filter minPerimeter must be <= maxPerimeter when maxPerimeter is set.");
        if (!double.IsFinite(minBboxWidth) || minBboxWidth < 0 || !double.IsFinite(maxBboxWidth) || maxBboxWidth < 0 ||
            !double.IsFinite(minBboxHeight) || minBboxHeight < 0 || !double.IsFinite(maxBboxHeight) || maxBboxHeight < 0)
            throw new InvalidOperationException("contour.filter bounding-box bounds must be finite and nonnegative.");
        if ((minBboxWidth > maxBboxWidth && maxBboxWidth > 0) || (minBboxHeight > maxBboxHeight && maxBboxHeight > 0))
            throw new InvalidOperationException("contour.filter min bounding-box size must be <= max size when max is set.");
        if (!double.IsFinite(minCircularity) || minCircularity is < 0 or > 1 || !double.IsFinite(maxCircularity) || maxCircularity is < 0 or > 1 || minCircularity > maxCircularity)
            throw new InvalidOperationException("contour.filter circularity bounds must be finite in 0..1 with min <= max.");
        if (!double.IsFinite(minRectangularity) || minRectangularity is < 0 or > 1 || !double.IsFinite(maxRectangularity) || maxRectangularity is < 0 or > 1 || minRectangularity > maxRectangularity)
            throw new InvalidOperationException("contour.filter rectangularity bounds must be finite in 0..1 with min <= max.");
        if (!double.IsFinite(minAspectRatio) || minAspectRatio < 0 || !double.IsFinite(maxAspectRatio) || maxAspectRatio < 0 || (minAspectRatio > maxAspectRatio && maxAspectRatio > 0))
            throw new InvalidOperationException("contour.filter aspectRatio bounds must be finite and nonnegative with min <= max.");
        if (!double.IsFinite(minConvexity) || minConvexity is < 0 or > 1 || !double.IsFinite(maxConvexity) || maxConvexity is < 0 or > 1 || minConvexity > maxConvexity)
            throw new InvalidOperationException("contour.filter convexity bounds must be finite in 0..1 with min <= max.");
        if (!double.IsFinite(minAngleDeg) || minAngleDeg is < -180 or > 180 || !double.IsFinite(maxAngleDeg) || maxAngleDeg is < -180 or > 180 || minAngleDeg > maxAngleDeg)
            throw new InvalidOperationException("contour.filter angle bounds must be finite in -180..180 with min <= max.");
        if (hierarchy is not ("any" or "external" or "holes"))
            throw new InvalidOperationException("contour.filter hierarchy must be any, external or holes.");
        if (closedFilter is not ("any" or "closed" or "open"))
            throw new InvalidOperationException("contour.filter closedFilter must be any, closed or open.");
        if (minHoleCount < 0 || (maxHoleCount >= 0 && minHoleCount > maxHoleCount))
            throw new InvalidOperationException("contour.filter holeCount bounds must be valid.");
        if (!double.IsFinite(windowX) || !double.IsFinite(windowY) || !double.IsFinite(windowWidth) || !double.IsFinite(windowHeight))
            throw new InvalidOperationException("contour.filter window must have finite coordinates and dimensions.");
        if (windowEnabled && (windowWidth <= 0 || windowHeight <= 0))
            throw new InvalidOperationException("contour.filter enabled window requires positive width and height; disable it explicitly for an all-zero window.");
        if (windowEnabled && (!double.IsFinite(windowX + windowWidth) || !double.IsFinite(windowY + windowHeight)))
            throw new InvalidOperationException("contour.filter window bounds must be finite.");
        if (sortBy is not ("none" or "area" or "perimeter" or "circularity" or "rectangularity" or "aspectRatio" or "convexity" or "holeCount" or "angle" or "x" or "y"))
            throw new InvalidOperationException("contour.filter sortBy is invalid.");
        if (sortOrder is not ("asc" or "desc"))
            throw new InvalidOperationException("contour.filter sortOrder must be asc or desc.");
        if (maxCountRaw is < 1 or > 2000)
            throw new InvalidOperationException("contour.filter maxCount must be between 1 and 2000.");
        var maxCount = maxCountRaw;

        var holeCountsByIndex = new Dictionary<int, int>();
        foreach (var c in contours)
        {
            if (c.IsHole && c.ParentIndex >= 0)
                holeCountsByIndex[c.ParentIndex] = holeCountsByIndex.GetValueOrDefault(c.ParentIndex) + 1;
        }

        var activeConditions = new Dictionary<string, bool>
        {
            ["area"] = minArea > 0 || maxArea > 0,
            ["perimeter"] = minPerimeter > 0 || maxPerimeter > 0,
            ["boundingBox"] = minBboxWidth > 0 || maxBboxWidth > 0 || minBboxHeight > 0 || maxBboxHeight > 0,
            ["circularity"] = minCircularity > 0 || maxCircularity < 1,
            ["rectangularity"] = minRectangularity > 0 || maxRectangularity < 1,
            ["aspectRatio"] = minAspectRatio > 0 || maxAspectRatio > 0,
            ["convexity"] = minConvexity > 0 || maxConvexity < 1,
            ["holeCount"] = minHoleCount > 0 || maxHoleCount >= 0,
            ["window"] = windowEnabled,
            ["angle"] = minAngleDeg > -180 || maxAngleDeg < 180,
            ["hierarchy"] = hierarchy != "any",
            ["closed"] = closedFilter != "any"
        };

        var conditionMatched = activeConditions.Keys.ToDictionary(k => k, _ => 0);
        var conditionRejected = activeConditions.Keys.ToDictionary(k => k, _ => 0);

        var evaluated = new List<(VisionContour Contour, ContourFilterMetrics Metrics, bool Passed, List<string> Reasons)>(contours.Count);
        foreach (var contour in contours)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var holeCount = holeCountsByIndex.GetValueOrDefault(contour.Index);
            var metrics = ContourNodeAlgorithms.ComputeFilterMetrics(contour, holeCount);

            var checks = new (string Name, bool Pass)[]
            {
                ("area", contour.Area >= minArea && (maxArea <= 0 || contour.Area <= maxArea)),
                ("perimeter", contour.Perimeter >= minPerimeter && (maxPerimeter <= 0 || contour.Perimeter <= maxPerimeter)),
                ("boundingBox", contour.BoundingBox.Width >= minBboxWidth && (maxBboxWidth <= 0 || contour.BoundingBox.Width <= maxBboxWidth) &&
                                contour.BoundingBox.Height >= minBboxHeight && (maxBboxHeight <= 0 || contour.BoundingBox.Height <= maxBboxHeight)),
                ("circularity", contour.Circularity >= minCircularity - 1e-9 && contour.Circularity <= maxCircularity + 1e-9),
                ("rectangularity", metrics.Rectangularity >= minRectangularity - 1e-9 && metrics.Rectangularity <= maxRectangularity + 1e-9),
                ("aspectRatio", metrics.AspectRatio >= minAspectRatio - 1e-9 && (maxAspectRatio <= 0 || metrics.AspectRatio <= maxAspectRatio + 1e-9)),
                ("convexity", metrics.Convexity >= minConvexity - 1e-9 && metrics.Convexity <= maxConvexity + 1e-9),
                ("holeCount", metrics.HoleCount >= minHoleCount && (maxHoleCount < 0 || metrics.HoleCount <= maxHoleCount)),
                ("window", !windowEnabled || (double.IsFinite(metrics.CenterX) && double.IsFinite(metrics.CenterY) &&
                                               metrics.CenterX >= windowX && metrics.CenterX <= windowX + windowWidth &&
                                               metrics.CenterY >= windowY && metrics.CenterY <= windowY + windowHeight)),
                ("angle", metrics.AngleDeg >= minAngleDeg - 1e-9 && metrics.AngleDeg <= maxAngleDeg + 1e-9),
                ("hierarchy", hierarchy switch { "external" => !contour.IsHole, "holes" => contour.IsHole, _ => true }),
                ("closed", closedFilter switch { "closed" => contour.IsClosed, "open" => !contour.IsClosed, _ => true })
            };

            var activeCount = 0;
            var activePassCount = 0;
            var failedNames = new List<string>();
            var passedNames = new List<string>();
            foreach (var (name, pass) in checks)
            {
                if (!activeConditions[name]) continue;
                activeCount++;
                if (pass)
                {
                    activePassCount++;
                    conditionMatched[name]++;
                    passedNames.Add(name);
                }
                else
                {
                    conditionRejected[name]++;
                    failedNames.Add(name);
                }
            }

            var combined = activeCount == 0
                ? true
                : combineMode == "and"
                    ? activePassCount == activeCount
                    : activePassCount > 0;
            var finalPass = negate ? !combined : combined;

            var reasons = new List<string>();
            if (!finalPass)
            {
                if (negate)
                    reasons.Add(passedNames.Count > 0 ? $"negated({string.Join(",", passedNames)})" : "negated");
                else if (combineMode == "or")
                    reasons.Add(failedNames.Count > 0 ? $"noneMatched({string.Join(",", failedNames)})" : "noneMatched");
                else
                    reasons.AddRange(failedNames);
            }

            evaluated.Add((contour, metrics, finalPass, reasons));
        }

        var matchedItems = evaluated.Where(x => x.Passed).ToList();
        var matchedCount = matchedItems.Count;

        if (sortBy != "none")
        {
            double KeySelector((VisionContour Contour, ContourFilterMetrics Metrics, bool Passed, List<string> Reasons) item) => sortBy switch
            {
                "area" => item.Contour.Area,
                "perimeter" => item.Contour.Perimeter,
                "circularity" => item.Contour.Circularity,
                "rectangularity" => item.Metrics.Rectangularity,
                "aspectRatio" => item.Metrics.AspectRatio,
                "convexity" => item.Metrics.Convexity,
                "holeCount" => item.Metrics.HoleCount,
                "angle" => item.Metrics.AngleDeg,
                "x" => item.Metrics.CenterX,
                "y" => item.Metrics.CenterY,
                _ => 0d
            };

            matchedItems = sortOrder == "asc"
                ? matchedItems.OrderBy(KeySelector).ThenBy(x => x.Contour.Index).ToList()
                : matchedItems.OrderByDescending(KeySelector).ThenBy(x => x.Contour.Index).ToList();
        }

        var keptItems = matchedItems.Take(maxCount).ToList();
        var keptIndicesSet = keptItems.Select(x => x.Contour.Index).ToHashSet();
        var limitDropped = matchedCount - keptItems.Count;
        var truncated = limitDropped > 0;
        var filteredOutCount = contours.Count - matchedCount;
        var dropped = contours.Count - keptItems.Count;

        // 严格模式：需要完整集合时超 maxCount 原子失败，不输出部分轮廓。
        if (truncated && failOnTruncate)
            throw new InvalidOperationException($"contour.filter stage=maxCount: candidateCount={matchedCount}, retainedCount={keptItems.Count}, maxCount={maxCount}; strict truncation policy rejected the result without emitting partial contours.");

        var kept = keptItems.Select(x => x.Contour).ToList();
        // Resolve parents against the final filtered/truncated set, then assign contiguous output indices.
        var outputIndexBySource = kept.Select((contour, index) => (contour.Index, index))
            .ToDictionary(x => x.Index, x => x.index);
        var keptBySourceIndex = kept.ToDictionary(contour => contour.Index);
        var reindexed = kept.Select((contour, index) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hasParent = outputIndexBySource.TryGetValue(contour.ParentIndex, out var parentIndex) &&
                            keptBySourceIndex.TryGetValue(contour.ParentIndex, out var parentContour);
            return contour with
            {
                Index = index,
                ParentIndex = hasParent ? parentIndex : -1,
                ParentId = hasParent ? keptBySourceIndex[contour.ParentIndex].ContourId : null
            };
        }).ToArray();

        var sourceIndicesJson = JsonSerializer.Serialize(kept.Select(contour => contour.Index));
        var rejectionReasonsJson = JsonSerializer.Serialize(evaluated.Select(item =>
        {
            var isKept = keptIndicesSet.Contains(item.Contour.Index);
            var reasons = item.Reasons.ToList();
            if (item.Passed && !isKept)
                reasons.Add("maxCount");
            return new
            {
                index = item.Contour.Index,
                contourId = item.Contour.ContourId,
                kept = isKept,
                reasons
            };
        }));
        var conditionHitsJson = JsonSerializer.Serialize(activeConditions.Keys.ToDictionary(
            k => k,
            k => new
            {
                active = activeConditions[k],
                matchedCount = conditionMatched[k],
                rejectedCount = conditionRejected[k]
            }));

        var diag = CoordinateValidation.Diagnostics(Type,
            ("inputCount", contours.Count), ("matchedCount", matchedCount), ("count", reindexed.Length),
            ("dropped", dropped), ("filteredCount", filteredOutCount), ("limitDroppedCount", limitDropped), ("truncated", truncated),
            ("failOnTruncate", failOnTruncate), ("combineMode", combineMode), ("negate", negate),
            ("sortBy", sortBy), ("sortOrder", sortOrder),
            ("windowEnabled", windowEnabled),
            ("areaRejected", conditionRejected["area"]), ("circularityRejected", conditionRejected["circularity"]),
            ("hierarchyRejected", conditionRejected["hierarchy"]), ("windowRejected", conditionRejected["window"]),
            ("minArea", minArea), ("maxArea", maxArea), ("hierarchy", hierarchy), ("maxCount", maxCount));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["contours"] = VisionValue.Contours(reindexed),
                ["count"] = VisionValue.Integer(reindexed.Length),
                ["inputCount"] = VisionValue.Integer(contours.Count),
                ["matchedCount"] = VisionValue.Integer(matchedCount),
                ["droppedCount"] = VisionValue.Integer(dropped),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["sourceIndicesJson"] = VisionValue.String(sourceIndicesJson),
                ["rejectionReasonsJson"] = VisionValue.String(rejectionReasonsJson),
                ["conditionHitsJson"] = VisionValue.String(conditionHitsJson),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["inputCount"] = contours.Count,
                ["matchedCount"] = matchedCount,
                ["count"] = reindexed.Length,
                ["dropped"] = dropped,
                ["filteredCount"] = filteredOutCount,
                ["limitDroppedCount"] = limitDropped,
                ["truncated"] = truncated,
                ["failOnTruncate"] = failOnTruncate,
                ["combineMode"] = combineMode,
                ["negate"] = negate,
                ["sortBy"] = sortBy,
                ["sortOrder"] = sortOrder,
                ["diagnostics"] = diag,
                ["minArea"] = minArea,
                ["maxArea"] = maxArea <= 0 ? "unlimited" : maxArea,
                ["minCircularity"] = minCircularity,
                ["maxCircularity"] = maxCircularity,
                ["hierarchy"] = hierarchy,
                ["closedFilter"] = closedFilter,
                ["positionWindow"] = windowEnabled ? $"{windowX},{windowY} {windowWidth}x{windowHeight}" : "disabled"
            }));
    }
}
