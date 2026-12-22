namespace VisionStudio.Algorithms;

/// <summary>沿参考法线的一维边缘定位。灰度已经按法线采样，偏移 0 位于种子点。</summary>
internal static class EdgeProfileLocator
{
    internal readonly struct Hit(bool found, double offset, double contrast, double polarity, bool saturated)
    {
        public bool Found { get; } = found;
        public double Offset { get; } = offset;
        public double Contrast { get; } = contrast;
        public double Polarity { get; } = polarity;
        public bool Saturated { get; } = saturated;
    }

    public static Hit Locate(double[] gray, bool[] defined, bool[] saturated, string method, string polarity,
        bool suppressLighting, double contrastThreshold, double saturationLevel)
    {
        method = method.ToLowerInvariant();
        polarity = polarity.ToLowerInvariant();
        var count = gray.Length;
        var radius = count / 2;
        var values = (double[])gray.Clone();
        if (suppressLighting)
        {
            InpaintSaturated(values, defined, saturated);
            RemoveBackground(values, defined, saturated);
        }
        var gradient = Gradient(values, defined, method);
        if (suppressLighting) Normalize(gradient, values, defined);
        var score = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (!defined[i] || saturated[i] && suppressLighting) continue;
            score[i] = polarity switch
            {
                "darktobright" => gradient[i],
                "brighttodark" => -gradient[i],
                _ => Math.Abs(gradient[i])
            };
        }
        if (method == "canny") SuppressNonMaximum(score);
        var peak = ArgMax(score);
        if (peak < 0 || score[peak] <= 1e-6) return new Hit(false, 0, ContrastAt(values, defined, radius), 0, saturated[radius]);
        double offset = peak - radius;
        if (method is "subpixel" or "gradientpeak") offset += Subpixel(score, peak);
        if (method == "profilefit")
        {
            var fitted = FitLogistic(values, defined, polarity);
            if (!fitted.Found) return new Hit(false, 0, ContrastAt(values, defined, radius), 0, false);
            offset = fitted.Offset;
            peak = Math.Clamp((int)Math.Round(offset + radius, MidpointRounding.AwayFromZero), 0, count - 1);
        }
        var contrast = ContrastAt(values, defined, peak);
        var sign = gradient[Math.Clamp(peak, 0, count - 1)];
        var hot = saturated[Math.Clamp(peak, 0, count - 1)];
        var found = contrastThreshold <= 0 || contrast >= contrastThreshold;
        if (hot && suppressLighting) found = false;
        return new Hit(found, offset, contrast, sign, hot);
    }

    private static void InpaintSaturated(double[] values, bool[] defined, bool[] saturated)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (!saturated[i] || !defined[i]) continue;
            double? left = null;
            double? right = null;
            for (var j = i - 1; j >= 0; j--) if (defined[j] && !saturated[j]) { left = values[j]; break; }
            for (var j = i + 1; j < values.Length; j++) if (defined[j] && !saturated[j]) { right = values[j]; break; }
            values[i] = left is not null && right is not null ? 0.5 * (left.Value + right.Value) : left ?? right ?? values[i];
        }
    }

    private static void RemoveBackground(double[] values, bool[] defined, bool[] saturated)
    {
        double sumT = 0, sumV = 0, sumTT = 0, sumTV = 0;
        var count = 0;
        var quarter = Math.Max(1, values.Length / 5);
        for (var i = 0; i < values.Length; i++)
        {
            if (!defined[i] || saturated[i]) continue;
            if (i >= quarter && i < values.Length - quarter) continue;
            sumT += i; sumV += values[i]; sumTT += i * (double)i; sumTV += i * values[i];
            count++;
        }
        if (count < 2) return;
        double left = 0, right = 0;
        var leftCount = 0;
        var rightCount = 0;
        for (var i = 0; i < quarter; i++)
        {
            if (!defined[i] || saturated[i]) continue;
            left += values[i];
            leftCount++;
        }
        for (var i = values.Length - quarter; i < values.Length; i++)
        {
            if (!defined[i] || saturated[i]) continue;
            right += values[i];
            rightCount++;
        }
        // 剖面两端已经是不同材质时，连线会把真正的边缘当成背景减掉。
        if (leftCount > 0 && rightCount > 0 && Math.Abs(left / leftCount - right / rightCount) > 20) return;
        var denom = count * sumTT - sumT * sumT;
        if (Math.Abs(denom) < 1e-9) return;
        var slope = (count * sumTV - sumT * sumV) / denom;
        var intercept = (sumV - slope * sumT) / count;
        for (var i = 0; i < values.Length; i++) if (defined[i]) values[i] -= intercept + slope * i;
    }

    private static double[] Gradient(double[] values, bool[] defined, string method)
    {
        var gradient = new double[values.Length];
        if (method == "canny") values = Smooth(values, defined);
        for (var i = 1; i < values.Length - 1; i++)
        {
            if (!defined[i] || !defined[i - 1] || !defined[i + 1]) continue;
            gradient[i] = method == "scharr" && i >= 3 && i < values.Length - 3 && defined[i - 3] && defined[i - 2] && defined[i + 2] && defined[i + 3]
                ? (-3 * values[i - 3] - 10 * values[i - 2] - 3 * values[i - 1] + 3 * values[i + 1] + 10 * values[i + 2] + 3 * values[i + 3]) / 32d
                : (values[i + 1] - values[i - 1]) * 0.5;
        }
        return gradient;
    }

    private static double[] Smooth(double[] values, bool[] defined)
    {
        var smoothed = (double[])values.Clone();
        for (var i = 1; i < values.Length - 1; i++)
        {
            if (!defined[i] || !defined[i - 1] || !defined[i + 1]) continue;
            smoothed[i] = (values[i - 1] + 2 * values[i] + values[i + 1]) / 4d;
        }
        return smoothed;
    }

    private static void Normalize(double[] gradient, double[] values, bool[] defined)
    {
        for (var i = 2; i < gradient.Length - 2; i++)
        {
            if (!defined[i]) continue;
            double sum = 0, sum2 = 0; var count = 0;
            for (var k = i - 2; k <= i + 2; k++)
            {
                if (!defined[k]) continue;
                sum += values[k]; sum2 += values[k] * values[k]; count++;
            }
            if (count < 3) continue;
            var variance = Math.Max(0, sum2 / count - Math.Pow(sum / count, 2));
            gradient[i] /= Math.Max(1, Math.Sqrt(variance));
        }
    }

    private static void SuppressNonMaximum(double[] score)
    {
        var copy = (double[])score.Clone();
        for (var i = 1; i < score.Length - 1; i++)
            if (copy[i] < copy[i - 1] || copy[i] < copy[i + 1]) score[i] = 0;
        var high = score.Max() * 0.5;
        if (high <= 0) return;
        var keep = new bool[score.Length];
        for (var i = 0; i < score.Length; i++) keep[i] = score[i] >= high;
        for (var i = 1; i < score.Length - 1; i++)
            if (score[i] >= high * 0.4 && (keep[i - 1] || keep[i + 1])) keep[i] = true;
        for (var i = 0; i < score.Length; i++) if (!keep[i]) score[i] = 0;
    }

    private static int ArgMax(double[] score)
    {
        var best = -1;
        var bestValue = 0d;
        for (var i = 0; i < score.Length; i++)
            if (score[i] > bestValue) { bestValue = score[i]; best = i; }
        return best;
    }

    private static double Subpixel(double[] score, int peak)
    {
        if (peak <= 0 || peak >= score.Length - 1) return 0;
        var y0 = score[peak - 1];
        var y1 = score[peak];
        var y2 = score[peak + 1];
        var denom = y0 - 2 * y1 + y2;
        if (Math.Abs(denom) < 1e-9) return 0;
        return Math.Clamp(0.5 * (y0 - y2) / denom, -1, 1);
    }

    private static Hit FitLogistic(double[] values, bool[] defined, string polarity)
    {
        var best = double.MaxValue;
        var bestOffset = 0d;
        var bestSign = 0d;
        var bestContrast = 0d;
        for (var i = 2; i < values.Length - 2; i++)
        {
            double low = 0, high = 0; var lowCount = 0; var highCount = 0;
            for (var k = 0; k < values.Length; k++)
            {
                if (!defined[k]) continue;
                if (k < i - 1) { low += values[k]; lowCount++; }
                else if (k > i + 1) { high += values[k]; highCount++; }
            }
            if (lowCount == 0 || highCount == 0) continue;
            low /= lowCount; high /= highCount;
            var sign = high - low;
            if (polarity == "darktobright" && sign <= 0) continue;
            if (polarity == "brighttodark" && sign >= 0) continue;
            double error = 0;
            for (var k = 0; k < values.Length; k++)
            {
                if (!defined[k]) continue;
                var model = low + (high - low) / (1 + Math.Exp(-(k - i) / 1.25));
                var delta = values[k] - model;
                error += delta * delta;
            }
            if (error < best) { best = error; bestOffset = i - values.Length / 2d; bestSign = sign; bestContrast = Math.Abs(sign); }
        }
        return best < double.MaxValue / 2 ? new Hit(true, bestOffset, bestContrast, bestSign, false) : default;
    }

    private static double ContrastAt(double[] values, bool[] defined, int center)
    {
        double left = 0, right = 0; var leftCount = 0; var rightCount = 0;
        for (var k = Math.Max(0, center - 3); k <= Math.Min(values.Length - 1, center + 3); k++)
        {
            if (!defined[k] || k == center) continue;
            if (k < center) { left += values[k]; leftCount++; }
            else { right += values[k]; rightCount++; }
        }
        if (leftCount == 0 || rightCount == 0) return 0;
        return Math.Abs(right / rightCount - left / leftCount);
    }
}
