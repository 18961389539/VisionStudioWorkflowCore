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
        var image = context.RequireImage("image");
        if (image.Width < 1 || image.Height < 1) throw new InvalidOperationException("image.channel requires a non-empty image.");
        var source = image.Mat;
        if (source.Channels() is not (1 or 3 or 4))
            throw new InvalidOperationException(
                $"image.channel.unsupportedChannelCount: expected 1, 3 or 4 channels, got {source.Channels()}. Split or merge channels first.");
        var channel = node.GetString("channel", "gray").Trim().ToLowerInvariant();
        if (channel is not ("gray" or "luminance" or "blue" or "green" or "red" or "hue" or "saturation" or "value" or "average" or "mean" or "max")) throw new InvalidOperationException($"image.channel channel '{channel}' is unsupported; use gray, blue, green, red, hue, saturation, value, average or max.");
        // gray/luminance 的亮度权重：bt601 走原生 CvtColor，bt709 / avg 走逐通道加权（原 image.grayscale 的 weights 能力）。
        var weights = node.GetString("weights", "bt601").Trim().ToLowerInvariant();
        if (weights is not ("bt601" or "bt709" or "avg")) throw new InvalidOperationException("image.channel weights must be bt601, bt709 or avg.");
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        PreprocessP1Diagnostics.RequirePixelBudget(node, Type, source);
        var availableChannels = source.Channels() == 1
            ? new[] { "gray", "average", "max" }
            : source.Channels() == 4
                ? new[] { "gray", "average", "max", "blue", "green", "red", "hue", "saturation", "value" }
                : new[] { "gray", "average", "max", "blue", "green", "red", "hue", "saturation", "value" };
        if ((channel is "blue" or "green" or "red" or "hue" or "saturation" or "value") && source.Channels() == 1)
            throw new InvalidOperationException($"image.channel channel '{channel}' requires a color image; it is unavailable for a single-channel input before pixel reads; available channels: {string.Join(", ", availableChannels)}.");
        var mat = new Mat();

        if (channel is "hue" or "saturation" or "value")
        {
            if (source.Channels() == 1)
                throw new InvalidOperationException($"Channel '{channel}' requires a color image; the input is single-channel (insert a color source or use 'gray').");
            using var bgr = new Mat();
            var color = source.Channels() == 4 ? Bgr(source, bgr) : source;
            using var hsv = new Mat();
            JLVisionOperators.CvtColor(color, hsv, ColorConversionCodes.BGR2HSV);
            JLVisionOperators.ExtractChannel(hsv, mat, channel switch { "hue" => 0, "saturation" => 1, _ => 2 });
        }
        else if (channel is "average" or "mean" or "max")
        {
            if (source.Channels() == 1)
            {
                source.CopyTo(mat);
            }
            else
            {
                using var bgr = new Mat();
                var color = source.Channels() == 4 ? Bgr(source, bgr) : source;
                JLVisionOperators.Split(color, out var channels);
                try
                {
                    if (channel is "average" or "mean")
                    {
                        using var average = new Mat();
                        JLVisionOperators.AddWeighted(channels[0], 1d / 3, channels[1], 1d / 3, 0, average);
                        JLVisionOperators.AddWeighted(average, 1, channels[2], 1d / 3, 0, mat);
                    }
                    else
                    {
                        JLVisionOperators.Max(channels[0], channels[1], mat);
                        JLVisionOperators.Max(mat, channels[2], mat);
                    }
                }
                finally
                {
                    foreach (var component in channels) component.Dispose();
                }
            }
        }
        else if (channel is "blue" or "green" or "red")
        {
            if (source.Channels() == 1)
                throw new InvalidOperationException($"Channel '{channel}' requires a color image; the input is single-channel (use 'gray' for the only channel).");
            using var bgr = new Mat();
            var color = source.Channels() == 4 ? Bgr(source, bgr) : source;
            JLVisionOperators.ExtractChannel(color, mat, channel switch { "blue" => 0, "green" => 1, _ => 2 });
        }
        else
        {
            // gray/luminance：bt601 与 image.grayscale 的默认路径一致；bt709/avg 按通道权重求和。
            if (source.Channels() == 1) source.CopyTo(mat);
            else if (weights == "bt601")
                JLVisionOperators.CvtColor(source, mat, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            else
            {
                using var bgr = new Mat();
                var color = source.Channels() == 4 ? Bgr(source, bgr) : source;
                JLVisionOperators.Split(color, out var channels);
                try
                {
                    var (bw, gw, rw) = weights switch
                    {
                        "bt709" => (0.0722, 0.7152, 0.2126),
                        _ => (1d / 3, 1d / 3, 1d / 3)
                    };
                    using var sum = new Mat();
                    JLVisionOperators.AddWeighted(channels[0], bw, channels[1], gw, 0, sum);
                    JLVisionOperators.AddWeighted(sum, 1, channels[2], rw, 0, mat);
                }
                finally
                {
                    foreach (var component in channels) component.Dispose();
                }
            }
        }

        JLVisionOperators.MinMax(mat, out double minIntensity, out double maxIntensity);
        var meanIntensity = JLVisionOperators.Mean(mat, out _);
        var diag = CoordinateValidation.Diagnostics(Type, ("channel", channel), ("weights", weights), ("inputChannels", source.Channels()), ("outputChannels", mat.Channels()),
            ("inputChannelOrder", source.Channels() is 3 or 4 ? "BGR(A)" : "gray"), ("alphaIgnored", source.Channels() == 4),
            ("hueRangeDeg", channel == "hue" ? "0..180 (OpenCV 8-bit HSV folded range)" : null),
            ("hueWrapSemantics", channel == "hue" ? "linear in folded 0..180 range; 359deg and 1deg both map near the wrap and require circular handling downstream" : null),
            ("availableChannels", availableChannels),
            ("meanIntensity", meanIntensity), ("minIntensity", minIntensity), ("maxIntensity", maxIntensity),
            ("width", mat.Width), ("height", mat.Height));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(VisionImage.Own(mat)),
                ["meanIntensity"] = VisionValue.Double(meanIntensity),
                ["minIntensity"] = VisionValue.Double(minIntensity),
                ["maxIntensity"] = VisionValue.Double(maxIntensity),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?> { ["channel"] = channel, ["weights"] = weights, ["channels"] = mat.Channels(), ["meanIntensity"] = meanIntensity, ["diagnostics"] = diag }));

        static Mat Bgr(Mat source, Mat scratch)
        {
            JLVisionOperators.CvtColor(source, scratch, ColorConversionCodes.BGRA2BGR);
            return scratch;
        }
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
            "wrap" => BorderTypes.Wrap,
            _ => throw new InvalidOperationException($"{nodeType} borderType must be default, constant, replicate, reflect or wrap.")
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
        var borderName = node.GetString("borderType", "replicate").Trim().ToLowerInvariant();
        if (borderName is "default" or "wrap")
            throw new InvalidOperationException($"{nodeType} median supports constant, replicate or reflect borderType; '{borderName}' is Gaussian-only.");
        var border = borderName switch
        {
            "constant" => BorderTypes.Constant,
            "replicate" => BorderTypes.Replicate,
            "reflect" => BorderTypes.Reflect,
            _ => throw new InvalidOperationException($"{nodeType} borderType must be constant, replicate or reflect.")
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

        var image = context.RequireImage("image");
        if (image.Width < 1 || image.Height < 1) throw new InvalidOperationException(Type + " requires a non-empty image.");
        var method = node.GetString("method", "gaussian").Trim().ToLowerInvariant();
        if (method is not ("gaussian" or "median" or "bilateral"))
            throw new InvalidOperationException("image.filter method must be gaussian, median or bilateral.");
        if (method == "median" && (node.GetDouble("sigmaX", 0) != 0 || node.GetDouble("sigmaY", 0) != 0))
            throw new InvalidOperationException("image.filter method=median does not use sigmaX/sigmaY; set both to 0 or switch to gaussian.");
        var requested = node.GetInt("kernelSize", 5);
        if (method != "bilateral" && requested is < 1 or > 31)
            throw new InvalidOperationException("image.filter kernelSize must be between 1 and 31.");
        var inner = method switch
        {
            "gaussian" => GaussianBlurFilter.Execute(context, node, Type, cancellationToken),
            "median" => MedianBlurFilter.Execute(context, node, Type, cancellationToken),
            _ => BilateralFilter.Execute(context, node, Type, cancellationToken)
        };
        var innerDiag = inner.Outputs.TryGetValue("diagnostics", out var innerDiagValue)
            ? innerDiagValue.Require<string>("diagnostics")
            : "{}";
        // 合并内部诊断而不是覆盖：sigmaY=0 的实际规则、非默认 borderType、ROI 与滤波区域状态
        // 都只记录在子滤波器的诊断里，丢掉它们等于把那次滤波变成了黑盒。
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        using (var document = JsonDocument.Parse(innerDiag))
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name is not ("node" or "valid"))
                    merged[property.Name] = property.Value.Clone();
        merged["method"] = method;
        if (method != "bilateral") merged["kernelSize"] = requested;
        merged["width"] = image.Width;
        merged["height"] = image.Height;
        merged["channels"] = image.Mat.Channels();
        var diag = CoordinateValidation.Diagnostics(Type, [.. merged.Select(pair => (pair.Key, pair.Value))]);
        var outputs = new Dictionary<string, VisionValue>(inner.Outputs) { ["diagnostics"] = VisionValue.String(diag) };
        outputs["width"] = VisionValue.Integer(image.Width);
        outputs["height"] = VisionValue.Integer(image.Height);
        outputs["channels"] = VisionValue.Integer(image.Mat.Channels());
        var filteredMat = outputs["image"].Require<VisionImage>("image").Mat;
        JLVisionOperators.MinMax(filteredMat, out double filterMin, out double filterMax);
        var filterMean = JLVisionOperators.Mean(filteredMat);
        outputs["meanIntensity"] = VisionValue.Double(filterMean);
        outputs["minIntensity"] = VisionValue.Double(filterMin);
        outputs["maxIntensity"] = VisionValue.Double(filterMax);
        var summary = new Dictionary<string, object?>(inner.Summary) { ["method"] = method, ["diagnostics"] = diag };
        return ValueTask.FromResult(inner with { Outputs = outputs, Summary = summary });
    }
}

