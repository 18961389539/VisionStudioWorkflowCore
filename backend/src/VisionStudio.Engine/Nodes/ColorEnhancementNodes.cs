using System.Diagnostics;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal sealed class ColorChannels(JlImage first, JlImage second, JlImage third, string names) : IDisposable
{
    public JlImage First { get; } = first;
    public JlImage Second { get; } = second;
    public JlImage Third { get; } = third;
    public string Names { get; } = names;
    public void Dispose() { First.Dispose(); Second.Dispose(); Third.Dispose(); }

    public static void Validate(VisionImage source)
    {
        if (source.Mat.Empty() || source.Mat.Depth() != MatType.CV_8U || source.Mat.Channels() is not (1 or 3 or 4))
            throw new InvalidOperationException("Color and enhancement nodes require a nonempty 8-bit grayscale or BGR(A) image.");
    }

    public static ColorChannels Create(VisionImage source, string space, string channelOrder = "bgr")
    {
        Validate(source);
        space = space.Trim().ToLowerInvariant();
        if (space is not ("rgb" or "hsv" or "lab")) throw new InvalidOperationException("Color space must be rgb, hsv or lab.");
        var order = channelOrder.Trim().ToLowerInvariant();
        if (order is not ("bgr" or "rgb")) throw new InvalidOperationException("Channel order must be bgr or rgb.");
        using var native = JLVisionImages.FromMat(source.Mat);
        using var count = native.CountChannels();
        using var native1 = count.I == 1 ? native.CopyImage() : native.AccessChannel(1);
        using var native2 = count.I == 1 ? native.CopyImage() : native.AccessChannel(2);
        using var native3 = count.I == 1 ? native.CopyImage() : native.AccessChannel(3);
        var redByte = order == "rgb" ? native3 : native1;
        var greenByte = native2;
        var blueByte = order == "rgb" ? native1 : native3;
        using var r = Normalize(redByte); using var g = Normalize(greenByte); using var b = Normalize(blueByte);
        if (space == "rgb") return new(r.CopyImage(), g.CopyImage(), b.CopyImage(), "R(0..1),G(0..1),B(0..1)");
        if (space == "lab")
        {
            // Native CIELAB conversion expects linear RGB. Camera byte buffers are
            // interpreted as sRGB, so decode its piecewise transfer function first.
            using var linearR = DecodeSrgb(r, source.Width, source.Height);
            using var linearG = DecodeSrgb(g, source.Width, source.Height);
            using var linearB = DecodeSrgb(b, source.Width, source.Height);
            var l = linearR.TransFromRgb(linearG, linearB, out var a, out var labB, "cielab");
            return new(l, a, labB, "L*(0..100,D65),a*,b*");
        }
        using var first = r.TransFromRgb(g, b, out var second, out var third, "hsv");
        try
        {
            return new(first.ScaleImage(180 / Math.PI, 0d), second, third, "H(0..360deg),S(0..1),V(0..1)");
        }
        catch { second.Dispose(); third.Dispose(); throw; }
    }

    private static JlImage Normalize(JlImage input)
    {
        using var real = input.ConvertImageType("real");
        return real.ScaleImage(1d / 255, 0d);
    }

    private static JlImage DecodeSrgb(JlImage channel, int width, int height)
    {
        using var low = channel.ScaleImage(1d / 12.92, 0d);
        using var shifted = channel.ScaleImage(1d / 1.055, .055 / 1.055); using var high = shifted.PowImage(2.4);
        using var lowRegion = channel.Threshold(0d, .04045); using var byteMask = lowRegion.RegionToBin(1, 0, width, height);
        using var mask = byteMask.ConvertImageType("real"); using var inverse = mask.ScaleImage(-1d, 1d);
        using var lowPart = low.MultImage(mask, 1d, 0d); using var highPart = high.MultImage(inverse, 1d, 0d);
        return lowPart.AddImage(highPart, 1d, 0d);
    }

    public static JlImage Gray(VisionImage source)
    {
        Validate(source);
        using var native = JLVisionImages.FromMat(source.Mat); using var channels = native.CountChannels();
        return channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray();
    }

    public static int Window(NodeDefinition node, int fallback)
    {
        var size = node.GetInt("windowSize", fallback);
        if (size is < 3 or > 255 || size % 2 == 0) throw new InvalidOperationException("Window size must be an odd integer in 3..255.");
        return size;
    }
}

public sealed class ImageColorConvertNode : IVisionNodeExecutor
{
    public string Type => "image.colorConvert";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var space = node.GetString("space", "hsv").Trim().ToLowerInvariant();
        if (space is not ("rgb" or "bgr" or "hsv" or "hls" or "lab" or "luv" or "yuv" or "gray"))
            throw new InvalidOperationException($"image.colorConvert space '{space}' is unsupported; use rgb, bgr, hsv, hls, lab, luv, yuv or gray.");

        var rawOrder = node.GetString("channelOrder", "bgr").Trim().ToLowerInvariant();
        if (rawOrder is not ("bgr" or "rgb" or "bgra" or "rgba"))
            throw new InvalidOperationException("image.colorConvert channelOrder must be bgr, rgb, bgra or rgba.");

        var whitePointRaw = node.GetString("whitePoint", "D65").Trim().ToUpperInvariant();
        if (whitePointRaw is not ("D65" or "D50"))
            throw new InvalidOperationException("image.colorConvert whitePoint must be D65 or D50.");

        var floatScale = node.GetDouble("floatScale", 0);
        if (!double.IsFinite(floatScale) || floatScale < 0)
            throw new InvalidOperationException("image.colorConvert floatScale must be finite and >= 0.");

        var inputColorSpace = node.GetString("inputColorSpace", "srgb").Trim().ToLowerInvariant();
        if (inputColorSpace is "auto" or "") inputColorSpace = "srgb";
        if (inputColorSpace is not ("srgb" or "linear"))
            throw new InvalidOperationException("image.colorConvert inputColorSpace must be srgb or linear.");
        if (inputColorSpace == "linear" && space is "hsv" or "hls" or "lab" or "luv")
            throw new InvalidOperationException("image.colorConvert HSV/HLS/Lab/Luv conversion requires sRGB input; select rgb/bgr/gray for normalized linear values or encode to sRGB first.");

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedDepths: [MatType.CV_8U, MatType.CV_16U, MatType.CV_32F], AllowRoi: false, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var sourceMat = ctx.SourceMat;

        if ((rawOrder is "bgra" or "rgba") && sourceMat.Channels() != 4)
            throw new InvalidOperationException($"image.colorConvert channelOrder '{rawOrder}' requires a 4-channel image; received {sourceMat.Channels()}.");

        if (sourceMat.Depth() == MatType.CV_32F && ctx.ExplicitInputBitDepth != 32 && floatScale <= 0)
            throw new InvalidOperationException("image.colorConvert float32 input requires explicit inputBitDepth='32f' or positive floatScale so input range is unambiguous.");

        var order3 = rawOrder is "rgb" or "rgba" ? "rgb" : "bgr";
        var (channelNames, colorRangeMode) = DescribeSpace(space, whitePointRaw);
        var outputs = new Dictionary<string, VisionValue>();
        try
        {
            var useLegacyJl = sourceMat.Depth() == MatType.CV_8U
                && whitePointRaw == "D65"
                && space is "rgb" or "hsv" or "lab";

            string backendUsed;
            if (useLegacyJl)
            {
                backendUsed = "jlvision";
                using var channels = ColorChannels.Create(source, space, order3);
                foreach (var (key, value) in new[] { ("channel1", channels.First), ("channel2", channels.Second), ("channel3", channels.Third) })
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    outputs[key] = VisionValue.Image(VisionImage.Own(JLVisionImages.ToMat(value)));
                }
            }
            else
            {
                backendUsed = "opencv";
                var nonFinitePolicy = node.GetString("nonFinitePolicy", "report").Trim().ToLowerInvariant();
                Mat? sanitized = null;
                if (nonFinitePolicy == "zero" && ctx.NonFinitePixelCount > 0)
                    sanitized = PreprocessContract.SanitizeNonFinite(sourceMat, out _);
                try
                {
                    var working = sanitized ?? sourceMat;
                    var inputScale = ResolveNormalizedScale(working.Depth(), ctx.ExplicitInputBitDepth, floatScale);
                    using var bgr32 = ToNormalizedBgr32(working, order3 == "rgb", inputScale);
                    var mats = ConvertFromNormalizedBgr32(bgr32, space, whitePointRaw, inputColorSpace == "srgb");
                    try
                    {
                        for (var i = 0; i < mats.Length; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            outputs[$"channel{i + 1}"] = VisionValue.Image(VisionImage.Own(mats[i]));
                            mats[i] = null!;
                        }
                    }
                    finally
                    {
                        foreach (var m in mats) m?.Dispose();
                    }
                }
                finally
                {
                    sanitized?.Dispose();
                }
            }

            foreach (var key in new[] { "channel1", "channel2", "channel3" })
            {
                if (outputs.TryGetValue(key, out var val) && val.Value is VisionImage chImg)
                {
                    chImg.InheritMetadataFrom(source);
                    var meta = new Dictionary<string, string>(chImg.Metadata, StringComparer.OrdinalIgnoreCase)
                    {
                        ["colorSpace"] = space,
                        ["colorRangeMode"] = colorRangeMode,
                        ["whitePoint"] = whitePointRaw,
                        ["inputChannelOrder"] = rawOrder
                    };
                    chImg.SetMetadata(meta);
                }
            }

            outputs["channelNames"] = VisionValue.String(channelNames);
            outputs["colorSpace"] = VisionValue.String(space);
            outputs["colorRangeMode"] = VisionValue.String(colorRangeMode);
            outputs["whitePoint"] = VisionValue.String(whitePointRaw);

            var diag = CoordinateValidation.Diagnostics(Type,
                ("space", space),
                ("colorSpace", space),
                ("channelOrder", rawOrder),
                ("channelNames", channelNames),
                ("colorRangeMode", colorRangeMode),
                ("whitePoint", whitePointRaw),
                ("inputColorSpace", inputColorSpace),
                ("assumedSrgb", inputColorSpace == "srgb"),
                ("inputDepth", PreprocessP1Diagnostics.DepthName(sourceMat.Depth())),
                ("inputChannels", sourceMat.Channels()),
                ("outputChannelCount", space == "gray" ? 1 : 3),
                ("alphaIgnored", sourceMat.Channels() == 4),
                ("channelOrderIgnoredForGray", sourceMat.Channels() == 1),
                ("transferFunction", space is "lab" or "luv" && inputColorSpace == "srgb"
                    ? $"sRGB EOTF then {whitePointRaw} {space.ToUpperInvariant()}"
                    : "none"));
            outputs["diagnostics"] = VisionValue.String(diag);

