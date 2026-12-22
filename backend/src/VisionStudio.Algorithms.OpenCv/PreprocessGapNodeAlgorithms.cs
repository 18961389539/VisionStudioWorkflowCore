using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class PreprocessGapNodeAlgorithms
{
    internal static double MeasureLocalTileContrast(Mat source, Mat? mask, Rect bounds, int tilesX, int tilesY)
    {
        var gray8 = PreprocessImageHelpers.ToGray8(source, out _, out var owned, null);
        try
        {
            var tw = Math.Max(1, bounds.Width / tilesX);
            var th = Math.Max(1, bounds.Height / tilesY);
            double sumStd = 0;
            int count = 0;
            for (var ty = 0; ty < tilesY; ty++)
            {
                var y0 = bounds.Y + ty * th;
                var h = ty == tilesY - 1 ? bounds.Bottom - y0 : Math.Min(th, bounds.Bottom - y0);
                if (h <= 0) continue;
                for (var tx = 0; tx < tilesX; tx++)
                {
                    var x0 = bounds.X + tx * tw;
                    var w = tx == tilesX - 1 ? bounds.Right - x0 : Math.Min(tw, bounds.Right - x0);
                    if (w <= 0) continue;
                    var tileRect = new Rect(x0, y0, w, h);
                    using var patch = new Mat(gray8, tileRect);
                    using var maskPatch = mask is null ? null : new Mat(mask, tileRect);
                    if (maskPatch is not null && Cv2.CountNonZero(maskPatch) == 0) continue;
                    Scalar mean, std;
                    if (maskPatch is null) Cv2.MeanStdDev(patch, out mean, out std);
                    else Cv2.MeanStdDev(patch, out mean, out std, maskPatch);
                    sumStd += std.Val0;
                    count++;
                }
            }
            return count == 0 ? 0d : sumStd / count;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    internal static double MeasureLabChroma(Mat bgr8, Mat? mask)
    {
        using var lab = new Mat();
        Cv2.CvtColor(bgr8, lab, ColorConversionCodes.BGR2Lab);
        Cv2.Split(lab, out var ch);
        try
        {
            using var a32 = new Mat();
            using var b32 = new Mat();
            ch[1].ConvertTo(a32, MatType.CV_32F, 1d, -128d);
            ch[2].ConvertTo(b32, MatType.CV_32F, 1d, -128d);
            using var chroma = new Mat();
            Cv2.Magnitude(a32, b32, chroma);
            return (mask is null ? Cv2.Mean(chroma) : Cv2.Mean(chroma, mask)).Val0;
        }
        finally
        {
            foreach (var c in ch) c.Dispose();
        }
    }

    internal static Mat CombineMasks(Mat? first, Mat second)
    {
        if (first is null) return second.Clone();
        var combined = new Mat();
        Cv2.BitwiseAnd(first, second, combined);
        return combined;
    }

    internal static (double Snr, double DynamicRange, double BrightnessUniformity, double EdgeDensity, double BlurScore, double TextureStrength, double ColorDeviation)
        MeasureExtendedQuality(Mat prepared8, Mat? mask, double brightness, double contrast, double sharpness, double noiseSigma)
    {
        using var gray = prepared8.Channels() == 1 ? null : new Mat();
        var g = prepared8;
        if (gray is not null)
        {
            Cv2.CvtColor(prepared8, gray, prepared8.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            g = gray;
        }

        double minVal, maxVal;
        if (mask is null) Cv2.MinMaxLoc(g, out minVal, out maxVal);
        else Cv2.MinMaxLoc(g, out minVal, out maxVal, out _, out _, mask);
        var dynamicRange = Math.Max(0d, maxVal - minVal);

        var snr = contrast > 1e-6 ? 20d * Math.Log10(contrast / Math.Max(1e-6, noiseSigma)) : 0d;
        var blurScore = 1d / (1d + Math.Max(0d, sharpness) / 100d);

        // Brightness uniformity: 1 - CV of low-frequency illumination field
        var kSize = Math.Max(3, (Math.Min(g.Width, g.Height) / 4) | 1);
        using var g32 = new Mat();
        g.ConvertTo(g32, MatType.CV_32F);
        using var lowFreq = new Mat();
        Cv2.BoxFilter(g32, lowFreq, MatType.CV_32F, new Size(kSize, kSize));
        Scalar lfMean, lfStd;
        if (mask is null) Cv2.MeanStdDev(lowFreq, out lfMean, out lfStd);
        else Cv2.MeanStdDev(lowFreq, out lfMean, out lfStd, mask);
        var cv = lfMean.Val0 > 1e-6 ? lfStd.Val0 / lfMean.Val0 : 0d;
        var brightnessUniformity = Math.Clamp(1d - cv, 0d, 1d);

        // Edge density & texture strength via Sobel + Laplacian
        using var sx = new Mat();
        using var sy = new Mat();
        Cv2.Sobel(g32, sx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(g32, sy, MatType.CV_32F, 0, 1, 3);
        using var gradMag = new Mat();
        Cv2.Magnitude(sx, sy, gradMag);
        using var edgeMask = new Mat();
        Cv2.Compare(gradMag, Scalar.All(30.0), edgeMask, CmpTypes.GE);
        if (mask is not null) Cv2.BitwiseAnd(edgeMask, mask, edgeMask);
        var validCount = mask is null ? (long)g.Total() : Cv2.CountNonZero(mask);
        var edgeDensity = validCount == 0 ? 0d : (double)Cv2.CountNonZero(edgeMask) / validCount;

        using var lap = new Mat();
        Cv2.Laplacian(g32, lap, MatType.CV_32F, 3);
        using var absLap = new Mat();
        Cv2.Absdiff(lap, Scalar.All(0), absLap);
        var textureStrength = (mask is null ? Cv2.Mean(absLap) : Cv2.Mean(absLap, mask)).Val0;

        var colorDeviation = 0d;
        if (prepared8.Channels() >= 3)
        {
            using var bgr = new Mat();
            var color = prepared8;
            if (prepared8.Channels() == 4)
            {
                Cv2.CvtColor(prepared8, bgr, ColorConversionCodes.BGRA2BGR);
                color = bgr;
            }
            colorDeviation = MeasureLabChroma(color, mask);
        }

        return (snr, dynamicRange, brightnessUniformity, edgeDensity, blurScore, textureStrength, colorDeviation);
    }

    /// <summary>
    /// image.clahe 亮度模式诊断：BGR→Lab 取 L 通道，统计 0/255 饱和像素占 ROI 的比例。
    /// 饱和度裁剪比例只作为算法质量诊断证据，不参与输出修改。
    /// </summary>
    internal static double MeasureLuminanceClipRatio(Mat bgr8, Mat? mask, long roiCount)
    {
        if (roiCount <= 0) return 0;
        using var lab = new Mat();
        Cv2.CvtColor(bgr8, lab, ColorConversionCodes.BGR2Lab);
        using var luminance = new Mat();
        Cv2.ExtractChannel(lab, luminance, 0);
        using var low = new Mat();
        using var high = new Mat();
        Cv2.Compare(luminance, Scalar.All(0), low, CmpTypes.LE);
        Cv2.Compare(luminance, Scalar.All(255), high, CmpTypes.GE);
        using var clipped = new Mat();
        Cv2.BitwiseOr(low, high, clipped);
        if (mask is not null) Cv2.BitwiseAnd(clipped, mask, clipped);
        return Cv2.CountNonZero(clipped) / (double)roiCount;
    }
}
