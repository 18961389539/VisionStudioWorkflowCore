using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// JLVision 轮廓特征节点：一条轮廓进，一个主数值（外加具名分量）出。
/// 与 <c>jlvision.regionFeature</c> 互补：XLD 特征不依赖区域填充，适合开放轮廓与亚像素边缘。
/// </summary>
public sealed class JLVisionContourFeatureNode : IVisionNodeExecutor
{
    public string Type => "jlvision.contourFeature";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = context.Require<IReadOnlyList<VisionContour>>("contour");
        if (contours.Count == 0)
            throw new InvalidOperationException("jlvision.contourFeature requires at least one input contour.");

        var key = node.GetString("feature", "areaCenter").Trim();
        var feature = JlContourFeatures.Resolve(key);
        OperatorParameterForms.Validate(node);
        var selectedIndex = AdvancedJl.Integer(node, "selectedIndex", 0, 0, contours.Count - 1);
        var selectedContour = contours[selectedIndex];
        var secondIndex = 0;

        var row = OperatorParameterForms.Number(node, "row", 0);
        var column = OperatorParameterForms.Number(node, "column", 0);
        var row2 = OperatorParameterForms.Number(node, "row2", 10);
        var column2 = OperatorParameterForms.Number(node, "column2", 10);
        CoordinateValidation.RequireFinite(row, "row");
        CoordinateValidation.RequireFinite(column, "column");
        CoordinateValidation.RequireFinite(row2, "row2");
        CoordinateValidation.RequireFinite(column2, "column2");