            var ch1 = outputs["channel1"].Require<VisionImage>("channel1");
            return ValueTask.FromResult(PreprocessContract.Finish(ctx,
                new NodeExecutorResult(outputs, new Dictionary<string, object?>
                {
                    ["space"] = space,
                    ["colorSpace"] = space,
                    ["channelOrder"] = rawOrder,
                    ["channelNames"] = channelNames,
                    ["colorRangeMode"] = colorRangeMode,
                    ["whitePoint"] = whitePointRaw,
                    ["algorithmBackend"] = backendUsed,
                    ["diagnostics"] = diag
                }),
                outputImage: ch1, outputColorSpace: space, algorithmBackend: backendUsed));
        }
        catch { foreach (var output in outputs.Values) (output.Value as IDisposable)?.Dispose(); throw; }
    }

    private static (string Names, string RangeMode) DescribeSpace(string space, string whitePoint) => space switch
    {
        "rgb" => ("R(0..1),G(0..1),B(0..1)", "Full-range normalized float32 [0..1] per R/G/B channel"),
        "bgr" => ("B(0..1),G(0..1),R(0..1)", "Full-range normalized float32 [0..1] per B/G/R channel"),
        "hsv" => ("H(0..360deg),S(0..1),V(0..1)", "Full-range float32: H in [0..360) deg, S/V in [0..1]"),
        "hls" => ("H(0..360deg),L(0..1),S(0..1)", "Full-range float32: H in [0..360) deg, L/S in [0..1]"),
        "lab" => ($"L*(0..100,{whitePoint}),a*,b*", $"CIELAB {whitePoint} float32: L* in [0..100], a*/b* signed"),
        "luv" => ($"L*(0..100,{whitePoint}),u*,v*", $"CIELUV {whitePoint} float32: L* in [0..100], u*/v* signed"),
        "yuv" => ("Y(0..1),U(-0.436..0.436),V(-0.615..0.615)", "BT.601 full-range float32 YUV"),
        _ => ("Gray(0..1)", "BT.601 full-range normalized float32 grayscale [0..1]")
    };

    private static double ResolveNormalizedScale(MatType depth, int? explicitBits, double floatScale)
    {
        if (depth == MatType.CV_8U) return 1d / 255d;
        if (depth == MatType.CV_16U)
        {
            var maxVal = explicitBits is >= 8 and <= 16 ? (double)((1 << explicitBits.Value) - 1) : 65535d;
            return 1d / maxVal;
        }
        return floatScale > 0 ? floatScale : 1d;
    }

    private static Mat ToNormalizedBgr32(Mat source, bool isRgb, double scale)
    {
        using var scaled = new Mat();
        source.ConvertTo(scaled, MatType.CV_32F, scale, 0);
        var bgr32 = new Mat();
        try
        {
            if (scaled.Channels() == 1)
            {
                Cv2.CvtColor(scaled, bgr32, ColorConversionCodes.GRAY2BGR);
            }
            else if (scaled.Channels() == 4)
            {
                Cv2.CvtColor(scaled, bgr32, isRgb ? ColorConversionCodes.RGBA2BGR : ColorConversionCodes.BGRA2BGR);
            }
            else
            {
                if (isRgb) Cv2.CvtColor(scaled, bgr32, ColorConversionCodes.RGB2BGR);
                else scaled.CopyTo(bgr32);
            }
            return bgr32;
        }
        catch
        {
            bgr32.Dispose();
            throw;
        }
    }

    private static Mat[] ConvertFromNormalizedBgr32(Mat bgr32, string space, string whitePoint, bool isSrgb)
    {
        if (space == "gray")
        {
            var gray = new Mat();
            Cv2.CvtColor(bgr32, gray, ColorConversionCodes.BGR2GRAY);
            return [gray];
        }

        if (space == "bgr")
        {
            Cv2.Split(bgr32, out var bgrCh);
            return bgrCh;
        }

        if (space == "rgb")
        {
            Cv2.Split(bgr32, out var bgrCh);
            return [bgrCh[2], bgrCh[1], bgrCh[0]];
        }

        if (space is "hsv" or "hls")
        {
            using var clamped = new Mat();
            Cv2.Max(bgr32, 0, clamped);
            Cv2.Min(clamped, 1, clamped);
            using var converted = new Mat();
            Cv2.CvtColor(clamped, converted, space == "hsv" ? ColorConversionCodes.BGR2HSV : ColorConversionCodes.BGR2HLS);
            Cv2.Split(converted, out var ch);
            return ch;
        }

        if (space == "yuv")
        {
            using var converted = new Mat();
            Cv2.CvtColor(bgr32, converted, ColorConversionCodes.BGR2YUV);
            Cv2.Split(converted, out var ch);
            return ch;
        }

        if (space == "luv" && whitePoint == "D65")
        {
            using var clamped = new Mat();
            Cv2.Max(bgr32, 0, clamped);
            Cv2.Min(clamped, 1, clamped);
            using var converted = new Mat();
            Cv2.CvtColor(clamped, converted, ColorConversionCodes.BGR2Luv);
            Cv2.Split(converted, out var ch);
            return ch;
        }

        // CIELAB (D65 or D50) / CIELUV (D50) via sRGB EOTF + Bradford adaptation
        return ConvertLabOrLuvManaged(bgr32, space, whitePoint, isSrgb);
    }

    private static Mat[] ConvertLabOrLuvManaged(Mat bgr32, string space, string whitePoint, bool isSrgb)
    {
        using var cont = bgr32.IsContinuous() ? null : bgr32.Clone();
        var src = cont ?? bgr32;
        using var flat = src.Reshape(1);
        flat.GetArray(out float[] bgr);
        var n = bgr.Length / 3;
        var c1 = new float[n];
        var c2 = new float[n];
        var c3 = new float[n];

        // D65 reference white
        const double xn65 = 0.95047, yn65 = 1.00000, zn65 = 1.08883;
        // D50 reference white (ICC)
        const double xn50 = 0.96422, yn50 = 1.00000, zn50 = 0.82521;
        var useD50 = whitePoint == "D50";
        var (xn, yn, zn) = useD50 ? (xn50, yn50, zn50) : (xn65, yn65, zn65);

        static double SrgbToLinear(double v)
        {
            v = Math.Clamp(v, 0d, 1d);
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        static double LabF(double t) => t > 216d / 24389d ? Math.Cbrt(t) : (841d / 108d) * t + 4d / 29d;

        var uPrimeN = 4 * xn / (xn + 15 * yn + 3 * zn);
        var vPrimeN = 9 * yn / (xn + 15 * yn + 3 * zn);

        for (var i = 0; i < n; i++)
        {
            var b = bgr[i * 3];
            var g = bgr[i * 3 + 1];
            var r = bgr[i * 3 + 2];
            var lr = isSrgb ? SrgbToLinear(r) : Math.Clamp(r, 0d, 1d);
            var lg = isSrgb ? SrgbToLinear(g) : Math.Clamp(g, 0d, 1d);
            var lb = isSrgb ? SrgbToLinear(b) : Math.Clamp(b, 0d, 1d);

            // sRGB linear -> XYZ (D65)
            var x = 0.4124564 * lr + 0.3575761 * lg + 0.1804375 * lb;
            var y = 0.2126729 * lr + 0.7151522 * lg + 0.0721750 * lb;
            var z = 0.0193339 * lr + 0.1191920 * lg + 0.9503041 * lb;

            if (useD50)
            {
                // Bradford D65 -> D50 adaptation matrix
                var x50 = 1.0478112 * x + 0.0228866 * y - 0.0501270 * z;
                var y50 = 0.0295424 * x + 0.9904844 * y - 0.0170491 * z;
                var z50 = -0.0092345 * x + 0.0150436 * y + 0.7521316 * z;
                x = x50; y = y50; z = z50;
            }

            if (space == "lab")
            {
                var fx = LabF(x / xn);
                var fy = LabF(y / yn);
                var fz = LabF(z / zn);
                c1[i] = (float)(116 * fy - 16);
                c2[i] = (float)(500 * (fx - fy));
                c3[i] = (float)(200 * (fy - fz));
            }
            else
            {
                var yr = y / yn;
                var lStar = yr > 216d / 24389d ? 116 * Math.Cbrt(yr) - 16 : (24389d / 27d) * yr;
                var denom = x + 15 * y + 3 * z;
                var uPrime = denom > 1e-12 ? 4 * x / denom : 0d;
                var vPrime = denom > 1e-12 ? 9 * y / denom : 0d;
                c1[i] = (float)lStar;
                c2[i] = (float)(13 * lStar * (uPrime - uPrimeN));
                c3[i] = (float)(13 * lStar * (vPrime - vPrimeN));
            }
        }

        var rows = bgr32.Rows;
        var cols = bgr32.Cols;
        var m1 = new Mat(rows, cols, MatType.CV_32FC1);
        var m2 = new Mat(rows, cols, MatType.CV_32FC1);
        var m3 = new Mat(rows, cols, MatType.CV_32FC1);
        m1.SetArray(c1);
        m2.SetArray(c2);
        m3.SetArray(c3);
        return [m1, m2, m3];
    }
}

internal static class RegionFromColorRangeCore
{
    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, string nodeType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(nodeType + " requires a node definition.");
        var emptyPolicy = CoordinateValidation.RequireNonEmpty(node.GetString("emptyPolicy", "empty"), "emptyPolicy").ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail")) throw new InvalidOperationException("region.fromColorRange emptyPolicy must be empty or fail");
        var (source, scoped) = RegionNodeHelpers.Source(context);
        var space = node.GetString("space", "hsv").Trim().ToLowerInvariant();
        var min = new[] { node.GetDouble("min1", 0), node.GetDouble("min2", 0), node.GetDouble("min3", .5) };
        var max = new[] { node.GetDouble("max1", 360), node.GetDouble("max2", 1), node.GetDouble("max3", 1) };
        var lower = space == "lab" ? new[] { 0d, -200, -200 } : new[] { 0d, 0, 0 };
        var upper = space switch { "lab" => new[] { 100d, 200, 200 }, "rgb" => new[] { 1d, 1, 1 }, _ => new[] { 360d, 1, 1 } };
        for (var i = 0; i < 3; i++)
            if (!double.IsFinite(min[i]) || !double.IsFinite(max[i]) || min[i] < lower[i] || max[i] < lower[i] || min[i] > upper[i] || max[i] > upper[i] || min[i] > max[i] && (space != "hsv" || i != 0))
                throw new InvalidOperationException("Color bounds must fit the selected color space and be ordered (HSV hue may wrap).");
        using var channels = ColorChannels.Create(source, space);
        using var domain = DefectNodeHelpers.Domain(channels.First, source.Width, source.Height, scoped, context);
        using var first = channels.First.ReduceDomain(domain);
        using var range1 = min[0] <= max[0] ? first.Threshold(min[0], max[0]) : WrappedHue(first, min[0], max[0]);
        using var range2 = channels.Second.Threshold(min[1], max[1]); using var range3 = channels.Third.Threshold(min[2], max[2]);
        using var both = range1.Intersection(range2); using var selected = both.Intersection(range3);
        var result = RegionNodeHelpers.Result(JLVisionRegions.FromNative(selected, source.Width, source.Height, cancellationToken), cancellationToken);
        var found = result.Outputs.TryGetValue("found", out var foundValue) && foundValue.Value is true;
        if (!found && emptyPolicy == "fail")
        {
            foreach (var output in result.Outputs.Values) (output.Value as IDisposable)?.Dispose();
            throw new InvalidOperationException("region.fromColorRange produced no pixels and emptyPolicy=fail.");
        }
        return (result with { Summary = new Dictionary<string, object?>(result.Summary) { ["space"] = space, ["emptyPolicy"] = emptyPolicy, ["algorithmBackend"] = "jlvision" } });
    }
    private static JlRegion WrappedHue(JlImage image, double min, double max)
    {
        using var high = image.Threshold(min, 360d); using var low = image.Threshold(0d, max);
        return high.Union2(low);
    }
}

