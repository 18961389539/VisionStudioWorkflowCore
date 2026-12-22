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

public sealed class ChannelExtractNode : IVisionNodeExecutor
{
    public string Type => "image.channel";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, DefaultBackend: "opencv"), cancellationToken: cancellationToken);
        var image = ctx.Source;
        var rawSource = ctx.SourceMat;

        var nonFinitePolicy = node.GetString("nonFinitePolicy", "report").Trim().ToLowerInvariant();
        Mat? sanitizedSource = null;
        if (nonFinitePolicy == "zero" && ctx.NonFinitePixelCount > 0)
            sanitizedSource = PreprocessContract.SanitizeNonFinite(rawSource, out _);
        var source = sanitizedSource ?? rawSource;

        try
        {
            var resolvedOrder = ResolveChannelOrder(node, image, source, ctx.InputColorSpace);
            var rawChannel = node.GetString("channel", "gray").Trim().ToLowerInvariant();
            var channel = NormalizeChannelName(rawChannel, resolvedOrder, source.Channels());

            // gray/luminance 的亮度权重：bt601 走原生 CvtColor，bt709 / avg 走逐通道加权。
            var weights = node.GetString("weights", "bt601").Trim().ToLowerInvariant();
            if (weights is not ("bt601" or "bt709" or "avg"))
                throw new InvalidOperationException("image.channel weights must be bt601, bt709 or avg.");
            cancellationToken.ThrowIfCancellationRequested();

            var availableChannels = source.Channels() switch
            {
                1 => new[] { "gray", "average", "max" },
                4 => new[] { "gray", "average", "max", "blue", "green", "red", "alpha", "hue", "saturation", "value" },
                _ => new[] { "gray", "average", "max", "blue", "green", "red", "hue", "saturation", "value" }
            };

            if (channel is "blue" or "green" or "red" or "hue" or "saturation" or "value" && source.Channels() == 1)
                throw new InvalidOperationException(
                    $"image.channel channel '{channel}' requires a color image; it is unavailable for a single-channel input before pixel reads; available channels: {string.Join(", ", availableChannels)}.");
            if (channel == "alpha" && source.Channels() != 4)
                throw new InvalidOperationException(
                    $"image.channel channel 'alpha' requires a 4-channel BGRA/RGBA image; received {source.Channels()} channel(s).");

            var isRgbOrder = resolvedOrder is "rgb" or "rgba";
            var (blueIdx, greenIdx, redIdx) = isRgbOrder ? (2, 1, 0) : (0, 1, 2);
            var channelIndex = channel switch
            {
                "gray" when source.Channels() == 1 => 0,
                "blue" => blueIdx,
                "green" => greenIdx,
                "red" => redIdx,
                "alpha" => 3,
                "hue" => 0,
                "saturation" => 1,
                "value" => 2,
                _ => -1
            };

            var mat = new Mat();
            try
            {
                if (channel is "hue" or "saturation" or "value")
                {
                    using var colorScratch = new Mat();
                    Mat color;
                    if (source.Channels() == 4)
                    {
                        Cv2.CvtColor(source, colorScratch, isRgbOrder ? ColorConversionCodes.RGBA2RGB : ColorConversionCodes.BGRA2BGR);
                        color = colorScratch;
                    }
                    else
                    {
                        color = source;
                    }

                    using var floatScratch = new Mat();
                    if (color.Depth() == MatType.CV_16U)
                    {
                        var denom = ctx.ExplicitInputBitDepth is { } bits and >= 8 and <= 16
                            ? (double)((1 << bits) - 1)
                            : 65535d;
                        color.ConvertTo(floatScratch, MatType.CV_32F, 1d / denom);
                        color = floatScratch;
                    }
                    else if (color.Depth() == MatType.CV_64F)
                    {
                        color.ConvertTo(floatScratch, MatType.CV_32F);
                        color = floatScratch;
                    }

                    using var hsv = new Mat();
                    Cv2.CvtColor(color, hsv, isRgbOrder ? ColorConversionCodes.RGB2HSV : ColorConversionCodes.BGR2HSV);
                    Cv2.ExtractChannel(hsv, mat, channelIndex);
                }
                else if (channel is "average" or "mean" or "max")
                {
                    if (source.Channels() == 1)
                    {
                        source.CopyTo(mat);
                    }
                    else
                    {
                        Cv2.Split(source, out var channels);
                        try
                        {
                            if (channel is "average" or "mean")
                            {
                                using var average = new Mat();
                                Cv2.AddWeighted(channels[blueIdx], 1d / 3, channels[greenIdx], 1d / 3, 0, average);
                                Cv2.AddWeighted(average, 1, channels[redIdx], 1d / 3, 0, mat);
                            }
                            else
                            {
                                Cv2.Max(channels[blueIdx], channels[greenIdx], mat);
                                Cv2.Max(mat, channels[redIdx], mat);
                            }
                        }
                        finally
                        {
                            foreach (var component in channels) component.Dispose();
                        }
                    }
                }
                else if (channel is "blue" or "green" or "red" or "alpha")
                {
                    Cv2.ExtractChannel(source, mat, channelIndex);
                }
                else
                {
                    // gray/luminance
                    if (source.Channels() == 1)
                    {
                        source.CopyTo(mat);
                    }
                    else if (weights == "bt601" && source.Depth() != MatType.CV_64F)
                    {
                        var code = resolvedOrder switch
                        {
                            "rgb" => ColorConversionCodes.RGB2GRAY,
                            "rgba" => ColorConversionCodes.RGBA2GRAY,
                            "bgra" => ColorConversionCodes.BGRA2GRAY,
                            _ => ColorConversionCodes.BGR2GRAY
                        };
                        Cv2.CvtColor(source, mat, code);
                    }
                    else
                    {
                        Cv2.Split(source, out var channels);
                        try
                        {
                            var (bw, gw, rw) = weights switch
                            {
                                "bt709" => (0.0722, 0.7152, 0.2126),
                                "bt601" => (0.114, 0.587, 0.299),
                                _ => (1d / 3, 1d / 3, 1d / 3)
                            };
                            using var sum = new Mat();
                            Cv2.AddWeighted(channels[blueIdx], bw, channels[greenIdx], gw, 0, sum);
                            Cv2.AddWeighted(sum, 1, channels[redIdx], rw, 0, mat);
                        }
                        finally
                        {
                            foreach (var component in channels) component.Dispose();
                        }
                    }
                }

                var (minIntensity, maxIntensity, meanIntensity) = MeasureFiniteChannelStats(mat);
                var saturation = PreprocessP1Diagnostics.Saturation(mat);
                var outputColorSpace = channel switch
                {
                    "hue" => "hsv-hue",
                    "saturation" => "hsv-saturation",
                    "value" => "hsv-value",
                    "alpha" => "alpha",
                    _ => "gray"
                };

                var diag = CoordinateValidation.Diagnostics(Type,
                    ("channelName", channel),
                    ("channel", channel),
                    ("channelIndex", channelIndex),
                    ("channelOrder", resolvedOrder),
                    ("weights", weights),
                    ("inputChannels", source.Channels()),
                    ("outputChannels", mat.Channels()),
                    ("inputChannelOrder", resolvedOrder),
                    ("outputColorSpace", outputColorSpace),
                    ("alphaIgnored", source.Channels() == 4 && channel != "alpha"),
                    ("hueRangeDeg", channel == "hue"
                        ? (mat.Depth() == MatType.CV_8U ? "0..180 (OpenCV 8-bit HSV folded range)" : "0..360 (float HSV degrees)")
                        : null),
                    ("availableChannels", availableChannels),
                    ("minValue", minIntensity),
                    ("maxValue", maxIntensity),
                    ("mean", meanIntensity),
                    ("saturationRatio", saturation.Ratio),
                    ("saturatedLowPixels", saturation.Low),
                    ("saturatedHighPixels", saturation.High),
                    ("saturationDomain", saturation.Domain),
                    ("meanIntensity", meanIntensity),
                    ("minIntensity", minIntensity),
                    ("maxIntensity", maxIntensity),
                    ("width", mat.Width),
                    ("height", mat.Height));

                var outImg = VisionImage.Own(mat);
                mat = null!;
                outImg.InheritMetadataFrom(image);
                var updatedMeta = new Dictionary<string, string>(outImg.Metadata, StringComparer.OrdinalIgnoreCase)
                {
                    ["colorSpace"] = outputColorSpace,
                    ["channelName"] = channel,
                    ["channelIndex"] = channelIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["inputChannelOrder"] = resolvedOrder
                };
                outImg.SetMetadata(updatedMeta);

                var raw = new NodeExecutorResult(
                    new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(outImg),
                        ["channelName"] = VisionValue.String(channel),
                        ["minValue"] = VisionValue.Double(minIntensity),
                        ["maxValue"] = VisionValue.Double(maxIntensity),
                        ["mean"] = VisionValue.Double(meanIntensity),
                        ["saturationRatio"] = VisionValue.Double(saturation.Ratio),
                        ["meanIntensity"] = VisionValue.Double(meanIntensity),
                        ["minIntensity"] = VisionValue.Double(minIntensity),
                        ["maxIntensity"] = VisionValue.Double(maxIntensity),
                        ["diagnostics"] = VisionValue.String(diag)
                    },
                    new Dictionary<string, object?>
                    {
                        ["channelName"] = channel,
                        ["channel"] = channel,
                        ["channelIndex"] = channelIndex,
                        ["channelOrder"] = resolvedOrder,
                        ["weights"] = weights,
                        ["channels"] = outImg.Mat.Channels(),
                        ["minValue"] = minIntensity,
                        ["maxValue"] = maxIntensity,
                        ["mean"] = meanIntensity,
                        ["saturationRatio"] = saturation.Ratio,
                        ["meanIntensity"] = meanIntensity,
                        ["outputColorSpace"] = outputColorSpace,
                        ["diagnostics"] = diag
                    });
                return ValueTask.FromResult(PreprocessContract.Finish(ctx, raw, outputImage: outImg, outputColorSpace: outputColorSpace, algorithmBackend: "opencv"));
            }
            catch
            {
                mat?.Dispose();
                throw;
            }
        }
        finally
        {
            sanitizedSource?.Dispose();
        }
    }

    private static string ResolveChannelOrder(NodeDefinition node, VisionImage image, Mat source, string inputColorSpace)
    {
        var order = node.GetString("channelOrder", "auto").Trim().ToLowerInvariant();
        if (order is "" or "auto")
        {
            if (image.Metadata.TryGetValue("channelOrder", out var metaOrder) && !string.IsNullOrWhiteSpace(metaOrder))
                order = metaOrder.Trim().ToLowerInvariant();
            else if (inputColorSpace is "rgb" or "rgba")
                order = source.Channels() == 4 ? "rgba" : "rgb";
            else
                order = source.Channels() switch
                {
                    1 => "gray",
                    3 => "bgr",
                    4 => "bgra",
                    _ => throw new InvalidOperationException($"image.channel unsupported channel count {source.Channels()}.")
                };
        }

        if (order is not ("gray" or "bgr" or "rgb" or "bgra" or "rgba"))
            throw new InvalidOperationException($"image.channel channelOrder '{order}' is unsupported; use auto, gray, bgr, rgb, bgra or rgba.");

        var expectedChannels = order switch
        {
            "gray" => 1,
            "bgr" or "rgb" => 3,
            _ => 4
        };
        if (source.Channels() != expectedChannels)
            throw new InvalidOperationException(
                $"image.channel channelOrder '{order}' requires {expectedChannels} channel(s), but input image has {source.Channels()} channel(s).");

        return order;
    }

    private static string NormalizeChannelName(string raw, string channelOrder, int channels)
    {
        if (int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var idx))
        {
            if (idx < 0 || idx >= channels)
                throw new InvalidOperationException(
                    $"image.channel index {idx} is out of range for {channels}-channel {channelOrder} image (valid 0..{channels - 1}).");
            return channelOrder switch
            {
                "gray" => "gray",
                "bgr" or "bgra" => idx switch { 0 => "blue", 1 => "green", 2 => "red", _ => "alpha" },
                "rgb" or "rgba" => idx switch { 0 => "red", 1 => "green", 2 => "blue", _ => "alpha" },
                _ => "gray"
            };
        }

        return raw switch
        {
            "gray" or "luminance" or "luma" => "gray",
            "average" or "mean" or "avg" => "average",
            "max" or "maximum" => "max",
            "blue" or "b" => "blue",
            "green" or "g" => "green",
            "red" or "r" => "red",
            "alpha" or "a" => "alpha",
            "hue" or "h" => "hue",
            "saturation" or "sat" or "s" => "saturation",
            "value" or "val" or "v" => "value",
            _ => throw new InvalidOperationException(
                $"image.channel channel '{raw}' is unsupported; use gray, average, max, blue, green, red, alpha, hue, saturation, value or a valid 0-based channel index.")
        };
    }

    private static (double Min, double Max, double Mean) MeasureFiniteChannelStats(Mat mat)
    {
        if (mat.Depth() != MatType.CV_32F && mat.Depth() != MatType.CV_64F)
        {
            Cv2.MinMaxLoc(mat, out double min, out double max);
            var mean = Cv2.Mean(mat).Val0;
            return (min, max, mean);
        }

        using var copy = mat.IsContinuous() ? null : mat.Clone();
        var src = copy ?? mat;
        using var flat = src.Channels() == 1 ? null : src.Reshape(1);
        var target = flat ?? src;
        double minVal = double.PositiveInfinity;
        double maxVal = double.NegativeInfinity;
        double sum = 0;
        long count = 0;
        if (mat.Depth() == MatType.CV_32F)
        {
            target.GetArray(out float[] values);
            foreach (var v in values)
            {
                if (!float.IsFinite(v)) continue;
                if (v < minVal) minVal = v;
                if (v > maxVal) maxVal = v;
                sum += v;
                count++;
            }
        }
        else
        {
            target.GetArray(out double[] values);
            foreach (var v in values)
            {
                if (!double.IsFinite(v)) continue;
                if (v < minVal) minVal = v;
                if (v > maxVal) maxVal = v;
                sum += v;
                count++;
            }
        }
        if (count == 0) return (0, 0, 0);
        return (minVal, maxVal, sum / count);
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

public sealed class ImageFilterNode : IVisionNodeExecutor
{
    public string Type => "image.filter";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var method = node.GetString("method", "gaussian").Trim().ToLowerInvariant();
        if (method is not ("mean" or "gaussian" or "median" or "bilateral" or "guided"))
            throw new InvalidOperationException("image.filter method must be mean, gaussian, median, bilateral or guided.");

        var parameterMode = node.GetString("parameterMode", "fixed").Trim().ToLowerInvariant();
        if (parameterMode is not ("fixed" or "adaptive"))
            throw new InvalidOperationException("image.filter parameterMode must be fixed or adaptive.");

        var maxKernelOps = node.GetInt("maxKernelOps", 0);
        if (maxKernelOps < 0)
            throw new InvalidOperationException("image.filter maxKernelOps must be >= 0 (0 disables).");

        var isOpenCvMethod = method is "mean" or "bilateral" or "guided";
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(DefaultBackend: isOpenCvMethod ? "opencv" : "jlvision"),
            cancellationToken: cancellationToken);
        var image = ctx.Source;
        if (method == "median" && (node.GetDouble("sigmaX", 0) != 0 || node.GetDouble("sigmaY", 0) != 0))
            throw new InvalidOperationException("image.filter method=median does not use sigmaX/sigmaY; set both to 0 or switch to gaussian.");

        var requested = node.GetInt("kernelSize", 5);
        if (method != "bilateral" && requested is < 1 or > 31)
            throw new InvalidOperationException("image.filter kernelSize must be between 1 and 31.");

        var effectiveKernel = method == "bilateral"
            ? Math.Max(1, BilateralFilter.ResolveDiameter(node.GetInt("diameter", 0), node.GetDouble("sigmaSpace", 25)))
            : PreprocessImageHelpers.OddKernel(requested, method == "median" ? 3 : 1, 31);
        if (maxKernelOps > 0)
        {
            var ops = (long)image.Width * image.Height * effectiveKernel * effectiveKernel;
            if (ops > maxKernelOps)
                throw new InvalidOperationException(
                    $"image.filter.kernelBudgetExceeded: {image.Width}x{image.Height} with kernel {effectiveKernel} requires {ops} ops, above maxKernelOps={maxKernelOps}.");
        }

        // Adaptive parameter mode: scale kernel / regularization gently from input noise sigma
        var effectiveNode = node;
        if (parameterMode == "adaptive")
        {
            var beforeQ = ctx.QualityBefore ?? PreprocessP1Diagnostics.MeasureQuality(ctx.SourceMat, ctx.RoiMask, cancellationToken);
            var adaptiveKernel = beforeQ.NoiseSigma switch
            {
                > 15 => Math.Min(31, Math.Max(effectiveKernel, 9) | 1),
                > 6 => Math.Min(31, Math.Max(effectiveKernel, 5) | 1),
                _ => Math.Max(3, effectiveKernel | 1)
            };
            var adaptiveSigma = Math.Round(Math.Clamp(beforeQ.NoiseSigma * 0.35, 0.8, 10.0), 3);
            var adaptiveEps = Math.Round(Math.Clamp((beforeQ.NoiseSigma / 255.0) * (beforeQ.NoiseSigma / 255.0) * 4.0, 1e-4, 0.1), 6);
            var clonedParams = node.Parameters is null
                ? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, JsonElement>(node.Parameters, StringComparer.OrdinalIgnoreCase);
            if (method != "bilateral")
                clonedParams["kernelSize"] = JsonSerializer.SerializeToElement(adaptiveKernel);
            if (method == "gaussian" && node.GetDouble("sigmaX", 0) == 0)
                clonedParams["sigmaX"] = JsonSerializer.SerializeToElement(adaptiveSigma);
            if (method == "guided")
                clonedParams["guidedEps"] = JsonSerializer.SerializeToElement(adaptiveEps);
            if (method == "bilateral")
                clonedParams["sigmaColor"] = JsonSerializer.SerializeToElement(Math.Round(Math.Clamp(beforeQ.NoiseSigma * 3.0, 10.0, 150.0), 2));
            effectiveNode = node with { Parameters = clonedParams };
        }

        var beforeEdgeSnapshot = ctx.QualityBefore ?? PreprocessP1Diagnostics.MeasureQuality(ctx.SourceMat, ctx.RoiMask, cancellationToken);

        var inner = method switch
        {
            "mean" => ExecuteMeanFilter(context, effectiveNode, Type, ctx, cancellationToken),
            "guided" => ExecuteGuidedFilter(context, effectiveNode, Type, ctx, cancellationToken),
            "gaussian" => GaussianBlurFilter.Execute(context, effectiveNode, Type, cancellationToken),
            "median" => MedianBlurFilter.Execute(context, effectiveNode, Type, cancellationToken),
            _ => BilateralFilter.Execute(context, effectiveNode, Type, cancellationToken)
        };

        var filteredMat = inner.Outputs["image"].Require<VisionImage>("image").Mat;
        var afterEdgeSnapshot = PreprocessP1Diagnostics.MeasureQuality(filteredMat, ctx.RoiMask, cancellationToken);
        var edgeLossRatio = beforeEdgeSnapshot.Sharpness > 1e-9
            ? Math.Clamp(1.0 - afterEdgeSnapshot.Sharpness / beforeEdgeSnapshot.Sharpness, -10.0, 1.0)
            : 0d;

        var innerDiag = inner.Outputs.TryGetValue("diagnostics", out var innerDiagValue)
            ? innerDiagValue.Require<string>("diagnostics")
            : "{}";
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        using (var document = JsonDocument.Parse(innerDiag))
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name is not ("node" or "valid"))
                    merged[property.Name] = property.Value.Clone();
        merged["method"] = method;
        merged["parameterMode"] = parameterMode;
        merged["edgeLossRatio"] = edgeLossRatio;
        if (method != "bilateral") merged["kernelSize"] = effectiveNode.GetInt("kernelSize", requested);
        merged["width"] = image.Width;
        merged["height"] = image.Height;
        merged["channels"] = image.Mat.Channels();
        var diag = CoordinateValidation.Diagnostics(Type, [.. merged.Select(pair => (pair.Key, pair.Value))]);
        var outputs = new Dictionary<string, VisionValue>(inner.Outputs) { ["diagnostics"] = VisionValue.String(diag) };
        outputs["width"] = VisionValue.Integer(image.Width);
        outputs["height"] = VisionValue.Integer(image.Height);
        outputs["channels"] = VisionValue.Integer(image.Mat.Channels());
        outputs["edgeLossRatio"] = VisionValue.Double(edgeLossRatio);
        JLVisionOperators.MinMax(filteredMat, out double filterMin, out double filterMax);
        var filterMean = JLVisionOperators.Mean(filteredMat);
        outputs["meanIntensity"] = VisionValue.Double(filterMean);
        outputs["minIntensity"] = VisionValue.Double(filterMin);
        outputs["maxIntensity"] = VisionValue.Double(filterMax);
        var outVisionImage = outputs["image"].Require<VisionImage>("image");
        var summary = new Dictionary<string, object?>(inner.Summary)
        {
            ["method"] = method,
            ["parameterMode"] = parameterMode,
            ["edgeLossRatio"] = edgeLossRatio,
            ["diagnostics"] = diag
        };
        return ValueTask.FromResult(PreprocessContract.Finish(ctx, inner with { Outputs = outputs, Summary = summary },
            outputImage: outVisionImage,
            algorithmBackend: isOpenCvMethod ? "opencv" : "jlvision"));
    }

    private static BorderTypes ParseFilterBorder(NodeDefinition node, string nodeType, out string borderName)
    {
        borderName = node.GetString("borderType", "reflect").Trim().ToLowerInvariant();
        return borderName switch
        {
            "default" => BorderTypes.Default,
            "reflect" => BorderTypes.Reflect,
            "reflect101" => BorderTypes.Reflect101,
            "replicate" => BorderTypes.Replicate,
            "constant" => BorderTypes.Constant,
            "wrap" => BorderTypes.Wrap,
            _ => throw new InvalidOperationException($"{nodeType} borderType '{borderName}' is unsupported.")
        };
    }

    private static NodeExecutorResult ExecuteMeanFilter(
        NodeExecutionContext context, NodeDefinition node, string nodeType, PreprocessContext ctx, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var source = ctx.SourceMat;
        var requested = node.GetInt("kernelSize", 5);
        var kernel = PreprocessImageHelpers.OddKernel(requested, 1, 31);
        var border = ParseFilterBorder(node, nodeType, out var borderName);
        if (border == BorderTypes.Wrap) border = BorderTypes.Reflect101;
        var filtered = PreprocessEnhancementAlgorithms.MeanFilter(source, kernel, border);
        var output = PreprocessImageHelpers.ApplyMask(filtered, ctx.RoiMask?.Clone(), cancellationToken);
        var outImg = VisionImage.Own(output);
        var diag = PreprocessP1Diagnostics.Diagnostics(nodeType, "mean",
            [
                .. PreprocessP1Diagnostics.DepthFields(source, output, ctx.ExplicitInputBitDepth, 1d),
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("kernelSize", kernel), ("borderType", borderName)
            ]);
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(outImg),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?> { ["kernelSize"] = kernel, ["borderType"] = borderName, ["diagnostics"] = diag });
    }

    private static NodeExecutorResult ExecuteGuidedFilter(
        NodeExecutionContext context, NodeDefinition node, string nodeType, PreprocessContext ctx, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var source = ctx.SourceMat;
        var requested = node.GetInt("kernelSize", 5);
        var kernel = PreprocessImageHelpers.OddKernel(requested, 3, 31);
        var eps = node.GetDouble("guidedEps", 0.01);
        if (!double.IsFinite(eps) || eps is < 1e-6 or > 1.0)
            throw new InvalidOperationException($"{nodeType} guidedEps must be finite in 1e-6..1.0.");
        var border = ParseFilterBorder(node, nodeType, out var borderName);
        if (border == BorderTypes.Wrap) border = BorderTypes.Reflect101;
        var filtered = PreprocessEnhancementAlgorithms.GuidedFilter(source, kernel, eps, border);
        var output = PreprocessImageHelpers.ApplyMask(filtered, ctx.RoiMask?.Clone(), cancellationToken);
        var outImg = VisionImage.Own(output);
        var diag = PreprocessP1Diagnostics.Diagnostics(nodeType, "guided",
            [
                .. PreprocessP1Diagnostics.DepthFields(source, output, ctx.ExplicitInputBitDepth, 1d),
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("kernelSize", kernel), ("guidedEps", eps), ("borderType", borderName)
            ]);
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(outImg),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?> { ["kernelSize"] = kernel, ["guidedEps"] = eps, ["borderType"] = borderName, ["diagnostics"] = diag });
    }
}

