using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// image.dynamicThreshold 的 OpenCV 算法层实现：多种背景估计器、局部统计/噪声图、
/// 亮暗阈值图、分区阈值覆盖与连通域面积过滤。节点层只负责参数解析、区域几何解析与输出装配。
/// </summary>
internal sealed class DynamicThresholdModel : IDisposable
{
    private readonly List<Mat> _owned;

    internal DynamicThresholdModel(Mat background, Mat localMean, Mat localStd, Mat? sauvolaBase,
        IEnumerable<Mat> owned, string estimator, string detail)
    {
        Background = background;
        LocalMean = localMean;
        LocalStd = localStd;
        SauvolaBase = sauvolaBase;
        _owned = owned.Distinct().ToList();
        Estimator = estimator;
        Detail = detail;
    }

    public Mat Background { get; }
    public Mat LocalMean { get; }
    public Mat LocalStd { get; }
    public Mat? SauvolaBase { get; }
    public string Estimator { get; }
    public string Detail { get; }

    public void Dispose()
    {
        foreach (var mat in _owned) mat.Dispose();
    }
}

internal readonly record struct ThresholdMapStats(
    long DetectedPixels, double MinThreshold, double MaxThreshold, double MeanThreshold);

internal readonly record struct ThresholdFillStats(
    long PixelCount, long ClearedPixels, long DetectedPixels,
    double MinThreshold, double MaxThreshold, double MeanThreshold);

public readonly record struct RegionOverrideStats(
    long PixelCount, long ClearedPixels, long DetectedPixels,
    double MinEffectiveThreshold, double MaxEffectiveThreshold, double MeanEffectiveThreshold);

internal static class DynamicThresholdAlgorithms
{
    public static Mat ToFloat32(Mat source)
    {
        if (source.Empty()) throw new InvalidOperationException("Dynamic threshold requires a non-empty image.");
        var result = new Mat();
        try
        {
            source.ConvertTo(result, MatType.CV_32FC1);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static Mat CreateRectMask(int width, int height, int x, int y, int w, int h)
    {
        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            using var roi = new Mat(mask, new Rect(x, y, w, h));
            roi.SetTo(Scalar.All(255));
            return mask;
        }
        catch { mask.Dispose(); throw; }
    }

    public static Mat CreateComponentMask(int width, int height, IReadOnlyList<VisionRegionRun> runs)
    {
        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            var rows = mask.AsRows<byte>();
            foreach (var run in runs)
            {
                if (run.Row < 0 || run.Row >= height) continue;
                var c0 = Math.Max(0, run.StartColumn);
                var c1 = Math.Min(width - 1, run.EndColumn);
                if (c0 > c1) continue;
                var row = rows[run.Row];
                for (var c = c0; c <= c1; c++) row[c] = 255;
            }
            return mask;
        }
        catch { mask.Dispose(); throw; }
    }

