using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class PreprocessEnhancementAlgorithms
{
    internal sealed record QualityMetrics(
        double Brightness, double Contrast, double Sharpness, double NoiseSigma,
        double SaturationRatio, double DarkRatio, double Entropy, long PixelCount);

    internal static Mat Clahe(Mat source, Mat? mask, double clipLimit, int tilesX, int tilesY, string colorMode, int? inputBitDepth = null)
    {
        // 常量图或动态范围极小的均匀平场：避免 OpenCV CLAHE 把平坦区域噪声放大成饱和伪影。
        using (var probe = new Mat())
        {
            var toGray = source.Channels() != 1;
            var uniform = source;
            if (toGray) { Cv2.CvtColor(source, probe, ColorConversionCodes.BGR2GRAY); uniform = probe; }
            double minimum;
            double maximum;
            if (mask is null) Cv2.MinMaxLoc(uniform, out minimum, out maximum);
            else Cv2.MinMaxLoc(uniform, out minimum, out maximum, out _, out _, mask);
            var minRange = source.Depth() == MatType.CV_16U ? 2d : 1e-12;
            if (Math.Abs(maximum - minimum) < minRange)
                return (source.Channels() != 1 && colorMode == "gray") ? probe.Clone() : source.Clone();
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

        if (source.Depth() == MatType.CV_16U)
        {
            var maxVal = inputBitDepth is >= 8 and <= 16 ? (double)((1 << inputBitDepth.Value) - 1) : 65535d;
            using var bgr32 = new Mat();
            source.ConvertTo(bgr32, MatType.CV_32F, 1d / maxVal);
            using var lab32 = new Mat();
            Cv2.CvtColor(bgr32, lab32, ColorConversionCodes.BGR2Lab);
            Cv2.Split(lab32, out var ch32);
            using var restored32 = new Mat();
            try
            {
                using var l16 = new Mat();
                ch32[0].ConvertTo(l16, MatType.CV_16UC1, 65535d / 100d);
                using var l16Out = new Mat();
                clahe.Apply(l16, l16Out);
                l16Out.ConvertTo(ch32[0], MatType.CV_32FC1, 100d / 65535d);
                Cv2.Merge(ch32, restored32);
            }
            finally { foreach (var c in ch32) c.Dispose(); }

            using var out32 = new Mat();
            Cv2.CvtColor(restored32, out32, ColorConversionCodes.Lab2BGR);
            Mat? bgr16 = new Mat();
            try
            {
                out32.ConvertTo(bgr16, MatType.CV_16UC3, maxVal);
                var result = PreprocessGapMath.Composite(bgr16, source, mask);
                bgr16 = null;
                return result;
            }
            finally { bgr16?.Dispose(); }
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

    /// <summary>16 位降噪：缩放到 8 位做 NLM，再把 8 位残差按缩放系数还原叠加到 16 位原图。</summary>
    internal static Mat NonLocalMeans16BitResidual(
        Mat source16, int? explicitBits, bool useColor, double h, double hColor,
        int templateWindowSize, int searchWindowSize, Rect? filterRegion, CancellationToken cancellationToken)
    {
        var scale = PreprocessImageHelpers.ByteScale(explicitBits);
        using var src8 = new Mat();
        source16.ConvertTo(src8, MatType.CV_8U, scale);
        using var den8 = NonLocalMeans(
            src8, useColor, h, hColor, templateWindowSize, searchWindowSize, filterRegion, cancellationToken);

        using var src8f = new Mat();
        using var den8f = new Mat();
        src8.ConvertTo(src8f, MatType.CV_32F);
        den8.ConvertTo(den8f, MatType.CV_32F);
        using var delta8f = new Mat();
        Cv2.Subtract(den8f, src8f, delta8f);

        using var src16f = new Mat();
        source16.ConvertTo(src16f, MatType.CV_32F);
        using var delta16f = new Mat();
        delta8f.ConvertTo(delta16f, MatType.CV_32F, 1d / scale);
        using var out16f = new Mat();
        Cv2.Add(src16f, delta16f, out16f);

        var out16 = new Mat();
        try
        {
            out16f.ConvertTo(out16, MatType.CV_16U);
            return out16;
        }
        catch { out16.Dispose(); throw; }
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
        => MixChannelsMatrix(source, [weights], [offset], source.Depth(), out _, out _, out _);

    internal static Mat MeanFilter(Mat source, int kernelSize, BorderTypes border)
    {
        var output = new Mat();
        try
        {
            Cv2.Blur(source, output, new Size(kernelSize, kernelSize), new Point(-1, -1), border);
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    internal static Mat GuidedFilter(Mat source, int kernelSize, double eps, BorderTypes border)
    {
        var depth = source.Depth();
        var scale = depth == MatType.CV_16U ? 1d / 65535d : depth == MatType.CV_8U ? 1d / 255d : 1d;
        var invScale = depth == MatType.CV_16U ? 65535d : depth == MatType.CV_8U ? 255d : 1d;

        using var src32 = new Mat();
        source.ConvertTo(src32, MatType.CV_32F, scale);
        var ksize = new Size(kernelSize, kernelSize);

        Cv2.Split(src32, out var chs);
        var outChs = new Mat[chs.Length];
        try
        {
            for (var i = 0; i < chs.Length; i++)
            {
                var p = chs[i];
                using var meanI = new Mat();
                Cv2.BoxFilter(p, meanI, MatType.CV_32F, ksize, new Point(-1, -1), true, border);
                using var pp = new Mat();
                Cv2.Multiply(p, p, pp);
                using var meanII = new Mat();
                Cv2.BoxFilter(pp, meanII, MatType.CV_32F, ksize, new Point(-1, -1), true, border);
                using var meanISq = new Mat();
                Cv2.Multiply(meanI, meanI, meanISq);
                using var varI = new Mat();
                Cv2.Subtract(meanII, meanISq, varI);
                using var denom = new Mat();
                Cv2.Add(varI, Scalar.All(eps), denom);
                using var a = new Mat();
                Cv2.Divide(varI, denom, a);
                using var aMeanI = new Mat();
                Cv2.Multiply(a, meanI, aMeanI);
                using var b = new Mat();
                Cv2.Subtract(meanI, aMeanI, b);

                using var meanA = new Mat();
                using var meanB = new Mat();
                Cv2.BoxFilter(a, meanA, MatType.CV_32F, ksize, new Point(-1, -1), true, border);
                Cv2.BoxFilter(b, meanB, MatType.CV_32F, ksize, new Point(-1, -1), true, border);

                using var q = new Mat();
                Cv2.Multiply(meanA, p, q);
                Cv2.Add(q, meanB, q);
                outChs[i] = q.Clone();
            }

            using var merged32 = new Mat();
            Cv2.Merge(outChs, merged32);
            if (depth == MatType.CV_32F) return merged32.Clone();

            var output = new Mat();
            try
            {
                merged32.ConvertTo(output, depth, invScale);
                return output;
            }
            catch { output.Dispose(); throw; }
        }
        finally
        {
            foreach (var c in chs) c.Dispose();
            foreach (var c in outChs) c?.Dispose();
        }
    }

    internal static Mat MixChannelsMatrix(
        Mat source,
        double[][] matrix,
        double[] offsets,
        MatType targetDepth,
        out long overflowPixels,
        out long underflowPixels,
        out long clippedPixels)
    {
        var outChannels = matrix.Length;
        var inChannels = matrix[0].Length;
        var kernel = new float[outChannels * inChannels];
        for (var r = 0; r < outChannels; r++)
            for (var c = 0; c < inChannels; c++)
                kernel[r * inChannels + c] = (float)matrix[r][c];

        using var kernelMat = new Mat(outChannels, inChannels, MatType.CV_32FC1);
        Marshal.Copy(kernel, 0, kernelMat.Data, kernel.Length);

        using var src32 = source.Depth() == MatType.CV_32F ? null : new Mat();
        var floatSource = source;
        if (src32 is not null)
        {
            source.ConvertTo(src32, MatType.CV_32F);
            floatSource = src32;
        }

        var mixed = new Mat();
        try
        {
            Cv2.Transform(floatSource, mixed, kernelMat);
            if (offsets.Any(o => o != 0d))
            {
                var bias = new Scalar(
                    offsets.Length > 0 ? offsets[0] : 0d,
                    offsets.Length > 1 ? offsets[1] : 0d,
                    offsets.Length > 2 ? offsets[2] : 0d,
                    offsets.Length > 3 ? offsets[3] : 0d);
                Cv2.Add(mixed, bias, mixed);
            }

            overflowPixels = 0;
            underflowPixels = 0;
            clippedPixels = 0;

            if (targetDepth == MatType.CV_8U || targetDepth == MatType.CV_16U)
            {
                var targetMax = targetDepth == MatType.CV_8U ? 255.0 : 65535.0;
                using var cont = mixed.IsContinuous() ? null : mixed.Clone();
                var scan = cont ?? mixed;
                using var flat = scan.Channels() == 1 ? null : scan.Reshape(1);
                var flatTarget = flat ?? scan;
                flatTarget.GetArray(out float[] vals);
                var pixelCount = vals.Length / outChannels;
                for (var p = 0; p < pixelCount; p++)
                {
                    var anyOver = false;
                    var anyUnder = false;
                    var baseIdx = p * outChannels;
                    for (var ch = 0; ch < outChannels; ch++)
                    {
                        var v = vals[baseIdx + ch];
                        if (!float.IsFinite(v) || v > targetMax) anyOver = true;
                        else if (v < 0f) anyUnder = true;
                    }
                    if (anyOver) overflowPixels++;
                    if (anyUnder) underflowPixels++;
                    if (anyOver || anyUnder) clippedPixels++;
                }

                var output = new Mat();
                try
                {
                    mixed.ConvertTo(output, targetDepth);
                    mixed.Dispose();
                    return output;
                }
                catch
                {
                    output.Dispose();
                    throw;
                }
            }

            if (targetDepth == MatType.CV_32F)
                return mixed;

            var converted = new Mat();
            try
            {
                mixed.ConvertTo(converted, targetDepth);
                mixed.Dispose();
                return converted;
            }
            catch
            {
                converted.Dispose();
                throw;
            }
        }
        catch
        {
            mixed.Dispose();
            throw;
        }
    }

    /// <summary>返回 0/255 掩膜的按位取反副本（denoise 的 ROI 外保留原图）。</summary>
    internal static Mat InvertMask(Mat mask)
    {
        var inverse = new Mat();
        try
        {
            Cv2.BitwiseNot(mask, inverse);
            return inverse;
        }
        catch
        {
            inverse.Dispose();
            throw;
        }
    }
}
