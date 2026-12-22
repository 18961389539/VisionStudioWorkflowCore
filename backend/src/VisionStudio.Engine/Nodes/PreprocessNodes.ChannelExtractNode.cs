using VisionStudio.Algorithms;
using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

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
                PreprocessNodeAlgorithms.ExtractChannel(source, mat, channel, weights,
                    resolvedOrder, channelIndex, blueIdx, greenIdx, redIdx, ctx.ExplicitInputBitDepth);

                var (minIntensity, maxIntensity, meanIntensity) = PreprocessNodeAlgorithms.MeasureFiniteChannelStats(mat);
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

}
