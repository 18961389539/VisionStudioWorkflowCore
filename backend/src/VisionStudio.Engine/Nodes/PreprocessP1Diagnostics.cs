using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>Shared, deterministic diagnostics for the Preprocess P1 reliability contracts.</summary>
internal static class PreprocessP1Diagnostics
{
    /// <summary>预处理诊断结构版本：字段增删由它显式声明，避免读取方猜默认值。</summary>
    public const int SchemaVersion = 1;

    /// <summary>
    /// ROI 端口优先于节点本地 roi 参数，两者都为空时使用整图。
    /// 以前 image.threshold / image.filter / image.morphology 只读本地参数，
    /// 连到端口上的 ROI 会被静默忽略。
    /// </summary>
    public static VisionRoi? ResolveRoi(NodeExecutionContext context, NodeDefinition node)
        => context.TryGetValue("roi", out var value) ? value.Require<VisionRoi>("roi") : node.GetRoi();

    /// <summary>像素预算参数：默认覆盖 64000000 像素，越界在分配前失败。</summary>
    public static int MaxPixels(NodeDefinition node, string nodeType)
    {
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException($"{nodeType} maxPixels must be within 1000..500000000.");
        return maxPixels;
    }

    public static void RequirePixelBudget(NodeDefinition node, string nodeType, Mat source)
    {
        var maxPixels = MaxPixels(node, nodeType);
        var pixels = (long)source.Rows * source.Cols;
        if (pixels > maxPixels)
            throw new InvalidOperationException(
                $"{nodeType}.pixelBudgetExceeded: image is {source.Width}x{source.Height} ({pixels} px), above maxPixels={maxPixels}; downscale upstream or raise the budget.");
    }

    /// <summary>统一诊断结构：node/valid 之后固定带 schemaVersion 与 algorithm。</summary>
    public static string Diagnostics(string nodeType, string algorithm, params (string Key, object? Value)[] fields)
    {
        var payload = new (string Key, object? Value)[fields.Length + 2];
        payload[0] = ("schemaVersion", SchemaVersion);
        payload[1] = ("algorithm", algorithm);
        fields.CopyTo(payload, 2);
        return CoordinateValidation.Diagnostics(nodeType, payload);
    }

    /// <summary>稳定位深名称（不依赖 OpenCvSharp 版本的 MatType.ToString 格式）。</summary>
    public static string DepthName(MatType depth)
    {
        if (depth == MatType.CV_8U) return "CV_8U";
        if (depth == MatType.CV_16U) return "CV_16U";
        if (depth == MatType.CV_32F) return "CV_32F";
        if (depth == MatType.CV_64F) return "CV_64F";
        return depth.ToString();
    }

    /// <summary>有效位深：8 位容器恒为 8；16 位容器按显式位深，auto 视为满量程 16；浮点无固定位深。</summary>
    public static int? EffectiveBitDepth(Mat input, int? inputBitDepth)
    {
        if (input.Depth() == MatType.CV_8U) return 8;
        if (input.Depth() == MatType.CV_16U) return inputBitDepth ?? 16;
        return null;
    }

    /// <summary>所有预处理节点共用的输入/输出位深、通道、缩放与转换损失字段。</summary>
    public static (string Key, object? Value)[] DepthFields(
        Mat input,
        Mat output,
        int? inputBitDepth,
        double scale,
        double offset = 0,
        long clippedPixelCount = 0,
        long nonFinitePixelCount = 0,
        bool? conversionApplied = null)
        =>
        [
            ("inputDepth", DepthName(input.Depth())),
            ("outputDepth", DepthName(output.Depth())),
            ("inputChannels", input.Channels()),
            ("outputChannels", output.Channels()),
            ("effectiveBitDepth", EffectiveBitDepth(input, inputBitDepth)),
            ("scale", scale),
            ("offset", offset),
            ("conversionApplied", conversionApplied ?? (input.Depth() != output.Depth() || input.Channels() != output.Channels() || scale != 1d)),
            ("clippedPixelCount", clippedPixelCount),
            ("nonFinitePixelCount", nonFinitePixelCount)
        ];

