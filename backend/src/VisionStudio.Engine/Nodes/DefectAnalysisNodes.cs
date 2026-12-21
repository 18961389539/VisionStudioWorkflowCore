using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>缺陷分析六个节点的共用部分（2026-10-28）：检测列表读取与画布尺寸推断。</summary>
internal static class DefectAnalysisHelpers
{
    internal static VisionDetection[] ReadDetections(NodeExecutionContext context, string port, string nodeType)
    {
        var detections = context.Require<IReadOnlyList<VisionDetection>>(port);
        if (detections.Count > 10000)
            throw new InvalidOperationException($"{nodeType} {port} budget exceeded (max 10000 detections).");
        foreach (var detection in detections)
        {
            if (!double.IsFinite(detection.X) || !double.IsFinite(detection.Y)
                || !double.IsFinite(detection.Width) || !double.IsFinite(detection.Height)
                || !double.IsFinite(detection.Area))
                throw new InvalidOperationException($"{nodeType} {port} contains a non-finite geometry value.");
        }
        return detections.ToArray();
    }

    /// <summary>画布尺寸：显式参数优先，其次取图像端口，最后按检测包围盒推断。</summary>
    internal static (int Width, int Height) ResolveCanvas(NodeDefinition node, VisionImage? image, VisionDetection[] detections)
    {
        var width = node.GetInt("canvasWidth", 0);
        var height = node.GetInt("canvasHeight", 0);
        if (width > 0 && height > 0) return (width, height);
        if (image is not null && !image.Mat.Empty()) return (image.Width, image.Height);
        if (detections.Length == 0) return (Math.Max(1, width), Math.Max(1, height));
        var minX = detections.Min(d => d.BoundingBox.X);
        var minY = detections.Min(d => d.BoundingBox.Y);
        var maxX = detections.Max(d => d.BoundingBox.X + d.BoundingBox.Width);
        var maxY = detections.Max(d => d.BoundingBox.Y + d.BoundingBox.Height);
        return (Math.Max(1, Math.Max(width, (int)Math.Ceiling(maxX - Math.Min(0, minX)))),
                Math.Max(1, Math.Max(height, (int)Math.Ceiling(maxY - Math.Min(0, minY)))));
    }

    internal static VisionDetection Reindex(VisionDetection detection, int index)
        => detection with { Index = index };

    internal static bool RegionContains(VisionRegion region, double x, double y)
    {
        var column = (int)Math.Round(x);
        var row = (int)Math.Round(y);
        if (column < 0 || row < 0 || column >= region.Width || row >= region.Height) return false;
        foreach (var component in region.Components)
        foreach (var run in component.Runs)
        {
            if (run.Row != row) continue;
            if (column >= run.StartColumn && column <= run.EndColumn) return true;
        }
        return false;
    }

    /// <summary>把方向折叠到 0..180：10 度和 190 度是同一道划痕。</summary>
    internal static double FoldAngle(double degrees)
    {
        var value = degrees % 180.0;
        if (value < 0) value += 180.0;
        return value;
    }
}

/// <summary>
/// <summary>
/// 误报过滤（defect.filter，2026-12-18 契约升级）。
///
/// 面积/长度/宽度/圆度/方向/位置过滤；多级规则与优先级；按类别过滤；
/// 逐规则剔除数量与原因；白名单区域；边界缺陷保留策略；规则变更审计。
/// 输出 inputCount/keptCount/rejectedCount/rejectionReasons——不能只返回过滤后列表。
/// </summary>
public sealed class DefectFilterNode : IVisionNodeExecutor
{
    public string Type => "defect.filter";

    private sealed record FilterRule(
        string Name, int Priority,
        string Field, string Op, double Value, double Value2,
        int? MinClassId, int? MaxClassId,
        string? RejectReason);

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var detections = DetectionListInput.Read(context, cancellationToken).ToArray();
        var image = context.TryGetValue("image", out _) ? context.RequireImage("image") : null;
        var region = context.TryGetValue("region", out _) ? context.Require<VisionRegion>("region") : null;
        var whitelist = context.TryGetValue("whitelistRegion", out _) ? context.Require<VisionRegion>("whitelistRegion") : null;

        var minArea = node.GetDouble("minArea", 3);
        var maxArea = node.GetDouble("maxArea", 0);
        var maxAspect = node.GetDouble("maxAspectRatio", 0);
        var minCircularity = node.GetDouble("minCircularity", 0);
        var minContrast = node.GetDouble("minContrast", 0);
        var edgeMargin = node.GetDouble("edgeMarginPx", 0);
        var maxCount = node.GetInt("maxCount", 0);
        if (!double.IsFinite(minArea) || minArea < 0) throw new InvalidOperationException("defect.filter minArea must be >= 0.");
        if (!double.IsFinite(maxArea) || maxArea < 0) throw new InvalidOperationException("defect.filter maxArea must be >= 0 (0 disables).");
        if (!double.IsFinite(maxAspect) || maxAspect < 0) throw new InvalidOperationException("defect.filter maxAspectRatio must be >= 0 (0 disables).");
        if (!double.IsFinite(minCircularity) || minCircularity is < 0 or > 1) throw new InvalidOperationException("defect.filter minCircularity must be within 0..1.");
        if (!double.IsFinite(minContrast) || minContrast < 0) throw new InvalidOperationException("defect.filter minContrast must be >= 0 (0 disables).");
        if (!double.IsFinite(edgeMargin) || edgeMargin < 0) throw new InvalidOperationException("defect.filter edgeMarginPx must be >= 0.");
        if (maxCount is < 0 or > 10000) throw new InvalidOperationException("defect.filter maxCount must be within 0..10000 (0 = all).");
        var allowMissing = node.GetBool("allowMissingRequiredGates", false);
        var retention = (node.GetString("maxCountStrategy", "area") ?? "area").Trim().ToLowerInvariant();
        if (retention is not ("area" or "class-priority" or "confidence"))
            throw new InvalidOperationException("defect.filter maxCountStrategy must be area, class-priority or confidence.");

