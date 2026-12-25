using System.Diagnostics;
using System.Globalization;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// image.threshold 的原生位深路径（computeDomain=native 且输入为 16 位/浮点时）：
/// 直接在原始样本单位下做手工阈值、Otsu 与局部自适应阈值，不经过 8 位归一化。
/// 输出仍是 8 位二值掩膜，下游轮廓/区域/卡尺节点无需改动。
/// </summary>
internal static class NativeThresholdCore
{
    public const string Normalized8 = "normalized8";
    public const string Native = "native";

    public static string ParseComputeDomain(NodeDefinition node, string nodeType)
    {
        var text = node.GetString("computeDomain", Normalized8).Trim().ToLowerInvariant();
        if (text is not (Normalized8 or Native))
            throw new InvalidOperationException(
                $"{nodeType} computeDomain '{text}' is unsupported; use normalized8 (8-bit normalized threshold domain) or native (raw input sample units).");
        return text;
    }

    /// <summary>阈值及相关参数（threshold / c / maxValue 之外的阈值量）的单位说明，写入诊断。</summary>
    public static string UnitsLabel(string computeDomain, Mat source)
    {
        if (computeDomain == Normalized8) return "8-bit normalized (0..255)";
        return source.Depth() switch
        {
            MatType.CV_8U => "raw uint8 samples (0..255)",
            MatType.CV_16U => "raw uint16 samples (0..65535)",
            MatType.CV_32F => "raw float32 samples",
            _ => "raw sample units"
        };
    }

