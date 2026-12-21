using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// match.modelQuality 的模板图像质量评估算法：对比度、边缘、梯度方向、熵、唯一性、对称性、
/// 背景泄漏、边界截断、模糊度、过曝/欠曝等；不涉及节点参数与端口契约。
/// </summary>
internal static class TemplateQualityAlgorithms
{
    internal sealed record TemplateQualityMetrics(
        int Width, int Height, int PixelCount,
        double Mean, double Std, double Min, double Max, double DynamicRange,
        double ContrastScore,
        double EdgeDensity, int EdgeCount,
        double[] GradientDirectionHistogram, double GradientDirectionEntropy,
        double GradientDirectionPeakRatio, double GradientDirectionDominantDeg,
        double TextureEntropy, double TextureEntropyNormalized,
        double UniquenessScore, double RepeatedTextureScore, double SelfSimilarityMax,
        int SelfSimilarityShiftX, int SelfSimilarityShiftY, int RepeatedPeakCount,
        double SymmetryRisk, double SymmetryScore,
        double BackgroundLeakage, double ForegroundRatio,
        double BorderTruncationRisk, double BorderTouchRatio, double BorderEdgeDensity, bool BorderTruncated,
        double BlurScore, double Sharpness, bool IsBlurry,
        double OverexposedRatio, double UnderexposedRatio, double SaturationRatio,
        double[] FeatureVector);

