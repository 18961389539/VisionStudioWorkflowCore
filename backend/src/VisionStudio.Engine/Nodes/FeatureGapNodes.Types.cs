using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed class ContourModelDocument
{
    public string Schema { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Backend { get; set; } = "managed";
    public int Samples { get; set; }
    public int SmoothIterations { get; set; }
    public double ResampleStepPx { get; set; } = 1d;
    public string PolarityMode { get; set; } = "any";
    public string Polarity { get; set; } = "positive";
    public int SourcePointCount { get; set; }
    public int ContourPointCount { get; set; }
    public double ValidPointRatio { get; set; } = 1d;
    public double SubpixelQuality { get; set; } = 1d;
    public double MeanRadius { get; set; }
    public double CenterX { get; set; }
    public double CenterY { get; set; }
    public double[] Normalized { get; set; } = [];
    public double[] Angles { get; set; } = [];
    public string Fingerprint { get; set; } = string.Empty;
}
internal readonly record struct ContourSignature(
    double[] Normalized, double[] Angles, VisionPoint2D Center, double MeanRadius,
    int ResampledPointCount = 0, int SourcePointCount = 0, double ValidPointRatio = 1d,
    double SubpixelQuality = 1d, string Polarity = "positive")
{
    public static bool TryCreate(VisionPoint2D[] points, int samples,
        out ContourSignature signature, out string error,
        int smoothIterations = 0, double resampleStepPx = 1d)
    {
        signature = default;
        error = string.Empty;
        if (points is null || points.Length < 3)
        {
            error = "degenerate-contour: at least three distinct points are required";
            return false;
        }
        if (points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
        {
            error = "degenerate-contour: coordinates must be finite";
            return false;
        }
        if (!double.IsFinite(resampleStepPx) || resampleStepPx <= 0)
        {
            error = "degenerate-contour: resampleStepPx must be finite and positive";
            return false;
        }
        if (smoothIterations < 0 || smoothIterations > 20)
        {
            error = "degenerate-contour: smoothIterations must be within 0..20";
            return false;
        }
        // 去除重复点并统计有效点比例：参与建模/匹配的原始点中非重复且有限的点占比。
        var filtered = new List<VisionPoint2D>(points.Length);
        var distinct = new HashSet<(long, long)>();
        foreach (var point in points)
        {
            if (!distinct.Add(((long)Math.Round(point.X * 1e9), (long)Math.Round(point.Y * 1e9)))) continue;
            filtered.Add(point);
        }
        var validPointRatio = Math.Clamp(filtered.Count / (double)points.Length, 0, 1);
        if (filtered.Count < 3)
        {
            error = "degenerate-contour: fewer than three distinct points";
            return false;
        }
        var working = filtered.ToArray();
        for (var iteration = 0; iteration < smoothIterations; iteration++)
        {
            var count = working.Length;
            if (count < 3) break;
            var smoothed = new VisionPoint2D[count];
            for (var index = 0; index < count; index++)
            {
                var previous = working[(index - 1 + count) % count];
                var current = working[index];
                var next = working[(index + 1) % count];
                smoothed[index] = new VisionPoint2D(
                    (previous.X + 2d * current.X + next.X) / 4d,
                    (previous.Y + 2d * current.Y + next.Y) / 4d);
            }
            working = smoothed;
        }

        VisionPoint2D[] resampled;
        try { resampled = ProfileMath.Resample(working, closed: true, step: resampleStepPx, budget: 200000); }
        catch (InvalidOperationException ex)
        {
            error = "degenerate-contour: " + ex.Message;
            return false;
        }
        if (resampled.Length < 4)
        {
            error = "degenerate-contour: resampling produced too few points";
            return false;
        }
        // 亚像素轮廓质量：有效点比例 × 轮廓平滑度（等弧长重采样后的平均转角越小越平滑）。
        double turnSum = 0;
        var turnCount = 0;
        for (var index = 0; index < resampled.Length; index++)
        {
            var previous = resampled[(index - 1 + resampled.Length) % resampled.Length];
            var current = resampled[index];
            var next = resampled[(index + 1) % resampled.Length];
            var ax = current.X - previous.X; var ay = current.Y - previous.Y;
            var bx = next.X - current.X; var by = next.Y - current.Y;
            var al = MeasurementMath.Hypot(ax, ay); var bl = MeasurementMath.Hypot(bx, by);
            if (al <= 1e-9 || bl <= 1e-9) continue;
            var dot = Math.Clamp((ax * bx + ay * by) / (al * bl), -1d, 1d);
            turnSum += Math.Acos(dot);
            turnCount++;
        }
        var meanTurn = turnCount > 0 ? turnSum / turnCount : 0d;
        var smoothness = Math.Clamp(1d - meanTurn / Math.PI, 0, 1);
        var subpixelQuality = Math.Clamp(validPointRatio * smoothness, 0, 1);
        double twiceArea = 0;
        for (var index = 0; index < working.Length; index++)
        {
            var current = working[index];
            var next = working[(index + 1) % working.Length];
            twiceArea += current.X * next.Y - next.X * current.Y;
        }
        var polarity = twiceArea >= 0 ? "positive" : "negative";

        // closed resampling excludes the duplicated endpoint; the cyclic last->first edge must
        // remain comparable to the mean edge. A jump indicates broken/non-closed input geometry.
        var path = resampled.Append(resampled[0]).ToArray();
        var cumulative = new double[path.Length];
        for (var i = 1; i < path.Length; i++)
            cumulative[i] = cumulative[i - 1] + MeasurementMath.Hypot(path[i].X - path[i - 1].X, path[i].Y - path[i - 1].Y);
        var length = cumulative[^1];
        if (!double.IsFinite(length) || length < 1e-6)
        {
            error = "degenerate-contour: perimeter is zero or non-finite";
            return false;
        }
        var meanEdge = length / resampled.Length;
        var closingEdge = MeasurementMath.Hypot(resampled[^1].X - resampled[0].X, resampled[^1].Y - resampled[0].Y);
        if (closingEdge > Math.Max(1e-6, meanEdge * 4))
        {
            error = "degenerate-contour: resampled contour is not continuous at the closing edge";
            return false;
        }

        var centerX = resampled.Average(p => p.X); var centerY = resampled.Average(p => p.Y);
        var radii = new double[samples];
        var xs = new double[samples]; var ys = new double[samples];
        var segment = 1;
        for (var i = 0; i < samples; i++)
        {
            var target = length * i / samples;
            while (segment < path.Length - 1 && cumulative[segment] < target) segment++;
            var span = cumulative[segment] - cumulative[segment - 1];
            var fraction = span > 1e-12 ? (target - cumulative[segment - 1]) / span : 0;
            var x = path[segment - 1].X + fraction * (path[segment].X - path[segment - 1].X);
            var y = path[segment - 1].Y + fraction * (path[segment].Y - path[segment - 1].Y);
            radii[i] = MeasurementMath.Hypot(x - centerX, y - centerY);
            xs[i] = x; ys[i] = y;
        }
        var mean = radii.Average();
        if (!double.IsFinite(mean) || mean < 1e-9)
        {
            error = "degenerate-contour: non-zero extent is required";
            return false;
        }
        var angles = new double[samples];
        for (var i = 0; i < samples; i++)
        {
            var prev = (i - 1 + samples) % samples; var next = (i + 1) % samples;
            angles[i] = Math.Atan2(ys[next] - ys[prev], xs[next] - xs[prev]) * 180 / Math.PI;
        }
        signature = new ContourSignature(radii.Select(r => r / mean).ToArray(), angles,
            new VisionPoint2D(centerX, centerY), mean,
            resampled.Length, points.Length, validPointRatio, subpixelQuality, polarity);
        return true;
    }
}