        var minLength = node.GetDouble("minLength", 0);
        var maxLength = node.GetDouble("maxLength", 0);
        var minWidth = node.GetDouble("minWidth", 0);
        var maxWidth = node.GetDouble("maxWidth", 0);
        var minAngleDeg = node.GetDouble("minAngleDeg", -180);
        var maxAngleDeg = node.GetDouble("maxAngleDeg", 180);
        var minClassId = node.GetInt("minClassId", -1);
        var maxClassId = node.GetInt("maxClassId", -1);
        var boundaryPolicy = (node.GetString("boundaryPolicy", "drop") ?? "drop").Trim().ToLowerInvariant();
        if (boundaryPolicy is not ("keep" or "drop" or "flag"))
            throw new InvalidOperationException("defect.filter boundaryPolicy must be keep, drop or flag.");

        var rulesJson = node.GetString("rulesJson", "") ?? "";
        var rules = ParseRules(rulesJson);
        var rulesHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(rulesJson) ? "legacy-gates" : rulesJson))).ToLowerInvariant();
        var auditEnabled = node.GetBool("enableAudit", true);
        var operatorName = node.GetString("operatorName", "") ?? "";
        var changeNote = node.GetString("changeNote", "") ?? "";

        if (!allowMissing && minContrast > 0 && image is null)
            throw new InvalidOperationException("defect.filter minContrast requires the image port; connect the inspected image or set minContrast to 0.");
        if (!allowMissing && edgeMargin > 0 && image is null && (node.GetInt("canvasWidth", 0) <= 0 || node.GetInt("canvasHeight", 0) <= 0))
            throw new InvalidOperationException("defect.filter edgeMarginPx requires an image or an explicit canvasWidth/canvasHeight pair.");

        var explicitCanvas = node.GetInt("canvasWidth", 0) > 0 && node.GetInt("canvasHeight", 0) > 0;
        var contrastGateAvailable = image is not null;
        var edgeGateAvailable = image is not null || explicitCanvas;
        var skippedGates = new List<object>();
        if (minContrast > 0 && !contrastGateAvailable)
            skippedGates.Add(new { gate = "contrast", reason = "image-port-missing" });
        if (edgeMargin > 0 && !edgeGateAvailable)
            skippedGates.Add(new { gate = "edge", reason = "image-and-explicit-canvas-missing" });
        var executedGates = new List<string> { "area" };
        if (maxAspect > 0) executedGates.Add("aspect");
        if (minCircularity > 0) executedGates.Add("circularity");
        if (minLength > 0 || maxLength > 0) executedGates.Add("length");
        if (minWidth > 0 || maxWidth > 0) executedGates.Add("width");
        if (minAngleDeg > -180 || maxAngleDeg < 180) executedGates.Add("orientation");
        if (minClassId >= 0 || maxClassId >= 0) executedGates.Add("class");
        if (rules.Count > 0) executedGates.Add("rules");
        if (region is not null) executedGates.Add("region");
        if (whitelist is not null) executedGates.Add("whitelist");
        if (edgeMargin > 0 && edgeGateAvailable) executedGates.Add("edge");
        if (minContrast > 0 && contrastGateAvailable) executedGates.Add("contrast");
        var skippedGatesJson = JsonSerializer.Serialize(skippedGates);

        var (canvasWidth, canvasHeight) = DefectAnalysisHelpers.ResolveCanvas(node, image, detections);
        var removed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["area"] = 0, ["aspect"] = 0, ["circularity"] = 0, ["contrast"] = 0, ["edge"] = 0,
            ["region"] = 0, ["count"] = 0, ["length"] = 0, ["width"] = 0, ["orientation"] = 0,
            ["class"] = 0, ["rules"] = 0, ["boundary"] = 0
        };
        var kept = new List<VisionDetection>(detections.Length);
        var discarded = new List<object>();
        var rejectionReasons = new List<object>();
        var ruleRejectCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var boundaryFlagged = 0;
        var whitelistBypassed = 0;

        foreach (var detection in detections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var centreX = detection.BoundingBox.X + detection.BoundingBox.Width / 2;
            var centreY = detection.BoundingBox.Y + detection.BoundingBox.Height / 2;

            if (whitelist is not null && DefectAnalysisHelpers.RegionContains(whitelist, centreX, centreY))
            {
                whitelistBypassed++;
                kept.Add(detection);
                continue;
            }

            var nearEdge = edgeMargin > 0 && edgeGateAvailable && (
                centreX < edgeMargin || centreY < edgeMargin
                || centreX > canvasWidth - edgeMargin || centreY > canvasHeight - edgeMargin);
            if (nearEdge)
            {
                if (boundaryPolicy == "drop")
                {
                    removed["boundary"]++; removed["edge"]++;
                    Record(detection, "boundary", "edge-contact", rejectionReasons, discarded);
                    continue;
                }
                if (boundaryPolicy == "flag") boundaryFlagged++;
            }

            if (detection.Area < minArea || maxArea > 0 && detection.Area > maxArea)
            {
                removed["area"]++; Record(detection, "area", detection.Area < minArea ? "area-below-min" : "area-above-max", rejectionReasons, discarded);
                continue;
            }

            var longSide = Math.Max(detection.Width, detection.Height);
            var shortSide = Math.Min(detection.Width, detection.Height);
            if (maxAspect > 0 && shortSide > 1e-9 && longSide / shortSide > maxAspect)
            {
                removed["aspect"]++; Record(detection, "aspect", "aspect-above-max", rejectionReasons, discarded);
                continue;
            }
            if (minCircularity > 0 && detection.Circularity < minCircularity)
            {
                removed["circularity"]++; Record(detection, "circularity", "circularity-below-min", rejectionReasons, discarded);
                continue;
            }
            if ((minLength > 0 && longSide < minLength) || (maxLength > 0 && longSide > maxLength))
            {
                removed["length"]++; Record(detection, "length", "length-out-of-range", rejectionReasons, discarded);
                continue;
            }
            if ((minWidth > 0 && shortSide < minWidth) || (maxWidth > 0 && shortSide > maxWidth))
            {
                removed["width"]++; Record(detection, "width", "width-out-of-range", rejectionReasons, discarded);
                continue;
            }
            var angle = detection.BoundingBox.AngleDeg;
            if ((minAngleDeg > -180 || maxAngleDeg < 180) && (angle < minAngleDeg || angle > maxAngleDeg))
            {
                removed["orientation"]++; Record(detection, "orientation", "angle-out-of-range", rejectionReasons, discarded);
                continue;
            }
            if (minClassId >= 0 || maxClassId >= 0)
            {
                var classId = detection.ClassId ?? -1;
                if (classId < 0 || (minClassId >= 0 && classId < minClassId) || (maxClassId >= 0 && classId > maxClassId))
                {
                    removed["class"]++; Record(detection, "class", "class-out-of-range", rejectionReasons, discarded);
                    continue;
                }
            }

            if (region is not null && !DefectAnalysisHelpers.RegionContains(region, centreX, centreY))
            {
                removed["region"]++; Record(detection, "region", "outside-region", rejectionReasons, discarded);
                continue;
            }

            if (rules.Count > 0)
            {
                var ruleHit = MatchRule(rules, detection, angle);
                if (ruleHit is not null)
                {
                    removed["rules"]++;
                    ruleRejectCounts[ruleHit.Name] = ruleRejectCounts.GetValueOrDefault(ruleHit.Name) + 1;
                    Record(detection, "rule:" + ruleHit.Name, ruleHit.RejectReason ?? "rule-reject", rejectionReasons, discarded);
                    continue;
                }
            }

            if (minContrast > 0 && contrastGateAvailable && image is not null)
            {
                var contrast = DefectGeometryAlgorithms.LocalContrast(image.Mat, detection);
                if (contrast < minContrast)
                {
                    removed["contrast"]++; Record(detection, "contrast", "contrast-below-min", rejectionReasons, discarded);
                    continue;
                }
            }

            kept.Add(detection);
        }

        if (maxCount > 0 && kept.Count > maxCount)
        {
            var ordered = retention switch
            {
                "class-priority" => kept.OrderBy(item => item.ClassId ?? int.MaxValue).ThenByDescending(item => item.Area).ThenBy(item => item.Index),
                "confidence" => kept.OrderByDescending(item => item.Confidence ?? double.NegativeInfinity).ThenByDescending(item => item.Area).ThenBy(item => item.Index),
                _ => kept.OrderByDescending(item => item.Area).ThenBy(item => item.Index)
            };
            var selectedIndices = ordered.Take(maxCount).Select(item => item.Index).ToHashSet();
            foreach (var item in kept.Where(item => !selectedIndices.Contains(item.Index)))
                Record(item, "count", "maxCount", rejectionReasons, discarded);
            removed["count"] += kept.Count - maxCount;
            kept = kept.Where(item => selectedIndices.Contains(item.Index)).ToList();
        }

        var result = kept.Select((item, index) => DefectAnalysisHelpers.Reindex(item, index)).ToArray();
        var discardedJson = JsonSerializer.Serialize(discarded);
        var removedTotal = detections.Length - result.Length;
        var rejectionReasonsJson = JsonSerializer.Serialize(rejectionReasons);
        var filterAuditJson = JsonSerializer.Serialize(new
        {
            schema = "defect-filter-audit-v1",
            timestamp = DateTime.UtcNow.ToString("o"),
            operatorName,
            changeNote,
            rulesHash,
            rulesCount = rules.Count,
            legacyGates = new { minArea, maxArea, maxAspect, minCircularity, minContrast, edgeMargin },
            executedGates = executedGates.ToArray(),
            boundaryPolicy,
            auditEnabled
        });
        timer.Stop();

        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("inputCount", detections.Length), ("count", result.Length), ("removedCount", removedTotal),
            ("keptCount", result.Length), ("rejectedCount", removedTotal),
            ("removedBy", string.Join(",", removed.Where(pair => pair.Value > 0).Select(pair => $"{pair.Key}={pair.Value}"))),
            ("minArea", minArea), ("maxArea", maxArea), ("maxAspectRatio", maxAspect), ("minCircularity", minCircularity),
            ("minContrast", minContrast), ("edgeMarginPx", edgeMargin), ("canvas", $"{canvasWidth}x{canvasHeight}"),
            ("regionGate", region is not null), ("whitelistGate", whitelist is not null),
            ("whitelistBypassCount", whitelistBypassed), ("boundaryPolicy", boundaryPolicy), ("boundaryFlaggedCount", boundaryFlagged),
            ("maxCount", maxCount), ("maxCountStrategy", retention),
            ("rulesHash", rulesHash), ("ruleRejectCounts", ruleRejectCounts),
            ("allowMissingRequiredGates", allowMissing),
            ("skippedGates", skippedGatesJson),
            ("executedGates", executedGates.ToArray()), ("discarded", discardedJson),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["detections"] = VisionValue.Detections(result),
                ["count"] = VisionValue.Integer(result.Length),
                ["inputCount"] = VisionValue.Integer(detections.Length),
                ["keptCount"] = VisionValue.Integer(result.Length),
                ["rejectedCount"] = VisionValue.Integer(removedTotal),
                ["rejectionReasons"] = VisionValue.String(rejectionReasonsJson),
                ["removedCount"] = VisionValue.Integer(removedTotal),
                ["removedByJson"] = VisionValue.String(JsonSerializer.Serialize(removed)),
                ["ruleRejectCountsJson"] = VisionValue.String(JsonSerializer.Serialize(ruleRejectCounts)),
                ["discardedByJson"] = VisionValue.String(discardedJson),
                ["skippedGatesJson"] = VisionValue.String(skippedGatesJson),
                ["skippedGateCount"] = VisionValue.Integer(skippedGates.Count),
                ["whitelistBypassCount"] = VisionValue.Integer(whitelistBypassed),
                ["boundaryFlaggedCount"] = VisionValue.Integer(boundaryFlagged),
                ["filterAuditJson"] = VisionValue.String(filterAuditJson),
                ["rulesHash"] = VisionValue.String(rulesHash),
                ["found"] = VisionValue.Boolean(result.Length > 0),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["inputCount"] = detections.Length, ["count"] = result.Length, ["keptCount"] = result.Length,
                ["rejectedCount"] = removedTotal, ["removedCount"] = removedTotal,
                ["removedBy"] = removed, ["ruleRejectCounts"] = ruleRejectCounts,
                ["canvas"] = $"{canvasWidth}x{canvasHeight}",
                ["whitelistBypassCount"] = whitelistBypassed, ["boundaryFlaggedCount"] = boundaryFlagged,
                ["rulesHash"] = rulesHash,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));

        static void Record(VisionDetection detection, string gate, string reason,
            List<object> reasons, List<object> discarded)
        {
            reasons.Add(new { index = detection.Index, gate, reason, area = detection.Area, classId = detection.ClassId });
            if (discarded.Count < 256)
                discarded.Add(new { index = detection.Index, classId = detection.ClassId, area = detection.Area, reason = gate + ":" + reason });
        }
    }

    private static FilterRule? MatchRule(List<FilterRule> rules, VisionDetection detection, double angle)
    {
        foreach (var rule in rules)
        {
            if (rule.MinClassId is { } minC)
            {
                var classId = detection.ClassId ?? -1;
                if (classId < 0 || classId < minC) continue;
            }
            if (rule.MaxClassId is { } maxC)
            {
                var classId = detection.ClassId ?? -1;
                if (classId < 0 || classId > maxC) continue;
            }
            double actual = rule.Field switch
            {
                "area" => detection.Area,
                "length" => Math.Max(detection.Width, detection.Height),
                "width" => Math.Min(detection.Width, detection.Height),
                "circularity" => detection.Circularity,
                "aspect" => Math.Min(detection.Width, detection.Height) > 1e-9
                    ? Math.Max(detection.Width, detection.Height) / Math.Min(detection.Width, detection.Height) : 999,
                "angle" => angle,
                "confidence" => detection.Confidence ?? 0,
                _ => detection.Area
            };
            var hit = rule.Op switch
            {
                "<" => actual < rule.Value,
                "<=" => actual <= rule.Value,
                ">" => actual > rule.Value,
                ">=" => actual >= rule.Value,
                "range" => actual >= rule.Value && actual <= rule.Value2,
                _ => false
            };
            if (hit) return rule;
        }
        return null;
    }

    private static List<FilterRule> ParseRules(string json)
    {
        var result = new List<FilterRule>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "rule" : "rule";
                var priority = item.TryGetProperty("priority", out var p) && p.TryGetInt32(out var pi) ? pi : 100;
                var field = item.TryGetProperty("field", out var f) ? f.GetString() ?? "area" : "area";
                var op = item.TryGetProperty("op", out var o) ? o.GetString() ?? "<" : "<";
                var value = item.TryGetProperty("value", out var v) && v.TryGetDouble(out var vd) ? vd : 0;
                var value2 = item.TryGetProperty("value2", out var v2) && v2.TryGetDouble(out var v2d) ? v2d : 0;
                int? minClass = item.TryGetProperty("minClassId", out var mc) && mc.TryGetInt32(out var mci) ? mci : null;
                int? maxClass = item.TryGetProperty("maxClassId", out var xc) && xc.TryGetInt32(out var xci) ? xci : null;
                var reason = item.TryGetProperty("reason", out var r) ? r.GetString() : null;
                result.Add(new FilterRule(name, priority, field, op, value, value2, minClass, maxClass, reason));
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"defect.filter rulesJson is invalid: {ex.Message}", ex);
        }
        return result.OrderBy(r => r.Priority).ToList();
    }
}