    public static DynamicThresholdModel BuildModel(
        Mat gray32, Mat domainMask, string mode, int window,
        int rollingBallRadius, int polynomialDegree, double sauvolaK, double sauvolaR,
        Mat? suppliedBackground, Mat? precomputedMedian, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var owned = new List<Mat>();
        Mat Track(Mat mat) { owned.Add(mat); return mat; }
        try
        {
            var fullDomain = IsFullMask(domainMask);
            var domainOrNull = fullDomain ? null : domainMask;
            ComputeLocalStats(gray32, domainOrNull, window, out var localMean, out var localStd, cancellationToken);
            Track(localMean); Track(localStd);

            Mat background;
            Mat? sauvolaBase = null;
            string detail;
            switch (mode)
            {
                case "mean":
                    background = localMean;
                    detail = $"boxMean(window={window},domain={(fullDomain ? "full" : "masked")})";
                    break;
                case "median":
                    if (precomputedMedian is null || precomputedMedian.Empty())
                        throw new InvalidOperationException("image.dynamicThreshold median background requires a precomputed median image.");
                    background = Track(ToFloat32(precomputedMedian));
                    detail = $"medianRect(window={window})";
                    break;
                case "gaussian":
                    background = Track(GaussianBackground(gray32, domainOrNull, window, cancellationToken));
                    detail = $"gaussian(window={window},domain={(fullDomain ? "full" : "masked")})";
                    break;
                case "morphologicalOpening":
                    background = Track(MorphBackground(gray32, MorphTypes.Open, window));
                    detail = $"morphologicalOpening(ellipse={window})";
                    break;
                case "morphologicalClosing":
                    background = Track(MorphBackground(gray32, MorphTypes.Close, window));
                    detail = $"morphologicalClosing(ellipse={window})";
                    break;
                case "rollingBall":
                {
                    var radius = rollingBallRadius > 0 ? rollingBallRadius : Math.Max(1, window / 2);
                    var size = checked(radius * 2 + 1);
                    background = Track(MorphBackground(gray32, MorphTypes.Open, size));
                    detail = $"rollingBall(radius={radius},kernel={size})";
                    break;
                }
                case "polynomialSurface":
                    background = Track(FitPolynomialSurface(gray32, domainMask, polynomialDegree, cancellationToken));
                    detail = $"polynomialSurface(degree={polynomialDegree},domain={(fullDomain ? "full" : "masked")})";
                    break;
                case "localMeanStdDev":
                    background = localMean;
                    detail = $"localMeanStdDev(window={window})";
                    break;
                case "sauvola":
                {
                    background = localMean;
                    sauvolaBase = Track(BuildSauvolaBase(localMean, localStd, sauvolaK, sauvolaR));
                    detail = $"sauvola(window={window},k={sauvolaK},R={sauvolaR})";
                    break;
                }
                case "model":
                case "input":
                    if (suppliedBackground is null || suppliedBackground.Empty())
                        throw new InvalidOperationException($"image.dynamicThreshold {mode} background requires an input background image.");
                    background = Track(ToFloat32(suppliedBackground));
                    detail = mode == "input" ? "suppliedBackground(input-port)" : "fixedModelBackground(file)";
                    break;
                default:
                    throw new InvalidOperationException($"image.dynamicThreshold backgroundMode '{mode}' is not supported.");
            }

            ValidateFinite(background, "background");
            ValidateFinite(localMean, "localMean");
            ValidateFinite(localStd, "localStd");
            if (sauvolaBase is not null) ValidateFinite(sauvolaBase, "sauvolaThreshold");

            return new DynamicThresholdModel(background, localMean, localStd, sauvolaBase, owned, mode, detail);
        }
        catch
        {
            foreach (var mat in owned.Distinct()) mat.Dispose();
            throw;
        }
    }
    private static bool IsFullMask(Mat mask)
    {
        if (mask.Empty()) return true;
        if (mask.Channels() != 1 || mask.Depth() != MatType.CV_8U) return false;
        return Cv2.CountNonZero(mask) == (int)(mask.Total());
    }