public sealed class ColorDifferenceNode : IVisionNodeExecutor
{
    public string Type => "measure.colorDifference";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (source, scoped) = RegionNodeHelpers.Source(context);
        // 度量在参考校验之前确定：失败诊断也要报告实际请求的公式，而不是固定写 CIE76。
        var metricName = CoordinateValidation.RequireNonEmpty(node.GetString("metric", "CIE76"), "metric").Trim().ToUpperInvariant() switch
        {
            "CIE76" => "CIE76",
            "CIEDE2000" => "CIEDE2000",
            _ => throw new InvalidOperationException("measure.colorDifference metric must be CIE76 or CIEDE2000.")
        };
        using var current = ColorChannels.Create(source, "lab");
        var hasReference = context.TryGetValue("reference", out var referenceValue);
        var registrationEvidence = "constant-reference";
        VisionImage? constant = null; ColorChannels? reference = null;
        try
        {
            if (hasReference)
            {
                var image = referenceValue.Require<VisionImage>("reference"); DefectNodeHelpers.SameSize(source, image);
                var registered = node.GetBool("referenceRegistered", false);
                var residual = node.GetDouble("registrationResidualPx", 0);
                var maxResidual = node.GetDouble("maxRegistrationResidualPx", .5);
                if (!double.IsFinite(residual) || residual < 0 || !double.IsFinite(maxResidual) || maxResidual < 0)
                    throw new InvalidOperationException("Color difference registration residual must be finite and non-negative.");
                // 同尺寸不代表已配准：参考图与当前图声明了不同坐标帧时，布尔标记不能覆盖这个冲突。
                var frameMismatch = !string.IsNullOrWhiteSpace(image.CoordinateFrame)
                    && !string.IsNullOrWhiteSpace(source.CoordinateFrame)
                    && !string.Equals(image.CoordinateFrame, source.CoordinateFrame, StringComparison.OrdinalIgnoreCase);
                // 真实变换证据：registrationTransform 是把参考图映射进当前帧的单应。
                // referenceRegistered + 手填残差只是声明，不构成配准证据；声明帧冲突时，
                // 只有帧段一致的变换（reference 帧 -> current 帧）才能消解冲突。
                VisionTransform2D? registrationTransform = null;
                if (context.TryGetValue("registrationTransform", out var transformValue))
                {
                    registrationTransform = transformValue.Require<VisionTransform2D>("registrationTransform");
                    CoordinateValidation.ValidateTransform(registrationTransform, "measure.colorDifference.registrationTransform");
                }
                var sameFrame = !string.IsNullOrWhiteSpace(image.CoordinateFrame)
                    && string.Equals(image.CoordinateFrame, source.CoordinateFrame, StringComparison.OrdinalIgnoreCase);
                var transformBridgesFrames = registrationTransform is not null
                    && (string.IsNullOrWhiteSpace(image.CoordinateFrame)
                        || string.Equals(registrationTransform.SourceFrame, image.CoordinateFrame, StringComparison.OrdinalIgnoreCase))
                    && (string.IsNullOrWhiteSpace(source.CoordinateFrame)
                        || string.Equals(registrationTransform.TargetFrame, source.CoordinateFrame, StringComparison.OrdinalIgnoreCase));
                var transformEvidence = registrationTransform is not null && (!frameMismatch || transformBridgesFrames);
                registrationEvidence = transformEvidence ? "transform-evidence"
                    : frameMismatch ? "frame-mismatch"
                    : sameFrame ? "same-coordinate-frame"
                    : "declared-registration";
                if (frameMismatch && !transformEvidence || registrationEvidence == "declared-registration" || !registered || residual > maxResidual)
                {
                    var reason = frameMismatch && !transformEvidence ? "reference-frame-mismatch"
                        : registrationEvidence == "declared-registration" ? "registration-evidence-required"
                        : !registered ? "reference-not-registered" : "registration-residual-exceeds-tolerance";
                    var failureDiag = CoordinateValidation.Diagnostics(Type, ("found", false), ("reason", reason),
                        ("referenceFrame", image.CoordinateFrame), ("currentFrame", source.CoordinateFrame),
                        ("registrationEvidence", registrationEvidence),
                        ("registrationTransform", registrationTransform is null ? "none" : $"{registrationTransform.SourceFrame}->{registrationTransform.TargetFrame}"),
                        ("registrationResidualPx", residual), ("maxRegistrationResidualPx", maxResidual),
                        ("alignmentValid", false), ("metric", metricName),
                        ("whitePoint", "D65"), ("observer", "CIE 1931 2-degree"),
                        ("referenceSource", "image"));
                    return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
                    {
                        ["found"] = VisionValue.Boolean(false), ["alignmentValid"] = VisionValue.Boolean(false),
                        ["image"] = VisionValue.Image(source.CloneOwned()), ["diagnostics"] = VisionValue.String(failureDiag)
                    }, new Dictionary<string, object?> { ["found"] = false, ["reason"] = reason, ["alignmentValid"] = false,
                        ["referenceFrame"] = image.CoordinateFrame, ["currentFrame"] = source.CoordinateFrame,
                        ["registrationEvidence"] = registrationEvidence,
                        ["registrationResidualPx"] = residual, ["diagnostics"] = failureDiag }));
                }
                if (transformEvidence)
                {
                    // 真实变换路径：用单应把参考图重采样进当前帧，配准不只是声明而是真正执行。
                    using var homography = Mat.WrapPixelData(3, 3, MatType.CV_64FC1, registrationTransform!.Matrix);
                    using var warped = new Mat();
                    Cv2.WarpPerspective(image.Mat, warped, homography, new Size(source.Width, source.Height));
                    using var warpedImage = VisionImage.Borrow(warped);
                    reference = ColorChannels.Create(warpedImage, "lab");
                }
                else reference = ColorChannels.Create(image, "lab");
            }
            else
            {
                var red = node.GetDouble("referenceRed", 255); var green = node.GetDouble("referenceGreen", 255); var blue = node.GetDouble("referenceBlue", 255);
                if (new[] { red, green, blue }.Any(v => !double.IsFinite(v) || v is < 0 or > 255 || v != Math.Truncate(v)))
                    throw new InvalidOperationException("Reference sRGB channels must be integers in 0..255.");
                constant = VisionImage.Own(new Mat(1, 1, MatType.CV_8UC3, new Scalar(blue, green, red)));
                reference = ColorChannels.Create(constant, "lab");
            }
            using var distance = metricName == "CIEDE2000"
                ? Ciede2000Distance(current, reference, source.Width, source.Height, hasReference, cancellationToken)
                : Cie76Distance(current, reference, hasReference);
            using var domain = DefectNodeHelpers.Domain(distance, source.Width, source.Height, scoped, context);
            var differenceRegion = JLVisionRegions.FromNative(domain, source.Width, source.Height, cancellationToken);
            var differenceArea = JLVisionRegions.PixelArea(differenceRegion);

            var threshold = node.GetDouble("deltaEThreshold", 0);
            if (!double.IsFinite(threshold) || threshold is < 0 or > 1000)
                throw new InvalidOperationException("measure.colorDifference deltaEThreshold must be finite within 0..1000 (0 disables the gate).");
            var thresholdEnabled = threshold > 0;
            VisionRegion? defectRegion = null; double defectArea = 0;
            if (thresholdEnabled)
            {
                using var above = distance.Threshold(threshold, 1e9);
                using var clipped = above.Intersection(domain);
                defectRegion = JLVisionRegions.FromNative(clipped, source.Width, source.Height, cancellationToken);
                defectArea = JLVisionRegions.PixelArea(defectRegion);
            }
            // region/area 是下游一直用的“结果区域”：开启阈值后指向超差区域，未开启时保持完整差异区域。
            var selectedRegion = defectRegion ?? differenceRegion;
            var area = thresholdEnabled ? defectArea : differenceArea;
            var found = differenceArea > 0;
            var withinTolerance = thresholdEnabled && defectArea == 0;
            var evaluationState = !thresholdEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";
            var evaluationReason = !found ? "empty-domain" : !thresholdEnabled ? "not-evaluated" : withinTolerance ? "ok" : "above-threshold";

            using var distanceImage = VisionImage.Own(JLVisionImages.ToMat(distance));
            var (p50, p90, p95, p99, overflow, histogramSamples, nonFiniteSamples, overflowSaturated) = Percentiles(distanceImage.Mat, differenceRegion, cancellationToken);

            var outputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(found), ["area"] = VisionValue.Double(area),
                ["alignmentValid"] = VisionValue.Boolean(true), ["region"] = VisionValue.Region(selectedRegion),
                ["differenceRegion"] = VisionValue.Region(differenceRegion), ["differenceArea"] = VisionValue.Double(differenceArea),
                ["thresholdEnabled"] = VisionValue.Boolean(thresholdEnabled), ["deltaEThreshold"] = VisionValue.Double(threshold),
                ["withinTolerance"] = VisionValue.Boolean(withinTolerance), ["evaluationState"] = VisionValue.String(evaluationState),
                ["reason"] = VisionValue.String(evaluationReason),
                ["metric"] = VisionValue.String(metricName),
                ["whitePoint"] = VisionValue.String("D65"), ["observer"] = VisionValue.String("CIE 1931 2-degree"),
                ["srgbConversion"] = VisionValue.String("sRGB EOTF -> linear RGB -> XYZ(D65) -> CIELAB"),
                ["referenceSource"] = VisionValue.String(hasReference ? "image" : "srgb-constant"),
                ["p50DeltaE"] = VisionValue.Double(p50), ["p90DeltaE"] = VisionValue.Double(p90),
                ["p95DeltaE"] = VisionValue.Double(p95), ["p99DeltaE"] = VisionValue.Double(p99)
            };
            if (defectRegion is not null)
            {
                outputs["defectRegion"] = VisionValue.Region(defectRegion);
                outputs["defectArea"] = VisionValue.Double(defectArea);
            }
            var summary = new Dictionary<string, object?>
            {
                ["found"] = found, ["area"] = area, ["differenceArea"] = differenceArea, ["defectArea"] = thresholdEnabled ? defectArea : null,
                ["thresholdEnabled"] = thresholdEnabled, ["deltaEThreshold"] = threshold, ["withinTolerance"] = withinTolerance,
                ["evaluationState"] = evaluationState, ["reason"] = evaluationReason,
                ["metric"] = metricName, ["whitePoint"] = "D65", ["observer"] = "CIE 1931 2-degree",
                ["srgbConversion"] = "sRGB EOTF -> linear RGB -> XYZ(D65) -> CIELAB",
                ["referenceSource"] = hasReference ? "image" : "srgb-constant", ["algorithmBackend"] = "jlvision",
                ["registrationEvidence"] = registrationEvidence
            };
            if (found)
            {
                var stats = DefectNodeHelpers.Statistics(distance, domain);
                outputs["deltaE"] = VisionValue.Double(stats.Mean); outputs["maxDeltaE"] = VisionValue.Double(stats.Max); outputs["stdDev"] = VisionValue.Double(stats.Deviation);
                summary["deltaE"] = stats.Mean; summary["maxDeltaE"] = stats.Max; summary["stdDev"] = stats.Deviation;
                // 全零差异是“参考与当前一致”的明确状态，不是缺测；下游需要能区分 0 差异与空域。
                var allZeroDifference = stats.Max <= 0;
                outputs["allZeroDifference"] = VisionValue.Boolean(allZeroDifference);
                outputs["differenceState"] = VisionValue.String(allZeroDifference ? "zero" : "non-zero");
                summary["allZeroDifference"] = allZeroDifference;
                summary["differenceState"] = allZeroDifference ? "zero" : "non-zero";
            }
            else
            {
                outputs["differenceState"] = VisionValue.String("empty-domain");
                summary["differenceState"] = "empty-domain";
            }
            summary["percentileDefinition"] = "histogram-upper-bin-bound";
            summary["percentileBinWidth"] = 0.25;
            summary["percentileOverflowThreshold"] = 100;
            summary["percentileOverflowSaturatedCount"] = overflowSaturated;
            summary["percentileOverflowDefinition"] = "1.0-resolution bins in [100,300); values >= 300 saturate at 300";
            summary["histogramSampleCount"] = histogramSamples;
            summary["nonFiniteSampleCount"] = nonFiniteSamples;
            summary["differencePixelCount"] = differenceArea;
            summary["histogramCoverageComplete"] = histogramSamples + nonFiniteSamples >= differenceArea;
            outputs["percentileDefinition"] = VisionValue.String("histogram-upper-bin-bound");
            outputs["percentileOverflowSaturatedCount"] = VisionValue.Integer(overflowSaturated);
            outputs["histogramSampleCount"] = VisionValue.Integer((int)Math.Min(int.MaxValue, histogramSamples));
            outputs["nonFiniteSampleCount"] = VisionValue.Integer((int)Math.Min(int.MaxValue, nonFiniteSamples));
            summary["p50DeltaE"] = p50; summary["p90DeltaE"] = p90; summary["p95DeltaE"] = p95; summary["p99DeltaE"] = p99;
            summary["clippedDeltaECount"] = overflow;
            var colorDiag = CoordinateValidation.Diagnostics(Type, ("found", found), ("area", area), ("metric", metricName),
                ("whitePoint", "D65"), ("observer", "CIE 1931 2-degree"),
                ("srgbConversion", "sRGB EOTF -> linear RGB -> XYZ(D65) -> CIELAB"),
                ("referenceSource", hasReference ? "image" : "srgb-constant"), ("registrationEvidence", registrationEvidence), ("alignmentValid", true),
                ("registrationTransformApplied", registrationEvidence == "transform-evidence"),
                ("referenceFrame", hasReference ? referenceValue!.Require<VisionImage>("reference").CoordinateFrame : "constant"),
                ("currentFrame", source.CoordinateFrame),
                ("registrationResidualPx", hasReference ? node.GetDouble("registrationResidualPx", 0) : 0), ("width", source.Width), ("height", source.Height),
                ("differenceArea", differenceArea), ("defectArea", thresholdEnabled ? defectArea : null),
                ("thresholdEnabled", thresholdEnabled), ("deltaEThreshold", threshold), ("withinTolerance", withinTolerance),
                ("evaluationState", evaluationState), ("reason", evaluationReason),
                ("p50DeltaE", p50), ("p95DeltaE", p95), ("p99DeltaE", p99), ("clippedDeltaECount", overflow),
                ("percentileDefinition", "histogram-upper-bin-bound"),
                ("percentileOverflowDefinition", "1.0-resolution bins in [100,300); values >= 300 saturate at 300"),
                ("percentileOverflowSaturatedCount", overflowSaturated), ("histogramSampleCount", histogramSamples),
                ("nonFiniteSampleCount", nonFiniteSamples), ("differencePixelCount", differenceArea),
                ("histogramCoverageComplete", histogramSamples + nonFiniteSamples >= differenceArea),
                ("deltaE", summary.GetValueOrDefault("deltaE")), ("maxDeltaE", summary.GetValueOrDefault("maxDeltaE")),
                ("allZeroDifference", summary.GetValueOrDefault("allZeroDifference")));
            outputs["diagnostics"] = VisionValue.String(colorDiag); summary["diagnostics"] = colorDiag;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                outputs["image"] = VisionValue.Image(distanceImage.CloneOwned());
                outputs["domainImage"] = VisionValue.DomainImage(new VisionDomainImage(distanceImage.CloneOwned(), selectedRegion));
                return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
            }
            catch { foreach (var value in outputs.Values) (value.Value as IDisposable)?.Dispose(); throw; }
        }
        finally { reference?.Dispose(); constant?.Dispose(); }
    }
    /// <summary>在差异区域的像素上建 0.25 ΔE 直方图；>100 的极值单独计数，避免截断后分位数失真。</summary>
    private static (double P50, double P90, double P95, double P99, long Overflow, long Samples, long NonFinite, long OverflowSaturated) Percentiles(Mat mat, VisionRegion region, CancellationToken cancellationToken)
    {
        using var single = new Mat();
        mat.ConvertTo(single, MatType.CV_32F);
        var rows = single.AsRows<float>();
        const double binWidth = 0.25; const int bins = 400;      // [0,100)
        const int overflowBins = 200;                            // [100,300)，1.0 分辨率
        var histogram = new long[bins];
        var overflowHistogram = new long[overflowBins];
        long overflow = 0;
        long overflowSaturated = 0;
        long nonFinite = 0;
        foreach (var component in region.Components)
        {
            foreach (var run in component.Runs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var column = run.StartColumn; column <= run.EndColumn; column++)
                {
                    var value = rows[run.Row][column];
                    if (!float.IsFinite(value)) { nonFinite++; continue; }
                    if (value >= 100)
                    {
                        // >100 的极值不再全部塞进同一个桶：1.0 分辨率保证 p99 不会一律报 100，
                        // 只有 >=300 才退化为饱和计数（单独报，提示分位被下界化）。
                        overflow++;
                        var index = (int)(value - 100);
                        if (index >= overflowBins) { index = overflowBins - 1; overflowSaturated++; }
                        overflowHistogram[index]++;
                    }
                    else histogram[(int)(value / binWidth)]++;
                }
            }
        }
        // 总样本数必须把 [100,300) 的溢出区算进来，否则分位会按偏小的分母计算而整体偏低。
        var total = histogram.Sum() + overflow;
        double At(double fraction)
        {
            if (total == 0) return 0;
            var target = (long)Math.Ceiling(fraction * total);
            long cumulative = 0;
            for (var index = 0; index < bins; index++)
            {
                cumulative += histogram[index];
                // 返回桶上界：样本值落在 [lower, upper)，对外声明的是不低估该分位的上界。
                if (cumulative >= target) return (index + 1) * binWidth;
            }
            for (var index = 0; index < overflowBins; index++)
            {
                cumulative += overflowHistogram[index];
                if (cumulative >= target) return 100 + index + 1;
            }
            return 100 + overflowBins;
        }
        return (At(.5), At(.9), At(.95), At(.99), overflow, total, nonFinite, overflowSaturated);
    }

    /// <summary>CIE76：逐像素 Lab 欧氏距离，保持历史输出、阈值与分位数口径不变。</summary>
    private static JlImage Cie76Distance(ColorChannels current, ColorChannels reference, bool image)
    {
        using var d1 = Difference(current.First, reference.First, image);
        using var d2 = Difference(current.Second, reference.Second, image);
        using var d3 = Difference(current.Third, reference.Third, image);
        using var s1 = d1.MultImage(d1, 1d, 0d); using var s2 = d2.MultImage(d2, 1d, 0d); using var s3 = d3.MultImage(d3, 1d, 0d);
        using var sum12 = s1.AddImage(s2, 1d, 0d); using var sum = sum12.AddImage(s3, 1d, 0d);
        return sum.SqrtImage();
    }

    /// <summary>逐像素 CIEDE2000（kL=kC=kH=1，D65/2°）；常量参考色只读取一次，图像参考逐像素配对。</summary>
    private static JlImage Ciede2000Distance(ColorChannels current, ColorChannels reference, int width, int height, bool hasReference, CancellationToken cancellationToken)
    {
        using var currentL = JLVisionImages.ToMat(current.First);
        using var currentA = JLVisionImages.ToMat(current.Second);
        using var currentB = JLVisionImages.ToMat(current.Third);
        using var referenceL = JLVisionImages.ToMat(reference.First);
        using var referenceA = JLVisionImages.ToMat(reference.Second);
        using var referenceB = JLVisionImages.ToMat(reference.Third);
        var currentLRows = currentL.AsRows<float>();
        var currentARows = currentA.AsRows<float>();
        var currentBRows = currentB.AsRows<float>();
        var referenceLRows = referenceL.AsRows<float>();
        var referenceARows = referenceA.AsRows<float>();
        var referenceBRows = referenceB.AsRows<float>();
        var values = new float[checked(width * height)];
        if (hasReference)
        {
            for (var row = 0; row < height; row++)
            {
                if ((row & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                var currentLRow = currentLRows[row]; var currentARow = currentARows[row]; var currentBRow = currentBRows[row];
                var referenceLRow = referenceLRows[row]; var referenceARow = referenceARows[row]; var referenceBRow = referenceBRows[row];
                for (var column = 0; column < width; column++)
                    values[row * width + column] = (float)Ciede2000(
                        currentLRow[column], currentARow[column], currentBRow[column],
                        referenceLRow[column], referenceARow[column], referenceBRow[column]);
            }
        }
        else
        {
            var referenceLValue = referenceLRows[0][0];
            var referenceAValue = referenceARows[0][0];
            var referenceBValue = referenceBRows[0][0];
            for (var row = 0; row < height; row++)
            {
                if ((row & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                var currentLRow = currentLRows[row]; var currentARow = currentARows[row]; var currentBRow = currentBRows[row];
                for (var column = 0; column < width; column++)
                    values[row * width + column] = (float)Ciede2000(
                        currentLRow[column], currentARow[column], currentBRow[column],
                        referenceLValue, referenceAValue, referenceBValue);
            }
        }
        using var mat = Mat.WrapPixelData(height, width, MatType.CV_32FC1, values);
        return JLVisionImages.FromMat(mat);
    }

    /// <summary>CIEDE2000 色差（kL=kC=kH=1，Sharma 2005 公式口径）。</summary>
    private static double Ciede2000(double l1, double a1, double b1, double l2, double a2, double b2)
    {
        const double pow25To7 = 6103515625d;
        var c1 = Math.Sqrt(a1 * a1 + b1 * b1);
        var c2 = Math.Sqrt(a2 * a2 + b2 * b2);
        var cBar = (c1 + c2) / 2;
        var cBar7 = Pow7(cBar);
        var g = .5 * (1 - Math.Sqrt(cBar7 / (cBar7 + pow25To7)));
        var a1Prime = (1 + g) * a1;
        var a2Prime = (1 + g) * a2;
        var c1Prime = Math.Sqrt(a1Prime * a1Prime + b1 * b1);
        var c2Prime = Math.Sqrt(a2Prime * a2Prime + b2 * b2);
        var h1Prime = HueAngle(b1, a1Prime);
        var h2Prime = HueAngle(b2, a2Prime);
        var deltaLPrime = l2 - l1;
        var deltaCPrime = c2Prime - c1Prime;
        double deltaHPrime;
        if (c1Prime * c2Prime == 0) deltaHPrime = 0;
        else
        {
            var hueDifference = h2Prime - h1Prime;
            if (hueDifference > 180) hueDifference -= 360;
            else if (hueDifference < -180) hueDifference += 360;
            deltaHPrime = 2 * Math.Sqrt(c1Prime * c2Prime) * Math.Sin(hueDifference * Math.PI / 360);
        }
        var lBarPrime = (l1 + l2) / 2;
        var cBarPrime = (c1Prime + c2Prime) / 2;
        double hBarPrime;
        if (c1Prime * c2Prime == 0) hBarPrime = h1Prime + h2Prime;
        else
        {
            var hueSum = h1Prime + h2Prime;
            hBarPrime = Math.Abs(h1Prime - h2Prime) <= 180 ? hueSum / 2 : hueSum < 360 ? (hueSum + 360) / 2 : (hueSum - 360) / 2;
        }
        var hBarRadians = hBarPrime * Math.PI / 180;
        var t = 1 - .17 * Math.Cos(hBarRadians - Math.PI / 6) + .24 * Math.Cos(2 * hBarRadians)
            + .32 * Math.Cos(3 * hBarRadians + Math.PI / 30) - .20 * Math.Cos(4 * hBarRadians - 63 * Math.PI / 180);
        var deltaTheta = 30 * Math.Exp(-Math.Pow((hBarPrime - 275) / 25, 2));
        var cBarPrime7 = Pow7(cBarPrime);
        var rC = 2 * Math.Sqrt(cBarPrime7 / (cBarPrime7 + pow25To7));
        var lOffset = lBarPrime - 50;
        var sL = 1 + .015 * lOffset * lOffset / Math.Sqrt(20 + lOffset * lOffset);
        var sC = 1 + .045 * cBarPrime;
        var sH = 1 + .015 * cBarPrime * t;
        var rT = -Math.Sin(2 * deltaTheta * Math.PI / 180) * rC;
        var lTerm = deltaLPrime / sL;
        var cTerm = deltaCPrime / sC;
        var hTerm = deltaHPrime / sH;
        return Math.Sqrt(lTerm * lTerm + cTerm * cTerm + hTerm * hTerm + rT * cTerm * hTerm);
    }

    private static double HueAngle(double b, double aPrime)
    {
        if (aPrime == 0 && b == 0) return 0;
        var degrees = Math.Atan2(b, aPrime) * 180 / Math.PI;
        return degrees < 0 ? degrees + 360 : degrees;
    }

    private static double Pow7(double value) { var cube = value * value * value; return cube * cube * value; }

    private static JlImage Difference(JlImage current, JlImage reference, bool image)
    {
        if (image) return current.SubImage(reference, 1d, 0d);
        using var pixel = reference.GetGrayval(0, 0);
        return current.ScaleImage(1d, -pixel.D);
    }
}

public sealed class ContrastNormalizeNode : IVisionNodeExecutor
{
    public string Type => "image.contrastNormalize";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedDepths: [MatType.CV_8U, MatType.CV_16U, MatType.CV_32F], AllowRoi: true, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);

        var source = ctx.Source;
        var sourceMat = ctx.SourceMat;

        var tail = node.GetDouble("tailPercent", 0);
        var defaultMax = sourceMat.Depth() == MatType.CV_16U ? 65535d : 255d;
        var low = node.GetDouble("outputMin", 0);
        var high = node.GetDouble("outputMax", defaultMax);
        var isIntOut = sourceMat.Depth() != MatType.CV_32F && ctx.OutputBitDepthSetting != "32f";
        var maxBound = sourceMat.Depth() == MatType.CV_16U || ctx.OutputBitDepthSetting == "16" ? 65535d : 255d;
        if (!double.IsFinite(tail) || tail is < 0 or >= 50
            || !double.IsFinite(low) || !double.IsFinite(high)
            || low > high
            || (isIntOut && (low < 0 || high > maxBound || low != Math.Truncate(low) || high != Math.Truncate(high))))
            throw new InvalidOperationException("Tail percent must satisfy 0 <= tailPercent < 50 and output bounds must be ordered integers within 0..255.");

        var emptyPolicy = CoordinateValidation.RequireNonEmpty(node.GetString("emptyPolicy", "passthrough"), "emptyPolicy").ToLowerInvariant();
        if (emptyPolicy is not ("passthrough" or "fail"))
            throw new InvalidOperationException("image.contrastNormalize emptyPolicy must be passthrough or fail.");

        var method = node.GetString("method", "auto").Trim().ToLowerInvariant();
        if (method is "" or "auto") method = tail > 0 ? "percentile" : "minmax";
        if (method is not ("minmax" or "percentile" or "zscore"))
            throw new InvalidOperationException("image.contrastNormalize method must be auto, minmax, percentile or zscore.");

        var referenceMode = node.GetString("referenceMode", "auto").Trim().ToLowerInvariant();
        if (referenceMode is not ("auto" or "fixed" or "locked"))
            throw new InvalidOperationException("image.contrastNormalize referenceMode must be auto, fixed or locked.");

        var channelMode = node.GetString("channelMode", "gray").Trim().ToLowerInvariant();
        if (channelMode is not ("gray" or "perchannel" or "luminance"))
            throw new InvalidOperationException("image.contrastNormalize channelMode must be gray, perChannel or luminance.");

        var ignoreZeroBackground = node.GetBool("ignoreZeroBackground", false);
        var zscoreSigma = node.GetDouble("zscoreSigma", 3.0);
        if (!double.IsFinite(zscoreSigma) || zscoreSigma is < 0.5 or > 10.0)
            throw new InvalidOperationException("image.contrastNormalize zscoreSigma must be finite in 0.5..10.");

        var lockedMin = node.GetDouble("lockedMin", 0);
        var lockedMax = node.GetDouble("lockedMax", defaultMax);
        var lockedMean = node.GetDouble("lockedMean", defaultMax / 2d);
        var lockedStd = node.GetDouble("lockedStd", 32);
        if (referenceMode is "fixed" or "locked")
        {
            if (method == "zscore")
            {
                if (!double.IsFinite(lockedMean) || !double.IsFinite(lockedStd) || lockedStd <= 0)
                    throw new InvalidOperationException("image.contrastNormalize lockedMean must be finite and lockedStd must be > 0.");
            }
            else
            {
                if (!double.IsFinite(lockedMin) || !double.IsFinite(lockedMax) || lockedMin >= lockedMax)
                    throw new InvalidOperationException("image.contrastNormalize lockedMin and lockedMax must be finite with lockedMin < lockedMax.");
            }
        }

        Mat? combinedMask = null;
        if (context.TryGetValue("mask", out var maskPortVal))
        {
            var inputMask = maskPortVal.Require<VisionImage>("mask").Mat;
            if (inputMask.Empty() || inputMask.Size() != sourceMat.Size() || inputMask.Type() != MatType.CV_8UC1)
                throw new InvalidOperationException(
                    $"image.contrastNormalize mask must be a non-empty CV_8UC1 mask matching {sourceMat.Width}x{sourceMat.Height}.");
            combinedMask = new Mat();
            if (ctx.RoiMask is not null) Cv2.BitwiseAnd(ctx.RoiMask, inputMask, combinedMask);
            else inputMask.CopyTo(combinedMask);
        }

        var started = Stopwatch.StartNew();
        var qualityBefore = ctx.QualityBefore;

        try
        {
            var effectiveMask = combinedMask ?? ctx.RoiMask;
            if (effectiveMask is not null && Cv2.CountNonZero(effectiveMask) <= 0)
                throw new InvalidOperationException("image.contrastNormalize.emptyMask: mask/ROI selects no pixels.");

            var useLegacyJl = sourceMat.Depth() == MatType.CV_8U
                && method is "minmax" or "percentile"
                && referenceMode == "auto"
                && channelMode == "gray"
                && !ignoreZeroBackground
                && effectiveMask is null
                && ctx.OutputBitDepthSetting is "auto" or "8";

            if (useLegacyJl)
            {
                using var gray = ColorChannels.Gray(source);
                using var domain = gray.GetDomain();
                gray.MinMaxGray(domain, tail, out double min, out double max, out double _);
                var rangeCollapsed = max <= min;
                if (rangeCollapsed && emptyPolicy == "fail")
                    throw new InvalidOperationException("image.contrastNormalize found a uniform image (zero contrast) and emptyPolicy=fail.");
                var scaleUsed = rangeCollapsed ? 0d : (high - low) / (max - min);
                var offsetUsed = rangeCollapsed ? low : low - min * scaleUsed;
                using var real = gray.ConvertImageType("real");
                using var stretched = rangeCollapsed ? real.CopyImage() : real.ScaleImage(scaleUsed, offsetUsed);
                using var lo = real.ScaleImage(0d, low);
                using var hi = real.ScaleImage(0d, high);
                using var lower = rangeCollapsed ? (low == high ? lo.CopyImage() : stretched.CopyImage()) : stretched.MaxImage(lo);
                using var clamped = rangeCollapsed ? (low == high ? hi.CopyImage() : lower.CopyImage()) : lower.MinImage(hi);
                using var output = clamped.ConvertImageType("byte");
                cancellationToken.ThrowIfCancellationRequested();
                using var outputMat = JLVisionImages.ToMat(output);
                var saturation = PreprocessP1Diagnostics.ByteSaturation(outputMat, 255);
                var outRange = PreprocessP1Diagnostics.Range(outputMat);
                var dynBefore = Math.Max(0d, max - min);
                var dynAfter = Math.Max(0d, outRange.Max - outRange.Min);
                var dynRatio = dynBefore > 1e-9 ? dynAfter / dynBefore : 1d;
                var clippedCount = saturation.Low + saturation.High;
                var clippedRatio = outputMat.Total() == 0 ? 0d : (double)clippedCount / outputMat.Total();
                var qualityFields = qualityBefore is { } before
                    ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                        PreprocessP1Diagnostics.MeasureQuality(outputMat, null, cancellationToken), "full image")
                    : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
                var diag = PreprocessP1Diagnostics.Diagnostics(Type, "contrastNormalize",
                    [
                        .. PreprocessP1Diagnostics.DepthFields(sourceMat, outputMat, null, 1d),
                        .. qualityFields,
                        ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                        ("method", method), ("referenceMode", referenceMode), ("channelMode", channelMode),
                        ("ignoreZeroBackground", ignoreZeroBackground), ("lockedMode", false),
                        ("inputMin", min), ("inputMax", max), ("rangeCollapsed", rangeCollapsed),
                        ("tailPercent", tail), ("outputMin", low), ("outputMax", high), ("emptyPolicy", emptyPolicy),
                        ("scaleUsed", scaleUsed), ("offsetUsed", offsetUsed),
                        ("dynamicRangeBefore", dynBefore), ("dynamicRangeAfter", dynAfter), ("dynamicRangeRatio", dynRatio),
                        ("clippedPixelCount", clippedCount), ("clippedRatio", clippedRatio),
                        ("zeroContrastStrategy", rangeCollapsed ? (low == high ? "constant-outputMin" : "passthrough") : "linear-stretch"),
                        ("saturatedLowPixels", saturation.Low), ("saturatedHighPixels", saturation.High), ("saturatedRatio", saturation.Ratio)
                    ]);
                var result = DefectNodeHelpers.ImageResult(output, new() { ["inputMin"] = min, ["inputMax"] = max, ["rangeCollapsed"] = max <= min, ["tailPercent"] = tail, ["emptyPolicy"] = emptyPolicy, ["diagnostics"] = diag });
                var outputs = new Dictionary<string, VisionValue>(result.Outputs)
                {
                    ["inputMin"] = VisionValue.Double(min),
                    ["inputMax"] = VisionValue.Double(max),
                    ["scaleUsed"] = VisionValue.Double(scaleUsed),
                    ["offsetUsed"] = VisionValue.Double(offsetUsed),
                    ["saturatedPixelCount"] = VisionValue.Integer(clippedCount),
                    ["clippedRatio"] = VisionValue.Double(clippedRatio),
                    ["dynamicRangeBefore"] = VisionValue.Double(dynBefore),
                    ["dynamicRangeAfter"] = VisionValue.Double(dynAfter),
                    ["dynamicRangeRatio"] = VisionValue.Double(dynRatio),
                    ["diagnostics"] = VisionValue.String(diag)
                };
                var owned = outputs["image"].Require<VisionImage>("image");
                var meanIntensity = JLVisionOperators.Mean(owned.Mat);
                outputs["meanIntensity"] = VisionValue.Double(meanIntensity);
                var summary = new Dictionary<string, object?>(result.Summary)
                {
                    ["meanIntensity"] = meanIntensity,
                    ["method"] = method,
                    ["referenceMode"] = referenceMode,
                    ["clippedRatio"] = clippedRatio,
                    ["dynamicRangeBefore"] = dynBefore,
                    ["dynamicRangeAfter"] = dynAfter,
                    ["dynamicRangeRatio"] = dynRatio
                };
                return ValueTask.FromResult(PreprocessContract.Finish(ctx, result with { Outputs = outputs, Summary = summary },
                    outputImage: owned, outputColorSpace: "gray", algorithmBackend: "jlvision"));
            }

            // Unified multi-depth / multi-channel / zscore / fixed-locked / masked path
            var nonFinitePolicy = node.GetString("nonFinitePolicy", "report").Trim().ToLowerInvariant();
            Mat? sanitized = null;
            if (nonFinitePolicy == "zero" && ctx.NonFinitePixelCount > 0)
                sanitized = PreprocessContract.SanitizeNonFinite(sourceMat, out _);

            try
            {
                var working = sanitized ?? sourceMat;
                var targetDepth = ctx.OutputBitDepthSetting switch
                {
                    "8" => MatType.CV_8U,
                    "16" => MatType.CV_16U,
                    "32f" or "32" => MatType.CV_32F,
                    _ => working.Depth()
                };

                var (outMat, minUsed, maxUsed, scaleUsed, offsetUsed, clippedPixels, totalSamples, dynBefore, dynAfter) =
                    ExecuteManagedNormalize(
                        working, effectiveMask, method, referenceMode, channelMode, ignoreZeroBackground,
                        tail, low, high, emptyPolicy, zscoreSigma, lockedMin, lockedMax, lockedMean, lockedStd, targetDepth);

                var outImg = VisionImage.Own(outMat);
                var validMaskOut = effectiveMask is not null ? VisionImage.Own(effectiveMask.Clone()) : null;
                var dynRatio = dynBefore > 1e-9 ? dynAfter / dynBefore : 1d;
                var clippedRatio = totalSamples == 0 ? 0d : (double)clippedPixels / totalSamples;
                var meanIntensity = MeasureFiniteMean(outMat);
                var saturation = PreprocessP1Diagnostics.Saturation(outMat);
                var outColorSpace = outMat.Channels() switch { 1 => "gray", 4 => "bgra", _ => "srgb" };
                var warnings = referenceMode == "auto" ? new[] { "per-frame-auto-normalization" } : Array.Empty<string>();

                var qualityFields = qualityBefore is { } before
                    ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                        PreprocessP1Diagnostics.MeasureQuality(outMat, effectiveMask, cancellationToken),
                        effectiveMask is null ? "full image" : "ROI/mask pixels")
                    : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };

                var diag = PreprocessP1Diagnostics.Diagnostics(Type, "contrastNormalize",
                    [
                        .. PreprocessP1Diagnostics.DepthFields(sourceMat, outMat, ctx.ExplicitInputBitDepth, 1d),
                        .. qualityFields,
                        ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                        ("method", method), ("referenceMode", referenceMode), ("channelMode", channelMode),
                        ("ignoreZeroBackground", ignoreZeroBackground), ("lockedMode", referenceMode is "fixed" or "locked"),
                        ("inputMin", minUsed), ("inputMax", maxUsed), ("rangeCollapsed", maxUsed <= minUsed),
                        ("tailPercent", tail), ("outputMin", low), ("outputMax", high), ("emptyPolicy", emptyPolicy),
                        ("scaleUsed", scaleUsed), ("offsetUsed", offsetUsed),
                        ("dynamicRangeBefore", dynBefore), ("dynamicRangeAfter", dynAfter), ("dynamicRangeRatio", dynRatio),
                        ("clippedPixelCount", clippedPixels), ("clippedRatio", clippedRatio),
                        ("saturatedLowPixels", saturation.Low), ("saturatedHighPixels", saturation.High), ("saturatedRatio", saturation.Ratio)
                    ]);

                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(outImg),
                    ["inputMin"] = VisionValue.Double(minUsed),
                    ["inputMax"] = VisionValue.Double(maxUsed),
                    ["scaleUsed"] = VisionValue.Double(scaleUsed),
                    ["offsetUsed"] = VisionValue.Double(offsetUsed),
                    ["saturatedPixelCount"] = VisionValue.Integer(clippedPixels),
                    ["clippedRatio"] = VisionValue.Double(clippedRatio),
                    ["dynamicRangeBefore"] = VisionValue.Double(dynBefore),
                    ["dynamicRangeAfter"] = VisionValue.Double(dynAfter),
                    ["dynamicRangeRatio"] = VisionValue.Double(dynRatio),
                    ["meanIntensity"] = VisionValue.Double(meanIntensity),
                    ["warningCount"] = VisionValue.Integer(warnings.Length),
                    ["diagnostics"] = VisionValue.String(diag)
                };
                var summary = new Dictionary<string, object?>
                {
                    ["inputMin"] = minUsed,
                    ["inputMax"] = maxUsed,
                    ["rangeCollapsed"] = maxUsed <= minUsed,
                    ["tailPercent"] = tail,
                    ["emptyPolicy"] = emptyPolicy,
                    ["method"] = method,
                    ["referenceMode"] = referenceMode,
                    ["channelMode"] = channelMode,
                    ["lockedMode"] = referenceMode is "fixed" or "locked",
                    ["clippedRatio"] = clippedRatio,
                    ["dynamicRangeBefore"] = dynBefore,
                    ["dynamicRangeAfter"] = dynAfter,
                    ["dynamicRangeRatio"] = dynRatio,
                    ["meanIntensity"] = meanIntensity,
                    ["warningCount"] = warnings.Length,
                    ["diagnostics"] = diag
                };

                return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(outputs, summary),
                    outputImage: outImg, validMaskImage: validMaskOut, outputColorSpace: outColorSpace, algorithmBackend: "opencv", warnings: warnings));
            }
            finally
            {
                sanitized?.Dispose();
            }
        }
        finally
        {
            combinedMask?.Dispose();
        }
    }

    private static (Mat Output, double MinUsed, double MaxUsed, double ScaleUsed, double OffsetUsed, long ClippedPixels, long TotalSamples, double DynBefore, double DynAfter)
        ExecuteManagedNormalize(
            Mat source, Mat? mask, string method, string referenceMode, string channelMode, bool ignoreZeroBackground,
            double tail, double low, double high, string emptyPolicy, double zscoreSigma,
            double lockedMin, double lockedMax, double lockedMean, double lockedStd, MatType targetDepth)
    {
        Mat? prepared = null;
        Mat working;
        if (channelMode == "gray" && source.Channels() != 1)
        {
            prepared = new Mat();
            Cv2.CvtColor(source, prepared, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            working = prepared;
        }
        else
        {
            working = source;
        }

        try
        {
            if (channelMode == "luminance" && working.Channels() == 3)
            {
                using var norm = new Mat();
                var scaleIn = working.Depth() == MatType.CV_16U ? 1d / 65535d : working.Depth() == MatType.CV_8U ? 1d / 255d : 1d;
                working.ConvertTo(norm, MatType.CV_32FC3, scaleIn);
                using var lab = new Mat();
                Cv2.CvtColor(norm, lab, ColorConversionCodes.BGR2Lab);
                Cv2.Split(lab, out var labCh);
                try
                {
                    var (lOut, minU, maxU, scU, offU, clip, total, dBefore, dAfter) = NormalizeSingleChannel(
                        labCh[0], mask, method, referenceMode, ignoreZeroBackground, tail, 0, 100,
                        emptyPolicy, zscoreSigma, lockedMin, lockedMax, lockedMean, lockedStd, MatType.CV_32F);
                    labCh[0].Dispose();
                    labCh[0] = lOut;
                    using var mergedLab = new Mat();
                    Cv2.Merge(labCh, mergedLab);
                    using var out32 = new Mat();
                    Cv2.CvtColor(mergedLab, out32, ColorConversionCodes.Lab2BGR);
                    var outMat = new Mat();
                    var scaleOut = targetDepth == MatType.CV_16U ? 65535d : targetDepth == MatType.CV_8U ? 255d : 1d;
                    out32.ConvertTo(outMat, targetDepth, scaleOut);
                    return (outMat, minU, maxU, scU, offU, clip, total, dBefore, dAfter);
                }
                finally
                {
                    foreach (var c in labCh) c?.Dispose();
                }
            }

            if (working.Channels() == 1)
                return NormalizeSingleChannel(working, mask, method, referenceMode, ignoreZeroBackground, tail, low, high,
                    emptyPolicy, zscoreSigma, lockedMin, lockedMax, lockedMean, lockedStd, targetDepth);

            Cv2.Split(working, out var chs);
            var outChs = new Mat[chs.Length];
            double sumMin = 0, sumMax = 0, sumScale = 0, sumOff = 0, sumDynBefore = 0, sumDynAfter = 0;
            long totalClipped = 0, totalSamples = 0;
            try
            {
                for (var i = 0; i < chs.Length; i++)
                {
                    var (cOut, minU, maxU, scU, offU, clip, total, dBefore, dAfter) = NormalizeSingleChannel(
                        chs[i], mask, method, referenceMode, ignoreZeroBackground, tail, low, high,
                        emptyPolicy, zscoreSigma, lockedMin, lockedMax, lockedMean, lockedStd, targetDepth);
                    outChs[i] = cOut;
                    sumMin += minU; sumMax += maxU; sumScale += scU; sumOff += offU;
                    sumDynBefore += dBefore; sumDynAfter += dAfter;
                    totalClipped += clip; totalSamples += total;
                }
                var merged = new Mat();
                Cv2.Merge(outChs, merged);
                return (merged, sumMin / chs.Length, sumMax / chs.Length, sumScale / chs.Length, sumOff / chs.Length,
                    totalClipped, totalSamples, sumDynBefore / chs.Length, sumDynAfter / chs.Length);
            }
            finally
            {
                foreach (var c in chs) c.Dispose();
                foreach (var c in outChs) c?.Dispose();
            }
        }
        finally
        {
            prepared?.Dispose();
        }
    }

    private static (Mat Output, double MinUsed, double MaxUsed, double ScaleUsed, double OffsetUsed, long ClippedPixels, long TotalSamples, double DynBefore, double DynAfter)
        NormalizeSingleChannel(
            Mat channel, Mat? mask, string method, string referenceMode, bool ignoreZeroBackground,
            double tail, double low, double high, string emptyPolicy, double zscoreSigma,
            double lockedMin, double lockedMax, double lockedMean, double lockedStd, MatType targetDepth)
    {
        using var f32 = channel.Depth() == MatType.CV_32F ? null : new Mat();
        if (f32 is not null) channel.ConvertTo(f32, MatType.CV_32F);
        var src32 = f32 ?? channel;
        using var cont = src32.IsContinuous() ? null : src32.Clone();
        var scan = cont ?? src32;
        scan.GetArray(out float[] vals);

        byte[]? maskBytes = null;
        if (mask is not null)
        {
            using var mCont = mask.IsContinuous() ? null : mask.Clone();
            (mCont ?? mask).GetArray(out maskBytes);
        }

        var samples = new List<float>(vals.Length);
        double sum = 0;
        for (var i = 0; i < vals.Length; i++)
        {
            if (maskBytes is not null && maskBytes[i] == 0) continue;
            var v = vals[i];
            if (!float.IsFinite(v)) continue;
            if (ignoreZeroBackground && v == 0f) continue;
            samples.Add(v);
            sum += v;
        }

        if (samples.Count == 0)
            throw new InvalidOperationException("image.contrastNormalize.noValidSamples: no valid finite non-background pixels in domain.");

        double minUsed, maxUsed, scaleUsed, offsetUsed, dynBefore;
        if (method == "zscore")
        {
            double mean, std;
            if (referenceMode is "fixed" or "locked")
            {
                mean = lockedMean;
                std = lockedStd;
            }
            else
            {
                mean = sum / samples.Count;
                double sq = 0;
                foreach (var v in samples) sq += (v - mean) * (v - mean);
                std = Math.Sqrt(sq / samples.Count);
            }
            samples.Sort();
            dynBefore = samples[^1] - samples[0];
            if (std <= 1e-12)
            {
                if (emptyPolicy == "fail")
                    throw new InvalidOperationException("image.contrastNormalize found a uniform image (zero std) and emptyPolicy=fail.");
                minUsed = mean; maxUsed = mean; scaleUsed = 0; offsetUsed = (low + high) * 0.5;
            }
            else
            {
                var targetMean = (low + high) * 0.5;
                var targetStd = (high - low) / (2.0 * zscoreSigma);
                scaleUsed = targetStd / std;
                offsetUsed = targetMean - mean * scaleUsed;
                minUsed = mean - zscoreSigma * std;
                maxUsed = mean + zscoreSigma * std;
            }
        }
        else
        {
            samples.Sort();
            dynBefore = samples[^1] - samples[0];
            if (referenceMode is "fixed" or "locked")
            {
                minUsed = lockedMin;
                maxUsed = lockedMax;
            }
            else if (method == "percentile" && tail > 0)
            {
                var loIdx = Math.Clamp((int)Math.Floor(samples.Count * (tail / 100.0)), 0, samples.Count - 1);
                var hiIdx = Math.Clamp((int)Math.Ceiling(samples.Count * (1.0 - tail / 100.0)) - 1, loIdx, samples.Count - 1);
                minUsed = samples[loIdx];
                maxUsed = samples[hiIdx];
            }
            else
            {
                minUsed = samples[0];
                maxUsed = samples[^1];
            }

            if (maxUsed <= minUsed)
            {
                if (emptyPolicy == "fail")
                    throw new InvalidOperationException("image.contrastNormalize found a uniform image (zero contrast) and emptyPolicy=fail.");
                scaleUsed = 0;
                offsetUsed = low;
            }
            else
            {
                scaleUsed = (high - low) / (maxUsed - minUsed);
                offsetUsed = low - minUsed * scaleUsed;
            }
        }

        var outVals = new float[vals.Length];
        long clipped = 0;
        double outMin = double.PositiveInfinity, outMax = double.NegativeInfinity;
        var rangeCollapsed = scaleUsed == 0;
        for (var i = 0; i < vals.Length; i++)
        {
            if (maskBytes is not null && maskBytes[i] == 0)
            {
                outVals[i] = vals[i];
                continue;
            }
            var v = vals[i];
            if (!float.IsFinite(v))
            {
                outVals[i] = 0f;
                clipped++;
                continue;
            }
            double mapped = rangeCollapsed ? (low == high ? low : v) : v * scaleUsed + offsetUsed;
            if (mapped < low) { mapped = low; clipped++; }
            else if (mapped > high) { mapped = high; clipped++; }
            var f = (float)mapped;
            outVals[i] = f;
            if (f < outMin) outMin = f;
            if (f > outMax) outMax = f;
        }
        var dynAfter = double.IsFinite(outMin) && double.IsFinite(outMax) ? Math.Max(0d, outMax - outMin) : 0d;

        using var out32 = new Mat(channel.Rows, channel.Cols, MatType.CV_32FC1);
        out32.SetArray(outVals);
        if (targetDepth == MatType.CV_32F)
            return (out32.Clone(), minUsed, maxUsed, scaleUsed, offsetUsed, clipped, samples.Count, dynBefore, dynAfter);

        var finalMat = new Mat();
        out32.ConvertTo(finalMat, targetDepth);
        return (finalMat, minUsed, maxUsed, scaleUsed, offsetUsed, clipped, samples.Count, dynBefore, dynAfter);
    }

    private static double MeasureFiniteMean(Mat mat)
    {
        if (mat.Depth() != MatType.CV_32F) return Cv2.Mean(mat).Val0;
        using var cont = mat.IsContinuous() ? null : mat.Clone();
        var src = cont ?? mat;
        using var flat = src.Channels() == 1 ? null : src.Reshape(1);
        (flat ?? src).GetArray(out float[] vals);
        double sum = 0; long count = 0;
        foreach (var v in vals) if (float.IsFinite(v)) { sum += v; count++; }
        return count == 0 ? 0 : sum / count;
    }
}

