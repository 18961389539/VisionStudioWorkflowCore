using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class ColorEnhancementNodeAlgorithms
{
    internal static void BitwiseAnd(Mat first, Mat second, Mat destination)
        => Cv2.BitwiseAnd(first, second, destination);

    internal static int CountNonZero(Mat source)
        => Cv2.CountNonZero(source);

    internal static Mat ToNormalizedBgr32(Mat source, bool isRgb, double scale)
    {
        using var scaled = new Mat();
        source.ConvertTo(scaled, MatType.CV_32F, scale, 0);
        var bgr32 = new Mat();
        try
        {
            if (scaled.Channels() == 1)
            {
                Cv2.CvtColor(scaled, bgr32, ColorConversionCodes.GRAY2BGR);
            }
            else if (scaled.Channels() == 4)
            {
                Cv2.CvtColor(scaled, bgr32, isRgb ? ColorConversionCodes.RGBA2BGR : ColorConversionCodes.BGRA2BGR);
            }
            else
            {
                if (isRgb) Cv2.CvtColor(scaled, bgr32, ColorConversionCodes.RGB2BGR);
                else scaled.CopyTo(bgr32);
            }
            return bgr32;
        }
        catch
        {
            bgr32.Dispose();
            throw;
        }
    }

    internal static Mat[] ConvertFromNormalizedBgr32(Mat bgr32, string space, string whitePoint, bool isSrgb)
    {
        if (space == "gray")
        {
            var gray = new Mat();
            Cv2.CvtColor(bgr32, gray, ColorConversionCodes.BGR2GRAY);
            return [gray];
        }

        if (space == "bgr")
        {
            Cv2.Split(bgr32, out var bgrCh);
            return bgrCh;
        }

        if (space == "rgb")
        {
            Cv2.Split(bgr32, out var bgrCh);
            return [bgrCh[2], bgrCh[1], bgrCh[0]];
        }

        if (space is "hsv" or "hls")
        {
            using var clamped = new Mat();
            Cv2.Max(bgr32, 0, clamped);
            Cv2.Min(clamped, 1, clamped);
            using var converted = new Mat();
            Cv2.CvtColor(clamped, converted, space == "hsv" ? ColorConversionCodes.BGR2HSV : ColorConversionCodes.BGR2HLS);
            Cv2.Split(converted, out var ch);
            return ch;
        }

        if (space == "yuv")
        {
            using var converted = new Mat();
            Cv2.CvtColor(bgr32, converted, ColorConversionCodes.BGR2YUV);
            Cv2.Split(converted, out var ch);
            return ch;
        }

        if (space == "luv" && whitePoint == "D65")
        {
            using var clamped = new Mat();
            Cv2.Max(bgr32, 0, clamped);
            Cv2.Min(clamped, 1, clamped);
            using var converted = new Mat();
            Cv2.CvtColor(clamped, converted, ColorConversionCodes.BGR2Luv);
            Cv2.Split(converted, out var ch);
            return ch;
        }

        // CIELAB (D65 or D50) / CIELUV (D50) via sRGB EOTF + Bradford adaptation
        return ConvertLabOrLuvManaged(bgr32, space, whitePoint, isSrgb);
    }

    private static Mat[] ConvertLabOrLuvManaged(Mat bgr32, string space, string whitePoint, bool isSrgb)
    {
        using var cont = bgr32.IsContinuous() ? null : bgr32.Clone();
        var src = cont ?? bgr32;
        using var flat = src.Reshape(1);
        flat.GetArray(out float[] bgr);
        var n = bgr.Length / 3;
        var c1 = new float[n];
        var c2 = new float[n];
        var c3 = new float[n];

        // D65 reference white
        const double xn65 = 0.95047, yn65 = 1.00000, zn65 = 1.08883;
        // D50 reference white (ICC)
        const double xn50 = 0.96422, yn50 = 1.00000, zn50 = 0.82521;
        var useD50 = whitePoint == "D50";
        var (xn, yn, zn) = useD50 ? (xn50, yn50, zn50) : (xn65, yn65, zn65);

        static double SrgbToLinear(double v)
        {
            v = Math.Clamp(v, 0d, 1d);
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        static double LabF(double t) => t > 216d / 24389d ? Math.Cbrt(t) : (841d / 108d) * t + 4d / 29d;

        var uPrimeN = 4 * xn / (xn + 15 * yn + 3 * zn);
        var vPrimeN = 9 * yn / (xn + 15 * yn + 3 * zn);

        for (var i = 0; i < n; i++)
        {
            var b = bgr[i * 3];
            var g = bgr[i * 3 + 1];
            var r = bgr[i * 3 + 2];
            var lr = isSrgb ? SrgbToLinear(r) : Math.Clamp(r, 0d, 1d);
            var lg = isSrgb ? SrgbToLinear(g) : Math.Clamp(g, 0d, 1d);
            var lb = isSrgb ? SrgbToLinear(b) : Math.Clamp(b, 0d, 1d);

            // sRGB linear -> XYZ (D65)
            var x = 0.4124564 * lr + 0.3575761 * lg + 0.1804375 * lb;
            var y = 0.2126729 * lr + 0.7151522 * lg + 0.0721750 * lb;
            var z = 0.0193339 * lr + 0.1191920 * lg + 0.9503041 * lb;

            if (useD50)
            {
                // Bradford D65 -> D50 adaptation matrix
                var x50 = 1.0478112 * x + 0.0228866 * y - 0.0501270 * z;
                var y50 = 0.0295424 * x + 0.9904844 * y - 0.0170491 * z;
                var z50 = -0.0092345 * x + 0.0150436 * y + 0.7521316 * z;
                x = x50; y = y50; z = z50;
            }

            if (space == "lab")
            {
                var fx = LabF(x / xn);
                var fy = LabF(y / yn);
                var fz = LabF(z / zn);
                c1[i] = (float)(116 * fy - 16);
                c2[i] = (float)(500 * (fx - fy));
                c3[i] = (float)(200 * (fy - fz));
            }
            else
            {
                var yr = y / yn;
                var lStar = yr > 216d / 24389d ? 116 * Math.Cbrt(yr) - 16 : (24389d / 27d) * yr;
                var denom = x + 15 * y + 3 * z;
                var uPrime = denom > 1e-12 ? 4 * x / denom : 0d;
                var vPrime = denom > 1e-12 ? 9 * y / denom : 0d;
                c1[i] = (float)lStar;
                c2[i] = (float)(13 * lStar * (uPrime - uPrimeN));
                c3[i] = (float)(13 * lStar * (vPrime - vPrimeN));
            }
        }

        var rows = bgr32.Rows;
        var cols = bgr32.Cols;
        var m1 = new Mat(rows, cols, MatType.CV_32FC1);
        var m2 = new Mat(rows, cols, MatType.CV_32FC1);
        var m3 = new Mat(rows, cols, MatType.CV_32FC1);
        m1.SetArray(c1);
        m2.SetArray(c2);
        m3.SetArray(c3);
        return [m1, m2, m3];
    }

    internal static (Mat Output, double MinUsed, double MaxUsed, double ScaleUsed, double OffsetUsed, long ClippedPixels, long TotalSamples, double DynBefore, double DynAfter)
        ExecuteManagedNormalize(
            Mat source, Mat? mask, string method, string referenceMode, string channelMode, bool ignoreZeroBackground,
            double tail, double low, double high, string emptyPolicy, double zscoreSigma,
            double lockedMin, double lockedMax, double lockedMean, double lockedStd, MatType targetDepth)
    {
        Mat? prepared = null;
        Mat working;
        if (channelMode == "gray" && source.Channels() != 1)
        {
            prepared = new Mat();
            Cv2.CvtColor(source, prepared, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            working = prepared;
        }
        else
        {
            working = source;
        }

        try
        {
            if (channelMode == "luminance" && working.Channels() == 3)
            {
                using var norm = new Mat();
                var scaleIn = working.Depth() == MatType.CV_16U ? 1d / 65535d : working.Depth() == MatType.CV_8U ? 1d / 255d : 1d;
                working.ConvertTo(norm, MatType.CV_32FC3, scaleIn);
                using var lab = new Mat();
                Cv2.CvtColor(norm, lab, ColorConversionCodes.BGR2Lab);
                Cv2.Split(lab, out var labCh);
                try
                {
                    var (lOut, minU, maxU, scU, offU, clip, total, dBefore, dAfter) = NormalizeSingleChannel(
                        labCh[0], mask, method, referenceMode, ignoreZeroBackground, tail, 0, 100,
                        emptyPolicy, zscoreSigma, lockedMin, lockedMax, lockedMean, lockedStd, MatType.CV_32F);
                    labCh[0].Dispose();
                    labCh[0] = lOut;
                    using var mergedLab = new Mat();
                    Cv2.Merge(labCh, mergedLab);
                    using var out32 = new Mat();
                    Cv2.CvtColor(mergedLab, out32, ColorConversionCodes.Lab2BGR);
                    var outMat = new Mat();
                    var scaleOut = targetDepth == MatType.CV_16U ? 65535d : targetDepth == MatType.CV_8U ? 255d : 1d;
                    out32.ConvertTo(outMat, targetDepth, scaleOut);
                    return (outMat, minU, maxU, scU, offU, clip, total, dBefore, dAfter);
                }
                finally
                {
                    foreach (var c in labCh) c?.Dispose();
                }
            }

            if (working.Channels() == 1)
                return NormalizeSingleChannel(working, mask, method, referenceMode, ignoreZeroBackground, tail, low, high,
                    emptyPolicy, zscoreSigma, lockedMin, lockedMax, lockedMean, lockedStd, targetDepth);

            Cv2.Split(working, out var chs);
            var outChs = new Mat[chs.Length];
            double sumMin = 0, sumMax = 0, sumScale = 0, sumOff = 0, sumDynBefore = 0, sumDynAfter = 0;
            long totalClipped = 0, totalSamples = 0;
            try
            {
                for (var i = 0; i < chs.Length; i++)
                {
                    var (cOut, minU, maxU, scU, offU, clip, total, dBefore, dAfter) = NormalizeSingleChannel(
                        chs[i], mask, method, referenceMode, ignoreZeroBackground, tail, low, high,
                        emptyPolicy, zscoreSigma, lockedMin, lockedMax, lockedMean, lockedStd, targetDepth);
                    outChs[i] = cOut;
                    sumMin += minU; sumMax += maxU; sumScale += scU; sumOff += offU;
                    sumDynBefore += dBefore; sumDynAfter += dAfter;
                    totalClipped += clip; totalSamples += total;
                }
                var merged = new Mat();
                Cv2.Merge(outChs, merged);
                return (merged, sumMin / chs.Length, sumMax / chs.Length, sumScale / chs.Length, sumOff / chs.Length,
                    totalClipped, totalSamples, sumDynBefore / chs.Length, sumDynAfter / chs.Length);
            }
            finally
            {
                foreach (var c in chs) c.Dispose();
                foreach (var c in outChs) c?.Dispose();
            }
        }
        finally
        {
            prepared?.Dispose();
        }
    }

    private static (Mat Output, double MinUsed, double MaxUsed, double ScaleUsed, double OffsetUsed, long ClippedPixels, long TotalSamples, double DynBefore, double DynAfter)
        NormalizeSingleChannel(
            Mat channel, Mat? mask, string method, string referenceMode, bool ignoreZeroBackground,
            double tail, double low, double high, string emptyPolicy, double zscoreSigma,
            double lockedMin, double lockedMax, double lockedMean, double lockedStd, MatType targetDepth)
    {
        using var f32 = channel.Depth() == MatType.CV_32F ? null : new Mat();
        if (f32 is not null) channel.ConvertTo(f32, MatType.CV_32F);
        var src32 = f32 ?? channel;
        using var cont = src32.IsContinuous() ? null : src32.Clone();
        var scan = cont ?? src32;
        scan.GetArray(out float[] vals);

        byte[]? maskBytes = null;
        if (mask is not null)
        {
            using var mCont = mask.IsContinuous() ? null : mask.Clone();
            (mCont ?? mask).GetArray(out maskBytes);
        }

        var samples = new List<float>(vals.Length);
        double sum = 0;
        for (var i = 0; i < vals.Length; i++)
        {
            if (maskBytes is not null && maskBytes[i] == 0) continue;
            var v = vals[i];
            if (!float.IsFinite(v)) continue;
            if (ignoreZeroBackground && v == 0f) continue;
            samples.Add(v);
            sum += v;
        }

        if (samples.Count == 0)
            throw new InvalidOperationException("image.contrastNormalize.noValidSamples: no valid finite non-background pixels in domain.");

        double minUsed, maxUsed, scaleUsed, offsetUsed, dynBefore;
        if (method == "zscore")
        {
            double mean, std;
            if (referenceMode is "fixed" or "locked")
            {
                mean = lockedMean;
                std = lockedStd;
            }
            else
            {
                mean = sum / samples.Count;
                double sq = 0;
                foreach (var v in samples) sq += (v - mean) * (v - mean);
                std = Math.Sqrt(sq / samples.Count);
            }
            samples.Sort();
            dynBefore = samples[^1] - samples[0];
            if (std <= 1e-12)
            {
                if (emptyPolicy == "fail")
                    throw new InvalidOperationException("image.contrastNormalize found a uniform image (zero std) and emptyPolicy=fail.");
                minUsed = mean; maxUsed = mean; scaleUsed = 0; offsetUsed = (low + high) * 0.5;
            }
            else
            {
                var targetMean = (low + high) * 0.5;
                var targetStd = (high - low) / (2.0 * zscoreSigma);
                scaleUsed = targetStd / std;
                offsetUsed = targetMean - mean * scaleUsed;
                minUsed = mean - zscoreSigma * std;
                maxUsed = mean + zscoreSigma * std;
            }
        }
        else
        {
            samples.Sort();
            dynBefore = samples[^1] - samples[0];
            if (referenceMode is "fixed" or "locked")
            {
                minUsed = lockedMin;
                maxUsed = lockedMax;
            }
            else if (method == "percentile" && tail > 0)
            {
                var loIdx = Math.Clamp((int)Math.Floor(samples.Count * (tail / 100.0)), 0, samples.Count - 1);
                var hiIdx = Math.Clamp((int)Math.Ceiling(samples.Count * (1.0 - tail / 100.0)) - 1, loIdx, samples.Count - 1);
                minUsed = samples[loIdx];
                maxUsed = samples[hiIdx];
            }
            else
            {
                minUsed = samples[0];
                maxUsed = samples[^1];
            }

            if (maxUsed <= minUsed)
            {
                if (emptyPolicy == "fail")
                    throw new InvalidOperationException("image.contrastNormalize found a uniform image (zero contrast) and emptyPolicy=fail.");
                scaleUsed = 0;
                offsetUsed = low;
            }
            else
            {
                scaleUsed = (high - low) / (maxUsed - minUsed);
                offsetUsed = low - minUsed * scaleUsed;
            }
        }

        var outVals = new float[vals.Length];
        long clipped = 0;
        double outMin = double.PositiveInfinity, outMax = double.NegativeInfinity;
        var rangeCollapsed = scaleUsed == 0;
        for (var i = 0; i < vals.Length; i++)
        {
            if (maskBytes is not null && maskBytes[i] == 0)
            {
                outVals[i] = vals[i];
                continue;
            }
            var v = vals[i];
            if (!float.IsFinite(v))
            {
                outVals[i] = 0f;
                clipped++;
                continue;
            }
            double mapped = rangeCollapsed ? (low == high ? low : v) : v * scaleUsed + offsetUsed;
            if (mapped < low) { mapped = low; clipped++; }
            else if (mapped > high) { mapped = high; clipped++; }
            var f = (float)mapped;
            outVals[i] = f;
            if (f < outMin) outMin = f;
            if (f > outMax) outMax = f;
        }
        var dynAfter = double.IsFinite(outMin) && double.IsFinite(outMax) ? Math.Max(0d, outMax - outMin) : 0d;

        using var out32 = new Mat(channel.Rows, channel.Cols, MatType.CV_32FC1);
        out32.SetArray(outVals);
        if (targetDepth == MatType.CV_32F)
            return (out32.Clone(), minUsed, maxUsed, scaleUsed, offsetUsed, clipped, samples.Count, dynBefore, dynAfter);

        var finalMat = new Mat();
        out32.ConvertTo(finalMat, targetDepth);
        return (finalMat, minUsed, maxUsed, scaleUsed, offsetUsed, clipped, samples.Count, dynBefore, dynAfter);
    }

    internal static double MeasureFiniteMean(Mat mat)
    {
        if (mat.Depth() != MatType.CV_32F) return Cv2.Mean(mat).Val0;
        using var cont = mat.IsContinuous() ? null : mat.Clone();
        var src = cont ?? mat;
        using var flat = src.Channels() == 1 ? null : src.Reshape(1);
        (flat ?? src).GetArray(out float[] vals);
        double sum = 0; long count = 0;
        foreach (var v in vals) if (float.IsFinite(v)) { sum += v; count++; }
        return count == 0 ? 0 : sum / count;
    }

    internal static void SubtractAndAddScalar(Mat source, Mat background, double scalar, Mat destination)
    {
        using var diff = new Mat();
        Cv2.Subtract(source, background, diff);
        Cv2.Add(diff, Scalar.All(scalar), destination);
    }

    internal static Mat EstimateIlluminationBackground(Mat gray32, Mat? flatField, string estimator, int window, BorderTypes border)
    {
        if (flatField is not null && estimator == "flatField")
        {
            using var ffGray = flatField.Channels() == 1 ? null : new Mat();
            var src = flatField;
            if (ffGray is not null)
            {
                Cv2.CvtColor(flatField, ffGray, flatField.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
                src = ffGray;
            }
            var bg = new Mat();
            src.ConvertTo(bg, MatType.CV_32F);
            return bg;
        }

        var result = new Mat();
        if (estimator == "gaussian")
        {
            Cv2.GaussianBlur(gray32, result, new Size(window, window), 0, 0, border);
        }
        else if (estimator == "morphological")
        {
            using var element = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(window, window));
            Cv2.MorphologyEx(gray32, result, MorphTypes.Open, element, borderType: border);
        }
        else
        {
            Cv2.BoxFilter(gray32, result, MatType.CV_32F, new Size(window, window), new Point(-1, -1), normalize: true, borderType: border);
        }
        return result;
    }

    internal static double MeasureNonUniformity(Mat bg32)
    {
        Cv2.MeanStdDev(bg32, out var mean, out var std);
        return mean.Val0 > 1e-6 ? std.Val0 / mean.Val0 : 0d;
    }

    internal static Mat ComputeSharpenDetail(
        Mat gray32, string method, int window, double threshold, out double maxDetail, out double meanDetail)
    {
        var detail = new Mat();
        try
        {
            if (method == "laplacian")
            {
                using var lap = new Mat();
                Cv2.Laplacian(gray32, lap, MatType.CV_32F, 3, 1, 0, BorderTypes.Reflect);
                // Subtract Laplacian -> positive detail on bright edges, matching unsharp sign convention
                Cv2.Multiply(lap, Scalar.All(-0.25), detail);
            }
            else if (method == "highboost")
            {
                using var lowPass = new Mat();
                Cv2.GaussianBlur(gray32, lowPass, new Size(window, window), 0, 0, BorderTypes.Reflect);
                Cv2.Subtract(gray32, lowPass, detail);
            }
            else
            {
                using var mean = new Mat();
                Cv2.BoxFilter(gray32, mean, MatType.CV_32F, new Size(window, window), new Point(-1, -1), normalize: true, borderType: BorderTypes.Reflect);
                Cv2.Subtract(gray32, mean, detail);
            }

            using var absDetail = new Mat();
            Cv2.Absdiff(detail, Scalar.All(0), absDetail);
            if (threshold > 0)
            {
                using var activeMask = new Mat();
                Cv2.Compare(absDetail, Scalar.All(threshold), activeMask, CmpTypes.GE);
                using var maskedDetail = new Mat(detail.Size(), MatType.CV_32F, Scalar.All(0));
                detail.CopyTo(maskedDetail, activeMask);
                maskedDetail.CopyTo(detail);
                Cv2.Absdiff(detail, Scalar.All(0), absDetail);
            }

            Cv2.MinMaxLoc(absDetail, out double _, out maxDetail);
            meanDetail = Cv2.Mean(absDetail).Val0;
            return detail;
        }
        catch
        {
            detail.Dispose();
            throw;
        }
    }

    internal static Mat ApplySharpen(
        Mat gray32, Mat detail, double amountUsed, bool edgeProtection,
        out double overshootRatio, out double ringingRatio)
    {
        using var weighted = new Mat();
        detail.ConvertTo(weighted, MatType.CV_32F, amountUsed, 0);
        var sharpened = new Mat();
        try
        {
            Cv2.Add(gray32, weighted, sharpened);

            if (edgeProtection)
            {
                using var elem3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
                using var localMin = new Mat();
                using var localMax = new Mat();
                Cv2.Erode(gray32, localMin, elem3, borderType: BorderTypes.Reflect);
                Cv2.Dilate(gray32, localMax, elem3, borderType: BorderTypes.Reflect);
                Cv2.Max(sharpened, localMin, sharpened);
                Cv2.Min(sharpened, localMax, sharpened);
            }

            // Measure overshoot & ringing relative to 3x3 local neighborhood before 8-bit clamping
            (overshootRatio, ringingRatio) = MeasureOvershootAndRinging(gray32, sharpened);
            return sharpened;
        }
        catch
        {
            sharpened.Dispose();
            throw;
        }
    }

    private static (double OvershootRatio, double RingingRatio) MeasureOvershootAndRinging(Mat gray32, Mat sharpened32)
    {
        using var elem3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var localMin = new Mat();
        using var localMax = new Mat();
        Cv2.Erode(gray32, localMin, elem3, borderType: BorderTypes.Reflect);
        Cv2.Dilate(gray32, localMax, elem3, borderType: BorderTypes.Reflect);

        using var overHi = new Mat();
        using var overLo = new Mat();
        Cv2.Subtract(sharpened32, localMax, overHi);
        Cv2.Subtract(localMin, sharpened32, overLo);
        using var overMax = new Mat();
        Cv2.Max(overHi, overLo, overMax);

        using var overshootMask = new Mat();
        Cv2.Compare(overMax, Scalar.All(1.0), overshootMask, CmpTypes.GT);
        using var ringingMask = new Mat();
        Cv2.Compare(overMax, Scalar.All(5.0), ringingMask, CmpTypes.GT);

        var total = Math.Max(1L, gray32.Total());
        return ((double)Cv2.CountNonZero(overshootMask) / total, (double)Cv2.CountNonZero(ringingMask) / total);
    }

    /// <summary>按配准变换把参考图重采样到当前图像坐标系（颜色差异节点的参考帧对齐）。</summary>
    internal static void WarpPerspective(Mat source, Mat destination, Mat homography, int width, int height)
        => Cv2.WarpPerspective(source, destination, homography, new Size(width, height));

    /// <summary>光照归一化：背景下限裁剪、贴地像素统计，以及 subtract/divide 归一化输出。</summary>
    internal static Mat NormalizeIllumination(Mat gray32, Mat background, double minimum, string operation, double target, out long floorHitCount)
    {
        using var floor = new Mat();
        Cv2.Max(background, Scalar.All(minimum), floor);
        using var floorHits = new Mat();
        Cv2.Compare(background, Scalar.All(minimum), floorHits, CmpTypes.LE);
        floorHitCount = Cv2.CountNonZero(floorHits);
        var normalized = new Mat();
        try
        {
            if (operation == "subtract") SubtractAndAddScalar(gray32, background, target, normalized);
            else Cv2.Divide(gray32, floor, normalized, target, 0);
            return normalized;
        }
        catch
        {
            normalized.Dispose();
            throw;
        }
    }

    /// <summary>对归一化输出做同窗口低通后测量背景不均匀度。</summary>
    internal static double MeasureBoxSmoothedNonUniformity(Mat source32, int window, BorderTypes border)
    {
        using var afterBg = new Mat();
        Cv2.BoxFilter(source32, afterBg, MatType.CV_32F, new Size(window, window), new Point(-1, -1), normalize: true, borderType: border);
        return MeasureNonUniformity(afterBg);
    }
}