    internal static TemplateQualityMetrics Measure(
        Mat gray, double edgeContrast, double saturationLow, double saturationHigh,
        double borderTruncationThreshold, double blurThreshold, CancellationToken cancellationToken)
    {
        if (gray is null || gray.Empty() || gray.Type() != MatType.CV_8UC1)
            throw new ArgumentException("Template quality metrics require a non-empty 8-bit grayscale image.");
        Mat? resized = null;
        Mat? cloned = null;
        try
        {
            var working = gray;
            var maxDimension = Math.Max(gray.Width, gray.Height);
            if (maxDimension > 512)
            {
                var scale = 512.0 / maxDimension;
                var width = Math.Max(1, (int)Math.Round(gray.Width * scale));
                var height = Math.Max(1, (int)Math.Round(gray.Height * scale));
                resized = new Mat();
                Cv2.Resize(gray, resized, new Size(width, height), 0, 0, InterpolationFlags.Area);
                working = resized;
            }
            if (!working.IsContinuous())
            {
                cloned = working.Clone();
                working = cloned;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var width0 = working.Width;
            var height0 = working.Height;
            var pixelCount = width0 * height0;
            working.GetArray(out byte[] pixels);
            var histogram = new int[256];
            long sum = 0;
            double sumSquares = 0;
            var min = 255;
            var max = 0;
            for (var i = 0; i < pixels.Length; i++)
            {
                var value = pixels[i];
                histogram[value]++;
                sum += value;
                sumSquares += value * value;
                if (value < min) min = value;
                if (value > max) max = value;
            }
            var mean = sum / (double)pixelCount;
            var variance = Math.Max(0d, sumSquares / pixelCount - mean * mean);
            var std = Math.Sqrt(variance);
            var p5 = Percentile(histogram, pixelCount, 0.05);
            var p95 = Percentile(histogram, pixelCount, 0.95);
            var dynamicRange = Math.Max(0d, p95 - p5);
            var contrastScore = Math.Clamp(0.6 * std / 64.0 + 0.4 * dynamicRange / 255.0, 0d, 1d);
            var entropy = 0d;
            for (var i = 0; i < 256; i++)
            {
                if (histogram[i] == 0) continue;
                var p = histogram[i] / (double)pixelCount;
                entropy -= p * Math.Log2(p);
            }
            var entropyNormalized = Math.Clamp(entropy / 8.0, 0d, 1d);

            var overexposed = 0;
            var underexposed = 0;
            for (var i = 0; i < pixels.Length; i++)
            {
                if (pixels[i] >= saturationHigh) overexposed++;
                else if (pixels[i] <= saturationLow) underexposed++;
            }
            var overexposedRatio = overexposed / (double)pixelCount;
            var underexposedRatio = underexposed / (double)pixelCount;
            var saturationRatio = Math.Clamp(overexposedRatio + underexposedRatio, 0d, 1d);

            cancellationToken.ThrowIfCancellationRequested();
            using var gray32 = new Mat();
            working.ConvertTo(gray32, MatType.CV_32FC1);
            using var gx = new Mat();
            using var gy = new Mat();
            Cv2.Sobel(gray32, gx, MatType.CV_32FC1, 1, 0, 3);
            Cv2.Sobel(gray32, gy, MatType.CV_32FC1, 0, 1, 3);
            using var magnitude = new Mat();
            Cv2.Magnitude(gx, gy, magnitude);
            gx.GetArray(out float[] gxValues);
            gy.GetArray(out float[] gyValues);
            magnitude.GetArray(out float[] magnitudeValues);
            var bins = new double[8];
            var edgeCount = 0;
            double sharpnessSum = 0;
            var threshold = Math.Max(1e-6, edgeContrast);
            for (var i = 0; i < pixels.Length; i++)
            {
                var dx = gxValues[i];
                var dy = gyValues[i];
                sharpnessSum += dx * dx + dy * dy;
                var mag = magnitudeValues[i];
                if (!double.IsFinite(mag) || mag < threshold) continue;
                edgeCount++;
                var angle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                if (angle < 0) angle += 180.0;
                if (angle >= 180.0) angle -= 180.0;
                var bin = Math.Clamp((int)(angle / 22.5), 0, 7);
                bins[bin]++;
            }
            var edgeDensity = edgeCount / (double)pixelCount;
            var directionHistogram = new double[8];
            var directionEntropy = 0d;
            var peakBin = 0;
            for (var i = 0; i < 8; i++)
            {
                directionHistogram[i] = edgeCount > 0 ? bins[i] / edgeCount : 0;
                if (directionHistogram[i] > directionHistogram[peakBin]) peakBin = i;
                if (directionHistogram[i] > 0) directionEntropy -= directionHistogram[i] * Math.Log2(directionHistogram[i]);
            }
            var directionEntropyNormalized = Math.Clamp(directionEntropy / Math.Log2(8), 0d, 1d);
            var directionPeakRatio = edgeCount > 0 ? directionHistogram[peakBin] : 0d;
            var directionDominantDeg = (peakBin + 0.5) * 22.5;
            var sharpness = sharpnessSum / Math.Max(1, pixels.Length);
            var blurScore = 1d / (1d + Math.Max(0d, sharpness) / 100d);
            var isBlurry = blurScore > blurThreshold;

            var symmetryRisk = MeasureSymmetry(working, pixels, cancellationToken);
            var symmetryScore = symmetryRisk;

            cancellationToken.ThrowIfCancellationRequested();
            var (uniqueness, repeated, selfMax, shiftX, shiftY, peakCount) = MeasureUniqueness(magnitude, width0, height0, cancellationToken);
            var (backgroundLeakage, borderTouchRatio, borderEdgeDensity, borderTruncated) =
                MeasureBackgroundAndBorder(pixels, width0, height0, magnitudeValues, threshold, borderTruncationThreshold, cancellationToken);

            var featureVector = new double[17];
            featureVector[0] = contrastScore;
            featureVector[1] = Math.Clamp(edgeDensity, 0d, 1d);
            featureVector[2] = entropyNormalized;
            featureVector[3] = blurScore;
            featureVector[4] = saturationRatio;
            featureVector[5] = uniqueness;
            featureVector[6] = symmetryRisk;
            for (var i = 0; i < 8; i++) featureVector[7 + i] = directionHistogram[i];
            featureVector[15] = mean / 255.0;
            featureVector[16] = Math.Clamp(std / 127.5, 0d, 1d);

            return new TemplateQualityMetrics(
                width0, height0, pixelCount, mean, std, min, max, dynamicRange, contrastScore,
                edgeDensity, edgeCount, directionHistogram, directionEntropyNormalized, directionPeakRatio, directionDominantDeg,
                entropy, entropyNormalized, uniqueness, repeated, selfMax, shiftX, shiftY, peakCount,
                symmetryRisk, symmetryScore, backgroundLeakage, 1 - backgroundLeakage,
                Math.Clamp(Math.Max(borderTouchRatio, borderEdgeDensity), 0d, 1d), borderTouchRatio, borderEdgeDensity, borderTruncated,
                blurScore, sharpness, isBlurry, overexposedRatio, underexposedRatio, saturationRatio, featureVector);
        }
        finally
        {
            resized?.Dispose();
            cloned?.Dispose();
        }
    }

    internal static double Correlation(Mat templateGray, Mat sampleGray, CancellationToken cancellationToken)
    {
        if (templateGray.Empty() || sampleGray.Empty()) return 0;
        Mat? resized = null;
        Mat? templateClone = null;
        Mat? sampleClone = null;
        try
        {
            var template = templateGray;
            if (!template.IsContinuous())
            {
                templateClone = template.Clone();
                template = templateClone;
            }
            var sample = sampleGray;
            if (sample.Width != template.Width || sample.Height != template.Height)
            {
                resized = new Mat();
                Cv2.Resize(sampleGray, resized, new Size(template.Width, template.Height), 0, 0, InterpolationFlags.Area);
                sample = resized;
            }
            if (!sample.IsContinuous())
            {
                sampleClone = sample.Clone();
                sample = sampleClone;
            }
            cancellationToken.ThrowIfCancellationRequested();
            template.GetArray(out byte[] a);
            sample.GetArray(out byte[] b);
            return NormalizedCorrelation(a, b);
        }
        finally
        {
            resized?.Dispose();
            templateClone?.Dispose();
            sampleClone?.Dispose();
        }
    }

    private static double MeasureSymmetry(Mat working, byte[] pixels, CancellationToken cancellationToken)
    {
        var best = 0d;
        foreach (var mode in new[] { FlipMode.Y, FlipMode.X, FlipMode.XY })
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var flipped = new Mat();
            Cv2.Flip(working, flipped, mode);
            if (!flipped.IsContinuous()) continue;
            flipped.GetArray(out byte[] flippedBytes);
            var correlation = NormalizedCorrelation(pixels, flippedBytes);
            if (correlation > best) best = correlation;
        }
        return Math.Clamp(best, 0d, 1d);
    }

