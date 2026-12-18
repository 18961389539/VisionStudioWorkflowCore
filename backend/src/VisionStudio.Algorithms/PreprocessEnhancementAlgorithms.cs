using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class PreprocessEnhancementAlgorithms
{
    internal sealed record QualityMetrics(
        double Brightness, double Contrast, double Sharpness, double NoiseSigma,
        double SaturationRatio, double DarkRatio, double Entropy, long PixelCount);

    internal static Mat Clahe(Mat source, Mat? mask, double clipLimit, int tilesX, int tilesY, string colorMode)
    {
        // 常量图（单值平场、全黑/全白）没有可分配的动态范围：OpenCV 的 CLAHE 对退化直方图
        // 会把整幅推到 255，等于把平场放大成饱和噪声。这种情况直接恒等返回。
        using (var probe = new Mat())
        {
            // 常量判定要看真正的处理输入：3 通道源在任何 colorMode 下都先塌成单通道；
            // 单通道源本身就是灰度，不能再做 BGR2GRAY（OpenCV 会直接报通道数非法）。
            var toGray = source.Channels() != 1;
            var uniform = source;
            if (toGray) { Cv2.CvtColor(source, probe, ColorConversionCodes.BGR2GRAY); uniform = probe; }
            double minimum;
            double maximum;
            if (mask is null) Cv2.MinMaxLoc(uniform, out minimum, out maximum);
            else Cv2.MinMaxLoc(uniform, out minimum, out maximum, out _, out _, mask);
            if (Math.Abs(maximum - minimum) < 1e-12)
                return ReferenceEquals(uniform, source) ? source.Clone() : uniform.Clone();
        }
        using var clahe = CLAHE.Create(clipLimit, new Size(tilesX, tilesY));
        if (source.Channels() == 1 || colorMode == "gray")
        {
            using var gray = new Mat();
            var input = source;
            if (source.Channels() != 1)
            {
                Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
                input = gray;
            }
            Mat? enhanced = new Mat();
            try
            {
                clahe.Apply(input, enhanced);
                var result = PreprocessGapMath.Composite(enhanced, input, mask);
                enhanced = null;
                return result;
            }
            finally { enhanced?.Dispose(); }
        }

        using var lab = new Mat();
        Cv2.CvtColor(source, lab, ColorConversionCodes.BGR2Lab);
        Cv2.Split(lab, out var channels);
        using var restored = new Mat();
        try
        {
            clahe.Apply(channels[0], channels[0]);
            Cv2.Merge(channels, restored);
        }
        finally { foreach (var channel in channels) channel.Dispose(); }

        Mat? bgr = new Mat();
        try
        {
            Cv2.CvtColor(restored, bgr, ColorConversionCodes.Lab2BGR);
            var result = PreprocessGapMath.Composite(bgr, source, mask);
            bgr = null;
            return result;
        }
        finally { bgr?.Dispose(); }
    }

    internal sealed record PolarUnwrapResult(Mat Image, Mat ValidMask, double ValidRatio, long OutOfBoundsSamples);

    internal static PolarUnwrapResult UnwrapPolar(
        Mat source, double centerX, double centerY, double inner, double outer,
        double startAngle, double sweep, string direction, int radial, int angular,
        InterpolationFlags interpolation, CancellationToken cancellationToken)
    {
        var band = outer - inner;
        // Image coordinates are y-down: increasing atan2(y, x) is clockwise.
        var sign = direction == "clockwise" ? 1 : -1;
        var mapX = new float[(long)angular * radial];
        var mapY = new float[mapX.Length];
        for (var y = 0; y < radial; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var radius = inner + band * (y + .5) / radial;
            for (var x = 0; x < angular; x++)
            {
                var angle = (startAngle + sign * sweep * (x + .5) / angular) * Math.PI / 180;
                mapX[y * angular + x] = (float)(centerX + radius * Math.Cos(angle));
                mapY[y * angular + x] = (float)(centerY + radius * Math.Sin(angle));
            }
        }

        using var mapMatX = new Mat(radial, angular, MatType.CV_32FC1);
        using var mapMatY = new Mat(radial, angular, MatType.CV_32FC1);
        Marshal.Copy(mapX, 0, mapMatX.Data, mapX.Length);
        Marshal.Copy(mapY, 0, mapMatY.Data, mapY.Length);
        var validity = new Mat(radial, angular, MatType.CV_8UC1);
        var output = new Mat();
        try
        {
            // replicate 会把图外反射值伪装成有效像素；改用常量 0 并输出真实掩膜。
            Cv2.Remap(source, output, mapMatX, mapMatY, interpolation, BorderTypes.Constant, Scalar.All(0));
            cancellationToken.ThrowIfCancellationRequested();
            var valid = new byte[mapX.Length];
            long outOfBounds = 0;
            for (var index = 0; index < mapX.Length; index++)
            {
                var x = mapX[index];
                var y = mapY[index];
                if (!(x >= 0 && y >= 0 && x <= source.Width - 1 && y <= source.Height - 1))
                {
                    outOfBounds++;
                    continue;
                }
                valid[index] = 255;
            }
            validity.SetArray(valid);
            var ratio = mapX.Length == 0 ? 0 : (mapX.Length - outOfBounds) / (double)mapX.Length;
            return new PolarUnwrapResult(output, validity, ratio, outOfBounds);
        }
        catch
        {
            validity.Dispose();
            output.Dispose();
            throw;
        }
    }

    internal static Mat NonLocalMeans(
        Mat source, bool color, double h, double hColor, int templateWindowSize, int searchWindowSize,
        Rect? filterRegion, CancellationToken cancellationToken)
    {
        var region = filterRegion is { } bounds && bounds.Width > 0 && bounds.Height > 0
            ? bounds
            : new Rect(0, 0, source.Width, source.Height);
        var isSubRegion = region.X > 0 || region.Y > 0 || region.Width < source.Width || region.Height < source.Height;

        // 大图按精确 NLM 依赖半径分条带处理，条带之间检查取消令牌，避免单次 C++ 调用长期阻塞超时。
        const int StripHeight = 256;
        const int TiledPixelThreshold = 262_144;
        if (region.Height > StripHeight && (long)region.Width * region.Height > TiledPixelThreshold)
        {
            var halo = (searchWindowSize - 1) / 2 + (templateWindowSize - 1) / 2;
            var output = source.Clone();
            try
            {
                for (var y = region.Y; y < region.Bottom; y += StripHeight)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var stripEnd = Math.Min(region.Bottom, y + StripHeight);
                    var padTop = Math.Max(0, y - halo);
                    var padBottom = Math.Min(source.Height, stripEnd + halo);
                    var paddedRect = new Rect(region.X, padTop, region.Width, padBottom - padTop);
                    using var inputStrip = new Mat(source, paddedRect);
                    using var filteredStrip = new Mat();
                    if (color)
                        Cv2.FastNlMeansDenoisingColored(inputStrip, filteredStrip, (float)h, (float)hColor, templateWindowSize, searchWindowSize);
                    else
                        Cv2.FastNlMeansDenoising(inputStrip, filteredStrip, (float)h, templateWindowSize, searchWindowSize);
                    cancellationToken.ThrowIfCancellationRequested();

                    var localY = y - padTop;
                    var copyHeight = stripEnd - y;
                    using var validSlice = new Mat(filteredStrip, new Rect(0, localY, region.Width, copyHeight));
                    using var dstSlice = new Mat(output, new Rect(region.X, y, region.Width, copyHeight));
                    validSlice.CopyTo(dstSlice);
                }
                return output;
            }
            catch { output.Dispose(); throw; }
        }

        if (isSubRegion)
        {
            using var input = new Mat(source, region);
            using var filtered = new Mat();
            if (color)
                Cv2.FastNlMeansDenoisingColored(input, filtered, (float)h, (float)hColor, templateWindowSize, searchWindowSize);
            else
                Cv2.FastNlMeansDenoising(input, filtered, (float)h, templateWindowSize, searchWindowSize);
            cancellationToken.ThrowIfCancellationRequested();
            var output = source.Clone();
            try
            {
                using var outputView = new Mat(output, region);
                filtered.CopyTo(outputView);
                cancellationToken.ThrowIfCancellationRequested();
                return output;
            }
            catch { output.Dispose(); throw; }
        }

        var full = new Mat();
        try
        {
            if (color)
                Cv2.FastNlMeansDenoisingColored(source, full, (float)h, (float)hColor, templateWindowSize, searchWindowSize);
            else
                Cv2.FastNlMeansDenoising(source, full, (float)h, templateWindowSize, searchWindowSize);
            cancellationToken.ThrowIfCancellationRequested();
            return full;
        }
        catch { full.Dispose(); throw; }
    }

    internal static Mat Bilateral(
        Mat source, Mat? mask, int diameter, double sigmaColor, double sigmaSpace, CancellationToken cancellationToken,
        Rect? filterRegion = null)
    {
        if (filterRegion is { } bounds && bounds.Width > 0 && bounds.Height > 0
            && (bounds.Width < source.Width || bounds.Height < source.Height))
        {
            // ROI + halo：只对裁剪块做双边滤波，再把块内 ROI 像素写回源图副本。
            // halo 由调用方保证覆盖滤波半径，块边界处的 reflect101 不会污染 ROI 内部结果。
            using var input = new Mat(source, bounds);
            using var filtered = new Mat();
            Cv2.BilateralFilter(input, filtered, diameter, sigmaColor, sigmaSpace);
            cancellationToken.ThrowIfCancellationRequested();
            var output = source.Clone();
            try
            {
                using var outputView = new Mat(output, bounds);
                if (mask is null)
                {
                    filtered.CopyTo(outputView);
                }
                else
                {
                    using var maskPart = new Mat(mask, bounds);
                    filtered.CopyTo(outputView, maskPart);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return output;
            }
            catch { output.Dispose(); throw; }
        }

        Mat? full = new Mat();
        try
        {
            Cv2.BilateralFilter(source, full, diameter, sigmaColor, sigmaSpace);
            cancellationToken.ThrowIfCancellationRequested();
            var output = PreprocessGapMath.Composite(full, source, mask);
            full = null;
            return output;
        }
        finally { full?.Dispose(); }
    }

    internal static QualityMetrics MeasureQuality(Mat source, Mat? mask, double saturation, double dark)
    {
        using var gray = source.Channels() == 3 ? new Mat() : source.Clone();
        if (source.Channels() == 3) Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        var effectiveMask = mask is not null && !mask.Empty() ? mask : null;
        var pixelCount = PreprocessGapMath.MaskedCount(effectiveMask, (long)gray.Rows * gray.Cols);
        if (pixelCount <= 0) throw new InvalidOperationException("image.qualityMetrics ROI selects no pixels.");
        var brightness = PreprocessGapMath.MeanOf(gray, effectiveMask);
        var histogram = PreprocessGapMath.Histogram(gray, effectiveMask);
        var contrast = PreprocessGapMath.Percentile(histogram, pixelCount, 95) - PreprocessGapMath.Percentile(histogram, pixelCount, 5);
        var entropy = PreprocessGapMath.Entropy(histogram, pixelCount);

        using var gx = new Mat(); using var gy = new Mat();
        Cv2.Sobel(gray, gx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(gray, gy, MatType.CV_32F, 0, 1, 3);
        using var gx2 = new Mat(); using var gy2 = new Mat(); using var energy = new Mat();
        Cv2.Multiply(gx, gx, gx2); Cv2.Multiply(gy, gy, gy2); Cv2.Add(gx2, gy2, energy);
        var sharpness = PreprocessGapMath.MeanOf(energy, effectiveMask);
        using var laplacian = new Mat();
        Cv2.Laplacian(gray, laplacian, MatType.CV_32F, 3);
        using var absolute = new Mat();
        Cv2.Absdiff(laplacian, Scalar.All(0), absolute);
        // For the 3x3 Laplacian, E|L| = sqrt(20) * sqrt(2/pi) * sigma.
        var noiseSigma = PreprocessGapMath.MeanOf(absolute, effectiveMask) / (Math.Sqrt(2 / Math.PI) * Math.Sqrt(20));
        var saturationRatio = PreprocessGapMath.CountAtLeast(gray, effectiveMask, saturation) / (double)pixelCount;
        var darkRatio = PreprocessGapMath.CountAtMost(gray, effectiveMask, dark) / (double)pixelCount;
        return new QualityMetrics(brightness, contrast, sharpness, noiseSigma, saturationRatio, darkRatio, entropy, pixelCount);
    }

    internal static Mat MixChannels(Mat source, double[] weights, double offset)
    {
        var kernel = new float[weights.Length];
        for (var i = 0; i < weights.Length; i++) kernel[i] = (float)weights[i];
        using var kernelMat = new Mat(1, weights.Length, MatType.CV_32FC1);
        Marshal.Copy(kernel, 0, kernelMat.Data, kernel.Length);
        using var mixed = new Mat();
        Cv2.Transform(source, mixed, kernelMat);
        var output = new Mat();
        try { mixed.ConvertTo(output, MatType.CV_8U, 1, offset); return output; }
        catch { output.Dispose(); throw; }
    }
}