public sealed class MorphologyNode : IVisionNodeExecutor
{
    public string Type => "image.morphology";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var operation = node.GetString("operation", "open").Trim().ToLowerInvariant();
        if (operation is "whitetophat" or "blackbottomhat" or "gradient")
        {
            var grayOperation = operation switch
            {
                "whitetophat" => "topHat",
                "blackbottomhat" => "bottomHat",
                _ => "gradient"
            };
            return ValueTask.FromResult(GrayMorphology.Execute(Type, context, node, grayOperation, cancellationToken, applyRoi: true));
        }
        if (operation is not ("erode" or "dilate" or "open" or "close"))
            throw new InvalidOperationException("image.morphology operation must be erode, dilate, open, close, whiteTopHat, blackBottomHat or gradient.");

        var inputMode = node.GetString("inputMode", "auto").Trim().ToLowerInvariant();
        if (inputMode is not ("auto" or "binary" or "gray"))
            throw new InvalidOperationException("image.morphology inputMode must be auto/gray (preserve gray levels) or binary (strict binary normalized to 0/255).");
        var maskSemantics = node.GetString("maskSemantics", "nonzero").Trim().ToLowerInvariant();
        if (maskSemantics is not ("nonzero" or "binaryonly"))
            throw new InvalidOperationException("image.morphology maskSemantics must be nonzero or binaryOnly.");
        var shape = node.GetString("shape", "rect").Trim().ToLowerInvariant();
        var morphShape = shape switch
        {
            "ellipse" => MorphShapes.Ellipse,
            "cross" => MorphShapes.Cross,
            "rect" => MorphShapes.Rect,
            _ => throw new InvalidOperationException("image.morphology shape must be rect, ellipse or cross.")
        };
        var requestedIterations = node.GetInt("iterations", 1);
        if (requestedIterations is < 1 or > 10)
            throw new InvalidOperationException("image.morphology iterations must be within 1..10; out-of-range values are rejected instead of silently clamped.");
        var kernel = MorphologySupport.ResolveBinaryKernel(node, shape, requestedIterations);
        var source = context.RequireImage("image").Mat;
        // inputMode=binary 要求严格二值并规范到 0/255；auto/gray 保持灰度语义（auto 不会自动识别二值图）。
        if (inputMode == "binary" && !PreprocessP1Diagnostics.IsBinary(source))
            throw new InvalidOperationException("image.morphology inputMode=binary requires a binary image (at most one nonzero value); threshold first or use inputMode=auto/gray to preserve gray levels.");
        if (maskSemantics == "binaryonly" && !PreprocessP1Diagnostics.IsBinary(source))
            throw new InvalidOperationException("image.morphology maskSemantics=binaryOnly requires pixels to contain at most one nonzero value; threshold first or select nonzero semantics.");
        var roi = PreprocessP1Diagnostics.ResolveRoi(context, node);
        PreprocessP1Diagnostics.RequirePixelBudget(node, Type, source);
        var started = Stopwatch.StartNew();
        var binaryNormalized = inputMode == "binary";
        Mat? normalizedSource = null;
        Mat? morphed = new Mat();
        Mat? output = null;
        using var mask = roi?.BuildMask(source.Size(), cancellationToken);
        try
        {
            var effectiveSource = source;
            if (binaryNormalized)
            {
                normalizedSource = new Mat();
                Cv2.Threshold(source, normalizedSource, 0, 255, ThresholdTypes.Binary);
                effectiveSource = normalizedSource;
            }
            using var element = JLVisionOperators.GetStructuringElement(morphShape, new Size(kernel.Width, kernel.Height));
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
            var (full, roiStats, roiBounds, roiApplied) = MorphologySupport.Measure(output, mask, cancellationToken);
            var diag = PreprocessP1Diagnostics.Diagnostics(Type, "morphology",
                [
                    .. PreprocessP1Diagnostics.DepthFields(source, output, null, 1d),
                    ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                    ("operation", operation), ("kernelWidth", kernel.Width), ("kernelHeight", kernel.Height),
                    ("kernelSize", kernel.Width == kernel.Height ? kernel.Width : null),
                    ("kernelShape", kernel.Shape), ("kernelArea", kernel.Area),
                    ("requestedKernelWidth", kernel.RequestedWidth), ("requestedKernelHeight", kernel.RequestedHeight),
                    ("kernelWidthAdjusted", kernel.WidthAdjusted), ("kernelHeightAdjusted", kernel.HeightAdjusted),
                    ("kernelAdjusted", kernel.Adjusted), ("kernelParameterSource", kernel.ParameterSource),
                    ("legacyKernelSize", kernel.LegacyRequestedSize), ("iterations", kernel.Iterations),
                    ("shape", shape), ("inputMode", inputMode), ("effectiveInputMode", binaryNormalized ? "binary-normalized" : "gray"),
                    ("binaryNormalized", binaryNormalized), ("maskSemantics", maskSemantics),
                    ("nonzeroValues", PreprocessP1Diagnostics.NonZeroValues(source)),
                    ("kernelAnchor", "center"), ("borderType", "OpenCV default (reflect101)"),
                    ("openCloseEquivalentToSequential", true), ("colorToGray", "BGR(A)->BT.601 gray for gray operations"),
                    .. MorphologySupport.StatisticsDiagnosticFields(full, roiStats, roiBounds, roiApplied),
                    ("width", output.Width), ("height", output.Height)
                ]);
            var image = VisionImage.Own(output);
            output = null;
            var outputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image), ["diagnostics"] = VisionValue.String(diag) };
            var summary = new Dictionary<string, object?>
            {
                ["operation"] = operation, ["kernelWidth"] = kernel.Width, ["kernelHeight"] = kernel.Height,
                ["kernelShape"] = kernel.Shape, ["requestedKernelWidth"] = kernel.RequestedWidth,
                ["requestedKernelHeight"] = kernel.RequestedHeight, ["kernelAdjusted"] = kernel.Adjusted,
                ["iterations"] = kernel.Iterations, ["shape"] = shape,
                ["roi"] = roi?.Type.ToString() ?? "FullImage", ["diagnostics"] = diag
            };
            if (kernel.Width == kernel.Height) summary["kernelSize"] = kernel.Width;
            MorphologySupport.AddStatisticsOutputs(outputs, summary, full, roiStats);
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
        finally
        {
            normalizedSource?.Dispose();
            morphed?.Dispose();
            output?.Dispose();
        }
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
