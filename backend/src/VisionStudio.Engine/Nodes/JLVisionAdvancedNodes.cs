using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionFitRectangleNode : IVisionNodeExecutor
{
    public string Type => "measure.fitRectangle";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = context.Require<IReadOnlyList<VisionContour>>("contours");
        var outputs = new Dictionary<string, VisionValue>();
        var rectangles = new List<VisionRectangle2D>();
        var modeRaw = (node.GetString("mode", "edgeFit") ?? "edgeFit").Trim().ToLowerInvariant();
        var mode = modeRaw switch
        {
            "" or "edgefit" or "edge-fit" or "edge_fit" => "edgeFit",
            "minarearect" or "min-area-rect" or "min_area_rect" or "minimumarearect" => "minAreaRect",
            _ => throw new InvalidOperationException("measure.fitRectangle mode must be edgeFit or minAreaRect.")
        };
        // 边缘拟合沿用原生 FitRectangle2ContourXld 的至少 5 点；最小外接矩形至少 3 个非重复点。
        var minimumFitPoints = mode == "minAreaRect" ? 3 : 5;
        var requestedMaxPoints = AdvancedJl.Integer(node, "maxPoints", -1, -1, 1000000);
        if (requestedMaxPoints > 0 && requestedMaxPoints < minimumFitPoints)
            throw new InvalidOperationException(
                $"measure.fitRectangle.maxPointsTooSmall: requested maxPoints={requestedMaxPoints}, but {mode} needs at least {minimumFitPoints} points. Use 0 or a value >= {minimumFitPoints}.");
        var usableContourCount = input.Count(contour => contour.Points.Count >= minimumFitPoints);
        if (input.Count > 0 && usableContourCount == 0)
        {
            var largest = input.Max(contour => contour.Points.Count);
            throw new InvalidOperationException(
                $"measure.fitRectangle.insufficientPoints: {input.Count} contour(s) supplied but none has at least {minimumFitPoints} points (largest={largest}).");
        }
        var algorithm = node.GetString("algorithm", "tukey");
        var minRectangularity = AdvancedJl.Number(node, "minRectangularity", 0, 0, 1);
        var maxClosureDistance = AdvancedJl.Number(node, "maxClosureDistance", 0, 0);
        var clipEndPoints = AdvancedJl.Integer(node, "clipEndPoints", 0);
        var fitIterations = AdvancedJl.Integer(node, "iterations", 5, 1, 1000);
        var clippingFactor = AdvancedJl.Number(node, "clippingFactor", 2, .01, 100);
        if (input.Count > 0 && mode == "minAreaRect")
        {
            foreach (var contour in input)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (contour.Points.Count < minimumFitPoints) continue;
                if (MinAreaRectangle(contour.Points) is { } minRectangle) rectangles.Add(minRectangle);
            }
        }
        else if (input.Count > 0)
        {
            using var contours = JlContourCodec.ToNative(input);
            contours.FitRectangle2ContourXld(algorithm, requestedMaxPoints,
                maxClosureDistance, clipEndPoints, fitIterations,
                clippingFactor, out JlTuple rows, out var columns, out var angles, out var lengths1, out var lengths2, out var orders);
            using (rows) using (columns) using (angles) using (lengths1) using (lengths2) using (orders)
                for (var i = 0; i < rows.Length; i++) rectangles.Add(new(columns[i].D, rows[i].D, 2 * lengths1[i].D, 2 * lengths2[i].D, -angles[i].D * 180 / Math.PI));
        }
        var index = AdvancedJl.Integer(node, "index", 0);
        // 原生返回数量与输入不一致时不能按列表位置绑定：部分退化轮廓会让后续矩形整体错位。
        var partialOutput = input.Count > 0 && rectangles.Count != input.Count;
        // 稳定选择：contourId 按上游 VisionContour.Index 查找，避免轮廓重排后 index 指向别的工件。
        var contourId = AdvancedJl.Integer(node, "contourId", -1, -1, int.MaxValue);
        var selectedIndex = partialOutput ? -1 : index;
        if (contourId >= 0)
        {
            selectedIndex = -1;
            for (var i = 0; i < input.Count; i++)
                if (input[i].Index == contourId) { selectedIndex = i; break; }
            if (selectedIndex < 0)
                throw new InvalidOperationException(
                    $"measure.fitRectangle.contourIdNotFound: no contour with Index={contourId} in the input list.");
        }
        if (partialOutput) selectedIndex = -1;
        var minEdgeCoverage = AdvancedJl.Number(node, "minEdgeCoverage", .5, 0, 1);
        var minInlierRatio = AdvancedJl.Number(node, "minInlierRatio", .5, 0, 1);
        var residualTolerance = AdvancedJl.Number(node, "residualTolerance", 2, 0, 1000000);
        outputs["found"] = VisionValue.Boolean(selectedIndex >= 0 && selectedIndex < rectangles.Count); outputs["count"] = VisionValue.Integer(rectangles.Count); outputs["rectangles"] = VisionValue.String(AdvancedJl.Json(rectangles));
        // 每个矩形携带来源轮廓 Index/列表位置、采样与拟合参数，重排后仍可追溯。
        outputs["rectanglesJson"] = VisionValue.String(AdvancedJl.Json(
            Enumerable.Range(0, input.Count).Select(i => new
            {
                listIndex = i,
                contourIndex = input[i].Index,
                pointCount = input[i].Points.Count,
                fitted = i < rectangles.Count,
                rectangle = i < rectangles.Count
                    ? new { x = rectangles[i].X, y = rectangles[i].Y, width = rectangles[i].Width, height = rectangles[i].Height, angleDeg = rectangles[i].AngleDeg }
                    : null,
                algorithm,
                mode,
                requestedMaxPoints,
                minRequiredPoints = minimumFitPoints,
                maxClosureDistance,
                clipEndPoints,
                iterations = fitIterations,
                clippingFactor
            }).ToArray()));
        outputs["requestedIndex"] = VisionValue.Integer(index);
        outputs["selectedIndex"] = VisionValue.Integer(selectedIndex);
        outputs["requestedContourId"] = VisionValue.Integer(contourId);
        outputs["selectedContourId"] = VisionValue.Integer(selectedIndex >= 0 && selectedIndex < input.Count ? input[selectedIndex].Index : -1);
        outputs["requestedMaxPoints"] = VisionValue.Integer(requestedMaxPoints);
        outputs["minRequiredPoints"] = VisionValue.Integer(minimumFitPoints);
        outputs["inputContourCount"] = VisionValue.Integer(input.Count);
        outputs["usableContourCount"] = VisionValue.Integer(usableContourCount);

        var edgeCoverage = new Dictionary<string, double> { ["left"] = 0, ["right"] = 0, ["top"] = 0, ["bottom"] = 0 };
        var edgeSupport = new Dictionary<string, int> { ["left"] = 0, ["right"] = 0, ["top"] = 0, ["bottom"] = 0 };
        var minimumCoverage = 0d;
        var residualRms = 0d;
        var residualMax = 0d;
        var inlierRatio = 0d;
        var evaluatedPointCount = 0;
        var usableForDimension = false;
        var contourArea = 0d;
        var rectangularity = 0d;
        var rectangularityPassed = minRectangularity <= 0;
        var isRectangleLike = false;
        var edgeGeometryValid = false;
        var edgeParallelismErrorDeg = 0d;
        var edgePerpendicularityErrorDeg = 0d;
        var edgeDirectionsJson = "[]";
        var underCoveredEdges = new List<string>();
        var missingCornerCount = 0;
        var missingCornersJson = "[]";
        var partialOcclusion = false;
        VisionPoint2D[] corners = [];
        if (selectedIndex >= 0 && selectedIndex < rectangles.Count && selectedIndex < input.Count)
        {
            var rectangle = rectangles[selectedIndex];
            var points = input[selectedIndex].Points;
            var angle = rectangle.AngleDeg * Math.PI / 180;
            var cos = Math.Cos(angle); var sin = Math.Sin(angle);
            var halfWidth = rectangle.Width / 2; var halfHeight = rectangle.Height / 2;
            VisionPoint2D LocalToImage(double lx, double ly) =>
                new(rectangle.X + cos * lx - sin * ly, rectangle.Y + sin * lx + cos * ly);
            corners =
            [
                LocalToImage(-halfWidth, -halfHeight), LocalToImage(halfWidth, -halfHeight),
                LocalToImage(halfWidth, halfHeight), LocalToImage(-halfWidth, halfHeight)
            ];
            var coverageAlong = new Dictionary<string, List<double>>
            {
                ["left"] = [], ["right"] = [], ["top"] = [], ["bottom"] = []
            };
            var edgePoints = new Dictionary<string, List<(double X, double Y)>>
            {
                ["left"] = [], ["right"] = [], ["top"] = [], ["bottom"] = []
            };
            var assigned = new Dictionary<string, int> { ["left"] = 0, ["right"] = 0, ["top"] = 0, ["bottom"] = 0 };
            var sumSquares = 0d; var inliers = 0;
            var areaSum = 0d;
            for (var i = 0; i < points.Count; i++)
            {
                var next = points[(i + 1) % points.Count];
                areaSum += points[i].X * next.Y - next.X * points[i].Y;
            }
            contourArea = Math.Abs(areaSum) / 2;
            foreach (var point in points)
            {
                var dx = point.X - rectangle.X; var dy = point.Y - rectangle.Y;
                var localX = cos * dx + sin * dy;
                var localY = -sin * dx + cos * dy;
                var toLeft = Math.Abs(localX + halfWidth); var toRight = Math.Abs(localX - halfWidth);
                var toTop = Math.Abs(localY + halfHeight); var toBottom = Math.Abs(localY - halfHeight);
                var residual = Math.Min(Math.Min(toLeft, toRight), Math.Min(toTop, toBottom));
                var edge = residual == toLeft ? "left" : residual == toRight ? "right" : residual == toTop ? "top" : "bottom";
                var along = edge is "left" or "right" ? localY : localX;
                coverageAlong[edge].Add(along);
                edgePoints[edge].Add((localX, localY));
                assigned[edge]++;
                sumSquares += residual * residual;
                residualMax = Math.Max(residualMax, residual);
                if (residual <= residualTolerance + 1e-9) inliers++;
            }
            evaluatedPointCount = points.Count;
            foreach (var edge in edgeCoverage.Keys.ToArray())
            {
                var extent = edge is "left" or "right" ? rectangle.Height : rectangle.Width;
                var along = coverageAlong[edge];
                if (assigned[edge] == 0 || extent <= 1e-12) { edgeCoverage[edge] = 0; continue; }
                // 5%..95% 分位跨度：单个离群点贴边不能把覆盖率从 0.6 虚增到 1.0。
                along.Sort();
                var low = along[Math.Min(along.Count - 1, (int)Math.Floor((along.Count - 1) * 0.05))];
                var high = along[Math.Min(along.Count - 1, (int)Math.Ceiling((along.Count - 1) * 0.95))];
                edgeCoverage[edge] = Math.Clamp((high - low) / extent, 0, 1);
            }
            minimumCoverage = edgeCoverage.Values.Min();
            foreach (var pair in assigned) edgeSupport[pair.Key] = pair.Value;
            residualRms = points.Count > 0 ? Math.Sqrt(sumSquares / points.Count) : 0;
            inlierRatio = points.Count > 0 ? inliers / (double)points.Count : 0;
            var rectangleArea = rectangle.Width * rectangle.Height;
            rectangularity = rectangleArea > 1e-12 ? Math.Clamp(contourArea / rectangleArea, 0, 1) : 0;
            rectangularityPassed = minRectangularity <= 0 || rectangularity + 1e-9 >= minRectangularity;

            var edgeOrder = new[] { "top", "right", "bottom", "left" };
            var edgeAngles = new Dictionary<string, double?>(StringComparer.Ordinal);
            var edgeDirectionEntries = new List<Dictionary<string, object?>>();
            foreach (var edge in edgeOrder)
            {
                var sample = edgePoints[edge];
                var fitted = FitEdgeDirectionDeg(sample);
                edgeAngles[edge] = fitted;
                var expected = edge is "top" or "bottom" ? 0d : 90d;
                var deviation = fitted is { } fittedAngle ? AxisDeviationDeg(fittedAngle, expected) : 0d;
                edgeDirectionEntries.Add(new Dictionary<string, object?>
                {
                    ["edge"] = edge,
                    ["pointCount"] = sample.Count,
                    ["valid"] = fitted.HasValue,
                    ["angleDeg"] = fitted is { } angleValue ? Math.Round(angleValue, 6) : null,
                    ["deviationDeg"] = fitted.HasValue ? Math.Round(deviation, 6) : null
                });
            }
            edgeGeometryValid = edgeOrder.All(edge => edgeAngles[edge].HasValue);
            double? parallelError = null;
            if (edgeAngles["top"] is { } topAngle && edgeAngles["bottom"] is { } bottomAngle)
                parallelError = AcuteAxisDifferenceDeg(topAngle, bottomAngle);
            if (edgeAngles["left"] is { } leftAngle && edgeAngles["right"] is { } rightAngle)
            {
                var difference = AcuteAxisDifferenceDeg(leftAngle, rightAngle);
                parallelError = parallelError is { } existingParallel ? Math.Max(existingParallel, difference) : difference;
            }
            edgeParallelismErrorDeg = parallelError ?? 0d;
            double? perpendicularError = null;
            foreach (var (firstEdge, secondEdge) in new[] { ("top", "left"), ("top", "right"), ("bottom", "left"), ("bottom", "right") })
            {
                if (edgeAngles[firstEdge] is not { } firstAngle || edgeAngles[secondEdge] is not { } secondAngle) continue;
                var difference = Math.Abs(90d - AcuteAxisDifferenceDeg(firstAngle, secondAngle));
                perpendicularError = perpendicularError is { } existingPerp ? Math.Max(existingPerp, difference) : difference;
            }
            edgePerpendicularityErrorDeg = perpendicularError ?? 0d;
            edgeDirectionsJson = AdvancedJl.Json(edgeDirectionEntries);

            var coverageThreshold = minEdgeCoverage > 0 ? minEdgeCoverage : 0.5;
            underCoveredEdges = edgeOrder.Where(edge => edgeCoverage[edge] < coverageThreshold - 1e-9).ToList();
            partialOcclusion = underCoveredEdges.Count > 0;
            var underSet = new HashSet<string>(underCoveredEdges, StringComparer.Ordinal);
            var cornerEdges = new[] { ("top", "left"), ("top", "right"), ("right", "bottom"), ("bottom", "left") };
            var missingCorners = new List<Dictionary<string, object?>>();
            for (var cornerIndex = 0; cornerIndex < cornerEdges.Length; cornerIndex++)
            {
                var (firstEdge, secondEdge) = cornerEdges[cornerIndex];
                if (!underSet.Contains(firstEdge) || !underSet.Contains(secondEdge)) continue;
                missingCorners.Add(new Dictionary<string, object?>
                {
                    ["corner"] = cornerIndex,
                    ["x"] = corners.Length > cornerIndex ? Math.Round(corners[cornerIndex].X, 6) : 0,
                    ["y"] = corners.Length > cornerIndex ? Math.Round(corners[cornerIndex].Y, 6) : 0
                });
            }
            missingCornerCount = missingCorners.Count;
            missingCornersJson = AdvancedJl.Json(missingCorners);
            usableForDimension = minimumCoverage >= minEdgeCoverage - 1e-9 && inlierRatio >= minInlierRatio - 1e-9 && rectangularityPassed;
            isRectangleLike = usableForDimension;
        }

        outputs["edgeCoverageJson"] = VisionValue.String(AdvancedJl.Json(edgeCoverage));
        outputs["edgeSupportJson"] = VisionValue.String(AdvancedJl.Json(edgeSupport));
        outputs["edgeCoverageRule"] = VisionValue.String("support-count + 5%..95% projected span");
        outputs["minEdgeCoverage"] = VisionValue.Double(minimumCoverage);
        outputs["residualRms"] = VisionValue.Double(residualRms);
        outputs["residualMax"] = VisionValue.Double(residualMax);
        outputs["inlierRatio"] = VisionValue.Double(inlierRatio);
        outputs["residualTolerancePx"] = VisionValue.Double(residualTolerance);
        outputs["evaluatedPointCount"] = VisionValue.Integer(evaluatedPointCount);
        outputs["usableForDimension"] = VisionValue.Boolean(usableForDimension);
        outputs["isRectangleLike"] = VisionValue.Boolean(isRectangleLike);
        outputs["rectangularity"] = VisionValue.Double(rectangularity);
        outputs["rectangularityPassed"] = VisionValue.Boolean(rectangularityPassed);
        outputs["minRectangularity"] = VisionValue.Double(minRectangularity);
        outputs["mode"] = VisionValue.String(mode);
        outputs["fitMethod"] = VisionValue.String(mode == "minAreaRect" ? "minAreaRect" : algorithm);
        outputs["robustFitApplied"] = VisionValue.Boolean(mode == "edgeFit" && algorithm is "tukey" or "huber");
        outputs["edgeGeometryValid"] = VisionValue.Boolean(edgeGeometryValid);
        outputs["edgeParallelismErrorDeg"] = VisionValue.Double(edgeParallelismErrorDeg);
        outputs["edgePerpendicularityErrorDeg"] = VisionValue.Double(edgePerpendicularityErrorDeg);
        outputs["edgeDirectionsJson"] = VisionValue.String(edgeDirectionsJson);
        outputs["underCoveredEdgesJson"] = VisionValue.String(AdvancedJl.Json(underCoveredEdges));
        outputs["missingCornerCount"] = VisionValue.Integer(missingCornerCount);
        outputs["missingCornersJson"] = VisionValue.String(missingCornersJson);
        outputs["partialOcclusion"] = VisionValue.Boolean(partialOcclusion);
        outputs["nativeRectangleCount"] = VisionValue.Integer(rectangles.Count);
        outputs["partialOutput"] = VisionValue.Boolean(partialOutput);
        outputs["bindingPolicy"] = VisionValue.String("list-position-only-when-native-count-equals-input");
        if (partialOutput) outputs["bindingReason"] = VisionValue.String("native-partial-output-unbound");
        if (selectedIndex >= 0 && selectedIndex < rectangles.Count)
        {
            var rectangle = rectangles[selectedIndex];
            var rectangleLength = Math.Max(rectangle.Width, rectangle.Height);
            var rectangleBreadth = Math.Min(rectangle.Width, rectangle.Height);
            var longSideAngle = NormalizeAngle180(rectangle.Height > rectangle.Width
                ? rectangle.AngleDeg + 90 : rectangle.AngleDeg);
            outputs["rectangle"] = VisionValue.Rectangle(rectangle);
            outputs["center"] = VisionValue.Point(new(rectangle.X, rectangle.Y));
            outputs["pose"] = VisionValue.Pose(new(rectangle.X, rectangle.Y, rectangle.AngleDeg));
            outputs["centerX"] = VisionValue.Double(rectangle.X);
            outputs["centerY"] = VisionValue.Double(rectangle.Y);
            outputs["width"] = VisionValue.Double(rectangle.Width);
            outputs["height"] = VisionValue.Double(rectangle.Height);
            outputs["length"] = VisionValue.Double(rectangleLength);
            outputs["breadth"] = VisionValue.Double(rectangleBreadth);
            outputs["aspectRatio"] = VisionValue.Double(rectangleBreadth > 1e-12 ? rectangleLength / rectangleBreadth : 0);
            outputs["angle"] = VisionValue.Double(longSideAngle);
            outputs["angleMod180"] = VisionValue.Double(longSideAngle);
            outputs["angleDirection"] = VisionValue.String("image-y-down; rectangle local +X rotated from image +X toward +Y (clockwise on screen); long-side angle normalized to [0,180)");
            if (corners.Length == 4)
            {
                outputs["corners"] = VisionValue.PointList(corners);
                outputs["cornerOrder"] = VisionValue.String("clockwise-in-image-coords from local (-w/2,-h/2): 0 top-left, 1 top-right, 2 bottom-right, 3 bottom-left");
                outputs["cornersJson"] = VisionValue.String(AdvancedJl.Json(
                    corners.Select((point, index) => new { index, x = Math.Round(point.X, 6), y = Math.Round(point.Y, 6) }).ToArray()));
            }
        }
        return ValueTask.FromResult(AdvancedJl.Result(node, mode == "minAreaRect" ? "minAreaRectangle" : "fitRectangle2ContourXld", outputs));
    }

    private static double NormalizeAngle180(double angle)
    {
        var value = angle % 180;
        if (value < 0) value += 180;
        return value;
    }

    private static double? FitEdgeDirectionDeg(List<(double X, double Y)> points)
    {
        if (points.Count < 2) return null;
        var meanX = 0d; var meanY = 0d;
        foreach (var point in points) { meanX += point.X; meanY += point.Y; }
        meanX /= points.Count; meanY /= points.Count;
        double sxx = 0, syy = 0, sxy = 0;
        foreach (var point in points)
        {
            var dx = point.X - meanX; var dy = point.Y - meanY;
            sxx += dx * dx; syy += dy * dy; sxy += dx * dy;
        }
        if (sxx + syy < 1e-12) return null;
        var angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy) * 180 / Math.PI;
        return NormalizeAngle180(angle);
    }

    private static double AxisDeviationDeg(double angleDeg, double expectedDeg)
    {
        var difference = angleDeg - expectedDeg;
        difference %= 180;
        if (difference > 90) difference -= 180;
        if (difference <= -90) difference += 180;
        return Math.Abs(difference);
    }

    private static double AcuteAxisDifferenceDeg(double firstDeg, double secondDeg)
    {
        var difference = Math.Abs(AxisDeviationDeg(firstDeg, secondDeg));
        return Math.Min(difference, 90);
    }

    /// <summary>
    /// 纯托管最小外接矩形（凸包 + 旋转卡尺枚举凸包边方向，O(h²)），不依赖 JLVision/OpenCV 原生可用性。
    /// 输出 Width 为长边、Height 为短边、AngleDeg 为长边方向（图像 y 向下，[0,180)）。
    /// </summary>
    private static VisionRectangle2D? MinAreaRectangle(IReadOnlyList<VisionPoint2D> source)
    {
        var points = source.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y))
            .Select(p => (X: p.X, Y: p.Y)).Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (points.Length == 0) return null;
        if (points.Length == 1)
            return new VisionRectangle2D(points[0].X, points[0].Y, 0, 0, 0);
        double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<(double X, double Y)>();
        foreach (var point in points)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }
        var lowerCount = hull.Count + 1;
        for (var i = points.Length - 2; i >= 0; i--)
        {
            while (hull.Count >= lowerCount && Cross(hull[^2], hull[^1], points[i]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(points[i]);
        }
        hull.RemoveAt(hull.Count - 1);
        if (hull.Count == 1)
            return new VisionRectangle2D(hull[0].X, hull[0].Y, 0, 0, 0);
        if (hull.Count == 2)
        {
            var dx = hull[1].X - hull[0].X; var dy = hull[1].Y - hull[0].Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            var angle = NormalizeAngle180(Math.Atan2(dy, dx) * 180 / Math.PI);
            return new VisionRectangle2D((hull[0].X + hull[1].X) / 2, (hull[0].Y + hull[1].Y) / 2, length, 0, angle);
        }
        var bestArea = double.PositiveInfinity;
        var bestCenter = new VisionPoint2D(hull[0].X, hull[0].Y);
        var bestWidth = 0d; var bestHeight = 0d; var bestAngle = 0d;
        for (var edgeIndex = 0; edgeIndex < hull.Count; edgeIndex++)
        {
            var a = hull[edgeIndex]; var b = hull[(edgeIndex + 1) % hull.Count];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var edgeLength = Math.Sqrt(dx * dx + dy * dy);
            if (edgeLength < 1e-12) continue;
            var ux = dx / edgeLength; var uy = dy / edgeLength;
            var vx = -uy; var vy = ux;
            double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
            double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
            foreach (var point in hull)
            {
                var pu = point.X * ux + point.Y * uy;
                var pv = point.X * vx + point.Y * vy;
                if (pu < minU) minU = pu;
                if (pu > maxU) maxU = pu;
                if (pv < minV) minV = pv;
                if (pv > maxV) maxV = pv;
            }
            var width = maxU - minU; var height = maxV - minV;
            var area = width * height;
            if (area >= bestArea) continue;
            bestArea = area;
            var midU = (minU + maxU) / 2; var midV = (minV + maxV) / 2;
            bestCenter = new VisionPoint2D(ux * midU + vx * midV, uy * midU + vy * midV);
            var baseAngle = Math.Atan2(uy, ux) * 180 / Math.PI;
            if (width >= height) { bestWidth = width; bestHeight = height; bestAngle = NormalizeAngle180(baseAngle); }
            else { bestWidth = height; bestHeight = width; bestAngle = NormalizeAngle180(baseAngle + 90); }
        }
        return new VisionRectangle2D(bestCenter.X, bestCenter.Y, bestWidth, bestHeight, bestAngle);
    }
}
