using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>image.difference 的配准实现：整数/亚像素平移、相位相关、ECC 平移/欧氏/仿射。
/// 配准失败一律抛 InvalidOperationException，绝不返回未配准的“正常”结果。</summary>
internal sealed class DifferenceRegistrationResult : IDisposable
{
    public string Mode { get; init; } = "translation";
    public string Status { get; init; } = "ok";
    public double ShiftX { get; init; }
    public double ShiftY { get; init; }
    public double RotationDeg { get; init; }
    public double Scale { get; init; } = 1;
    public double Error { get; init; }
    public double Quality { get; init; }
    public double OverlapRatio { get; init; }
    public long ValidPixelCount { get; init; }
    public double[] Transform { get; init; } = [1, 0, 0, 0, 1, 0];
    public required Mat WarpedReference { get; init; }
    public required Mat ValidMask { get; init; }

    public void Dispose()
    {
        WarpedReference.Dispose();
        ValidMask.Dispose();
    }
}

internal static class ImageDifferenceRegistration
{
    public static DifferenceRegistrationResult Register(
        Mat image, Mat reference, Mat? domainMask, string mode, int maxShift,
        bool subpixel, double maxRotationDeg, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (image.Empty() || reference.Empty() || image.Size() != reference.Size())
            throw new InvalidOperationException("image.difference registration requires equal-size non-empty images.");
        if (image.Type() != MatType.CV_32FC1 || reference.Type() != MatType.CV_32FC1)
            throw new InvalidOperationException("image.difference registration requires CV_32FC1 grayscale images.");
        var width = image.Cols;
        var height = image.Rows;
        var domainBytes = domainMask is null ? null : ToBytes(domainMask, cancellationToken);
        Mat? warpedReference = null;
        Mat? validMask = null;
        double shiftX = 0, shiftY = 0, rotationDeg = 0, scale = 1;
        double[] transform;
        try
        {
            switch (mode)
            {
                case "translation":
                case "subpixelTranslation":
                case "phaseCorrelation":
                {
                    var (sx, sy) = mode switch
                    {
                        "phaseCorrelation" => PhaseCorrelationShift(image, reference, width, height, cancellationToken),
                        "subpixelTranslation" when maxShift == 0 => PhaseCorrelationShift(image, reference, width, height, cancellationToken),
                        _ => MadShift(image, reference, width, height, maxShift, domainBytes, mode == "subpixelTranslation" || subpixel, cancellationToken)
                    };
                    ValidateShiftBounds(sx, sy, maxShift, mode);
                    shiftX = sx; shiftY = sy;
                    transform = [1, 0, shiftX, 0, 1, shiftY];
                    (warpedReference, validMask) = WarpReference(image, reference, width, height, transform, domainBytes, cancellationToken);
                    break;
                }
                case "ecc":
                case "rotation":
                case "affine":
                {
                    var eccResult = EccRegister(image, reference, width, height, domainBytes, mode, maxShift, maxRotationDeg, cancellationToken);
                    shiftX = eccResult.ShiftX; shiftY = eccResult.ShiftY;
                    rotationDeg = eccResult.RotationDeg; scale = eccResult.Scale;
                    transform = eccResult.Transform;
                    ValidateShiftBounds(shiftX, shiftY, maxShift, mode);
                    (warpedReference, validMask) = WarpReference(image, reference, width, height, transform, domainBytes, cancellationToken);
                    break;
                }
                default:
                    throw new InvalidOperationException($"image.difference registration mode '{mode}' is not supported.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            var evaluation = Evaluate(image, warpedReference, validMask, domainBytes, cancellationToken);
            if (evaluation.Error == double.MaxValue || evaluation.OverlapRatio <= 0)
                throw new InvalidOperationException($"image.difference registration mode '{mode}' failed: transformed reference has no valid overlap with the image or domain.");
            if (!double.IsFinite(shiftX) || !double.IsFinite(shiftY) || !double.IsFinite(rotationDeg) || !double.IsFinite(scale))
                throw new InvalidOperationException($"image.difference registration mode '{mode}' produced non-finite transform values.");
            return new DifferenceRegistrationResult
            {
                Mode = mode, Status = "ok", ShiftX = shiftX, ShiftY = shiftY, RotationDeg = rotationDeg, Scale = scale,
                Error = evaluation.Error, Quality = evaluation.Quality, OverlapRatio = evaluation.OverlapRatio,
                ValidPixelCount = evaluation.ValidPixelCount, Transform = transform,
                WarpedReference = warpedReference, ValidMask = validMask
            };
        }
        catch
        {
            warpedReference?.Dispose();
            validMask?.Dispose();
            throw;
        }
    }
    private static byte[]? ToBytes(Mat mask, CancellationToken cancellationToken)
    {
        if (mask.Empty()) return null;
        if (mask.Depth() != MatType.CV_8U || mask.Channels() != 1)
            throw new InvalidOperationException("image.difference registration mask must be an 8-bit single-channel image.");
        var rows = mask.AsRows<byte>();
        var bytes = new byte[rows.Count * mask.Cols];
        for (var y = 0; y < rows.Count; y++)
        {
            if ((y & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            var row = rows[y];
            for (var x = 0; x < row.Length; x++) bytes[y * mask.Cols + x] = row[x] != 0 ? (byte)255 : (byte)0;
        }
        return bytes;
    }

    private static float[] ToFloatArray(Mat mat, CancellationToken cancellationToken)
    {
        var rows = mat.AsRows<float>();
        var values = new float[rows.Count * mat.Cols];
        for (var y = 0; y < rows.Count; y++)
        {
            if ((y & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            rows[y].CopyTo(values.AsSpan(y * mat.Cols, mat.Cols));
        }
        return values;
    }

    private static (double X, double Y) MadShift(
        Mat image, Mat reference, int width, int height, int maxShift, byte[]? domainMask,
        bool subpixel, CancellationToken cancellationToken)
    {
        if (maxShift <= 0)
            throw new InvalidOperationException("image.difference translation registration requires registrationTolerance greater than zero.");
        var imageValues = ToFloatArray(image, cancellationToken);
        var referenceValues = ToFloatArray(reference, cancellationToken);
        var shift = ReferenceAlignment.SearchShift(imageValues, referenceValues, width, height, maxShift,
            domainMask, cancellationToken, subpixel);
        if (shift.MeanAbsoluteDifference == double.MaxValue)
            throw new InvalidOperationException("image.difference translation registration failed: no valid overlap for any candidate shift.");
        return (shift.ShiftX, shift.ShiftY);
    }

    private static (double X, double Y) PhaseCorrelationShift(
        Mat image, Mat reference, int width, int height, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var hanning = new Mat();
        Cv2.CreateHanningWindow(hanning, new Size(width, height), MatType.CV_32FC1);
        var point = Cv2.PhaseCorrelate(image, reference, hanning, out var response);
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(response))
            throw new InvalidOperationException("image.difference phase correlation failed: non-finite result.");
        if (response <= 1e-9)
            throw new InvalidOperationException("image.difference phase correlation failed: response peak is below the reliability threshold.");
        var imageValues = ToFloatArray(image, cancellationToken);
        var referenceValues = ToFloatArray(reference, cancellationToken);
        // OpenCV phaseCorrelate 的符号取决于参数顺序；用重叠区 MAD 直接选出正确方向。
        var positive = ScoreTranslation(imageValues, referenceValues, width, height, point.X, point.Y, null, cancellationToken);
        var negative = ScoreTranslation(imageValues, referenceValues, width, height, -point.X, -point.Y, null, cancellationToken);
        var (initialX, initialY) = negative < positive ? (-point.X, -point.Y) : (point.X, point.Y);
        return RefineTranslation(imageValues, referenceValues, width, height, null, initialX, initialY, cancellationToken);
    }

    private static (double X, double Y) RefineTranslation(
        float[] image, float[] reference, int width, int height, byte[]? domainMask,
        double startX, double startY, CancellationToken cancellationToken)
    {
        var samples = new List<int>();
        var validCount = 0;
        for (var i = 0; i < image.Length; i++)
        {
            if ((i & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (domainMask is not null && domainMask[i] == 0) continue;
            validCount++;
        }
        if (validCount == 0) return (startX, startY);
        var stride = Math.Max(1, (validCount + 16_383) / 16_384);
        var seen = 0;
        for (var i = 0; i < image.Length; i++)
        {
            if ((i & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (domainMask is not null && domainMask[i] == 0) continue;
            if (seen % stride == 0) samples.Add(i);
            seen++;
        }
        double Objective(double sx, double sy)
        {
            double sum = 0; long count = 0;
            foreach (var index in samples)
            {
                var x = index % width; var y = index / width;
                if (!ReferenceAlignment.TrySampleBilinear(reference, width, height, x - sx, y - sy, out var value)) continue;
                var delta = image[index] - value;
                sum += delta * delta;
                count++;
            }
            return count == 0 ? double.MaxValue : sum / count;
        }
        double cx = startX, cy = startY;
        foreach (var step in new[] { 0.75, 0.375, 0.1875, 0.09375, 0.046875, 0.0234375, 0.01171875 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var pass = 0; pass < 2; pass++)
            {
                var center = Objective(cx, cy);
                var left = Objective(cx - step, cy);
                var right = Objective(cx + step, cy);
                if (left < center && left <= right) cx -= step;
                else if (right < center)
                {
                    var curvature = left - 2 * center + right;
                    if (curvature > 1e-12)
                    {
                        var candidate = cx + Math.Clamp(0.5 * step * (left - right) / curvature, -step, step);
                        if (Objective(candidate, cy) < center) cx = candidate;
                    }
                    else cx += step;
                }
                center = Objective(cx, cy);
                var up = Objective(cx, cy - step);
                var down = Objective(cx, cy + step);
                if (up < center && up <= down) cy -= step;
                else if (down < center)
                {
                    var curvature = up - 2 * center + down;
                    if (curvature > 1e-12)
                    {
                        var candidate = cy + Math.Clamp(0.5 * step * (up - down) / curvature, -step, step);
                        if (Objective(cx, candidate) < center) cy = candidate;
                    }
                    else cy += step;
                }
            }
        }
        return (cx, cy);
    }

    private static double ScoreTranslation(float[] image, float[] reference, int width, int height,
        double shiftX, double shiftY, byte[]? domainMask, CancellationToken cancellationToken)
    {
        double sum = 0; long count = 0;
        for (var y = 0; y < height; y++)
        {
            if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                if (domainMask is not null && domainMask[y * width + x] == 0) continue;
                if (!ReferenceAlignment.TrySampleBilinear(reference, width, height, x - shiftX, y - shiftY, out var referenceValue)) continue;
                sum += Math.Abs(image[y * width + x] - referenceValue);
                count++;
            }
        }
        return count == 0 ? double.MaxValue : sum / count;
    }

    private static void ValidateShiftBounds(double shiftX, double shiftY, int maxShift, string mode)
    {
        if (maxShift <= 0) return;
        var margin = 0.75;
        if (Math.Abs(shiftX) > maxShift + margin || Math.Abs(shiftY) > maxShift + margin)
            throw new InvalidOperationException(
                $"image.difference registration mode '{mode}' failed: shift ({shiftX:0.###}, {shiftY:0.###}) exceeds registrationTolerance {maxShift}.");
    }

    private static (Mat Warped, Mat ValidMask) WarpReference(
        Mat image, Mat reference, int width, int height, double[] transform, byte[]? domainMask,
        CancellationToken cancellationToken)
    {
        using var warp = new Mat(2, 3, MatType.CV_64FC1);
        warp.Set(0, 0, transform[0]); warp.Set(0, 1, transform[1]); warp.Set(0, 2, transform[2]);
        warp.Set(1, 0, transform[3]); warp.Set(1, 1, transform[4]); warp.Set(1, 2, transform[5]);
        using var warpedRaw = new Mat();
        Cv2.WarpAffine(reference, warpedRaw, warp, new Size(width, height),
            InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
        using var ones = new Mat(height, width, MatType.CV_32FC1, Scalar.All(1));
        using var validRaw = new Mat();
        Cv2.WarpAffine(ones, validRaw, warp, new Size(width, height),
            InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        foreach (var mat in new[] { warpedRaw, validRaw })
            if (mat.Type() != MatType.CV_32FC1 && mat.Type() != MatType.CV_64FC1)
                throw new InvalidOperationException("image.difference registration warp produced an unexpected depth.");
        var warped = warpedRaw.Clone();
        var valid = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        var imageRows = image.AsRows<float>();
        var warpedRows = warped.AsRows<float>();
        var validRawRows = validRaw.AsRows<float>();
        var validRows = valid.AsRows<byte>();
        for (var y = 0; y < height; y++)
        {
            if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var imageRow = imageRows[y];
            var warpedRow = warpedRows[y];
            var validRawRow = validRawRows[y];
            var validRow = validRows[y];
            for (var x = 0; x < width; x++)
            {
                var index = y * width + x;
                var inside = validRawRow[x] >= 0.5f;
                if (!inside) warpedRow[x] = imageRow[x];
                validRow[x] = inside && (domainMask is null || domainMask[index] != 0) ? (byte)255 : (byte)0;
            }
        }
        return (warped, valid);
    }

    private sealed record EccPose(double ShiftX, double ShiftY, double RotationDeg, double Scale, double[] Transform);

    private static EccPose EccRegister(
        Mat image, Mat reference, int width, int height, byte[]? domainMask,
        string mode, int maxShift, double maxRotationDeg, CancellationToken cancellationToken)
    {
        Cv2.MinMaxLoc(image, out double imageMin, out double imageMax, out _, out _);
        Cv2.MinMaxLoc(reference, out double referenceMin, out double referenceMax, out _, out _);
        var minimum = Math.Min(imageMin, referenceMin);
        var maximum = Math.Max(imageMax, referenceMax);
        var range = maximum - minimum;
        if (!double.IsFinite(range) || range < 1e-6)
            throw new InvalidOperationException(
                $"image.difference registration mode '{mode}' failed: images have insufficient contrast for ECC registration.");
        var alpha = 255d / range;
        var beta = -minimum * alpha;
        using var normalizedImage = new Mat();
        using var normalizedReference = new Mat();
        image.ConvertTo(normalizedImage, MatType.CV_32FC1, alpha, beta);
        reference.ConvertTo(normalizedReference, MatType.CV_32FC1, alpha, beta);
        using var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(255));
        if (domainMask is not null) mask.SetArray(domainMask);

        double initialX = 0, initialY = 0;
        try
        {
            (initialX, initialY) = PhaseCorrelationShift(image, reference, width, height, cancellationToken);
            if (!double.IsFinite(initialX) || !double.IsFinite(initialY)) { initialX = 0; initialY = 0; }
            if (maxShift > 0)
            {
                if (Math.Abs(initialX) > maxShift) initialX = Math.Sign(initialX) * maxShift;
                if (Math.Abs(initialY) > maxShift) initialY = Math.Sign(initialY) * maxShift;
            }
        }
        catch (InvalidOperationException)
        {
            initialX = 0; initialY = 0;
        }
        var motion = mode switch
        {
            "ecc" => MotionTypes.Translation,
            "rotation" => MotionTypes.Euclidean,
            "affine" => MotionTypes.Affine,
            _ => throw new InvalidOperationException($"image.difference ECC registration mode '{mode}' is not supported.")
        };
        using var warp = new Mat(2, 3, MatType.CV_32FC1, Scalar.All(0));
        warp.Set(0, 0, 1f); warp.Set(1, 1, 1f);
        warp.Set(0, 2, (float)initialX); warp.Set(1, 2, (float)initialY);
        var criteria = new TermCriteria(CriteriaTypes.Count | CriteriaTypes.Eps, 200, 1e-6);
        try
        {
            Cv2.FindTransformECC(normalizedReference, normalizedImage, warp, motion, criteria, mask, 5);
        }
        catch (OpenCVException ex)
        {
            throw new InvalidOperationException($"image.difference registration mode '{mode}' failed: ECC did not converge ({ex.Message}).", ex);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var a = warp.At<float>(0, 0); var b = warp.At<float>(0, 1); var tx = warp.At<float>(0, 2);
        var c = warp.At<float>(1, 0); var d = warp.At<float>(1, 1); var ty = warp.At<float>(1, 2);
        var rotationDeg = Math.Atan2(c, a) * 180d / Math.PI;
        var scale = Math.Sqrt(Math.Abs((double)a * d - (double)b * c));
        if (!double.IsFinite(a) || !double.IsFinite(b) || !double.IsFinite(tx) || !double.IsFinite(c)
            || !double.IsFinite(d) || !double.IsFinite(ty))
            throw new InvalidOperationException($"image.difference registration mode '{mode}' failed: ECC produced a non-finite transform.");
        if (mode == "rotation" && Math.Abs(rotationDeg) > maxRotationDeg + 1e-6)
            throw new InvalidOperationException(
                $"image.difference registration mode '{mode}' failed: rotation {rotationDeg:0.###} deg exceeds maxRotationDeg {maxRotationDeg:0.###}.");
        if (Math.Abs(scale) < 0.2 || Math.Abs(scale) > 5)
            throw new InvalidOperationException($"image.difference registration mode '{mode}' failed: scale {scale:0.###} is outside the supported range 0.2..5.");
        return new EccPose(tx, ty, rotationDeg, scale, [a, b, tx, c, d, ty]);
    }

    private static (double Error, double Quality, double OverlapRatio, long ValidPixelCount) Evaluate(
        Mat image, Mat warped, Mat validMask, byte[]? domainMask, CancellationToken cancellationToken)
    {
        var width = image.Cols; var height = image.Rows;
        var imageRows = image.AsRows<float>();
        var warpedRows = warped.AsRows<float>();
        var validRows = validMask.AsRows<byte>();
        long domainCount = 0, overlapCount = 0;
        double sumAbs = 0, sumImage = 0, sumReference = 0, sumImageSq = 0, sumReferenceSq = 0, sumProduct = 0;
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        for (var y = 0; y < height; y++)
        {
            if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var imageRow = imageRows[y];
            var warpedRow = warpedRows[y];
            var validRow = validRows[y];
            for (var x = 0; x < width; x++)
            {
                var index = y * width + x;
                if (domainMask is not null && domainMask[index] == 0) continue;
                domainCount++;
                if (validRow[x] == 0) continue;
                overlapCount++;
                var a = imageRow[x]; var b = warpedRow[x];
                sumAbs += Math.Abs(a - b);
                sumImage += a; sumReference += b;
                sumImageSq += (double)a * a; sumReferenceSq += (double)b * b; sumProduct += (double)a * b;
                if (a < min) min = a; if (a > max) max = a;
                if (b < min) min = b; if (b > max) max = b;
            }
        }
        if (overlapCount == 0 || domainCount == 0)
            return (double.MaxValue, 0, 0, 0);
        var error = sumAbs / overlapCount;
        var meanA = sumImage / overlapCount; var meanB = sumReference / overlapCount;
        var varA = Math.Max(0, sumImageSq / overlapCount - meanA * meanA);
        var varB = Math.Max(0, sumReferenceSq / overlapCount - meanB * meanB);
        var cov = sumProduct / overlapCount - meanA * meanB;
        double quality;
        if (varA > 1e-9 && varB > 1e-9)
            quality = Math.Clamp((cov / Math.Sqrt(varA * varB) + 1) / 2, 0, 1);
        else
            quality = Math.Clamp(1 - error / Math.Max(1, max - min), 0, 1);
        return (error, quality, Math.Clamp((double)overlapCount / domainCount, 0, 1), overlapCount);
    }
}