public sealed class MorphologyNode : IVisionNodeExecutor
{
    public string Type => "image.morphology";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(DefaultBackend: "jlvision"), cancellationToken: cancellationToken);

        var operation = node.GetString("operation", "open").Trim().ToLowerInvariant();
        var channelPolicy = node.GetString("channelPolicy", "auto").Trim().ToLowerInvariant();
        if (channelPolicy is not ("auto" or "perchannel" or "gray" or "rejectcolor"))
            throw new InvalidOperationException("image.morphology channelPolicy must be auto, perChannel, gray or rejectColor.");
        if (channelPolicy == "rejectcolor" && ctx.SourceMat.Channels() != 1)
            throw new InvalidOperationException($"image.morphology channelPolicy=rejectColor requires a single-channel image; received {ctx.SourceMat.Channels()} channel(s).");

        var maxSafeKernelSize = node.GetInt("maxSafeKernelSize", 0);
        if (maxSafeKernelSize < 0)
            throw new InvalidOperationException("image.morphology maxSafeKernelSize must be >= 0 (0 disables).");
        var mergePolicy = node.GetString("mergePolicy", "warn").Trim().ToLowerInvariant();
        if (mergePolicy is not ("warn" or "fail"))
            throw new InvalidOperationException("image.morphology mergePolicy must be warn or fail.");

        var shape = node.GetString("shape", "rect").Trim().ToLowerInvariant();
        if (shape is not ("rect" or "ellipse" or "cross" or "custom"))
            throw new InvalidOperationException("image.morphology shape must be rect, ellipse, cross or custom.");

        if (operation is "whitetophat" or "blackbottomhat" or "gradient")
        {
            var grayOperation = operation switch
            {
                "whitetophat" => "topHat",
                "blackbottomhat" => "bottomHat",
                _ => "gradient"
            };
            var grayRes = GrayMorphology.Execute(Type, context, node, grayOperation, cancellationToken, applyRoi: true);
            var grayOut = grayRes.Outputs["image"].Require<VisionImage>("image");
            var (fgBeforeG, ccBeforeG) = MeasureForegroundAndComponents(ctx.SourceMat, ctx.RoiMask);
            var (fgAfterG, ccAfterG) = MeasureForegroundAndComponents(grayOut.Mat, ctx.RoiMask);
            var gOutputs = new Dictionary<string, VisionValue>(grayRes.Outputs)
            {
                ["foregroundAreaBefore"] = VisionValue.Integer(fgBeforeG),
                ["foregroundAreaAfter"] = VisionValue.Integer(fgAfterG),
                ["foregroundAreaDelta"] = VisionValue.Integer(fgAfterG - fgBeforeG),
                ["connectedComponentsBefore"] = VisionValue.Integer(ccBeforeG),
                ["connectedComponentsAfter"] = VisionValue.Integer(ccAfterG),
                ["connectedComponentsDelta"] = VisionValue.Integer(ccAfterG - ccBeforeG)
            };
            var kwG = grayRes.Summary.TryGetValue("kernelWidth", out var kwObj) && kwObj is int kwv ? kwv : 15;
            var khG = grayRes.Summary.TryGetValue("kernelHeight", out var khObj) && khObj is int khv ? khv : 15;
            using var gElem = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(Math.Max(1, kwG), Math.Max(1, khG)));
            gOutputs["kernelMask"] = VisionValue.Image(VisualizeKernel(gElem));
            return ValueTask.FromResult(PreprocessContract.Finish(ctx, grayRes with { Outputs = gOutputs }, outputImage: grayOut, algorithmBackend: "jlvision"));
        }
        if (operation is not ("erode" or "dilate" or "open" or "close"))
            throw new InvalidOperationException("image.morphology operation must be erode, dilate, open, close, whiteTopHat, blackBottomHat or gradient.");

        var inputMode = node.GetString("inputMode", "auto").Trim().ToLowerInvariant();
        if (inputMode is not ("auto" or "binary" or "gray"))
            throw new InvalidOperationException("image.morphology inputMode must be auto/gray (preserve gray levels) or binary (strict binary normalized to 0/255).");
        var maskSemantics = node.GetString("maskSemantics", "nonzero").Trim().ToLowerInvariant();
        if (maskSemantics is not ("nonzero" or "binaryonly"))
            throw new InvalidOperationException("image.morphology maskSemantics must be nonzero or binaryOnly.");
        var requestedIterations = node.GetInt("iterations", 1);
        if (requestedIterations is < 1 or > 10)
            throw new InvalidOperationException("image.morphology iterations must be within 1..10; out-of-range values are rejected instead of silently clamped.");

        Mat? customElement = null;
        MorphologyKernel kernel;
        if (shape == "custom")
        {
            customElement = ParseCustomKernel(node.GetString("customKernelJson", ""));
            kernel = new MorphologyKernel(
                customElement.Width, customElement.Height, "custom", requestedIterations,
                customElement.Width, customElement.Height, false, false, "customKernelJson", null);
        }
        else
        {
            kernel = MorphologySupport.ResolveBinaryKernel(node, shape, requestedIterations);
        }

        if (maxSafeKernelSize > 0 && Math.Max(kernel.Width, kernel.Height) > maxSafeKernelSize)
        {
            customElement?.Dispose();
            if (mergePolicy == "fail")
                throw new InvalidOperationException(
                    $"image.morphology.kernelTooLarge: kernel {kernel.Width}x{kernel.Height} exceeds maxSafeKernelSize={maxSafeKernelSize} and risks merging adjacent objects.");
        }

        var rawSource = ctx.SourceMat;
        Mat? grayConverted = null;
        var source = rawSource;
        if (channelPolicy == "gray" && rawSource.Channels() != 1)
        {
            grayConverted = new Mat();
            Cv2.CvtColor(rawSource, grayConverted, rawSource.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            source = grayConverted;
        }

        // inputMode=binary 要求严格二值并规范到 0/255；auto/gray 保持灰度语义（auto 不会自动识别二值图）。
        if (inputMode == "binary" && !PreprocessP1Diagnostics.IsBinary(source))
        {
            customElement?.Dispose();
            grayConverted?.Dispose();
            throw new InvalidOperationException("image.morphology inputMode=binary requires a binary image (at most one nonzero value); threshold first or use inputMode=auto/gray to preserve gray levels.");
        }
        if (maskSemantics == "binaryonly" && !PreprocessP1Diagnostics.IsBinary(source))
        {
            customElement?.Dispose();
            grayConverted?.Dispose();
            throw new InvalidOperationException("image.morphology maskSemantics=binaryOnly requires pixels to contain at most one nonzero value; threshold first or select nonzero semantics.");
        }
        var roi = ctx.Roi;
        var started = Stopwatch.StartNew();
        var binaryNormalized = inputMode == "binary";
        Mat? normalizedSource = null;
        Mat? morphed = new Mat();
        Mat? output = null;
        var mask = ctx.RoiMask;
        try
        {
            var effectiveSource = source;
            if (binaryNormalized)
            {
                normalizedSource = new Mat();
                Cv2.Threshold(source, normalizedSource, 0, 255, ThresholdTypes.Binary);
                effectiveSource = normalizedSource;
            }
            var (fgBefore, ccBefore) = MeasureForegroundAndComponents(effectiveSource, mask);

            using var element = customElement ?? JLVisionOperators.GetStructuringElement(
                shape switch { "ellipse" => MorphShapes.Ellipse, "cross" => MorphShapes.Cross, _ => MorphShapes.Rect },
                new Size(kernel.Width, kernel.Height));
            customElement = null;
            var target = morphed!;
            switch (operation)
            {
                case "erode": JLVisionOperators.Erode(effectiveSource, target, element, iterations: kernel.Iterations); break;
                case "dilate": JLVisionOperators.Dilate(effectiveSource, target, element, iterations: kernel.Iterations); break;
                case "close": JLVisionOperators.MorphologyEx(effectiveSource, target, MorphTypes.Close, element, iterations: kernel.Iterations); break;
                default: JLVisionOperators.MorphologyEx(effectiveSource, target, MorphTypes.Open, element, iterations: kernel.Iterations); break;
            }
            output = PreprocessImageHelpers.ApplyMask(target, mask, cancellationToken);
            morphed = null;
            if (output.Empty()) throw new InvalidOperationException("image.morphology produced an empty image.");

            var (fgAfter, ccAfter) = MeasureForegroundAndComponents(output, mask);
            var fgDelta = fgAfter - fgBefore;
            var ccDelta = ccAfter - ccBefore;
            var warnings = new List<string>();
            if (maxSafeKernelSize > 0 && Math.Max(kernel.Width, kernel.Height) > maxSafeKernelSize)
                warnings.Add($"kernel-exceeds-safe-size:{kernel.Width}x{kernel.Height}");
            if (operation is "dilate" or "close" && ccBefore > 1 && ccAfter < ccBefore)
            {
                if (mergePolicy == "fail")
                    throw new InvalidOperationException(
                        $"image.morphology.targetMergePrevented: connected components dropped from {ccBefore} to {ccAfter} (kernel {kernel.Width}x{kernel.Height}).");
                warnings.Add($"targets-merged:{ccBefore}->{ccAfter}");
            }

            var (full, roiStats, roiBounds, roiApplied) = MorphologySupport.Measure(output, mask, cancellationToken);
            var diag = PreprocessP1Diagnostics.Diagnostics(Type, "morphology",
                [
                    .. PreprocessP1Diagnostics.DepthFields(rawSource, output, ctx.ExplicitInputBitDepth, 1d),
                    ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                    ("operation", operation), ("channelPolicy", channelPolicy),
                    ("kernelWidth", kernel.Width), ("kernelHeight", kernel.Height),
                    ("kernelSize", kernel.Width == kernel.Height ? kernel.Width : null),
                    ("kernelShape", kernel.Shape), ("kernelArea", kernel.Area),
                    ("requestedKernelWidth", kernel.RequestedWidth), ("requestedKernelHeight", kernel.RequestedHeight),
                    ("kernelWidthAdjusted", kernel.WidthAdjusted), ("kernelHeightAdjusted", kernel.HeightAdjusted),
                    ("kernelAdjusted", kernel.Adjusted), ("kernelParameterSource", kernel.ParameterSource),
                    ("legacyKernelSize", kernel.LegacyRequestedSize), ("iterations", kernel.Iterations),
                    ("shape", shape), ("inputMode", inputMode), ("effectiveInputMode", binaryNormalized ? "binary-normalized" : "gray"),
                    ("binaryNormalized", binaryNormalized), ("maskSemantics", maskSemantics),
                    ("foregroundAreaBefore", fgBefore), ("foregroundAreaAfter", fgAfter), ("foregroundAreaDelta", fgDelta),
                    ("connectedComponentsBefore", ccBefore), ("connectedComponentsAfter", ccAfter), ("connectedComponentsDelta", ccDelta),
                    ("maxSafeKernelSize", maxSafeKernelSize), ("mergePolicy", mergePolicy),
                    ("nonzeroValues", PreprocessP1Diagnostics.NonZeroValues(source)),
                    ("kernelAnchor", "center"), ("borderType", "OpenCV default (reflect101)"),
                    ("openCloseEquivalentToSequential", true), ("colorToGray", "BGR(A)->BT.601 gray for gray operations"),
                    .. MorphologySupport.StatisticsDiagnosticFields(full, roiStats, roiBounds, roiApplied),
                    ("width", output.Width), ("height", output.Height)
                ]);
            var image = VisionImage.Own(output);
            output = null;
            var kernelVis = VisualizeKernel(element);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(image),
                ["foregroundAreaBefore"] = VisionValue.Integer(fgBefore),
                ["foregroundAreaAfter"] = VisionValue.Integer(fgAfter),
                ["foregroundAreaDelta"] = VisionValue.Integer(fgDelta),
                ["connectedComponentsBefore"] = VisionValue.Integer(ccBefore),
                ["connectedComponentsAfter"] = VisionValue.Integer(ccAfter),
                ["connectedComponentsDelta"] = VisionValue.Integer(ccDelta),
                ["kernelMask"] = VisionValue.Image(kernelVis),
                ["diagnostics"] = VisionValue.String(diag)
            };
            var summary = new Dictionary<string, object?>
            {
                ["operation"] = operation, ["channelPolicy"] = channelPolicy,
                ["kernelWidth"] = kernel.Width, ["kernelHeight"] = kernel.Height,
                ["kernelShape"] = kernel.Shape, ["requestedKernelWidth"] = kernel.RequestedWidth,
                ["requestedKernelHeight"] = kernel.RequestedHeight, ["kernelAdjusted"] = kernel.Adjusted,
                ["iterations"] = kernel.Iterations, ["shape"] = shape,
                ["foregroundAreaBefore"] = fgBefore, ["foregroundAreaAfter"] = fgAfter, ["foregroundAreaDelta"] = fgDelta,
                ["connectedComponentsBefore"] = ccBefore, ["connectedComponentsAfter"] = ccAfter, ["connectedComponentsDelta"] = ccDelta,
                ["roi"] = roi?.Type.ToString() ?? "FullImage", ["diagnostics"] = diag
            };
            if (kernel.Width == kernel.Height) summary["kernelSize"] = kernel.Width;
            MorphologySupport.AddStatisticsOutputs(outputs, summary, full, roiStats);
            return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(outputs, summary),
                outputImage: image,
                outputColorSpace: image.Mat.Channels() == 1 ? "gray" : null,
                algorithmBackend: "jlvision",
                warnings: warnings));
        }
        finally
        {
            customElement?.Dispose();
            grayConverted?.Dispose();
            normalizedSource?.Dispose();
            morphed?.Dispose();
            output?.Dispose();
        }
    }

    private static Mat ParseCustomKernel(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("image.morphology shape=custom requires customKernelJson.");
        int[][]? parsed;
        try { parsed = JsonSerializer.Deserialize<int[][]>(json); }
        catch (JsonException ex) { throw new InvalidOperationException($"image.morphology customKernelJson is invalid JSON: {ex.Message}", ex); }
        if (parsed is null || parsed.Length is < 1 or > 63 || parsed.Length % 2 == 0)
            throw new InvalidOperationException("image.morphology customKernelJson must have an odd number of rows in 1..63.");
        var cols = parsed[0]?.Length ?? 0;
        if (cols is < 1 or > 63 || cols % 2 == 0 || parsed.Any(r => r is null || r.Length != cols))
            throw new InvalidOperationException("image.morphology customKernelJson must be rectangular with odd column count in 1..63.");
        var mat = new Mat(parsed.Length, cols, MatType.CV_8UC1);
        var nonzero = 0;
        for (var r = 0; r < parsed.Length; r++)
            for (var c = 0; c < cols; c++)
            {
                var v = parsed[r][c] > 0 ? (byte)1 : (byte)0;
                if (v != 0) nonzero++;
                mat.Set(r, c, v);
            }
        if (nonzero == 0)
        {
            mat.Dispose();
            throw new InvalidOperationException("image.morphology customKernelJson must contain at least one nonzero element.");
        }
        return mat;
    }

    private static VisionImage VisualizeKernel(Mat element)
    {
        var vis = new Mat();
        Cv2.Threshold(element, vis, 0, 255, ThresholdTypes.Binary);
        return VisionImage.Own(vis);
    }

    private static (long Area, int Components) MeasureForegroundAndComponents(Mat mat, Mat? mask)
    {
        using var gray = mat.Channels() == 1 ? null : new Mat();
        var g = mat;
        if (gray is not null)
        {
            Cv2.CvtColor(mat, gray, mat.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            g = gray;
        }
        using var bin = new Mat();
        Cv2.Threshold(g, bin, 0, 255, ThresholdTypes.Binary);
        if (mask is not null) Cv2.BitwiseAnd(bin, mask, bin);
        var area = (long)Cv2.CountNonZero(bin);
        if (area == 0) return (0, 0);
        using var labels = new Mat();
        var totalLabels = Cv2.ConnectedComponents(bin, labels, PixelConnectivity.Connectivity8);
        return (area, Math.Max(0, totalLabels - 1));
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
