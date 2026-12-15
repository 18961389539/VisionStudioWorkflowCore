using VisionStudio.Algorithms;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class CaliperNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.caliper";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => MeasurementDefinitionValidation.SearchLine(node, catalog, connectedInputs);


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => ExecuteShared(context, node, cancellationToken, "edgeThreshold", 12, "none");

    internal static ValueTask<NodeExecutorResult> ExecuteShared(NodeExecutionContext context, NodeDefinition node,
        CancellationToken cancellationToken, string contrastParameter, double defaultContrast, string defaultRefine)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var nodeType = node.Type;
        var sourceImage = context.RequireImage("image");
        if (sourceImage.Mat.Empty())
            throw new InvalidOperationException("Caliper measurement requires a non-empty image.");

        var search = SubpixelEdgeCore.ResolveSearchLine(context, node);
        var sampleWidth = SubpixelEdgeCore.NormalizeSampleWidth(SubpixelEdgeCore.ClampedIntParameter(node, "sampleWidth", 5, 1, 99));
        var minContrast = Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, contrastParameter, defaultContrast));
        if (minContrast > 255)
            throw new InvalidOperationException($"{nodeType} {contrastParameter} must be within 0..255 in normalized 8-bit gray levels.");
        var inputBitDepth = node.GetInt("inputBitDepth", 0);
        if (inputBitDepth != 0 && inputBitDepth is < 8 or > 16)
            throw new InvalidOperationException($"{nodeType} inputBitDepth must be 0 (auto) or within 8..16.");
        var sourceDepth = sourceImage.Mat.Depth();
        var sourceBitDepth = inputBitDepth > 0 ? inputBitDepth : sourceDepth == MatType.CV_16U ? 16 : 8;
        var normalizationMode = sourceDepth == MatType.CV_8U ? "identity-8bit"
            : sourceDepth == MatType.CV_16U
                ? inputBitDepth > 0 ? $"uint16-{inputBitDepth}bit-to-float32" : "uint16-full-range-to-float32"
                : "numeric-to-float32";
        var polarity = SubpixelEdgeCore.ChoiceParameter(node, "polarity", "any", "any", "rising", "falling");
        var direction = SubpixelEdgeCore.ChoiceParameter(node, "direction", "strongest", "strongest", "firstfromstart", "firstfromend");
        var refine = SubpixelEdgeCore.ChoiceParameter(node, "refine", defaultRefine, "none", "parabolic", "esf");
        var sigma = SubpixelEdgeCore.SigmaParameter(node);
        var roi = ContourNodesHelper.ResolveRoi(context, node);

        Mat? mask = null;
        try
        {
            if (roi is not null)
                mask = roi.BuildMaskForMeasurement(sourceImage.Mat.Size(), cancellationToken);
            var gray = PreprocessImageHelpers.ToGrayFloat32(sourceImage.Mat, out var autoGray, out var owned, inputBitDepth > 0 ? inputBitDepth : null);
            try
            {
                if (MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y) < 2)
                    throw new InvalidOperationException("The search line is too short (minimum 2 px).");
                var (start, end, clamped, intersects) = SubpixelEdgeCore.ClampLine(search.Start, search.End, gray.Cols, gray.Rows);
                var clippedLine = new VisionLine2D(start, end);
                var searchLine = intersects ? clippedLine : search;
                var clippedLength = MeasurementMath.Hypot(end.X - start.X, end.Y - start.Y);
                // measure.caliper 需要候选集来判定歧义，不能只在诊断捕获开启时才收集。
                var candidates = CaliperEdgeDiagnosticCapture.Enabled || nodeType == "measure.caliper" ? new List<CaliperEdgeCandidate>() : null;
                double[] profile = [];
                var spacing = 0d;
                var edge = !intersects
                    ? SubpixelEdgeCore.EdgeResult.NotFound("search-line-outside-image")
                    : clippedLength < 2
                        ? SubpixelEdgeCore.EdgeResult.NotFound("search-line-clipped-too-short")
                        : SampleAndFind();
                var filter = ProfileFilter(profile, sigma);
                SubpixelEdgeCore.EdgeResult SampleAndFind()
                {
                    profile = SubpixelEdgeCore.SampleProfile(gray, mask, start, end, sampleWidth, out _, out spacing, cancellationToken);
                    return SubpixelEdgeCore.FindEdge(profile, spacing, polarity, minContrast, direction, refine, sigma, cancellationToken, candidates);
                }
                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(sourceImage.CloneOwned()),
                    ["found"] = VisionValue.Boolean(edge.Found),
                    ["searchLine"] = VisionValue.Line(searchLine),
                    ["sampleCount"] = VisionValue.Integer(edge.SampleCount),
                    ["sourceBitDepth"] = VisionValue.Integer(sourceBitDepth),
                    ["normalizationMode"] = VisionValue.String(normalizationMode),
                    ["contrastUnit"] = VisionValue.String("normalized-8bit-gray-levels")
                };
                if (nodeType == "feature.edgeSubpixel")
                {
                    var fallbackUsed = profile.Length > 0 && profile.Length < 8;
                    outputs["searchLineSource"] = VisionValue.String(context.TryGetValue("searchLine", out _) ? "port" : "parameters");
                    outputs["effectiveSampleWidth"] = VisionValue.Integer(sampleWidth);
                    outputs["filterBackend"] = VisionValue.String(filter.Backend);
                    outputs["effectiveSigma"] = VisionValue.Double(filter.EffectiveSigma);
                    outputs["fallbackUsed"] = VisionValue.Boolean(fallbackUsed);
                    outputs["fallbackReason"] = VisionValue.String(fallbackUsed ? "short-profile-gradient" : filter.FallbackReason);
                }
                var overlays = new List<VisionOverlay>();
                if (intersects) overlays.Add(VisionGeometryHelpers.OverlayLine((nodeType == "feature.edgeSubpixel" ? "edge-search" : "caliper-search"), searchLine, "#597ef7", 1.5));
                VisionPoint2D? edgePoint = null;
                if (edge.Found)
                {
                    edgePoint = SubpixelEdgeCore.Locate(start, end, edge.Position);
                    outputs["point"] = VisionValue.Point(edgePoint.Value);
                    outputs["strength"] = VisionValue.Double(edge.Strength);
                    var edgeQuality = CaliperAdvancedMath.EvaluateEdgeQuality(profile, edge.Position / spacing, edge.Strength, spacing);
                    outputs["edgeQuality"] = VisionValue.Double(edgeQuality.Score);
                    outputs["edgeSignalToNoise"] = VisionValue.Double(edgeQuality.SignalToNoise);
                    outputs["positionUncertainty"] = VisionValue.Double(edgeQuality.PositionUncertaintyPx);

                    var edgeQuality = CaliperAdvancedMath.EvaluateEdgeQuality(profile, edge.Position / spacing, edge.Strength, spacing);
                    outputs["edgeQuality"] = VisionValue.Double(edgeQuality.Score);
                    outputs["edgeSignalToNoise"] = VisionValue.Double(edgeQuality.SignalToNoise);
                    outputs["positionUncertainty"] = VisionValue.Double(edgeQuality.PositionUncertaintyPx);

                    if (double.IsFinite(edge.FitError) && edge.FitError >= 0)
                        outputs["fitError"] = VisionValue.Double(edge.FitError);
                    overlays.Add(new VisionOverlay(nodeType == "feature.edgeSubpixel" ? "edge-subpixel" : "caliper-edge", VisionOverlayType.Point,
                        X: edgePoint.Value.X, Y: edgePoint.Value.Y, Stroke: "#f5222d", StrokeWidth: 3));
                    overlays.Add(new VisionOverlay("caliper-label", VisionOverlayType.Text,
                        Label: $"G={edge.Strength:0.0}", X: edgePoint.Value.X + 7, Y: edgePoint.Value.Y - 7,
                        Stroke: "#ff7875", StrokeWidth: 1));
                }

                var found = edge.Found;
                var reason = edge.Reason;
                if (nodeType == "measure.caliper")
                {
                    var requestedLength = MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y);
                    outputs["requestedSearchLine"] = VisionValue.Line(search);
                    outputs["effectiveSearchLine"] = VisionValue.Line(searchLine);
                    outputs["clippedLengthRatio"] = VisionValue.Double(requestedLength > 0 ? clippedLength / requestedLength : 0);
                    // 短剖面会退到忽略 sigma 的托管梯度：把实际滤波器/有效 sigma 显式化，
                    // 避免同一参数在不同图像尺寸下产生无法解释的定位差异。
                    outputs["filterBackend"] = VisionValue.String(filter.Backend);
                    outputs["effectiveSigma"] = VisionValue.Double(filter.EffectiveSigma);
                    outputs["fallbackReason"] = VisionValue.String(filter.FallbackReason);
                    outputs["reason"] = VisionValue.String(reason);
                    var ambiguityMargin = Math.Max(0, SubpixelEdgeCore.RequireFiniteParameter(node, "ambiguityMargin", 0));
                    var rivals = candidates is null || !edge.Found
                        ? []
                        : candidates.Where(candidate => Math.Sign(candidate.Amplitude) == Math.Sign(edge.Strength)
                                && Math.Abs(candidate.Position - edge.Position) > 1e-9)
                            .OrderByDescending(candidate => Math.Abs(candidate.Amplitude)).ToArray();
                    outputs["candidateCount"] = VisionValue.Integer(candidates?.Count ?? 0);
                    if (candidates is null || candidates.Count == 0)
                    {
                        outputs["ambiguous"] = VisionValue.Boolean(false);
                    }
                    else
                    {
                        var runnerUp = rivals.Length == 0 ? (CaliperEdgeCandidate?)null : rivals[0];
                        var margin = runnerUp is null ? double.PositiveInfinity : Math.Abs(edge.Strength) - Math.Abs(runnerUp.Amplitude);
                        var ambiguous = ambiguityMargin > 0 && runnerUp is not null && margin < ambiguityMargin;
                        outputs["ambiguous"] = VisionValue.Boolean(ambiguous);
                        if (double.IsFinite(margin)) outputs["strengthMargin"] = VisionValue.Double(margin);
                        if (runnerUp is not null) outputs["runnerUpPoint"] = VisionValue.Point(SubpixelEdgeCore.Locate(start, end, runnerUp.Position));
                        if (ambiguous)
                        {
                            // 强度余量低于门限时两个候选都可能才是真边缘：不给出唯一测量点，让下游显式处理。
                            found = false;
                            reason = "ambiguous-edge";
                            outputs["found"] = VisionValue.Boolean(false);
                            outputs["reason"] = VisionValue.String(reason);
                            outputs.Remove("point");
                            outputs.Remove("strength");
                            outputs.Remove("fitError");
                            overlays.RemoveAll(overlay => overlay.Id is "caliper-edge" or "caliper-label");
                        }
                    }
                }

                if (candidates is not null)
                {
                    int? selectedIndex = candidates.Count == 0 ? null : direction switch
                    {
                        "firstfromstart" => Enumerable.Range(0, candidates.Count).MinBy(i => candidates[i].Position),
                        "firstfromend" => Enumerable.Range(0, candidates.Count).MaxBy(i => candidates[i].Position),
                        _ => Enumerable.Range(0, candidates.Count).MaxBy(i => Math.Abs(candidates[i].Amplitude))
                    };
                    CaliperEdgeDiagnosticCapture.Publish(new(gray.Cols, gray.Rows, sourceImage.CoordinateFrame,
                        search.Start, search.End, intersects ? start : null, intersects ? end : null, clamped,
                        intersects ? MeasurementMath.Hypot(start.X - search.Start.X, start.Y - search.Start.Y) : 0,
                        spacing, minContrast, sampleWidth, polarity, direction, refine, edge.Found, edge.Reason,
                        profile, candidates, selectedIndex, edge.Found ? edge.Position : null, edgePoint,
                        edge.Found ? edge.Strength : null,
                        edge.Found && double.IsFinite(edge.FitError) && edge.FitError >= 0 ? edge.FitError : null));
                }

                var baseDiagnosticFields = new List<(string Key, object? Value)>
                {
                    ("found", found), ("reason", reason), ("sampleCount", edge.SampleCount),
                    ("polarity", polarity), ("direction", direction), ("refine", refine), ("sigma", sigma),
                    (contrastParameter, minContrast), ("sampleWidth", sampleWidth),
                    ("sourceBitDepth", sourceBitDepth), ("normalizationMode", normalizationMode),
                    ("contrastUnit", "normalized-8bit-gray-levels"),
                    ("lineClampedToImage", clamped), ("roi", roi?.Type.ToString() ?? "FullImage")
                };
                if (nodeType == "feature.edgeSubpixel")
                {
                    baseDiagnosticFields.Add(("searchLineSource", context.TryGetValue("searchLine", out _) ? "port" : "parameters"));
                    baseDiagnosticFields.Add(("effectiveSampleWidth", sampleWidth));
                    baseDiagnosticFields.Add(("fallbackUsed", profile.Length > 0 && profile.Length < 8));
                    baseDiagnosticFields.Add(("fallbackReason", profile.Length > 0 && profile.Length < 8 ? "short-profile-gradient" : filter.FallbackReason));
                    baseDiagnosticFields.Add(("filterBackend", filter.Backend));
                    baseDiagnosticFields.Add(("effectiveSigma", filter.EffectiveSigma));
                    baseDiagnosticFields.Add(("shortProfileSegments", filter.ShortSegments));
                    baseDiagnosticFields.Add(("longProfileSegments", filter.LongSegments));
                }
                else if (nodeType == "measure.caliper")
                {
                    baseDiagnosticFields.Add(("filterBackend", filter.Backend));
                    baseDiagnosticFields.Add(("effectiveSigma", filter.EffectiveSigma));
                    baseDiagnosticFields.Add(("fallbackReason", filter.FallbackReason));
                    baseDiagnosticFields.Add(("shortProfileSegments", filter.ShortSegments));
                    baseDiagnosticFields.Add(("longProfileSegments", filter.LongSegments));
                }
                // 单个可反序列化 JSON：此前 edgeSubpixel 把两段 JSON 用空格拼接，调用方无法一次解析。
                var diag = CoordinateValidation.Diagnostics(nodeType, [.. baseDiagnosticFields]);
                outputs["diagnostics"] = VisionValue.String(diag);
                return ValueTask.FromResult(new NodeExecutorResult(outputs,
                    new Dictionary<string, object?>
                    {
                        ["found"] = found,
                        ["reason"] = reason,
                        ["position"] = found ? Math.Round(edge.Position, 4) : null,
                        ["x"] = found ? Math.Round(edgePoint!.Value.X, 4) : null,
                        ["y"] = found ? Math.Round(edgePoint!.Value.Y, 4) : null,
                        ["strength"] = found ? Math.Round(edge.Strength, 3) : null,
                        ["fitError"] = found && double.IsFinite(edge.FitError) && edge.FitError >= 0 ? Math.Round(edge.FitError, 4) : null,
                        ["sampleCount"] = edge.SampleCount,
                        ["polarity"] = polarity,
                        ["direction"] = direction,
                        ["refine"] = refine,
                        ["sigma"] = sigma,
                        ["filterBackend"] = filter.Backend,
                        ["effectiveSigma"] = filter.EffectiveSigma,
                        ["fallbackReason"] = filter.FallbackReason,
                        [contrastParameter] = minContrast,
                        ["sampleWidth"] = sampleWidth,
                        ["sourceBitDepth"] = sourceBitDepth, ["normalizationMode"] = normalizationMode,
                        ["contrastUnit"] = "normalized-8bit-gray-levels",
                        ["lineClampedToImage"] = clamped,
                        ["autoGray"] = autoGray,
                        ["roi"] = roi?.Type.ToString() ?? "FullImage",
                        ["diagnostics"] = diag
                    }, overlays));
            }
            finally { owned?.Dispose(); }
        }
        finally { mask?.Dispose(); }
    }

    /// <summary>
    /// 与 JLVisionEdgeMeasurement 的 8 样本闸门保持一致：短剖面走 local-gradient（忽略 sigma），
    /// 长剖面走高斯；混合剖面两者都有。输出证据而不是让参数“看似生效”。
    /// </summary>
    private static (string Backend, double EffectiveSigma, string FallbackReason, int ShortSegments, int LongSegments) ProfileFilter(
        double[] profile, double sigma)
    {
        var shortSegments = 0;
        var longSegments = 0;
        for (var index = 0; index < profile.Length;)
        {
            while (index < profile.Length && !double.IsFinite(profile[index])) index++;
            var start = index;
            while (index < profile.Length && double.IsFinite(profile[index])) index++;
            var length = index - start;
            if (length >= 8) longSegments++;
            else if (length >= 3) shortSegments++;
        }
        var backend = longSegments > 0 && shortSegments > 0 ? "mixed"
            : longSegments > 0 ? "gaussian"
            : shortSegments > 0 ? "local-gradient"
            : "none";
        var fallbackReason = shortSegments > 0
            ? longSegments > 0 ? "mixed-short-profile" : "short-profile-gradient"
            : "none";
        return (backend, longSegments > 0 ? sigma : 0, fallbackReason, shortSegments, longSegments);
    }
}

