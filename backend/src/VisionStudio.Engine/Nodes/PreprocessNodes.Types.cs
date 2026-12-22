using VisionStudio.Algorithms;
using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 批次一（2026-10-13 节点补齐）· 图像预处理族：灰度/通道 → 滤波 → 形态学 → 自动阈值。
/// 设计约定（与既有 image.threshold 一致）：
///   · 输出图像一律由节点持有（VisionImage.Own），临时 Mat 就地释放；
///   · 彩色输入在需要单通道的环节自动转灰度（summary 记录 autoGray=true），
///     避免用户必须显式前置灰度转换才能使用二值化/Blob；
///   · 支持 ROI 的节点采用"输出掩膜"语义：ROI 外清零（与 image.threshold 相同）。
/// </summary>
/// <summary>
/// 栅格化 ROI 并计算前景占比的分母。手动和 Otsu 共用掩膜，局部自适应另取外扩半个窗口的
/// 灰度裁剪，以保留选区内每个像素在整图中的邻域。
/// </summary>
internal sealed class ThresholdStatisticsDomain : IDisposable
{
    private readonly Mat? _cropped;
    private readonly Mat? _mask;

    private ThresholdStatisticsDomain(Mat gray, Rect rect, Mat? cropped, long pixelCount, Mat? mask)
    {
        Gray = gray;
        Rect = rect;
        _cropped = cropped;
        PixelCount = pixelCount;
        _mask = mask;
    }

    /// <summary>统计/处理用的灰度图；未裁剪时就是调用方的原图，不要释放。</summary>
    public Mat Gray { get; }

    /// <summary><see cref="Gray"/> 在整图中的位置，用于把结果贴回全画布。</summary>
    public Rect Rect { get; }

    /// <summary>ROI 覆盖的像素数（未设置 ROI 时为整图像素数），前景占比的分母。</summary>
    public long PixelCount { get; }

    /// <summary>ROI 掩膜；未设置 ROI 时为 null。交给 <see cref="PreprocessImageHelpers.ApplyMask"/> 以免重复栅格化。</summary>
    public Mat? Mask => _mask;

    public static ThresholdStatisticsDomain Create(Mat gray8, VisionRoi? roi, CancellationToken cancellationToken, int neighborhoodPadding = 0)
    {
        var whole = new Rect(0, 0, gray8.Width, gray8.Height);
        if (roi is null) return new ThresholdStatisticsDomain(gray8, whole, null, gray8.Total(), null);

        var mask = roi.BuildMask(gray8.Size(), cancellationToken);
        try
        {
            var pixelCount = (long)JLVisionOperators.CountNonZero(mask);
            if (pixelCount <= 0)
                throw new InvalidOperationException(
                    $"{roi.Type} ROI covers no pixels in the {gray8.Width}×{gray8.Height} image; threshold statistics would be empty. Move or enlarge the ROI.");
            if (neighborhoodPadding == 0) return new ThresholdStatisticsDomain(gray8, whole, null, pixelCount, mask);

            var rect = Inflate(VisionRoiOpenCvExtensions.BoundsOf(mask), neighborhoodPadding, gray8.Size());
            using var view = new Mat(gray8, rect);
            var cropped = view.Clone();
            return new ThresholdStatisticsDomain(cropped, rect, cropped, pixelCount, mask);
        }
        catch
        {
            mask.Dispose();
            throw;
        }
    }

    private static Rect Inflate(Rect bounds, int padding, Size canvas)
    {
        var left = Math.Max(0, bounds.X - padding);
        var top = Math.Max(0, bounds.Y - padding);
        var right = Math.Min(canvas.Width, bounds.X + bounds.Width + padding);
        var bottom = Math.Min(canvas.Height, bounds.Y + bounds.Height + padding);
        return new Rect(left, top, right - left, bottom - top);
    }

