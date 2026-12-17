using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

internal readonly record struct ThicknessWeightedSummary(
    double Min, double Max, double Mean, double Std, double Median,
    double P01, double P99, int MinIndex, int MaxIndex,
    double TotalWeight, double ValidWeight, double ValidRatio)
{
    public double Variation => Max - Min;
}

internal sealed record ThicknessAnomaly(
    int Index, string Reason, double RawThickness, double FilteredThickness, double Threshold);

internal sealed record ThicknessFilterResult(
    ThicknessWeightedSummary Summary,
    ThicknessWeightedSummary RawSummary,
    IReadOnlyList<double> RawValues,
    IReadOnlyList<double> FilteredValues,
    IReadOnlyList<bool> Valid,
    IReadOnlyList<bool> Outlier,
    IReadOnlyList<ThicknessAnomaly> Anomalies,
    double LongestValidRunLength,
    double LongestInvalidRunLength,
    int OutlierCount);

internal readonly record struct ThicknessFilterOptions(string Mode, double Threshold, int WindowSize);

internal readonly record struct ThicknessUncertaintyResult(
    double InnerContourUncertainty,
    double OuterContourUncertainty,
    double SamplingUncertainty,
    double CalibrationUncertainty,
    double TotalUncertainty,
    double ConfidenceInterval95);

internal static class ThicknessStatistics
{
    private const double Epsilon = 1e-12;

    public static ThicknessWeightedSummary Summarize(
        IReadOnlyList<double> values, IReadOnlyList<double> weights, IReadOnlyList<bool> valid)
    {
        var count = values.Count;
        if (weights.Count != count || valid.Count != count)
            throw new InvalidOperationException("Thickness statistics input lengths must match.");
        var totalWeight = 0d;
        var validWeight = 0d;
        var sum = 0d;
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;
        var minIndex = -1;
        var maxIndex = -1;
        var sorted = new List<(double Value, double Weight)>();
        for (var i = 0; i < count; i++)
        {
            var weight = double.IsFinite(weights[i]) && weights[i] > 0 ? weights[i] : 0;
            totalWeight += weight;
            if (!valid[i] || !double.IsFinite(values[i])) continue;
            validWeight += weight;
            sum += values[i] * weight;
            if (values[i] < min) { min = values[i]; minIndex = i; }
            if (values[i] > max) { max = values[i]; maxIndex = i; }
            sorted.Add((values[i], weight));
        }
        if (validWeight <= Epsilon || minIndex < 0)
        {
            return new(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
                double.NaN, double.NaN, -1, -1, totalWeight, validWeight, 0);
        }
        var mean = sum / validWeight;
        var variance = 0d;
        for (var i = 0; i < count; i++)
        {
            if (!valid[i] || !double.IsFinite(values[i])) continue;
            var weight = double.IsFinite(weights[i]) && weights[i] > 0 ? weights[i] : 0;
            variance += weight * Math.Pow(values[i] - mean, 2);
        }
        var std = Math.Sqrt(Math.Max(0, variance / validWeight));
        sorted.Sort((a, b) => a.Value.CompareTo(b.Value));
        var median = WeightedQuantile(sorted, 0.5d, validWeight);
        var p01 = WeightedQuantile(sorted, 0.01d, validWeight);
        var p99 = WeightedQuantile(sorted, 0.99d, validWeight);
        var ratio = totalWeight > Epsilon ? validWeight / totalWeight : 0;
        return new(min, max, mean, std, median, p01, p99, minIndex, maxIndex,
            totalWeight, validWeight, ratio);
    }

    private static double WeightedQuantile(List<(double Value, double Weight)> sorted, double fraction, double totalWeight)
    {
        if (sorted.Count == 0) return double.NaN;
        if (sorted.Count == 1) return sorted[0].Value;
        var target = Math.Clamp(fraction, 0, 1) * totalWeight;
        var cumulative = 0d;
        for (var i = 0; i < sorted.Count; i++)
        {
            var weight = sorted[i].Weight;
            if (weight <= 0) continue;
            if (cumulative + weight >= target)
            {
                if (i == 0 || weight <= Epsilon) return sorted[i].Value;
                var previousCumulative = cumulative;
                var previous = sorted[i - 1].Value;
                var position = (target - previousCumulative) / weight;
                return previous + (sorted[i].Value - previous) * Math.Clamp(position, 0, 1);
            }
            cumulative += weight;
        }
        return sorted[^1].Value;
    }

