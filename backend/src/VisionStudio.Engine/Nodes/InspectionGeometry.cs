using System.Diagnostics;
using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed partial class InspectionRun
{
    private VisionPoint2D[] Points(string port)
    {
        var list = context.Require<IReadOnlyList<VisionPoint2D>>(port);
        if (list.Count is < 2 or > 16384 || list.Any(q => !(Math.Abs(q.X) <= 1e6 && Math.Abs(q.Y) <= 1e6)))
            throw new ArgumentException($"Expected 2..16384 finite image points on {port}.");
        return list.ToArray();
    }

    private static JlXLDCont Contour(VisionPoint2D[] points)
    {
        using var y = new JlTuple(points.Select(q => q.Y).ToArray());
        using var x = new JlTuple(points.Select(q => q.X).ToArray());
        return new JlXLDCont(y, x);
    }

    internal void Distance(NodeDefinition node)
    {
        var reference = Points("reference");
        var points = Points("points");
        var limit = p["maxDistance"];
        var tolerance = p["tolerance"];
        if (tolerance >= limit) throw new ArgumentException("Tolerance must be below maxDistance.");
        var direction = node.GetString("direction", "forward").Trim().ToLowerInvariant();
        if (direction is "atob" or "a-to-b" or "points-to-reference") direction = "forward";
        else if (direction is "btoa" or "b-to-a" or "reference-to-points") direction = "reverse";
        else if (direction is "symmetric" or "both") direction = "bidirectional";
        if (direction is not ("forward" or "reverse" or "bidirectional"))
            throw new ArgumentException("direction must be forward, reverse or bidirectional.");
        var distanceMetric = node.GetString("distanceMetric", "max").Trim().ToLowerInvariant();
        if (distanceMetric is not ("max" or "hausdorff" or "chamfer" or "percentile" or "mean"))
            throw new ArgumentException("distanceMetric must be max, hausdorff, chamfer, percentile or mean.");
        var normalizeBySpacing = node.GetBool("normalizeBySpacing", false);
        var autoOrient = node.GetBool("autoOrient", true);
        var robustPercentile = p["robustPercentile"];
        var maxMissingRatio = p["maxMissingRatio"];
        var maxExtraRatio = p["maxExtraRatio"];
        var extraPenaltyWeight = p["extraContourPenalty"];
        var timer = Stopwatch.StartNew();

        // 点间距自动归一化：用两条点列相邻点距的中位数作为尺度，使距离/容差/上限与采样密度解耦。
        var spacing = MedianSpacing(reference, points);
        var normalizationScale = normalizeBySpacing ? 1d / spacing : 1d;
        var rawLimit = normalizeBySpacing ? limit * spacing : limit;
        if (!double.IsFinite(rawLimit) || rawLimit <= 0) rawLimit = limit;

        // 轮廓方向自动判断：按有向面积判断绕向；方向相反时可选把待测点列反序对齐（不改变点集距离）。
        var (referenceOrientation, _) = Orientation(reference);
        var (pointsOrientation, _) = Orientation(points);
        var orientationMatched = string.Equals(referenceOrientation, pointsOrientation, StringComparison.Ordinal);
        var orientationCorrected = autoOrient
            && referenceOrientation != "unknown" && pointsOrientation != "unknown" && !orientationMatched;
        var workingPoints = orientationCorrected ? points.Reverse().ToArray() : points;

        // 双向距离：forward = 待测点→参考点，reverse = 参考点→待测点。
        var forwardWorkingRaw = ComputeDistances(workingPoints, reference, rawLimit);
        var reverseRaw = ComputeDistances(reference, workingPoints, rawLimit);
        var forwardWorking = ScaleDistances(forwardWorkingRaw, normalizationScale, limit);
        var reverse = ScaleDistances(reverseRaw, normalizationScale, limit);
        var forward = orientationCorrected ? forwardWorking.Reverse().ToArray() : forwardWorking;

        var forwardMean = forwardWorking.Average();
        var reverseMean = reverse.Average();
        var forwardMax = forwardWorking.Max();
        var reverseMax = reverse.Max();
        var forwardP95 = Percentile(forwardWorking, 95);
        var reverseP95 = Percentile(reverse, 95);
        var forwardP99 = Percentile(forwardWorking, 99);
        var reverseP99 = Percentile(reverse, 99);
        var forwardRobust = Percentile(forwardWorking, robustPercentile);
        var reverseRobust = Percentile(reverse, robustPercentile);
        var chamferDistance = (forwardMean + reverseMean) / 2d;
        var hausdorffDistance = Math.Max(forwardMax, reverseMax);
        var meanDistance = direction switch
        {
            "forward" => forwardMean,
            "reverse" => reverseMean,
            _ => chamferDistance
        };
        var maxDistanceOut = direction switch
        {
            "forward" => forwardMax,
            "reverse" => reverseMax,
            _ => hausdorffDistance
        };
        var p95Distance = direction switch
        {
            "forward" => forwardP95,
            "reverse" => reverseP95,
            _ => Math.Max(forwardP95, reverseP95)
        };
        var p99Distance = direction switch
        {
            "forward" => forwardP99,
            "reverse" => reverseP99,
            _ => Math.Max(forwardP99, reverseP99)
        };
        var robustDistance = direction switch
        {
            "forward" => forwardRobust,
            "reverse" => reverseRobust,
            _ => Math.Max(forwardRobust, reverseRobust)
        };
        var primaryDistance = distanceMetric switch
        {
            "max" => maxDistanceOut,
            "hausdorff" => hausdorffDistance,
            "chamfer" => chamferDistance,
            "percentile" => robustDistance,
            _ => meanDistance
        };

        // 缺口/局部遮挡：按 tolerance 判定缺失点（参考→待测超差）与额外点（待测→参考超差）。
        var extraPointCount = forwardWorking.Count(value => value > tolerance + 1e-9);
        var missingPointCount = reverse.Count(value => value > tolerance + 1e-9);
        var extraPointRatio = extraPointCount / (double)forwardWorking.Length;
        var missingPointRatio = missingPointCount / (double)reverse.Length;
        var extraContourPenalty = extraPointRatio * extraPenaltyWeight;
        var penalizedDistance = primaryDistance + extraContourPenalty;
        var passed = penalizedDistance <= tolerance + 1e-9
            && missingPointRatio <= maxMissingRatio + 1e-12
            && extraPointRatio <= maxExtraRatio + 1e-12;
        var reason = penalizedDistance > tolerance + 1e-9 ? "distance-exceeded"
            : missingPointRatio > maxMissingRatio + 1e-12 ? "missing-ratio-exceeded"
            : extraPointRatio > maxExtraRatio + 1e-12 ? "extra-ratio-exceeded"
            : "ok";

        // 最大偏差点与偏差方向：取双向中距离最大的点，回溯最近点并给出向量/角度/内外侧。
        var forwardIndex = ArgMax(forwardWorking);
        var reverseIndex = ArgMax(reverse);
        VisionPoint2D sourcePoint;
        VisionPoint2D matchedPoint;
        string deviationSource;
        if (forwardMax >= reverseMax)
        {
            sourcePoint = workingPoints[forwardIndex];
            deviationSource = "measured";
            matchedPoint = NearestPoint(sourcePoint, reference).Point;
        }
        else
        {
            sourcePoint = reference[reverseIndex];
            deviationSource = "reference";
            matchedPoint = NearestPoint(sourcePoint, workingPoints).Point;
        }
        var rawDx = sourcePoint.X - matchedPoint.X;
        var rawDy = sourcePoint.Y - matchedPoint.Y;
        var deviationDistance = Math.Sqrt(rawDx * rawDx + rawDy * rawDy) * normalizationScale;
        var deviationDx = rawDx * normalizationScale;
        var deviationDy = rawDy * normalizationScale;
        var deviationDirectionDeg = Math.Atan2(rawDy, rawDx) * 180d / Math.PI;
        var deviationSide = DeviationSide(sourcePoint, matchedPoint, reference);
        var unit = normalizeBySpacing ? "spacing" : "px";
        var backend = Native ? "jlvision" : "managed";
        var heatmap = BuildDistanceHeatmap(reference, workingPoints, forwardWorking, reverse, limit);
        timer.Stop();

        var diagnostics = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "contour-distance-field-v1",
            ["algorithmBackend"] = backend,
            ["direction"] = direction,
            ["distanceMetric"] = distanceMetric,
            ["unit"] = unit,
            ["normalizedBySpacing"] = normalizeBySpacing,
            ["pointSpacing"] = spacing,
            ["normalizationScale"] = normalizationScale,
            ["referencePointCount"] = reference.Length,
            ["measuredPointCount"] = points.Length,
            ["clipLimit"] = limit,
            ["tolerance"] = tolerance,
            ["chamferDistance"] = chamferDistance,
            ["hausdorffDistance"] = hausdorffDistance,
            ["meanDistance"] = meanDistance,
            ["p95Distance"] = p95Distance,
            ["p99Distance"] = p99Distance,
            ["maxDistance"] = maxDistanceOut,
            ["robustDistance"] = robustDistance,
            ["robustPercentile"] = robustPercentile,
            ["missingPointRatio"] = missingPointRatio,
            ["extraPointRatio"] = extraPointRatio,
            ["missingPointCount"] = missingPointCount,
            ["extraPointCount"] = extraPointCount,
            ["extraContourPenalty"] = extraContourPenalty,
            ["penalizedDistance"] = penalizedDistance,
            ["passed"] = passed,
            ["reason"] = reason,
            ["referenceOrientation"] = referenceOrientation,
            ["pointsOrientation"] = pointsOrientation,
            ["orientationMatched"] = orientationMatched,
            ["orientationCorrected"] = orientationCorrected,
            ["maxDeviationSource"] = deviationSource,
            ["maxDeviationDistance"] = deviationDistance,
            ["maxDeviationDirectionDeg"] = deviationDirectionDeg,
            ["maxDeviationSide"] = deviationSide,
            ["heatmapWidth"] = heatmap.Width,
            ["heatmapHeight"] = heatmap.Height,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds
        });

        Found(true);
        output["distances"] = VisionValue.NumberList(forward);
        output["reverseDistances"] = VisionValue.NumberList(reverse);
        output["meanDistance"] = VisionValue.Double(meanDistance);
        output["maxError"] = VisionValue.Double(forwardMax);
        output["passed"] = VisionValue.Boolean(passed);
        output["distance"] = VisionValue.Double(primaryDistance);
        output["penalizedDistance"] = VisionValue.Double(penalizedDistance);
        output["chamferDistance"] = VisionValue.Double(chamferDistance);
        output["hausdorffDistance"] = VisionValue.Double(hausdorffDistance);
        output["robustDistance"] = VisionValue.Double(robustDistance);
        output["p95Distance"] = VisionValue.Double(p95Distance);
        output["p99Distance"] = VisionValue.Double(p99Distance);
        output["maxDistance"] = VisionValue.Double(maxDistanceOut);
        output["forwardMeanDistance"] = VisionValue.Double(forwardMean);
        output["reverseMeanDistance"] = VisionValue.Double(reverseMean);
        output["forwardMaxDistance"] = VisionValue.Double(forwardMax);
        output["reverseMaxDistance"] = VisionValue.Double(reverseMax);
        output["forwardP95Distance"] = VisionValue.Double(forwardP95);
        output["reverseP95Distance"] = VisionValue.Double(reverseP95);
        output["forwardP99Distance"] = VisionValue.Double(forwardP99);
        output["reverseP99Distance"] = VisionValue.Double(reverseP99);
        output["forwardRobustDistance"] = VisionValue.Double(forwardRobust);
        output["reverseRobustDistance"] = VisionValue.Double(reverseRobust);
        output["missingPointRatio"] = VisionValue.Double(missingPointRatio);
        output["extraPointRatio"] = VisionValue.Double(extraPointRatio);
        output["pointSpacing"] = VisionValue.Double(spacing);
        output["normalizationScale"] = VisionValue.Double(normalizationScale);
        output["normalizedBySpacing"] = VisionValue.Boolean(normalizeBySpacing);
        output["unit"] = VisionValue.String(unit);
        output["direction"] = VisionValue.String(direction);
        output["distanceMetric"] = VisionValue.String(distanceMetric);
        output["robustPercentile"] = VisionValue.Double(robustPercentile);
        output["extraContourPenalty"] = VisionValue.Double(extraContourPenalty);
        output["referenceOrientation"] = VisionValue.String(referenceOrientation);
        output["pointsOrientation"] = VisionValue.String(pointsOrientation);
        output["orientationMatched"] = VisionValue.Boolean(orientationMatched);
        output["orientationCorrected"] = VisionValue.Boolean(orientationCorrected);
        output["maxDeviationPoint"] = VisionValue.Point(sourcePoint);
        output["maxDeviationMatchedPoint"] = VisionValue.Point(matchedPoint);
        output["maxDeviationSource"] = VisionValue.String(deviationSource);
        output["maxDeviationDistance"] = VisionValue.Double(deviationDistance);
        output["maxDeviationDx"] = VisionValue.Double(deviationDx);
        output["maxDeviationDy"] = VisionValue.Double(deviationDy);
        output["maxDeviationDirectionDeg"] = VisionValue.Double(deviationDirectionDeg);
        output["maxDeviationSide"] = VisionValue.String(deviationSide);
        output["distanceHeatmap"] = VisionValue.Image(VisionImage.Own(heatmap));
        output["reason"] = VisionValue.String(reason);
        output["algorithmBackend"] = VisionValue.String(backend);
        output["diagnosticsJson"] = VisionValue.String(diagnostics);
        overlays.Add(new VisionOverlay("max-deviation", VisionOverlayType.Line,
            X: sourcePoint.X, Y: sourcePoint.Y, X2: matchedPoint.X, Y2: matchedPoint.Y,
            Label: $"max {deviationDistance:0.###}"));
        overlays.Add(new VisionOverlay("max-deviation-point", VisionOverlayType.Point,
            X: sourcePoint.X, Y: sourcePoint.Y, Label: "max deviation"));
        summaryExtra["found"] = true;
        summaryExtra["passed"] = passed;
        summaryExtra["reason"] = reason;
        summaryExtra["distance"] = primaryDistance;
        summaryExtra["penalizedDistance"] = penalizedDistance;
        summaryExtra["chamferDistance"] = chamferDistance;
        summaryExtra["hausdorffDistance"] = hausdorffDistance;
        summaryExtra["robustDistance"] = robustDistance;
        summaryExtra["p95Distance"] = p95Distance;
        summaryExtra["p99Distance"] = p99Distance;
        summaryExtra["maxDistance"] = maxDistanceOut;
        summaryExtra["missingPointRatio"] = missingPointRatio;
        summaryExtra["extraPointRatio"] = extraPointRatio;
        summaryExtra["pointSpacing"] = spacing;
        summaryExtra["normalizedBySpacing"] = normalizeBySpacing;
        summaryExtra["orientationCorrected"] = orientationCorrected;
        summaryExtra["direction"] = direction;
        summaryExtra["distanceMetric"] = distanceMetric;
        summaryExtra["unit"] = unit;
        summaryExtra["algorithmBackend"] = backend;
        summaryExtra["diagnosticsJson"] = diagnostics;
        summaryExtra["elapsedMs"] = timer.Elapsed.TotalMilliseconds;
    }

    private double[] ComputeDistances(VisionPoint2D[] source, VisionPoint2D[] target, double limit)
    {
        if (Native)
        {
            var dx = target.Max(q => q.X) - target.Min(q => q.X) + 2 * limit;
            var dy = target.Max(q => q.Y) - target.Min(q => q.Y) + 2 * limit;
            if (dx * dy > 16_000_000) throw new ArgumentException("Distance field exceeds 16 MP.");
            using var targetContour = Contour(target);
            using var samples = Contour(source);
            using var field = new JlXLDDistTrans(targetContour, "point_to_point", limit);
            using var measured = field.ApplyDistanceTransformXld(samples);
            using var data = measured.GetContourAttribXld("distance");
            var distances = data.ToDArr();
            if (distances.Length != source.Length || distances.Any(x => x < 0 || !double.IsFinite(x)))
                throw new InvalidOperationException("Invalid native distance field result.");
            for (int i = 0; i < distances.Length; i++) distances[i] = Math.Min(limit, distances[i]);
            return distances;
        }
        return ManagedDistances(source, target, limit);
    }

    private double[] ManagedDistances(VisionPoint2D[] source, VisionPoint2D[] target, double limit)
    {
        // Spatial buckets bound the search to samples within the clipping radius.
        var cellSize = Math.Max(limit, 1e-6);
        (long, long) Cell(VisionPoint2D q) => ((long)Math.Floor(q.X / cellSize), (long)Math.Floor(q.Y / cellSize));
        var buckets = target.Distinct().ToLookup(Cell);
        var distances = new double[source.Length];
        var limitSquared = limit * limit;
        for (int i = 0; i < source.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var q = source[i];
            var (x, y) = Cell(q);
            var d = limitSquared;
            for (long a = x - 1; a <= x + 1; a++)
                for (long b = y - 1; b <= y + 1; b++)
                    foreach (var r in buckets[(a, b)])
                    {
                        var ddx = r.X - q.X;
                        var ddy = r.Y - q.Y;
                        var squared = ddx * ddx + ddy * ddy;
                        if (squared < d) d = squared;
                    }
            distances[i] = Math.Sqrt(d);
        }
        return distances;
    }

    private static double[] ScaleDistances(double[] raw, double scale, double limit)
    {
        var result = new double[raw.Length];
        for (int i = 0; i < raw.Length; i++)
            result[i] = Math.Clamp(raw[i] * scale, 0, limit);
        return result;
    }

    private static double Percentile(double[] values, double percentile)
    {
        if (values.Length == 0) return 0;
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        var clamped = Math.Clamp(percentile, 0, 100);
        var rank = clamped / 100d * (sorted.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        if (lower == upper) return sorted[lower];
        var fraction = rank - lower;
        return sorted[lower] + (sorted[upper] - sorted[lower]) * fraction;
    }

    private static int ArgMax(double[] values)
    {
        var index = 0;
        for (int i = 1; i < values.Length; i++)
            if (values[i] > values[index]) index = i;
        return index;
    }

    private static double MedianSpacing(VisionPoint2D[] reference, VisionPoint2D[] points)
    {
        var spacings = new List<double>();
        void Add(VisionPoint2D[] list)
        {
            for (int i = 1; i < list.Length; i++)
            {
                var distance = MeasurementMath.Hypot(list[i].X - list[i - 1].X, list[i].Y - list[i - 1].Y);
                if (distance > 1e-9 && double.IsFinite(distance)) spacings.Add(distance);
            }
        }
        Add(reference);
        Add(points);
        if (spacings.Count == 0) return 1d;
        spacings.Sort();
        var middle = spacings.Count / 2;
        return spacings.Count % 2 == 1 ? spacings[middle] : (spacings[middle - 1] + spacings[middle]) / 2d;
    }

    private static (string Label, double Area) Orientation(VisionPoint2D[] points)
    {
        if (points.Length < 3) return ("unknown", 0d);
        double twiceArea = 0;
        for (int i = 0; i < points.Length; i++)
        {
            var current = points[i];
            var next = points[(i + 1) % points.Length];
            twiceArea += current.X * next.Y - next.X * current.Y;
        }
        var area = twiceArea / 2d;
        if (Math.Abs(area) < 1e-9) return ("unknown", 0d);
        // 图像坐标 Y 向下：有向面积为正表示顺时针绕向。
        return (area > 0 ? "clockwise" : "counterclockwise", area);
    }

    private static (VisionPoint2D Point, double Distance) NearestPoint(VisionPoint2D point, VisionPoint2D[] target)
    {
        var best = target[0];
        var bestSquared = double.MaxValue;
        foreach (var candidate in target)
        {
            var dx = candidate.X - point.X;
            var dy = candidate.Y - point.Y;
            var squared = dx * dx + dy * dy;
            if (squared < bestSquared) { bestSquared = squared; best = candidate; }
        }
        return (best, Math.Sqrt(bestSquared));
    }

    private static string DeviationSide(VisionPoint2D source, VisionPoint2D matched, VisionPoint2D[] reference)
    {
        if (reference.Length < 3) return "unknown";
        var centreX = reference.Average(point => point.X);
        var centreY = reference.Average(point => point.Y);
        var sourceRadius = MeasurementMath.Hypot(source.X - centreX, source.Y - centreY);
        var matchedRadius = MeasurementMath.Hypot(matched.X - centreX, matched.Y - centreY);
        if (sourceRadius > matchedRadius + 1e-6) return "outward";
        if (sourceRadius < matchedRadius - 1e-6) return "inward";
        return "tangential";
    }

    private static Mat BuildDistanceHeatmap(VisionPoint2D[] reference, VisionPoint2D[] measured,
        double[] forwardDistances, double[] reverseDistances, double maxDistance)
    {
        var all = reference.Concat(measured).ToArray();
        var minX = all.Min(point => point.X) - 1d;
        var maxX = all.Max(point => point.X) + 1d;
        var minY = all.Min(point => point.Y) - 1d;
        var maxY = all.Max(point => point.Y) + 1d;
        var spanX = Math.Max(1e-6, maxX - minX);
        var spanY = Math.Max(1e-6, maxY - minY);
        var scale = Math.Min(480d / spanX, 480d / spanY);
        if (!double.IsFinite(scale) || scale <= 0) scale = 1d;
        const int padding = 4;
        var width = Math.Clamp((int)Math.Ceiling(spanX * scale) + 2 * padding, 16, 1024);
        var height = Math.Clamp((int)Math.Ceiling(spanY * scale) + 2 * padding, 16, 1024);
        var heatmap = new Mat(height, width, MatType.CV_8UC3, Scalar.All(0));
        Point Map(VisionPoint2D point) => new(
            Math.Clamp((int)Math.Round((point.X - minX) * scale) + padding, 0, width - 1),
            Math.Clamp((int)Math.Round((point.Y - minY) * scale) + padding, 0, height - 1));
        var divisor = Math.Max(1e-9, maxDistance);
        for (int i = 0; i + 1 < reference.Length; i++)
            Cv2.Line(heatmap, Map(reference[i]), Map(reference[i + 1]), new Scalar(70, 70, 70), 1, LineTypes.AntiAlias);
        for (int i = 0; i < measured.Length; i++)
            Cv2.Circle(heatmap, Map(measured[i]), 2, HeatColor(forwardDistances[i] / divisor), -1, LineTypes.AntiAlias);
        for (int i = 0; i < reference.Length; i++)
            Cv2.Circle(heatmap, Map(reference[i]), 1, HeatColor(reverseDistances[i] / divisor), -1, LineTypes.AntiAlias);
        return heatmap;
    }

    private static Scalar HeatColor(double value)
    {
        var t = Math.Clamp(value, 0d, 1d);
        if (t < 0.5)
        {
            var u = t / 0.5;
            return new Scalar(255 * (1 - u), 255 * u, 0);
        }
        else
        {
            var u = (t - 0.5) / 0.5;
            return new Scalar(0, 255 * (1 - u), 255 * u);
        }
    }
}