    public void Dispose()
    {
        _cropped?.Dispose();
        _mask?.Dispose();
    }
}
/// <summary>Gaussian 平滑实现：image.filter(method=gaussian) 与历史别名 image.blur.gaussian 共用。</summary>
internal static class GaussianBlurFilter
{
    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, string nodeType, CancellationToken cancellationToken)
    {
        var image = context.RequireImage("image");
        if (image.Width < 1 || image.Height < 1) throw new InvalidOperationException($"{nodeType} requires a non-empty image.");
        var source = image.Mat;
        var channels = source.Channels();
        if (channels is < 1 or > 4) throw new InvalidOperationException($"{nodeType} supports 1..4 channel images.");
        var requested = node.GetInt("kernelSize", 5);
        if (requested is < 1 or > 31) throw new InvalidOperationException($"{nodeType} kernelSize must be between 1 and 31.");
        var kernel = PreprocessImageHelpers.OddKernel(requested, 1, 31);
        var sigmaX = node.GetDouble("sigmaX", 0);
        var sigmaY = node.GetDouble("sigmaY", 0);
        if (!double.IsFinite(sigmaX) || !double.IsFinite(sigmaY) || sigmaX < 0 || sigmaY < 0)
            throw new InvalidOperationException($"{nodeType} sigmaX/sigmaY must be finite and >= 0 (0 derives sigma from kernel size).");
        var borderName = node.GetString("borderType", "default").Trim().ToLowerInvariant();
        var border = borderName switch
        {
            "default" => BorderTypes.Default,
            "constant" => BorderTypes.Constant,
            "replicate" => BorderTypes.Replicate,
            "reflect" => BorderTypes.Reflect,
            "reflect101" => BorderTypes.Reflect101,
            "wrap" => BorderTypes.Wrap,
            _ => throw new InvalidOperationException($"{nodeType} borderType must be default, constant, replicate, reflect, reflect101 or wrap.")
        };
        var resolvedSigmaX = sigmaX > 0 ? sigmaX : 0.3 * ((kernel - 1) * 0.5 - 1) + 0.8;
        var resolvedSigmaY = sigmaY > 0 ? sigmaY : resolvedSigmaX;
        cancellationToken.ThrowIfCancellationRequested();
        var roi = PreprocessP1Diagnostics.ResolveRoi(context, node);
        PreprocessP1Diagnostics.RequirePixelBudget(node, nodeType, source);
        var started = Stopwatch.StartNew();
        var reportQualityDelta = node.GetBool("reportQualityDelta", false);
        using var qualityMask = reportQualityDelta ? roi?.BuildMask(source.Size(), cancellationToken) : null;
        var qualityBefore = reportQualityDelta
            ? PreprocessP1Diagnostics.MeasureQuality(source, qualityMask, cancellationToken)
            : (PreprocessP1Diagnostics.QualitySnapshot?)null;
        var blurred = PreprocessImageHelpers.GaussianWithBorder(source, kernel, sigmaX, sigmaY, border, borderName == "default");
        var output = PreprocessImageHelpers.ApplyRoiMask(blurred, roi, cancellationToken);
        JLVisionOperators.MinMax(output, out double minIntensity, out double maxIntensity);
        var meanIntensity = JLVisionOperators.Mean(output);
        var qualityFields = qualityBefore is { } before
            ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                PreprocessP1Diagnostics.MeasureQuality(output, qualityMask, cancellationToken),
                roi is null ? "full image" : "ROI pixels")
            : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
        var diag = PreprocessP1Diagnostics.Diagnostics(nodeType, "gaussian",
            [
                .. PreprocessP1Diagnostics.DepthFields(source, output, null, 1d),
                .. qualityFields,
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("kernelSize", kernel), ("requestedKernelSize", requested),
                ("sigmaX", sigmaX), ("sigmaY", sigmaY), ("resolvedSigmaX", resolvedSigmaX), ("resolvedSigmaY", resolvedSigmaY),
                ("sigmaYRule", sigmaY > 0 ? "explicit" : "copy resolved sigmaX"), ("sigmaXRule", sigmaX > 0 ? "explicit" : "derived from kernelSize"),
                ("borderType", borderName), ("roiOutsideUnchanged", roi is not null),
                ("meanIntensity", meanIntensity), ("minIntensity", minIntensity), ("maxIntensity", maxIntensity),
                ("width", output.Width), ("height", output.Height), ("channels", channels)
            ]);
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(VisionImage.Own(output)),
                ["meanIntensity"] = VisionValue.Double(meanIntensity),
                ["minIntensity"] = VisionValue.Double(minIntensity),
                ["maxIntensity"] = VisionValue.Double(maxIntensity),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["kernelSize"] = kernel,
                ["sigmaX"] = sigmaX <= 0 ? "derived" : sigmaX,
                ["sigmaY"] = sigmaY <= 0 ? "derived" : sigmaY,
                ["borderType"] = borderName,
                ["roi"] = roi?.Type.ToString() ?? "FullImage",
                ["channels"] = channels,
                ["meanIntensity"] = meanIntensity,
                ["minIntensity"] = minIntensity,
                ["maxIntensity"] = maxIntensity,
                ["diagnostics"] = diag
            });
    }
}
/// <summary>中值滤波实现：image.filter(method=median) 与历史别名 image.blur.median 共用。</summary>
internal static class MedianBlurFilter
{
    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, string nodeType, CancellationToken cancellationToken)
    {
        var image = context.RequireImage("image");
        if (image.Width < 1 || image.Height < 1) throw new InvalidOperationException($"{nodeType} requires a non-empty image.");
        var source = image.Mat;
        var channels = source.Channels();
        if (channels is not (1 or 3 or 4)) throw new InvalidOperationException($"{nodeType} supports 1, 3 or 4 channel images only.");
        var requested = node.GetInt("kernelSize", 5);
        if (requested is < 3 or > 31) throw new InvalidOperationException($"{nodeType} kernelSize must be between 3 and 31.");
        var kernel = PreprocessImageHelpers.OddKernel(requested, 3, 31);
        if (kernel > Math.Max(image.Width, image.Height) * 2 + 1)
            throw new InvalidOperationException($"{nodeType} kernelSize is unreasonably large for the image dimensions.");
        if (source.Depth() != MatType.CV_8U && kernel > 5)
            throw new InvalidOperationException($"{nodeType} median supports kernelSize 3 or 5 for 16-bit and float images; got {kernel}.");
        var borderName = node.GetString("borderType", "replicate").Trim().ToLowerInvariant();
        if (borderName is "default" or "wrap")
            throw new InvalidOperationException($"{nodeType} median supports constant, replicate, reflect or reflect101 borderType; '{borderName}' is Gaussian-only.");
        var border = borderName switch
        {
            "constant" => BorderTypes.Constant,
            "replicate" => BorderTypes.Replicate,
            "reflect" => BorderTypes.Reflect,
            "reflect101" => BorderTypes.Reflect101,
            _ => throw new InvalidOperationException($"{nodeType} borderType must be constant, replicate, reflect or reflect101.")
        };
        var roi = PreprocessP1Diagnostics.ResolveRoi(context, node);
        cancellationToken.ThrowIfCancellationRequested();
        PreprocessP1Diagnostics.RequirePixelBudget(node, nodeType, source);
        var started = Stopwatch.StartNew();
        var reportQualityDelta = node.GetBool("reportQualityDelta", false);
        using var qualityMask = reportQualityDelta ? roi?.BuildMask(source.Size(), cancellationToken) : null;
        var qualityBefore = reportQualityDelta
            ? PreprocessP1Diagnostics.MeasureQuality(source, qualityMask, cancellationToken)
            : (PreprocessP1Diagnostics.QualitySnapshot?)null;
        var pad = kernel / 2;
        var cropped = PreprocessImageHelpers.MedianWithBorder(source, kernel, border);
        var output = PreprocessImageHelpers.ApplyRoiMask(cropped, roi, cancellationToken);

        JLVisionOperators.MinMax(output, out double minIntensity, out double maxIntensity);
        var meanIntensity = JLVisionOperators.Mean(output);
        var qualityFields = qualityBefore is { } before
            ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                PreprocessP1Diagnostics.MeasureQuality(output, qualityMask, cancellationToken),
                roi is null ? "full image" : "ROI pixels")
            : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
        var diag = PreprocessP1Diagnostics.Diagnostics(nodeType, "median",
            [
                .. PreprocessP1Diagnostics.DepthFields(source, output, null, 1d),
                .. qualityFields,
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("kernelSize", kernel), ("requestedKernelSize", requested), ("meanIntensity", meanIntensity), ("minIntensity", minIntensity), ("maxIntensity", maxIntensity),
                ("borderType", borderName), ("pad", pad), ("width", output.Width), ("height", output.Height), ("channels", channels)
            ]);
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(output)), ["meanIntensity"] = VisionValue.Double(meanIntensity), ["minIntensity"] = VisionValue.Double(minIntensity), ["maxIntensity"] = VisionValue.Double(maxIntensity), ["diagnostics"] = VisionValue.String(diag) },
            new Dictionary<string, object?> { ["kernelSize"] = kernel, ["borderType"] = borderName, ["roi"] = roi?.Type.ToString() ?? "FullImage", ["channels"] = channels, ["meanIntensity"] = meanIntensity, ["minIntensity"] = minIntensity, ["maxIntensity"] = maxIntensity, ["diagnostics"] = diag });
    }
}
internal static class AdaptiveThresholdCore
{

    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, string nodeType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(nodeType + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var source = context.RequireImage("image").Mat;
        if (source.Empty()) throw new InvalidOperationException(nodeType + " requires a non-empty image.");
        // 光照变化场景的二值化主入口：局部窗口均值/高斯加权阈值（块大小必须为奇数）。
        var blockSize = PreprocessImageHelpers.OddKernel(node.GetInt("blockSize", 31), 3, 99);
        var c = node.GetDouble("c", 5);
        var method = node.GetString("method", "mean").Trim().ToLowerInvariant();
        if (method is not ("mean" or "gaussian")) throw new InvalidOperationException($"{nodeType} method '{method}' is unsupported; use mean or gaussian.");
        if (!double.IsFinite(c)) throw new InvalidOperationException($"{nodeType} c must be finite.");
        var invert = node.GetBool("invert", false);
        var roi = PreprocessP1Diagnostics.ResolveRoi(context, node);
        var inputBitDepth = PreprocessImageHelpers.InputBitDepth(node, nodeType);
        var computeDomain = NativeThresholdCore.ParseComputeDomain(node, nodeType);
        var byteScale = source.Depth() == MatType.CV_16U ? PreprocessImageHelpers.ByteScale(inputBitDepth) : 1d;
        PreprocessP1Diagnostics.RequirePixelBudget(node, nodeType, source);
        var started = Stopwatch.StartNew();
        var maxValue = node.GetDouble("maxValue", 255);
        if (!double.IsFinite(maxValue) || maxValue is < 1 or > 255)
            throw new InvalidOperationException($"{nodeType} maxValue (foreground value) must be finite in 1..255.");
        var gray = PreprocessImageHelpers.ToGray8(source, out var converted, out var ownedGray, inputBitDepth);
        Mat? output = null;
        try
        {
            // 自适应阈值取局部窗口：外扩半个窗口，ROI 内每个像素的邻域才与整图计算时一致。
            using var domain = ThresholdStatisticsDomain.Create(gray, roi, cancellationToken, neighborhoodPadding: blockSize / 2);
            var binary = ImageTransformOutput.Create(target => JLVisionOperators.AdaptiveThreshold(
                domain.Gray, target, maxValue,
                method == "gaussian" ? AdaptiveThresholdTypes.GaussianC : AdaptiveThresholdTypes.MeanC,
                invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary,
                blockSize, c));
            // 域内结果贴回全画布，再按 ROI 精确清零（圆形/多边形/画笔的包围盒内也有框外像素）。
            output = PreprocessImageHelpers.ApplyMask(
                PreprocessImageHelpers.RestoreToCanvas(binary, domain.Rect, gray.Size(), cancellationToken),
                domain.Mask, cancellationToken);

            var fg = domain.PixelCount > 0 ? (double)JLVisionOperators.CountNonZero(output) / domain.PixelCount : 0;
            var (clipped, nonFinite) = PreprocessP1Diagnostics.ConversionStats(source, inputBitDepth, byteScale);
            var diag = PreprocessP1Diagnostics.Diagnostics(nodeType, "adaptive",
                [
                    .. PreprocessP1Diagnostics.DepthFields(source, output, inputBitDepth, byteScale,
                        clippedPixelCount: clipped, nonFinitePixelCount: nonFinite),
                    ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                    ("computeDomain", computeDomain),
                    ("thresholdUnits", NativeThresholdCore.UnitsLabel(computeDomain, source)),
                    ("blockSize", blockSize), ("c", c), ("method", method), ("invert", invert),
                    ("foregroundRatio", fg), ("domainPixels", domain.PixelCount), ("autoGray", converted),
                    ("inputBitDepthUsed", inputBitDepth?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? (source.Depth() == MatType.CV_16U ? "16" : "8")),
                    ("byteScale", byteScale),
                    ("roiBounds", $"{domain.Rect.X},{domain.Rect.Y},{domain.Rect.Width},{domain.Rect.Height}"),
                    ("neighborhoodPadding", blockSize / 2), ("adaptiveNeighborhood", "uses full-image neighbours outside ROI; result is masked back to ROI"),
                    ("borderType", "OpenCV adaptive-threshold default"), ("foregroundDenominator", "ROI pixels")
                ]);
            cancellationToken.ThrowIfCancellationRequested();
            return (new NodeExecutorResult(
                new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(output)), ["foregroundRatio"] = VisionValue.Double(fg), ["diagnostics"] = VisionValue.String(diag) },
                new Dictionary<string, object?>
                {
                    ["blockSize"] = blockSize,
                    ["maxValue"] = maxValue,
                    ["c"] = c,
                    ["method"] = method,
                    ["invert"] = invert,
                    ["autoGray"] = converted,
                    ["inputBitDepth"] = inputBitDepth?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "auto",
                    ["byteScale"] = byteScale,
                    ["roi"] = roi?.Type.ToString() ?? "FullImage",
                    ["foregroundRatio"] = Math.Round(fg, 6),
                    ["domainPixels"] = domain.PixelCount,
                    ["diagnostics"] = diag
                }));
        }
        catch
        {
            output?.Dispose();
            throw;
        }
        finally
        {
            ownedGray?.Dispose();
        }
    }
}
internal static class OtsuThresholdCore
{
    /// <summary>用同一统计域求自动阈值和手动模式的建议值。</summary>
    public static double Level(Mat gray, ThresholdStatisticsDomain domain, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (domain.Mask is not { } mask)
            return JLVisionOperators.OtsuLevel(gray, null, cancellationToken);

        // 只处理包围盒大小的缓冲；包围盒内未被 ROI 选中的像素也要从直方图排除。
        var bounds = VisionRoiOpenCvExtensions.BoundsOf(mask);
        using var patch = new Mat(gray, bounds);
        using var maskPatch = domain.PixelCount == (long)bounds.Width * bounds.Height ? null : new Mat(mask, bounds);
        return JLVisionOperators.OtsuLevel(patch, maskPatch, cancellationToken);
    }

    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, string nodeType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(nodeType + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var source = context.RequireImage("image").Mat;
        if (source.Empty()) throw new InvalidOperationException(nodeType + " requires a non-empty image.");
        var invert = node.GetBool("invert", false);
        var roi = PreprocessP1Diagnostics.ResolveRoi(context, node);
        var inputBitDepth = PreprocessImageHelpers.InputBitDepth(node, nodeType);
        var computeDomain = NativeThresholdCore.ParseComputeDomain(node, nodeType);
        var byteScale = source.Depth() == MatType.CV_16U ? PreprocessImageHelpers.ByteScale(inputBitDepth) : 1d;
        PreprocessP1Diagnostics.RequirePixelBudget(node, nodeType, source);
        var started = Stopwatch.StartNew();
        var maxValue = node.GetDouble("maxValue", 255);
        if (!double.IsFinite(maxValue) || maxValue is < 1 or > 255)
            throw new InvalidOperationException($"{nodeType} maxValue (foreground value) must be finite in 1..255.");

        var gray = PreprocessImageHelpers.ToGray8(source, out var converted, out var ownedGray, inputBitDepth);
        Mat? output = null;
        try
        {
            using var domain = ThresholdStatisticsDomain.Create(gray, roi, cancellationToken);
            var computed = Level(gray, domain, cancellationToken);
            var binary = ImageTransformOutput.Create(target => JLVisionOperators.Threshold(gray, target, computed, maxValue,
                invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary));
            output = PreprocessImageHelpers.ApplyMask(binary, domain.Mask, cancellationToken);

            var fg2 = domain.PixelCount > 0 ? (double)JLVisionOperators.CountNonZero(output) / domain.PixelCount : 0;
            var (clipped, nonFinite) = PreprocessP1Diagnostics.ConversionStats(source, inputBitDepth, byteScale);
            var diag2 = PreprocessP1Diagnostics.Diagnostics(nodeType, "otsu",
                [
                    .. PreprocessP1Diagnostics.DepthFields(source, output, inputBitDepth, byteScale,
                        clippedPixelCount: clipped, nonFinitePixelCount: nonFinite),
                    ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                    ("computeDomain", computeDomain),
                    ("thresholdUnits", NativeThresholdCore.UnitsLabel(computeDomain, source)),
                    ("threshold", computed), ("invert", invert), ("foregroundRatio", fg2), ("domainPixels", domain.PixelCount), ("autoGray", converted),
                    ("inputBitDepthUsed", inputBitDepth?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? (source.Depth() == MatType.CV_16U ? "16" : "8")),
                    ("byteScale", byteScale),
                    ("roiBounds", $"{domain.Rect.X},{domain.Rect.Y},{domain.Rect.Width},{domain.Rect.Height}"),
                    ("otsuStatistics", "ROI pixels only; empty ROI fails before estimation"), ("foregroundDenominator", "ROI pixels")
                ]);
            cancellationToken.ThrowIfCancellationRequested();
            return (new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(VisionImage.Own(output)),
                    ["threshold"] = VisionValue.Double(computed),
                    ["foregroundRatio"] = VisionValue.Double(fg2),
                    ["diagnostics"] = VisionValue.String(diag2)
                },
                new Dictionary<string, object?>
                {
                    ["threshold"] = computed,
                    ["maxValue"] = maxValue,
                    ["invert"] = invert,
                    ["autoGray"] = converted,
                    ["inputBitDepth"] = inputBitDepth?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "auto",
                    ["byteScale"] = byteScale,
                    ["roi"] = roi?.Type.ToString() ?? "FullImage",
                    ["foregroundRatio"] = Math.Round(fg2, 6),
                    ["domainPixels"] = domain.PixelCount
                }));
        }
        catch
        {
            output?.Dispose();
            throw;
        }
        finally
        {
            ownedGray?.Dispose();
        }
    }
}
