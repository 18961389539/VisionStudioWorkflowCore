using VisionStudio.Engine.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 5B-4 · measure.fitEllipse：对轮廓做椭圆拟合（OpenCV FitEllipse），
/// 按面积/索引选中轮廓；输出旋转矩形（中心/长宽/角度）与位姿。
/// 点数不足 5 或退化（共线）时明确报错——这是参数/数据错误，不是"未找到"。
/// </summary>
public sealed class FitEllipseNode : IVisionNodeExecutor
{
    public string Type => "measure.fitEllipse";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var contours = context.Require<IReadOnlyList<VisionContour>>("contours");
        if (contours.Count == 0)
            throw new InvalidOperationException("Ellipse fitting requires at least one contour; the input list is empty.");

        var selectBy = node.GetString("selectBy", "largest").Trim().ToLowerInvariant();
        var index = node.GetInt("index", 0);
        var maxRms = node.GetDouble("maxRmsError", 0);
        if (!double.IsFinite(maxRms) || maxRms is < 0 or > 100000)
            throw new InvalidOperationException("measure.fitEllipse maxRmsError must be finite within 0..100000 (0 disables the gate).");
        var maxRadial = node.GetDouble("maxRadialError", 0);
        if (!double.IsFinite(maxRadial) || maxRadial is < 0 or > 100000)
            throw new InvalidOperationException("measure.fitEllipse maxRadialError must be finite within 0..100000 (0 disables the gate).");
        var minAngleCoverage = node.GetDouble("minAngleCoverageDeg", 0);
        if (!double.IsFinite(minAngleCoverage) || minAngleCoverage is < 0 or > 359)
            throw new InvalidOperationException("measure.fitEllipse minAngleCoverageDeg must be within 0..359 (0 disables).");
        var maxEccentricity = node.GetDouble("maxEccentricity", 0);
        if (!double.IsFinite(maxEccentricity) || maxEccentricity is < 0 or > 1)
            throw new InvalidOperationException("measure.fitEllipse maxEccentricity must be within 0..1 (0 disables).");
        var robustFit = node.GetBool("robustFit", false);
        var minInlierRatio = node.GetDouble("minInlierRatio", 0.5);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is <= 0 or > 1)
            throw new InvalidOperationException("measure.fitEllipse minInlierRatio must be within (0,1].");
        if (selectBy is not ("largest" or "smallest" or "first" or "last" or "index"))
            throw new InvalidOperationException("measure.fitEllipse selectBy must be largest, smallest, first, last or index.");
        if (selectBy == "index" && (index < 0 || index >= contours.Count))
            throw new InvalidOperationException($"measure.fitEllipse index {index} is out of range for {contours.Count} contour(s).");
        var selectedIndex = selectBy switch
        {
            "smallest" => IndexOfExtreme(contours, x => x.Area, ascending: true),
            "first" => 0,
            "last" => contours.Count - 1,
            "index" => index,
            _ => IndexOfExtreme(contours, x => x.Area, ascending: false)
        };
        var contour = contours[selectedIndex];
        if (contour.Points.Count < 5)
            throw new InvalidOperationException(
                $"Ellipse fitting needs at least 5 contour points; selected contour #{selectedIndex} has {contour.Points.Count}.");

        var normalized = Fit(contour.Points, selectedIndex);
        var sourcePointCount = contour.Points.Count;
        var rejectedPointIndices = new List<int>();
        if (robustFit)
        {
            // 迭代 MAD 剔除：邻边点和毛刺会把最小二乘椭圆拉成"平均形状"，先稳健化再最终拟合。
            var working = contour.Points.Select((point, index) => (Point: point, Index: index)).ToList();
            for (var iteration = 0; iteration < 3 && working.Count >= 5; iteration++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = Fit(working.Select(item => item.Point).ToArray(), selectedIndex);
                var distances = working.Select(item => ExactEllipseDistance(item.Point, candidate)).ToArray();
                var median = Median(distances);
                var mad = Median(distances.Select(value => Math.Abs(value - median)).ToArray());
                var limit = Math.Max(1e-6, 3 * 1.4826 * mad);
                var inliers = working.Where((item, index) => Math.Abs(distances[index] - median) <= limit).ToList();
                if (inliers.Count == working.Count) break;
                foreach (var removed in working.Where(item => !inliers.Contains(item))) rejectedPointIndices.Add(removed.Index);
                working = inliers;
            }
            if (working.Count < 5)
                throw new InvalidOperationException($"measure.fitEllipse robust fit left fewer than 5 inliers for contour #{selectedIndex}; rejected={rejectedPointIndices.Count}.");
            var inlierRatio = working.Count / (double)sourcePointCount;
            if (inlierRatio + 1e-9 < minInlierRatio)
                throw new InvalidOperationException($"measure.fitEllipse robust fit inlier ratio {inlierRatio:0.###} is below minInlierRatio={minInlierRatio:0.###} (contour #{selectedIndex}).");
            normalized = Fit(working.Select(item => item.Point).ToArray(), selectedIndex);
        }

        var (center, width, height, angle) = normalized;
        var rectangle = new VisionRectangle2D(center.X, center.Y, width, height, angle);

        var overlays = new[]
        {
            new VisionOverlay("fit-ellipse-rect", VisionOverlayType.Rectangle,
                Label: $"{width:0.#}x{height:0.#}@{angle:0.#}deg",
                X: rectangle.X, Y: rectangle.Y, Width: width, Height: height, AngleDeg: angle,
                Stroke: "#722ed1", StrokeWidth: 2)
        };

        var axisRatio = width / height;
        var semiMajor = width / 2;
        var semiMinor = height / 2;
        // 真实最近椭圆距离（主轴坐标系 Newton 迭代），不再用 (r-1)|p-c| 近似；
        // 高椭圆比/短弧时近似值会系统性放大，导致 maxRadialError 门限失效。
        var residuals = new double[contour.Points.Count];
        var sumSquares = 0d;
        var maxRadialError = 0d;
        var radians = angle * Math.PI / 180;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var localAngles = new double[contour.Points.Count];
        for (var i = 0; i < contour.Points.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dx = contour.Points[i].X - center.X;
            var dy = contour.Points[i].Y - center.Y;
            var localX = dx * cos + dy * sin;
            var localY = -dx * sin + dy * cos;
            localAngles[i] = Math.Atan2(localY, localX) * 180 / Math.PI;
            var residual = NearestEllipseDistance(localX, localY, Math.Max(semiMajor, 1e-9), Math.Max(semiMinor, 1e-9));
            residuals[i] = residual;
            sumSquares += residual * residual;
            if (residual > maxRadialError) maxRadialError = residual;
        }
        var rmsError = Math.Sqrt(sumSquares / residuals.Length);
        var angleCoverageDeg = AngularCoverage(localAngles);
        var eccentricity = Math.Sqrt(Math.Max(0, 1 - (semiMinor * semiMinor) / Math.Max(1e-18, semiMajor * semiMajor)));
        var rmsPassed = maxRms <= 0 || rmsError <= maxRms;
        var radialPassed = maxRadial <= 0 || maxRadialError <= maxRadial;
        var coveragePassed = minAngleCoverage <= 0 || angleCoverageDeg + 1e-9 >= minAngleCoverage;
        var eccentricityPassed = maxEccentricity <= 0 || eccentricity <= maxEccentricity + 1e-9;
        var gatesEnabled = maxRms > 0 || maxRadial > 0 || minAngleCoverage > 0 || maxEccentricity > 0;
        var found = rmsPassed && radialPassed && coveragePassed && eccentricityPassed;
        var reason = !rmsPassed ? "rms-exceeded"
            : !radialPassed ? "radial-error-exceeded"
            : !coveragePassed ? "angle-coverage-insufficient"
            : !eccentricityPassed ? "eccentricity-exceeded" : "ok";
        var evaluationState = !gatesEnabled ? "not-evaluated" : found ? "pass" : "fail";
        // 长轴方向无极性：反向点序只会让 angle 相差 180°，angleMod180 保持稳定。
        var angleMod180 = VisionTransform2D.NormalizeAngleDeg(angle) % 180;
        if (angleMod180 < 0) angleMod180 += 180;

        var diag = CoordinateValidation.Diagnostics(Type,
            ("selectedIndex", selectedIndex), ("candidateCount", contours.Count), ("selectBy", selectBy), ("selectionMetric", "contour-area"),
            ("pointCount", contour.Points.Count),
            ("width", width), ("height", height), ("angleDeg", angle), ("angleMod180", angleMod180), ("axisRatio", axisRatio),
            ("rmsError", rmsError), ("maxRadialError", maxRadialError),
            ("residualDefinition", "newton-nearest-ellipse-distance"),
            ("maxRmsError", maxRms), ("maxRadialErrorLimit", maxRadial),
            ("angleCoverageDeg", angleCoverageDeg), ("minAngleCoverageDeg", minAngleCoverage), ("coveragePassed", coveragePassed),
            ("eccentricity", eccentricity), ("maxEccentricity", maxEccentricity), ("eccentricityPassed", eccentricityPassed),
            ("robustFit", robustFit), ("sourcePointCount", sourcePointCount),
            ("rejectedPointCount", rejectedPointIndices.Count),
            ("rejectedPointIndicesJson", System.Text.Json.JsonSerializer.Serialize(rejectedPointIndices)),
            ("gatesEnabled", gatesEnabled), ("found", found), ("reason", reason), ("evaluationState", evaluationState),
            ("count", contours.Count));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["contours"] = VisionValue.Contours(contours),
                ["rectangle"] = VisionValue.Rectangle(rectangle),
                ["center"] = VisionValue.Point(center),
                ["pose"] = VisionValue.Pose(new VisionPose2D(center.X, center.Y, angle)),
                ["width"] = VisionValue.Double(width),
                ["height"] = VisionValue.Double(height),
                ["angle"] = VisionValue.Double(angle),
                ["angleMod180"] = VisionValue.Double(angleMod180),
                ["semiMajor"] = VisionValue.Double(semiMajor),
                ["semiMinor"] = VisionValue.Double(semiMinor),
                ["axisPolarityKnown"] = VisionValue.Boolean(false),
                ["axisRatio"] = VisionValue.Double(axisRatio),
                ["rmsError"] = VisionValue.Double(rmsError),
                ["maxRadialError"] = VisionValue.Double(maxRadialError),
                ["angleCoverageDeg"] = VisionValue.Double(angleCoverageDeg),
                ["eccentricity"] = VisionValue.Double(eccentricity),
                ["coveragePassed"] = VisionValue.Boolean(coveragePassed),
                ["eccentricityPassed"] = VisionValue.Boolean(eccentricityPassed),
                ["rejectedPointCount"] = VisionValue.Integer(rejectedPointIndices.Count),
                ["rejectedPointIndicesJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(rejectedPointIndices)),
                ["selectedIndex"] = VisionValue.Integer(selectedIndex),
                ["candidateCount"] = VisionValue.Integer(contours.Count),
                ["selectionMetric"] = VisionValue.String("contour-area"),
                ["found"] = VisionValue.Boolean(found),
                ["reason"] = VisionValue.String(reason),
                ["evaluationState"] = VisionValue.String(evaluationState),
                ["count"] = VisionValue.Integer(contours.Count),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["selectedIndex"] = selectedIndex,
                ["selectBy"] = selectBy,
                ["selectionMetric"] = "contour-area",
                ["candidateCount"] = contours.Count,
                ["center"] = $"{center.X:0.###},{center.Y:0.###}",
                ["width"] = Math.Round(width, 3),
                ["height"] = Math.Round(height, 3),
                ["angleDeg"] = Math.Round(angle, 3),
                ["angleMod180"] = Math.Round(angleMod180, 3),
                ["axisRatio"] = Math.Round(axisRatio, 4),
                ["rmsError"] = Math.Round(rmsError, 4),
                ["maxRadialError"] = Math.Round(maxRadialError, 4),
                ["angleCoverageDeg"] = Math.Round(angleCoverageDeg, 3),
                ["eccentricity"] = Math.Round(eccentricity, 5),
                ["rejectedPointCount"] = rejectedPointIndices.Count,
                ["residualDefinition"] = "newton-nearest-ellipse-distance",
                ["found"] = found, ["reason"] = reason, ["evaluationState"] = evaluationState,
                ["pointCount"] = contour.Points.Count,
                ["diagnostics"] = diag
            },
            overlays));
    }

    private static int IndexOfExtreme(IReadOnlyList<VisionContour> contours, Func<VisionContour, double> key, bool ascending)
    {
        var best = 0;
        for (var i = 1; i < contours.Count; i++)
        {
            var compare = key(contours[i]).CompareTo(key(contours[best]));
            if (ascending ? compare < 0 : compare > 0) best = i;
        }
        return best;
    }

    private static (VisionPoint2D Center, double Width, double Height, double Angle) Fit(IReadOnlyList<VisionPoint2D> source, int selectedIndex)
    {
        var points = source.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
        RotatedRect ellipse;
        try { ellipse = JLVisionOperators.FitEllipse(points); }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Ellipse fit is degenerate for contour #{selectedIndex} (points may be collinear): {ex.Message}");
        }
        if (!double.IsFinite(ellipse.Center.X) || !double.IsFinite(ellipse.Center.Y) ||
            !double.IsFinite(ellipse.Size.Width) || !double.IsFinite(ellipse.Size.Height) ||
            ellipse.Size.Width <= 0 || ellipse.Size.Height <= 0)
            throw new InvalidOperationException("Ellipse fit produced an invalid rectangle.");
        double width = ellipse.Size.Width; double height = ellipse.Size.Height; double angle = ellipse.Angle;
        if (width < height) { (width, height) = (height, width); angle += 90; }
        return (new VisionPoint2D(ellipse.Center.X, ellipse.Center.Y), width, height, VisionTransform2D.NormalizeAngleDeg(angle));
    }

    private static double ExactEllipseDistance(VisionPoint2D point, (VisionPoint2D Center, double Width, double Height, double Angle) ellipse)
    {
        var radians = ellipse.Angle * Math.PI / 180;
        var dx = point.X - ellipse.Center.X; var dy = point.Y - ellipse.Center.Y;
        var localX = dx * Math.Cos(radians) + dy * Math.Sin(radians);
        var localY = -dx * Math.Sin(radians) + dy * Math.Cos(radians);
        return NearestEllipseDistance(localX, localY, Math.Max(ellipse.Width / 2, 1e-9), Math.Max(ellipse.Height / 2, 1e-9));
    }

    /// <summary>主轴坐标系下的最近椭圆距离：对 θ 求最近点的 Newton 迭代，10 次内收敛。</summary>
    private static double NearestEllipseDistance(double x, double y, double semiMajor, double semiMinor)
    {
        var theta = Math.Atan2(y / semiMinor, x / semiMajor);
        for (var iteration = 0; iteration < 12; iteration++)
        {
            var cos = Math.Cos(theta); var sin = Math.Sin(theta);
            var ex = semiMajor * cos - x; var ey = semiMinor * sin - y;
            var f = ex * -semiMajor * sin + ey * semiMinor * cos;
            var derivative = semiMajor * semiMajor * sin * sin + semiMinor * semiMinor * cos * cos
                + ex * -semiMajor * cos + ey * -semiMinor * sin;
            if (Math.Abs(derivative) < 1e-15) break;
            var next = theta - f / derivative;
            if (!double.IsFinite(next)) break;
            if (Math.Abs(next - theta) < 1e-12) { theta = next; break; }
            theta = next;
        }
        var nearestX = semiMajor * Math.Cos(theta) - x;
        var nearestY = semiMinor * Math.Sin(theta) - y;
        return Math.Sqrt(nearestX * nearestX + nearestY * nearestY);
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        return copy.Length % 2 == 1 ? copy[copy.Length / 2] : (copy[copy.Length / 2 - 1] + copy[copy.Length / 2]) / 2;
    }

    private static double AngularCoverage(double[] angles)
    {
        if (angles.Length < 2) return 0;
        var sorted = angles.OrderBy(value => value).ToArray();
        var largestGap = sorted[0] + 360 - sorted[^1];
        for (var index = 1; index < sorted.Length; index++)
            largestGap = Math.Max(largestGap, sorted[index] - sorted[index - 1]);
        return Math.Max(0, 360 - largestGap);
    }
}
