using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// JLVision 一维计量节点：矩形或圆弧测量对象 + 四种测量方式（位置/边缘对/阈值/投影）。
/// 与 <c>measure.caliper</c> 相比走的是原生 measure 对象路径，支持圆弧与投影两种原生没有节点承载的形态。
/// </summary>
public sealed class JLVisionMeasure1dNode : IVisionNodeExecutor
{
    public string Type => "jlvision.measure1d";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = context.RequireImage("image");
        if (source.Mat.Empty())
            throw new InvalidOperationException("jlvision.measure1d requires a non-empty image.");

        var shape = node.GetString("shape", "rectangle").Trim().ToLowerInvariant();
        if (shape is not ("rectangle" or "arc")) throw new InvalidOperationException("shape must be rectangle or arc.");
        var method = node.GetString("method", "measurePos").Trim().ToLowerInvariant() switch
        {
            "measurepairs" or "pairs" => JlMeasureMethod.MeasurePairs,
            "measurethresh" or "thresh" => JlMeasureMethod.MeasureThresh,
            "measureprojection" or "projection" => JlMeasureMethod.MeasureProjection,
            "measurepos" or "pos" => JlMeasureMethod.MeasurePos,
            _ => throw new InvalidOperationException("Unknown 1D measurement method.")
        };
        var sigma = node.GetDouble("sigma", 1);
        if (!double.IsFinite(sigma) || sigma is < 0.4 or > 100)
            throw new InvalidOperationException("jlvision.measure1d sigma must be a finite value between 0.4 and 100.");
        var threshold = node.GetDouble("threshold", 30);
        var transition = node.GetString("transition", "all").Trim();
        var select = node.GetString("select", "all").Trim();

        CoordinateValidation.RequireFinite(sigma, "sigma");
        CoordinateValidation.RequireFinite(threshold, "threshold");
        var measureLength1 = node.GetDouble("measureLength1", 40);
        var measureLength2 = node.GetDouble("measureLength2", 2);
        var centerRow = node.GetDouble("row", source.Height / 2d);
        var centerColumn = node.GetDouble("column", source.Width / 2d);
        var radius = node.GetDouble("radius", 40);
        var annulusRadius = node.GetDouble("annulusRadius", 10);
        var angleStart = node.GetDouble("angleStart", -180);
        var angleExtent = node.GetDouble("angleExtent", 360);
        var phi = node.GetDouble("phi", 0);
        foreach (var (name, value) in new[]
                 {
                     ("measureLength1", measureLength1), ("measureLength2", measureLength2),
                     ("row", centerRow), ("column", centerColumn), ("radius", radius),
                     ("annulusRadius", annulusRadius), ("angleStart", angleStart),
                     ("angleExtent", angleExtent), ("phi", phi)
                 })
            CoordinateValidation.RequireFinite(value, name);

