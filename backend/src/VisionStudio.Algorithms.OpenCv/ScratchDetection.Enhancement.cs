using OpenCvSharp;

namespace VisionStudio.Algorithms;

public static partial class ScratchDetection
{
    private static readonly (int Dx, int Dy)[] NeighborOffsets =
    [
        (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)
    ];

    private static float[] BuildResidual(float[] source, int width, int height, string polarity, Options options,
        bool[] saturated, bool[]? excludedMask, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var length = source.Length;
        using var src = new Mat(height, width, MatType.CV_32FC1);
        src.SetArray(source);
        var kernel = options.BackgroundKernel > 2 ? MakeOdd(options.BackgroundKernel) : 31;
        kernel = Math.Min(kernel, Math.Min(MakeOdd(width), MakeOdd(height)));
        if (kernel < 3) kernel = 3;
        // 形态学背景：闭运算填平暗划痕/开运算去除亮划痕，且对线性渐变保持不变；
        // 不做额外模糊，避免亮（或暗）特征向周围背景泄漏形成反极性光晕。
        using var element = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(kernel, kernel));
        using var background = new Mat();
        if (polarity == "dark") Cv2.MorphologyEx(src, background, MorphTypes.Close, element);
        else Cv2.MorphologyEx(src, background, MorphTypes.Open, element);
        using var diff = new Mat();
        if (polarity == "dark") Cv2.Subtract(background, src, diff);
        else Cv2.Subtract(src, background, diff);
        using var clamped = new Mat();
        Cv2.Max(diff, Scalar.All(0), clamped);
        var residual = new float[length];
        clamped.GetArray(out residual);
        if (options.ContrastNormalize) NormalizeLocalContrast(residual, width, height, kernel, token);
        for (var i = 0; i < length; i++)
        {
            if (saturated[i] || (excludedMask is not null && excludedMask[i]) || !float.IsFinite(residual[i]) || residual[i] < 0)
                residual[i] = 0;
        }
        return residual;
    }

    private static void NormalizeLocalContrast(float[] residual, int width, int height, int kernel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var src = new Mat(height, width, MatType.CV_32FC1);
        src.SetArray(residual);
        using var squares = new Mat();
        Cv2.Multiply(src, src, squares);
        var sigma = Math.Max(1.0, kernel / 6.0);
        using var mean = new Mat();
        using var meanSquare = new Mat();
        Cv2.GaussianBlur(src, mean, new Size(0, 0), sigma);
        Cv2.GaussianBlur(squares, meanSquare, new Size(0, 0), sigma);
        mean.GetArray(out float[] localMean);
        meanSquare.GetArray(out float[] localSquare);
        var localRms = new float[localMean.Length];
        var samples = new List<float>();
        var stride = Math.Max(1, localMean.Length / 4096);
        for (var i = 0; i < localRms.Length; i++)
        {
            var variance = Math.Max(0, localSquare[i] - localMean[i] * localMean[i]);
            localRms[i] = (float)Math.Sqrt(variance);
            if (i % stride == 0) samples.Add(localRms[i]);
        }
        if (samples.Count == 0) return;
        samples.Sort();
        var median = Math.Max(0.5f, samples[samples.Count / 2]);
        for (var i = 0; i < residual.Length; i++)
            residual[i] *= (float)Math.Clamp(median / Math.Max(localRms[i], 0.5f * median), 0.5, 2.0);
    }

    private static (float[] Response, double[] Orientation) Enhance(float[] residual, int width, int height,
        double[] scales, Options options, Func<double, bool> orientationAllowed, CancellationToken token)
    {
        var length = residual.Length;
        var best = new float[length];
        var bestOrientation = new double[length];
        using var residualMat = new Mat(height, width, MatType.CV_32FC1);
        residualMat.SetArray(residual);
        switch (options.EnhanceMethod)
        {
            case "tophat":
                EnhanceTophat(residualMat, width, height, scales, options, orientationAllowed, best, bestOrientation, token);
                break;
            case "blackhat":
                // 黑帽 = 闭运算 − 原图，等价于对反相信号做顶帽；适合亮背景暗划痕。
                using (var inverted = new Mat())
                {
                    Cv2.Subtract(new Scalar(0), residualMat, inverted);
                    EnhanceTophat(inverted, width, height, scales, options, orientationAllowed, best, bestOrientation, token);
                }
                break;
            case "gabor":
                EnhanceGabor(residualMat, width, height, scales, options, orientationAllowed, best, bestOrientation, token);
                break;
            case "morphological":
                EnhanceMorphological(residualMat, width, height, scales, options, orientationAllowed, best, bestOrientation, token);
                break;
            case "log":
                EnhanceLog(residualMat, width, height, scales, orientationAllowed, best, bestOrientation, token);
                break;
            default:
                EnhanceHessian(residualMat, width, height, scales, orientationAllowed, best, bestOrientation, token);
                break;
        }
        return (best, bestOrientation);
    }

    private static float[] BuildReferenceDifferenceResidual(float[] source, byte[] referencePixels, int width, int height,
        string polarity, Options options, bool[] saturated, bool[]? excludedMask, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var length = source.Length;
        var residual = new float[length];
        for (var i = 0; i < length; i++)
        {
            if (saturated[i] || (excludedMask is not null && excludedMask[i])) continue;
            var diff = polarity == "dark"
                ? referencePixels[i] - source[i]
                : source[i] - referencePixels[i];
            residual[i] = diff > 0 && float.IsFinite(diff) ? diff : 0f;
        }
        if (options.ContrastNormalize)
        {
            var kernel = options.BackgroundKernel > 2 ? MakeOdd(options.BackgroundKernel) : 31;
            NormalizeLocalContrast(residual, width, height, kernel, token);
        }
        return residual;
    }

    private static void EnhanceGabor(Mat residual, int width, int height, double[] scales,
        Options options, Func<double, bool> orientationAllowed, float[] best, double[] bestOrientation, CancellationToken token)
    {
        var angles = SampleOrientations(options, orientationAllowed);
        using var filtered = new Mat();
        var values = new float[width * height];
        foreach (var sigma in scales)
        {
            token.ThrowIfCancellationRequested();
            var ksize = MakeOdd(Math.Clamp((int)Math.Ceiling(sigma * 6 + 1), 5, 31));
            var lambda = Math.Max(2.0, sigma * 2.5);
            foreach (var angle in angles)
            {
                token.ThrowIfCancellationRequested();
                // Gabor theta is perpendicular to the ridge tangent so the cosine wave oscillates across the scratch.
                var theta = (angle + 90.0) * Math.PI / 180.0;
                using var kernel = Cv2.GetGaborKernel(new Size(ksize, ksize), sigma, theta, lambda, 0.5, 0.0, MatType.CV_32F);
                var mean = Cv2.Mean(kernel).Val0;
                Cv2.Subtract(kernel, Scalar.All(mean), kernel);
                Cv2.Filter2D(residual, filtered, MatType.CV_32F, kernel, borderType: BorderTypes.Reflect101);
                filtered.GetArray(out values);
                for (var i = 0; i < values.Length; i++)
                {
                    var v = values[i];
                    if (v <= best[i]) continue;
                    best[i] = v;
                    bestOrientation[i] = angle;
                }
            }
        }
    }

    private static void EnhanceMorphological(Mat residual, int width, int height, double[] scales,
        Options options, Func<double, bool> orientationAllowed, float[] best, double[] bestOrientation, CancellationToken token)
    {
        // Multi-scale morphological enhancement combines oriented line top-hat with isotropic disk top-hat.
        EnhanceTophat(residual, width, height, scales, options, orientationAllowed, best, bestOrientation, token);
        using var opened = new Mat();
        using var tophat = new Mat();
        var values = new float[width * height];
        foreach (var sigma in scales)
        {
            token.ThrowIfCancellationRequested();
            var size = MakeOdd(Math.Clamp((int)Math.Round(sigma * 2.3 * 2 + 1), 3, 25));
            using var se = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(size, size));
            Cv2.MorphologyEx(residual, opened, MorphTypes.Open, se);
            Cv2.Subtract(residual, opened, tophat);
            tophat.GetArray(out values);
            for (var i = 0; i < values.Length; i++)
            {
                if (values[i] > best[i]) best[i] = values[i];
            }
        }
    }

    private static List<double> SampleOrientations(Options options, Func<double, bool> orientationAllowed)
    {
        var angles = new List<double>();
        if (options.OrientationMode == "full")
        {
            for (double angle = 0; angle < 180; angle += options.OrientationStepDeg) angles.Add(angle);
        }
        else
        {
            var start = options.OrientationStartDeg; var end = options.OrientationEndDeg;
            if (end < start) end += 180;
            for (var angle = start; angle <= end + 1e-6; angle += options.OrientationStepDeg)
                if (orientationAllowed(angle)) angles.Add(((angle % 180) + 180) % 180);
        }
        if (angles.Count == 0) angles.Add(0);
        return angles;
    }

    private static void EnhanceHessian(Mat residual, int width, int height, double[] scales,
        Func<double, bool> orientationAllowed, float[] best, double[] bestOrientation, CancellationToken token)
    {
        using var blurred = new Mat();
        using var dxx = new Mat();
        using var dyy = new Mat();
        using var dxy = new Mat();
        var pixelCount = width * height;
        var hxx = new float[pixelCount];
        var hyy = new float[pixelCount];
        var hxy = new float[pixelCount];
        foreach (var sigma in scales)
        {
            token.ThrowIfCancellationRequested();
            Cv2.GaussianBlur(residual, blurred, new Size(0, 0), sigma);
            Cv2.Sobel(blurred, dxx, MatType.CV_32F, 2, 0, ksize: 3);
            Cv2.Sobel(blurred, dyy, MatType.CV_32F, 0, 2, ksize: 3);
            Cv2.Sobel(blurred, dxy, MatType.CV_32F, 1, 1, ksize: 3);
            dxx.GetArray(out hxx); dyy.GetArray(out hyy); dxy.GetArray(out hxy);
            var scale = sigma * sigma;
            for (var i = 0; i < pixelCount; i++)
            {
                if ((i & 0xFFFF) == 0 && i > 0) token.ThrowIfCancellationRequested();
                double a = hxx[i]; double b = hxy[i]; double c = hyy[i];
                var trace = a + c;
                var disc = Math.Sqrt(Math.Max(0, (a - c) * (a - c) + 4 * b * b));
                var l1 = 0.5 * (trace + disc);
                var l2 = 0.5 * (trace - disc);
                var large = Math.Abs(l1) >= Math.Abs(l2) ? l1 : l2;
                var small = Math.Abs(l1) >= Math.Abs(l2) ? l2 : l1;
                if (large >= 0) continue;
                var ratio = Math.Abs(small) / (Math.Abs(large) + 1e-12);
                if (ratio > 0.9) continue;
                var weight = 1.0 - ratio;
                var response = (float)(-large * scale * weight * weight);
                if (response <= best[i]) continue;
                // 法向 = 大特征值对应特征向量；切线 = 法向 + 90°，折叠到 0..180。
                double nx, ny;
                if (Math.Abs(b) > 1e-12) { nx = large - c; ny = b; }
                else if (Math.Abs(a) >= Math.Abs(c)) { nx = 1; ny = 0; }
                else { nx = 0; ny = 1; }
                var tangentDeg = ((Math.Atan2(ny, nx) + Math.PI / 2) * (180.0 / Math.PI) % 180 + 180) % 180;
                if (!orientationAllowed(tangentDeg)) continue;
                best[i] = response;
                bestOrientation[i] = tangentDeg;
            }
        }
    }

    private static void EnhanceLog(Mat residual, int width, int height, double[] scales,
        Func<double, bool> orientationAllowed, float[] best, double[] bestOrientation, CancellationToken token)
    {
        using var blurred = new Mat();
        using var lap = new Mat();
        using var dxx = new Mat();
        using var dyy = new Mat();
        using var dxy = new Mat();
        var pixelCount = width * height;
        var laplacian = new float[pixelCount];
        var hxx = new float[pixelCount];
        var hyy = new float[pixelCount];
        var hxy = new float[pixelCount];
        foreach (var sigma in scales)
        {
            token.ThrowIfCancellationRequested();
            Cv2.GaussianBlur(residual, blurred, new Size(0, 0), sigma);
            Cv2.Laplacian(blurred, lap, MatType.CV_32F, ksize: 3);
            Cv2.Sobel(blurred, dxx, MatType.CV_32F, 2, 0, ksize: 3);
            Cv2.Sobel(blurred, dyy, MatType.CV_32F, 0, 2, ksize: 3);
            Cv2.Sobel(blurred, dxy, MatType.CV_32F, 1, 1, ksize: 3);
            lap.GetArray(out laplacian);
            dxx.GetArray(out hxx); dyy.GetArray(out hyy); dxy.GetArray(out hxy);
            var scale = sigma * sigma;
            for (var i = 0; i < pixelCount; i++)
            {
                if ((i & 0xFFFF) == 0 && i > 0) token.ThrowIfCancellationRequested();
                var response = (float)(-laplacian[i] * scale);
                if (response <= best[i]) continue;
                double a = hxx[i]; double b = hxy[i]; double c = hyy[i];
                var trace = a + c;
                var disc = Math.Sqrt(Math.Max(0, (a - c) * (a - c) + 4 * b * b));
                var large = 0.5 * (trace - disc);
                double nx, ny;
                if (Math.Abs(b) > 1e-12) { nx = large - c; ny = b; }
                else if (Math.Abs(a) >= Math.Abs(c)) { nx = 1; ny = 0; }
                else { nx = 0; ny = 1; }
                var tangentDeg = ((Math.Atan2(ny, nx) + Math.PI / 2) * (180.0 / Math.PI) % 180 + 180) % 180;
                if (!orientationAllowed(tangentDeg)) continue;
                best[i] = response;
                bestOrientation[i] = tangentDeg;
            }
        }
    }

    private static void EnhanceTophat(Mat residual, int width, int height, double[] scales, Options options,
        Func<double, bool> orientationAllowed, float[] best, double[] bestOrientation, CancellationToken token)
    {
        var angles = new List<double>();
        if (options.OrientationMode == "full")
        {
            for (double angle = 0; angle < 180; angle += options.OrientationStepDeg) angles.Add(angle);
        }
        else
        {
            var start = options.OrientationStartDeg; var end = options.OrientationEndDeg;
            if (end < start) end += 180;
            for (var angle = start; angle <= end + 1e-6; angle += options.OrientationStepDeg)
                if (orientationAllowed(angle)) angles.Add(((angle % 180) + 180) % 180);
        }
        if (angles.Count == 0) angles.Add(0);
        using var opened = new Mat();
        var values = new float[width * height];
        foreach (var sigma in scales)
        {
            token.ThrowIfCancellationRequested();
            var lineLength = MakeOdd((int)Math.Round(sigma * 2.3 * 4 + 1));
            lineLength = Math.Clamp(lineLength, 3, Math.Min(31, Math.Min(width, height)));
            foreach (var angle in angles)
            {
                token.ThrowIfCancellationRequested();
                using var kernel = LineKernel(lineLength, angle);
                Cv2.MorphologyEx(residual, opened, MorphTypes.Open, kernel);
                opened.GetArray(out values);
                for (var i = 0; i < values.Length; i++)
                {
                    if (values[i] <= best[i]) continue;
                    best[i] = values[i];
                    bestOrientation[i] = angle;
                }
            }
        }
    }

    private static Mat LineKernel(int length, double angleDeg)
    {
        var kernel = new Mat(length, length, MatType.CV_8UC1, Scalar.All(0));
        var center = (length - 1) / 2.0;
        var radians = angleDeg * Math.PI / 180.0;
        var dx = Math.Cos(radians); var dy = Math.Sin(radians);
        for (var step = -(length / 2); step <= length / 2; step++)
        {
            var x = (int)Math.Round(center + dx * step);
            var y = (int)Math.Round(center + dy * step);
            if ((uint)x < length && (uint)y < length) kernel.Set(y, x, (byte)1);
        }
        return kernel;
    }

    private static byte[] HysteresisFilter(byte[] weakMask, byte[] strongMask, int width, int height, CancellationToken token)
    {
        var length = weakMask.Length;
        var labels = new int[length];
        var components = LabelComponents(weakMask, labels, width, height);
        var hasStrong = new bool[components + 1];
        for (var i = 0; i < length; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (labels[i] > 0 && strongMask[i] != 0) hasStrong[labels[i]] = true;
        }
        var result = new byte[length];
        for (var i = 0; i < length; i++)
            if (labels[i] > 0 && hasStrong[labels[i]]) result[i] = 255;
        return result;
    }

    private static int CountComponents(byte[] mask, int width, int height)
        => LabelComponents(mask, new int[mask.Length], width, height);

    private static int LabelComponents(byte[] mask, int[] labels, int width, int height)
    {
        using var mat = new Mat(height, width, MatType.CV_8UC1);
        mat.SetArray(mask);
        using var labelMat = new Mat();
        var count = Cv2.ConnectedComponents(mat, labelMat, PixelConnectivity.Connectivity8, MatType.CV_32S);
        labelMat.GetArray(out int[] raw);
        Array.Copy(raw, labels, raw.Length);
        return Math.Max(0, count - 1);
    }

    private static byte[] Skeletonize(byte[] mask, int width, int height)
    {
        using var mat = new Mat(height, width, MatType.CV_8UC1);
        mat.SetArray(mask);
        using var skeleton = new Mat();
        Cv2.XImgProc.Thinning(mat, skeleton);
        skeleton.GetArray(out byte[] values);
        for (var i = 0; i < values.Length; i++) values[i] = values[i] != 0 ? (byte)255 : (byte)0;
        return values;
    }

    private static List<(int X, int Y)> FindEndpoints(byte[] skeleton, int width, int height)
    {
        var result = new List<(int X, int Y)>();
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (skeleton[y * width + x] == 0) continue;
            if (NeighborCount(skeleton, width, height, x, y) == 1) result.Add((x, y));
        }
        return result;
    }

    private static int NeighborCount(byte[] skeleton, int width, int height, int x, int y)
        => SkeletonNeighbors(skeleton, width, height, x, y).Count;

    private static List<(int X, int Y)> SkeletonNeighbors(byte[] skeleton, int width, int height, int x, int y)
    {
        var neighbors = new List<(int X, int Y)>(4);
        foreach (var (dx, dy) in NeighborOffsets)
        {
            var nx = x + dx; var ny = y + dy;
            if ((uint)nx >= width || (uint)ny >= height) continue;
            if (skeleton[ny * width + nx] == 0) continue;
            // 斜向连接若存在共享的正交邻居则跳过，避免骨架转角形成三角形误判为分叉。
            if (dx != 0 && dy != 0 && (skeleton[y * width + nx] != 0 || skeleton[ny * width + x] != 0)) continue;
            neighbors.Add((nx, ny));
        }
        return neighbors;
    }

    private static (double X, double Y) EndpointDirection(int x, int y, byte[] skeleton, int width, int height)
    {
        var previous = (-1, -1);
        var current = (x, y);
        for (var step = 0; step < 8; step++)
        {
            var neighbors = SkeletonNeighbors(skeleton, width, height, current.Item1, current.Item2);
            (int X, int Y)? next = null;
            foreach (var neighbor in neighbors)
            {
                if (neighbor.X == previous.Item1 && neighbor.Y == previous.Item2) continue;
                next = neighbor;
                break;
            }
            if (next is null) break;
            previous = current;
            current = next.Value;
        }
        var dx = x - current.Item1; var dy = y - current.Item2;
        var norm = Math.Sqrt(dx * dx + dy * dy);
        return norm > 1e-9 ? (dx / norm, dy / norm) : (1, 0);
    }

    private static void DrawMaskLine(byte[] mask, int width, int height, int x0, int y0, int x1, int y1)
    {
        var dx = Math.Abs(x1 - x0); var dy = Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1; var sy = y0 < y1 ? 1 : -1;
        var error = dx - dy;
        while (true)
        {
            if ((uint)x0 < (uint)width && (uint)y0 < (uint)height) mask[y0 * width + x0] = 255;
            if (x0 == x1 && y0 == y1) break;
            var e2 = 2 * error;
            if (e2 > -dy) { error -= dy; x0 += sx; }
            if (e2 < dx) { error += dx; y0 += sy; }
        }
    }

    private static bool[] DilateBool(bool[] source, int width, int height, int radius)
    {
        var any = false;
        for (var i = 0; i < source.Length; i++) if (source[i]) { any = true; break; }
        if (!any) return new bool[source.Length];
        var result = new bool[source.Length];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (!source[y * width + x]) continue;
            for (var dy = -radius; dy <= radius; dy++)
            for (var dx = -radius; dx <= radius; dx++)
            {
                var nx = x + dx; var ny = y + dy;
                if ((uint)nx < (uint)width && (uint)ny < (uint)height) result[ny * width + nx] = true;
            }
        }
        return result;
    }
}