        NodeExecutorResult FeatureFailure(string reason) => new(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(false), ["reason"] = VisionValue.String(reason),
                ["value"] = VisionValue.Double(0), ["values"] = VisionValue.String("{}"),
                ["pointCount"] = VisionValue.Integer(selectedContour.Points.Count),
                ["feature"] = VisionValue.String(key),
                ["diagnostics"] = VisionValue.String(JLVisionNodeSupport.Diagnostics(
                    node.Type, "standard", 0, ("found", false), ("reason", reason), ("feature", key),
                    ("selectedIndex", selectedIndex), ("pointCount", selectedContour.Points.Count)))
            },
            new Dictionary<string, object?>
            {
                ["found"] = false, ["reason"] = reason, ["feature"] = key, ["algorithmBackend"] = "jlvision"
            });

        // 模式必须在原生调用前校验，非法自由文本不能透传；退化参考线也不能悄悄算距离。
        var mode = node.GetString("mode", "point_to_point").Trim();
        if (key == "distanceCc" && mode.Length > 0 && mode is not ("point_to_point" or "point_to_segment"))
            return ValueTask.FromResult(FeatureFailure("invalid-distance-mode"));
        if (key is "distanceLc" or "distanceSc" && Math.Abs(row2 - row) + Math.Abs(column2 - column) < 1e-9)
            return ValueTask.FromResult(FeatureFailure("zero-length-reference"));
        if (feature.NeedsSecond && !context.TryGetValue("contour2", out _))
            throw new InvalidOperationException($"JLVision contour feature '{key}' requires a contour2 input.");

        JlXLDCont? second = null;
        VisionContour? secondContour = null;
        try
        {
            if (feature.NeedsSecond)
            {
                var secondContours = context.Require<IReadOnlyList<VisionContour>>("contour2");
                if (secondContours.Count == 0) throw new InvalidOperationException("第二组轮廓为空，无法计算轮廓间特征。");
                secondIndex = AdvancedJl.Integer(node, "secondIndex", 0, 0, secondContours.Count - 1);
                secondContour = secondContours[secondIndex];
                second = ToXld(secondContour);
            }

            using var primary = ToXld(selectedContour);
            var args = new JlContourFeatureArgs
            {
                Contour = primary,
                Second = second,
                Row = row, Column = column, Row2 = row2, Column2 = column2,
                Mode = mode
            };

            var result = feature.Run(args);
            // 原生值可能是 NaN/Inf（空轮廓、退化参考线）：先拒绝，避免非有限值进入判定。
            foreach (var (name, value) in new[] { ("value", result.Value) }.Concat(result.Extra ?? []))
            {
                if (!double.IsFinite(value))
                    throw new InvalidOperationException(
                        $"JLVision contour feature '{key}' returned a non-finite value for component '{name}' ({value}). The native result is not usable for measurement.");
            }
            var values = new Dictionary<string, double>(StringComparer.Ordinal) { ["value"] = result.Value };
            if (result.Extra is not null)
                foreach (var (name, value) in result.Extra) values[name] = value;

            var pointCount = selectedContour.Points.Count;
            // areaCenter 的主值是“点数”，不是面积：给出机器可读的 valueKind/unit 与显式面积特征名。
            // 原生 Extra 里的 row/column 可能是质心（areaCenter），不能被输入参数覆盖。
            values.TryAdd("row", row);
            values.TryAdd("column", column);
            values["pointCount"] = pointCount;
            var valueKind = key == "areaCenter" ? "pointCount"
                : key.Contains("area", StringComparison.OrdinalIgnoreCase) ? "area"
                : key.Contains("distance", StringComparison.OrdinalIgnoreCase) ? "length"
                : "count";
            var valueUnit = valueKind == "area" ? "px²" : valueKind == "length" ? "px" : "count";
            var componentDetails = values
                .Select(pair =>
                {
                    var (unit, kind) = pair.Key switch
                    {
                        "value" => (valueUnit, valueKind),
                        "min" or "max" when key.Contains("distance", StringComparison.OrdinalIgnoreCase) => ("px", "length"),
                        "row" or "column" => ("px", "coordinate"),
                        "pointCount" => ("1", "count"),
                        _ when pair.Key.Contains("area", StringComparison.OrdinalIgnoreCase) => ("px²", "area"),
                        _ when pair.Key.Contains("distance", StringComparison.OrdinalIgnoreCase) => ("px", "length"),
                        _ => ("1", "dimensionless")
                    };
                    return new { name = pair.Key, value = pair.Value, unit, kind };
                })
                .ToArray();
            var selectedContours = new[] { selectedContour };
            var viewportPoints = selectedContour.Points.ToList();
            if (secondContour is not null) viewportPoints.AddRange(secondContour.Points);
            if (key is "distanceLc" or "distanceSc")
            {
                viewportPoints.Add(new VisionPoint2D(column, row));
                viewportPoints.Add(new VisionPoint2D(column2, row2));
            }
            else if (key == "distancePc")
            {
                viewportPoints.Add(new VisionPoint2D(column, row));
            }
            var viewport = JLVisionNodeSupport.PreviewViewport(viewportPoints);
            using var overlaySurface = JLVisionNodeSupport.Canvas(viewport.Width, viewport.Height);
            JLVisionNodeSupport.DrawPreviewContours(overlaySurface, selectedContours, new OpenCvSharp.Scalar(0, 255, 255), viewport);
            // 参与几何全部可见：第二轮廓、查询点、参考线段，而不是只画主轮廓。
            if (secondContour is not null)
                JLVisionNodeSupport.DrawPreviewContours(overlaySurface, new[] { secondContour }, new OpenCvSharp.Scalar(255, 255, 0), viewport);
            if (key is "distanceLc" or "distanceSc")
                OpenCvSharp.Cv2.Line(overlaySurface, viewport.Project(new VisionPoint2D(column, row)),
                    viewport.Project(new VisionPoint2D(column2, row2)), new OpenCvSharp.Scalar(255, 128, 0), 1, OpenCvSharp.LineTypes.AntiAlias);
            if (key == "distancePc")
                OpenCvSharp.Cv2.Circle(overlaySurface, viewport.Project(new VisionPoint2D(column, row)), 3,
                    new OpenCvSharp.Scalar(0, 128, 255), -1);
            string? distancePairAuditJson = null;
            string? distanceDefinition = null;
            if (key == "distanceCc" && secondContour is not null)
            {
                var primaryPoints = selectedContour.Points;
                var secondaryPoints = secondContour.Points;
                // 审计必须与原生 distanceCc 使用同一定义：mode=point_to_segment 时按线段距离，
                // 否则点集最小值与原生结果会系统性不一致。
                var distanceMode = mode.Length == 0 ? "point_to_point" : mode;
                distanceDefinition = distanceMode;
                var segmentCount = secondContour.Closed ? secondaryPoints.Count : Math.Max(0, secondaryPoints.Count - 1);
                var pairCount = distanceMode == "point_to_segment"
                    ? (long)primaryPoints.Count * segmentCount
                    : (long)primaryPoints.Count * secondaryPoints.Count;
                if (primaryPoints.Count > 0 && secondaryPoints.Count > 0
                    && (distanceMode == "point_to_point" || segmentCount > 0) && pairCount <= 4_000_000)
                {
                    double minimum = double.MaxValue, maximum = 0;
                    VisionPoint2D minA = default, minB = default, maxA = default, maxB = default;
                    foreach (var pointA in primaryPoints)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var nearest = double.MaxValue; var nearestB = default(VisionPoint2D);
                        if (distanceMode == "point_to_segment")
                        {
                            for (var segmentIndex = 0; segmentIndex < segmentCount; segmentIndex++)
                            {
                                var p1 = secondaryPoints[segmentIndex];
                                var p2 = secondaryPoints[(segmentIndex + 1) % secondaryPoints.Count];
                                var dx = p2.X - p1.X; var dy = p2.Y - p1.Y;
                                var lengthSquared = dx * dx + dy * dy;
                                var t = lengthSquared <= 1e-18 ? 0 : Math.Clamp(((pointA.X - p1.X) * dx + (pointA.Y - p1.Y) * dy) / lengthSquared, 0, 1);
                                var closest = new VisionPoint2D(p1.X + t * dx, p1.Y + t * dy);
                                var distance = MeasurementMath.Hypot(pointA.X - closest.X, pointA.Y - closest.Y);
                                if (distance < nearest) { nearest = distance; nearestB = closest; }
                            }
                        }
                        else
                        {
                            foreach (var pointB in secondaryPoints)
                            {
                                var distance = MeasurementMath.Hypot(pointA.X - pointB.X, pointA.Y - pointB.Y);
                                if (distance < nearest) { nearest = distance; nearestB = pointB; }
                            }
                        }
                        if (nearest < minimum) { minimum = nearest; minA = pointA; minB = nearestB; }
                        if (nearest > maximum) { maximum = nearest; maxA = pointA; maxB = nearestB; }
                    }
                    distancePairAuditJson = JsonSerializer.Serialize(new
                    {
                        mode = distanceMode,
                        min = new { a = new { x = Math.Round(minA.X, 6), y = Math.Round(minA.Y, 6) }, b = new { x = Math.Round(minB.X, 6), y = Math.Round(minB.Y, 6) }, distance = Math.Round(minimum, 6) },
                        max = new { a = new { x = Math.Round(maxA.X, 6), y = Math.Round(maxA.Y, 6) }, b = new { x = Math.Round(maxB.X, 6), y = Math.Round(maxB.Y, 6) }, distance = Math.Round(maximum, 6) }
                    }, JsonOptions);
                    OpenCvSharp.Cv2.Line(overlaySurface, viewport.Project(minA), viewport.Project(minB), new OpenCvSharp.Scalar(0, 0, 255), 1);
                    OpenCvSharp.Cv2.Line(overlaySurface, viewport.Project(maxA), viewport.Project(maxB), new OpenCvSharp.Scalar(255, 0, 255), 1);
                    OpenCvSharp.Cv2.Circle(overlaySurface, viewport.Project(minA), 2, new OpenCvSharp.Scalar(0, 0, 255), -1);
                    OpenCvSharp.Cv2.Circle(overlaySurface, viewport.Project(maxA), 2, new OpenCvSharp.Scalar(255, 0, 255), -1);
                }
            }
            var outputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["reason"] = VisionValue.String("ok"),
                ["value"] = VisionValue.Double(result.Value),
                ["valueKind"] = VisionValue.String(valueKind), ["unit"] = VisionValue.String(valueUnit),
                ["componentDetails"] = VisionValue.String(JsonSerializer.Serialize(componentDetails, JsonOptions)),
                ["distanceDefinition"] = VisionValue.String(distanceDefinition ?? ""),
                ["areaFeature"] = VisionValue.String(key == "areaCenter" ? "area" : ""),
                ["values"] = VisionValue.String(JsonSerializer.Serialize(values, JsonOptions)),
                ["contour"] = VisionValue.Contours(selectedContours),
                ["inputCount"] = VisionValue.Integer(contours.Count),
                ["selectedIndex"] = VisionValue.Integer(selectedIndex),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlaySurface.Clone())),
                ["pointCount"] = VisionValue.Integer(pointCount),
                ["feature"] = VisionValue.String(key),
                ["overlayRoles"] = VisionValue.String("primary" + (secondContour is null ? "" : ",second")
                    + (key is "distanceLc" or "distanceSc" or "distancePc" ? ",reference" : "")
                    + (distancePairAuditJson is null ? "" : ",minPair,maxPair")),
                ["diagnostics"] = VisionValue.String(JLVisionNodeSupport.Diagnostics(
                    node.Type, "standard", 0, ("found", true), ("feature", key), ("value", result.Value),
                    ("valueKind", valueKind), ("unit", valueUnit), ("pointCount", pointCount),
                    ("selectedIndex", selectedIndex), ("secondIndex", feature.NeedsSecond ? secondIndex : null),
                    ("secondPointCount", secondContour?.Points.Count), ("distancePairAudit", distancePairAuditJson),
                    ("distanceDefinition", distanceDefinition), ("allComponentsFinite", true),
                    ("componentCount", componentDetails.Length),
                    ("inputCount", contours.Count), ("previewTransform", viewport)))
            };
            if (distancePairAuditJson is not null) outputs["distancePairAuditJson"] = VisionValue.String(distancePairAuditJson);
            var summary = new Dictionary<string, object?>
            {
                ["algorithmBackend"] = "jlvision",
                ["feature"] = key,
                ["featureLabel"] = feature.Label,
                ["valueKind"] = valueKind,
                ["unit"] = valueUnit,
                ["parametersUsed"] = feature.Note,
                ["value"] = result.Value,
                ["values"] = values,
                ["componentDetails"] = componentDetails,
                ["distanceDefinition"] = distanceDefinition,
                ["allComponentsFinite"] = true,
                ["distancePairAuditJson"] = distancePairAuditJson
            };
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
        catch (JlOperatorException ex)
        {
            throw new InvalidOperationException(
                $"JLVision contour feature '{key}' failed: {ex.Message} (parameters: {feature.Note}).", ex);
        }
        finally
        {
            second?.Dispose();
        }
    }

    private static JlXLDCont ToXld(VisionContour contour)
    {
        return JlContourCodec.ToNative(new[] { contour });
    }
}
