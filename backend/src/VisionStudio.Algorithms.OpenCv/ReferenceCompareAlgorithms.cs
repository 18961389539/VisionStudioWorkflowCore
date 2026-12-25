using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// defect.referenceCompare 的配准、光照归一化与多种差异度量。
/// 默认 translation 模式复用 <see cref="ReferenceAlignment.SearchShift"/> 保持旧流程数值一致；
/// euclidean/affine/homography 使用 OpenCV ECC 求解变换，输出配准质量与重叠率。
/// </summary>
public static class ReferenceRegistration
{
    public sealed record Result(
        double ShiftX, double ShiftY, double Error, double Quality, double OverlapRatio, long InlierCount,
        double RotationDeg, double Scale, double[] Transform, string Status,
        float[] Warped, byte[] OverlapMask, int StatusVersion = 2);

    public static Result Register(float[] image, float[] reference, int width, int height, string mode,
        int maxShift, byte[]? domainMask, bool subpixel, double maxValue, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (mode is "translation" or "")
        {
            var shift = ReferenceAlignment.SearchShift(image, reference, width, height, maxShift, domainMask, token, subpixel);
            var warped = ReferenceAlignment.WarpTranslate(reference, image, width, height, shift.ShiftX, shift.ShiftY, token);
            var overlapMask = new byte[image.Length];
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var rx = x - shift.ShiftX; var ry = y - shift.ShiftY;
                if (rx >= 0 && rx <= width - 1 && ry >= 0 && ry <= height - 1)
                    overlapMask[y * width + x] = 255;
            }
            var (error, quality, overlapRatio, inliers) = Evaluate(image, warped, width, height, domainMask, overlapMask, maxValue, token);
            // 旧流程回归依赖 registrationMeanAbsoluteDifference 等于域内 MAD，这里保持 SearchShift 的结果口径。
            error = shift.MeanAbsoluteDifference;
            if (!double.IsFinite(error) || error == double.MaxValue) error = double.MaxValue;
            return new Result(shift.ShiftX, shift.ShiftY, error, quality, overlapRatio, inliers, 0, 1,
                [1, 0, shift.ShiftX, 0, 1, shift.ShiftY], error == double.MaxValue ? "failed" : "ok", warped, overlapMask);
        }
        if (mode == "features") return RegisterFeatures(image, reference, width, height, domainMask, maxValue, token);
        if (mode == "edges") return RegisterEdges(image, reference, width, height, maxShift, domainMask, subpixel, maxValue, token);
        try
        {
            return RegisterWithEcc(image, reference, width, height, mode, maxShift, domainMask, maxValue, token);
        }
        catch (OpenCVException)
        {
            if (maxShift <= 0) throw new InvalidOperationException($"defect.referenceCompare registration mode '{mode}' failed and no fallback translation tolerance is configured.");
            var fallback = Register(image, reference, width, height, "translation", maxShift, domainMask, subpixel, maxValue, token);
            return fallback with { Status = "fallback-translation" };
        }
    }

    private static Result RegisterWithEcc(float[] image, float[] reference, int width, int height, string mode,
        int maxShift, byte[]? domainMask, double maxValue, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var homography = mode == "homography";
        var motion = mode switch
        {
            "euclidean" => MotionTypes.Euclidean,
            "affine" => MotionTypes.Affine,
            "homography" => MotionTypes.Homography,
            _ => throw new InvalidOperationException("defect.referenceCompare registrationMode must be translation, euclidean, affine or homography.")
        };
        using var imageMat = ToNormalizedMat(image, width, height, maxValue);
        using var referenceMat = ToNormalizedMat(reference, width, height, maxValue);
        using var warp = homography ? new Mat(3, 3, MatType.CV_32FC1, Scalar.All(0)) : new Mat(2, 3, MatType.CV_32FC1, Scalar.All(0));
        warp.Set(0, 0, 1f); warp.Set(1, 1, 1f);
        if (homography) warp.Set(2, 2, 1f);
        using var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(255));
        if (domainMask is not null)
        {
            var maskBytes = new byte[width * height];
            for (var i = 0; i < maskBytes.Length; i++) maskBytes[i] = domainMask[i] != 0 ? (byte)255 : (byte)0;
            mask.SetArray(maskBytes);
        }
        var criteria = new TermCriteria(CriteriaTypes.Count | CriteriaTypes.Eps, 200, 1e-6);
        // template=reference, input=image: warp 把参考坐标映射到当前图坐标；
        // 默认 WarpAffine（非 inverse flag）按此正向变换把参考图重采样到当前图坐标系。
        Cv2.FindTransformECC(referenceMat, imageMat, warp, motion, criteria, mask, 5);
        token.ThrowIfCancellationRequested();
        using var warpedMat = new Mat();
        using var ones = new Mat(height, width, MatType.CV_32FC1, Scalar.All(1));
        using var validMat = new Mat();
        if (homography)
        {
            Cv2.WarpPerspective(referenceMat, warpedMat, warp, new Size(width, height), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            Cv2.WarpPerspective(ones, validMat, warp, new Size(width, height), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        }
        else
        {
            Cv2.WarpAffine(referenceMat, warpedMat, warp, new Size(width, height), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            Cv2.WarpAffine(ones, validMat, warp, new Size(width, height), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        }
        warpedMat.GetArray(out float[] warpedNormalized);
        validMat.GetArray(out float[] valid);
        var warped = new float[width * height];
        var overlapMask = new byte[width * height];
        // 逆归一化回原灰度单位；越界像素填充当前图像，避免边界虚构零值缺陷。
        for (var i = 0; i < warped.Length; i++)
        {
            if (valid[i] > 0.5f)
            {
                warped[i] = (float)(warpedNormalized[i] / 255.0 * maxValue);
                overlapMask[i] = 255;
            }
            else
            {
                warped[i] = image[i];
            }
        }
        var matrix = new double[homography ? 9 : 6];
        warp.GetArray(out float[] rawMatrix);
        // GetArray 对多通道矩阵按元素展开；显式按行列读取更可靠。
        var rows = warp.Rows; var cols = warp.Cols;
        for (var r = 0; r < rows; r++)
        for (var c = 0; c < cols; c++)
            matrix[r * (homography ? 3 : 3) + c] = warp.At<float>(r, c);
        _ = rawMatrix;
        double rotationDeg, scale;
        if (homography)
        {
            var a = matrix[0]; var b = matrix[1]; var c = matrix[3]; var d = matrix[4];
            rotationDeg = Math.Atan2(c, a) * 180.0 / Math.PI;
            scale = Math.Sqrt(Math.Abs(a * d - b * c));
        }
        else
        {
            var a = matrix[0]; var b = matrix[1]; var c = matrix[3]; var d = matrix[4];
            rotationDeg = Math.Atan2(c, a) * 180.0 / Math.PI;
            scale = Math.Sqrt(Math.Abs(a * d - b * c));
        }
        var (error, quality, overlapRatio, inliers) = Evaluate(image, warped, width, height, domainMask, overlapMask, maxValue, token);
        var shiftX = homography ? matrix[2] / Math.Max(1e-9, matrix[8]) : matrix[2];
        var shiftY = homography ? matrix[5] / Math.Max(1e-9, matrix[8]) : matrix[5];
        return new Result(shiftX, shiftY, error, quality, overlapRatio, inliers, rotationDeg, scale, matrix,
            overlapRatio <= 0 ? "failed" : "ok", warped, overlapMask);
    }

    private static Mat ToNormalizedMat(float[] values, int width, int height, double maxValue)
    {
        var data = new float[values.Length];
        var scale = maxValue > 0 ? 255.0 / maxValue : 1;
        for (var i = 0; i < values.Length; i++) data[i] = (float)Math.Clamp(values[i] * scale, 0, 255);
        var mat = new Mat(height, width, MatType.CV_32FC1);
        mat.SetArray(data);
        return mat;
    }

    /// <summary>Warp auxiliary arrays (e.g. model std-dev) with the transform recorded by Register.</summary>
    public static float[] Warp(float[] values, float[] fill, int width, int height, string mode,
        double[] transform, out byte[] validMask)
    {
        if (width < 1 || height < 1 || values.Length != checked(width * height) || fill.Length != values.Length)
            throw new InvalidOperationException("Warp buffers must match positive image dimensions.");
        validMask = new byte[values.Length];
        if (mode is "translation" or "")
        {
            var shiftX = transform.Length >= 6 ? transform[2] : 0;
            var shiftY = transform.Length >= 6 ? transform[5] : 0;
            var warped = ReferenceAlignment.WarpTranslate(values, fill, width, height, shiftX, shiftY);
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var rx = x - shiftX; var ry = y - shiftY;
                if (rx >= 0 && rx <= width - 1 && ry >= 0 && ry <= height - 1) validMask[y * width + x] = 255;
            }
            return warped;
        }
        using var src = new Mat(height, width, MatType.CV_32FC1);
        src.SetArray(values);
        using var ones = new Mat(height, width, MatType.CV_32FC1, Scalar.All(1));
        using var warpedMat = new Mat();
        using var validMat = new Mat();
        if (mode == "homography")
        {
            using var matrix = new Mat(3, 3, MatType.CV_64FC1);
            for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++) matrix.Set(r, c, transform[r * 3 + c]);
            Cv2.WarpPerspective(src, warpedMat, matrix, new Size(width, height), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            Cv2.WarpPerspective(ones, validMat, matrix, new Size(width, height), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        }
        else
        {
            using var matrix = new Mat(2, 3, MatType.CV_64FC1);
            for (var r = 0; r < 2; r++) for (var c = 0; c < 3; c++) matrix.Set(r, c, transform[r * 3 + c]);
            Cv2.WarpAffine(src, warpedMat, matrix, new Size(width, height), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            Cv2.WarpAffine(ones, validMat, matrix, new Size(width, height), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        }
        warpedMat.GetArray(out float[] warpedValues);
        validMat.GetArray(out float[] valid);
        for (var i = 0; i < warpedValues.Length; i++)
        {
            if (valid[i] > 0.5f) validMask[i] = 255;
            else warpedValues[i] = fill[i];
        }
        return warpedValues;
    }

    public static (double Error, double Quality, double OverlapRatio, long InlierCount) Evaluate(
        float[] image, float[] reference, int width, int height, byte[]? domainMask, byte[]? overlapMask,
        double maxValue, CancellationToken token)
    {
        double sumAbs = 0; double sumImage = 0; double sumReference = 0;
        long count = 0; long domainCount = 0; long overlapCount = 0;
        double min = double.MaxValue, max = double.MinValue;
        for (var i = 0; i < image.Length; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            var inDomain = domainMask is null || domainMask[i] != 0;
            if (inDomain) domainCount++;
            var inOverlap = overlapMask is null || overlapMask[i] != 0;
            if (inOverlap) overlapCount++;
            if (!inDomain || !inOverlap) continue;
            var a = image[i]; var b = reference[i];
            sumAbs += Math.Abs(a - b);
            sumImage += a; sumReference += b;
            min = Math.Min(min, Math.Min(a, b)); max = Math.Max(max, Math.Max(a, b));
            count++;
        }
        if (count == 0) return (double.MaxValue, 0, 0, 0);
        var error = sumAbs / count;
        var meanA = sumImage / count; var meanB = sumReference / count;
        double covariance = 0, varianceA = 0, varianceB = 0;
        if (count > 1)
        {
            for (var i = 0; i < image.Length; i++)
            {
                if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                if ((domainMask is not null && domainMask[i] == 0) || (overlapMask is not null && overlapMask[i] == 0)) continue;
                var da = image[i] - meanA; var db = reference[i] - meanB;
                covariance += da * db; varianceA += da * da; varianceB += db * db;
            }
        }
        double quality;
        if (varianceA > 1e-9 && varianceB > 1e-9)
        {
            var ncc = covariance / Math.Sqrt(varianceA * varianceB);
            quality = Math.Clamp((ncc + 1) / 2, 0, 1);
        }
        else
        {
            var range = maxValue > 0 ? maxValue : Math.Max(1, max - min);
            quality = Math.Clamp(1 - error / range, 0, 1);
        }
        var overlapRatio = domainCount > 0 ? (double)overlapCount / domainCount : 0;
        return (error, quality, Math.Clamp(overlapRatio, 0, 1), count);
    }

    private static Result RegisterFeatures(float[] image, float[] reference, int width, int height,
        byte[]? domainMask, double maxValue, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var scene = ToGray8(image, width, height, maxValue);
        using var template = ToGray8(reference, width, height, maxValue);
        var options = new FeatureMatchingAlgorithms.Options(
            "orb", 1000, 0.04, 0.85, "similarity", 4, 4, 4, 0.1, 16, 40, 60, 160, 0, 0, null, null);
        // 配准图经常只有几十像素高，沿用 match.feature 的 31px 边缘带会把角点全部裁掉。
        using var detector = ORB.Create(1000, 1.2f, 6, 8, 0, 2, ORBScoreType.Harris, 16, 8);
        using var sceneDesc = new Mat();
        using var templateDesc = new Mat();
        FeatureMatchingAlgorithms.Detect(detector, scene, null, sceneDesc, out var sceneKeypoints, "scene");
        FeatureMatchingAlgorithms.Detect(detector, template, null, templateDesc, out var templateKeypoints, "template");
        var outcome = FeatureMatchingAlgorithms.Match(options, scene, template, sceneDesc, templateDesc,
            sceneKeypoints, templateKeypoints, token);
        if (!outcome.Found || outcome.Matrix.Length < 6)
            return Unaligned(image, reference, width, height, domainMask, maxValue, token);
        var transform = new double[6];
        Array.Copy(outcome.Matrix, transform, 6);
        var warped = Warp(reference, image, width, height, "affine", transform, out var valid);
        var (error, quality, overlapRatio, _) = Evaluate(image, warped, width, height, domainMask, valid, maxValue, token);
        return new Result(transform[2], transform[5], error, quality, overlapRatio, outcome.InlierCount,
            outcome.AngleDeg, outcome.Scale <= 0 ? 1 : outcome.Scale, transform,
            overlapRatio <= 0 ? "failed" : "ok", warped, valid);
    }

    private static Result RegisterEdges(float[] image, float[] reference, int width, int height, int maxShift,
        byte[]? domainMask, bool subpixel, double maxValue, CancellationToken token)
    {
        var imageEdges = GradientMagnitude(image, width, height);
        var referenceEdges = GradientMagnitude(reference, width, height);
        var edgeMax = 1d;
        foreach (var value in imageEdges) edgeMax = Math.Max(edgeMax, value);
        foreach (var value in referenceEdges) edgeMax = Math.Max(edgeMax, value);
        // 平坦区域梯度接近 0，全图 MAD 会把平移判成 0。只在边缘邻域里搜索。
        var edgeDomain = EdgeDomain(imageEdges, referenceEdges, width, height, domainMask, Math.Max(maxShift, 2), edgeMax);
        Result pose;
        if (maxShift > 0)
            pose = Register(imageEdges, referenceEdges, width, height, "translation", maxShift, edgeDomain, subpixel, edgeMax, token);
        else
        {
            try
            {
                pose = RegisterWithEcc(imageEdges, referenceEdges, width, height, "euclidean", maxShift, edgeDomain, edgeMax, token);
            }
            catch (OpenCVException)
            {
                return Unaligned(image, reference, width, height, domainMask, maxValue, token);
            }
        }
        if (pose.Status == "failed")
            return Unaligned(image, reference, width, height, domainMask, maxValue, token);
        var mode = pose.Transform.Length >= 9 ? "homography" : maxShift > 0 ? "translation" : "euclidean";
        var warped = Warp(reference, image, width, height, mode, pose.Transform, out var valid);
        var (error, quality, overlapRatio, inliers) = Evaluate(image, warped, width, height, domainMask, valid, maxValue, token);
        return new Result(pose.ShiftX, pose.ShiftY, error, quality, overlapRatio, Math.Max(pose.InlierCount, inliers),
            pose.RotationDeg, pose.Scale, pose.Transform, overlapRatio <= 0 ? "failed" : "ok", warped, valid);
    }

    private static Result Unaligned(float[] image, float[] reference, int width, int height,
        byte[]? domainMask, double maxValue, CancellationToken token)
    {
        var overlap = new byte[reference.Length];
        Array.Fill(overlap, (byte)255);
        var (error, quality, overlapRatio, inliers) = Evaluate(image, reference, width, height, domainMask, overlap, maxValue, token);
        return new Result(0, 0, error, quality, overlapRatio, inliers, 0, 1, [1, 0, 0, 0, 1, 0], "failed",
            (float[])reference.Clone(), overlap);
    }

    internal static Mat ToGray8(float[] values, int width, int height, double maxValue)
    {
        using var normalized = ToNormalizedMat(values, width, height, maxValue);
        var gray = new Mat();
        normalized.ConvertTo(gray, MatType.CV_8UC1);
        return gray;
    }

    private static float[] GradientMagnitude(float[] values, int width, int height)
    {
        using var mat = new Mat(height, width, MatType.CV_32FC1);
        mat.SetArray(values);
        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(mat, gx, MatType.CV_32F, 1, 0, 3, 0.25);
        Cv2.Sobel(mat, gy, MatType.CV_32F, 0, 1, 3, 0.25);
        gx.GetArray(out float[] xs);
        gy.GetArray(out float[] ys);
        var magnitude = new float[values.Length];
        for (var i = 0; i < magnitude.Length; i++)
            magnitude[i] = (float)Math.Sqrt(xs[i] * xs[i] + ys[i] * ys[i]);
        return magnitude;
    }

    private static byte[] EdgeDomain(float[] imageEdges, float[] referenceEdges, int width, int height,
        byte[]? domainMask, int radius, double edgeMax)
    {
        var threshold = Math.Max(1.0, edgeMax * 0.12);
        var seeds = new byte[imageEdges.Length];
        var seedCount = 0;
        for (var i = 0; i < seeds.Length; i++)
        {
            if (domainMask is not null && domainMask[i] == 0) continue;
            if (imageEdges[i] < threshold && referenceEdges[i] < threshold) continue;
            seeds[i] = 255;
            seedCount++;
        }
        if (seedCount < 16) return domainMask ?? Fill(seeds.Length);
        var dilated = new byte[seeds.Length];
        var r = Math.Clamp(radius, 1, 12);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (seeds[y * width + x] == 0) continue;
            var y0 = Math.Max(0, y - r);
            var y1 = Math.Min(height - 1, y + r);
            var x0 = Math.Max(0, x - r);
            var x1 = Math.Min(width - 1, x + r);
            for (var yy = y0; yy <= y1; yy++)
            for (var xx = x0; xx <= x1; xx++)
            {
                var index = yy * width + xx;
                if (domainMask is not null && domainMask[index] == 0) continue;
                dilated[index] = 255;
            }
        }
        return dilated;
    }

    private static byte[] Fill(int length)
    {
        var mask = new byte[length];
        Array.Fill(mask, (byte)255);
        return mask;
    }
}

public static partial class ReferenceCompareOperations
{
    /// <summary>
    /// Fills the holes of a binary mask in place: the external contours of the mask are filled, so
    /// interior gaps become foreground. OpenCV contour details stay in the algorithm layer.
    /// </summary>
    public static void FillHoles(Mat mask)
    {
        using var filled = new Mat(mask.Size(), MatType.CV_8UC1, Scalar.All(0));
        Cv2.FindContours(mask, out Point[][] contours, out HierarchyIndex[] _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours) Cv2.DrawContours(filled, new[] { contour }, -1, Scalar.All(255), -1);
        filled.CopyTo(mask);
    }

    public static void Normalize(ref float[] source, ref float[] reference, int width, int height,
        byte[] domainMask, string normalization, double gamma, int window, double maxValue, CancellationToken token)
    {
        if (normalization is "none" or "") return;
        token.ThrowIfCancellationRequested();
        var sourceCopy = (float[])source.Clone();
        var referenceCopy = (float[])reference.Clone();
        switch (normalization)
        {
            case "meanstd":
                {
                    var (meanS, stdS) = MeanStd(sourceCopy, domainMask, token);
                    var (meanR, stdR) = MeanStd(referenceCopy, domainMask, token);
                    if (stdS > 1e-9)
                    {
                        var gain = stdR / stdS;
                        for (var i = 0; i < sourceCopy.Length; i++)
                            sourceCopy[i] = (float)((sourceCopy[i] - meanS) * gain + meanR);
                    }
                    else
                    {
                        for (var i = 0; i < sourceCopy.Length; i++)
                            sourceCopy[i] = (float)(sourceCopy[i] - meanS + meanR);
                    }
                    break;
                }
            case "histogrammatch":
                HistogramMatch(sourceCopy, referenceCopy, domainMask, token);
                break;
            case "gamma":
                {
                    var maximum = Math.Max(1e-9, maxValue);
                    for (var i = 0; i < sourceCopy.Length; i++)
                    {
                        var normalized = Math.Clamp(sourceCopy[i] / maximum, 0, 1);
                        sourceCopy[i] = (float)(Math.Pow(normalized, gamma) * maximum);
                    }
                    break;
                }
            case "flatfield":
                {
                    var target = Mean(referenceCopy, domainMask, token);
                    var sigma = Math.Max(1.0, window / 6.0);
                    FlattenBackground(sourceCopy, width, height, sigma, target, token);
                    FlattenBackground(referenceCopy, width, height, sigma, target, token);
                    break;
                }
            default:
                throw new InvalidOperationException("defect.referenceCompare normalization must be none, meanStd, histogramMatch, gamma or flatField.");
        }
        source = sourceCopy;
        reference = referenceCopy;
    }

    private static void FlattenBackground(float[] values, int width, int height, double sigma, double target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var mat = new Mat(height, width, MatType.CV_32FC1);
        mat.SetArray(values);
        using var blurred = new Mat();
        Cv2.GaussianBlur(mat, blurred, new Size(0, 0), sigma);
        blurred.GetArray(out float[] background);
        for (var i = 0; i < values.Length; i++) values[i] = (float)(values[i] - background[i] + target);
    }

    private static (double Mean, double Std) MeanStd(float[] values, byte[] domainMask, CancellationToken token)
    {
        double sum = 0, sumSquare = 0; long count = 0;
        for (var i = 0; i < values.Length; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (domainMask[i] == 0) continue;
            sum += values[i]; sumSquare += (double)values[i] * values[i]; count++;
        }
        if (count == 0) return (0, 0);
        var mean = sum / count;
        return (mean, Math.Sqrt(Math.Max(0, sumSquare / count - mean * mean)));
    }

    private static double Mean(float[] values, byte[] domainMask, CancellationToken token)
    {
        double sum = 0; long count = 0;
        for (var i = 0; i < values.Length; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (domainMask[i] == 0) continue;
            sum += values[i]; count++;
        }
        return count > 0 ? sum / count : 0;
    }

    private static void HistogramMatch(float[] source, float[] reference, byte[] domainMask, CancellationToken token)
    {
        var sourceSamples = new List<float>();
        var referenceSamples = new List<float>();
        var stride = Math.Max(1, source.Length / 200_000);
        for (var i = 0; i < source.Length; i += stride)
        {
            if (domainMask[i] == 0) continue;
            sourceSamples.Add(source[i]); referenceSamples.Add(reference[i]);
        }
        if (sourceSamples.Count < 2) return;
        sourceSamples.Sort(); referenceSamples.Sort();
        var mapped = new float[source.Length];
        for (var i = 0; i < source.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var value = source[i];
            var index = LowerBound(sourceSamples, value);
            var fraction = Math.Clamp(index / (double)(sourceSamples.Count - 1), 0, 1);
            var position = fraction * (referenceSamples.Count - 1);
            var lower = (int)Math.Floor(position);
            var upper = Math.Min(referenceSamples.Count - 1, lower + 1);
            var t = position - lower;
            mapped[i] = (float)(referenceSamples[lower] * (1 - t) + referenceSamples[upper] * t);
        }
        Array.Copy(mapped, source, mapped.Length);
    }

    private static int LowerBound(List<float> sorted, float value)
    {
        int low = 0, high = sorted.Count;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (sorted[mid] < value) low = mid + 1; else high = mid;
        }
        return low;
    }

    public static float[] DifferenceMap(float[] source, float[] reference, int width, int height,
        string compareMode, string polarity, byte[] domainMask, int window, double maxValue, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var length = source.Length;
        var result = new float[length];
        switch (compareMode)
        {
            case "squareddifference":
                for (var i = 0; i < length; i++)
                {
                    var signed = source[i] - reference[i];
                    var oriented = Orient(signed, polarity);
                    result[i] = (float)(oriented * oriented);
                }
                break;
            case "normalizeddifference":
                for (var i = 0; i < length; i++)
                {
                    var signed = source[i] - reference[i];
                    var oriented = Orient(signed, polarity);
                    result[i] = (float)(oriented / (Math.Max(1e-6, 0.5 * (source[i] + reference[i])) + 1.0) * 100.0);
                }
                break;
            case "gradientdifference":
                {
                    using var sourceMat = new Mat(height, width, MatType.CV_32FC1);
                    using var referenceMat = new Mat(height, width, MatType.CV_32FC1);
                    sourceMat.SetArray(source); referenceMat.SetArray(reference);
                    using var gxS = new Mat(); using var gyS = new Mat();
                    using var gxR = new Mat(); using var gyR = new Mat();
                    Cv2.Sobel(sourceMat, gxS, MatType.CV_32F, 1, 0, ksize: 3, scale: 0.25);
                    Cv2.Sobel(sourceMat, gyS, MatType.CV_32F, 0, 1, ksize: 3, scale: 0.25);
                    Cv2.Sobel(referenceMat, gxR, MatType.CV_32F, 1, 0, ksize: 3, scale: 0.25);
                    Cv2.Sobel(referenceMat, gyR, MatType.CV_32F, 0, 1, ksize: 3, scale: 0.25);
                    float[] gxs = new float[length], gys = new float[length], gxr = new float[length], gyr = new float[length];
                    gxS.GetArray(out gxs); gyS.GetArray(out gys); gxR.GetArray(out gxr); gyR.GetArray(out gyr);
                    for (var i = 0; i < length; i++)
                    {
                        var dx = gxs[i] - gxr[i]; var dy = gys[i] - gyr[i];
                        var magnitude = (float)Math.Sqrt(dx * dx + dy * dy);
                        var signed = source[i] - reference[i];
                        var oriented = Orient(signed, polarity);
                        result[i] = (polarity == "both" || oriented > 0) ? magnitude : 0;
                    }
                    break;
                }
            case "edgedifference":
                {
                    using var sourceMat = ReferenceRegistration.ToGray8(source, width, height, maxValue);
                    using var referenceMat = ReferenceRegistration.ToGray8(reference, width, height, maxValue);
                    using var sourceEdges = new Mat();
                    using var referenceEdges = new Mat();
                    Cv2.Canny(sourceMat, sourceEdges, 40, 120);
                    Cv2.Canny(referenceMat, referenceEdges, 40, 120);
                    sourceEdges.GetArray(out byte[] sourceEdge);
                    referenceEdges.GetArray(out byte[] referenceEdge);
                    for (var i = 0; i < length; i++)
                    {
                        var keep = polarity == "both" || Orient(source[i] - reference[i], polarity) > 0;
                        result[i] = keep ? Math.Abs(sourceEdge[i] - referenceEdge[i]) : 0;
                    }
                    break;
                }
            case "texturedifference":
                {
                    var windowSize = window < 3 ? 3 : window % 2 == 0 ? window + 1 : window;
                    var sourceTexture = ReferenceAlignment.LocalStdDev(source, width, height, windowSize, token);
                    var referenceTexture = ReferenceAlignment.LocalStdDev(reference, width, height, windowSize, token);
                    for (var i = 0; i < length; i++)
                        result[i] = (float)Orient(sourceTexture[i] - referenceTexture[i], polarity);
                    break;
                }
            case "structuraldifference":
                {
                    ComputeSsimMap(source, reference, width, height, window, out var ssim);
                    for (var i = 0; i < length; i++)
                    {
                        var signed = source[i] - reference[i];
                        var oriented = Orient(signed, polarity);
                        var value = Math.Clamp((1 - ssim[i]) * 0.5 * (maxValue > 0 ? maxValue : 255), 0, maxValue > 0 ? maxValue : 255);
                        result[i] = polarity == "both" || oriented > 0 ? (float)value : 0;
                    }
                    break;
                }
            default:
                for (var i = 0; i < length; i++)
                    result[i] = (float)Orient(source[i] - reference[i], polarity);
                break;
        }
        for (var i = 0; i < length; i++)
            if (domainMask[i] == 0 || !float.IsFinite(result[i]) || result[i] < 0) result[i] = 0;
        return result;
    }

    private static double Orient(double signed, string polarity) => polarity switch
    {
        "bright" => Math.Max(0, signed),
        "dark" => Math.Max(0, -signed),
        _ => Math.Abs(signed)
    };

    private static void ComputeSsimMap(float[] source, float[] reference, int width, int height, int window, out float[] ssim)
    {
        var sigma = Math.Max(1.0, Math.Clamp(window, 3, 101) / 6.0);
        using var a = new Mat(height, width, MatType.CV_32FC1);
        using var b = new Mat(height, width, MatType.CV_32FC1);
        a.SetArray(source); b.SetArray(reference);
        using var muA = new Mat(); using var muB = new Mat();
        Cv2.GaussianBlur(a, muA, new Size(0, 0), sigma);
        Cv2.GaussianBlur(b, muB, new Size(0, 0), sigma);
        muA.GetArray(out float[] meanA); muB.GetArray(out float[] meanB);
        using var aa = new Mat(); using var bb = new Mat(); using var ab = new Mat();
        Cv2.Multiply(a, a, aa); Cv2.Multiply(b, b, bb); Cv2.Multiply(a, b, ab);
        using var muAA = new Mat(); using var muBB = new Mat(); using var muAB = new Mat();
        Cv2.GaussianBlur(aa, muAA, new Size(0, 0), sigma);
        Cv2.GaussianBlur(bb, muBB, new Size(0, 0), sigma);
        Cv2.GaussianBlur(ab, muAB, new Size(0, 0), sigma);
        muAA.GetArray(out float[] meanAA); muBB.GetArray(out float[] meanBB); muAB.GetArray(out float[] meanAB);
        ssim = new float[source.Length];
        const double c1 = 6.5025; // (0.01 * 255)^2
        const double c2 = 58.5225; // (0.03 * 255)^2
        for (var i = 0; i < ssim.Length; i++)
        {
            var varianceA = Math.Max(0, meanAA[i] - meanA[i] * meanA[i]);
            var varianceB = Math.Max(0, meanBB[i] - meanB[i] * meanB[i]);
            var covariance = meanAB[i] - meanA[i] * meanB[i];
            var numerator = (2 * meanA[i] * meanB[i] + c1) * (2 * covariance + c2);
            var denominator = (meanA[i] * meanA[i] + meanB[i] * meanB[i] + c1) * (varianceA + varianceB + c2);
            ssim[i] = denominator > 1e-9 ? (float)(numerator / denominator) : 1f;
        }
    }

    public static byte[] BuildMask(int width, int height, float[] difference, float[]? variation, byte[] domainMask, byte[]? excludeMask,
        byte[]? saturationMask, byte[]? criticalMask, double weakThreshold, double strongThreshold,
        double variationK, double criticalThreshold, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var length = difference.Length;
        var effectiveDomain = new bool[length];
        for (var i = 0; i < length; i++)
            effectiveDomain[i] = domainMask[i] != 0
                && (excludeMask is null || excludeMask[i] == 0)
                && (saturationMask is null || saturationMask[i] == 0);
        var strongMask = new byte[length];
        var weakMask = new byte[length];
        for (var i = 0; i < length; i++)
        {
            if (!effectiveDomain[i]) continue;
            var inCritical = criticalMask is not null && criticalMask[i] != 0;
            var baseStrong = inCritical && criticalThreshold > 0 ? criticalThreshold : strongThreshold;
            var baseWeak = inCritical && criticalThreshold > 0 ? Math.Min(weakThreshold, criticalThreshold) : weakThreshold;
            var offset = variationK > 0 && variation is not null ? variationK * variation[i] : 0;
            if (difference[i] >= baseStrong + offset) strongMask[i] = 255;
            if (difference[i] >= baseWeak + offset) weakMask[i] = 255;
        }
        if (weakThreshold >= strongThreshold && criticalThreshold <= 0) return strongMask;
        var labels = new int[length];
        var label = 0;
        var stack = new Stack<int>();
        var offsets = new (int Dx, int Dy)[] { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1) };
        for (var i = 0; i < length; i++)
        {
            if (weakMask[i] == 0 || labels[i] != 0) continue;
            label++;
            labels[i] = label;
            stack.Push(i);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                var cx = current % width; var cy = current / width;
                foreach (var (dx, dy) in offsets)
                {
                    var nx = cx + dx; var ny = cy + dy;
                    if ((uint)nx >= (uint)width || (uint)ny >= (uint)height) continue;
                    var ni = ny * width + nx;
                    if (weakMask[ni] == 0 || labels[ni] != 0) continue;
                    labels[ni] = label;
                    stack.Push(ni);
                }
            }
        }
        var hasStrong = new bool[label + 1];
        for (var i = 0; i < length; i++)
            if (labels[i] > 0 && strongMask[i] != 0) hasStrong[labels[i]] = true;
        var result = new byte[length];
        for (var i = 0; i < length; i++)
            if (labels[i] > 0 && hasStrong[labels[i]]) result[i] = 255;
        return result;
    }

    public static byte[] DilateEllipse(byte[] mask, int width, int height, int radius)
    {
        using var defectMat = new Mat(height, width, MatType.CV_8UC1);
        defectMat.SetArray(mask);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * radius + 1, 2 * radius + 1));
        using var dilated = new Mat();
        Cv2.Dilate(defectMat, dilated, kernel);
        dilated.GetArray(out byte[] dilatedBytes);
        return dilatedBytes;
    }

    public static float[] ComputeGradientMagnitude(float[] values, int width, int height)
    {
        using var mat = new Mat(height, width, MatType.CV_32FC1);
        mat.SetArray(values);
        using var gx = new Mat();
        using var gy = new Mat();
        using var mag = new Mat();
        Cv2.Sobel(mat, gx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(mat, gy, MatType.CV_32F, 0, 1, 3);
        Cv2.Magnitude(gx, gy, mag);
        mag.GetArray(out float[] result);
        return result;
    }

    public static Mat BuildInfernoHeatmap(byte[] grayBytes, int width, int height)
    {
        using var gray = new Mat(height, width, MatType.CV_8UC1);
        gray.SetArray(grayBytes);
        var color = new Mat();
        try
        {
            Cv2.ApplyColorMap(gray, color, ColormapTypes.Inferno);
            return color;
        }
        catch
        {
            color.Dispose();
            throw;
        }
    }

    public static double ComputeContourPerimeter(IReadOnlyList<VisionPoint2D> contour)
    {
        var contourPoints = contour.Select(point => new Point((int)Math.Round(point.X), (int)Math.Round(point.Y))).ToArray();
        return Cv2.ArcLength(contourPoints, true);
    }
}
