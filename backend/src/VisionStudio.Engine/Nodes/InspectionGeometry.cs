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

    internal void Quality(Mat gray, NodeDefinition node)
    {
        var levels = Int("levels");
        if ((Math.Min(gray.Width, gray.Height) >> (levels - 1)) < 4)
            throw new ArgumentException("Too many pyramid levels for this image.");
        var ratios = new List<double>();
        if (Native)
        {
            using var image = JLVisionImages.FromMat(gray);
            using var pyramid = image.InspectShapeModel(out var regions, levels, Int("contrast"));
            using (regions)
                for (int i = 1; i <= regions.CountObj(); i++)
                {
                    using var region = regions.SelectObj(i);
                    using var level = pyramid.SelectObj(i);
                    level.GetImageSize(out int width, out int height);
                    ratios.Add(region.AreaCenter(out double _, out double _) / ((double)width * height));
                }
        }
        else
        {
            using var edges = new Mat();
            for (int i = 0; i < levels; i++)
            {
                token.ThrowIfCancellationRequested();
                using var level = new Mat();
                Cv2.Resize(gray, level, new Size(gray.Width >> i, gray.Height >> i), 0, 0, InterpolationFlags.Area);
                Cv2.Canny(level, edges, p["contrast"], 2 * p["contrast"]);
                ratios.Add(Cv2.CountNonZero(edges) / (double)level.Total());
            }
        }
        var usable = ratios.Count(r => r > 0 && r >= p["minCoverage"]);
        Found(usable > 0);
        output["coverage"] = VisionValue.NumberList(ratios);
        output["usableLevels"] = VisionValue.Integer(usable);

        var saturationLow = p.TryGetValue("saturationLow", out var low) ? low : 5;
        var saturationHigh = p.TryGetValue("saturationHigh", out var high) ? high : 250;
        if (saturationLow >= saturationHigh)
            throw new ArgumentException("saturationLow must be below saturationHigh.");
        var borderThreshold = p.TryGetValue("borderTruncationThreshold", out var borderValue) ? borderValue : 0.05;
        var blurThreshold = p.TryGetValue("blurThreshold", out var blurValue) ? blurValue : 0.5;
        var metrics = TemplateQualityAlgorithms.Measure(
            gray, p["contrast"], saturationLow, saturationHigh, borderThreshold, blurThreshold, token);
        var multiScaleScore = levels > 0 ? Math.Clamp(usable / (double)levels, 0d, 1d) : 0d;
        var multiScaleUsable = usable > 0;

        var extraGoodMats = new List<Mat>();
        var ownedMats = new List<Mat>();
        var syntheticGoodFeatures = new List<double[]>();
        var extraNegativeMats = new List<Mat>();
        var syntheticNegativeFeatures = new List<double[]>();
        try
        {
            CollectQualitySamplesFromPort("samples", extraGoodMats, syntheticGoodFeatures, ownedMats);
            CollectQualitySamplesFromPort("goodSamples", extraGoodMats, syntheticGoodFeatures, ownedMats);
            CollectQualitySamplesFromPort("samplesJson", extraGoodMats, syntheticGoodFeatures, ownedMats);
            CollectQualitySamplesFromPort("goodSamplesJson", extraGoodMats, syntheticGoodFeatures, ownedMats);
            CollectQualitySamplesFromPort("negativeSamples", extraNegativeMats, syntheticNegativeFeatures, ownedMats);
            CollectQualitySamplesFromPort("negativeSamplesJson", extraNegativeMats, syntheticNegativeFeatures, ownedMats);
            var samplesJson = node.GetString("samplesJson", "[]");
            if (IsEmptySampleJson(samplesJson))
                samplesJson = RawQualityString(node, "samples", "goodSamplesJson", "goodSamples") ?? "[]";
            ParseQualitySampleJson(samplesJson, extraGoodMats, syntheticGoodFeatures, ownedMats);
            var negativeJson = node.GetString("negativeSamplesJson", "[]");
            if (IsEmptySampleJson(negativeJson))
                negativeJson = RawQualityString(node, "negativeSamples", "negativeSamplesJson") ?? "[]";
            ParseQualitySampleJson(negativeJson, extraNegativeMats, syntheticNegativeFeatures, ownedMats);

            var goodFeatures = new List<double[]> { metrics.FeatureVector };
            goodFeatures.AddRange(syntheticGoodFeatures);
            var goodCorrelations = new List<double>();
            foreach (var sample in extraGoodMats)
            {
                token.ThrowIfCancellationRequested();
                using var sampleGray = RecognitionImageHelpers.ToGray8(sample);
                var sampleMetrics = TemplateQualityAlgorithms.Measure(
                    sampleGray, p["contrast"], saturationLow, saturationHigh, borderThreshold, blurThreshold, token);
                goodFeatures.Add(sampleMetrics.FeatureVector);
                goodCorrelations.Add(TemplateQualityAlgorithms.Correlation(gray, sampleGray, token));
            }

            var negativeFeatures = new List<double[]>();
            negativeFeatures.AddRange(syntheticNegativeFeatures);
            var negativeCorrelations = new List<double>();
            foreach (var sample in extraNegativeMats)
            {
                token.ThrowIfCancellationRequested();
                using var sampleGray = RecognitionImageHelpers.ToGray8(sample);
                var sampleMetrics = TemplateQualityAlgorithms.Measure(
                    sampleGray, p["contrast"], saturationLow, saturationHigh, borderThreshold, blurThreshold, token);
                negativeFeatures.Add(sampleMetrics.FeatureVector);
                negativeCorrelations.Add(TemplateQualityAlgorithms.Correlation(gray, sampleGray, token));
            }

            var trainingSampleCount = goodFeatures.Count;
            var extraSampleCount = Math.Max(0, trainingSampleCount - 1);
            var trainingStabilityEvaluated = trainingSampleCount > 1;
            var trainingStability = 1d;
            var stabilityStd = 0d;
            if (trainingStabilityEvaluated)
            {
                var featureStability = FeatureStability(goodFeatures, out stabilityStd);
                if (goodCorrelations.Count > 0)
                {
                    var meanCorrelation = goodCorrelations.Average();
                    trainingStability = Math.Clamp(0.5 * featureStability + 0.5 * Math.Clamp(meanCorrelation, 0d, 1d), 0d, 1d);
                }
                else
                {
                    trainingStability = featureStability;
                }
            }

            var negativeSampleCount = negativeFeatures.Count;
            var discriminationEvaluated = negativeSampleCount > 0;
            var discriminationScore = 0d;
            var featureSeparation = 0d;
            var correlationSeparation = 0d;
            if (discriminationEvaluated)
            {
                featureSeparation = CentroidSeparation(goodFeatures, negativeFeatures);
                var goodMeanCorrelation = goodCorrelations.Count > 0 ? goodCorrelations.Average() : 1d;
                var negativeMeanCorrelation = negativeCorrelations.Count > 0 ? negativeCorrelations.Average() : 0d;
                correlationSeparation = Math.Clamp(goodMeanCorrelation - negativeMeanCorrelation, 0d, 1d);
                discriminationScore = negativeCorrelations.Count > 0
                    ? Math.Clamp(0.5 * featureSeparation + 0.5 * correlationSeparation, 0d, 1d)
                    : featureSeparation;
            }

            var minContrastThreshold = p.TryGetValue("minContrastScore", out var minContrast) ? minContrast : 0.15;
            var maxSaturationThreshold = p.TryGetValue("maxSaturationRatio", out var maxSat) ? maxSat : 0.35;
            var repeatedThreshold = p.TryGetValue("repeatedTextureThreshold", out var repeated) ? repeated : 0.55;
            var symmetryThreshold = p.TryGetValue("symmetryRiskThreshold", out var symmetry) ? symmetry : 0.8;
            var backgroundThreshold = p.TryGetValue("backgroundLeakageThreshold", out var background) ? background : 0.35;
            var minStabilityThreshold = p.TryGetValue("minSampleStability", out var minStability) ? minStability : 0.5;
            var minDiscriminationThreshold = p.TryGetValue("minDiscriminationScore", out var minDiscrimination) ? minDiscrimination : 0.3;
            var contrastLow = metrics.ContrastScore < minContrastThreshold;
            var saturationHighRisk = metrics.SaturationRatio > maxSaturationThreshold;
            var repeatedHigh = metrics.RepeatedTextureScore >= repeatedThreshold;
            var symmetryHigh = metrics.SymmetryRisk >= symmetryThreshold;
            var backgroundHigh = metrics.BackgroundLeakage >= backgroundThreshold;
            var stabilityLow = trainingStabilityEvaluated && trainingStability < minStabilityThreshold;
            var discriminationLow = discriminationEvaluated && discriminationScore < minDiscriminationThreshold;

            var edgeScore = Math.Clamp(metrics.EdgeDensity / 0.15, 0d, 1d);
            var sharpnessScore = Math.Clamp(1d - metrics.BlurScore, 0d, 1d);
            var baseScore = 0.20 * metrics.ContrastScore + 0.16 * sharpnessScore + 0.14 * edgeScore +
                            0.14 * metrics.TextureEntropyNormalized + 0.22 * metrics.UniquenessScore +
                            0.08 * (1d - metrics.SymmetryRisk) + 0.06 * (1d - metrics.BackgroundLeakage);
            var penalty = 0.15 * metrics.SaturationRatio + 0.10 * metrics.RepeatedTextureScore +
                          0.08 * metrics.BorderTruncationRisk;
            var qualityScore = Math.Clamp(baseScore - penalty, 0d, 1d);
            if (usable == 0) qualityScore = 0d;
            if (trainingStabilityEvaluated) qualityScore *= 0.6 + 0.4 * trainingStability;
            if (discriminationEvaluated) qualityScore *= 0.7 + 0.3 * discriminationScore;

            var exposureUnusable = metrics.OverexposedRatio > maxSaturationThreshold || metrics.UnderexposedRatio > 0.95;
            var shouldRecollect = usable == 0 || contrastLow || metrics.IsBlurry || exposureUnusable ||
                                  (metrics.EdgeDensity < 0.002 && metrics.TextureEntropyNormalized < 0.15) || qualityScore < 0.20;
            var suggestExpandTemplate = metrics.BorderTruncated || metrics.Width < 16 || metrics.Height < 16;
            var suggestReduceBackground = backgroundHigh;
            var recommendedMatchMethod = shouldRecollect ? "recollect" :
                (repeatedHigh || (symmetryHigh && metrics.TextureEntropyNormalized >= 0.45)) ? "feature" :
                (metrics.TextureEntropyNormalized < 0.45 && metrics.EdgeDensity >= 0.005 && metrics.UniquenessScore >= 0.2) ? "shape" :
                (metrics.UniquenessScore < 0.45 && metrics.TextureEntropyNormalized >= 0.45) ? "feature" :
                "template";
            var recommendedMatchMethodLabel = recommendedMatchMethod switch
            {
                "shape" => "推荐形状匹配",
                "feature" => "推荐特征匹配",
                "recollect" => "建议重新采集",
                _ => "推荐模板匹配"
            };
            var qualityGrade = (shouldRecollect || usable == 0 || qualityScore < 0.35) ? "D" :
                (qualityScore >= 0.82 && !metrics.BorderTruncated && !backgroundHigh && !repeatedHigh && !symmetryHigh) ? "A" :
                qualityScore >= 0.65 ? "B" : qualityScore >= 0.45 ? "C" : "D";
            var qualityGradeLabel = qualityGrade switch
            {
                "A" => "优秀",
                "B" => "良好",
                "C" => "一般",
                _ => "不可用"
            };

            var recommendationCodes = new List<string>();
            void AddCode(string code)
            {
                if (!recommendationCodes.Contains(code, StringComparer.OrdinalIgnoreCase)) recommendationCodes.Add(code);
            }
            AddCode(recommendedMatchMethod);
            if (shouldRecollect) AddCode("recollect");
            if (suggestExpandTemplate) AddCode("expandTemplate");
            if (suggestReduceBackground) AddCode("reduceBackground");
            if (repeatedHigh) AddCode("reduceRepeatedTexture");
            if (symmetryHigh) AddCode("avoidSymmetricTemplate");
            if (metrics.IsBlurry) AddCode("refocus");
            if (saturationHighRisk) AddCode("adjustExposure");
            if (contrastLow) AddCode("improveContrast");
            if (stabilityLow) AddCode("resampleTrainingSamples");
            if (discriminationLow) AddCode("increaseDiscrimination");
            if (trainingSampleCount == 1) AddCode("collectMoreSamples");
            var recommendations = recommendationCodes.Select(QualityRecommendationText).ToList();

            output["contrastScore"] = VisionValue.Double(metrics.ContrastScore);
            output["grayContrast"] = VisionValue.Double(metrics.DynamicRange);
            output["contrastStd"] = VisionValue.Double(metrics.Std);
            output["grayMean"] = VisionValue.Double(metrics.Mean);
            output["edgeDensity"] = VisionValue.Double(metrics.EdgeDensity);
            output["edgePixelCount"] = VisionValue.Integer(metrics.EdgeCount);
            output["gradientDirectionHistogram"] = VisionValue.NumberList(metrics.GradientDirectionHistogram);
            output["gradientDirectionEntropy"] = VisionValue.Double(metrics.GradientDirectionEntropy);
            output["gradientDirectionPeakRatio"] = VisionValue.Double(metrics.GradientDirectionPeakRatio);
            output["gradientDirectionDominantDeg"] = VisionValue.Double(metrics.GradientDirectionDominantDeg);
            output["textureEntropy"] = VisionValue.Double(metrics.TextureEntropy);
            output["textureEntropyNormalized"] = VisionValue.Double(metrics.TextureEntropyNormalized);
            output["uniquenessScore"] = VisionValue.Double(metrics.UniquenessScore);
            output["repeatedTextureScore"] = VisionValue.Double(metrics.RepeatedTextureScore);
            output["repetitionScore"] = VisionValue.Double(metrics.RepeatedTextureScore);
            output["selfSimilarityMax"] = VisionValue.Double(metrics.SelfSimilarityMax);
            output["selfSimilarityShiftX"] = VisionValue.Integer(metrics.SelfSimilarityShiftX);
            output["selfSimilarityShiftY"] = VisionValue.Integer(metrics.SelfSimilarityShiftY);
            output["repeatedPeakCount"] = VisionValue.Integer(metrics.RepeatedPeakCount);
            output["symmetryRisk"] = VisionValue.Double(metrics.SymmetryRisk);
            output["symmetryScore"] = VisionValue.Double(metrics.SymmetryScore);
            output["backgroundLeakage"] = VisionValue.Double(metrics.BackgroundLeakage);
            output["foregroundRatio"] = VisionValue.Double(metrics.ForegroundRatio);
            output["borderTruncated"] = VisionValue.Boolean(metrics.BorderTruncated);
            output["borderTruncationRisk"] = VisionValue.Double(metrics.BorderTruncationRisk);
            output["borderTouchRatio"] = VisionValue.Double(metrics.BorderTouchRatio);
            output["borderEdgeDensity"] = VisionValue.Double(metrics.BorderEdgeDensity);
            output["blurScore"] = VisionValue.Double(metrics.BlurScore);
            output["sharpness"] = VisionValue.Double(metrics.Sharpness);
            output["isBlurry"] = VisionValue.Boolean(metrics.IsBlurry);
            output["overexposedRatio"] = VisionValue.Double(metrics.OverexposedRatio);
            output["underexposedRatio"] = VisionValue.Double(metrics.UnderexposedRatio);
            output["saturationRatio"] = VisionValue.Double(metrics.SaturationRatio);
            output["multiScaleScore"] = VisionValue.Double(multiScaleScore);
            output["multiScaleUsable"] = VisionValue.Boolean(multiScaleUsable);
            output["levelsEvaluated"] = VisionValue.Integer(levels);
            output["trainingSampleCount"] = VisionValue.Integer(trainingSampleCount);
            output["extraGoodSampleCount"] = VisionValue.Integer(extraSampleCount);
            output["trainingStability"] = VisionValue.Double(trainingStability);
            output["sampleStability"] = VisionValue.Double(trainingStability);
            output["stabilityScore"] = VisionValue.Double(trainingStability);
            output["trainingStabilityEvaluated"] = VisionValue.Boolean(trainingStabilityEvaluated);
            output["stabilityStd"] = VisionValue.Double(stabilityStd);
            output["negativeSampleCount"] = VisionValue.Integer(negativeSampleCount);
            output["goodSampleCount"] = VisionValue.Integer(trainingSampleCount);
            output["discriminationScore"] = VisionValue.Double(discriminationScore);
            output["sampleDiscrimination"] = VisionValue.Double(discriminationScore);
            output["goodVsNegativeScore"] = VisionValue.Double(discriminationScore);
            output["negativeDiscrimination"] = VisionValue.Double(discriminationScore);
            output["discriminationEvaluated"] = VisionValue.Boolean(discriminationEvaluated);
            output["featureSeparation"] = VisionValue.Double(featureSeparation);
            output["correlationSeparation"] = VisionValue.Double(correlationSeparation);
            output["recommendedMatchMethod"] = VisionValue.String(recommendedMatchMethod);
            output["recommendation"] = VisionValue.String(recommendedMatchMethod);
            output["recommendedMatchMethodLabel"] = VisionValue.String(recommendedMatchMethodLabel);
            output["recommendations"] = VisionValue.StringList(recommendations);
            output["suggestions"] = VisionValue.StringList(recommendations);
            output["recommendationCodes"] = VisionValue.StringList(recommendationCodes);
            output["recommendationsJson"] = VisionValue.String(JsonSerializer.Serialize(recommendationCodes.Select(code => new
            {
                code,
                message = QualityRecommendationText(code),
                severity = code is "recollect" or "expandTemplate" or "reduceBackground" or "refocus" or "adjustExposure" or "improveContrast" or "resampleTrainingSamples" or "increaseDiscrimination" ? "warning" : "info"
            })));
            output["qualityGrade"] = VisionValue.String(qualityGrade);
            output["qualityGradeLabel"] = VisionValue.String(qualityGradeLabel);
            output["qualityScore"] = VisionValue.Double(qualityScore);
            output["qualityUsable"] = VisionValue.Boolean(usable > 0 && !shouldRecollect);
            output["shouldRecollect"] = VisionValue.Boolean(shouldRecollect);
            output["suggestRecollect"] = VisionValue.Boolean(shouldRecollect);
            output["suggestExpandTemplate"] = VisionValue.Boolean(suggestExpandTemplate);
            output["suggestReduceBackground"] = VisionValue.Boolean(suggestReduceBackground);
            output["suggestTemplateMatch"] = VisionValue.Boolean(recommendedMatchMethod == "template");
            output["suggestShapeMatch"] = VisionValue.Boolean(recommendedMatchMethod == "shape");
            output["suggestFeatureMatch"] = VisionValue.Boolean(recommendedMatchMethod == "feature");
            output["repeatedTextureHigh"] = VisionValue.Boolean(repeatedHigh);
            output["symmetryHigh"] = VisionValue.Boolean(symmetryHigh);
            output["backgroundLeakageHigh"] = VisionValue.Boolean(backgroundHigh);
            output["contrastLow"] = VisionValue.Boolean(contrastLow);
            output["saturationHigh"] = VisionValue.Boolean(saturationHighRisk);
            output["trainingStabilityLow"] = VisionValue.Boolean(stabilityLow);
            output["discriminationLow"] = VisionValue.Boolean(discriminationLow);
            output["algorithmBackend"] = VisionValue.String(Native ? "jlvision+opencv" : "opencv");
            output["diagnosticsJson"] = VisionValue.String(JsonSerializer.Serialize(new
            {
                width = metrics.Width,
                height = metrics.Height,
                pixelCount = metrics.PixelCount,
                contrastScore = metrics.ContrastScore,
                edgeDensity = metrics.EdgeDensity,
                gradientDirectionHistogram = metrics.GradientDirectionHistogram,
                gradientDirectionEntropy = metrics.GradientDirectionEntropy,
                textureEntropy = metrics.TextureEntropy,
                textureEntropyNormalized = metrics.TextureEntropyNormalized,
                uniquenessScore = metrics.UniquenessScore,
                repeatedTextureScore = metrics.RepeatedTextureScore,
                symmetryRisk = metrics.SymmetryRisk,
                backgroundLeakage = metrics.BackgroundLeakage,
                borderTruncated = metrics.BorderTruncated,
                borderTruncationRisk = metrics.BorderTruncationRisk,
                blurScore = metrics.BlurScore,
                sharpness = metrics.Sharpness,
                overexposedRatio = metrics.OverexposedRatio,
                underexposedRatio = metrics.UnderexposedRatio,
                saturationRatio = metrics.SaturationRatio,
                usableLevels = usable,
                multiScaleScore,
                trainingSampleCount,
                trainingStability,
                trainingStabilityEvaluated,
                negativeSampleCount,
                discriminationScore,
                discriminationEvaluated,
                qualityScore,
                qualityGrade,
                recommendedMatchMethod,
                recommendationCodes
            }));

            summaryExtra["contrastScore"] = metrics.ContrastScore;
            summaryExtra["edgeDensity"] = metrics.EdgeDensity;
            summaryExtra["textureEntropy"] = metrics.TextureEntropy;
            summaryExtra["uniquenessScore"] = metrics.UniquenessScore;
            summaryExtra["symmetryRisk"] = metrics.SymmetryRisk;
            summaryExtra["backgroundLeakage"] = metrics.BackgroundLeakage;
            summaryExtra["blurScore"] = metrics.BlurScore;
            summaryExtra["saturationRatio"] = metrics.SaturationRatio;
            summaryExtra["usableLevels"] = usable;
            summaryExtra["recommendedMatchMethod"] = recommendedMatchMethod;
            summaryExtra["qualityGrade"] = qualityGrade;
            summaryExtra["qualityScore"] = qualityScore;
            summaryExtra["recommendationCodes"] = recommendationCodes;
            summaryExtra["trainingStability"] = trainingStability;
            summaryExtra["discriminationScore"] = discriminationScore;
        }
        finally
        {
            foreach (var mat in ownedMats) mat.Dispose();
        }
    }

    private static double FeatureStability(List<double[]> features, out double stabilityStd)
    {
        stabilityStd = 0;
        if (features.Count <= 1) return 1;
        var dimensions = features.Min(feature => feature.Length);
        var coefficientSum = 0d;
        var coefficientCount = 0;
        for (var d = 0; d < dimensions; d++)
        {
            var mean = 0d;
            foreach (var feature in features) mean += feature[d];
            mean /= features.Count;
            var variance = 0d;
            foreach (var feature in features)
            {
                var diff = feature[d] - mean;
                variance += diff * diff;
            }
            var std = Math.Sqrt(variance / features.Count);
            stabilityStd += std;
            if (Math.Abs(mean) > 1e-4)
            {
                coefficientSum += std / Math.Max(0.05, Math.Abs(mean));
                coefficientCount++;
            }
        }
        stabilityStd /= dimensions;
        var cv = coefficientCount > 0 ? coefficientSum / coefficientCount : 0d;
        return Math.Clamp(1d - cv, 0d, 1d);
    }

    private static double CentroidSeparation(List<double[]> good, List<double[]> negative)
    {
        if (good.Count == 0 || negative.Count == 0) return 0;
        var dimensions = Math.Min(good.Min(feature => feature.Length), negative.Min(feature => feature.Length));
        if (dimensions == 0) return 0;
        var distanceSquared = 0d;
        for (var d = 0; d < dimensions; d++)
        {
            var goodMean = 0d;
            foreach (var feature in good) goodMean += feature[d];
            goodMean /= good.Count;
            var negativeMean = 0d;
            foreach (var feature in negative) negativeMean += feature[d];
            negativeMean /= negative.Count;
            var diff = goodMean - negativeMean;
            distanceSquared += diff * diff;
        }
        var distance = Math.Sqrt(distanceSquared / dimensions) * Math.Sqrt(dimensions);
        return Math.Clamp(1d - Math.Exp(-distance), 0d, 1d);
    }

    private static string QualityRecommendationText(string code) => code switch
    {
        "template" => "推荐模板匹配",
        "shape" => "推荐形状匹配",
        "feature" => "推荐特征匹配",
        "recollect" => "建议重新采集",
        "expandTemplate" => "建议扩大模板区域",
        "reduceBackground" => "建议减少背景",
        "reduceRepeatedTexture" => "建议避免重复纹理区域",
        "avoidSymmetricTemplate" => "建议增加非对称特征",
        "refocus" => "建议重新对焦提高清晰度",
        "adjustExposure" => "建议调整曝光避免过曝或欠曝",
        "improveContrast" => "建议提高模板对比度",
        "resampleTrainingSamples" => "建议重新采集稳定的训练样本",
        "increaseDiscrimination" => "建议增加更具区分度的负样本",
        "collectMoreSamples" => "建议补充训练样本评估稳定性",
        _ => code
    };

    private static bool IsEmptySampleJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var trimmed = text.Trim();
        return trimmed is "[]" or "{}" or "null" or "\"\"";
    }

    private void CollectQualitySamplesFromPort(string port, List<Mat> mats, List<double[]> features, List<Mat> owned)
    {
        if (!context.TryGetValue(port, out var value) || value.Value is null) return;
        CollectQualitySampleValue(value.Value, mats, features, owned);
    }

    private void CollectQualitySampleValue(object value, List<Mat> mats, List<double[]> features, List<Mat> owned)
    {
        switch (value)
        {
            case VisionImage image:
                if (image.Mat is not null && !image.Mat.Empty()) mats.Add(image.Mat);
                return;
            case IVisionImage image:
                if (image.NativeImage is Mat nativeMat && !nativeMat.Empty()) mats.Add(nativeMat);
                return;
            case IReadOnlyList<Mat> matList:
                foreach (var matItem in matList)
                    if (matItem is not null && !matItem.Empty()) mats.Add(matItem);
                return;
            case IVisionFrameSet frameSet:
                foreach (var pair in frameSet.Images.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    if (pair.Value is VisionImage frameImage && frameImage.Mat is not null && !frameImage.Mat.Empty())
                        mats.Add(frameImage.Mat);
                return;
            case Mat mat:
                if (!mat.Empty()) mats.Add(mat);
                return;
            case IReadOnlyList<VisionImage> images:
                foreach (var image in images)
                    if (image.Mat is not null && !image.Mat.Empty()) mats.Add(image.Mat);
                return;
            case IReadOnlyList<IVisionImage> frameImages:
                foreach (var image in frameImages)
                    if (image is VisionImage visionImage && visionImage.Mat is not null && !visionImage.Mat.Empty())
                        mats.Add(visionImage.Mat);
                return;
            case IReadOnlyList<string> strings:
                foreach (var text in strings) ParseQualitySampleJson(text, mats, features, owned);
                return;
            case string text:
                ParseQualitySampleJson(text, mats, features, owned);
                return;
            case VisionJson json:
                ParseQualitySampleJson(json.Text, mats, features, owned);
                return;
            case JsonElement element:
                ParseQualitySampleJson(element.GetRawText(), mats, features, owned);
                return;
        }
    }

    private void ParseQualitySampleJson(string? text, List<Mat> mats, List<double[]> features, List<Mat> owned)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var trimmed = text.Trim();
        if (trimmed is "[]" or "{}" or "null") return;
        if (!trimmed.StartsWith('[') && !trimmed.StartsWith('{') && !trimmed.StartsWith('"'))
        {
            LoadQualitySampleImage(trimmed, mats, owned);
            return;
        }
        using var document = JsonDocument.Parse(trimmed);
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in document.RootElement.EnumerateArray())
                ParseQualitySampleElement(item, mats, features, owned);
        }
        else
        {
            ParseQualitySampleElement(document.RootElement, mats, features, owned);
        }
    }

    private void ParseQualitySampleElement(JsonElement element, List<Mat> mats, List<double[]> features, List<Mat> owned)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var path = element.GetString();
            if (string.IsNullOrWhiteSpace(path)) return;
            if (path.TrimStart().StartsWith('{') || path.TrimStart().StartsWith('['))
            {
                ParseQualitySampleJson(path, mats, features, owned);
                return;
            }
            LoadQualitySampleImage(path, mats, owned);
            return;
        }
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var key in new[] { "path", "imagePath", "file", "image" })
        {
            if (!element.TryGetProperty(key, out var pathElement)) continue;
            if (pathElement.ValueKind != JsonValueKind.String) continue;
            var path = pathElement.GetString();
            if (!string.IsNullOrWhiteSpace(path)) LoadQualitySampleImage(path, mats, owned);
            return;
        }
        foreach (var key in new[] { "feature", "features", "featureVector" })
        {
            if (!element.TryGetProperty(key, out var featureElement) || featureElement.ValueKind != JsonValueKind.Array) continue;
            var parsedFeature = featureElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Number)
                .Select(item => item.GetDouble())
                .ToArray();
            if (parsedFeature.Length > 0) features.Add(parsedFeature);
            return;
        }
        double Number(string name, double fallback)
        {
            if (!element.TryGetProperty(name, out var value)) return fallback;
            return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : fallback;
        }
        var contrast = Math.Clamp(Number("contrastScore", 0.5), 0d, 1d);
        var edge = Math.Clamp(Number("edgeDensity", 0.05), 0d, 1d);
        var entropy = Math.Clamp(Number("textureEntropyNormalized", Number("textureEntropy", 4) / 8d), 0d, 1d);
        var blur = Math.Clamp(Number("blurScore", 0.3), 0d, 1d);
        var saturation = Math.Clamp(Number("saturationRatio", 0d), 0d, 1d);
        var uniqueness = Math.Clamp(Number("uniquenessScore", 0.5), 0d, 1d);
        var symmetry = Math.Clamp(Number("symmetryRisk", 0.3), 0d, 1d);
        var mean = Math.Clamp(Number("grayMean", Number("mean", 128)) / 255d, 0d, 1d);
        var std = Math.Clamp(Number("contrastStd", Number("std", 32)) / 127.5, 0d, 1d);
        var vector = new double[17];
        vector[0] = contrast; vector[1] = edge; vector[2] = entropy; vector[3] = blur; vector[4] = saturation;
        vector[5] = uniqueness; vector[6] = symmetry;
        if (element.TryGetProperty("gradientDirectionHistogram", out var histogram) && histogram.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in histogram.EnumerateArray())
            {
                if (index >= 8) break;
                if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var value))
                    vector[7 + index++] = value;
            }
        }
        vector[15] = mean; vector[16] = std;
        features.Add(vector);
    }

    private static void LoadQualitySampleImage(string path, List<Mat> mats, List<Mat> owned)
    {
        var fullPath = System.IO.Path.GetFullPath(path);
        if (!System.IO.File.Exists(fullPath))
            throw new ArgumentException($"Quality sample image not found: {path}");
        var mat = Cv2.ImRead(fullPath, ImreadModes.Grayscale);
        if (mat.Empty())
        {
            mat.Dispose();
            throw new ArgumentException($"Quality sample image could not be decoded: {path}");
        }
        owned.Add(mat);
        mats.Add(mat);
    }

    private static string? RawQualityString(NodeDefinition node, params string[] names)
    {
        if (node.Parameters is null) return null;
        foreach (var name in names)
        {
            if (node.Parameters.TryGetValue(name, out var exact))
                return exact.ValueKind == JsonValueKind.String ? exact.GetString() : exact.GetRawText();
            foreach (var pair in node.Parameters)
                if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return pair.Value.ValueKind == JsonValueKind.String ? pair.Value.GetString() : pair.Value.GetRawText();
        }
        return null;
    }
}