/// <summary>
/// 缺陷几何特征（defect.geometry，2026-12-18 契约升级）。
///
/// 逐缺陷输出：面积、周长、长宽、长宽比、圆度、矩形度、凸度、主方向、骨架长度、
/// 最大内接圆、最小外接矩形；像素/毫米单位；几何不确定度；缺陷类型专用特征；
/// 边界接触缺陷单独标记。有轮廓用最小外接矩形（精确），无轮廓退回包围盒并在诊断写明。
/// </summary>
public sealed class DefectGeometryNode : IVisionNodeExecutor
{
    public string Type => "defect.geometry";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var detections = DefectAnalysisHelpers.ReadDetections(context, "detections", Type);
        var contours = context.TryGetValue("contours", out _)
            ? context.Require<IReadOnlyList<VisionContour>>("contours")
            : null;

        var maxDefects = node.GetInt("maxDefects", 200);
        if (maxDefects is < 1 or > 10000) throw new InvalidOperationException("defect.geometry maxDefects must be within 1..10000.");
        var elongationThreshold = node.GetDouble("elongationThreshold", 3);
        if (!double.IsFinite(elongationThreshold) || elongationThreshold < 1)
            throw new InvalidOperationException("defect.geometry elongationThreshold must be >= 1.");
        var angleMode = (node.GetString("angleMode", "length-weighted") ?? "length-weighted").Trim().ToLowerInvariant();
        if (angleMode is not ("length-weighted" or "mean"))
            throw new InvalidOperationException("defect.geometry angleMode must be length-weighted or mean.");
        var offset = node.GetInt("contourOffset", 0);
        if (offset < 0) throw new InvalidOperationException("defect.geometry contourOffset must be >= 0.");
        var selection = (node.GetString("selectionStrategy", "first") ?? "first").Trim().ToLowerInvariant();
        if (selection is not ("first" or "largest-area")) throw new InvalidOperationException("defect.geometry selectionStrategy must be first or largest-area.");
        var pairingMode = (node.GetString("pairingMode", "positional") ?? "positional").Trim().ToLowerInvariant();
        if (pairingMode is not ("positional" or "detection-index" or "source-index"))
            throw new InvalidOperationException("defect.geometry pairingMode must be positional, detection-index or source-index.");
        var maxContourPoints = node.GetInt("maxContourPoints", 2_000_000);
        if (maxContourPoints is < 1000 or > 100_000_000)
            throw new InvalidOperationException("defect.geometry maxContourPoints must be within 1000..100000000.");