public sealed class IlluminationNormalizeNode : IVisionNodeExecutor
{
    public string Type => "image.illuminationNormalize";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var window = ColorChannels.Window(node, 51);
        var target = node.GetDouble("targetMean", 128);
        var minimum = node.GetDouble("minBackground", 1);
        if (!double.IsFinite(target) || target is < 0 or > 255 || !double.IsFinite(minimum) || minimum is <= 0 or > 255)
            throw new InvalidOperationException("Target gray must be 0..255 and minimum background must be positive and <=255.");

        var operation = node.GetString("operation", "divide").Trim().ToLowerInvariant();
        if (operation is not ("divide" or "subtract"))
            throw new InvalidOperationException("image.illuminationNormalize operation must be divide or subtract.");

        var estimator = node.GetString("backgroundEstimator", "auto").Trim().ToLowerInvariant();
        if (estimator is not ("auto" or "box" or "gaussian" or "morphological"))
            throw new InvalidOperationException("image.illuminationNormalize backgroundEstimator must be auto, box, gaussian or morphological.");

        var referenceMean = node.GetDouble("referenceMean", 0);
        var maxDriftRatio = node.GetDouble("maxDriftRatio", 0.25);
        var overexposureThreshold = node.GetDouble("overexposureWarningThreshold", 0.02);
        if (!double.IsFinite(referenceMean) || referenceMean < 0 || referenceMean > 255)
            throw new InvalidOperationException("image.illuminationNormalize referenceMean must be finite in 0..255.");
        if (!double.IsFinite(maxDriftRatio) || maxDriftRatio <= 0)
            throw new InvalidOperationException("image.illuminationNormalize maxDriftRatio must be finite and > 0.");
        if (!double.IsFinite(overexposureThreshold) || overexposureThreshold < 0 || overexposureThreshold > 1)
            throw new InvalidOperationException("image.illuminationNormalize overexposureWarningThreshold must be finite in 0..1.");

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedDepths: [MatType.CV_8U], AllowRoi: false, DefaultBackend: "jlvision"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var windowPolicy = node.GetString("windowPolicy", "clamp").Trim().ToLowerInvariant();
        if (windowPolicy is not ("clamp" or "error"))
            throw new InvalidOperationException("image.illuminationNormalize windowPolicy must be clamp or error.");
        var borderName = node.GetString("borderMode", "reflect").Trim().ToLowerInvariant();
        var border = borderName switch
        {
            "reflect" => BorderTypes.Reflect,
            "reflect101" => BorderTypes.Reflect101,
            "replicate" => BorderTypes.Replicate,
            "constant" => BorderTypes.Constant,
            "isolated" => BorderTypes.Isolated,
            _ => throw new InvalidOperationException("image.illuminationNormalize borderMode must be reflect, reflect101, replicate, constant or isolated.")
        };
        var requestedWindow = window;
        if (window > source.Mat.Width || window > source.Mat.Height)
        {
            if (windowPolicy == "error")
                throw new InvalidOperationException($"image.illuminationNormalize windowSize={window} exceeds image {source.Mat.Width}x{source.Mat.Height}; reduce it or select clamp.");
            window = Math.Min(requestedWindow, Math.Min(source.Mat.Width, source.Mat.Height) | 1);
            if (window > Math.Min(source.Mat.Width, source.Mat.Height)) window -= 2;
            window = Math.Max(1, window);
        }