    public static ThicknessFilterResult Filter(
        IReadOnlyList<double> values, IReadOnlyList<double> weights, IReadOnlyList<bool> valid,
        ThicknessFilterOptions options, bool cyclic = true)
    {
        var count = values.Count;
        var rawSummary = Summarize(values, weights, valid);
        var filtered = values.ToArray();
        var filteredValid = valid.ToArray();
        var outlier = new bool[count];
        var anomalies = new List<ThicknessAnomaly>();
        var mode = (options.Mode ?? "none").Trim().ToLowerInvariant();
        var threshold = options.Threshold > 0 && double.IsFinite(options.Threshold) ? options.Threshold : 3d;

        var validIndices = new List<int>(count);
        for (var i = 0; i < count; i++)
            if (valid[i] && double.IsFinite(values[i])) validIndices.Add(i);

        if (validIndices.Count == 0)
        {
            return new ThicknessFilterResult(rawSummary, rawSummary, values.ToArray(), filtered,
                filteredValid, outlier, anomalies, 0, 0, 0);
        }

        if (mode is "mad" or "huber")
        {
            var sorted = validIndices.Select(index => values[index]).OrderBy(value => value).ToArray();
            var median = UnweightedMedian(sorted);
            var mad = UnweightedMedian(sorted.Select(value => Math.Abs(value - median)).OrderBy(value => value).ToArray());
            var scale = 1.4826d * mad;
            if (scale <= Epsilon)
            {
                // 退化：多数样本完全相同，使用标准差作为稳健尺度的后备，避免把任何波动都判为正常。
                var mean = validIndices.Average(index => values[index]);
                var variance = validIndices.Average(index => Math.Pow(values[index] - mean, 2));
                scale = Math.Sqrt(Math.Max(0, variance));
            }
            var location = median;
            if (mode == "huber" && scale > Epsilon)
            {
                for (var iteration = 0; iteration < 20; iteration++)
                {
                    var numerator = 0d;
                    var denominator = 0d;
                    foreach (var index in validIndices)
                    {
                        var residual = Math.Abs(values[index] - location) / scale;
                        var huberWeight = residual <= threshold ? 1d : threshold / residual;
                        var weight = WeightOf(weights, index) * huberWeight;
                        numerator += values[index] * weight;
                        denominator += weight;
                    }
                    if (denominator <= Epsilon) break;
                    var next = numerator / denominator;
                    if (Math.Abs(next - location) <= 1e-12) { location = next; break; }
                    location = next;
                }
            }
            if (scale > Epsilon)
            {
                foreach (var index in validIndices)
                {
                    var limit = threshold * scale;
                    if (Math.Abs(values[index] - location) > limit)
                    {
                        outlier[index] = true;
                        filteredValid[index] = false;
                        anomalies.Add(new ThicknessAnomaly(index, mode + "-outlier",
                            values[index], values[index], limit));
                    }
                }
            }
        }
        else if (mode is "medianwindow" or "median")
        {
            var window = options.WindowSize <= 0 ? 5 : options.WindowSize;
            if (window % 2 == 0) window++;
            window = Math.Max(3, window);
            var half = window / 2;
            var localMedian = new double?[count];
            var validOrder = new List<int>();
            for (var i = 0; i < count; i++)
                if (valid[i] && double.IsFinite(values[i])) validOrder.Add(i);
            var orderPosition = new Dictionary<int, int>();
            for (var p = 0; p < validOrder.Count; p++) orderPosition[validOrder[p]] = p;
            var residuals = new List<double>();
            foreach (var index in validOrder)
            {
                var position = orderPosition[index];
                var windowValues = new List<double>(window);
                for (var offset = -half; offset <= half; offset++)
                {
                    var target = position + offset;
                    if (cyclic && validOrder.Count > 0)
                        target = ((target % validOrder.Count) + validOrder.Count) % validOrder.Count;
                    else if (target < 0 || target >= validOrder.Count) continue;
                    var sampleIndex = validOrder[target];
                    if (!valid[sampleIndex] || !double.IsFinite(values[sampleIndex])) continue;
                    windowValues.Add(values[sampleIndex]);
                }
                if (windowValues.Count == 0) continue;
                windowValues.Sort();
                var median = UnweightedMedian(windowValues.ToArray());
                localMedian[index] = median;
                residuals.Add(values[index] - median);
            }
            var residualMedian = residuals.Count > 0 ? UnweightedMedian(residuals.OrderBy(value => value).ToArray()) : 0;
            var residualMad = residuals.Count > 0
                ? UnweightedMedian(residuals.Select(value => Math.Abs(value - residualMedian)).OrderBy(value => value).ToArray())
                : 0;
            var scale = 1.4826d * residualMad;
            if (scale <= Epsilon)
            {
                var meanResidual = residuals.Count > 0 ? residuals.Average() : 0;
                scale = residuals.Count > 0
                    ? Math.Sqrt(residuals.Average(value => Math.Pow(value - meanResidual, 2)))
                    : 0;
            }
            foreach (var index in validOrder)
            {
                if (localMedian[index] is not { } median) continue;
                var limit = threshold * scale;
                if (scale > Epsilon && Math.Abs(values[index] - median) > limit)
                {
                    outlier[index] = true;
                    filtered[index] = median;
                    anomalies.Add(new ThicknessAnomaly(index, "median-window-outlier",
                        values[index], median, limit));
                }
            }
        }

        var summary = Summarize(filtered, weights, filteredValid);
        var longestValid = LongestRun(weights, filteredValid, cyclic);
        var invalidMask = filteredValid.Select(value => !value).ToArray();
        var longestInvalid = LongestRun(weights, invalidMask, cyclic);
        return new ThicknessFilterResult(summary, rawSummary, values.ToArray(), filtered,
            filteredValid, outlier, anomalies, longestValid, longestInvalid,
            anomalies.Count);
    }

