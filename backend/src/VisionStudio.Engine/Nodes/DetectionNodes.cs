using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 斑点分析：measure.blobs。
/// 支持全部斑点筛选/排序，或只返回最大斑点；保留 DetectionList 与首选目标几何快捷输出。
/// 旧 measure.blob 节点继续注册，用于兼容已保存工作流。
/// 找不到任何目标不是错误（数量检查需要 count=0 的正常结果）；首选几何输出在无目标时缺省。
/// </summary>
public sealed class MultiBlobNode : IVisionNodeExecutor
{
    public string Type => "measure.blobs";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 与 region 家族一致：image / domainImage 二选一，region 输入再缩小分析域。
        var (sourceImage, scopedDomain) = RegionNodeHelpers.Source(context);
        var source = sourceImage.Mat;
        var mode = node.GetString("mode", "all").Trim().ToLowerInvariant();
        if (mode is not ("all" or "largest")) throw new InvalidOperationException($"Unsupported blob mode '{mode}'.");
        var largestOnly = mode == "largest";
        // 筛选在两种模式下都生效：largest 是"达标斑点中面积最大的那个"，不是"忽略筛选取最大"。
        var minArea = node.GetDouble("minArea", 100);
        var maxArea = node.GetDouble("maxArea", 0);
        var minCircularity = node.GetDouble("minCircularity", 0);
        var minWidth = node.GetDouble("minWidth", 0);
        var maxWidth = node.GetDouble("maxWidth", 0);
        var minHeight = node.GetDouble("minHeight", 0);
        var maxHeight = node.GetDouble("maxHeight", 0);
        var minRectangularity = node.GetDouble("minRectangularity", 0);
        if (!double.IsFinite(minArea) || minArea < 0 || !double.IsFinite(maxArea) || maxArea < 0 || maxArea > 0 && maxArea < minArea)
            throw new InvalidOperationException("Blob area filter must satisfy 0 <= minArea <= maxArea (maxArea 0 means unlimited).");
        if (!double.IsFinite(minCircularity) || minCircularity is < 0 or > 1 || !double.IsFinite(minRectangularity) || minRectangularity is < 0 or > 1)
            throw new InvalidOperationException("Blob minCircularity and minRectangularity must be between 0 and 1.");
        if (new[] { minWidth, maxWidth, minHeight, maxHeight }.Any(v => !double.IsFinite(v) || v < 0) ||
            maxWidth > 0 && maxWidth < minWidth || maxHeight > 0 && maxHeight < minHeight)
            throw new InvalidOperationException("Blob width/height filters must be non-negative with min <= max (0 means unlimited).");
        var maxCount = largestOnly ? 1 : Math.Clamp(node.GetInt("maxCount", 20), 1, 200);
        var sortBy = largestOnly ? "area" : node.GetString("sortBy", "area").Trim().ToLowerInvariant();
        if (sortBy is not ("area" or "x" or "lefttoright" or "y" or "toptobottom" or "circularity"))
            throw new InvalidOperationException($"Unsupported blob sortBy '{sortBy}'. Supported values are 'area', 'x', 'y', and 'circularity'.");
        var descending = largestOnly || node.GetBool("descending", true);
        var roi = node.GetRoi();