    /// <summary>
    /// 降位深前的损失统计：16 位按声明位深缩放时超过 255 的样本数，以及浮点输入里的非有限值与越界样本数。
    /// 只在可能发生裁剪的配置下扫描（16 位声明位深 &lt; 16 或浮点输入），满量程/16 位声明不付这份代价。
    /// </summary>
    public static (long Clipped, long NonFinite) ConversionStats(Mat input, int? inputBitDepth, double scale)    {
        if (input.Empty() || scale <= 0) return (0, 0);
        if (input.Depth() == MatType.CV_32F)
        {
            using var copy = input.IsContinuous() ? null : input.Clone();
            var source = copy ?? input;
            source.GetArray(out float[] values);
            long clipped = 0, nonFinite = 0;
            foreach (var value in values)
            {
                if (!float.IsFinite(value)) { nonFinite++; continue; }
                var scaled = value * scale;
                if (scaled is < 0 or > 255) clipped++;
            }
            return (clipped, nonFinite);
        }
        if (input.Depth() == MatType.CV_16U && inputBitDepth is { } bits && bits < 16)
        {
            using var copy = input.IsContinuous() ? null : input.Clone();
            var source = copy ?? input;
            source.GetArray(out ushort[] values);
            var limit = 255d / scale;
            long clipped = 0;
            foreach (var value in values) if (value > limit) clipped++;
            return (clipped, 0);
        }
        return (0, 0);
    }

    /// <summary>§7.2 前后质量对比快照：口径与 image.qualityMetrics 相同（8 位归一化域、P95-P5、Sobel、Laplacian）。</summary>
    public readonly record struct QualitySnapshot(
        double Brightness, double Contrast, double Sharpness, double NoiseSigma, double SaturationRatio);

