using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// coordinate.point（2026-12-18 扩展）：显式 coordinateSpace（pixel/physical）、valid/confidence/label 输入、
/// 坐标范围限制、批量点列表转换，以及从检测结果/轮廓/区域中心直接生成坐标点。
/// 原点 (0,0) 不会自动视为有效点：必须由 valid 字段（输入端口或参数）明确确认。
/// </summary>
public sealed class CoordinatePointNode : IVisionNodeExecutor
{
    private sealed record ResolvedPoint(
        double X, double Y, string Frame, string Unit, bool Valid, double? Confidence,
        string Label, string CoordinateSpace, string SourceMode, bool OriginAutoInvalid = false);

    public string Type => "coordinate.point";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 所有参数经统一解析器读取：显式值优先，缺省值只来自目录 schema（不再在节点执行器里写字面量 fallback）。
        var parameters = NodeParameterResolver.For(Type, node);
        var sourceMode = parameters.String("sourceMode").Trim().ToLowerInvariant() switch
        {
            "manual" => "manual",
            "detection" => "detection",
            "contour" => "contour",
            "region" => "region",
            "points" => "points",
            _ => throw new InvalidOperationException("coordinate.point sourceMode must be manual, detection, contour, region or points.")
        };
        var spaceParam = parameters.String("coordinateSpace").Trim().ToLowerInvariant();
        if (spaceParam is not ("auto" or "pixel" or "physical"))
            throw new InvalidOperationException("coordinate.point coordinateSpace must be auto, pixel or physical.");
        var explicitValid = ReadExplicitValid(context, parameters);
        var explicitConfidence = ReadConfidence(context, parameters);
        var explicitLabel = context.TryGetValue("label", out var labelValue)
            ? labelValue.Require<string>("label").Trim()
            : parameters.String("label").Trim();
        var minX = CoordinateValidation.RequireFinite(parameters.Double("minX"), "minX");
        var maxX = CoordinateValidation.RequireFinite(parameters.Double("maxX"), "maxX");
        var minY = CoordinateValidation.RequireFinite(parameters.Double("minY"), "minY");
        var maxY = CoordinateValidation.RequireFinite(parameters.Double("maxY"), "maxY");
        if (minX > maxX || minY > maxY)
            throw new InvalidOperationException("coordinate.point minX/minY must be <= maxX/maxY (range must be ordered).");

        if (sourceMode == "points")
            return ValueTask.FromResult(ExecuteBatchPoints(context, node, parameters, spaceParam, explicitValid, explicitConfidence, explicitLabel, minX, maxX, minY, maxY, cancellationToken));

        ResolvedPoint resolved;
        if (sourceMode == "manual")
        {
            RejectExtraInputs(context, "manual", "points", "detections", "contour", "region", "labels");
            var literal = CoordinateLiteral.Point(context, node, allowPixel: true);
            var space = ResolveManualSpace(spaceParam, literal.Unit);
            resolved = new ResolvedPoint(literal.X, literal.Y, literal.Frame, literal.Unit, explicitValid ?? true, explicitConfidence,
                explicitLabel, space, "manual");
        }
        else if (sourceMode == "detection")
        {
            RejectExtraInputs(context, "detection", "x", "y", "points", "contour", "region", "labels");
            resolved = ResolveDetection(context, parameters, spaceParam, explicitValid, explicitConfidence, explicitLabel);
        }
        else if (sourceMode == "contour")
        {
            RejectExtraInputs(context, "contour", "x", "y", "points", "detections", "region", "labels");
            resolved = ResolveContour(context, parameters, spaceParam, explicitValid, explicitConfidence, explicitLabel);
        }
        else
        {
            RejectExtraInputs(context, "region", "x", "y", "points", "detections", "contour", "labels");
            resolved = ResolveRegion(context, parameters, spaceParam, explicitValid, explicitConfidence, explicitLabel);
        }

