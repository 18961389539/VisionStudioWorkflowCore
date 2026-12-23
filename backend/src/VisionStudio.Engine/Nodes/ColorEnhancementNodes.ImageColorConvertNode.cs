using System.Diagnostics;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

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
            var useLegacyJl = VisionAlgorithmRuntime.SupportsJLVision
                && sourceMat.Depth() == MatType.CV_8U
                && whitePointRaw == "D65"
                && space is "rgb" or "hsv" or "lab";

            string backendUsed;
            if (useLegacyJl)
            {
                backendUsed = "jlvision";
                PopulateLegacyJlvChannels(source, space, order3, outputs, cancellationToken);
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
                    using var bgr32 = ColorEnhancementNodeAlgorithms.ToNormalizedBgr32(working, order3 == "rgb", inputScale);
                    var mats = ColorEnhancementNodeAlgorithms.ConvertFromNormalizedBgr32(bgr32, space, whitePointRaw, inputColorSpace == "srgb");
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

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void PopulateLegacyJlvChannels(
        VisionImage source,
        string space,
        string order3,
        Dictionary<string, VisionValue> outputs,
        CancellationToken cancellationToken)
    {
        using var channels = ColorChannels.Create(source, space, order3);
        foreach (var (key, value) in new[]
        {
            ("channel1", channels.First),
            ("channel2", channels.Second),
            ("channel3", channels.Third)
        })
        {
            cancellationToken.ThrowIfCancellationRequested();
            outputs[key] = VisionValue.Image(VisionImage.Own(JLVisionImages.ToMat(value)));
        }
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

}