        VisionImage? flatFieldImage = context.TryGetValue("flatField", out var ffVal)
            ? ffVal.Require<VisionImage>("flatField")
            : null;
        if (flatFieldImage is not null)
        {
            if (flatFieldImage.Mat.Empty() || flatFieldImage.Mat.Size() != source.Mat.Size())
                throw new InvalidOperationException(
                    $"image.illuminationNormalize flatField must be non-empty and match input size {source.Mat.Width}x{source.Mat.Height}.");
        }
        var effectiveEstimator = flatFieldImage is not null && estimator == "auto"
            ? "flatField"
            : (estimator == "auto" ? "box" : estimator);
        var flatFieldVersion = node.GetString("flatFieldVersion", "").Trim();
        if (flatFieldVersion.Length == 0 && flatFieldImage is not null)
        {
            if (flatFieldImage.Metadata.TryGetValue("flatFieldVersion", out var v1) && !string.IsNullOrWhiteSpace(v1)) flatFieldVersion = v1;
            else if (flatFieldImage.Metadata.TryGetValue("version", out var v2) && !string.IsNullOrWhiteSpace(v2)) flatFieldVersion = v2;
            else if (flatFieldImage.Metadata.TryGetValue("assetVersion", out var v3) && !string.IsNullOrWhiteSpace(v3)) flatFieldVersion = v3;
            else flatFieldVersion = "unversioned";
        }