        CheckRange(resolved.X, resolved.Y, sourceMode, minX, maxX, minY, maxY);
        EnsureOriginConfirmed(resolved.X, resolved.Y, sourceMode, explicitValid is not null);
        var frameValidation = CoordinateLiteral.FrameValidationState(context, resolved.Frame);
        if (frameValidation == "unverified" && parameters.Bool("requireVerifiedFrame"))
            throw new InvalidOperationException(
                $"coordinate.point frame '{resolved.Frame}' is unverified because no frame tree is connected; connect a tree or disable requireVerifiedFrame.");
        var metadata = CoordinateLiteral.ReadMetadata(node, resolved.Frame, resolved.Unit, Type, resolved.Valid, resolved.Confidence);
        var point = new VisionCoordinatePoint2D(resolved.X, resolved.Y, resolved.Frame, resolved.Unit, 0, metadata.Timestamp, metadata.Valid, metadata.Uncertainty);
        CoordinateValidation.RequireFinitePoint(point, "point");

        var coordinateJson = point.ToUnified().ToJson();
        var frameContractJson = metadata.FrameContract?.ToJson() ?? "";
        var diag = CoordinateValidation.Diagnostics(Type,
            ("x", point.X), ("y", point.Y), ("frame", point.Frame), ("unit", point.Unit),
            ("magnitude", double.Hypot(point.X, point.Y)), ("frameValidation", frameValidation),
            ("frameSpace", VisionCoordinateConventions.ResolveFrameSpace(point.Frame, metadata.FrameContract).ToString()),
            ("timestamp", point.Timestamp?.ToString("o") ?? ""), ("valid", point.Valid),
            ("validExplicit", explicitValid is not null),
            ("confidence", resolved.Confidence ?? -1), ("confidenceKnown", resolved.Confidence is not null),
            ("label", resolved.Label), ("sourceMode", resolved.SourceMode), ("coordinateSpace", resolved.CoordinateSpace),
            ("coordinateSpaceContract", "pixel = image pixel coordinates (unit px); physical = mechanical engineering coordinates; auto in manual mode resolves from unit"),
            ("originPolicy", "coordinate (0,0) is never auto-valid; an explicit valid input/parameter (or source validity) is required"),
            ("range", new { minX, maxX, minY, maxY }),
            ("sigmaX", point.Uncertainty?.SigmaX ?? 0), ("sigmaY", point.Uncertainty?.SigmaY ?? 0), ("sigmaZ", point.Uncertainty?.SigmaZ ?? 0),
            ("frameContractDefined", metadata.FrameContract is not null),
            ("unverifiedPolicy", "publish with frameValidation=unverified unless requireVerifiedFrame=true"),
            ("sources", CoordinateLiteral.Sources(context, "x", "y", "valid", "confidence", "label", "points", "detections", "contour", "region")));
        var envelope = new CoordinateEnvelope
        {
            Valid = point.Valid, SourceFrame = point.Frame, TargetFrame = point.Frame, Unit = point.Unit, TransformPath = point.Frame,
            Warnings = CoordinateWarnings.Collect((frameValidation == "unverified", CoordinateWarnings.UnverifiedFrame),
                (!point.Valid, CoordinateWarnings.InvalidCoordinate))
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["point"] = VisionValue.CoordinatePoint(point), ["x"] = VisionValue.Double(point.X), ["y"] = VisionValue.Double(point.Y),
            ["frame"] = VisionValue.String(point.Frame), ["unit"] = VisionValue.String(point.Unit), ["frameValidation"] = VisionValue.String(frameValidation),
            ["coordinateJson"] = VisionValue.String(coordinateJson), ["frameContractJson"] = VisionValue.String(frameContractJson),
            ["label"] = VisionValue.String(resolved.Label), ["confidence"] = VisionValue.Double(resolved.Confidence ?? -1),
            ["confidenceKnown"] = VisionValue.Boolean(resolved.Confidence is not null),
            ["coordinateSpace"] = VisionValue.String(resolved.CoordinateSpace), ["sourceMode"] = VisionValue.String(resolved.SourceMode),
            ["pointCount"] = VisionValue.Integer(1), ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>
        {
            ["point"] = $"({point.X:0.###},{point.Y:0.###}) {point.Unit}", ["frame"] = point.Frame, ["unit"] = point.Unit,
            ["frameValidation"] = frameValidation, ["coordinateJson"] = coordinateJson, ["frameContractJson"] = frameContractJson,
            ["label"] = resolved.Label, ["confidence"] = resolved.Confidence ?? -1, ["confidenceKnown"] = resolved.Confidence is not null,
            ["coordinateSpace"] = resolved.CoordinateSpace, ["sourceMode"] = resolved.SourceMode, ["pointCount"] = 1,
            ["diagnostics"] = diag
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));
    }

    private NodeExecutorResult ExecuteBatchPoints(NodeExecutionContext context, NodeDefinition node, NodeParameterReader parameters, string spaceParam,
        bool? explicitValid, double? explicitConfidence, string label, double minX, double maxX, double minY, double maxY, CancellationToken cancellationToken)
    {
        RejectExtraInputs(context, "points", "x", "y", "detections", "contour", "region");
        if (!context.TryGetValue("points", out var pointsValue))
            throw new InvalidOperationException("coordinate.point.missingInput: sourceMode=points requires the points input (PointList).");
        if (spaceParam == "auto")
            throw new InvalidOperationException("coordinate.point coordinateSpace must be pixel or physical for sourceMode=points (auto is ambiguous for raw point lists).");
        string frame, unit;
        if (spaceParam == "pixel")
        {
            var explicitUnit = parameters.ExplicitString("unit");
            if (explicitUnit is not null && !explicitUnit.Trim().Equals("px", StringComparison.OrdinalIgnoreCase))
                throw SpaceMismatch($"sourceMode=points with coordinateSpace=pixel requires unit='px', but unit parameter is '{explicitUnit}'.");
            frame = ResolvePixelFrame(parameters, null);
            unit = "px";
        }
        else
        {
            frame = CoordinateValidation.RequireFrame(parameters.String("frame"), "frame");
            unit = CoordinateValidation.RequireUnit(parameters.Unit(), "unit", "mm", "cm", "m");
        }
        CoordinateValidation.RequireFrameAndUnitConsistent(frame, unit, Type);
        CoordinateLiteral.ValidateFrameInTree(context, frame, Type);
        var points = pointsValue.Require<IReadOnlyList<VisionPoint2D>>("points");
        var labels = context.TryGetValue("labels", out var labelsValue)
            ? labelsValue.Require<IReadOnlyList<string>>("labels")
            : null;
        if (labels is not null && labels.Count != points.Count)
            throw new InvalidOperationException($"coordinate.point labelCountMismatch: labels count {labels.Count} differs from points count {points.Count}.");
        var metadata = CoordinateLiteral.ReadMetadata(node, frame, unit, Type, validOverride: true, explicitConfidence);
        var frameValidation = CoordinateLiteral.FrameValidationState(context, frame);
        if (frameValidation == "unverified" && parameters.Bool("requireVerifiedFrame"))
            throw new InvalidOperationException(
                $"coordinate.point frame '{frame}' is unverified because no frame tree is connected; connect a tree or disable requireVerifiedFrame.");
        var sigmas = metadata.Uncertainty;
        var jsonArray = new JsonArray();
        var anyInvalid = false;
        var anyOriginAutoInvalid = false;
        for (var index = 0; index < points.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var raw = points[index];
            CoordinateValidation.RequireFinitePoint(raw, $"points[{index}]");
            CheckRange(raw.X, raw.Y, $"points[{index}]", minX, maxX, minY, maxY);
            var isOrigin = raw.X == 0 && raw.Y == 0;
            bool valid;
            if (explicitValid is { } forcedValid) valid = forcedValid;
            else if (isOrigin) { valid = false; anyOriginAutoInvalid = true; }
            else valid = true;
            if (!valid) anyInvalid = true;
            var coordinate = new VisionCoordinatePoint2D(raw.X, raw.Y, frame, unit, 0, metadata.Timestamp, valid,
                new VisionCoordinateUncertainty(sigmas.SigmaX, sigmas.SigmaY, sigmas.SigmaZ, explicitConfidence));
            jsonArray.Add(JsonNode.Parse(coordinate.ToUnified().ToJson()));
        }
        var pointsJson = jsonArray.ToJsonString();
        var frameContractJson = metadata.FrameContract?.ToJson() ?? "";
        var diag = CoordinateValidation.Diagnostics(Type,
            ("frame", frame), ("unit", unit), ("frameValidation", frameValidation), ("sourceMode", "points"),
            ("frameSpace", VisionCoordinateConventions.ResolveFrameSpace(frame, metadata.FrameContract).ToString()),
            ("coordinateSpace", spaceParam), ("pointCount", points.Count),
            ("originPolicy", "points at exactly (0,0) without an explicit valid input/parameter are emitted with valid=false (origin-unconfirmed), never auto-valid"),
            ("explicitValid", explicitValid is not null), ("anyInvalid", anyInvalid), ("anyOriginAutoInvalid", anyOriginAutoInvalid),
            ("confidence", explicitConfidence ?? -1), ("confidenceKnown", explicitConfidence is not null),
            ("label", label), ("labelsProvided", labels is not null),
            ("range", new { minX, maxX, minY, maxY }),
            ("timestamp", metadata.Timestamp?.ToString("o") ?? ""),
            ("sigmaX", sigmas.SigmaX), ("sigmaY", sigmas.SigmaY), ("sigmaZ", sigmas.SigmaZ),
            ("frameContractDefined", metadata.FrameContract is not null),
            ("sources", CoordinateLiteral.Sources(context, "points", "labels", "valid", "confidence", "label")));
        var warnings = CoordinateWarnings.Collect((frameValidation == "unverified", CoordinateWarnings.UnverifiedFrame),
            (anyInvalid, CoordinateWarnings.InvalidCoordinate), (anyOriginAutoInvalid, "origin-unconfirmed"));
        var envelope = new CoordinateEnvelope
        {
            Valid = !anyInvalid, SourceFrame = frame, TargetFrame = frame, Unit = unit, TransformPath = frame,
            Warnings = warnings
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["pointsJson"] = VisionValue.String(pointsJson), ["pointCount"] = VisionValue.Integer(points.Count),
            ["frame"] = VisionValue.String(frame), ["unit"] = VisionValue.String(unit), ["frameValidation"] = VisionValue.String(frameValidation),
            ["frameContractJson"] = VisionValue.String(frameContractJson),
            ["label"] = VisionValue.String(label), ["confidence"] = VisionValue.Double(explicitConfidence ?? -1),
            ["confidenceKnown"] = VisionValue.Boolean(explicitConfidence is not null),
            ["coordinateSpace"] = VisionValue.String(spaceParam), ["sourceMode"] = VisionValue.String("points"),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (labels is not null) outputs["labels"] = VisionValue.StringList(labels);
        var summary = new Dictionary<string, object?>
        {
            ["frame"] = frame, ["unit"] = unit, ["frameValidation"] = frameValidation,
            ["coordinateSpace"] = spaceParam, ["sourceMode"] = "points", ["pointCount"] = points.Count,
            ["pointsJson"] = pointsJson, ["label"] = label, ["confidence"] = explicitConfidence ?? -1,
            ["confidenceKnown"] = explicitConfidence is not null, ["diagnostics"] = diag
        };
        return CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope);
    }

    private ResolvedPoint ResolveDetection(NodeExecutionContext context, NodeParameterReader parameters, string spaceParam,
        bool? explicitValid, double? explicitConfidence, string label)
    {
        if (!context.TryGetValue("detections", out var detectionsValue))
            throw new InvalidOperationException("coordinate.point.missingInput: sourceMode=detection requires the detections input (DetectionList).");
        RequirePixelSourceMode(parameters, spaceParam, "detection");
        var detections = detectionsValue.Require<IReadOnlyList<VisionDetection>>("detections");
        var index = ReadIndex(parameters, "detectionIndex", 0);
        if (index >= detections.Count)
            throw new InvalidOperationException($"coordinate.point.detectionIndex {index} is out of range (0..{detections.Count - 1}); detections count={detections.Count}.");
        var detection = detections[index];
        CoordinateValidation.RequireFinite(detection.X, "detections[index].x");
        CoordinateValidation.RequireFinite(detection.Y, "detections[index].y");
        var frame = ResolvePixelFrame(parameters, detection.CoordinateFrame);
        // 像素来源恒产出 unit=px；拒绝把已知机器人/机械帧错误地配成像素坐标（如 RobotBase+px）。
        CoordinateValidation.RequireFrameAndUnitConsistent(frame, "px", Type);
        var confidence = explicitConfidence ?? (detection.Confidence is { } c && c > 0 && c <= 1 ? c : null);
        var resolvedLabel = label.Length > 0 ? label : detection.ClassId is { } classId ? $"class:{classId}" : "";
        var valid = explicitValid ?? true;
        return new ResolvedPoint(detection.X, detection.Y, frame, "px", valid, confidence, resolvedLabel, "pixel", "detection");
    }

    private ResolvedPoint ResolveContour(NodeExecutionContext context, NodeParameterReader parameters, string spaceParam,
        bool? explicitValid, double? explicitConfidence, string label)
    {
        if (!context.TryGetValue("contour", out var contourValue))
            throw new InvalidOperationException("coordinate.point.missingInput: sourceMode=contour requires the contour input (Contour list).");
        RequirePixelSourceMode(parameters, spaceParam, "contour");
        var contours = contourValue.Require<IReadOnlyList<VisionContour>>("contour");
        var index = ReadIndex(parameters, "contourIndex", 0);
        if (index >= contours.Count)
            throw new InvalidOperationException($"coordinate.point.contourIndex {index} is out of range (0..{contours.Count - 1}); contour count={contours.Count}.");
        var contour = contours[index];
        if (contour.Points is not { Count: > 0 })
            throw new InvalidOperationException($"coordinate.point.missingInput: contour {index} has no points to compute a center from.");
        var unit = (contour.Unit ?? "").Trim().ToLowerInvariant();
        if (unit.Length == 0) unit = "px";
        if (unit != "px")
            throw SpaceMismatch($"sourceMode=contour produces pixel coordinates; contour unit is '{contour.Unit}' (expected 'px').");
        var frame = ResolvePixelFrame(parameters, contour.CoordinateFrame);
        // 像素来源恒产出 unit=px；拒绝把已知机器人/机械帧错误地配成像素坐标（如 RobotBase+px）。
        CoordinateValidation.RequireFrameAndUnitConsistent(frame, "px", Type);
        var center = PolygonCentroid(contour.Points, index);
        var confidence = explicitConfidence;
        var valid = explicitValid ?? true;
        return new ResolvedPoint(center.X, center.Y, frame, "px", valid, confidence, label, "pixel", "contour");
    }

    private ResolvedPoint ResolveRegion(NodeExecutionContext context, NodeParameterReader parameters, string spaceParam,
        bool? explicitValid, double? explicitConfidence, string label)
    {
        if (!context.TryGetValue("region", out var regionValue))
            throw new InvalidOperationException("coordinate.point.missingInput: sourceMode=region requires the region input (Region).");
        RequirePixelSourceMode(parameters, spaceParam, "region");
        var region = regionValue.Require<VisionRegion>("region");
        if (!string.Equals(region.CoordinateSystem, VisionRegion.ImagePixelCenterContract, StringComparison.Ordinal))
            throw SpaceMismatch($"sourceMode=region requires region coordinate system '{VisionRegion.ImagePixelCenterContract}', got '{region.CoordinateSystem}'.");
        if (region.Components.Count == 0)
            throw new InvalidOperationException("coordinate.point.missingInput: region has no components to compute a center from.");
        var index = ReadIndex(parameters, "regionIndex", -1);
        if (index >= region.Components.Count)
            throw new InvalidOperationException($"coordinate.point.regionIndex {index} is out of range (-1..{region.Components.Count - 1}); component count={region.Components.Count}.");
        double area = 0, sumX = 0, sumY = 0;
        for (var componentIndex = 0; componentIndex < region.Components.Count; componentIndex++)
        {
            if (index >= 0 && componentIndex != index) continue;
            foreach (var run in region.Components[componentIndex].Runs)
            {
                var count = (double)(run.EndColumn - run.StartColumn + 1);
                area += count;
                sumX += count * (run.StartColumn + run.EndColumn) / 2d;
                sumY += count * run.Row;
            }
        }
        if (!(area > 0) || !double.IsFinite(area))
            throw new InvalidOperationException($"coordinate.point.missingInput: region component {index} contains no pixels to compute a center from.");
        var cx = sumX / area; var cy = sumY / area;
        if (!double.IsFinite(cx) || !double.IsFinite(cy))
            throw new InvalidOperationException("coordinate.point region centroid is non-finite.");
        var frame = ResolvePixelFrame(parameters, null);
        // 像素来源恒产出 unit=px；拒绝把已知机器人/机械帧错误地配成像素坐标（如 RobotBase+px）。
        CoordinateValidation.RequireFrameAndUnitConsistent(frame, "px", Type);
        return new ResolvedPoint(cx, cy, frame, "px", explicitValid ?? true, explicitConfidence, label, "pixel", "region");
    }

    private static void RequirePixelSourceMode(NodeParameterReader parameters, string spaceParam, string sourceMode)
    {
        if (spaceParam == "physical")
            throw SpaceMismatch($"sourceMode={sourceMode} produces image pixel coordinates; coordinateSpace=physical conflicts with it.");
        if (!parameters.HasExplicit("unit")) return;
        var explicitUnit = parameters.ExplicitString("unit") ?? "";
        if (!explicitUnit.Trim().Equals("px", StringComparison.OrdinalIgnoreCase))
            throw SpaceMismatch($"sourceMode={sourceMode} produces pixel coordinates (unit='px'); explicit unit parameter '{explicitUnit}' conflicts with it.");
    }

    private static string ResolvePixelFrame(NodeParameterReader parameters, string? sourceFrame)
    {
        // 像素来源的上下文默认帧是 ImagePixel，与物理来源的目录默认帧（Workpiece）不同：
        // 只有用户显式设置了 frame 才覆盖上下文默认值（ExplicitString 不回落 schema 默认值）。
        var explicitFrame = parameters.ExplicitString("frame")?.Trim() ?? "";
        var frame = explicitFrame.Length > 0 ? explicitFrame
            : !string.IsNullOrWhiteSpace(sourceFrame) ? sourceFrame!.Trim()
            : VisionCoordinateConventions.DefaultImageFrame;
        frame = CoordinateValidation.RequireFrame(frame, "frame");
        RejectPhysicalFrameForPixels(frame);
        return frame;
    }

    /// <summary>
    /// 像素来源恒为 unit=px；拒绝把物理/机械帧（Workpiece、World、Part 等）错配成像素坐标，
    /// 否则会得到"工件坐标系 + 像素单位"的污染点，下游按毫米消费时出现 5–20× 量纲错误。
    /// 自定义相机帧（如 CamLeft）不以物理帧名登记，仍然放行。
    /// </summary>
    private static void RejectPhysicalFrameForPixels(string frame)
    {
        if (VisionCoordinateConventions.IsKnownPhysicalFrameName(frame))
            throw SpaceMismatch(
                $"image pixel sources produce unit 'px', but frame '{frame}' denotes a physical/mechanical coordinate frame. " +
                $"Use an image/camera frame name such as '{VisionCoordinateConventions.DefaultImageFrame}', or calibrate the pixels to a physical frame first.");
    }

    private static string ResolveManualSpace(string spaceParam, string unit)
    {
        var isPixel = unit.Equals("px", StringComparison.OrdinalIgnoreCase);
        if (spaceParam == "pixel")
        {
            if (!isPixel) throw SpaceMismatch($"coordinateSpace=pixel requires unit='px', but unit='{unit}'.");
            return "pixel";
        }
        if (spaceParam == "physical")
        {
            if (isPixel) throw SpaceMismatch("coordinateSpace=physical cannot use unit='px'.");
            return "physical";
        }
        return isPixel ? "pixel" : "physical";
    }

    private static InvalidOperationException SpaceMismatch(string detail)
        => new($"coordinate.point.coordinateSpaceMismatch: {detail}");

    private bool? ReadExplicitValid(NodeExecutionContext context, NodeParameterReader parameters)
    {
        if (context.TryGetValue("valid", out var validValue)) return validValue.Require<bool>("valid");
        if (parameters.HasExplicit("valid")) return parameters.Bool("valid");
        return null;
    }

    private double? ReadConfidence(NodeExecutionContext context, NodeParameterReader parameters)
    {
        double value;
        if (context.TryGetValue("confidence", out var confidenceValue)) value = confidenceValue.Require<double>("confidence");
        else value = parameters.Double("confidence");
        if (value == -1) return null;
        if (!double.IsFinite(value) || value <= 0 || value > 1)
            throw new InvalidOperationException("coordinate.point confidence must be in (0,1] when provided, or -1/absent for unknown (0 is invalid).");
        return value;
    }

    private static void RejectExtraInputs(NodeExecutionContext context, string sourceMode, params string[] forbidden)
    {
        var present = forbidden.Where(name => context.TryGetValue(name, out _)).ToArray();
        if (present.Length > 0)
            throw new InvalidOperationException($"coordinate.point.conflictingInputs: sourceMode={sourceMode} does not use input(s) {string.Join(",", present)}.");
    }

    private static int ReadIndex(NodeParameterReader parameters, string name, int minimum)
    {
        // 缺省值来自目录 schema（detectionIndex/contourIndex=0，regionIndex=-1 表示合并全部连通域）。
        var value = parameters.Double(name);
        if (!double.IsFinite(value) || value != Math.Truncate(value) || value < minimum || value > 1_000_000)
            throw new InvalidOperationException($"coordinate.point {name} must be an integer >= {minimum}.");
        return (int)value;
    }

    private static void CheckRange(double x, double y, string where, double minX, double maxX, double minY, double maxY)
    {
        if (Math.Abs(x) > 1e9 || Math.Abs(y) > 1e9)
            throw new InvalidOperationException("coordinate.point coordinates must be within +/-1e9.");
        if (x < minX || x > maxX || y < minY || y > maxY)
            throw new InvalidOperationException(
                $"coordinate.point.outOfRange: {where} x={x}, y={y} is outside the configured limit x[{minX},{maxX}] y[{minY},{maxY}].");
    }

    private static void EnsureOriginConfirmed(double x, double y, string sourceMode, bool validityProvided)
    {
        if (x == 0 && y == 0 && !validityProvided)
            throw new InvalidOperationException(
                $"coordinate.point.originValidityUnconfirmed: sourceMode={sourceMode} resolved exactly (0,0); the origin is never treated as valid automatically. Set the valid input or parameter explicitly (true or false).");
    }

    private static VisionPoint2D PolygonCentroid(IReadOnlyList<VisionPoint2D> points, int contourIndex)
    {
        if (points.Count == 1) { CoordinateValidation.RequireFinitePoint(points[0], $"contour[{contourIndex}]"); return points[0]; }
        var twiceArea = 0d; var cx = 0d; var cy = 0d;
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i]; var q = points[(i + 1) % points.Count];
            CoordinateValidation.RequireFinitePoint(p, $"contour[{contourIndex}].points[{i}]");
            var cross = p.X * q.Y - q.X * p.Y;
            twiceArea += cross;
            cx += (p.X + q.X) * cross;
            cy += (p.Y + q.Y) * cross;
        }
        if (Math.Abs(twiceArea) > 1e-12)
        {
            var x = cx / (3 * twiceArea); var y = cy / (3 * twiceArea);
            if (double.IsFinite(x) && double.IsFinite(y)) return new VisionPoint2D(x, y);
        }
        double sumX = 0, sumY = 0;
        foreach (var point in points) { sumX += point.X; sumY += point.Y; }
        var mean = new VisionPoint2D(sumX / points.Count, sumY / points.Count);
        if (!double.IsFinite(mean.X) || !double.IsFinite(mean.Y))
            throw new InvalidOperationException($"coordinate.point contour {contourIndex} centroid is non-finite.");
        return mean;
    }
}