        // 单位与比例尺：scale 为每像素对应多少 measurementUnit。
        var measurementUnit = (node.GetString("measurementUnit", "px") ?? "px").Trim().ToLowerInvariant();
        if (measurementUnit is not ("px" or "mm" or "um" or "in"))
            throw new InvalidOperationException("defect.geometry measurementUnit must be px, mm, um or in.");
        var scale = node.GetDouble("scale", 1);
        if (!double.IsFinite(scale) || scale <= 0 || scale > 1000)
            throw new InvalidOperationException("defect.geometry scale must be within (0,1000].");
        if (measurementUnit == "px") scale = 1;

        var canvasWidth = node.GetDouble("canvasWidth", 0);
        var canvasHeight = node.GetDouble("canvasHeight", 0);
        var edgeMargin = node.GetDouble("edgeMarginPx", 0);
        if (!double.IsFinite(canvasWidth) || canvasWidth < 0 || !double.IsFinite(canvasHeight) || canvasHeight < 0)
            throw new InvalidOperationException("defect.geometry canvasWidth/canvasHeight must be >= 0.");
        if (!double.IsFinite(edgeMargin) || edgeMargin < 0)
            throw new InvalidOperationException("defect.geometry edgeMarginPx must be >= 0.");
        if ((canvasWidth > 0) != (canvasHeight > 0))
            throw new InvalidOperationException("defect.geometry canvasWidth and canvasHeight must both be 0 or both be positive.");