        using var grayNative = ColorChannels.Gray(source);
        var started = Stopwatch.StartNew();
        var qualityBefore = ctx.QualityBefore;
        using var gray = JLVisionImages.ToMat(grayNative);
        using var gray32 = new Mat();
        gray.ConvertTo(gray32, MatType.CV_32F);

        using var background = EstimateIlluminationBackground(gray32, flatFieldImage, effectiveEstimator, window, border);
        using var floor = new Mat();
        Cv2.Max(background, Scalar.All(minimum), floor);
        using var floorHits = new Mat();
        Cv2.Compare(background, Scalar.All(minimum), floorHits, CmpTypes.LE);
        var floorHitCount = Cv2.CountNonZero(floorHits);

        using var normalized = new Mat();
        if (operation == "subtract")
        {
            using var diff = new Mat();
            Cv2.Subtract(gray32, background, diff);
            Cv2.Add(diff, Scalar.All(target), normalized);
        }
        else
        {
            Cv2.Divide(gray32, floor, normalized, target, 0);
        }

        using var output = new Mat();
        normalized.ConvertTo(output, MatType.CV_8U);
        cancellationToken.ThrowIfCancellationRequested();

        // Measure non-uniformity before & after on low-frequency background
        var nonUniformityBefore = MeasureNonUniformity(background);
        using var output32 = new Mat();
        output.ConvertTo(output32, MatType.CV_32F);
        using var afterBg = new Mat();
        Cv2.BoxFilter(output32, afterBg, MatType.CV_32F, new Size(window, window), new Point(-1, -1), normalize: true, borderType: border);
        var nonUniformityAfter = MeasureNonUniformity(afterBg);