    public static NodeExecutorResult Execute(
        NodeExecutionContext context, NodeDefinition node, string mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException("image.threshold requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var source = context.RequireImage("image").Mat;
        if (source.Empty()) throw new InvalidOperationException("image.threshold requires a non-empty image.");
        if (source.Depth() is not (MatType.CV_16U or MatType.CV_32F))
            throw new InvalidOperationException(
                $"image.threshold computeDomain=native supports 8-bit, 16-bit unsigned and float32 images; received {PreprocessP1Diagnostics.DepthName(source.Depth())}. Convert with image.depthScale or select computeDomain=normalized8.");
        if (source.Channels() is not (1 or 3 or 4))
            throw new InvalidOperationException($"image.threshold supports 1, 3 or 4 channel images; received {source.Channels()}.");

        var inputBitDepth = PreprocessImageHelpers.InputBitDepth(node, "image.threshold");
        PreprocessP1Diagnostics.RequirePixelBudget(node, "image.threshold", source);
        var started = Stopwatch.StartNew();
        var invert = node.GetBool("invert", false);
        var roi = PreprocessP1Diagnostics.ResolveRoi(context, node);
        var maxValue = node.GetDouble("maxValue", 255);
        if (!double.IsFinite(maxValue) || maxValue is < 1 or > 255)
            throw new InvalidOperationException("image.threshold maxValue (foreground value) must be finite in 1..255.");

        var gray = PreprocessImageHelpers.ToGrayNative(source, out var converted, out var ownedGray);
        try
        {
            return mode switch
            {
                "manual" => ExecuteManual(node, source, gray, converted, inputBitDepth, roi, maxValue, invert, started, cancellationToken),
                "otsu" => ExecuteOtsu(source, gray, converted, inputBitDepth, roi, maxValue, invert, started, cancellationToken),
                "adaptive" => ExecuteAdaptive(node, source, gray, converted, inputBitDepth, roi, maxValue, invert, started, cancellationToken),
                _ => throw new InvalidOperationException($"Unsupported threshold mode '{mode}'.")
            };
        }
        finally
        {
            ownedGray?.Dispose();
        }
    }

    private static NodeExecutorResult ExecuteManual(
        NodeDefinition node, Mat source, Mat gray, bool converted, int? inputBitDepth, VisionRoi? roi,
        double maxValue, bool invert, Stopwatch started, CancellationToken cancellationToken)
    {
        var threshold = node.GetDouble("threshold", 128);
        if (!double.IsFinite(threshold))
            throw new InvalidOperationException("image.threshold threshold must be finite.");
        if (source.Depth() == MatType.CV_16U && threshold is < 0 or > 65535)
            throw new InvalidOperationException(
                $"image.threshold computeDomain=native threshold {threshold:0.###} is outside the uint16 sample range 0..65535; native thresholds are raw sample values, not 0..255 normalized gray.");
        using var domain = ThresholdStatisticsDomain.Create(gray, roi, cancellationToken);
        var applied = NativeThresholdOps.Apply(gray, threshold, maxValue, invert, domain.Mask, cancellationToken);
        var output = applied.Output;
        try
        {
            RequireValidPixels(applied.ValidPixelCount, applied.NonFinitePixelCount);
            var fgRatio = (double)applied.ForegroundPixels / applied.ValidPixelCount;
            var bounds = PreprocessP1Diagnostics.Roi(domain.Mask, gray.Size()).Bounds;
            var diagnostics = PreprocessP1Diagnostics.Diagnostics("image.threshold", "manual",
                [
                    .. PreprocessP1Diagnostics.DepthFields(source, output, inputBitDepth, 1d,
                        clippedPixelCount: 0, nonFinitePixelCount: applied.NonFinitePixelCount, conversionApplied: false),
                    .. SharedFields(source, converted, roi, domain.PixelCount, applied.ValidPixelCount,
                        applied.NonFinitePixelCount, fgRatio, bounds, started, invert),
                    ("threshold", threshold)
                ]);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(VisionImage.Own(output)),
                ["threshold"] = VisionValue.Double(threshold),
                ["foregroundRatio"] = VisionValue.Double(fgRatio),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            output = null;
            var summary = new Dictionary<string, object?>
            {
                ["mode"] = "manual",
                ["threshold"] = threshold,
                ["maxValue"] = maxValue,
                ["invert"] = invert,
                ["autoGray"] = converted,
                ["inputBitDepth"] = inputBitDepth?.ToString(CultureInfo.InvariantCulture) ?? "auto",
                ["byteScale"] = 1d,
                ["computeDomain"] = Native,
                ["roi"] = roi?.Type.ToString() ?? "FullImage",
                ["foregroundRatio"] = Math.Round(fgRatio, 6),
                ["domainPixels"] = domain.PixelCount,
                ["validDomainPixels"] = applied.ValidPixelCount,
                ["diagnostics"] = diagnostics
            };
            EmitManualWarningIfExtreme(outputs, summary, gray, domain, inputBitDepth, threshold, fgRatio,
                applied.ForegroundPixels, applied.ValidPixelCount, cancellationToken);
            return new NodeExecutorResult(outputs, summary);
        }
        catch
        {
            output?.Dispose();
            throw;
        }
    }

    private static NodeExecutorResult ExecuteOtsu(
        Mat source, Mat gray, bool converted, int? inputBitDepth, VisionRoi? roi,
        double maxValue, bool invert, Stopwatch started, CancellationToken cancellationToken)
    {
        using var domain = ThresholdStatisticsDomain.Create(gray, roi, cancellationToken);
        var stats = ComputeOtsu(gray, domain.Mask, inputBitDepth, cancellationToken);
        var applied = NativeThresholdOps.Apply(gray, stats.Threshold, maxValue, invert, domain.Mask, cancellationToken);
        var output = applied.Output;
        try
        {
            RequireValidPixels(applied.ValidPixelCount, applied.NonFinitePixelCount);
            var fgRatio = (double)applied.ForegroundPixels / applied.ValidPixelCount;
            var bounds = PreprocessP1Diagnostics.Roi(domain.Mask, gray.Size()).Bounds;
            var diagnostics = PreprocessP1Diagnostics.Diagnostics("image.threshold", "otsu",
                [
                    .. PreprocessP1Diagnostics.DepthFields(source, output, inputBitDepth, 1d,
                        clippedPixelCount: 0, nonFinitePixelCount: applied.NonFinitePixelCount, conversionApplied: false),
                    .. SharedFields(source, converted, roi, domain.PixelCount, applied.ValidPixelCount,
                        applied.NonFinitePixelCount, fgRatio, bounds, started, invert),
                    ("threshold", stats.Threshold),
                    ("otsuUniform", stats.Uniform),
                    ("otsuHistogramBins", stats.HistogramBins),
                    ("otsuBinWidth", stats.BinWidth),
                    ("otsuMinValue", stats.MinValue),
                    ("otsuMaxValue", stats.MaxValue),
                    ("otsuValidPixels", stats.ValidPixelCount),
                    ("otsuNonFinitePixels", stats.NonFinitePixelCount),
                    ("otsuStatistics", "ROI finite pixels only; empty or all-non-finite ROI fails before estimation")
                ]);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(VisionImage.Own(output)),
                ["threshold"] = VisionValue.Double(stats.Threshold),
                ["foregroundRatio"] = VisionValue.Double(fgRatio),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            output = null;
            var summary = new Dictionary<string, object?>
            {
                ["mode"] = "otsu",
                ["threshold"] = stats.Threshold,
                ["maxValue"] = maxValue,
                ["invert"] = invert,
                ["autoGray"] = converted,
                ["inputBitDepth"] = inputBitDepth?.ToString(CultureInfo.InvariantCulture) ?? "auto",
                ["byteScale"] = 1d,
                ["computeDomain"] = Native,
                ["roi"] = roi?.Type.ToString() ?? "FullImage",
                ["foregroundRatio"] = Math.Round(fgRatio, 6),
                ["domainPixels"] = domain.PixelCount,
                ["validDomainPixels"] = applied.ValidPixelCount,
                ["diagnostics"] = diagnostics
            };
            return new NodeExecutorResult(outputs, summary);
        }
        catch
        {
            output?.Dispose();
            throw;
        }
    }

    private static NodeExecutorResult ExecuteAdaptive(
        NodeDefinition node, Mat source, Mat gray, bool converted, int? inputBitDepth, VisionRoi? roi,
        double maxValue, bool invert, Stopwatch started, CancellationToken cancellationToken)
    {
        var requestedBlockSize = node.GetInt("blockSize", 31);
        var blockSize = PreprocessImageHelpers.OddKernel(requestedBlockSize, 3, 99);
        var c = node.GetDouble("c", 5);
        if (!double.IsFinite(c)) throw new InvalidOperationException("image.threshold c must be finite.");
        var method = node.GetString("method", "mean").Trim().ToLowerInvariant();
        if (method is not ("mean" or "gaussian"))
            throw new InvalidOperationException($"image.threshold method '{method}' is unsupported; use mean or gaussian.");

        using var domain = ThresholdStatisticsDomain.Create(gray, roi, cancellationToken, neighborhoodPadding: blockSize / 2);
        var patch = NativeThresholdOps.Adaptive(domain.Gray, blockSize, c, method == "gaussian", maxValue, invert, cancellationToken);
        // RestoreToCanvas 与 ApplyMask 都消费输入；失败时由内部释放，这里不再单独保存中间引用。
        var canvas = PreprocessImageHelpers.RestoreToCanvas(patch, domain.Rect, gray.Size(), cancellationToken);
        Mat? output = null;
        try
        {
            output = PreprocessImageHelpers.ApplyMask(canvas, domain.Mask, cancellationToken);
            var (validPixels, nonFinitePixels) = NativeThresholdOps.CountValidPixels(gray, domain.Mask, cancellationToken);
            RequireValidPixels(validPixels, nonFinitePixels);
            var foregroundPixels = VisionStudio.Algorithms.OpenCvNodeAlgorithms.CountNonZero(output);
            var fgRatio = (double)foregroundPixels / validPixels;
            var bounds = PreprocessP1Diagnostics.Roi(domain.Mask, gray.Size()).Bounds;
            var diagnostics = PreprocessP1Diagnostics.Diagnostics("image.threshold", "adaptive",
                [
                    .. PreprocessP1Diagnostics.DepthFields(source, output, inputBitDepth, 1d,
                        clippedPixelCount: 0, nonFinitePixelCount: nonFinitePixels, conversionApplied: false),
                    .. SharedFields(source, converted, roi, domain.PixelCount, validPixels,
                        nonFinitePixels, fgRatio, bounds, started, invert),
                    ("blockSize", blockSize),
                    ("requestedBlockSize", requestedBlockSize),
                    ("c", c),
                    ("method", method),
                    ("cUnits", source.Depth() == MatType.CV_16U ? "raw uint16 sample units" : "raw float32 sample units"),
                    ("neighborhoodPadding", blockSize / 2),
                    ("adaptiveNeighborhood", "uses native neighbours outside ROI; result is masked back to ROI"),
                    ("borderType", "replicate (local mean/Gaussian window)"),
                    ("localStatisticRule", "float32 native-unit local mean/Gaussian; threshold = local - c; foreground = value > threshold"),
                    ("nonFinitePolicy", "NaN/Inf samples are excluded from the local statistic via valid-weight normalized convolution, excluded from the denominator and forced to background")
                ]);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(VisionImage.Own(output)),
                ["foregroundRatio"] = VisionValue.Double(fgRatio),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            output = null;
            var summary = new Dictionary<string, object?>
            {
                ["blockSize"] = blockSize,
                ["maxValue"] = maxValue,
                ["c"] = c,
                ["method"] = method,
                ["invert"] = invert,
                ["autoGray"] = converted,
                ["inputBitDepth"] = inputBitDepth?.ToString(CultureInfo.InvariantCulture) ?? "auto",
                ["byteScale"] = 1d,
                ["computeDomain"] = Native,
                ["roi"] = roi?.Type.ToString() ?? "FullImage",
                ["foregroundRatio"] = Math.Round(fgRatio, 6),
                ["domainPixels"] = domain.PixelCount,
                ["validDomainPixels"] = validPixels,
                ["diagnostics"] = diagnostics
            };
            return new NodeExecutorResult(outputs, summary);
        }
        catch
        {
            output?.Dispose();
            throw;
        }
    }

    private static void EmitManualWarningIfExtreme(
        Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, Mat gray,
        ThresholdStatisticsDomain domain, int? inputBitDepth, double threshold, double fgRatio,
        long foregroundPixels, long validPixels, CancellationToken cancellationToken)
    {
        if (fgRatio > ThresholdNode.ExtremeLowRatio && fgRatio < ThresholdNode.ExtremeHighRatio) return;
        var suggested = ComputeOtsu(gray, domain.Mask, inputBitDepth, cancellationToken).Threshold;
        var warning = $"manual threshold {threshold:0.###} selected {fgRatio * 100:0.###}% of the domain ({foregroundPixels} px of {validPixels}); Otsu suggests {suggested:0.###}. Check the level, invert, or the ROI.";
        outputs["warningCount"] = VisionValue.Integer(1);
        summary["warningCount"] = 1;
        summary["thresholdWarning"] = warning;
        summary["suggestedThreshold"] = suggested;
    }

    private static NativeThresholdOps.OtsuStats ComputeOtsu(
        Mat gray, Mat? mask, int? inputBitDepth, CancellationToken cancellationToken)
        => gray.Depth() == MatType.CV_16U
            ? NativeThresholdOps.OtsuUInt16(gray, mask, inputBitDepth ?? 16, cancellationToken)
            : NativeThresholdOps.OtsuFloat32(gray, mask, cancellationToken);

    private static void RequireValidPixels(long validPixels, long nonFinitePixels)
    {
        if (validPixels > 0) return;
        throw new InvalidOperationException(
            $"image.threshold computeDomain=native found no finite pixels in the statistics domain ({nonFinitePixels} non-finite); NaN/Inf cannot be thresholded.");
    }

    private static (string Key, object? Value)[] SharedFields(
        Mat source, bool converted, VisionRoi? roi, long domainPixels, long validPixels, long nonFinitePixels,
        double foregroundRatio, Rect roiBounds, Stopwatch started, bool invert)
        =>
        [
            ("computeDomain", Native),
            ("thresholdUnits", UnitsLabel(Native, source)),
            ("processingTimeMs", started.Elapsed.TotalMilliseconds),
            ("invert", invert),
            ("autoGray", converted),
            ("colorToGray", converted ? "OpenCV BGR(A)->GRAY (BT.601), native depth" : "single channel"),
            ("roiApplied", roi is not null),
            ("roiBounds", $"{roiBounds.X},{roiBounds.Y},{roiBounds.Width},{roiBounds.Height}"),
            ("foregroundRatio", foregroundRatio),
            ("foregroundDenominator", "valid finite ROI pixels"),
            ("domainPixels", domainPixels),
            ("validDomainPixels", validPixels),
            ("nonFiniteScope", "statistics domain (ROI if set, otherwise full image)")
        ];
}