public sealed class RotatedRectangleNode : IVisionNodeExecutor
{
    public string Type => "measure.rotatedRect";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var sourceImage = context.RequireImage("image");
        var minArea = node.GetDouble("minArea", 500);
        if (!double.IsFinite(minArea) || minArea <= 0) throw new InvalidOperationException("measure.rotatedRect minArea must be finite and > 0.");
        var unit = (node.GetString("unit", "px") ?? "px").Trim();
        if (unit.Length is < 1 or > 16) throw new InvalidOperationException("measure.rotatedRect unit must be 1..16 characters.");
        // 像素量不能直接当物理尺寸放行；本节点没有标定来源，手填物理单位也不能证明尺度。
        var dimensionalUseAllowed = false;
        var dimensionalUseBlockedReason = string.Equals(unit, "px", StringComparison.OrdinalIgnoreCase)
            ? "pixel-unit"
            : "no-calibration-evidence";
        var roi = node.GetRoi();

        using var gray = VisionGeometryHelpers.ToGray(sourceImage.Mat);
        using var analysis = VisionGeometryHelpers.ApplyRoi(gray, roi);
        JLVisionOperators.FindContours(analysis, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var areas = contours.Select(contour => JLVisionOperators.ContourArea(contour)).ToArray();
        var candidates = contours.Select((contour, index) => (Contour: contour, Area: areas[index], Index: index))
            .Where(x => x.Area >= minArea)
            .OrderByDescending(x => x.Area)
            .ToArray();
        var selectedIndex = candidates.Length > 0 ? candidates[0].Index : -1;
        var filteredCount = contours.Length - candidates.Length;

        if (candidates.Length == 0)
        {
            if (contours.Length == 0)
                throw new InvalidOperationException("measure.rotatedRect.noContours: no external contour was found in the analysis region.");
            var largest = areas.Length > 0 ? areas.Max() : 0;
            throw new InvalidOperationException(
                $"measure.rotatedRect.allContoursBelowMinArea: {contours.Length} contour(s) found, all below minArea={minArea:0.##} (largest={largest:0.##}, filtered={filteredCount}). Lower minArea or check the threshold.");
        }

        var best = candidates[0];

        // ROI 触边检测：轮廓贴到 ROI 边界时，最小矩形仍可能“正常返回”，但工件已被裁掉一部分。
        var roiBounds = RoiAxisAlignedBounds(roi);
        var touchesRoiBoundary = false;
        var roiBoundaryDistance = double.PositiveInfinity;
        foreach (var point in best.Contour)
        {
            var distance = RoiBoundaryDistance(roi, new VisionPoint2D(point.X, point.Y), roiBounds);
            if (distance is not { } value) continue;
            roiBoundaryDistance = Math.Min(roiBoundaryDistance, value);
            if (value <= 1.0) touchesRoiBoundary = true;
        }
        var roiBoundaryBasis = roi?.Type switch
        {
            null => "none",
            VisionRoiType.Rectangle => "axis-aligned-roi-bounds",
            VisionRoiType.Circle => "true-circle-boundary",
            VisionRoiType.Polygon => "true-polygon-boundary",
            VisionRoiType.Brush => "true-brush-stroke-boundary",
            _ => "axis-aligned-roi-bounds"
        };

        var rr = JLVisionOperators.MinAreaRect(best.Contour);
        var rectangle = new VisionRectangle2D(rr.Center.X, rr.Center.Y, rr.Size.Width, rr.Size.Height, rr.Angle);
        var points = rr.Points().Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray();
        var overlays = new[]
        {
            new VisionOverlay("rotated-rect", VisionOverlayType.Polygon, Points: points, Stroke: "#fa8c16", StrokeWidth: 2.5),
            new VisionOverlay("rotated-rect-center", VisionOverlayType.Point, X: rectangle.X, Y: rectangle.Y, Stroke: "#ff4d4f", StrokeWidth: 2),
            new VisionOverlay("rotated-rect-label", VisionOverlayType.Text, Label: $"{rectangle.Width:0.0}×{rectangle.Height:0.0} @{rectangle.AngleDeg:0.0}°", X: rectangle.X + 8, Y: rectangle.Y - 8, Stroke: "#ffc069", StrokeWidth: 1)
        };

        var rotatedRectOutputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(sourceImage),
                ["rectangle"] = VisionValue.Rectangle(rectangle),
                ["center"] = VisionValue.Point(new VisionPoint2D(rectangle.X, rectangle.Y)),
                ["pose"] = VisionValue.Pose(new VisionPose2D(rectangle.X, rectangle.Y, rectangle.AngleDeg)),
                ["angle"] = VisionValue.Double(rectangle.AngleDeg),
                ["width"] = VisionValue.Double(rectangle.Width),
                ["height"] = VisionValue.Double(rectangle.Height),
                ["area"] = VisionValue.Double(best.Area),
                ["aspectRatio"] = VisionValue.Double(Math.Max(rectangle.Width, rectangle.Height) / Math.Max(1e-9, Math.Min(rectangle.Width, rectangle.Height))),
                ["candidateCount"] = VisionValue.Integer(contours.Length),
                ["filteredCount"] = VisionValue.Integer(filteredCount),
                ["selectedIndex"] = VisionValue.Integer(selectedIndex),
                ["selectionRule"] = VisionValue.String("largestArea"),
                ["unit"] = VisionValue.String(unit),
                ["dimensionalUseAllowed"] = VisionValue.Boolean(dimensionalUseAllowed),
                ["dimensionalUseBlockedReason"] = VisionValue.String(dimensionalUseBlockedReason),
                ["roiApplied"] = VisionValue.Boolean(roiBounds is not null),
                ["touchesRoiBoundary"] = VisionValue.Boolean(touchesRoiBoundary),
                ["roiBoundaryBasis"] = VisionValue.String(roiBoundaryBasis),
                ["roiTouchReason"] = VisionValue.String(!touchesRoiBoundary ? "none" : "contour-touches-roi-boundary"),
                ["diagnostics"] = VisionValue.String(CoordinateValidation.Diagnostics(Type, ("width", rectangle.Width), ("height", rectangle.Height), ("angleDeg", rectangle.AngleDeg), ("contourArea", best.Area), ("minArea", minArea), ("candidateContours", contours.Length), ("filteredContours", filteredCount), ("selectedIndex", selectedIndex), ("unit", unit), ("dimensionalUseAllowed", dimensionalUseAllowed), ("dimensionalUseBlockedReason", dimensionalUseBlockedReason), ("roiApplied", roiBounds is not null), ("touchesRoiBoundary", touchesRoiBoundary), ("roiBoundaryDistancePx", double.IsFinite(roiBoundaryDistance) ? roiBoundaryDistance : null)))
            };
        if (double.IsFinite(roiBoundaryDistance))
            rotatedRectOutputs["roiBoundaryDistancePx"] = VisionValue.Double(roiBoundaryDistance);
        return ValueTask.FromResult(new NodeExecutorResult(
            rotatedRectOutputs,
            new Dictionary<string, object?>
            {
                ["center"] = $"({rectangle.X:0.0},{rectangle.Y:0.0})",
                ["width"] = Math.Round(rectangle.Width, 2),
                ["height"] = Math.Round(rectangle.Height, 2),
                ["angleDeg"] = Math.Round(rectangle.AngleDeg, 2),
                ["contourArea"] = Math.Round(best.Area, 2),
                ["candidateCount"] = contours.Length, ["filteredCount"] = filteredCount,
                ["selectedIndex"] = selectedIndex, ["selectionRule"] = "largestArea",
                ["unit"] = unit, ["dimensionalUseAllowed"] = dimensionalUseAllowed,
                ["dimensionalUseBlockedReason"] = dimensionalUseBlockedReason,
                ["roiApplied"] = roiBounds is not null, ["touchesRoiBoundary"] = touchesRoiBoundary,
                ["roiBoundaryDistancePx"] = double.IsFinite(roiBoundaryDistance) ? roiBoundaryDistance : null
            },
            overlays));
    }

    /// <summary>轮廓点到 ROI 真实边界的距离；圆形/多边形/笔刷不再用轴对齐包络误判触边。</summary>
    private static double? RoiBoundaryDistance(VisionRoi? roi, VisionPoint2D point,
        (double Left, double Top, double Right, double Bottom)? bounds)
    {
        if (roi is null) return null;
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle when bounds is { } rectangle:
                return Math.Min(Math.Min(point.X - rectangle.Left, rectangle.Right - point.X),
                    Math.Min(point.Y - rectangle.Top, rectangle.Bottom - point.Y));
            case VisionRoiType.Circle:
            {
                var centerX = roi.X ?? 0; var centerY = roi.Y ?? 0; var radius = roi.Radius ?? 0;
                return Math.Abs(MeasurementMath.Hypot(point.X - centerX, point.Y - centerY) - radius);
            }
            case VisionRoiType.Polygon when roi.Points is { Count: > 0 } points:
                return DistanceToPolyline(point, points.Select(p => new VisionPoint2D(p.X, p.Y)).ToArray(), closed: true);
            case VisionRoiType.Brush when roi.Strokes is { Count: > 0 } strokes:
            {
                var best = double.PositiveInfinity;
                foreach (var stroke in strokes)
                {
                    if (stroke.Points.Count == 0) continue;
                    var half = Math.Max(0, stroke.Width) / 2;
                    best = Math.Min(best, Math.Max(0,
                        DistanceToPolyline(point, stroke.Points.Select(p => new VisionPoint2D(p.X, p.Y)).ToArray(), closed: false) - half));
                }
                return double.IsFinite(best) ? best : null;
            }
            default:
                return bounds is { } fallback
                    ? Math.Min(Math.Min(point.X - fallback.Left, fallback.Right - point.X),
                        Math.Min(point.Y - fallback.Top, fallback.Bottom - point.Y))
                    : null;
        }
    }

    private static double DistanceToPolyline(VisionPoint2D point, IReadOnlyList<VisionPoint2D> points, bool closed)
    {
        var best = double.PositiveInfinity;
        var segments = closed ? points.Count : points.Count - 1;
        for (var index = 0; index < segments; index++)
        {
            var a = points[index]; var b = points[(index + 1) % points.Count];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var lengthSquared = dx * dx + dy * dy;
            var t = lengthSquared > 1e-18
                ? Math.Clamp(((point.X - a.X) * dx + (point.Y - a.Y) * dy) / lengthSquared, 0, 1)
                : 0;
            best = Math.Min(best, MeasurementMath.Hypot(point.X - (a.X + t * dx), point.Y - (a.Y + t * dy)));
        }
        return best;
    }

    /// <summary>ROI 的轴对齐包络：矩形/圆/多边形/笔刷都用同一包络判断“轮廓是否贴边”。</summary>
    private static (double Left, double Top, double Right, double Bottom)? RoiAxisAlignedBounds(VisionRoi? roi)
    {
        if (roi is null) return null;
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
            {
                var left = roi.X ?? 0;
                var top = roi.Y ?? 0;
                return (left, top, left + (roi.Width ?? 0), top + (roi.Height ?? 0));
            }
            case VisionRoiType.Circle:
            {
                var centerX = roi.X ?? 0;
                var centerY = roi.Y ?? 0;
                var radius = roi.Radius ?? 0;
                return (centerX - radius, centerY - radius, centerX + radius, centerY + radius);
            }
            case VisionRoiType.Polygon when roi.Points is { Count: > 0 } points:
                return (points.Min(point => point.X), points.Min(point => point.Y),
                    points.Max(point => point.X), points.Max(point => point.Y));
            case VisionRoiType.Brush when roi.Strokes is { Count: > 0 } strokes:
            {
                var half = strokes.Max(stroke => Math.Max(0, stroke.Width) / 2);
                var all = strokes.SelectMany(stroke => stroke.Points).ToArray();
                if (all.Length == 0) return null;
                return (all.Min(point => point.X) - half, all.Min(point => point.Y) - half,
                    all.Max(point => point.X) + half, all.Max(point => point.Y) + half);
            }
            default:
                return null;
        }
    }
}