    /// <summary>
    /// 在 8 位归一化域上取一次质量快照。16 位按满量程 1/257、浮点直接饱和转换；
    /// before/after 使用同一映射，差值仍然可比，诊断里用 qualityDeltaDepthMapping 声明。
    /// </summary>
    public static QualitySnapshot MeasureQuality(Mat source, Mat? mask, CancellationToken cancellationToken)
    {
        var gray8 = PreprocessImageHelpers.ToGray8(source, out _, out var ownedGray, null);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var metrics = PreprocessEnhancementAlgorithms.MeasureQuality(gray8, mask, 254, 1);
            return new QualitySnapshot(metrics.Brightness, metrics.Contrast, metrics.Sharpness,
                metrics.NoiseSigma, metrics.SaturationRatio);
        }
        finally
        {
            ownedGray?.Dispose();
        }
    }

    /// <summary>前后质量差字段；scope 说明统计域是全图还是 ROI 内像素。</summary>
    public static (string Key, object? Value)[] QualityDeltaFields(QualitySnapshot before, QualitySnapshot after, string scope)
        =>
        [
            ("qualityDeltaReported", true),
            ("qualityDeltaScope", scope),
            ("qualityDeltaDepthMapping", "8-bit normalized (UInt16 1/257, float rounded/clamped)"),
            ("beforeBrightness", before.Brightness), ("afterBrightness", after.Brightness),
            ("beforeContrast", before.Contrast), ("afterContrast", after.Contrast),
            ("beforeSharpness", before.Sharpness), ("afterSharpness", after.Sharpness),
            ("beforeNoiseSigma", before.NoiseSigma), ("afterNoiseSigma", after.NoiseSigma),
            ("saturationDelta", after.SaturationRatio - before.SaturationRatio)
        ];

    public static (long Count, Rect Bounds) Roi(Mat? mask, Size canvas)
    {
        if (mask is null || mask.Empty()) return ((long)canvas.Width * canvas.Height, new Rect(0, 0, canvas.Width, canvas.Height));
        var count = Cv2.CountNonZero(mask);
        var bounds = VisionRoiOpenCvExtensions.BoundsOf(mask);
        return (count, bounds);
    }

    public static string NonZeroValues(Mat source)
    {
        if (source.Empty() || source.Channels() != 1) return "[]";
        if (source.Depth() == MatType.CV_8U)
        {
            source.GetArray(out byte[] values);
            return System.Text.Json.JsonSerializer.Serialize(values.Where(value => value != 0).Distinct().OrderBy(value => value).ToArray());
        }
        if (source.Depth() == MatType.CV_16U)
        {
            source.GetArray(out ushort[] values);
            return System.Text.Json.JsonSerializer.Serialize(values.Where(value => value != 0).Distinct().OrderBy(value => value).ToArray());
        }
        return "[]";
    }

    public static bool IsBinary(Mat source)
    {
        if (source.Empty()) return false;
        using var values = new Mat();
        using var equal = new Mat();
        for (var channel = 0; channel < source.Channels(); channel++)
        {
            if (source.Channels() == 1) source.CopyTo(values);
            else Cv2.ExtractChannel(source, values, channel);
            Cv2.MinMaxLoc(values, out double min, out double max);
            if (!double.IsFinite(min) || !double.IsFinite(max) || min < 0) return false;
            if (min == max) continue;
            Cv2.Compare(values, min, equal, CmpTypes.EQ);
            var atMin = Cv2.CountNonZero(equal);
            Cv2.Compare(values, max, equal, CmpTypes.EQ);
            if (atMin + Cv2.CountNonZero(equal) != values.Rows * values.Cols) return false;
        }
        return true;
    }

    public static (long Low, long High, double Ratio) ByteSaturation(Mat mat, byte maximum)
    {
        if (mat.Empty() || mat.Depth() != MatType.CV_8U) return (0, 0, 0);
        using var channel = new Mat();
        using var low = new Mat();
        using var high = new Mat();
        var lowCount = 0;
        var highCount = 0;
        for (var index = 0; index < mat.Channels(); index++)
        {
            // CountNonZero requires a single-channel input; count scalar samples so the
            // numerator and denominator both include every channel of a color image.
            if (mat.Channels() == 1) mat.CopyTo(channel);
            else Cv2.ExtractChannel(mat, channel, index);
            Cv2.Compare(channel, Scalar.All(0), low, CmpTypes.LE);
            Cv2.Compare(channel, Scalar.All(maximum), high, CmpTypes.GE);
            lowCount += Cv2.CountNonZero(low);
            highCount += Cv2.CountNonZero(high);
        }
        var samples = (long)mat.Total() * mat.Channels();
        return (lowCount, highCount, samples == 0 ? 0 : (double)(lowCount + highCount) / samples);
    }

    /// <summary>
    /// Depth-aware saturation/non-finite statistics. 16-bit clipping happens at 0/65535;
    /// float32 outputs are unbounded, so clipping is not defined and only non-finite samples are counted.
    /// </summary>
    public static (long Low, long High, double Ratio, long NonFinite, string Domain) Saturation(Mat mat)
    {
        if (mat.Empty()) return (0, 0, 0, 0, "empty");
        if (mat.Depth() == MatType.CV_8U)
        {
            var (low, high, ratio) = ByteSaturation(mat, 255);
            return (low, high, ratio, 0, "uint8-0..255");
        }
        if (mat.Depth() == MatType.CV_16U)
        {
            using var channel = new Mat();
            using var lowMask = new Mat();
            using var highMask = new Mat();
            long low = 0, high = 0;
            for (var index = 0; index < mat.Channels(); index++)
            {
                if (mat.Channels() == 1) mat.CopyTo(channel);
                else Cv2.ExtractChannel(mat, channel, index);
                Cv2.Compare(channel, Scalar.All(0), lowMask, CmpTypes.LE);
                Cv2.Compare(channel, Scalar.All(65535), highMask, CmpTypes.GE);
                low += Cv2.CountNonZero(lowMask);
                high += Cv2.CountNonZero(highMask);
            }
            var samples = (long)mat.Total() * mat.Channels();
            return (low, high, samples == 0 ? 0 : (double)(low + high) / samples, 0, "uint16-0..65535");
        }
        if (mat.Depth() == MatType.CV_32F || mat.Depth() == MatType.CV_64F)
        {
            using var copy = mat.IsContinuous() ? null : mat.Clone();
            var source = copy ?? mat;
            long nonFinite;
            if (mat.Depth() == MatType.CV_32F)
            {
                source.GetArray(out float[] values);
                nonFinite = values.LongCount(value => !float.IsFinite(value));
            }
            else
            {
                source.GetArray(out double[] values);
                nonFinite = values.LongCount(value => !double.IsFinite(value));
            }
            return (0, 0, 0, nonFinite, mat.Depth() == MatType.CV_32F ? "float32-unbounded" : "float64-unbounded");
        }
        return (0, 0, 0, 0, mat.Depth().ToString());
    }

    public static (double Min, double Max) Range(Mat mat)
    {
        if (mat.Empty()) return (0, 0);
        Cv2.MinMaxLoc(mat, out double min, out double max);
        return (min, max);
    }

    public static int FiniteCount(Mat mat)
    {
        if (mat.Empty()) return 0;
        if (mat.Depth() == MatType.CV_32F)
        {
            using var copy = mat.IsContinuous() ? null : mat.Clone();
            var source = copy ?? mat;
            source.GetArray(out float[] values);
            return values.Count(float.IsFinite);
        }
        if (mat.Depth() == MatType.CV_64F)
        {
            using var copy = mat.IsContinuous() ? null : mat.Clone();
            var source = copy ?? mat;
            source.GetArray(out double[] values);
            return values.Count(double.IsFinite);
        }
        return checked((int)mat.Total() * mat.Channels());
    }
}