        if (contours is not null && pairingMode == "positional" && contours.Count != detections.Length + offset)
            throw new InvalidOperationException($"defect.geometry requires one contour per detection: got {contours.Count}, expected {detections.Length + offset} with contourOffset={offset} and pairingMode=positional. Use pairingMode=detection-index/source-index when the upstream contour list is reordered.");
        var useContours = contours is not null;
        var positionalIndexMismatches = 0;
        if (contours is not null)
        {
            long totalContourPoints = 0;
            for (var i = 0; i < contours.Count; i++)
            {
                if (contours[i] is null || contours[i].Points is null)
                    throw new InvalidOperationException($"defect.geometry contour {i} is null.");
                totalContourPoints += contours[i].Points.Count;
                if (contours[i].Index != i) positionalIndexMismatches++;
            }
            if (totalContourPoints > maxContourPoints)
                throw new InvalidOperationException($"defect.geometry stage=contour-point-budget: contourCount={contours.Count}, totalPoints={totalContourPoints}, maxContourPoints={maxContourPoints}. Measure fewer contours or simplify them before geometry.");
            if (pairingMode == "positional" && positionalIndexMismatches > 0)
                throw new InvalidOperationException($"defect.geometry stage=positional-pairing: contourCount={contours.Count}, indexMismatchCount={positionalIndexMismatches}; contour.Index does not match list position, so positional pairing may bind the wrong contour. Use pairingMode=detection-index or source-index after a reorder.");
        }
        var selectedIndices = selection == "largest-area"
            ? Enumerable.Range(0, detections.Length).OrderByDescending(i => detections[i].Area).ThenBy(i => detections[i].Index).Take(maxDefects).ToArray()
            : Enumerable.Range(0, Math.Min(maxDefects, detections.Length)).ToArray();
        var selectedSet = selectedIndices.ToHashSet();
        var entries = new List<object>();
        double maxLength = 0, maxWidth = 0, totalArea = 0, totalPerimeter = 0;
        double maxCircularity = 0, maxRectangularity = 0, maxConvexity = 0;
        double maxSkeleton = 0, maxInscribedRadius = 0;
        int elongated = 0, boundaryTouching = 0, scratchLike = 0, blobLike = 0;
        double angleWeight = 0, angleSum = 0, plainAngleSum = 0, meanCos = 0, meanSin = 0;