        NodeExecutorResult GeometryFailure(string reason) => new(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(false), ["measurementValid"] = VisionValue.Boolean(false),
                ["reason"] = VisionValue.String(reason), ["edges"] = VisionValue.String("[]"),
                ["count"] = VisionValue.Integer(0), ["invalidCount"] = VisionValue.Integer(0),
                ["diagnostics"] = VisionValue.String(JLVisionNodeSupport.Diagnostics(
                    node.Type, "invalid-geometry", 1, ("found", false), ("reason", reason),
                    ("shape", shape), ("method", method.ToString())))
            },
            new Dictionary<string, object?>
            {
                ["found"] = false, ["measurementValid"] = false, ["reason"] = reason,
                ["algorithmBackend"] = "jlvision", ["shape"] = shape, ["method"] = method.ToString()
            });

        // 原生 measure 对象对退化几何会返回空结果：先验证完整参数与剖面-图像交集，
        // 否则“rows.Count > 0”既不能证明剖面有效，也不能区分越界与真的没找到边缘。
        if (measureLength1 <= 0 || measureLength1 > 1_000_000 || measureLength2 <= 0 || measureLength2 > 1_000_000)
            return ValueTask.FromResult(GeometryFailure("invalid-measure-length"));
        if (centerRow < 0 || centerRow > source.Height - 1 || centerColumn < 0 || centerColumn > source.Width - 1)
            return ValueTask.FromResult(GeometryFailure("center-outside-image"));

        double effectiveProfileLength;
        if (shape == "arc")
        {
            if (radius <= 0 || radius > 1_000_000 || annulusRadius < 0 || annulusRadius >= radius)
                return ValueTask.FromResult(GeometryFailure("invalid-annulus-radius"));
            if (Math.Abs(angleExtent) < 1e-6 || Math.Abs(angleExtent) > 360)
                return ValueTask.FromResult(GeometryFailure("zero-arc-extent"));
            effectiveProfileLength = radius * Math.Abs(angleExtent) * Math.PI / 180;
        }
        else
        {
            var radians = phi * Math.PI / 180;
            var footprintWidth = Math.Abs(Math.Cos(radians)) * measureLength1 + Math.Abs(Math.Sin(radians)) * measureLength2;
            var footprintHeight = Math.Abs(Math.Sin(radians)) * measureLength1 + Math.Abs(Math.Cos(radians)) * measureLength2;
            var clippedWidth = Math.Min(centerColumn + footprintWidth / 2, source.Width - 1)
                               - Math.Max(centerColumn - footprintWidth / 2, 0);
            var clippedHeight = Math.Min(centerRow + footprintHeight / 2, source.Height - 1)
                                - Math.Max(centerRow - footprintHeight / 2, 0);
            if (clippedWidth <= 0 || clippedHeight <= 0)
                return ValueTask.FromResult(GeometryFailure("profile-outside-image"));
            effectiveProfileLength = Math.Min(
                measureLength1 * clippedWidth / footprintWidth,
                measureLength1 * clippedHeight / footprintHeight);
        }
        if (effectiveProfileLength < 8)
            return ValueTask.FromResult(GeometryFailure("insufficient-profile-samples"));

        var sourceDepth = source.Mat.Depth();
        var grayConversion = sourceDepth == OpenCvSharp.MatType.CV_8U
            ? source.Mat.Channels() == 1 ? "identity-8bit" : "bgr-to-gray-8bit"
            : sourceDepth == OpenCvSharp.MatType.CV_16U ? "uint16-full-range-to-8bit" : "numeric-saturate-to-8bit";
        const string nativeCompatibility = "translateMeasure/fuzzyMeasure/measureParam-unavailable";
        var gray = PreprocessImageHelpers.ToGray8(source.Mat, out _, out var ownedGray);
        using (ownedGray)
        using (var image = JLVisionImages.FromMat(gray))
        using (var measure = new JlMeasure())
        {
            switch (shape)
            {
                case "arc":
                    measure.GenMeasureArc(
                        centerRow, centerColumn, radius,
                        angleStart * Math.PI / 180d, angleExtent * Math.PI / 180d,
                        annulusRadius, source.Width, source.Height, "bilinear");
                    break;
                default:
                    measure.GenMeasureRectangle2(
                        centerRow, centerColumn, phi * Math.PI / 180d,
                        measureLength1, measureLength2,
                        source.Width, source.Height, "bilinear");
                    break;
            }

            // 实测 TranslateMeasure 即使传 (0,0) 也会让后续测量全部返回空，封装层不可用，未接入。

            var rows = JlMeasureRunner.Run(measure, method, image, sigma, threshold, transition, select);
            // reset_fuzzy_measure 在未设置模糊函数时会抛 JlTuple 越界，未接入。
            measure.CloseMeasure();

            var invalidReasons = new List<string>();
            var validRows = new List<Dictionary<string, double>>();
            foreach (var raw in rows)
            {
                var reason = ValidateRow(raw, method);
                if (reason is null) validRows.Add(raw);
                else invalidReasons.Add(reason);
            }
            var edges = new List<object?>();
            foreach (var row in validRows)
            {
                if (method == JlMeasureMethod.MeasurePairs)
                {
                    var width = PairWidth(row);
                    edges.Add(new
                    {
                        index = edges.Count, unit = "px", coordinateOrder = "x=column,y=row",
                        first = PointPayload(row["columnFirst"], row["rowFirst"]),
                        second = PointPayload(row["columnSecond"], row["rowSecond"]),
                        firstAmplitude = FiniteOrNull(row, "amplitudeFirst"),
                        secondAmplitude = FiniteOrNull(row, "amplitudeSecond"),
                        width = width,
                        widthValid = width is not null
                    });
                }
                else if (method == JlMeasureMethod.MeasureProjection)
                {
                    edges.Add(new
                    {
                        index = edges.Count, unit = "gray", coordinateOrder = "native-profile-order",
                        position = (object?)null, projection = row["projection"]
                    });
                }
                else
                {
                    edges.Add(new
                    {
                        index = edges.Count, unit = "px", coordinateOrder = "x=column,y=row",
                        position = PointPayload(row["column"], row["row"]),
                        amplitude = FiniteOrNull(row, "amplitude"),
                        distance = FiniteOrNull(row, "distance")
                    });
                }
            }
            // 单位/取值契约按方法分开：投影法是灰度投影（gray），其余是像素边缘位置。
            var projectionMethod = method == JlMeasureMethod.MeasureProjection;
            var valueKind = projectionMethod ? "gray-projection" : "edge-position";
            var profileUnit = projectionMethod ? "gray" : "px";
            var profileCoordinateOrder = projectionMethod ? "native-profile-order" : "x=column,y=row";
            var partialValid = validRows.Count > 0 && invalidReasons.Count > 0;
            var measurementValid = validRows.Count > 0;
            var payload = new
            {
                schemaVersion = 1, method = method.ToString(), shape,
                unit = profileUnit, valueKind, profileUnit, profileCoordinateOrder,
                coordinateOrder = "x=column,y=row", edges,
                validCount = validRows.Count, invalidCount = invalidReasons.Count,
                invalidReasons = invalidReasons.Distinct().ToArray(),
                partialValid, measurementValid,
                validityRule = "at least one valid row is usable; partialValid marks rows rejected by native validation"
            };

            // 把找到的边缘点抽成平台轮廓，供下游拟合/可视化；同时画到 overlay 上便于调试。
            var edgePoints = new List<VisionPoint2D>();
            foreach (var row in validRows)
            {
                AppendPoint(edgePoints, row, "row", "column");
                AppendPoint(edgePoints, row, "rowFirst", "columnFirst");
                AppendPoint(edgePoints, row, "rowSecond", "columnSecond");
            }
            var contours = new List<VisionContour>();
            if (edgePoints.Count >= 2)
                contours.Add(new VisionContour(0, edgePoints, -1, false, 0, 0, 0,
                    new VisionRectangle2D(0, 0, 0, 0), new VisionCircle(0, 0, 0)));
            using var overlaySurface = JLVisionNodeSupport.Canvas(source.Width, source.Height);
            foreach (var point in edgePoints)
                OpenCvSharp.Cv2.Circle(overlaySurface,
                    new OpenCvSharp.Point((int)Math.Round(point.X), (int)Math.Round(point.Y)), 1,
                    new OpenCvSharp.Scalar(0, 255, 255), -1);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["edges"] = VisionValue.String(JsonSerializer.Serialize(payload, JsonOptions)),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlaySurface.Clone())),
                ["contours"] = VisionValue.Contours(contours),
                ["count"] = VisionValue.Integer(validRows.Count),
                ["validCount"] = VisionValue.Integer(validRows.Count),
                ["invalidCount"] = VisionValue.Integer(invalidReasons.Count),
                ["partialValid"] = VisionValue.Boolean(partialValid),
                ["valueKind"] = VisionValue.String(valueKind), ["profileUnit"] = VisionValue.String(profileUnit),
                ["profileCoordinateOrder"] = VisionValue.String(profileCoordinateOrder),
                ["found"] = VisionValue.Boolean(measurementValid),
                ["measurementValid"] = VisionValue.Boolean(measurementValid),
                ["reason"] = VisionValue.String(invalidReasons.Count == 0 ? "ok" : partialValid ? "partial-valid-rows" : "no-edges"),
                ["effectiveProfileLength"] = VisionValue.Double(effectiveProfileLength),
                ["shape"] = VisionValue.String(shape), ["nativeMethod"] = VisionValue.String(method.ToString()),
                ["grayConversion"] = VisionValue.String(grayConversion),
                ["nativeCompatibility"] = VisionValue.String(nativeCompatibility),
                ["diagnostics"] = VisionValue.String(JLVisionNodeSupport.Diagnostics(
                    node.Type, partialValid ? "partial-valid-rows" : "standard", invalidReasons.Count,
                    ("shape", shape), ("method", method.ToString()), ("nativeMethod", method.ToString()),
                    ("effectiveProfileLength", effectiveProfileLength), ("grayConversion", grayConversion),
                    ("nativeCompatibility", nativeCompatibility), ("validCount", validRows.Count),
                    ("invalidCount", invalidReasons.Count), ("partialValid", partialValid),
                    ("valueKind", valueKind), ("profileUnit", profileUnit), ("profileCoordinateOrder", profileCoordinateOrder),
                    ("invalidReasons", invalidReasons.Distinct().ToArray()), ("schemaVersion", 2)))
            };
            var summary = new Dictionary<string, object?>
            {
                ["algorithmBackend"] = "jlvision",
                ["shape"] = shape,
                ["method"] = method.ToString(),
                ["count"] = validRows.Count,
                ["schemaVersion"] = 2,
                ["measurementValid"] = payload.measurementValid,
                ["validCount"] = validRows.Count, ["invalidCount"] = invalidReasons.Count, ["partialValid"] = partialValid,
                ["valueKind"] = valueKind, ["profileUnit"] = profileUnit,
                ["profileCoordinateOrder"] = profileCoordinateOrder,
                ["effectiveProfileLength"] = effectiveProfileLength, ["grayConversion"] = grayConversion,
                ["nativeCompatibility"] = nativeCompatibility,
                ["invalidReasons"] = payload.invalidReasons,
                ["sigma"] = sigma,
                ["threshold"] = threshold,
                ["transition"] = transition,
                ["select"] = select
            };
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
    }

    private static string? ValidateRow(IReadOnlyDictionary<string, double> row, JlMeasureMethod method)
    {
        string[] required = method == JlMeasureMethod.MeasurePairs
            ? ["rowFirst", "columnFirst", "rowSecond", "columnSecond"]
            : method == JlMeasureMethod.MeasureProjection ? ["projection"] : ["row", "column"];
        foreach (var key in required)
            if (!row.TryGetValue(key, out var value) || !double.IsFinite(value)) return "missing-or-non-finite-" + key;
        if (method == JlMeasureMethod.MeasurePairs && PairWidth(row) is null) return "invalid-pair-width";
        return null;
    }

    /// <summary>
    /// 原生封装的 width/distance 元组可能缺失、长度不同步或为 0；依次回退到原生宽度、
    /// 原生距离和端点间距，并把无法得到正宽度的边缘对判为无效，避免静默输出零宽。
    /// </summary>
    private static double? PairWidth(IReadOnlyDictionary<string, double> row)
    {
        if (Positive(row, "width") is { } width) return width;
        if (Positive(row, "distance") is { } distance) return distance;
        var endpointDistance = MeasurementMath.Hypot(
            row["columnSecond"] - row["columnFirst"], row["rowSecond"] - row["rowFirst"]);
        return double.IsFinite(endpointDistance) && endpointDistance > 0 ? endpointDistance : null;
    }

    private static double? Positive(IReadOnlyDictionary<string, double> row, string key)
        => row.TryGetValue(key, out var value) && double.IsFinite(value) && value > 0 ? value : null;

    private static double? FiniteOrNull(IReadOnlyDictionary<string, double> row, string key)
        => row.TryGetValue(key, out var value) && double.IsFinite(value) ? value : null;

    private static object PointPayload(double x, double y) => new { x, y };

    /// <summary>从测量结果行里取一组 (row, column) 变成平台点；缺键或非有限值则跳过。</summary>
    private static void AppendPoint(List<VisionPoint2D> points, Dictionary<string, double> row, string rowKey, string columnKey)
    {
        if (!row.TryGetValue(rowKey, out var r) || !row.TryGetValue(columnKey, out var c)) return;
        if (!double.IsFinite(r) || !double.IsFinite(c)) return;
        points.Add(new VisionPoint2D(c, r));
    }
}