    private static double WeightOf(IReadOnlyList<double> weights, int index)
        => double.IsFinite(weights[index]) && weights[index] > 0 ? weights[index] : 0;

    private static double LongestRun(IReadOnlyList<double> weights, IReadOnlyList<bool> mask, bool cyclic)
    {
        var count = mask.Count;
        if (count == 0) return 0;
        var start = 0;
        if (cyclic)
        {
            var firstFalse = -1;
            for (var i = 0; i < count; i++) if (!mask[i]) { firstFalse = i; break; }
            if (firstFalse < 0)
            {
                var total = 0d;
                for (var i = 0; i < count; i++) total += WeightOf(weights, i);
                return total;
            }
            start = firstFalse;
        }
        var best = 0d;
        var current = 0d;
        var scanned = 0;
        for (var offset = 0; offset < count; offset++)
        {
            var index = start + offset;
            if (index >= count)
            {
                if (!cyclic) break;
                index %= count;
                scanned++;
                if (scanned > count) break;
            }
            if (mask[index])
            {
                current += WeightOf(weights, index);
                if (current > best) best = current;
            }
            else current = 0;
        }
        return best;
    }

    private static double UnweightedMedian(double[] sorted)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    public static ThicknessUncertaintyResult CombineUncertainty(
        double inner, double outer, double sampling, double calibration, double matching = 0)
    {
        double Sanitize(double value) => double.IsFinite(value) && value > 0 ? value : 0;
        var i = Sanitize(inner);
        var o = Sanitize(outer);
        var s = Sanitize(sampling);
        var c = Sanitize(calibration);
        var m = Sanitize(matching);
        var total = Math.Sqrt(i * i + o * o + s * s + c * c + m * m);
        return new ThicknessUncertaintyResult(i, o, s, c, total, 1.959963984540054d * total);
    }
}