    private static (double Uniqueness, double Repeated, double SelfMax, int ShiftX, int ShiftY, int PeakCount) MeasureUniqueness(
        Mat magnitude, int width, int height, CancellationToken cancellationToken)
    {
        Cv2.MeanStdDev(magnitude, out _, out var magnitudeStd);
        if (magnitudeStd.Val0 < 1e-6)
            return (0d, 1d, 1d, 0, 0, 0);
        Mat? resized = null;
        try
        {
            var map = magnitude;
            var maxDimension = Math.Max(width, height);
            if (maxDimension > 96)
            {
                var scale = 96.0 / maxDimension;
                var w = Math.Max(1, (int)Math.Round(width * scale));
                var h = Math.Max(1, (int)Math.Round(height * scale));
                resized = new Mat();
                Cv2.Resize(magnitude, resized, new Size(w, h), 0, 0, InterpolationFlags.Area);
                map = resized;
            }
            map.GetArray(out float[] values);
            var mapWidth = map.Width;
            var mapHeight = map.Height;
            var total = (double)mapWidth * mapHeight;
            var maxShiftX = mapWidth / 2;
            var maxShiftY = mapHeight / 2;
            var gridWidth = maxShiftX * 2 + 1;
            var gridHeight = maxShiftY * 2 + 1;
            var grid = new float[gridWidth * gridHeight];
            Array.Fill(grid, float.NegativeInfinity);
            for (var dy = -maxShiftY; dy <= maxShiftY; dy++)
            {
                if ((dy & 7) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (var dx = -maxShiftX; dx <= maxShiftX; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var overlapWidth = mapWidth - Math.Abs(dx);
                    var overlapHeight = mapHeight - Math.Abs(dy);
                    if (overlapWidth <= 0 || overlapHeight <= 0) continue;
                    var n = (double)overlapWidth * overlapHeight;
                    if (n < total * 0.25) continue;
                    var startX = Math.Max(0, -dx);
                    var startY = Math.Max(0, -dy);
                    var endX = Math.Min(mapWidth, mapWidth - dx);
                    var endY = Math.Min(mapHeight, mapHeight - dy);
                    double sumA = 0, sumB = 0, sumAA = 0, sumBB = 0, sumAB = 0;
                    for (var y = startY; y < endY; y++)
                    {
                        var rowA = y * mapWidth;
                        var rowB = (y + dy) * mapWidth + dx;
                        for (var x = startX; x < endX; x++)
                        {
                            var a = values[rowA + x];
                            var b = values[rowB + x];
                            sumA += a;
                            sumB += b;
                            sumAA += a * a;
                            sumBB += b * b;
                            sumAB += a * b;
                        }
                    }
                    var numerator = n * sumAB - sumA * sumB;
                    var denominator = Math.Sqrt(Math.Max(0d, n * sumAA - sumA * sumA)) *
                                      Math.Sqrt(Math.Max(0d, n * sumBB - sumB * sumB));
                    if (denominator < 1e-9) continue;
                    grid[(dy + maxShiftY) * gridWidth + (dx + maxShiftX)] = (float)Math.Clamp(numerator / denominator, -1d, 1d);
                }
            }
            var localPeaks = new List<(float Value, int X, int Y)>();
            for (var gy = 1; gy < gridHeight - 1; gy++)
            {
                var dy = gy - maxShiftY;
                for (var gx = 1; gx < gridWidth - 1; gx++)
                {
                    var dx = gx - maxShiftX;
                    if (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1) continue;
                    var value = grid[gy * gridWidth + gx];
                    if (!float.IsFinite(value) || value <= 0.05f) continue;
                    var isPeak = true;
                    for (var ny = -1; ny <= 1 && isPeak; ny++)
                        for (var nx = -1; nx <= 1; nx++)
                        {
                            if (nx == 0 && ny == 0) continue;
                            var neighbor = grid[(gy + ny) * gridWidth + gx + nx];
                            if (float.IsFinite(neighbor) && neighbor > value)
                            {
                                isPeak = false;
                                break;
                            }
                        }
                    if (isPeak) localPeaks.Add((value, dx, dy));
                }
            }
            double maxValue = 0;
            var maxX = 0;
            var maxY = 0;
            if (localPeaks.Count > 0)
            {
                var best = localPeaks.MaxBy(peak => peak.Value);
                maxValue = best.Value;
                maxX = best.X;
                maxY = best.Y;
            }
            var selfMax = Math.Clamp(maxValue, 0d, 1d);
            var peakThreshold = Math.Max(0.5, selfMax * 0.8);
            var peakCount = localPeaks.Count(peak => peak.Value >= peakThreshold);
            var uniqueness = Math.Clamp(1d - selfMax, 0d, 1d);
            var repeated = Math.Clamp(selfMax * 0.7 + Math.Min(1d, peakCount / 4.0) * 0.3, 0d, 1d);
            return (uniqueness, repeated, selfMax, maxX, maxY, peakCount);
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private static (double Leakage, double BorderTouch, double BorderEdgeDensity, bool BorderTruncated) MeasureBackgroundAndBorder(
        byte[] pixels, int width, int height, float[] magnitude, double edgeThreshold, double borderThreshold, CancellationToken cancellationToken)
    {
        var borderCount = 0;
        var borderHistogram = new int[256];
        void VisitBorder(int x, int y)
        {
            var index = y * width + x;
            borderCount++;
            borderHistogram[pixels[index]]++;
        }
        for (var x = 0; x < width; x++)
        {
            VisitBorder(x, 0);
            if (height > 1) VisitBorder(x, height - 1);
        }
        for (var y = 1; y < height - 1; y++)
        {
            VisitBorder(0, y);
            if (width > 1) VisitBorder(width - 1, y);
        }
        var dominant = 0;
        for (var i = 1; i < 256; i++)
            if (borderHistogram[i] > borderHistogram[dominant]) dominant = i;
        const int tolerance = 16;
        var background = new bool[pixels.Length];
        var queue = new int[pixels.Length];
        var head = 0;
        var tail = 0;
        void Seed(int index)
        {
            if (background[index] || Math.Abs(pixels[index] - dominant) > tolerance) return;
            background[index] = true;
            queue[tail++] = index;
        }
        for (var x = 0; x < width; x++)
        {
            Seed(x);
            if (height > 1) Seed((height - 1) * width + x);
        }
        for (var y = 1; y < height - 1; y++)
        {
            Seed(y * width);
            if (width > 1) Seed(y * width + width - 1);
        }
        while (head < tail)
        {
            if ((head & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            var index = queue[head++];
            var x = index % width;
            var y = index / width;
            if (x > 0) Seed(index - 1);
            if (x + 1 < width) Seed(index + 1);
            if (y > 0) Seed(index - width);
            if (y + 1 < height) Seed(index + width);
        }
        var leakage = tail / (double)pixels.Length;
        var borderForeground = 0;
        var borderEdges = 0;
        void CheckBorder(int x, int y)
        {
            var index = y * width + x;
            if (Math.Abs(pixels[index] - dominant) > tolerance) borderForeground++;
            if (magnitude[index] >= edgeThreshold) borderEdges++;
        }
        for (var x = 0; x < width; x++)
        {
            CheckBorder(x, 0);
            if (height > 1) CheckBorder(x, height - 1);
        }
        for (var y = 1; y < height - 1; y++)
        {
            CheckBorder(0, y);
            if (width > 1) CheckBorder(width - 1, y);
        }
        var touchRatio = borderCount > 0 ? borderForeground / (double)borderCount : 0d;
        var borderEdgeDensity = borderCount > 0 ? borderEdges / (double)borderCount : 0d;
        var risk = Math.Max(touchRatio, borderEdgeDensity);
        return (Math.Clamp(leakage, 0d, 1d), Math.Clamp(touchRatio, 0d, 1d), Math.Clamp(borderEdgeDensity, 0d, 1d), risk > borderThreshold);
    }

    private static double NormalizedCorrelation(byte[] a, byte[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        var n = a.Length;
        double sumA = 0, sumB = 0, sumAA = 0, sumBB = 0, sumAB = 0;
        for (var i = 0; i < n; i++)
        {
            double x = a[i];
            double y = b[i];
            sumA += x;
            sumB += y;
            sumAA += x * x;
            sumBB += y * y;
            sumAB += x * y;
        }
        var numerator = n * sumAB - sumA * sumB;
        var denominator = Math.Sqrt(Math.Max(0d, n * sumAA - sumA * sumA)) * Math.Sqrt(Math.Max(0d, n * sumBB - sumB * sumB));
        if (denominator < 1e-9)
            return Math.Abs(sumA - sumB) < 1e-9 ? 1d : 0d;
        return Math.Clamp(numerator / denominator, -1d, 1d);
    }

    private static double Percentile(int[] histogram, int pixelCount, double percentile)
    {
        if (pixelCount <= 0) return 0;
        var target = Math.Clamp((int)Math.Ceiling(percentile * pixelCount), 1, pixelCount);
        var cumulative = 0;
        for (var i = 0; i < histogram.Length; i++)
        {
            cumulative += histogram[i];
            if (cumulative >= target) return i;
        }
        return 255;
    }
}
