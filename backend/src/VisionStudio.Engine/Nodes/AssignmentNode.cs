using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.OpenCv.Matching;

namespace VisionStudio.Engine.Nodes;

public sealed class AssignmentNode : IVisionNodeExecutor
{
    public string Type => "match.assignment";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var referenceJson = context.TryGetValue("referenceJson", out var refPort) && refPort.Value is string refStr && !string.IsNullOrWhiteSpace(refStr)
            ? refStr
            : node.GetString("referenceJson", "");
        if (string.IsNullOrWhiteSpace(referenceJson))
            throw new InvalidOperationException("match.assignment requires non-empty referenceJson.");

        var parsedRef = ParseReferenceJson(referenceJson);

        var hasDetections = context.TryGetValue("detections", out var detectionsVal);
        var hasPoints = context.TryGetValue("measuredPoints", out var pointsVal);
        if (!hasDetections && !hasPoints)
            throw new InvalidOperationException("match.assignment requires either 'detections' or 'measuredPoints'.");
        if (hasDetections && hasPoints)
            throw new InvalidOperationException("match.assignment accepts either 'detections' or 'measuredPoints', not both simultaneously.");

        var anchor = node.GetString("anchor", "circleCenter").Trim().ToLowerInvariant();
        if (anchor is not ("circlecenter" or "bboxcenter" or "bboxtopleft" or "point"))
            throw new InvalidOperationException("match.assignment anchor must be circleCenter, bboxCenter, bboxTopLeft, or point.");

        var measuredFrame = node.GetString("measuredFrame", parsedRef.Frame).Trim();
        var measuredUnit = node.GetString("measuredUnit", parsedRef.Unit).Trim();
        var allowUnprovenPointsInMm = node.GetBool("allowUnprovenPointsInMm", false);

        var metaJson = context.TryGetValue("measuredMetaJson", out var metaVal) && metaVal.Value is string metaStr
            ? metaStr
            : node.GetString("measuredMetaJson", "");
        var parsedMeta = ParseMeasuredMeta(metaJson);

        var alignmentValid = context.TryGetValue("alignmentValid", out var alignVal) && alignVal.Value is bool alignBool
            ? alignBool
            : node.GetBool("alignmentValid", true);
        var inputTruncated = context.TryGetValue("inputTruncated", out var truncVal) && truncVal.Value is bool truncBool
            ? truncBool
            : node.GetBool("inputTruncated", false);
        var captureValid = context.TryGetValue("captureValid", out var capVal) && capVal.Value is bool capBool
            ? capBool
            : node.GetBool("captureValid", true);

        var maxDistance = node.GetDouble("maxDistance", 0.80);
        var classPolicy = node.GetString("classPolicy", "strict").Trim().ToLowerInvariant() switch
        {
            "ignore" => AssignmentClassPolicy.Ignore,
            "prefer" => AssignmentClassPolicy.Prefer,
            "strict" => AssignmentClassPolicy.Strict,
            _ => throw new InvalidOperationException("match.assignment classPolicy must be strict, prefer, or ignore.")
        };
        var anglePeriodDeg = node.GetDouble("anglePeriodDeg", 360.0);
        var maxAngle = node.GetDouble("maxAngle", 0.0);
        var maxSizeRatio = node.GetDouble("maxSizeRatio", 0.0);
        var weights = ParseWeights(node.GetString("weightsJson", ""));
        var missingCost = node.GetDouble("missingCost", 0.65);
        var extraCost = node.GetDouble("extraCost", 0.65);
        var ambiguityMargin = node.GetDouble("ambiguityMargin", 1e-4);
        var maxObjects = node.GetInt("maxObjects", 256);
        var timeBudgetMs = node.GetInt("timeBudgetMs", 50);
        var referenceVersion = node.GetString("referenceVersion", parsedRef.Version ?? "").Trim();
        var transformId = node.GetString("transformId", "").Trim();

        var measuredItems = new List<AssignmentMeasuredItem>();
        string anchorUsed;
        string inputSourceKind;

