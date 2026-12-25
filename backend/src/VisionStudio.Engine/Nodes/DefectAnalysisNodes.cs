using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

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
                // 画布尺寸未知时无法计算边界距离，输出 null 而不是非有限值（JSON 序列化不接受 NaN/Infinity）。
                var edgeDistance = canvasWidth > 0 && canvasHeight > 0
                    ? Math.Round(EdgeDistance(detection, canvasWidth, canvasHeight), 3)
                    : (double?)null;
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
                    edgeDistancePx = edgeDistance,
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
                            ["edgeDistancePx"] = edgeDistance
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

        var maxAreaPx = detections.Length > 0 ? detections.Max(d => d.Area) : 0d;
        var canvasAreaPx = canvasWidth > 0 && canvasHeight > 0 ? canvasWidth * canvasHeight : 0d;
        var areaRatio = canvasAreaPx > 0 ? Math.Clamp(totalArea / canvasAreaPx, 0d, 1d) : (double?)null;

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
            ("totalAreaPx", Math.Round(totalArea, 4)), ("maxAreaPx", Math.Round(maxAreaPx, 4)),
            ("totalPhysicalArea", Math.Round(totalArea * scale * scale, 4)),
            ("areaRatio", areaRatio is { } ar ? Math.Round(ar, 6) : null),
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
                ["totalAreaPx"] = VisionValue.Double(totalArea),
                ["maxAreaPx"] = VisionValue.Double(maxAreaPx),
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
                ["totalAreaPx"] = Math.Round(totalArea, 4),
                ["maxAreaPx"] = Math.Round(maxAreaPx, 4),
                ["canvasAreaPx"] = canvasAreaPx > 0 ? canvasAreaPx : null,
                ["areaRatio"] = areaRatio is { } arSum ? Math.Round(arSum, 6) : null,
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