        for (var index = 0; index < detections.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var detection = detections[index];
            double length, width, angle;
            string source;
            VisionContour? contour = null;
            if (useContours)
            {
                var contourList = contours!;
                var contourIndex = pairingMode switch
                {
                    "detection-index" => detection.Index,
                    "source-index" => detection.SourceIndex ?? detection.Index,
                    _ => offset + index
                };
                if (contourIndex < 0 || contourIndex >= contourList.Count)
                    throw new InvalidOperationException($"defect.geometry stage=pairing: pairingMode={pairingMode}, detectionIndex={index}, contourIndex={contourIndex}, contourCount={contourList.Count}; no contour can be bound.");
                contour = contourList[contourIndex];
            }
            if (contour is not null && contour.Points.Count >= 3)
            {
                (length, width, angle) = DefectGeometryAlgorithms.MeasureContour(contour.Points);
                source = "contour";
            }
            else if (contour is not null)
                throw new InvalidOperationException($"defect.geometry paired contour has fewer than three points (detectionIndex={index}, pairingMode={pairingMode}).");
            else
            {
                length = Math.Max(detection.Width, detection.Height);
                width = Math.Min(detection.Width, detection.Height);
                angle = DefectAnalysisHelpers.FoldAngle(detection.BoundingBox.AngleDeg);
                source = "bbox";
            }

            var elongation = width > 1e-9 ? length / width : length > 0 ? double.MaxValue : 0;
            var perimeter = detection.Perimeter > 0 ? detection.Perimeter : 2 * (length + width);
            var area = detection.Area;
            // 圆度 / 矩形度 / 凸度
            var circularity = perimeter > 1e-9 ? Math.Clamp(4 * Math.PI * area / (perimeter * perimeter), 0, 1) : 0;
            var minRectArea = Math.Max(length * width, 1e-9);
            var rectangularity = Math.Clamp(area / minRectArea, 0, 1);
            // 凸度：无轮廓时用圆度上限近似（周长越小越凸）；有轮廓用真实凸包。
            var convexity = contour is not null && contour.Points.Count >= 3
                ? ConvexityFromPoints(contour.Points, area)
                : Math.Clamp(circularity, 0, 1);
            var minRectHalfDiag = 0.5 * Math.Sqrt(length * length + width * width);
            var inscribedRadius = 0.5 * Math.Min(length, width);
            var skeletonLength = EstimateSkeletonLength(length, width, elongation, area);

            // 不合定度：轮廓=亚像素级；包围盒=±0.5px 量化。
            var lengthSigma = source == "contour" ? 0.25 : 0.5;
            var widthSigma = source == "contour" ? 0.25 : 0.5;
            var angleSigma = source == "contour" ? 1.0 : (elongation > 2 ? 2.0 : 15.0);

            // 边界接触：包围盒进入画布边缘 margin（或未知画布时贴检测框边缘）。
            var touching = IsBoundaryTouching(detection, canvasWidth, canvasHeight, edgeMargin);
            if (touching) boundaryTouching++;

            // 缺陷类型专用特征（几何推断，不替代 classify）。
            var typeHint = elongation >= elongationThreshold ? "scratch-like"
                : circularity >= 0.7 ? "blob-like"
                : touching ? "edge-like" : "irregular";
            if (typeHint == "scratch-like") scratchLike++;
            if (typeHint == "blob-like") blobLike++;

            if (length > maxLength) maxLength = length;
            if (width > maxWidth) maxWidth = width;
            totalArea += area;
            totalPerimeter += perimeter;
            if (circularity > maxCircularity) maxCircularity = circularity;
            if (rectangularity > maxRectangularity) maxRectangularity = rectangularity;
            if (convexity > maxConvexity) maxConvexity = convexity;
            if (skeletonLength > maxSkeleton) maxSkeleton = skeletonLength;
            if (inscribedRadius > maxInscribedRadius) maxInscribedRadius = inscribedRadius;

            if (elongation >= elongationThreshold)
            {
                elongated++;
                var radians = angle * 2 * Math.PI / 180.0;
                if (angleMode == "mean")
                {
                    meanCos += Math.Cos(radians);
                    meanSin += Math.Sin(radians);
                }
                else
                {
                    angleWeight += length;
                    angleSum += Math.Cos(radians) * length;
                    plainAngleSum += Math.Sin(radians) * length;
                }
            }

            if (selectedSet.Contains(index))
            {
                // 物理单位换算
                var lengthPhys = length * scale;
                var widthPhys = width * scale;
                var areaPhys = area * scale * scale;
                var perimeterPhys = perimeter * scale;
                var skeletonPhys = skeletonLength * scale;
                var inscribedPhys = inscribedRadius * scale;

                entries.Add(new
                {
                    index = detection.Index,
                    detectionIndex = index,
                    x = Math.Round(detection.X, 3),
                    y = Math.Round(detection.Y, 3),
                    // 像素量
                    lengthPx = Math.Round(length, 3),
                    widthPx = Math.Round(width, 3),
                    areaPx = Math.Round(area, 2),
                    perimeterPx = Math.Round(perimeter, 3),
                    skeletonLengthPx = Math.Round(skeletonLength, 3),
                    inscribedRadiusPx = Math.Round(inscribedRadius, 3),
                    // 物理量（measurementUnit）
                    unit = measurementUnit,
                    scale,
                    length = Math.Round(lengthPhys, 4),
                    width = Math.Round(widthPhys, 4),
                    area = Math.Round(areaPhys, 4),
                    perimeter = Math.Round(perimeterPhys, 4),
                    skeletonLength = Math.Round(skeletonPhys, 4),
                    maxInscribedCircle = new
                    {
                        x = Math.Round(detection.X + detection.Width / 2, 3),
                        y = Math.Round(detection.Y + detection.Height / 2, 3),
                        radiusPx = Math.Round(inscribedRadius, 3),
                        radius = Math.Round(inscribedPhys, 4),
                        radiusUnit = measurementUnit
                    },
                    boundingBox = new
                    {
                        x = Math.Round(detection.BoundingBox.X, 3),
                        y = Math.Round(detection.BoundingBox.Y, 3),
                        width = Math.Round(detection.BoundingBox.Width * scale, 4),
                        height = Math.Round(detection.BoundingBox.Height * scale, 4),
                        angleDeg = Math.Round(detection.BoundingBox.AngleDeg, 2),
                        unit = measurementUnit
                    },
                    minAreaRect = new
                    {
                        length = Math.Round(lengthPhys, 4),
                        width = Math.Round(widthPhys, 4),
                        angleDeg = Math.Round(angle, 2),
                        unit = measurementUnit
                    },
                    aspect = Math.Round(Math.Min(elongation, 999999), 3),
                    elongation = Math.Round(Math.Min(elongation, 999999), 3),
                    circularity = Math.Round(circularity, 4),
                    rectangularity = Math.Round(rectangularity, 4),
                    convexity = Math.Round(convexity, 4),
                    fill = Math.Round(detection.Width * detection.Height > 1e-9 ? area / (detection.Width * detection.Height) : 0, 4),
                    angleDeg = Math.Round(angle, 2),
                    dominantAngleDeg = Math.Round(angle, 2),
                    // 不确定度（1σ）
                    uncertainty = new
                    {
                        lengthSigma = Math.Round(lengthSigma * scale, 4),
                        widthSigma = Math.Round(widthSigma * scale, 4),
                        angleSigmaDeg = Math.Round(angleSigma, 2),
                        areaSigma = Math.Round(2 * Math.Max(lengthSigma * width, widthSigma * length) * scale * scale, 4),
                        unit = measurementUnit,
                        basis = source == "contour" ? "subpixel-contour" : "bbox-quantization"
                    },
                    // 边界接触
                    boundaryTouching = touching,
                    edgeDistancePx = Math.Round(EdgeDistance(detection, canvasWidth, canvasHeight), 3),
                    // 类型专用特征
                    typeHint,
                    typeFeatures = typeHint switch
                    {
                        "scratch-like" => (object)new Dictionary<string, object?>
                        {
                            ["linearity"] = Math.Round(Math.Min(elongation / Math.Max(1, elongationThreshold), 99.0), 3),
                            ["orientationStable"] = elongation >= elongationThreshold * 1.5
                        },
                        "blob-like" => (object)new Dictionary<string, object?>
                        {
                            ["compactness"] = Math.Round(circularity, 4),
                            ["equivalentDiameter"] = Math.Round(2 * inscribedRadius, 3)
                        },
                        "edge-like" => (object)new Dictionary<string, object?>
                        {
                            ["touchesBoundary"] = touching,
                            ["edgeDistancePx"] = Math.Round(EdgeDistance(detection, canvasWidth, canvasHeight), 3)
                        },
                        _ => (object)new Dictionary<string, object?>
                        {
                            ["irregularity"] = Math.Round(1 - convexity, 4)
                        }
                    },
                    classId = detection.ClassId,
                    source,
                    measurementSource = source,
                    // 兼容旧键
                    lengthLegacy = Math.Round(length, 3),
                    widthLegacy = Math.Round(width, 3)
                });
            }
        }