    private static void ComputeLocalStats(
        Mat gray, Mat? mask, int window, out Mat mean, out Mat std, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ksize = new Size(window, window);
        mean = new Mat();
        var stdResult = new Mat();
        var sq = new Mat();
        var meanSq = new Mat();
        Mat? maskF = null;
        Mat? masked = null;
        Mat? maskedSq = null;
        Mat? weightSum = null;
        try
        {
            Cv2.Multiply(gray, gray, sq);
            if (mask is null)
            {
                Cv2.BoxFilter(gray, mean, MatType.CV_32F, ksize, new Point(-1, -1), true, BorderTypes.Replicate);
                Cv2.BoxFilter(sq, meanSq, MatType.CV_32F, ksize, new Point(-1, -1), true, BorderTypes.Replicate);
            }
            else
            {
                maskF = new Mat();
                mask.ConvertTo(maskF, MatType.CV_32F, 1d / 255d);
                masked = new Mat();
                maskedSq = new Mat();
                weightSum = new Mat();
                Cv2.Multiply(gray, maskF, masked);
                Cv2.Multiply(sq, maskF, maskedSq);
                Cv2.BoxFilter(maskF, weightSum, MatType.CV_32F, ksize, new Point(-1, -1), true, BorderTypes.Replicate);
                using var sum = new Mat();
                using var sumSq = new Mat();
                using var safeWeight = new Mat();
                Cv2.BoxFilter(masked, sum, MatType.CV_32F, ksize, new Point(-1, -1), true, BorderTypes.Replicate);
                Cv2.BoxFilter(maskedSq, sumSq, MatType.CV_32F, ksize, new Point(-1, -1), true, BorderTypes.Replicate);
                Cv2.Max(weightSum, Scalar.All(1e-6), safeWeight);
                Cv2.Divide(sum, safeWeight, mean);
                Cv2.Divide(sumSq, safeWeight, meanSq);
            }
            using var meanSquared = new Mat();
            using var variance = new Mat();
            Cv2.Multiply(mean, mean, meanSquared);
            Cv2.Subtract(meanSq, meanSquared, variance);
            Cv2.Max(variance, Scalar.All(0), variance);
            Cv2.Sqrt(variance, stdResult);
            std = stdResult;
        }
        catch
        {
            mean.Dispose();
            stdResult.Dispose();
            throw;
        }
        finally
        {
            sq.Dispose();
            meanSq.Dispose();
            maskF?.Dispose();
            masked?.Dispose();
            maskedSq?.Dispose();
            weightSum?.Dispose();
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static Mat GaussianBackground(Mat gray, Mat? mask, int window, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ksize = new Size(window, window);
        var background = new Mat();
        try
        {
            if (mask is null)
            {
                Cv2.GaussianBlur(gray, background, ksize, 0, 0, BorderTypes.Replicate);
                return background;
            }
            using var maskF = new Mat();
            mask.ConvertTo(maskF, MatType.CV_32F, 1d / 255d);
            using var masked = new Mat();
            using var numerator = new Mat();
            using var denominator = new Mat();
            using var safeWeight = new Mat();
            Cv2.Multiply(gray, maskF, masked);
            Cv2.GaussianBlur(masked, numerator, ksize, 0, 0, BorderTypes.Replicate);
            Cv2.GaussianBlur(maskF, denominator, ksize, 0, 0, BorderTypes.Replicate);
            Cv2.Max(denominator, Scalar.All(1e-6), safeWeight);
            Cv2.Divide(numerator, safeWeight, background);
            return background;
        }
        catch { background.Dispose(); throw; }
    }

    private static Mat MorphBackground(Mat gray, MorphTypes operation, int kernelSize)
    {
        var background = new Mat();
        try
        {
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(kernelSize, kernelSize));
            Cv2.MorphologyEx(gray, background, operation, kernel, borderType: BorderTypes.Replicate);
            return background;
        }
        catch { background.Dispose(); throw; }
    }

    private static Mat BuildSauvolaBase(Mat localMean, Mat localStd, double k, double r)
    {
        var result = new Mat();
        try
        {
            using var ratio = new Mat();
            Cv2.Divide(localStd, Scalar.All(Math.Max(1e-9, r)), ratio);
            Cv2.Add(ratio, Scalar.All(-1), ratio);
            Cv2.Multiply(ratio, Scalar.All(k), ratio);
            Cv2.Add(ratio, Scalar.All(1), ratio);
            Cv2.Multiply(localMean, ratio, result);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static void ValidateFinite(Mat mat, string name)
    {
        Cv2.MinMaxLoc(mat, out double min, out double max);
        if (!double.IsFinite(min) || !double.IsFinite(max))
            throw new InvalidOperationException($"image.dynamicThreshold produced non-finite {name} values.");
    }

    public static long CountNonZero(Mat mask)
    {
        if (mask.Empty()) return 0;
        return Cv2.CountNonZero(mask);
    }

    public static (double Min, double Max, double Mean) IntensityStatistics(Mat mat, Mat mask, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(mat, out var min, out var max, out _, out _, mask);
        var mean = Cv2.Mean(mat, mask).Val0;
        return (double.IsFinite(min) ? min : 0, double.IsFinite(max) ? max : 0, double.IsFinite(mean) ? mean : 0);
    }

    private static Mat FitPolynomialSurface(Mat gray, Mat domainMask, int degree, CancellationToken cancellationToken)
    {
        if (degree is < 1 or > 3)
            throw new InvalidOperationException("image.dynamicThreshold polynomialDegree must be an integer in 1..3.");
        var terms = degree == 1 ? 3 : degree == 2 ? 6 : 10;
        var rows = gray.Rows;
        var cols = gray.Cols;
        var stride = Math.Max(1, (int)Math.Sqrt((double)rows * cols / 200_000d));
        var normal = new double[terms, terms];
        var rhs = new double[terms];
        var basis = new double[terms];
        var grayRows = gray.AsRows<float>();
        var maskRows = domainMask.AsRows<byte>();
        long validPixels = 0;
        for (var y = 0; y < rows; y += stride)
        {
            if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var grayRow = grayRows[y];
            var maskRow = maskRows[y];
            var v = rows > 1 ? 2d * y / (rows - 1) - 1d : 0d;
            for (var x = 0; x < cols; x += stride)
            {
                if (maskRow[x] == 0) continue;
                var value = grayRow[x];
                if (!float.IsFinite(value)) continue;
                var u = cols > 1 ? 2d * x / (cols - 1) - 1d : 0d;
                FillBasis(basis, u, v, degree);
                for (var i = 0; i < terms; i++)
                {
                    rhs[i] += basis[i] * value;
                    for (var j = i; j < terms; j++) normal[i, j] += basis[i] * basis[j];
                }
                validPixels++;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (validPixels < Math.Max(terms * 4L, 16L))
            throw new InvalidOperationException($"image.dynamicThreshold polynomialSurface has too few valid pixels ({validPixels}) for degree {degree}.");
        for (var i = 0; i < terms; i++)
            for (var j = 0; j < i; j++) normal[i, j] = normal[j, i];
        var coefficients = SolveLinearSystem(normal, rhs, terms, "image.dynamicThreshold polynomialSurface fit");
        var background = new Mat(rows, cols, MatType.CV_32FC1);
        try
        {
            var backgroundRows = background.AsRows<float>();
            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                var row = backgroundRows[y];
                var v = rows > 1 ? 2d * y / (rows - 1) - 1d : 0d;
                for (var x = 0; x < cols; x++)
                {
                    var u = cols > 1 ? 2d * x / (cols - 1) - 1d : 0d;
                    FillBasis(basis, u, v, degree);
                    var sum = 0d;
                    for (var i = 0; i < terms; i++) sum += coefficients[i] * basis[i];
                    row[x] = (float)sum;
                }
            }
            return background;
        }
        catch { background.Dispose(); throw; }
    }

    private static void FillBasis(double[] basis, double u, double v, int degree)
    {
        basis[0] = 1d;
        basis[1] = u;
        basis[2] = v;
        if (degree == 1) return;
        var u2 = u * u;
        var uv = u * v;
        var v2 = v * v;
        basis[3] = u2;
        basis[4] = uv;
        basis[5] = v2;
        if (degree == 2) return;
        basis[6] = u2 * u;
        basis[7] = u2 * v;
        basis[8] = u * v2;
        basis[9] = v2 * v;
    }

    private static double[] SolveLinearSystem(double[,] matrix, double[] vector, int size, string context)
    {
        var a = (double[,])matrix.Clone();
        var b = (double[])vector.Clone();
        for (var col = 0; col < size; col++)
        {
            var pivot = col;
            for (var row = col + 1; row < size; row++)
                if (Math.Abs(a[row, col]) > Math.Abs(a[pivot, col])) pivot = row;
            if (Math.Abs(a[pivot, col]) < 1e-12)
                throw new InvalidOperationException($"{context} is singular; use a lower polynomialDegree or a larger image.");
            if (pivot != col)
            {
                for (var c = 0; c < size; c++) (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                (b[col], b[pivot]) = (b[pivot], b[col]);
            }
            var diagonal = a[col, col];
            for (var row = col + 1; row < size; row++)
            {
                var factor = a[row, col] / diagonal;
                if (factor == 0) continue;
                for (var c = col; c < size; c++) a[row, c] -= factor * a[col, c];
                b[row] -= factor * b[col];
            }
        }
        var result = new double[size];
        for (var row = size - 1; row >= 0; row--)
        {
            var sum = b[row];
            for (var c = row + 1; c < size; c++) sum -= a[row, c] * result[c];
            result[row] = sum / a[row, row];
        }
        return result;
    }

    public static DynamicThresholdThresholds BuildGlobalThresholds(
        Mat gray32, Mat domainMask, DynamicThresholdModel model, string mode,
        double offset, string polarity, double stdFactor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bright = new Mat(gray32.Rows, gray32.Cols, MatType.CV_32FC1);
        var dark = new Mat(gray32.Rows, gray32.Cols, MatType.CV_32FC1);
        var effective = new Mat(gray32.Rows, gray32.Cols, MatType.CV_32FC1);
        var defectMask = new Mat(gray32.Rows, gray32.Cols, MatType.CV_8UC1, Scalar.All(0));
        var thresholds = new DynamicThresholdThresholds(bright, dark, effective, defectMask);
        try
        {
            using var fullMask = new Mat(gray32.Rows, gray32.Cols, MatType.CV_8UC1, Scalar.All(255));
            var stats = FillThresholds(gray32, domainMask, model, mode, offset, polarity, stdFactor,
                bright, dark, effective, defectMask, fullMask, false, cancellationToken);
            thresholds.GlobalDetectedPixels = stats.DetectedPixels;
            thresholds.GlobalMinThreshold = stats.MinThreshold;
            thresholds.GlobalMaxThreshold = stats.MaxThreshold;
            thresholds.GlobalMeanThreshold = stats.MeanThreshold;
            return thresholds;
        }
        catch { thresholds.Dispose(); throw; }
    }

    public static RegionOverrideStats ApplyRegionOverride(
        Mat gray32, Mat domainMask, DynamicThresholdModel model, string mode, double stdFactor,
        DynamicThresholdThresholds thresholds, Mat regionMask, double offset, string polarity,
        bool disabled, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stats = FillThresholds(gray32, domainMask, model, mode, offset, polarity, stdFactor,
            thresholds.Bright, thresholds.Dark, thresholds.Effective, thresholds.DefectMask,
            regionMask, disabled, cancellationToken);
        return new RegionOverrideStats(stats.PixelCount, stats.ClearedPixels, stats.DetectedPixels,
            stats.MinThreshold, stats.MaxThreshold, stats.MeanThreshold);
    }

    private static ThresholdFillStats FillThresholds(
        Mat gray, Mat domainMask, DynamicThresholdModel model, string mode,
        double offset, string polarity, double stdFactor,
        Mat thresholdBright, Mat thresholdDark, Mat effective, Mat defectMask,
        Mat regionMask, bool disabled, CancellationToken cancellationToken)
    {
        var rows = gray.Rows;
        var cols = gray.Cols;
        var grayRows = gray.AsRows<float>();
        var domainRows = domainMask.AsRows<byte>();
        var backgroundRows = model.Background.AsRows<float>();
        var stdRows = model.LocalStd.AsRows<float>();
        var sauvolaMat = model.SauvolaBase ?? model.LocalStd;
        var sauvolaRows = sauvolaMat.AsRows<float>();
        var brightRows = thresholdBright.AsRows<float>();
        var darkRows = thresholdDark.AsRows<float>();
        var effectiveRows = effective.AsRows<float>();
        var maskRows = defectMask.AsRows<byte>();
        var regionRows = regionMask.AsRows<byte>();
        var allowBright = !disabled && polarity is "bright" or "both";
        var allowDark = !disabled && polarity is "dark" or "both";
        long detected = 0, cleared = 0, pixelCount = 0;
        double minThreshold = double.PositiveInfinity, maxThreshold = double.NegativeInfinity, sumThreshold = 0;
        for (var y = 0; y < rows; y++)
        {
            if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var gRow = grayRows[y];
            var dRow = domainRows[y];
            var bgRow = backgroundRows[y];
            var stdRow = stdRows[y];
            var sRow = sauvolaRows[y];
            var tbRow = brightRows[y];
            var tdRow = darkRows[y];
            var effRow = effectiveRows[y];
            var maskRow = maskRows[y];
            var rRow = regionRows[y];
            for (var x = 0; x < cols; x++)
            {
                if (rRow[x] == 0) continue;
                pixelCount++;
                if (maskRow[x] != 0)
                {
                    maskRow[x] = 0;
                    cleared++;
                }
                var bg = bgRow[x];
                if (disabled)
                {
                    tbRow[x] = bg;
                    tdRow[x] = bg;
                    effRow[x] = bg;
                    sumThreshold += bg;
                    if (bg < minThreshold) minThreshold = bg;
                    if (bg > maxThreshold) maxThreshold = bg;
                    continue;
                }
                var brightValue = bg + offset;
                var darkValue = bg - offset;
                if (mode == "localMeanStdDev")
                {
                    var margin = stdFactor * stdRow[x];
                    brightValue += margin;
                    darkValue -= margin;
                }
                else if (mode == "sauvola" && model.SauvolaBase is not null)
                {
                    darkValue = sRow[x] - offset;
                }
                var brightThreshold = (float)brightValue;
                var darkThreshold = (float)darkValue;
                tbRow[x] = brightThreshold;
                tdRow[x] = darkThreshold;
                var effectiveThreshold = polarity == "dark" ? darkThreshold : brightThreshold;
                effRow[x] = effectiveThreshold;
                sumThreshold += effectiveThreshold;
                if (effectiveThreshold < minThreshold) minThreshold = effectiveThreshold;
                if (effectiveThreshold > maxThreshold) maxThreshold = effectiveThreshold;
                if (dRow[x] == 0) continue;
                var grayValue = gRow[x];
                if ((allowBright && grayValue >= brightThreshold) || (allowDark && grayValue <= darkThreshold))
                {
                    maskRow[x] = 255;
                    detected++;
                }
            }
        }
        if (pixelCount == 0)
        {
            minThreshold = 0;
            maxThreshold = 0;
            sumThreshold = 0;
        }
        return new ThresholdFillStats(pixelCount, cleared, detected, minThreshold, maxThreshold,
            pixelCount > 0 ? sumThreshold / pixelCount : 0);
    }

    public static Mat BuildLocalContrast(Mat gray32, DynamicThresholdModel model)
    {
        var contrast = new Mat();
        try
        {
            Cv2.Absdiff(gray32, model.Background, contrast);
            return contrast;
        }
        catch { contrast.Dispose(); throw; }
    }

    public static Mat FilterMinArea(Mat mask, double minimumArea, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (minimumArea <= 0) return mask.Clone();
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids,
            PixelConnectivity.Connectivity8, MatType.CV_32S);
        var result = mask.Clone();
        var keep = new bool[count];
        for (var label = 1; label < count; label++)
            keep[label] = stats.At<int>(label, (int)ConnectedComponentsTypes.Area) >= minimumArea;
        var rows = result.AsRows<byte>();
        var labelRows = labels.AsRows<int>();
        for (var y = 0; y < result.Rows; y++)
        {
            if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var row = rows[y];
            var labelRow = labelRows[y];
            for (var x = 0; x < row.Length; x++)
            {
                var label = labelRow[x];
                if (label > 0 && !keep[label]) row[x] = 0;
            }
        }
        return result;
    }

    public static Mat ApplyInvert(Mat defectMask, Mat domainMask, bool invert)
    {
        if (!invert)
        {
            var clone = new Mat();
            Cv2.BitwiseAnd(defectMask, domainMask, clone);
            return clone;
        }
        var selected = new Mat();
        try
        {
            using var inverted = new Mat();
            Cv2.BitwiseNot(defectMask, inverted);
            Cv2.BitwiseAnd(inverted, domainMask, selected);
            return selected;
        }
        catch { selected.Dispose(); throw; }
    }

    public static (long PixelCount, double Min, double Max, double Mean) MaskStatistics(Mat mask, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long count = 0;
        double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0;
        var rows = mask.AsRows<float>();
        for (var y = 0; y < mask.Rows; y++)
        {
            if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var row = rows[y];
            for (var x = 0; x < row.Length; x++)
            {
                var value = row[x];
                if (!float.IsFinite(value)) continue;
                count++;
                sum += value;
                if (value < min) min = value;
                if (value > max) max = value;
            }
        }
        if (count == 0) return (0, 0, 0, 0);
        return (count, min, max, sum / count);
    }

}

internal sealed class DynamicThresholdThresholds : IDisposable
{
    public DynamicThresholdThresholds(Mat bright, Mat dark, Mat effective, Mat defectMask)
    {
        Bright = bright;
        Dark = dark;
        Effective = effective;
        DefectMask = defectMask;
    }

    public Mat Bright { get; }
    public Mat Dark { get; }
    public Mat Effective { get; }
    public Mat DefectMask { get; }
    public long GlobalDetectedPixels { get; set; }
    public double GlobalMinThreshold { get; set; }
    public double GlobalMaxThreshold { get; set; }
    public double GlobalMeanThreshold { get; set; }

    public void Dispose()
    {
        Bright.Dispose();
        Dark.Dispose();
        Effective.Dispose();
        DefectMask.Dispose();
    }
}