internal static class ThicknessPalette
{
    public static string HeatColor(double value)
    {
        // value 0 = thin (red), 0.5 = yellow, 1 = thick (cyan/blue)
        value = Math.Clamp(value, 0, 1);
        if (value < 0.5)
        {
            var t = value / 0.5;
            return Interpolate("#f5222d", "#faad14", t);
        }
        return Interpolate("#faad14", "#13c2c2", (value - 0.5) / 0.5);
    }

    private static string Interpolate(string from, string to, double fraction)
    {
        var a = ParseColor(from);
        var b = ParseColor(to);
        var r = (int)Math.Round(a.R + (b.R - a.R) * fraction);
        var g = (int)Math.Round(a.G + (b.G - a.G) * fraction);
        var bl = (int)Math.Round(a.B + (b.B - a.B) * fraction);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"#{r:x2}{g:x2}{bl:x2}");
    }

    private static (int R, int G, int B) ParseColor(string hex)
        => (Convert.ToInt32(hex.Substring(1, 2), 16), Convert.ToInt32(hex.Substring(3, 2), 16), Convert.ToInt32(hex.Substring(5, 2), 16));
}

internal static class ThicknessCalibration
{
    public static void Validate(VisionTransform2D transform, string name)
    {
        CoordinateValidation.ValidateTransform(transform, name);
        if (!string.Equals(transform.SourceUnit, "px", StringComparison.OrdinalIgnoreCase)
            || string.Equals(transform.TargetUnit, "px", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{name} must map pixel coordinates to a physical unit (sourceUnit=px, targetUnit=physical).");
        if (string.IsNullOrWhiteSpace(transform.TargetUnit))
            throw new InvalidOperationException($"{name} target unit must be non-empty.");
    }

    public static double MapLength(VisionTransform2D? transform, VisionPoint2D start, VisionPoint2D end)
    {
        if (transform is null)
            return MeasurementMath.Hypot(end.X - start.X, end.Y - start.Y);
        var a = transform.Apply(start);
        var b = transform.Apply(end);
        if (!double.IsFinite(a.X) || !double.IsFinite(a.Y) || !double.IsFinite(b.X) || !double.IsFinite(b.Y))
            throw new InvalidOperationException("Calibration transform produced a non-finite point.");
        return MeasurementMath.Hypot(b.X - a.X, b.Y - a.Y);
    }

    public static bool IsSimilarity(VisionTransform2D transform, out double scale)
    {
        scale = 0;
        if (Math.Abs(transform.H20) > 1e-12 || Math.Abs(transform.H21) > 1e-12 || Math.Abs(transform.H22) <= 1e-12)
            return false;
        var h22 = transform.H22;
        var c0x = transform.H00 / h22;
        var c0y = transform.H10 / h22;
        var c1x = transform.H01 / h22;
        var c1y = transform.H11 / h22;
        var n0 = MeasurementMath.Hypot(c0x, c0y);
        var n1 = MeasurementMath.Hypot(c1x, c1y);
        if (n0 <= 1e-12 || n1 <= 1e-12) return false;
        var dot = c0x * c1x + c0y * c1y;
        var scaleTolerance = 1e-7 * Math.Max(1, Math.Max(n0, n1));
        if (Math.Abs(n0 - n1) > scaleTolerance) return false;
        if (Math.Abs(dot) > 1e-7 * Math.Max(1, n0 * n1)) return false;
        scale = n0;
        return double.IsFinite(scale) && scale > 0;
    }

    public static double ScaleEstimate(VisionTransform2D? transform)
    {
        if (transform is null) return 1d;
        if (IsSimilarity(transform, out var similarity)) return similarity;
        var determinant = transform.H00 * transform.H11 - transform.H01 * transform.H10;
        var denominator = Math.Abs(transform.H22) <= 1e-12 ? 1d : Math.Abs(transform.H22);
        var scale = Math.Sqrt(Math.Abs(determinant)) / denominator;
        return double.IsFinite(scale) && scale > 0 ? scale : 1d;
    }
}
