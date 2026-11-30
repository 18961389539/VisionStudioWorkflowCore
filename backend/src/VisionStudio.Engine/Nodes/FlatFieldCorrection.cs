using JLVisionLib;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal static class FlatFieldCorrection
{
    internal static ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = context.Require<VisionImage>("image");
        if (source.Mat.Empty()) throw new InvalidOperationException("Flat-field correction requires a non-empty image.");
        var mode = ResultFileWriter.Choice(node, "referenceMode", "gainOffset", "gainOffset", "gain", "offset");
        var darkPolicy = ResultFileWriter.Choice(node, "darkPolicy", "skip", "skip", "fail");
        var outputType = ResultFileWriter.Choice(node, "outputType", "byte", "byte", "real");
        var low = Number(node, "clipLow", 0, 0, 20); var high = Number(node, "clipHigh", 0, 0, 20);
        var target = Number(node, "targetMean", 0, 0, 65535);
        var minimum = Number(node, "minGain", 1, 0.000001, 65535);
        var maximum = Number(node, "maxGain", 0, 0, 1e6);
        var maxStd = Number(node, "maxCorrectedStd", 0, 0, 65535);
        var maxSaturatedRatio = Number(node, "maxSaturatedRatio", 0, 0, 1);
        var positive = node.GetBool("requirePositiveGain", true);
        var maxClipPixels = node.GetInt("maxClipPixels", 16_000_000);
        if (maxClipPixels is < 10000 or > 500_000_000)
            throw new InvalidOperationException("maxClipPixels must be within 10000..500000000.");
        VisionImage? dark = null, bright = null;
        if (mode != "gain")
        {
            if (context.TryGetValue("dark", out var darkValue)) dark = darkValue.Require<VisionImage>("dark");
            else if (darkPolicy == "fail") throw new InvalidOperationException("This correction mode requires a dark reference or darkPolicy=skip.");
        }
        if (mode != "offset")
        {
            if (!context.TryGetValue("bright", out var brightValue)) throw new InvalidOperationException("Gain correction requires a bright reference.");
            bright = brightValue.Require<VisionImage>("bright");
        }
        foreach (var reference in new[] { dark, bright })
            if (reference is not null) { DefectNodeHelpers.SameSize(source, reference); DefectNodeHelpers.SameGrayDepth(source, reference); }
        using var image = Prepare(source, low, high, token, maxClipPixels);
        using var darkImage = dark is null ? image.ScaleImage(0d, 0d) : Prepare(dark, low, high, token, maxClipPixels);
        using var brightImage = bright is null ? image.ScaleImage(0d, 1d) : Prepare(bright, low, high, token, maxClipPixels);
        using var gain = mode == "offset" ? image.ScaleImage(0d, 1d) : brightImage.SubImage(darkImage, 1d, 0d);
        using var domain = gain.GetDomain();
        var gainStats = DefectNodeHelpers.Statistics(gain, domain);
        var invalidGainCount = 0;
        var invalidGainX = -1;
        var invalidGainY = -1;
        var invalidGainReason = string.Empty;
        if (mode != "offset")
        {
            if (maximum > 0 && maximum <= minimum) throw new InvalidOperationException("maxGain must be 0 or greater than minGain.");
            using var gainMat = JLVisionImages.ToMat(gain); gainMat.GetArray(out float[] pixels);
            for (var index = 0; index < pixels.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var value = pixels[index];
                var reason = !float.IsFinite(value) ? "non-finite"
                    : positive ? value <= minimum ? "non-positive-or-below-minGain" : string.Empty
                    : Math.Abs(value) <= minimum ? "below-minimum-magnitude" : string.Empty;
                if (reason.Length == 0 && maximum > 0 && Math.Abs(value) > maximum) reason = "above-maxGain";
                if (reason.Length == 0) continue;
                invalidGainCount++;
                if (invalidGainX < 0)
                {
                    invalidGainX = index % source.Width;
                    invalidGainY = index / source.Width;
                    invalidGainReason = reason;
                }
            }
            if (invalidGainCount > 0)
                throw new InvalidOperationException($"Flat-field gain protection rejected {invalidGainCount} pixels; first=({invalidGainX},{invalidGainY}) reason={invalidGainReason}.");
        }
        var autoTarget = target == 0;
        if (autoTarget) target = mode == "offset" ? DefectNodeHelpers.Statistics(darkImage, domain).Mean : gainStats.Mean;
        using var signal = image.SubImage(darkImage, 1d, 0d);
        using var corrected = mode == "offset" ? signal.ScaleImage(1, target) : signal.DivImage(gain, target, 0);
        long saturatedPixels = 0;
        double maxClipAmount = 0;
        var pixelCount = (long)source.Width * source.Height;
        if (outputType == "byte")
        {
            using var correctedMat = JLVisionImages.ToMat(corrected);
            correctedMat.GetArray(out float[] correctedPixels);
            var channels = Math.Max(1, correctedMat.Channels());
            for (var index = 0; index < correctedPixels.Length; index += channels)
            {
                token.ThrowIfCancellationRequested();
                var clipped = false;
                for (var channel = 0; channel < channels && index + channel < correctedPixels.Length; channel++)
                {
                    var value = correctedPixels[index + channel];
                    var clip = Math.Max(0d, Math.Max(-value, value - 255d));
                    if (clip <= 0) continue;
                    clipped = true;
                    maxClipAmount = Math.Max(maxClipAmount, clip);
                }
                if (clipped) saturatedPixels++;
            }
        }
        var saturatedRatio = pixelCount == 0 ? 0 : (double)saturatedPixels / pixelCount;
        if (outputType == "byte" && maxSaturatedRatio > 0 && saturatedRatio > maxSaturatedRatio)
            throw new InvalidOperationException(
                $"Flat-field byte output saturates {saturatedPixels} pixels (ratio {saturatedRatio:P2}, max clip {maxClipAmount:0.####}), above maxSaturatedRatio={maxSaturatedRatio}.");
        using var output = corrected.ConvertImageType(outputType);
        var stats = DefectNodeHelpers.Statistics(output, domain);
        if (maxStd > 0 && stats.Deviation > maxStd) throw new InvalidOperationException("Corrected output exceeds maxCorrectedStd.");
        token.ThrowIfCancellationRequested();
        var diagnostics = NodeCompletionGuards.BuildDiagnostics(node.Type, NodeCompletionGuards.DiagnosticsLevel(node), 0, 1,
            ("referenceMode", mode), ("darkSkipped", dark is null), ("clipLow", low), ("clipHigh", high),
            ("clipMethod", low == 0 && high == 0 ? "none" : "histogram-percentile"), ("maxClipPixels", maxClipPixels),
            ("gainMean", gainStats.Mean), ("targetMean", target), ("autoTarget", autoTarget), ("outputType", outputType),
            ("invalidGainCount", invalidGainCount), ("invalidGainX", invalidGainX), ("invalidGainY", invalidGainY),
            ("correctedMean", stats.Mean), ("correctedStd", stats.Deviation),
            ("saturatedPixelCount", saturatedPixels), ("saturatedRatio", saturatedRatio),
            ("maxClipAmount", maxClipAmount), ("maxSaturatedRatio", maxSaturatedRatio));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(JLVisionImages.ToMat(output))), ["gainMean"] = VisionValue.Double(gainStats.Mean),
            ["correctedMean"] = VisionValue.Double(stats.Mean), ["correctedMin"] = VisionValue.Double(stats.Min),
            ["correctedMax"] = VisionValue.Double(stats.Max), ["correctedStd"] = VisionValue.Double(stats.Deviation),
            ["invalidGainCount"] = VisionValue.Integer(invalidGainCount),
            ["invalidGainX"] = VisionValue.Integer(invalidGainX), ["invalidGainY"] = VisionValue.Integer(invalidGainY),
            ["saturatedPixelCount"] = VisionValue.Integer(saturatedPixels),
            ["saturatedRatio"] = VisionValue.Double(saturatedRatio),
            ["maxClipAmount"] = VisionValue.Double(maxClipAmount),
            ["diagnostics"] = VisionValue.String(diagnostics)
        }, new Dictionary<string, object?> { ["referenceMode"] = mode, ["targetMean"] = target, ["outputType"] = outputType,
            ["gainMean"] = gainStats.Mean, ["correctedMean"] = stats.Mean, ["saturatedPixelCount"] = saturatedPixels,
            ["invalidGainCount"] = invalidGainCount, ["invalidGainX"] = invalidGainX, ["invalidGainY"] = invalidGainY,
            ["saturatedRatio"] = saturatedRatio, ["maxClipAmount"] = maxClipAmount,
            ["maxSaturatedRatio"] = maxSaturatedRatio, ["diagnostics"] = diagnostics }));
    }

    private static JlImage Prepare(VisionImage source, double low, double high, CancellationToken token, int maxClipPixels = 0)
    {
        using var gray = DefectNodeHelpers.Gray(source, true);
        using var mat = JLVisionImages.ToMat(gray); mat.GetArray(out float[] pixels);
        if (pixels.Any(value => !float.IsFinite(value))) throw new InvalidOperationException("Correction references require finite pixels.");
        if (low == 0 && high == 0) return gray.CopyImage();
        if (maxClipPixels > 0 && pixels.Length > maxClipPixels)
            throw new InvalidOperationException(
                $"image.flatFieldCorrect stage=clip-pixel-budget: pixelCount={pixels.Length}, maxClipPixels={maxClipPixels}; percentile clipping would allocate a full histogram pass. Disable clipping or raise the budget.");
        // 直方图分位数（O(n) + 固定 256 KiB），不再对整幅图像排序；结果与原排序分位在 1/65536 量程内一致。
        var (lower, upper) = HistogramPercentiles(pixels, low, high, token);
        for (var i = 0; i < pixels.Length; i++) { if ((i & 4095) == 0) token.ThrowIfCancellationRequested(); pixels[i] = (float)Math.Clamp(pixels[i], lower, upper); }
        token.ThrowIfCancellationRequested();
        mat.SetArray(pixels);
        return JLVisionImages.FromMat(mat);
    }

    private static (double Lower, double Upper) HistogramPercentiles(float[] pixels, double low, double high, CancellationToken token)
    {
        var minimum = float.MaxValue; var maximum = float.MinValue;
        for (var i = 0; i < pixels.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var value = pixels[i];
            if (value < minimum) minimum = value;
            if (value > maximum) maximum = value;
        }
        var span = (double)maximum - minimum;
        if (span <= 0) return (minimum, maximum);
        const int binCount = 65536;
        var histogram = new int[binCount];
        var scale = (binCount - 1) / span;
        for (var i = 0; i < pixels.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var bin = (int)((pixels[i] - minimum) * scale);
            histogram[Math.Clamp(bin, 0, binCount - 1)]++;
        }
        token.ThrowIfCancellationRequested();
        double Quantile(double rank)
        {
            long cumulative = 0;
            for (var bin = 0; bin < binCount; bin++)
            {
                var next = cumulative + histogram[bin];
                if (next > rank)
                {
                    var fraction = histogram[bin] == 0 ? 0 : (rank - cumulative) / histogram[bin];
                    return minimum + (bin + fraction) / scale;
                }
                cumulative = next;
            }
            return maximum;
        }
        var lowerRank = (pixels.Length - 1) * low / 100;
        var upperRank = (pixels.Length - 1) * (1 - high / 100);
        return (Quantile(Math.Floor(lowerRank)), Quantile(Math.Ceiling(upperRank)));
    }

    private static double Number(NodeDefinition node, string name, double fallback, double min, double max)
    {
        var value = node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || value < min || value > max) throw new InvalidOperationException($"{name} must be finite and in {min}..{max}.");
        return value;
    }
}
