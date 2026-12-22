using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// 原生高位深（10/12/14/16-bit &amp; 32F）降噪算法集（Section 10）：
/// 全程在 CV_32F 原始动态范围内计算，避免 8 位量化丢失低对比度细节；
/// 并提供与 8 位残差兼容模式一致的 ROI/halo 局部处理与亚像素边缘偏移测量。
/// </summary>
internal static class HighBitDepthDenoiseAlgorithms
{
    internal static double EffectiveMaxValue(MatType depth, int? explicitBits)
    {
        if (depth == MatType.CV_8U) return 255d;
        if (depth == MatType.CV_16U)
        {
            return explicitBits is >= 8 and <= 16
                ? (1 << explicitBits.Value) - 1
                : 65535d;
        }
        return 1d;
    }

    internal static Mat Run(
        Mat source,
        int? explicitBits,
        string algorithm,
        string priority,
        bool useColor,
        double h,
        double hColor,
        int templateWindowSize,
        int searchWindowSize,
        Rect? filterRegion,
        IReadOnlyList<Mat>? temporalFrames,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effectivePriority = priority == "auto"
            ? (source.Depth() == MatType.CV_16U ? "precision" : "speed")
            : priority;

        if (algorithm == "residualnlm" || (algorithm == "nlm" && effectivePriority == "speed" && source.Depth() == MatType.CV_16U))
        {
            return PreprocessEnhancementAlgorithms.NonLocalMeans16BitResidual(
                source, explicitBits, useColor, h, hColor, templateWindowSize, searchWindowSize, filterRegion, cancellationToken);
        }

        if (algorithm == "nlm" && effectivePriority == "speed" && source.Depth() == MatType.CV_8U)
        {
            return PreprocessEnhancementAlgorithms.NonLocalMeans(
                source, useColor, h, hColor, templateWindowSize, searchWindowSize, filterRegion, cancellationToken);
        }

        var maxVal = EffectiveMaxValue(source.Depth(), explicitBits);
        var scaleToNative = maxVal / 255d;
        var hNative = Math.Max(1e-6, h * scaleToNative);
        var hColorNative = Math.Max(1e-6, (useColor ? hColor : h) * scaleToNative);

        var hasRegion = filterRegion is { } bounds && bounds.Width > 0 && bounds.Height > 0
            && (bounds.Width < source.Width || bounds.Height < source.Height);

        using var workingInput = hasRegion ? new Mat(source, filterRegion!.Value) : source.Clone();
        using var workingFloat = new Mat();
        workingInput.ConvertTo(workingFloat, MatType.CV_32F);

        using var denoisedFloat = algorithm switch
        {
            "guided" => GuidedFilter(workingFloat, Math.Max(1, templateWindowSize / 2), hNative * hNative, cancellationToken),
            "bilateral" => BilateralFloat(workingFloat, Math.Max(3, templateWindowSize), hNative * 2.0, Math.Max(1.0, templateWindowSize / 2.0), cancellationToken),
            "anisotropic" => AnisotropicDiffusion(workingFloat, hNative * 1.5, effectivePriority == "speed" ? 5 : 12, cancellationToken),
            "wavelet" => WaveletHaarSwt(workingFloat, hNative * 0.85, effectivePriority == "speed" ? 1 : 2, cancellationToken),
            "temporal" => TemporalMerge(workingFloat, temporalFrames, filterRegion, hNative * 3.0, explicitBits, useColor, templateWindowSize, searchWindowSize, cancellationToken),
            "depthaware" => DepthAwareBilateral(workingFloat, Math.Max(3, templateWindowSize), hNative * 2.0, Math.Max(1.0, templateWindowSize / 2.0), cancellationToken),
            _ => NativeNonLocalMeansFloat(workingFloat, hNative, hColorNative, useColor, templateWindowSize,
                effectivePriority == "speed" ? Math.Min(searchWindowSize, 11) : searchWindowSize, cancellationToken)
        };

        using var clamped = new Mat();
        Cv2.Min(denoisedFloat, Scalar.All(maxVal), clamped);
        Cv2.Max(clamped, Scalar.All(0d), clamped);

        var targetDepth = source.Depth();
        using var converted = new Mat();
        clamped.ConvertTo(converted, targetDepth);

        if (!hasRegion)
            return converted.Clone();

        var output = source.Clone();
        try
        {
            using var dstView = new Mat(output, filterRegion!.Value);
            converted.CopyTo(dstView);
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private static Mat NativeNonLocalMeansFloat(
        Mat src32, double hNative, double hColorNative, bool useColor,
        int templateWindowSize, int searchWindowSize, CancellationToken token)
    {
        var patchSize = new Size(templateWindowSize, templateWindowSize);
        var searchRadius = Math.Max(1, searchWindowSize / 2);
        var h2 = Math.Max(1e-6, hNative * hNative);
        var invH2 = 1.0 / (h2 * src32.Channels());
        if (useColor && src32.Channels() == 3)
            invH2 = 1.0 / Math.Max(1e-6, (hNative * hNative + 2.0 * hColorNative * hColorNative));

        var rows = src32.Rows;
        var cols = src32.Cols;
        var channels = src32.Channels();
        var accType = channels == 1 ? MatType.CV_32FC1 : MatType.CV_32FC3;

        using var padded = new Mat();
        Cv2.CopyMakeBorder(src32, padded, searchRadius, searchRadius, searchRadius, searchRadius, BorderTypes.Reflect101);

        using var sumWeights = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(1.0));
        var sumValues = src32.Clone();
        try
        {
            using var diff = new Mat();
            using var sq = new Mat();
            using var sqGray = new Mat();
            using var patchDist = new Mat();
            using var weight = new Mat();
            using var weight3 = new Mat();
            using var weightedVal = new Mat();

            for (var dy = -searchRadius; dy <= searchRadius; dy++)
            {
                token.ThrowIfCancellationRequested();
                for (var dx = -searchRadius; dx <= searchRadius; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var roi = new Rect(searchRadius + dx, searchRadius + dy, cols, rows);
                    using var shifted = new Mat(padded, roi);

                    Cv2.Subtract(src32, shifted, diff);
                    Cv2.Multiply(diff, diff, sq);

                    if (channels == 3)
                    {
                        Cv2.Transform(sq, sqGray, Mat.FromArray(new float[,] { { 1f, 1f, 1f } }));
                        Cv2.BoxFilter(sqGray, patchDist, MatType.CV_32FC1, patchSize, normalize: true, borderType: BorderTypes.Reflect101);
                    }
                    else
                    {
                        Cv2.BoxFilter(sq, patchDist, MatType.CV_32FC1, patchSize, normalize: true, borderType: BorderTypes.Reflect101);
                    }

                    patchDist.ConvertTo(patchDist, MatType.CV_32FC1, -invH2);
                    Cv2.Max(patchDist, Scalar.All(-30.0), patchDist);
                    Cv2.Exp(patchDist, weight);

                    Cv2.Add(sumWeights, weight, sumWeights);
                    if (channels == 3)
                    {
                        Cv2.Merge([weight, weight, weight], weight3);
                        Cv2.Multiply(shifted, weight3, weightedVal);
                    }
                    else
                    {
                        Cv2.Multiply(shifted, weight, weightedVal);
                    }
                    Cv2.Add(sumValues, weightedVal, sumValues);
                }
            }

            var result = new Mat(rows, cols, accType);
            try
            {
                if (channels == 3)
                {
                    using var w3 = new Mat();
                    Cv2.Merge([sumWeights, sumWeights, sumWeights], w3);
                    Cv2.Divide(sumValues, w3, result);
                }
                else
                {
                    Cv2.Divide(sumValues, sumWeights, result);
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        finally
        {
            sumValues.Dispose();
        }
    }

    private static Mat GuidedFilter(Mat src32, int radius, double eps, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ksize = new Size(radius * 2 + 1, radius * 2 + 1);
        if (src32.Channels() == 1)
            return GuidedFilterSingle(src32, ksize, Math.Max(1e-6, eps));

        var planes = Cv2.Split(src32);
        var filtered = new Mat[planes.Length];
        try
        {
            for (var i = 0; i < planes.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                filtered[i] = GuidedFilterSingle(planes[i], ksize, Math.Max(1e-6, eps));
            }
            var merged = new Mat();
            Cv2.Merge(filtered, merged);
            return merged;
        }
        finally
        {
            foreach (var p in planes) p.Dispose();
            foreach (var f in filtered) f?.Dispose();
        }
    }

    private static Mat GuidedFilterSingle(Mat iMat, Size ksize, double eps)
    {
        using var meanI = new Mat();
        using var ii = new Mat();
        using var meanII = new Mat();
        using var varI = new Mat();
        Cv2.BoxFilter(iMat, meanI, MatType.CV_32FC1, ksize, normalize: true, borderType: BorderTypes.Reflect101);
        Cv2.Multiply(iMat, iMat, ii);
        Cv2.BoxFilter(ii, meanII, MatType.CV_32FC1, ksize, normalize: true, borderType: BorderTypes.Reflect101);
        using var meanISq = new Mat();
        Cv2.Multiply(meanI, meanI, meanISq);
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
        Cv2.BoxFilter(a, meanA, MatType.CV_32FC1, ksize, normalize: true, borderType: BorderTypes.Reflect101);
        Cv2.BoxFilter(b, meanB, MatType.CV_32FC1, ksize, normalize: true, borderType: BorderTypes.Reflect101);

        using var q = new Mat();
        Cv2.Multiply(meanA, iMat, q);
        var result = new Mat();
        Cv2.Add(q, meanB, result);
        return result;
    }

    private static Mat BilateralFloat(Mat src32, int diameter, double sigmaColor, double sigmaSpace, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dst = new Mat();
        Cv2.BilateralFilter(src32, dst, diameter, Math.Max(1e-3, sigmaColor), Math.Max(0.5, sigmaSpace), BorderTypes.Reflect101);
        return dst;
    }

    private static Mat AnisotropicDiffusion(Mat src32, double kappa, int iterations, CancellationToken token)
    {
        if (src32.Channels() == 1)
            return AnisotropicDiffusionSingle(src32, kappa, iterations, token);

        var planes = Cv2.Split(src32);
        var filtered = new Mat[planes.Length];
        try
        {
            for (var i = 0; i < planes.Length; i++)
                filtered[i] = AnisotropicDiffusionSingle(planes[i], kappa, iterations, token);
            var merged = new Mat();
            Cv2.Merge(filtered, merged);
            return merged;
        }
        finally
        {
            foreach (var p in planes) p.Dispose();
            foreach (var f in filtered) f?.Dispose();
        }
    }

    private static Mat AnisotropicDiffusionSingle(Mat src32, double kappa, int iterations, CancellationToken token)
    {
        var rows = src32.Rows;
        var cols = src32.Cols;
        src32.GetArray(out float[] buf);
        var next = new float[buf.Length];
        var invK2 = 1.0f / (float)Math.Max(1e-6, kappa * kappa);
        const float lambda = 0.2f;

        for (var iter = 0; iter < iterations; iter++)
        {
            token.ThrowIfCancellationRequested();
            for (var y = 0; y < rows; y++)
            {
                var row = y * cols;
                var yUp = y > 0 ? y - 1 : 0;
                var yDn = y + 1 < rows ? y + 1 : rows - 1;
                for (var x = 0; x < cols; x++)
                {
                    var xLt = x > 0 ? x - 1 : 0;
                    var xRt = x + 1 < cols ? x + 1 : cols - 1;
                    var c = buf[row + x];
                    var dn = buf[yUp * cols + x] - c;
                    var ds = buf[yDn * cols + x] - c;
                    var dw = buf[row + xLt] - c;
                    var de = buf[row + xRt] - c;

                    var cn = MathF.Exp(-dn * dn * invK2);
                    var cs = MathF.Exp(-ds * ds * invK2);
                    var cw = MathF.Exp(-dw * dw * invK2);
                    var ce = MathF.Exp(-de * de * invK2);

                    next[row + x] = c + lambda * (cn * dn + cs * ds + cw * dw + ce * de);
                }
            }
            (buf, next) = (next, buf);
        }

        var result = new Mat(rows, cols, MatType.CV_32FC1);
        result.SetArray(buf);
        return result;
    }

    private static Mat WaveletHaarSwt(Mat src32, double threshold, int levels, CancellationToken token)
    {
        if (src32.Channels() == 1)
            return WaveletHaarSwtSingle(src32, threshold, levels, token);

        var planes = Cv2.Split(src32);
        var filtered = new Mat[planes.Length];
        try
        {
            for (var i = 0; i < planes.Length; i++)
                filtered[i] = WaveletHaarSwtSingle(planes[i], threshold, levels, token);
            var merged = new Mat();
            Cv2.Merge(filtered, merged);
            return merged;
        }
        finally
        {
            foreach (var p in planes) p.Dispose();
            foreach (var f in filtered) f?.Dispose();
        }
    }

    private static Mat WaveletHaarSwtSingle(Mat src32, double threshold, int levels, CancellationToken token)
    {
        var rows = src32.Rows;
        var cols = src32.Cols;
        src32.GetArray(out float[] approx);
        var details = new List<(float[] LH, float[] HL, float[] HH, int Step)>(levels);
        var t = (float)Math.Max(0, threshold);

        for (var level = 0; level < levels; level++)
        {
            token.ThrowIfCancellationRequested();
            var step = 1 << level;
            var ll = new float[approx.Length];
            var lh = new float[approx.Length];
            var hl = new float[approx.Length];
            var hh = new float[approx.Length];
            var levelThresh = t / MathF.Sqrt(step);

            for (var y = 0; y < rows; y++)
            {
                var y2 = Math.Min(rows - 1, y + step);
                for (var x = 0; x < cols; x++)
                {
                    var x2 = Math.Min(cols - 1, x + step);
                    var p00 = approx[y * cols + x];
                    var p01 = approx[y * cols + x2];
                    var p10 = approx[y2 * cols + x];
                    var p11 = approx[y2 * cols + x2];

                    var idx = y * cols + x;
                    ll[idx] = 0.25f * (p00 + p01 + p10 + p11);
                    lh[idx] = SoftShrink(0.25f * (p00 - p01 + p10 - p11), levelThresh);
                    hl[idx] = SoftShrink(0.25f * (p00 + p01 - p10 - p11), levelThresh);
                    hh[idx] = SoftShrink(0.25f * (p00 - p01 - p10 + p11), levelThresh);
                }
            }
            details.Add((lh, hl, hh, step));
            approx = ll;
        }

        for (var level = levels - 1; level >= 0; level--)
        {
            token.ThrowIfCancellationRequested();
            var (lh, hl, hh, step) = details[level];
            var recon = new float[approx.Length];
            for (var y = 0; y < rows; y++)
            {
                var yPrev = Math.Max(0, y - step);
                for (var x = 0; x < cols; x++)
                {
                    var xPrev = Math.Max(0, x - step);
                    var i00 = y * cols + x;
                    var i01 = y * cols + xPrev;
                    var i10 = yPrev * cols + x;
                    var i11 = yPrev * cols + xPrev;

                    var r00 = approx[i00] + lh[i00] + hl[i00] + hh[i00];
                    var r01 = approx[i01] - lh[i01] + hl[i01] - hh[i01];
                    var r10 = approx[i10] + lh[i10] - hl[i10] - hh[i10];
                    var r11 = approx[i11] - lh[i11] - hl[i11] + hh[i11];
                    recon[i00] = 0.25f * (r00 + r01 + r10 + r11);
                }
            }
            approx = recon;
        }

        var result = new Mat(rows, cols, MatType.CV_32FC1);
        result.SetArray(approx);
        return result;
    }

    private static float SoftShrink(float v, float t)
        => v > t ? v - t : (v < -t ? v + t : 0f);

    private static Mat TemporalMerge(
        Mat ref32, IReadOnlyList<Mat>? frames, Rect? filterRegion, double motionThreshold,
        int? explicitBits, bool useColor, int templateWindowSize, int searchWindowSize, CancellationToken token)
    {
        if (frames is null || frames.Count == 0)
        {
            var maxVal = EffectiveMaxValue(MatType.CV_16U, explicitBits);
            return NativeNonLocalMeansFloat(ref32, motionThreshold / 3.0, motionThreshold / 3.0, useColor,
                templateWindowSize, Math.Min(searchWindowSize, 11), token);
        }

        var sumVal = ref32.Clone();
        using var sumWeight = new Mat(ref32.Size(), MatType.CV_32FC1, Scalar.All(1.0));
        var invSig2 = 1.0 / Math.Max(1e-6, motionThreshold * motionThreshold);
        using var diff = new Mat();
        using var sq = new Mat();
        using var sqGray = new Mat();
        using var weight = new Mat();
        using var weight3 = new Mat();
        using var weighted = new Mat();

        try
        {
            foreach (var frame in frames)
            {
                token.ThrowIfCancellationRequested();
                if (frame.Empty() || frame.Width != ref32.Width && filterRegion is null) continue;
                using var cropped = filterRegion is { } r ? new Mat(frame, r) : frame;
                if (cropped.Width != ref32.Width || cropped.Height != ref32.Height || cropped.Channels() != ref32.Channels())
                    continue;
                using var frame32 = new Mat();
                cropped.ConvertTo(frame32, MatType.CV_32F);
                Cv2.Subtract(ref32, frame32, diff);
                Cv2.Multiply(diff, diff, sq);
                if (ref32.Channels() == 3)
                    Cv2.Transform(sq, sqGray, Mat.FromArray(new float[,] { { 1f / 3f, 1f / 3f, 1f / 3f } }));
                else
                    sq.CopyTo(sqGray);
                sqGray.ConvertTo(sqGray, MatType.CV_32FC1, -invSig2);
                Cv2.Max(sqGray, Scalar.All(-30.0), sqGray);
                Cv2.Exp(sqGray, weight);
                Cv2.Add(sumWeight, weight, sumWeight);
                if (ref32.Channels() == 3)
                {
                    Cv2.Merge([weight, weight, weight], weight3);
                    Cv2.Multiply(frame32, weight3, weighted);
                }
                else
                {
                    Cv2.Multiply(frame32, weight, weighted);
                }
                Cv2.Add(sumVal, weighted, sumVal);
            }

            var result = new Mat();
            if (ref32.Channels() == 3)
            {
                using var w3 = new Mat();
                Cv2.Merge([sumWeight, sumWeight, sumWeight], w3);
                Cv2.Divide(sumVal, w3, result);
            }
            else
            {
                Cv2.Divide(sumVal, sumWeight, result);
            }
            return result;
        }
        finally
        {
            sumVal.Dispose();
        }
    }

    private static Mat DepthAwareBilateral(Mat src32, int diameter, double sigmaColor, double sigmaSpace, CancellationToken token)
    {
        if (src32.Channels() != 1)
            return BilateralFloat(src32, diameter, sigmaColor, sigmaSpace, token);

        var rows = src32.Rows;
        var cols = src32.Cols;
        var radius = Math.Max(1, diameter / 2);
        src32.GetArray(out float[] src);
        var dst = new float[src.Length];
        var inv2SigS2 = 1.0f / (2.0f * (float)(sigmaSpace * sigmaSpace));
        var inv2SigC2 = 1.0f / (2.0f * (float)Math.Max(1e-6, sigmaColor * sigmaColor));

        for (var y = 0; y < rows; y++)
        {
            if ((y & 0x3F) == 0) token.ThrowIfCancellationRequested();
            for (var x = 0; x < cols; x++)
            {
                var center = src[y * cols + x];
                if (center <= 0f || !float.IsFinite(center))
                {
                    dst[y * cols + x] = center;
                    continue;
                }
                float wSum = 0f, vSum = 0f;
                var y0 = Math.Max(0, y - radius);
                var y1 = Math.Min(rows - 1, y + radius);
                var x0 = Math.Max(0, x - radius);
                var x1 = Math.Min(cols - 1, x + radius);
                for (var ny = y0; ny <= y1; ny++)
                {
                    var dy = ny - y;
                    for (var nx = x0; nx <= x1; nx++)
                    {
                        var val = src[ny * cols + nx];
                        if (val <= 0f || !float.IsFinite(val)) continue;
                        var dx = nx - x;
                        var dc = val - center;
                        var w = MathF.Exp(-(dx * dx + dy * dy) * inv2SigS2 - (dc * dc) * inv2SigC2);
                        wSum += w;
                        vSum += w * val;
                    }
                }
                dst[y * cols + x] = wSum > 1e-12f ? vSum / wSum : center;
            }
        }

        var result = new Mat(rows, cols, MatType.CV_32FC1);
        result.SetArray(dst);
        return result;
    }

    internal static (double MeanEdgeShiftPx, double MaxEdgeShiftPx) MeasureEdgeShiftPx(
        Mat before, Mat after, Mat? mask, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var bGray = ToGray32(before);
        using var aGray = ToGray32(after);
        using var bgx = new Mat(); using var bgy = new Mat(); using var bMag = new Mat();
        using var agx = new Mat(); using var agy = new Mat(); using var aMag = new Mat();
        Cv2.Sobel(bGray, bgx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(bGray, bgy, MatType.CV_32F, 0, 1, 3);
        Cv2.Magnitude(bgx, bgy, bMag);

        Cv2.Sobel(aGray, agx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(aGray, agy, MatType.CV_32F, 0, 1, 3);
        Cv2.Magnitude(agx, agy, aMag);

        Cv2.MinMaxLoc(bMag, out _, out double maxGrad);
        if (maxGrad <= 1e-6) return (0d, 0d);
        var gradThresh = (float)(maxGrad * 0.25);

        var rows = bGray.Rows;
        var cols = bGray.Cols;
        bMag.GetArray(out float[] bm);
        aMag.GetArray(out float[] am);
        bgx.GetArray(out float[] gx);
        bgy.GetArray(out float[] gy);
        byte[]? m = null;
        if (mask is not null && !mask.Empty())
            mask.GetArray(out m);

        var stride = Math.Max(1, (rows * cols) / 2048);
        double sumShift = 0d, maxShift = 0d;
        var count = 0;

        for (var y = 2; y < rows - 2; y++)
        {
            for (var x = 2; x < cols - 2; x++)
            {
                var idx = y * cols + x;
                if ((idx % stride) != 0) continue;
                if (m is not null && m[idx] == 0) continue;
                var mag = bm[idx];
                if (mag < gradThresh) continue;

                var nx = gx[idx] / mag;
                var ny = gy[idx] / mag;
                var px = (int)Math.Round(x + nx);
                var py = (int)Math.Round(y + ny);
                var mx = (int)Math.Round(x - nx);
                var my = (int)Math.Round(y - ny);
                if (px < 0 || py < 0 || px >= cols || py >= rows || mx < 0 || my < 0 || mx >= cols || my >= rows) continue;

                var bCenter = bm[idx];
                var bPlus = bm[py * cols + px];
                var bMinus = bm[my * cols + mx];
                if (bCenter < bPlus || bCenter < bMinus) continue; // only evaluate local edge peaks

                var aCenter = am[idx];
                var aPlus = am[py * cols + px];
                var aMinus = am[my * cols + mx];

                var tBefore = ParabolicOffset(bMinus, bCenter, bPlus);
                var tAfter = ParabolicOffset(aMinus, aCenter, aPlus);
                var shift = Math.Abs(tAfter - tBefore);
                sumShift += shift;
                if (shift > maxShift) maxShift = shift;
                count++;
            }
        }

        return count == 0 ? (0d, 0d) : (sumShift / count, maxShift);
    }

    private static double ParabolicOffset(float m, float c, float p)
    {
        var denom = m - 2f * c + p;
        return Math.Abs(denom) < 1e-6f ? 0d : Math.Clamp(0.5 * (m - p) / denom, -1d, 1d);
    }

    private static Mat ToGray32(Mat src)
    {
        var f = new Mat();
        if (src.Channels() == 1)
        {
            src.ConvertTo(f, MatType.CV_32F);
            return f;
        }
        using var gray = new Mat();
        Cv2.CvtColor(src, gray, ColorConversionCodes.BGR2GRAY);
        gray.ConvertTo(f, MatType.CV_32F);
        return f;
    }
}
