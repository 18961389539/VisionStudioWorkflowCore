using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// 分割节点共用的掩膜与质量评分算法（2026-12-18）。
/// 放在算法层而不是节点内：执行器不得直接调用 <c>Cv2</c> 算法（static-audit 门禁），
/// 且边缘闭合、前景/背景可分性计算不依赖 JLVision 句柄。
/// </summary>
internal static class SegmentationOps
{
    public static Mat BitwiseAnd(Mat a, Mat b)
    {
        ValidateMaskPair(a, b);
        var result = new Mat();
        try { Cv2.BitwiseAnd(a, b, result); return result; }
        catch { result.Dispose(); throw; }
    }

    public static Mat BitwiseOr(Mat a, Mat b)
    {
        ValidateMaskPair(a, b);
        var result = new Mat();
        try { Cv2.BitwiseOr(a, b, result); return result; }
        catch { result.Dispose(); throw; }
    }

    public static Mat Invert(Mat a)
    {
        ValidateMask(a);
        var result = new Mat();
        try { Cv2.BitwiseNot(a, result); return result; }
        catch { result.Dispose(); throw; }
    }

    public static int CountNonZero(Mat mask)
    {
        ValidateMask(mask);
        return Cv2.CountNonZero(mask);
    }

    /// <summary>
    /// 由 JLVision 边缘幅值图提取被边缘包围的区域（不含与画布边界连通的背景）。
    /// edgeAmplitude 为 8 位单通道幅值；closeSize 为奇数闭运算核，1 表示不闭运算。
    /// 返回 8 位掩膜（前景 255），调用方负责释放。
    /// </summary>
    public static Mat ExtractEnclosedRegions(Mat edgeAmplitude, int closeSize, CancellationToken cancellationToken)
    {
        if (edgeAmplitude.Empty()) throw new InvalidOperationException("Edge segmentation requires a non-empty amplitude image.");
        if (edgeAmplitude.Type() != MatType.CV_8UC1)
            throw new InvalidOperationException($"Edge segmentation requires an 8-bit single-channel amplitude image; got {edgeAmplitude.Type()}.");
        if (closeSize < 1 || closeSize > 31 || closeSize % 2 == 0)
            throw new InvalidOperationException($"Edge close size must be an odd integer in 1..31; got {closeSize}.");
        cancellationToken.ThrowIfCancellationRequested();

        using var edgeMask = new Mat();
        Cv2.Threshold(edgeAmplitude, edgeMask, 0, 255, ThresholdTypes.Binary);
        using var free = new Mat();
        if (closeSize > 1)
        {
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(closeSize, closeSize));
            Cv2.MorphologyEx(edgeMask, free, MorphTypes.Close, kernel);
        }
        else
        {
            edgeMask.CopyTo(free);
        }
        Cv2.BitwiseNot(free, free);

        // Flood-fill every free component touching the canvas border with 128. What remains at 255
        // is enclosed by edges and becomes the foreground set. 4-connectivity prevents diagonal leaks.
        var width = free.Width; var height = free.Height;
        for (var x = 0; x < width; x++) { FillBorder(free, x, 0); FillBorder(free, x, height - 1); }
        for (var y = 0; y < height; y++) { FillBorder(free, 0, y); FillBorder(free, width - 1, y); }
        cancellationToken.ThrowIfCancellationRequested();

        var enclosed = new Mat();
        try { Cv2.Threshold(free, enclosed, 254, 255, ThresholdTypes.Binary); return enclosed; }
        catch { enclosed.Dispose(); throw; }
    }

    private static void FillBorder(Mat free, int x, int y)
    {
        if (free.At<byte>(y, x) != 255) return;
        Cv2.FloodFill(free, new Point(x, y), Scalar.All(128), out _, Scalar.All(0), Scalar.All(0), FloodFillFlags.Link4);
    }

    public readonly record struct QualityResult(
        double Score,
        int ForegroundPixels,
        int BackgroundPixels,
        double ForegroundMean,
        double BackgroundMean,
        double ForegroundStdDev,
        double BackgroundStdDev,
        double TotalVariance,
        double BetweenClassVariance,
        string Reason);

    /// <summary>
    /// 无参考分割质量：前景/背景类间方差占分析域总方差的比例（Otsu eta²，0..1）。
    /// domain 为空表示整幅画布；前景和背景都必须在分析域内非空，否则得分为 0 并给出原因。
    /// </summary>
    public static QualityResult EvaluateQuality(Mat gray8, Mat? foreground, Mat? domain, CancellationToken cancellationToken)
    {
        if (gray8.Empty() || gray8.Type() != MatType.CV_8UC1)
            throw new InvalidOperationException("Segmentation quality requires an 8-bit single-channel gray image.");
        cancellationToken.ThrowIfCancellationRequested();
        if (foreground is null || foreground.Empty())
            return new QualityResult(0, 0, 0, 0, 0, 0, 0, 0, 0, "empty-foreground");

        using var fg = domain is null ? foreground.Clone() : BitwiseAnd(foreground, domain);
        using var background = domain is null ? Invert(foreground) : BitwiseAnd(Invert(foreground), domain);
        var fgCount = Cv2.CountNonZero(fg);
        var bgCount = Cv2.CountNonZero(background);
        if (fgCount == 0)
            return new QualityResult(0, 0, bgCount, 0, 0, 0, 0, 0, 0, "empty-foreground");
        if (bgCount == 0)
            return new QualityResult(0, fgCount, 0, 0, 0, 0, 0, 0, 0, "no-background");

        Cv2.MeanStdDev(gray8, out Scalar fgMean, out Scalar fgStd, fg);
        Cv2.MeanStdDev(gray8, out Scalar bgMean, out Scalar bgStd, background);
        var n = (double)(fgCount + bgCount);
        var wf = fgCount / n; var wb = bgCount / n;
        var mf = fgMean.Val0; var mb = bgMean.Val0;
        var sf = fgStd.Val0; var sb = bgStd.Val0;
        var totalMean = wf * mf + wb * mb;
        var totalSecond = wf * (sf * sf + mf * mf) + wb * (sb * sb + mb * mb);
        var totalVariance = Math.Max(0, totalSecond - totalMean * totalMean);
        var between = wf * wb * (mf - mb) * (mf - mb);
        var score = totalVariance > 1e-12 ? Math.Clamp(between / totalVariance, 0, 1) : 0;
        if (!double.IsFinite(score)) score = 0;
        return new QualityResult(score, fgCount, bgCount, mf, mb, sf, sb, totalVariance, between, "ok");
    }

    private static void ValidateMask(Mat mask)
    {
        if (mask is null) throw new ArgumentNullException(nameof(mask));
        if (mask.Empty() || mask.Type() != MatType.CV_8UC1)
            throw new InvalidOperationException($"Segmentation mask must be a non-empty 8-bit single-channel image; got {(mask.Empty() ? "empty" : mask.Type().ToString())}.");
    }

    private static void ValidateMaskPair(Mat a, Mat b)
    {
        ValidateMask(a);
        ValidateMask(b);
        if (a.Size() != b.Size())
            throw new InvalidOperationException($"Segmentation masks must have identical size; got {a.Width}x{a.Height} and {b.Width}x{b.Height}.");
    }
}
