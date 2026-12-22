using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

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
