namespace VisionStudio.Engine.Algorithms;

/// <summary>Pure subpixel translation refinement for registration: zero-mean normalized
/// cross-correlation of a template over a small integer window around a known match,
/// then parabolic interpolation of the correlation surface per axis.</summary>
public static class RegistrationRefinement
{
    public sealed record Refinement(double OffsetX, double OffsetY, double PeakScore, bool LocalMaximum, double RecomputedScore);

    public static double Ncc(byte[] image, int imageWidth, byte[] template, int templateWidth, int templateHeight, int originX, int originY)
    {
        var imageHeight = image.Length / imageWidth;
        if (originX < 0 || originY < 0 || originX + templateWidth > imageWidth || originY + templateHeight > imageHeight) return -1;
        double meanT = 0, meanI = 0;
        var count = templateWidth * templateHeight;
        for (var y = 0; y < templateHeight; y++)
        for (var x = 0; x < templateWidth; x++) { meanT += template[y * templateWidth + x]; meanI += image[(originY + y) * imageWidth + originX + x]; }
        meanT /= count; meanI /= count;
        double numerator = 0, sumT = 0, sumI = 0;
        for (var y = 0; y < templateHeight; y++)
        for (var x = 0; x < templateWidth; x++)
        {
            var dt = template[y * templateWidth + x] - meanT;
            var di = image[(originY + y) * imageWidth + originX + x] - meanI;
            numerator += dt * di; sumT += dt * dt; sumI += di * di;
        }
        var denominator = Math.Sqrt(sumT * sumI);
        return denominator < 1e-12 ? -1 : numerator / denominator;
    }

    public static Refinement Refine(byte[] image, int imageWidth, byte[] template, int templateWidth, int templateHeight, int originX, int originY)
    {
        var scores = new double[3, 3];
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
            scores[dy + 1, dx + 1] = Ncc(image, imageWidth, template, templateWidth, templateHeight, originX + dx, originY + dy);
        var peak = scores[1, 1];
        // 只有中心是 3×3 邻域局部最大值时，抛物线插值才有意义；否则峰值在窗口外。
        var localMaximum = true;
        for (var dy = 0; dy < 3 && localMaximum; dy++)
        for (var dx = 0; dx < 3; dx++)
        {
            if (dx == 1 && dy == 1) continue;
            if (scores[dy, dx] > peak + 1e-12) { localMaximum = false; break; }
        }
        if (!localMaximum) return new(0, 0, peak, false, peak);
        var offsetX = Parabola(scores[1, 0], scores[1, 1], scores[1, 2]);
        var offsetY = Parabola(scores[0, 1], scores[1, 1], scores[2, 1]);
        // 修正后必须重算 NCC：抛物线只拟合相关面，不能证明亚像素位置仍满足质量门限。
        var recomputed = NccSubpixel(image, imageWidth, template, templateWidth, templateHeight,
            originX + offsetX, originY + offsetY);
        return new(offsetX, offsetY, peak, true, recomputed);
    }

    /// <summary>Bilinear-sampled NCC at a fractional origin; returns -1 when the window leaves the image.</summary>
    public static double NccSubpixel(byte[] image, int imageWidth, byte[] template, int templateWidth, int templateHeight,
        double originX, double originY)
    {
        var imageHeight = image.Length / imageWidth;
        if (originX < 0 || originY < 0 || originX + templateWidth >= imageWidth || originY + templateHeight >= imageHeight) return -1;
        double meanT = 0, meanI = 0;
        var count = templateWidth * templateHeight;
        for (var y = 0; y < templateHeight; y++)
        for (var x = 0; x < templateWidth; x++)
        {
            meanT += template[y * templateWidth + x];
            meanI += SampleBilinear(image, imageWidth, imageHeight, originX + x, originY + y);
        }
        meanT /= count; meanI /= count;
        double numerator = 0, sumT = 0, sumI = 0;
        for (var y = 0; y < templateHeight; y++)
        for (var x = 0; x < templateWidth; x++)
        {
            var dt = template[y * templateWidth + x] - meanT;
            var di = SampleBilinear(image, imageWidth, imageHeight, originX + x, originY + y) - meanI;
            numerator += dt * di; sumT += dt * dt; sumI += di * di;
        }
        var denominator = Math.Sqrt(sumT * sumI);
        return denominator < 1e-12 ? -1 : numerator / denominator;
    }

    private static double SampleBilinear(byte[] image, int width, int height, double x, double y)
    {
        var x0 = (int)Math.Floor(x); var y0 = (int)Math.Floor(y);
        var fx = x - x0; var fy = y - y0;
        var x1 = Math.Min(width - 1, x0 + 1); var y1 = Math.Min(height - 1, y0 + 1);
        x0 = Math.Clamp(x0, 0, width - 1); y0 = Math.Clamp(y0, 0, height - 1);
        var top = image[y0 * width + x0] * (1 - fx) + image[y0 * width + x1] * fx;
        var bottom = image[y1 * width + x0] * (1 - fx) + image[y1 * width + x1] * fx;
        return top * (1 - fy) + bottom * fy;
    }

    private static double Parabola(double left, double center, double right)
    {
        var denominator = left - 2 * center + right;
        if (Math.Abs(denominator) < 1e-12) return 0;
        return Math.Clamp(0.5 * (left - right) / denominator, -1, 1);
    }
}