        var threshold = node.GetDouble("threshold", 0);
        if (!double.IsFinite(threshold) || threshold is < 0 or > 255)
            throw new InvalidOperationException("Blob threshold must be within 0..255 (0 requires binary input).");
        var thresholdStabilityDelta = node.GetInt("thresholdStabilityDelta", 1);
        if (thresholdStabilityDelta is < 0 or > 64)
            throw new InvalidOperationException("Blob thresholdStabilityDelta must be within 0..64 (0 disables the probe).");
        if (threshold == 0 && !IsBinary(source))
            return ValueTask.FromResult(BinaryInputFailure(sourceImage, node.Type));
        var gray = PreprocessImageHelpers.ToGray8(source, out var converted, out var ownedGray);
        using var stabilitySource = threshold > 0 && thresholdStabilityDelta > 0 ? gray.Clone() : null;
        if (threshold > 0)
            OpenCvSharp.Cv2.Threshold(gray, gray, threshold, 255, OpenCvSharp.ThresholdTypes.Binary);
        try
        {
            // ROI / region 输入 / domainImage 收敛成一个域，直接交给 JLVision 的 ReduceDomain：
            // 不再复制整幅掩膜图，域外像素也不参与连通。
            var domain = AnalysisDomain(context, scopedDomain, roi, gray.Width, gray.Height, cancellationToken);
            // 像素面积来自填充前的连通域：轮廓是填孔后的外边界，多边形面积会把小目标算小
            // （1–3 px 的斑甚至退化成 0），而 area 需要与 region 家族 / region.toDetections 同口径。
            JLVisionOperators.FindBlobContours(gray, domain, out Point[][] contours, out double[] pixelAreas,
                out VisionRegionComponent[] regions, out int[] holeCounts, cancellationToken);

            var candidates = new List<(VisionDetection Detection, VisionRegionComponent Region, int Holes)>();
            // 孔洞统计受预算约束：连通域过多时 FindBlobContours 返回空数组，输出必须显式降级。
            var holesKnown = holeCounts.Length == contours.Length;
            for (var contourIndex = 0; contourIndex < contours.Length; contourIndex++)
            {
                // 每轮检查取消：上千个连通域时这是唯一能中断的位置。
                cancellationToken.ThrowIfCancellationRequested();
                var contour = contours[contourIndex];
                var area = pixelAreas[contourIndex];
                if (area < minArea) continue;
                if (maxArea > 0 && area > maxArea) continue;
                // perimeter、外接框与矩形度都来自填孔后的外轮廓：环形目标因此呈"圆"，
                // 但它的 area 已排除孔洞，矩形度会相应偏小。
                var perimeter = JLVisionOperators.ArcLength(contour, closed: true);
                var circularity = perimeter > 0 ? Math.Min(1, 4 * Math.PI * area / (perimeter * perimeter)) : 0;
                if (circularity < minCircularity) continue;

                JLVisionOperators.MinEnclosingCircle(contour, out Point2f center, out float radius);
                var rect = JLVisionOperators.BoundingRect(contour);
                // HALCON select_shape-style multi-feature filtering: bounding-box size
                // and rectangularity in addition to area/circularity.
                if (rect.Width < minWidth || maxWidth > 0 && rect.Width > maxWidth) continue;
                if (rect.Height < minHeight || maxHeight > 0 && rect.Height > maxHeight) continue;
                var rectangularity = rect.Width * rect.Height > 0 ? area / (rect.Width * rect.Height) : 0;
                if (rectangularity < minRectangularity) continue;
                candidates.Add((new VisionDetection(
                    Index: 0,
                    X: rect.X,
                    Y: rect.Y,
                    Width: rect.Width,
                    Height: rect.Height,
                    Area: area,
                    Perimeter: perimeter,
                    Circularity: circularity,
                    Circle: new VisionCircle(center.X, center.Y, radius),
                    BoundingBox: new VisionRectangle2D(rect.X, rect.Y, rect.Width, rect.Height)), regions[contourIndex],
                    holesKnown ? holeCounts[contourIndex] : -1));
            }

            IEnumerable<(VisionDetection Detection, VisionRegionComponent Region, int Holes)> ordered = sortBy switch
            {
                "circularity" => descending
                    ? candidates.OrderByDescending(x => x.Detection.Circularity).ThenByDescending(x => x.Detection.Area)
                    : candidates.OrderBy(x => x.Detection.Circularity).ThenByDescending(x => x.Detection.Area),
                "x" or "lefttoright" => descending
                    ? candidates.OrderByDescending(x => x.Detection.X).ThenByDescending(x => x.Detection.Y)
                    : candidates.OrderBy(x => x.Detection.X).ThenBy(x => x.Detection.Y),
                "y" or "toptobottom" => descending
                    ? candidates.OrderByDescending(x => x.Detection.Y).ThenByDescending(x => x.Detection.X)
                    : candidates.OrderBy(x => x.Detection.Y).ThenBy(x => x.Detection.X),
                _ => descending
                    ? candidates.OrderByDescending(x => x.Detection.Area).ThenBy(x => x.Detection.X)
                    : candidates.OrderBy(x => x.Detection.Area).ThenBy(x => x.Detection.X)
            };

            var selected = ordered.Take(maxCount).ToArray();
            var detections = selected.Select((item, index) => item.Detection with { Index = index }).ToArray();
            // 截断必须可见：maxCount 默认 20，超过 20 个斑点时下游只能看到前 20 个。
            var inputCount = candidates.Count;
            var truncated = inputCount > detections.Length;

            // 统计范围必须可对账：candidateArea 是截断前候选面积，emittedArea 只覆盖真正输出的斑点，
            // filteredOutCount 是连通域被面积/圆度/尺寸/矩形度筛掉的个数。
            var emittedArea = detections.Sum(x => x.Area);
            var candidateArea = candidates.Sum(x => x.Detection.Area);
            var filteredOutCount = Math.Max(0, contours.Length - candidates.Count);
            var domainRows = domain is null ? null : BuildDomainRows(domain);
            var boundaryTouchingCount = 0;
            var thresholdSensitiveCount = 0;
            var stabilityDiagnostics = new List<object>();
            foreach (var (item, detectionIndex) in selected.Select((value, index) => (value, index)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var detection = item.Detection;
                var touchesBoundary = domainRows is null
                    ? detection.X <= 0 || detection.Y <= 0
                        || detection.X + detection.Width >= gray.Width
                        || detection.Y + detection.Height >= gray.Height
                    : TouchesDomainBoundary(item.Region, domainRows!);
                if (touchesBoundary) boundaryTouchingCount++;
                var stable = false;
                string stabilityState = threshold == 0 || thresholdStabilityDelta == 0 ? "not-evaluated" : "fail";
                double? lowerAreaRatio = null, upperAreaRatio = null;
                if (threshold > 0 && thresholdStabilityDelta > 0)
                {
                    var lowerArea = ProbeArea(stabilitySource ?? gray, domain, Math.Max(0, threshold - thresholdStabilityDelta), item.Region, cancellationToken);
                    var upperArea = ProbeArea(stabilitySource ?? gray, domain, Math.Min(255, threshold + thresholdStabilityDelta), item.Region, cancellationToken);
                    lowerAreaRatio = detection.Area > 0 ? (double)lowerArea / detection.Area : 0;
                    upperAreaRatio = detection.Area > 0 ? (double)upperArea / detection.Area : 0;
                    stable = lowerArea > 0 && upperArea > 0
                        && Math.Abs(lowerAreaRatio!.Value - 1) <= 0.05 && Math.Abs(upperAreaRatio!.Value - 1) <= 0.05;
                    if (!stable) thresholdSensitiveCount++;
                    stabilityState = stable ? "stable" : "threshold-sensitive";
                }
                stabilityDiagnostics.Add(new
                {
                    index = detectionIndex,
                    touchesDomainBoundary = touchesBoundary,
                    thresholdStability = stabilityState,
                    lowerAreaRatio,
                    upperAreaRatio
                });
            }
            var stabilityJson = System.Text.Json.JsonSerializer.Serialize(stabilityDiagnostics);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(sourceImage),
                ["count"] = VisionValue.Integer(detections.Length),
                ["inputCount"] = VisionValue.Integer(inputCount),
                ["filteredOutCount"] = VisionValue.Integer(filteredOutCount),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["resultComplete"] = VisionValue.Boolean(!truncated),
                ["emittedArea"] = VisionValue.Double(emittedArea),
                ["candidateArea"] = VisionValue.Double(candidateArea),
                // 圆度口径：面积排除孔洞，周长/外接框来自填孔后的外轮廓；环形与同外框实心斑需结合 fillRatio 区分。
                ["circularityDefinition"] = VisionValue.String("4*pi*pixelArea/outerPerimeter^2; holes excluded from area"),
                ["areaDefinition"] = VisionValue.String("pixel area of filled blob region; holes excluded"),
                ["perimeterDefinition"] = VisionValue.String("outer contour perimeter after hole filling"),
                ["holeCountAvailable"] = VisionValue.Boolean(holesKnown),
                ["eulerNumberAvailable"] = VisionValue.Boolean(holesKnown),
                ["touchesDomainBoundary"] = VisionValue.Boolean(boundaryTouchingCount > 0),
                ["boundaryTouchingCount"] = VisionValue.Integer(boundaryTouchingCount),
                ["thresholdSensitiveCount"] = VisionValue.Integer(thresholdSensitiveCount),
                ["thresholdStabilityJson"] = VisionValue.String(stabilityJson),
                ["thresholdStabilityDefinition"] = VisionValue.String("matched blob exists at threshold +/- delta with area within 5%; diagnostic, not confidence"),
                ["detections"] = VisionValue.Detections(detections)
            };
            // 孔洞数来自“填孔区域 − 原区域”的连通分量计数，与 circularity 口径同一套原生算子；
            // 单连通目标欧拉数 = 1 − 孔洞数，环形目标因此可与同外框实心斑直接区分。
            // 连通域超过预算时 holesKnown=false，此时只报“不可用”，不给假 0。
            if (holesKnown)
            {
                outputs["holeCountTotal"] = VisionValue.Integer(selected.Sum(x => x.Holes));
                outputs["holeCountsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(selected.Select(x => x.Holes).ToArray()));
                outputs["eulerNumbersJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(selected.Select(x => 1 - x.Holes).ToArray()));
            }
            // 单斑点便利口永远描述"最大斑点"，与 sortBy 的展示顺序无关。
            VisionDetection? best = null;
            if (detections.Length > 0) best = detections.MaxBy(x => x.Area);
            var overlays = new List<VisionOverlay>();
            for (var i = 0; i < detections.Length; i++)
            {
                overlays.Add(new VisionOverlay($"blob-{i}", VisionOverlayType.Region,
                    Fill: "rgba(82, 196, 26, 0.45)", Runs: selected[i].Region.Runs));
                if (largestOnly && best is not null && detections[i].Index == best.Value.Index)
                {
                    overlays.Add(new VisionOverlay("blob-largest-center", VisionOverlayType.Point,
                        X: detections[i].Circle.X, Y: detections[i].Circle.Y, Stroke: "#ff4d4f", StrokeWidth: 2));
                }
            }

            var summary = new Dictionary<string, object?>
            {
                ["mode"] = mode,
                ["count"] = detections.Length,
                ["inputCount"] = inputCount,
                ["truncated"] = truncated,
                ["resultComplete"] = !truncated,
                ["filteredOutCount"] = filteredOutCount,
                ["componentCount"] = contours.Length,
                ["emittedArea"] = emittedArea,
                ["candidateArea"] = candidateArea,
                ["touchesDomainBoundary"] = boundaryTouchingCount > 0,
                ["boundaryTouchingCount"] = boundaryTouchingCount,
                ["thresholdSensitiveCount"] = thresholdSensitiveCount,
                ["thresholdStabilityJson"] = stabilityJson,
                ["thresholdStabilityDelta"] = thresholdStabilityDelta,
                ["totalArea"] = emittedArea,
                ["selectionRule"] = "largestArea",
                ["selectedIndex"] = 0,
                ["minArea"] = minArea,
                ["maxArea"] = maxArea <= 0 ? "unlimited" : maxArea,
                ["sortBy"] = sortBy,
                ["autoGray"] = converted && threshold > 0,
                ["threshold"] = threshold,
                ["foregroundValue"] = 255,
                ["roi"] = roi?.Type.ToString() ?? "FullImage"
            };
            if (best is not null)
            {
                var top = best.Value;
                outputs["x"] = VisionValue.Double(top.Circle.X);
                outputs["y"] = VisionValue.Double(top.Circle.Y);
                outputs["area"] = VisionValue.Double(top.Area);
                outputs["radius"] = VisionValue.Double(top.Circle.Radius);
                outputs["center"] = VisionValue.Point(new VisionPoint2D(top.Circle.X, top.Circle.Y));
                outputs["circle"] = VisionValue.Circle(top.Circle);
                // 单斑点便利口（原 measure.blob）：最大斑点的布尔、外接尺寸、圆度与完整列表。
                outputs["found"] = VisionValue.Boolean(true);
                outputs["selectionRule"] = VisionValue.String("largestArea");
                outputs["selectedIndex"] = VisionValue.Integer(summary["selectedIndex"] is int index ? index : 0);
                outputs["circularity"] = VisionValue.Double(top.Circularity);
                outputs["width"] = VisionValue.Double(top.Width);
                outputs["height"] = VisionValue.Double(top.Height);
                outputs["blobs"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(detections.Select(x => new
                {
                    area = x.Area,
                    perimeter = x.Perimeter,
                    circularity = x.Circularity,
                    x = x.X,
                    y = x.Y,
                    width = x.Width,
                    height = x.Height
                })));
                summary["bestArea"] = top.Area;
                summary["selectedIndex"] = System.Array.FindIndex(detections, x => x.Index == top.Index);
            }
            else
            {
                outputs["found"] = VisionValue.Boolean(false);
                outputs["blobs"] = VisionValue.String("[]");
            }
            var diag = CoordinateValidation.Diagnostics(Type,
                ("mode", mode), ("count", detections.Length), ("inputCount", inputCount), ("filteredOutCount", filteredOutCount),
                ("truncated", truncated), ("resultComplete", !truncated), ("emittedArea", emittedArea), ("candidateArea", candidateArea),
                ("selectionRule", "largestArea"), ("selectedIndex", outputs.TryGetValue("x", out _) ? summary.GetValueOrDefault("selectedIndex") : null),
                ("minArea", minArea), ("maxArea", maxArea), ("threshold", threshold),
                ("inputEncoding", threshold > 0 ? "threshold" : "binary"),
                ("sortBy", sortBy), ("roi", roi?.Type.ToString() ?? "FullImage"));
            outputs["diagnostics"] = VisionValue.String(diag);
            summary["diagnostics"] = diag;
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
        }
        finally
        {
            ownedGray?.Dispose();
        }
    }

    private static bool IsBinary(Mat source)
    {
        if (source.Empty()) return false;
        using var value = new Mat();
        using var equal = new Mat();
        for (var channel = 0; channel < source.Channels(); channel++)
        {
            Cv2.ExtractChannel(source, value, channel);
            Cv2.MinMaxLoc(value, out double min, out double max);
            if (double.IsNaN(min) || double.IsNaN(max) || double.IsInfinity(min) || double.IsInfinity(max) || min < 0) return false;
            if (min == max) continue;
            Cv2.Compare(value, min, equal, CmpTypes.EQ);
            var atMinimum = Cv2.CountNonZero(equal);
            Cv2.Compare(value, max, equal, CmpTypes.EQ);
            if (atMinimum + Cv2.CountNonZero(equal) != value.Rows * value.Cols) return false;
        }
        return true;
    }

    private static NodeExecutorResult BinaryInputFailure(VisionImage source, string type)
    {
        const string reason = "inputNotBinary";
        var diag = CoordinateValidation.Diagnostics(type, ("found", false), ("reason", reason),
            ("threshold", 0), ("requiredAction", "select-threshold-or-binarize-input"));
        return new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(source), ["found"] = VisionValue.Boolean(false),
            ["count"] = VisionValue.Integer(0), ["inputCount"] = VisionValue.Integer(0),
            ["truncated"] = VisionValue.Boolean(false), ["detections"] = VisionValue.Detections([]),
            ["diagnostics"] = VisionValue.String(diag)
        }, new Dictionary<string, object?> { ["found"] = false, ["reason"] = reason, ["inputNotBinary"] = true, ["diagnostics"] = diag });
    }

    /// <summary>
    /// 分析域：domainImage 的域 ∩ region 输入 ∩ canvas ROI。全部为 null 时返回 null（整幅图）。
    /// 用 region 的 run 表达而不是整幅掩膜，避免每次运行都分配一张全尺寸图。
    /// </summary>
    private static Dictionary<int, List<(int Start, int End)>> BuildDomainRows(VisionRegion domain)
    {
        var rows = new Dictionary<int, List<(int Start, int End)>>();
        foreach (var component in domain.Components)
        foreach (var run in component.Runs)
        {
            if (!rows.TryGetValue(run.Row, out var intervals)) rows[run.Row] = intervals = [];
            intervals.Add((run.StartColumn, run.EndColumn));
        }
        foreach (var intervals in rows.Values) intervals.Sort((a, b) => a.Start.CompareTo(b.Start));
        return rows;
    }

    private static bool DomainContains(Dictionary<int, List<(int Start, int End)>> rows, int x, int y)
        => rows.TryGetValue(y, out var intervals) && intervals.Any(interval => x >= interval.Start && x <= interval.End);

    private static bool TouchesDomainBoundary(VisionRegionComponent component,
        Dictionary<int, List<(int Start, int End)>> domainRows)
    {
        foreach (var run in component.Runs)
        for (var x = run.StartColumn; x <= run.EndColumn; x++)
        {
            if (!DomainContains(domainRows, x - 1, run.Row) || !DomainContains(domainRows, x + 1, run.Row)
                || !DomainContains(domainRows, x, run.Row - 1) || !DomainContains(domainRows, x, run.Row + 1)) return true;
        }
        return false;
    }

    private static double ProbeArea(Mat gray, VisionRegion? domain, double probeThreshold,
        VisionRegionComponent sourceComponent, CancellationToken cancellationToken)
    {
        using var probe = new Mat();
        OpenCvSharp.Cv2.Threshold(gray, probe, probeThreshold, 255, OpenCvSharp.ThresholdTypes.Binary);
        JLVisionOperators.FindBlobContours(probe, domain, out var contours, out var areas,
            out var regions, out _, cancellationToken);
        if (contours.Length == 0) return 0;
        var samples = new[]
        {
            new VisionPoint2D(sourceComponent.Runs[0].StartColumn, sourceComponent.Runs[0].Row),
            new VisionPoint2D(sourceComponent.Runs[0].EndColumn, sourceComponent.Runs[0].Row),
            new VisionPoint2D((sourceComponent.Runs[0].StartColumn + sourceComponent.Runs[0].EndColumn) / 2, sourceComponent.Runs[0].Row)
        };
        foreach (var (region, area) in regions.Zip(areas))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (samples.Any(sample => region.Runs.Any(run => sample.Y == run.Row && sample.X >= run.StartColumn && sample.X <= run.EndColumn)))
                return area;
        }
        return 0;
    }

    private static VisionRegion? AnalysisDomain(
        NodeExecutionContext context, VisionRegion? scoped, VisionRoi? roi, int width, int height, CancellationToken cancellationToken)
    {
        var domain = scoped;
        if (context.TryGetValue("region", out var regionValue))
        {
            var supplied = regionValue.Require<VisionRegion>("region");
            if (supplied.Width != width || supplied.Height != height)
                throw new InvalidOperationException("Region/image dimensions must match.");
            domain = domain is null ? supplied : RegionNodeHelpers.SetOperation(domain, supplied, "intersection", cancellationToken);
        }
        if (roi is not null)
        {
            using var mask = roi.BuildMask(new Size(width, height), cancellationToken);
            var roiRegion = RegionNodeHelpers.MaskRegion(mask, cancellationToken);
            domain = domain is null ? roiRegion : RegionNodeHelpers.SetOperation(domain, roiRegion, "intersection", cancellationToken);
        }
        return domain;
    }
}