        if (hasDetections)
        {
            var detections = detectionsVal.Require<IReadOnlyList<VisionDetection>>("detections");
            inputSourceKind = "DetectionList";
            anchorUsed = anchor == "point" ? "circleCenter" : anchor;

            for (var i = 0; i < detections.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var d = detections[i];
                var (px, py) = anchorUsed switch
                {
                    "bboxtopleft" => (d.X, d.Y),
                    "bboxcenter" => (d.BoundingBox.X + d.BoundingBox.Width * 0.5, d.BoundingBox.Y + d.BoundingBox.Height * 0.5),
                    _ => d.Circle.Radius > 0 || d.Circle.X != 0 || d.Circle.Y != 0
                        ? (d.Circle.X, d.Circle.Y)
                        : (d.BoundingBox.X + d.BoundingBox.Width * 0.5, d.BoundingBox.Y + d.BoundingBox.Height * 0.5)
                };

                var origIdx = d.SourceIndex ?? d.Index;
                parsedMeta.Items.TryGetValue(origIdx, out var meta);
                var detClass = meta?.Class ?? (d.ClassId.HasValue ? $"class_{d.ClassId.Value}" : null);
                var detAngle = meta?.AngleDeg ?? (double.IsFinite(d.BoundingBox.AngleDeg) ? d.BoundingBox.AngleDeg : (double?)null);
                var detSize = meta?.Size ?? (d.Circle.Radius > 0 ? d.Circle.Radius * 2.0 : (d.Width > 0 ? d.Width : (double?)null));

                measuredItems.Add(new AssignmentMeasuredItem(
                    OriginalIndex: origIdx,
                    X: px,
                    Y: py,
                    Id: meta?.Id,
                    Class: detClass,
                    AngleDeg: detAngle,
                    Size: detSize));
            }
        }
        else
        {
            var points = pointsVal.Require<IReadOnlyList<VisionPoint2D>>("measuredPoints");
            inputSourceKind = "PointList";
            anchorUsed = "point";

            if (string.Equals(measuredUnit, "mm", StringComparison.OrdinalIgnoreCase)
                && !allowUnprovenPointsInMm
                && !parsedMeta.HasProvenance)
            {
                throw new InvalidOperationException(
                    "match.assignment received PointList with measuredUnit='mm' without coordinate provenance in measuredMetaJson. " +
                    "Map points upstream and supply provenance, or enable allowUnprovenPointsInMm only for controlled tests.");
            }

            for (var i = 0; i < points.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pt = points[i];
                parsedMeta.Items.TryGetValue(i, out var meta);
                measuredItems.Add(new AssignmentMeasuredItem(
                    OriginalIndex: meta?.OriginalIndex ?? i,
                    X: pt.X,
                    Y: pt.Y,
                    Id: meta?.Id,
                    Class: meta?.Class,
                    AngleDeg: meta?.AngleDeg,
                    Size: meta?.Size));
            }
        }

        var options = new AssignmentOptions(
            MaxDistance: maxDistance,
            ClassPolicy: classPolicy,
            AnglePeriodDeg: anglePeriodDeg,
            MaxAngleDeg: maxAngle,
            MaxSizeRatio: maxSizeRatio,
            Weights: weights,
            MissingCost: missingCost,
            ExtraCost: extraCost,
            AmbiguityMargin: ambiguityMargin,
            MaxObjects: maxObjects,
            TimeBudgetMs: timeBudgetMs);