        var (distBeforeJson, beforeMean) = SummarizeDistribution(gray);
        var (distAfterJson, _) = SummarizeDistribution(output);
        var illuminationDrift = referenceMean > 0 ? (beforeMean - referenceMean) / referenceMean : 0d;

        using var outputNative = JLVisionImages.FromMat(output);
        var result = DefectNodeHelpers.ImageResult(outputNative, new()
        {
            ["windowSize"] = window, ["requestedWindowSize"] = requestedWindow,
            ["targetMean"] = target, ["minBackground"] = minimum,
            ["borderMode"] = borderName, ["windowPolicy"] = windowPolicy,
            ["operation"] = operation, ["backgroundEstimator"] = effectiveEstimator,
            ["flatFieldVersion"] = flatFieldVersion
        });
        var outputs = new Dictionary<string, VisionValue>(result.Outputs);
        var summary = new Dictionary<string, object?>(result.Summary);
        var owned = outputs["image"].Require<VisionImage>("image");
        var saturation = PreprocessP1Diagnostics.ByteSaturation(owned.Mat, 255);
        var highOverexposureRatio = owned.Mat.Total() == 0 ? 0d : (double)saturation.High / owned.Mat.Total();

        var warnings = new List<string>();
        if (highOverexposureRatio > overexposureThreshold)
            warnings.Add($"overexposure-detected:{highOverexposureRatio:P2}");
        if (referenceMean > 0 && Math.Abs(illuminationDrift) > maxDriftRatio)
            warnings.Add($"illumination-drift:{illuminationDrift:P2}");

        var qualityFields = qualityBefore is { } before
            ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                PreprocessP1Diagnostics.MeasureQuality(owned.Mat, null, cancellationToken), "full image")
            : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };

        DefectNodeHelpers.AttachByteStats(outputs, summary, owned.Mat, Type,
            [
                ("schemaVersion", PreprocessP1Diagnostics.SchemaVersion),
                ("algorithm", "illuminationNormalize"),
                .. PreprocessP1Diagnostics.DepthFields(source.Mat, owned.Mat, null, 1d),
                .. qualityFields,
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("operation", operation),
                ("backgroundEstimator", effectiveEstimator),
                ("flatFieldApplied", flatFieldImage is not null),
                ("flatFieldVersion", flatFieldVersion),
                ("windowSize", window), ("requestedWindowSize", requestedWindow), ("targetMean", target),
                ("minBackground", minimum), ("borderMode", borderName), ("windowPolicy", windowPolicy),
                ("nonUniformityBefore", nonUniformityBefore),
                ("nonUniformityAfter", nonUniformityAfter),
                ("illuminationDrift", illuminationDrift),
                ("referenceMean", referenceMean),
                ("overexposedRatio", highOverexposureRatio),
                ("overexposureWarningThreshold", overexposureThreshold),
                ("distributionBefore", distBeforeJson),
                ("distributionAfter", distAfterJson),
                ("floorHitCount", floorHitCount), ("floorHitRatio", floorHitCount / (double)gray.Total()),
                ("clippedLowPixels", saturation.Low), ("clippedHighPixels", saturation.High), ("clippedRatio", saturation.Ratio),
                ("targetMeanZeroSemantics", target == 0 ? "all output pixels are zero" : "division target")
            ]);

        outputs["nonUniformityBefore"] = VisionValue.Double(nonUniformityBefore);
        outputs["nonUniformityAfter"] = VisionValue.Double(nonUniformityAfter);
        outputs["illuminationDrift"] = VisionValue.Double(illuminationDrift);
        outputs["flatFieldVersion"] = VisionValue.String(flatFieldVersion);
        outputs["distributionBeforeJson"] = VisionValue.String(distBeforeJson);
        outputs["distributionAfterJson"] = VisionValue.String(distAfterJson);
        outputs["warningCount"] = VisionValue.Integer(warnings.Count);

        summary["nonUniformityBefore"] = nonUniformityBefore;
        summary["nonUniformityAfter"] = nonUniformityAfter;
        summary["illuminationDrift"] = illuminationDrift;
        summary["flatFieldVersion"] = flatFieldVersion;
        summary["warningCount"] = warnings.Count;

        if (!outputs.ContainsKey("diagnostics"))
            throw new InvalidOperationException("image.illuminationNormalize diagnostics missing.");
        return ValueTask.FromResult(PreprocessContract.Finish(ctx, result with { Outputs = outputs, Summary = summary },
            outputImage: owned, outputColorSpace: "gray", algorithmBackend: "jlvision", warnings: warnings));
    }

    private static Mat EstimateIlluminationBackground(Mat gray32, VisionImage? flatFieldImage, string estimator, int window, BorderTypes border)
    {
        if (flatFieldImage is not null && estimator == "flatField")
        {
            var ffMat = flatFieldImage.Mat;
            using var ffGray = ffMat.Channels() == 1 ? null : new Mat();
            var src = ffMat;
            if (ffGray is not null)
            {
                Cv2.CvtColor(ffMat, ffGray, ffMat.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
                src = ffGray;
            }
            var bg = new Mat();
            src.ConvertTo(bg, MatType.CV_32F);
            return bg;
        }

        var result = new Mat();
        if (estimator == "gaussian")
        {
            Cv2.GaussianBlur(gray32, result, new Size(window, window), 0, 0, border);
        }
        else if (estimator == "morphological")
        {
            using var element = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(window, window));
            Cv2.MorphologyEx(gray32, result, MorphTypes.Open, element, borderType: border);
        }
        else
        {
            Cv2.BoxFilter(gray32, result, MatType.CV_32F, new Size(window, window), new Point(-1, -1), normalize: true, borderType: border);
        }
        return result;
    }

    private static double MeasureNonUniformity(Mat bg32)
    {
        Cv2.MeanStdDev(bg32, out var mean, out var std);
        return mean.Val0 > 1e-6 ? std.Val0 / mean.Val0 : 0d;
    }

    private static (string Json, double Mean) SummarizeDistribution(Mat gray8)
    {
        using var cont = gray8.IsContinuous() ? null : gray8.Clone();
        (cont ?? gray8).GetArray(out byte[] vals);
        if (vals.Length == 0) return ("{}", 0d);
        var hist = new int[256];
        double sum = 0;
        foreach (var b in vals) { hist[b]++; sum += b; }
        var mean = sum / vals.Length;
        double sq = 0;
        foreach (var b in vals) sq += (b - mean) * (b - mean);
        var std = Math.Sqrt(sq / vals.Length);

        int Percentile(double p)
        {
            var target = (int)Math.Ceiling(p * vals.Length);
            var cum = 0;
            for (var i = 0; i < 256; i++)
            {
                cum += hist[i];
                if (cum >= target) return i;
            }
            return 255;
        }

        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            min = Array.FindIndex(hist, c => c > 0),
            p05 = Percentile(0.05),
            p25 = Percentile(0.25),
            p50 = Percentile(0.50),
            p75 = Percentile(0.75),
            p95 = Percentile(0.95),
            max = Array.FindLastIndex(hist, c => c > 0),
            mean = Math.Round(mean, 3),
            std = Math.Round(std, 3)
        });
        return (json, mean);
    }
}