        var dominantAngle = 0d;
        if (elongated > 0)
        {
            var meanAngle = angleMode == "mean"
                ? Math.Atan2(meanSin, meanCos)
                : angleWeight > 1e-9 ? Math.Atan2(plainAngleSum, angleSum) : double.NaN;
            if (double.IsFinite(meanAngle))
                dominantAngle = DefectAnalysisHelpers.FoldAngle(meanAngle * 90.0 / Math.PI);
        }

        timer.Stop();
        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("count", detections.Length), ("elongatedCount", elongated),
            ("geometrySource", useContours ? "contour" : "bbox"), ("maxDefects", maxDefects),
            ("pairingMode", pairingMode), ("positionalIndexMismatchCount", positionalIndexMismatches),
            ("maxContourPoints", maxContourPoints),
            ("measuredCount", entries.Count), ("unmeasuredCount", detections.Length - entries.Count),
            ("truncated", detections.Length > entries.Count), ("selectionStrategy", selection),
            ("measuredDetectionIndices", selectedIndices),
            ("elongationThreshold", elongationThreshold), ("angleMode", angleMode),
            ("measurementUnit", measurementUnit), ("scale", scale),
            ("maxLength", maxLength), ("maxWidth", maxWidth), ("dominantAngleDeg", dominantAngle),
            ("maxCircularity", maxCircularity), ("maxRectangularity", maxRectangularity), ("maxConvexity", maxConvexity),
            ("maxSkeletonLength", maxSkeleton), ("maxInscribedRadius", maxInscribedRadius),
            ("boundaryTouchingCount", boundaryTouching), ("scratchLikeCount", scratchLike), ("blobLikeCount", blobLike),
            ("edgeMarginPx", edgeMargin), ("canvasWidth", canvasWidth), ("canvasHeight", canvasHeight),
            ("uncertaintyBasis", useContours ? "subpixel-contour" : "bbox-quantization"),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["geometryJson"] = VisionValue.String(JsonSerializer.Serialize(entries)),
                ["count"] = VisionValue.Integer(detections.Length),
                ["maxLength"] = VisionValue.Double(maxLength * scale),
                ["maxWidth"] = VisionValue.Double(maxWidth * scale),
                ["dominantAngleDeg"] = VisionValue.Double(dominantAngle),
                ["elongatedCount"] = VisionValue.Integer(elongated),
                ["totalArea"] = VisionValue.Double(totalArea * scale * scale),
                ["totalPerimeter"] = VisionValue.Double(totalPerimeter * scale),
                ["maxCircularity"] = VisionValue.Double(maxCircularity),
                ["maxRectangularity"] = VisionValue.Double(maxRectangularity),
                ["maxConvexity"] = VisionValue.Double(maxConvexity),
                ["maxSkeletonLength"] = VisionValue.Double(maxSkeleton * scale),
                ["maxInscribedRadius"] = VisionValue.Double(maxInscribedRadius * scale),
                ["boundaryTouchingCount"] = VisionValue.Integer(boundaryTouching),
                ["scratchLikeCount"] = VisionValue.Integer(scratchLike),
                ["blobLikeCount"] = VisionValue.Integer(blobLike),
                ["measurementUnit"] = VisionValue.String(measurementUnit),
                ["scale"] = VisionValue.Double(scale),
                ["found"] = VisionValue.Boolean(detections.Length > 0),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["count"] = detections.Length, ["elongatedCount"] = elongated,
                ["geometrySource"] = useContours ? "contour" : "bbox",
                ["pairingMode"] = pairingMode,
                ["measuredCount"] = entries.Count, ["unmeasuredCount"] = detections.Length - entries.Count,
                ["truncated"] = detections.Length > entries.Count, ["selectionStrategy"] = selection,
                ["measuredDetectionIndices"] = selectedIndices,
                ["maxLength"] = Math.Round(maxLength * scale, 4), ["maxWidth"] = Math.Round(maxWidth * scale, 4),
                ["dominantAngleDeg"] = Math.Round(dominantAngle, 2),
                ["totalArea"] = Math.Round(totalArea * scale * scale, 4),
                ["totalPerimeter"] = Math.Round(totalPerimeter * scale, 4),
                ["maxCircularity"] = Math.Round(maxCircularity, 4),
                ["maxRectangularity"] = Math.Round(maxRectangularity, 4),
                ["maxConvexity"] = Math.Round(maxConvexity, 4),
                ["maxSkeletonLength"] = Math.Round(maxSkeleton * scale, 4),
                ["maxInscribedRadius"] = Math.Round(maxInscribedRadius * scale, 4),
                ["boundaryTouchingCount"] = boundaryTouching,
                ["scratchLikeCount"] = scratchLike, ["blobLikeCount"] = blobLike,
                ["measurementUnit"] = measurementUnit, ["scale"] = scale,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = useContours ? "opencv" : "managed", ["diagnostics"] = diagnostics
            }));
    }

    /// <summary>凸度 = 面积 / 凸包面积（轮廓点凸包）。</summary>
    private static double ConvexityFromPoints(IReadOnlyList<VisionPoint2D> points, double area)
    {
        if (points.Count < 3) return 1;
        // Andrew 单调链凸包
        var sorted = points.OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        var hull = new List<VisionPoint2D>(sorted.Length * 2);
        foreach (var p in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        var lower = hull.Count;
        for (var i = sorted.Length - 2; i >= 0; i--)
        {
            var p = sorted[i];
            while (hull.Count > lower && Cross(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        if (hull.Count > 1) hull.RemoveAt(hull.Count - 1);
        if (hull.Count < 3) return 1;
        double hullArea = 0;
        for (var i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            hullArea += a.X * b.Y - b.X * a.Y;
        }
        hullArea = Math.Abs(hullArea) / 2;
        return hullArea > 1e-9 ? Math.Clamp(area / hullArea, 0, 1) : 1;

        static double Cross(VisionPoint2D o, VisionPoint2D a, VisionPoint2D b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
    }

    /// <summary>骨架长度估计：细长取长轴，团状取等效圆周长/2 量级。</summary>
    private static double EstimateSkeletonLength(double length, double width, double elongation, double area)
    {
        if (elongation >= 2) return length;
        // 近圆/团块：中轴近似为等效直径 * π/2 的保守下界，用 2*sqrt(A/π) 近似。
        var equivalentDiameter = 2 * Math.Sqrt(Math.Max(area, 0) / Math.PI);
        return Math.Max(equivalentDiameter, width);
    }

    private static bool IsBoundaryTouching(VisionDetection detection, double canvasWidth, double canvasHeight, double edgeMargin)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0)
        {
            // 无画布：仅当包围盒贴原点边界时视为接触；诊断里写明 canvas 未提供。
            return detection.X <= 0 || detection.Y <= 0;
        }
        var margin = Math.Max(edgeMargin, 0.5);
        return detection.X <= margin || detection.Y <= margin
            || detection.X + detection.Width >= canvasWidth - margin
            || detection.Y + detection.Height >= canvasHeight - margin;
    }

    private static double EdgeDistance(VisionDetection detection, double canvasWidth, double canvasHeight)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0) return double.PositiveInfinity;
        var left = detection.X;
        var top = detection.Y;
        var right = canvasWidth - (detection.X + detection.Width);
        var bottom = canvasHeight - (detection.Y + detection.Height);
        return Math.Max(0, Math.Min(Math.Min(left, top), Math.Min(right, bottom)));
    }
}