        AssignmentSolveResult solved;
        try
        {
            solved = AssignmentSolver.Solve(
                parsedRef.Items,
                measuredItems,
                options,
                referenceFrame: parsedRef.Frame,
                referenceUnit: parsedRef.Unit,
                measuredFrame: parsedMeta.Frame ?? measuredFrame,
                measuredUnit: parsedMeta.Unit ?? measuredUnit,
                captureValid: captureValid,
                alignmentValid: alignmentValid,
                inputTruncated: inputTruncated);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"match.assignment validation failed: {ex.Message}", ex);
        }

        var pairsJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            frame = parsedRef.Frame,
            unit = parsedRef.Unit,
            product = parsedRef.Product,
            referenceVersion,
            transformId,
            anchorUsed,
            items = solved.Pairs.Select(p => new
            {
                id = p.ReferenceId,
                referenceIndex = p.ReferenceIndex,
                originalIndex = p.MeasuredOriginalIndex,
                measuredId = p.MeasuredId,
                referenceX = p.ReferenceX,
                referenceY = p.ReferenceY,
                measuredX = p.MeasuredX,
                measuredY = p.MeasuredY,
                dx = p.Dx,
                dy = p.Dy,
                distance = p.Distance,
                totalCost = p.TotalCost,
                distanceTerm = p.DistanceTerm,
                angleTerm = p.AngleTerm,
                sizeTerm = p.SizeTerm,
                classPenaltyTerm = p.ClassPenaltyTerm,
                ambiguous = p.Ambiguous
            })
        });

        var unmatchedRefJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            items = solved.UnmatchedReferences.Select(r => new
            {
                id = r.ReferenceId,
                referenceIndex = r.ReferenceIndex,
                x = r.X,
                y = r.Y
            })
        });

        var unmatchedDetJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            items = solved.UnmatchedDetected.Select(d => new
            {
                originalIndex = d.OriginalIndex,
                measuredId = d.MeasuredId,
                x = d.X,
                y = d.Y
            })
        });

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("inputSourceKind", inputSourceKind),
            ("anchorRequested", anchor),
            ("anchorUsed", anchorUsed),
            ("frame", parsedRef.Frame),
            ("unit", parsedRef.Unit),
            ("referenceCount", parsedRef.Items.Length),
            ("measuredCount", measuredItems.Count),
            ("matchedCount", solved.Pairs.Count),
            ("missingCount", solved.UnmatchedReferences.Count),
            ("extraCount", solved.UnmatchedDetected.Count),
            ("totalCost", solved.TotalCost),
            ("ambiguous", solved.Ambiguous),
            ("ambiguityUnknown", solved.AmbiguityUnknown),
            ("assignmentValid", solved.AssignmentValid),
            ("reason", solved.Reason),
            ("referenceVersion", referenceVersion),
            ("transformId", transformId),
            ("elapsedMs", solved.ElapsedMs));

        var overlays = BuildOverlays(solved);

        var outputs = new Dictionary<string, VisionValue>
        {
            ["pairsJson"] = VisionValue.String(pairsJson),
            ["matchedCount"] = VisionValue.Integer(solved.Pairs.Count),
            ["missingCount"] = VisionValue.Integer(solved.UnmatchedReferences.Count),
            ["extraCount"] = VisionValue.Integer(solved.UnmatchedDetected.Count),
            ["unmatchedReferenceJson"] = VisionValue.String(unmatchedRefJson),
            ["unmatchedDetectedJson"] = VisionValue.String(unmatchedDetJson),
            ["totalCost"] = VisionValue.Double(solved.TotalCost),
            ["ambiguous"] = VisionValue.Boolean(solved.Ambiguous),
            ["assignmentValid"] = VisionValue.Boolean(solved.AssignmentValid),
            ["reason"] = VisionValue.String(solved.Reason),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };

        var summary = new Dictionary<string, object?>
        {
            ["matchedCount"] = solved.Pairs.Count,
            ["missingCount"] = solved.UnmatchedReferences.Count,
            ["extraCount"] = solved.UnmatchedDetected.Count,
            ["totalCost"] = solved.TotalCost,
            ["ambiguous"] = solved.Ambiguous,
            ["assignmentValid"] = solved.AssignmentValid,
            ["reason"] = solved.Reason,
            ["anchorUsed"] = anchorUsed,
            ["inputSourceKind"] = inputSourceKind
        };

        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
    }

    private static IReadOnlyList<VisionOverlay> BuildOverlays(AssignmentSolveResult solved)
    {
        var overlays = new List<VisionOverlay>();
        foreach (var pair in solved.Pairs)
        {
            var isAmbiguous = pair.Ambiguous || solved.AmbiguityUnknown;
            overlays.Add(new VisionOverlay(
                Id: isAmbiguous ? $"assign-ambiguous-{pair.ReferenceId}" : $"assign-match-{pair.ReferenceId}",
                Type: VisionOverlayType.Line,
                Label: $"{pair.ReferenceId} (d={pair.Distance:F3}, c={pair.TotalCost:F3})",
                X: pair.ReferenceX,
                Y: pair.ReferenceY,
                X2: pair.MeasuredX,
                Y2: pair.MeasuredY,
                Stroke: isAmbiguous ? "#fadb14" : "#52c41a",
                StrokeWidth: 2));
        }

        foreach (var missing in solved.UnmatchedReferences)
        {
            overlays.Add(new VisionOverlay(
                Id: $"assign-missing-{missing.ReferenceId}",
                Type: VisionOverlayType.Circle,
                Label: $"MISSING {missing.ReferenceId}",
                X: missing.X,
                Y: missing.Y,
                Radius: 6,
                Stroke: "#ff4d4f",
                StrokeWidth: 2));
        }

        foreach (var extra in solved.UnmatchedDetected)
        {
            overlays.Add(new VisionOverlay(
                Id: $"assign-extra-{extra.OriginalIndex}",
                Type: VisionOverlayType.Rectangle,
                Label: $"EXTRA #{extra.OriginalIndex}",
                X: extra.X - 6,
                Y: extra.Y - 6,
                Width: 12,
                Height: 12,
                Stroke: "#fa8c16",
                StrokeWidth: 2));
        }

        return overlays;
    }

    private sealed record ParsedReference(
        string Frame,
        string Unit,
        string Product,
        string? Version,
        AssignmentReferenceItem[] Items);

    private static ParsedReference ParseReferenceJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("referenceJson must be a JSON object.");

        var frame = root.TryGetProperty("frame", out var fEl) && fEl.ValueKind == JsonValueKind.String
            ? fEl.GetString() ?? "Workpiece"
            : "Workpiece";
        var unit = root.TryGetProperty("unit", out var uEl) && uEl.ValueKind == JsonValueKind.String
            ? uEl.GetString() ?? "mm"
            : "mm";
        var product = root.TryGetProperty("product", out var pEl) && pEl.ValueKind == JsonValueKind.String
            ? pEl.GetString() ?? ""
            : "";
        var version = root.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.String
            ? vEl.GetString()
            : null;

        if (!root.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("referenceJson must contain an 'items' array.");

        var items = new List<AssignmentReferenceItem>();
        foreach (var el in itemsEl.EnumerateArray())
        {
            var id = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString() ?? ""
                : "";
            var x = el.TryGetProperty("x", out var xEl) && xEl.TryGetDouble(out var xv) ? xv : double.NaN;
            var y = el.TryGetProperty("y", out var yEl) && yEl.TryGetDouble(out var yv) ? yv : double.NaN;
            var cls = el.TryGetProperty("class", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
            double? angle = el.TryGetProperty("angleDeg", out var aEl) && aEl.TryGetDouble(out var av) ? av : null;
            double? size = el.TryGetProperty("size", out var sEl) && sEl.TryGetDouble(out var sv) ? sv : null;
            items.Add(new AssignmentReferenceItem(id, x, y, cls, angle, size));
        }

        return new ParsedReference(frame, unit, product, version, items.ToArray());
    }

    private sealed record MeasuredMetaEntry(int? OriginalIndex, string? Id, string? Class, double? AngleDeg, double? Size);

    private sealed record ParsedMeasuredMeta(
        string? Frame,
        string? Unit,
        bool HasProvenance,
        Dictionary<int, MeasuredMetaEntry> Items);

    private static ParsedMeasuredMeta ParseMeasuredMeta(string? json)
    {
        var map = new Dictionary<int, MeasuredMetaEntry>();
        if (string.IsNullOrWhiteSpace(json))
            return new ParsedMeasuredMeta(null, null, false, map);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? frame = null;
        string? unit = null;
        var hasProvenance = false;

        JsonElement itemsEl;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("frame", out var fEl) && fEl.ValueKind == JsonValueKind.String)
                frame = fEl.GetString();
            if (root.TryGetProperty("unit", out var uEl) && uEl.ValueKind == JsonValueKind.String)
                unit = uEl.GetString();
            hasProvenance = (root.TryGetProperty("provenance", out var provEl) && provEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(provEl.GetString()))
                || (root.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(srcEl.GetString()))
                || (!string.IsNullOrWhiteSpace(frame) && !string.IsNullOrWhiteSpace(unit));
            if (!root.TryGetProperty("items", out itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
                return new ParsedMeasuredMeta(frame, unit, hasProvenance, map);
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            itemsEl = root;
        }
        else
        {
            return new ParsedMeasuredMeta(null, null, false, map);
        }

        var idx = 0;
        foreach (var el in itemsEl.EnumerateArray())
        {
            var origIdx = el.TryGetProperty("originalIndex", out var oiEl) && oiEl.TryGetInt32(out var oiv) ? oiv : idx;
            var id = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            var cls = el.TryGetProperty("class", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
            double? angle = el.TryGetProperty("angleDeg", out var aEl) && aEl.TryGetDouble(out var av) ? av : null;
            double? size = el.TryGetProperty("size", out var sEl) && sEl.TryGetDouble(out var sv) ? sv : null;
            map[origIdx] = new MeasuredMetaEntry(origIdx, id, cls, angle, size);
            idx++;
        }

        return new ParsedMeasuredMeta(frame, unit, hasProvenance, map);
    }

    private static AssignmentWeights ParseWeights(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new AssignmentWeights();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return new AssignmentWeights();

        var dist = root.TryGetProperty("distance", out var dEl) && dEl.TryGetDouble(out var dv) ? dv : 1.0;
        var ang = root.TryGetProperty("angle", out var aEl) && aEl.TryGetDouble(out var av) ? av : 0.0;
        var size = root.TryGetProperty("size", out var sEl) && sEl.TryGetDouble(out var sv) ? sv : 0.0;
        var cls = root.TryGetProperty("classMismatchPenalty", out var cEl) && cEl.TryGetDouble(out var cv) ? cv : 0.25;
        return new AssignmentWeights(dist, ang, size, cls);
    }
}