public sealed class ImageSharpenNode : IVisionNodeExecutor
{
    public string Type => "image.sharpen";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var window = ColorChannels.Window(node, 5);
        var amount = node.GetDouble("amount", 1);
        if (!double.IsFinite(amount) || amount is < 0 or > 10)
            throw new InvalidOperationException("Sharpen amount must be finite in 0..10.");
        var maxOvershoot = node.GetDouble("maxOvershoot", 0);
        if (!double.IsFinite(maxOvershoot) || maxOvershoot < 0 || maxOvershoot > 255)
            throw new InvalidOperationException("Sharpen maxOvershoot must be finite in 0..255 (0 disables the cap).");

        var method = node.GetString("method", "unsharp").Trim().ToLowerInvariant();
        if (method is not ("unsharp" or "laplacian" or "highboost"))
            throw new InvalidOperationException("image.sharpen method must be unsharp, laplacian or highBoost.");
        var threshold = node.GetDouble("threshold", 0);
        if (!double.IsFinite(threshold) || threshold is < 0 or > 255)
            throw new InvalidOperationException("image.sharpen threshold must be finite in 0..255.");
        var edgeProtection = node.GetBool("edgeProtection", false);
        var usageScope = node.GetString("usageScope", "displayOnly").Trim().ToLowerInvariant();
        if (usageScope is not ("displayonly" or "measurement"))
            throw new InvalidOperationException("image.sharpen usageScope must be displayOnly or measurement.");
        var metrologyMaxAmount = node.GetDouble("metrologyMaxAmount", 1.0);
        if (!double.IsFinite(metrologyMaxAmount) || metrologyMaxAmount is < 0 or > 10)
            throw new InvalidOperationException("image.sharpen metrologyMaxAmount must be finite in 0..10.");

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedDepths: [MatType.CV_8U], AllowRoi: false, DefaultBackend: "jlvision"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var started = Stopwatch.StartNew();
        var beforeSnapshot = PreprocessP1Diagnostics.MeasureQuality(source.Mat, null, cancellationToken);
        var qualityBefore = ctx.ReportQualityDelta ? beforeSnapshot : (PreprocessP1Diagnostics.QualitySnapshot?)null;

        using var grayNative = ColorChannels.Gray(source);
        using var gray = JLVisionImages.ToMat(grayNative);
        using var gray32 = new Mat();
        gray.ConvertTo(gray32, MatType.CV_32F);

        using var detail = new Mat();
        if (method == "laplacian")
        {
            using var lap = new Mat();
            Cv2.Laplacian(gray32, lap, MatType.CV_32F, 3, 1, 0, BorderTypes.Reflect);
            // Subtract Laplacian -> positive detail on bright edges, matching unsharp sign convention
            Cv2.Multiply(lap, Scalar.All(-0.25), detail);
        }
        else if (method == "highboost")
        {
            using var lowPass = new Mat();
            Cv2.GaussianBlur(gray32, lowPass, new Size(window, window), 0, 0, BorderTypes.Reflect);
            Cv2.Subtract(gray32, lowPass, detail);
        }
        else
        {
            using var mean = new Mat();
            Cv2.BoxFilter(gray32, mean, MatType.CV_32F, new Size(window, window), new Point(-1, -1), normalize: true, borderType: BorderTypes.Reflect);
            Cv2.Subtract(gray32, mean, detail);
        }

        using var absDetail = new Mat();
        Cv2.Absdiff(detail, Scalar.All(0), absDetail);
        if (threshold > 0)
        {
            using var activeMask = new Mat();
            Cv2.Compare(absDetail, Scalar.All(threshold), activeMask, CmpTypes.GE);
            using var maskedDetail = new Mat(detail.Size(), MatType.CV_32F, Scalar.All(0));
            detail.CopyTo(maskedDetail, activeMask);
            maskedDetail.CopyTo(detail);
            Cv2.Absdiff(detail, Scalar.All(0), absDetail);
        }

        Cv2.MinMaxLoc(absDetail, out double _, out var maxDetail);
        var meanDetail = Cv2.Mean(absDetail).Val0;

        var effectiveAmount = usageScope == "measurement" ? Math.Min(amount, metrologyMaxAmount) : amount;
        var metrologyCapped = usageScope == "measurement" && amount > metrologyMaxAmount;
        var amountUsed = maxOvershoot > 0 && maxDetail > 1e-12 ? Math.Min(effectiveAmount, maxOvershoot / maxDetail) : effectiveAmount;

        using var weighted = new Mat();
        detail.ConvertTo(weighted, MatType.CV_32F, amountUsed, 0);
        using var sharpened = new Mat();
        Cv2.Add(gray32, weighted, sharpened);

        if (edgeProtection)
        {
            using var elem3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            using var localMin = new Mat();
            using var localMax = new Mat();
            Cv2.Erode(gray32, localMin, elem3, borderType: BorderTypes.Reflect);
            Cv2.Dilate(gray32, localMax, elem3, borderType: BorderTypes.Reflect);
            Cv2.Max(sharpened, localMin, sharpened);
            Cv2.Min(sharpened, localMax, sharpened);
        }

        // Measure overshoot & ringing relative to 3x3 local neighborhood before 8-bit clamping
        var (overshootRatio, ringingRatio) = MeasureOvershootAndRinging(gray32, sharpened);

        using var output = new Mat();
        sharpened.ConvertTo(output, MatType.CV_8U);
        cancellationToken.ThrowIfCancellationRequested();

        using var outputNative = JLVisionImages.FromMat(output);
        var result = DefectNodeHelpers.ImageResult(outputNative, new()
        {
            ["windowSize"] = window, ["method"] = method, ["amount"] = amount,
            ["amountUsed"] = amountUsed, ["maxOvershoot"] = maxOvershoot,
            ["threshold"] = threshold, ["edgeProtection"] = edgeProtection,
            ["usageScope"] = usageScope == "measurement" ? "measurement" : "displayOnly"
        });
        var outputs = new Dictionary<string, VisionValue>(result.Outputs);
        var summary = new Dictionary<string, object?>(result.Summary);
        var owned = outputs["image"].Require<VisionImage>("image");
        var saturation = PreprocessP1Diagnostics.ByteSaturation(owned.Mat, 255);
        var colorConverted = source.Mat.Channels() != 1;
        var afterSnapshot = PreprocessP1Diagnostics.MeasureQuality(owned.Mat, null, cancellationToken);
        var noiseAmplification = beforeSnapshot.NoiseSigma > 1e-9
            ? afterSnapshot.NoiseSigma / beforeSnapshot.NoiseSigma
            : (afterSnapshot.NoiseSigma > 1e-9 ? afterSnapshot.NoiseSigma : 1d);

        var warnings = new List<string>();
        if (usageScope == "measurement" && amountUsed > 0)
            warnings.Add(metrologyCapped
                ? $"sharpening-capped-for-measurement:{amount:0.##}->{amountUsed:0.##}"
                : "sharpening-in-measurement-pipeline");
        if (amountUsed > 1 || saturation.Ratio > .01)
            warnings.Add("noise-amplification-risk");

        var qualityFields = qualityBefore is { } before
            ? PreprocessP1Diagnostics.QualityDeltaFields(before, afterSnapshot, "full image")
            : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };

        DefectNodeHelpers.AttachByteStats(outputs, summary, owned.Mat, Type,
            [
                ("schemaVersion", PreprocessP1Diagnostics.SchemaVersion),
                ("algorithm", "sharpen"),
                .. PreprocessP1Diagnostics.DepthFields(source.Mat, owned.Mat, null, 1d),
                .. qualityFields,
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("method", method), ("windowSize", window),
                ("amount", amount), ("amountUsed", amountUsed), ("maxOvershoot", maxOvershoot),
                ("threshold", threshold), ("edgeProtection", edgeProtection),
                ("usageScope", usageScope == "measurement" ? "measurement" : "displayOnly"),
                ("metrologyMaxAmount", metrologyMaxAmount), ("metrologyCapped", metrologyCapped),
                ("overshootRatio", overshootRatio), ("ringingRatio", ringingRatio),
                ("noiseAmplification", noiseAmplification),
                ("maxDetail", maxDetail), ("meanDetail", meanDetail),
                ("clippedLowPixels", saturation.Low), ("clippedHighPixels", saturation.High), ("clippedRatio", saturation.Ratio),
                ("colorConverted", colorConverted),
                ("noiseAmplificationWarning", amountUsed > 1 || saturation.Ratio > .01)
            ]);

        var canonicalScope = usageScope == "measurement" ? "measurement" : "displayOnly";
        outputs["amountUsed"] = VisionValue.Double(amountUsed);
        outputs["overshootRatio"] = VisionValue.Double(overshootRatio);
        outputs["ringingRatio"] = VisionValue.Double(ringingRatio);
        outputs["noiseAmplification"] = VisionValue.Double(noiseAmplification);
        outputs["usageScope"] = VisionValue.String(canonicalScope);
        outputs["colorConverted"] = VisionValue.Boolean(colorConverted);
        outputs["clippedPixelCount"] = VisionValue.Integer(saturation.Low + saturation.High);
        outputs["warningCount"] = VisionValue.Integer(warnings.Count);

        summary["colorConverted"] = colorConverted;
        summary["amountUsed"] = amountUsed;
        summary["overshootRatio"] = overshootRatio;
        summary["ringingRatio"] = ringingRatio;
        summary["noiseAmplification"] = noiseAmplification;
        summary["usageScope"] = canonicalScope;
        summary["warningCount"] = warnings.Count;

        if (!outputs.ContainsKey("diagnostics"))
            throw new InvalidOperationException("image.sharpen diagnostics missing.");
        return ValueTask.FromResult(PreprocessContract.Finish(ctx, result with { Outputs = outputs, Summary = summary },
            outputImage: owned, outputColorSpace: "gray", algorithmBackend: "jlvision", warnings: warnings));
    }

    private static (double OvershootRatio, double RingingRatio) MeasureOvershootAndRinging(Mat gray32, Mat sharpened32)
    {
        using var elem3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var localMin = new Mat();
        using var localMax = new Mat();
        Cv2.Erode(gray32, localMin, elem3, borderType: BorderTypes.Reflect);
        Cv2.Dilate(gray32, localMax, elem3, borderType: BorderTypes.Reflect);

        using var overHi = new Mat();
        using var overLo = new Mat();
        Cv2.Subtract(sharpened32, localMax, overHi);
        Cv2.Subtract(localMin, sharpened32, overLo);
        using var overMax = new Mat();
        Cv2.Max(overHi, overLo, overMax);

        using var overshootMask = new Mat();
        Cv2.Compare(overMax, Scalar.All(1.0), overshootMask, CmpTypes.GT);
        using var ringingMask = new Mat();
        Cv2.Compare(overMax, Scalar.All(5.0), ringingMask, CmpTypes.GT);

        var total = Math.Max(1L, gray32.Total());
        return ((double)Cv2.CountNonZero(overshootMask) / total, (double)Cv2.CountNonZero(ringingMask) / total);
    }
}
