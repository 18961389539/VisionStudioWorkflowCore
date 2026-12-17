using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class WhiteBalanceNode : IVisionNodeExecutor
{
    public string Type => "image.whiteBalance";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        var sourceMat = source.Mat;
        if (sourceMat.Empty()) throw new InvalidOperationException("image.whiteBalance requires a non-empty image.");
        PreprocessP1Diagnostics.RequirePixelBudget(node, Type, sourceMat);
        if (sourceMat.Depth() != MatType.CV_8U || sourceMat.Channels() != 3)
            throw new InvalidOperationException("image.whiteBalance requires an 8-bit 3-channel (BGR) image.");

        var mode = node.GetString("mode", "grayWorld").Trim().ToLowerInvariant();
        if (mode is not ("grayworld" or "whitepatch" or "manual" or "locked"))
            throw new InvalidOperationException($"image.whiteBalance mode '{mode}' is not supported (grayWorld | whitePatch | manual | locked).");
        var percentile = node.GetDouble("percentile", 99);
        if (!double.IsFinite(percentile) || percentile is < 50 or > 100)
            throw new InvalidOperationException("image.whiteBalance percentile must be within 50..100.");
        var preserve = node.GetBool("preserveBrightness", true);
        var roiMode = node.GetString("roiMode", "estimateAndApply").Trim().ToLowerInvariant();
        if (roiMode is not ("estimateandapply" or "estimateonly" or "estimateandapplyfullimage"))
            throw new InvalidOperationException(
                "image.whiteBalance roiMode must be estimateOnly, estimateAndApply (ROI only) or estimateAndApplyFullImage (whole image).");
        var minRoiPixels = node.GetInt("minRoiPixels", 16);
        if (minRoiPixels is < 1 or > 100000000)
            throw new InvalidOperationException("image.whiteBalance minRoiPixels must be within 1..100000000.");
        var darkThreshold = node.GetDouble("darkThreshold", 8);
        if (!double.IsFinite(darkThreshold) || darkThreshold is < 0 or > 254)
            throw new InvalidOperationException("image.whiteBalance darkThreshold must be within 0..254.");
        var saturationThreshold = node.GetDouble("saturationThreshold", 250);
        if (!double.IsFinite(saturationThreshold) || saturationThreshold is < 1 or > 255)
            throw new InvalidOperationException("image.whiteBalance saturationThreshold must be within 1..255.");
        var minValidPixels = node.GetInt("minValidPixels", 64);
        if (minValidPixels is < 1 or > 100000000)
            throw new InvalidOperationException("image.whiteBalance minValidPixels must be within 1..100000000.");
        var minValidRatio = node.GetDouble("minValidRatio", 0.05);
        if (!double.IsFinite(minValidRatio) || minValidRatio is < 0 or > 1)
            throw new InvalidOperationException("image.whiteBalance minValidRatio must be within 0..1.");
        var maxGain = node.GetDouble("maxGain", 4);
        if (!double.IsFinite(maxGain) || maxGain is < 1 or > 20)
            throw new InvalidOperationException("image.whiteBalance maxGain must be within 1..20.");
        var qualityPolicy = node.GetString("qualityPolicy", "report").Trim().ToLowerInvariant();
        if (qualityPolicy is not ("report" or "fail"))
            throw new InvalidOperationException("image.whiteBalance qualityPolicy must be report or fail.");

        var roi = context.TryGetValue("roi", out var roiValue) ? roiValue.Require<VisionRoi>("roi") : node.GetRoi();
        using var mask = roi?.BuildMask(sourceMat.Size(), cancellationToken);
        var roiStats = PreprocessP1Diagnostics.Roi(mask, sourceMat.Size());
        if (roi is not null && roiStats.Count < minRoiPixels)
            throw new InvalidOperationException($"image.whiteBalance ROI has {roiStats.Count} pixels; at least {minRoiPixels} are required for stable gains.");

        var requestedGains = mode switch
        {
            "manual" => new[] { node.GetDouble("manualB", 1), node.GetDouble("manualG", 1), node.GetDouble("manualR", 1) },
            "locked" => new[] { node.GetDouble("lockedB", 1), node.GetDouble("lockedG", 1), node.GetDouble("lockedR", 1) },
            _ => Array.Empty<double>()
        };
        if (requestedGains.Length == 3)
        {
            string[] channelNames = ["B", "G", "R"];
            for (var index = 0; index < 3; index++)
                if (!double.IsFinite(requestedGains[index]) || requestedGains[index] <= 0)
                    throw new InvalidOperationException(
                        $"image.whiteBalance {(mode == "locked" ? "locked" : "manual")} gain {channelNames[index]} must be finite and > 0.");
        }

        var options = new WhiteBalanceOptions(mode, percentile, preserve, requestedGains, roiMode, darkThreshold,
            saturationThreshold, minValidPixels, minValidRatio, maxGain);
        var balanced = WhiteBalanceAlgorithms.Run(sourceMat, mask, options, cancellationToken);
        var violations = balanced.QualityViolations;
        if (violations.Length > 0 && qualityPolicy == "fail")
            throw new InvalidOperationException(
                $"image.whiteBalance.qualityGateFailed: {string.Join("; ", violations)}. " +
                $"mode={mode}, validSamplePixels={balanced.ValidSamplePixels}, validSampleRatio={balanced.ValidSampleRatio:0.####}, " +
                $"inputGainB={balanced.InputGains[0]:0.###}, inputGainG={balanced.InputGains[1]:0.###}, inputGainR={balanced.InputGains[2]:0.###}, " +
                $"appliedGainB={balanced.AppliedGains[0]:0.###}, appliedGainG={balanced.AppliedGains[1]:0.###}, appliedGainR={balanced.AppliedGains[2]:0.###}. " +
                "Widen the reference ROI, adjust darkThreshold/saturationThreshold/maxGain, or set qualityPolicy=report to keep the gains with warnings.");

        var means = balanced.Means;
        var inputGains = balanced.InputGains;
        var gains = balanced.AppliedGains;
        var clipping = balanced.Clipping;
        var autoEstimate = mode is "grayworld" or "whitepatch";
        var preserveApplied = autoEstimate && preserve;
        var qualityPassed = violations.Length == 0;
        var applyScope = roiMode == "estimateonly" ? "none" : roiMode == "estimateandapply" && roi is not null ? "roi" : "wholeImage";
        var sampleScope = roi is not null ? "roi" : "wholeImage";
        Mat? output = balanced.Image;
        try
        {
            var image = VisionImage.Own(output);
            output = null;
            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    mode,
                    sourceMeans = new { b = Math.Round(means[0], 3), g = Math.Round(means[1], 3), r = Math.Round(means[2], 3) },
                    referenceMeans = balanced.ReferenceMeans is { } referenceMeans
                        ? new { b = Math.Round(referenceMeans[0], 3), g = Math.Round(referenceMeans[1], 3), r = Math.Round(referenceMeans[2], 3) }
                        : null,
                    inputGains = new { b = Math.Round(inputGains[0], 4), g = Math.Round(inputGains[1], 4), r = Math.Round(inputGains[2], 4) },
                    gains = new { b = Math.Round(gains[0], 4), g = Math.Round(gains[1], 4), r = Math.Round(gains[2], 4) },
                    preserveBrightness = preserve,
                    preserveApplied,
                    roiMode,
                    sampleScope,
                    applyScope,
                    estimatePixels = balanced.SamplePixels,
                    validSamplePixels = balanced.ValidSamplePixels,
                    validSampleRatio = balanced.ValidSampleRatio,
                    excludedDarkPixels = balanced.ExcludedDarkPixels,
                    excludedSaturatedPixels = balanced.ExcludedSaturatedPixels,
                    qualityPassed,
                    qualityViolations = violations,
                    clipping = new
                    {
                        totalSamples = clipping.TotalSamples,
                        lowRatioBefore = clipping.LowRatioBefore,
                        lowRatioAfter = clipping.LowRatioAfter,
                        highRatioBefore = clipping.HighRatioBefore,
                        highRatioAfter = clipping.HighRatioAfter,
                        highAddedRatio = clipping.HighAddedRatio
                    }
                });
                var diagnostics = PreprocessP1Diagnostics.Diagnostics(Type, "managed",
                    ("mode", mode),
                    ("inputGainB", inputGains[0]), ("inputGainG", inputGains[1]), ("inputGainR", inputGains[2]),
                    ("gainB", gains[0]), ("gainG", gains[1]), ("gainR", gains[2]),
                    ("gainMin", gains.Min()), ("gainMax", gains.Max()),
                    ("gainClampCount", balanced.ClampCount),
                    ("zeroMeanChannels", means.Select((mean, index) => (mean, index)).Where(pair => pair.mean <= 0).Select(pair => pair.index).ToArray()),
                    ("preserveBrightness", preserve), ("preserveApplied", preserveApplied),
                    ("sampleScope", sampleScope), ("applyScope", applyScope),
                    ("roiApplied", roi is not null),
                    ("roiMode", roiMode), ("estimatePixels", balanced.SamplePixels),
                    ("validSamplePixels", balanced.ValidSamplePixels), ("validSampleRatio", balanced.ValidSampleRatio),
                    ("excludedDarkPixels", balanced.ExcludedDarkPixels), ("excludedSaturatedPixels", balanced.ExcludedSaturatedPixels),
                    ("darkThreshold", darkThreshold), ("saturationThreshold", saturationThreshold),
                    ("minValidPixels", minValidPixels), ("minValidRatio", minValidRatio), ("maxGain", maxGain),
                    ("qualityPolicy", qualityPolicy), ("qualityPassed", qualityPassed),
                    ("qualityViolationCount", violations.Length),
                    ("qualityViolations", violations.Length == 0 ? string.Empty : string.Join("; ", violations)),
                    ("roiBounds", $"{roiStats.Bounds.X},{roiStats.Bounds.Y},{roiStats.Bounds.Width},{roiStats.Bounds.Height}"),
                    ("clippedHighPixels", clipping.HighAfter), ("clippedHighRatio", clipping.HighRatioAfter),
                    ("clippedLowPixels", clipping.LowAfter), ("clippedLowRatio", clipping.LowRatioAfter),
                    ("clippedHighPixelsBefore", clipping.HighBefore), ("clippedHighRatioBefore", clipping.HighRatioBefore),
                    ("clippedLowPixelsBefore", clipping.LowBefore), ("clippedLowRatioBefore", clipping.LowRatioBefore),
                    ("clippedHighAddedPixels", clipping.NewlyHigh), ("clippedHighAddedRatio", clipping.HighAddedRatio),
                    ("clippedLowAddedPixels", clipping.NewlyLow),
                    ("clippingScope", "wholeImage, per channel sample (0=low, 255=high)"),
                    ("meansScope", autoEstimate ? "valid reference pixels" : "sample scope"));
                return new NodeExecutorResult(
                    new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(image),
                        ["gainR"] = VisionValue.Double(gains[2]),
                        ["gainG"] = VisionValue.Double(gains[1]),
                        ["gainB"] = VisionValue.Double(gains[0]),
                        ["inputGainR"] = VisionValue.Double(inputGains[2]),
                        ["inputGainG"] = VisionValue.Double(inputGains[1]),
                        ["inputGainB"] = VisionValue.Double(inputGains[0]),
                        ["mode"] = VisionValue.String(mode),
                        ["channelMeansJson"] = VisionValue.String(payload),
                        ["validSamplePixels"] = VisionValue.Integer(balanced.ValidSamplePixels),
                        ["validSampleRatio"] = VisionValue.Double(balanced.ValidSampleRatio),
                        ["qualityPassed"] = VisionValue.Boolean(qualityPassed),
                        ["qualityViolationCount"] = VisionValue.Integer(violations.Length),
                        ["clippedHighRatioBefore"] = VisionValue.Double(clipping.HighRatioBefore),
                        ["clippedHighRatioAfter"] = VisionValue.Double(clipping.HighRatioAfter),
                        ["clippedHighAddedRatio"] = VisionValue.Double(clipping.HighAddedRatio),
                        ["clippedLowRatioBefore"] = VisionValue.Double(clipping.LowRatioBefore),
                        ["clippedLowRatioAfter"] = VisionValue.Double(clipping.LowRatioAfter),
                        ["diagnostics"] = VisionValue.String(diagnostics)
                    },
                    new Dictionary<string, object?>
                    {
                        ["mode"] = mode,
                        ["gainR"] = gains[2], ["gainG"] = gains[1], ["gainB"] = gains[0],
                        ["inputGainR"] = inputGains[2], ["inputGainG"] = inputGains[1], ["inputGainB"] = inputGains[0],
                        ["preserveBrightness"] = preserve, ["preserveApplied"] = preserveApplied,
                        ["roiApplied"] = roi is not null, ["roiMode"] = roiMode,
                        ["sampleScope"] = sampleScope, ["applyScope"] = applyScope,
                        ["estimatePixels"] = balanced.SamplePixels,
                        ["validSamplePixels"] = balanced.ValidSamplePixels, ["validSampleRatio"] = balanced.ValidSampleRatio,
                        ["excludedDarkPixels"] = balanced.ExcludedDarkPixels, ["excludedSaturatedPixels"] = balanced.ExcludedSaturatedPixels,
                        ["qualityPassed"] = qualityPassed, ["qualityViolationCount"] = violations.Length,
                        ["clippedHighRatio"] = clipping.HighRatioAfter, ["clippedLowRatio"] = clipping.LowRatioAfter,
                        ["clippedHighRatioBefore"] = clipping.HighRatioBefore,
                        ["clippedHighRatioAfter"] = clipping.HighRatioAfter,
                        ["clippedHighAddedRatio"] = clipping.HighAddedRatio,
                        ["clippedLowRatioBefore"] = clipping.LowRatioBefore,
                        ["clippedLowRatioAfter"] = clipping.LowRatioAfter,
                        ["clippedHighPixels"] = clipping.HighAfter,
                        ["clippedHighPixelsBefore"] = clipping.HighBefore,
                        ["clippedHighAddedPixels"] = clipping.NewlyHigh,
                        ["clippedLowPixels"] = clipping.LowAfter,
                        ["clippedLowPixelsBefore"] = clipping.LowBefore,
                        ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
                    });
            }, cancellationToken));
        }
        finally
        {
            output?.Dispose();
        }
    }
}

public sealed class QualityMetricsNode : IVisionNodeExecutor
{
    public string Type => "image.qualityMetrics";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        var sourceMat = source.Mat;
        if (sourceMat.Empty()) throw new InvalidOperationException("image.qualityMetrics requires a non-empty image.");
        if (sourceMat.Depth() is not (MatType.CV_8U or MatType.CV_16U or MatType.CV_32F))
            throw new InvalidOperationException("image.qualityMetrics requires 8-bit, 16-bit or float32 input.");
        if (sourceMat.Channels() is not (1 or 3))
            throw new InvalidOperationException($"image.qualityMetrics supports 1 or 3 channel images; received {sourceMat.Channels()}.");

        var saturation = node.GetDouble("saturationThreshold", 254);
        var dark = node.GetDouble("darkThreshold", 1);
        if (!double.IsFinite(saturation) || saturation is < 1 or > 255)
            throw new InvalidOperationException("image.qualityMetrics saturationThreshold must be within 1..255.");
        if (!double.IsFinite(dark) || dark is < 0 or > 254)
            throw new InvalidOperationException("image.qualityMetrics darkThreshold must be within 0..254.");
        // 16 位容器不一定装 16 位有效数据：12/14 位相机的满量程远低于 65535，
        // 固定除以 257 会把正常曝光误判成低对比度。
        var validBits = node.GetInt("validBits", 0);
        if (validBits is < 0 or > 16)
            throw new InvalidOperationException("image.qualityMetrics validBits must be 0 (container bits) or within 1..16.");
        var uint16Alignment = node.GetString("uint16Alignment", "low").Trim().ToLowerInvariant();
        if (uint16Alignment is not ("low" or "high"))
            throw new InvalidOperationException("image.qualityMetrics uint16Alignment must be low or high.");
        if (sourceMat.Depth() != MatType.CV_16U && (validBits != 0 || uint16Alignment != "low"))
            throw new InvalidOperationException("image.qualityMetrics validBits/uint16Alignment only apply to 16-bit input.");

        // 质量门控：0 表示不设限，避免一个“恰好等于 0”的指标被误当成默认上限。
        var minContrast = Gate("minContrast", node.GetDouble("minContrast", 0));
        var maxNoiseSigma = Gate("maxNoiseSigma", node.GetDouble("maxNoiseSigma", 0));
        var maxSaturationRatio = Gate("maxSaturationRatio", node.GetDouble("maxSaturationRatio", 0));
        var maxDarkRatio = Gate("maxDarkRatio", node.GetDouble("maxDarkRatio", 0));
        var minSharpness = Gate("minSharpness", node.GetDouble("minSharpness", 0));
        var qualityPolicy = node.GetString("qualityPolicy", "report").Trim().ToLowerInvariant();
        if (qualityPolicy is not ("report" or "fail"))
            throw new InvalidOperationException("image.qualityMetrics qualityPolicy must be report or fail.");
        PreprocessP1Diagnostics.RequirePixelBudget(node, Type, sourceMat);
        var started = Stopwatch.StartNew();

        var roi = context.TryGetValue("roi", out var roiValue) ? roiValue.Require<VisionRoi>("roi") : node.GetRoi();
        using var roiMask = roi?.BuildMask(sourceMat.Size(), cancellationToken);
        var roiStats = PreprocessP1Diagnostics.Roi(roiMask, sourceMat.Size());
        if (roiStats.Count <= 0)
        {
            var emptyDiag = CoordinateValidation.Diagnostics(Type, ("found", false), ("reason", "emptyRoi"),
                ("roiBounds", $"{roiStats.Bounds.X},{roiStats.Bounds.Y},{roiStats.Bounds.Width},{roiStats.Bounds.Height}"),
                ("pixelCount", 0), ("roiClipped", true));
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["found"] = VisionValue.Boolean(false), ["pixelCount"] = VisionValue.Integer(0),
                    ["invalidPixelCount"] = VisionValue.Integer(0), ["diagnostics"] = VisionValue.String(emptyDiag)
                },
                new Dictionary<string, object?> { ["found"] = false, ["reason"] = "emptyRoi", ["pixelCount"] = 0, ["diagnostics"] = emptyDiag }));
        }

        Mat? prepared = null;
        Mat? finiteMask = null;
        var invalidPixels = 0;
        var invalidPixelsWholeImage = 0;
        var uint16Bits = validBits == 0 ? 16 : validBits;
        double uint16Scale = 1d;
        try
        {
            if (sourceMat.Depth() == MatType.CV_8U)
            {
                prepared = sourceMat;
            }
            else if (sourceMat.Depth() == MatType.CV_16U)
            {
                uint16Scale = uint16Alignment == "high" ? 255d / 65535d : 255d / ((1 << uint16Bits) - 1);
                prepared = new Mat();
                sourceMat.ConvertTo(prepared, MatType.CV_8U, uint16Scale, 0);
            }
            else
            {
                sourceMat.GetArray(out float[] values);
                var bytes = new byte[values.Length];
                var valid = new byte[values.Length];
                var channels = sourceMat.Channels();
                byte[]? roiPixels = null;
                if (roiMask is not null)
                {
                    roiMask.GetArray(out byte[] rawMaskPixels);
                    roiPixels = rawMaskPixels;
                }
                for (var i = 0; i < values.Length; i++)
                {
                    var pixelIndex = i / channels;
                    var insideRoi = roiPixels is null || roiPixels[pixelIndex] != 0;
                    if (!float.IsFinite(values[i]))
                    {
                        invalidPixelsWholeImage++;
                        if (insideRoi) invalidPixels++;
                        continue;
                    }
                    valid[i] = 255;
                    bytes[i] = (byte)Math.Clamp((int)Math.Round(values[i]), 0, 255);
                }
                prepared = new Mat(sourceMat.Rows, sourceMat.Cols, MatType.CV_8UC(sourceMat.Channels()));
                prepared.SetArray(bytes);
                finiteMask = new Mat(sourceMat.Rows, sourceMat.Cols, MatType.CV_8UC1);
                finiteMask.SetArray(valid);
            }

            using var combinedMask = finiteMask is null ? null : CombineMasks(roiMask, finiteMask);
            var effectiveMask = combinedMask ?? roiMask;
            var metrics = PreprocessEnhancementAlgorithms.MeasureQuality(prepared, effectiveMask, saturation, dark);
            var (brightness, contrast, sharpness, noiseSigma, saturationRatio, darkRatio, entropy, pixelCount) = metrics;

            cancellationToken.ThrowIfCancellationRequested();
            var violations = new List<string>();
            if (minContrast > 0 && contrast < minContrast) violations.Add($"contrast {contrast:0.###} < minContrast {minContrast:0.###}");
            if (maxNoiseSigma > 0 && noiseSigma > maxNoiseSigma) violations.Add($"noiseSigma {noiseSigma:0.###} > maxNoiseSigma {maxNoiseSigma:0.###}");
            if (maxSaturationRatio > 0 && saturationRatio > maxSaturationRatio) violations.Add($"saturationRatio {saturationRatio:0.####} > maxSaturationRatio {maxSaturationRatio:0.####}");
            if (maxDarkRatio > 0 && darkRatio > maxDarkRatio) violations.Add($"darkRatio {darkRatio:0.####} > maxDarkRatio {maxDarkRatio:0.####}");
            if (minSharpness > 0 && sharpness < minSharpness) violations.Add($"sharpness {sharpness:0.###} < minSharpness {minSharpness:0.###}");
            var qualityPassed = violations.Count == 0;
            if (!qualityPassed && qualityPolicy == "fail")
                throw new InvalidOperationException(
                    $"image.qualityMetrics.qualityGateFailed: {string.Join("; ", violations)}. " +
                    $"Measured brightness={brightness:0.###}, contrast={contrast:0.###}, sharpness={sharpness:0.###}, noiseSigma={noiseSigma:0.###}, " +
                    $"saturationRatio={saturationRatio:0.####}, darkRatio={darkRatio:0.####}, entropy={entropy:0.###}, pixelCount={pixelCount}. " +
                    "Set qualityPolicy=report to keep the metrics without failing.");

            var gateBits = sourceMat.Depth() == MatType.CV_16U && uint16Alignment == "low" ? (validBits == 0 ? (int?)null : validBits) : null;
            var (clipped, _) = PreprocessP1Diagnostics.ConversionStats(sourceMat, gateBits, uint16Scale);
            var diagnostics = PreprocessP1Diagnostics.Diagnostics(Type, "opencv",
                [
                    .. PreprocessP1Diagnostics.DepthFields(sourceMat, prepared, sourceMat.Depth() == MatType.CV_16U ? uint16Bits : null,
                        uint16Scale, clippedPixelCount: clipped, nonFinitePixelCount: invalidPixelsWholeImage),
                    ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                    ("brightness", brightness), ("contrast", contrast),
                    ("sharpness", sharpness), ("noiseSigma", noiseSigma), ("saturationRatio", saturationRatio),
                    ("darkRatio", darkRatio), ("entropy", entropy), ("pixelCount", pixelCount),
                    ("grayRule", sourceMat.Channels() == 3 ? "BGR->BT.601 gray" : "single channel"),
                    ("inputScaling", sourceMat.Depth() == MatType.CV_16U
                        ? $"UInt16 validBits={uint16Bits} alignment={uint16Alignment} scale={uint16Scale:0.######} to 8-bit"
                        : sourceMat.Depth() == MatType.CV_32F ? "finite float32 rounded/clamped to 0..255" : "none"),
                    ("uint16ValidBits", sourceMat.Depth() == MatType.CV_16U ? uint16Bits : null),
                    ("uint16Alignment", sourceMat.Depth() == MatType.CV_16U ? uint16Alignment : null),
                    ("uint16Scale", sourceMat.Depth() == MatType.CV_16U ? uint16Scale : null),
                    ("invalidPixelCount", invalidPixels), ("invalidPixelCountWholeImage", invalidPixelsWholeImage),
                    ("invalidPixelScope", "invalidPixelCount counts ROI pixels with NaN/Inf; metrics use the same valid ROI denominator"),
                    ("roiClipped", roi is not null && (roiStats.Bounds.X > 0 || roiStats.Bounds.Y > 0 || roiStats.Bounds.Right < sourceMat.Width || roiStats.Bounds.Bottom < sourceMat.Height)),
                    ("roiBounds", $"{roiStats.Bounds.X},{roiStats.Bounds.Y},{roiStats.Bounds.Width},{roiStats.Bounds.Height}"),
                    ("contrastDefinition", "P95-P5"), ("sharpnessDefinition", "mean((SobelX3^2+SobelY3^2))"),
                    ("noiseSigmaDefinition", "mean(abs(Laplacian3))/(sqrt(20)*sqrt(2/pi))"),
                    ("ratioDenominator", "valid ROI pixels after NaN/Inf exclusion"),
                    ("qualityPolicy", qualityPolicy), ("qualityPassed", qualityPassed),
                    ("qualityViolationCount", violations.Count),
                    ("qualityViolations", violations.Count == 0 ? string.Empty : string.Join("; ", violations))
                ]);
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["brightness"] = VisionValue.Double(brightness), ["contrast"] = VisionValue.Double(contrast),
                ["sharpness"] = VisionValue.Double(sharpness), ["noiseSigma"] = VisionValue.Double(noiseSigma),
                ["saturationRatio"] = VisionValue.Double(saturationRatio), ["darkRatio"] = VisionValue.Double(darkRatio),
                ["entropy"] = VisionValue.Double(entropy), ["pixelCount"] = VisionValue.Integer(pixelCount),
                ["invalidPixelCount"] = VisionValue.Integer(invalidPixels),
                ["invalidPixelCountWholeImage"] = VisionValue.Integer(invalidPixelsWholeImage),
                ["qualityPassed"] = VisionValue.Boolean(qualityPassed),
                ["qualityViolationCount"] = VisionValue.Integer(violations.Count),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["brightness"] = brightness, ["contrast"] = contrast, ["sharpness"] = sharpness,
                ["noiseSigma"] = noiseSigma, ["saturationRatio"] = saturationRatio, ["darkRatio"] = darkRatio,
                ["entropy"] = entropy, ["pixelCount"] = pixelCount, ["invalidPixelCount"] = invalidPixels,
                ["invalidPixelCountWholeImage"] = invalidPixelsWholeImage, ["roiApplied"] = roi is not null,
                ["qualityPassed"] = qualityPassed, ["qualityViolationCount"] = violations.Count,
                ["processingTimeMs"] = started.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
            }));
        }
        finally
        {
            if (!ReferenceEquals(prepared, sourceMat)) prepared?.Dispose();
            finiteMask?.Dispose();
        }
    }

    /// <summary>门限参数：0 表示不检查；负数/NaN/Inf 直接失败，而不是静默当成 0。</summary>
    private static double Gate(string name, double value)
    {
        if (!double.IsFinite(value) || value < 0)
            throw new InvalidOperationException($"image.qualityMetrics {name} must be finite and >= 0 (0 disables the check).");
        return value;
    }

    private static Mat CombineMasks(Mat? first, Mat second)
    {
        if (first is null) return second.Clone();
        var combined = new Mat();
        Cv2.BitwiseAnd(first, second, combined);
        return combined;
    }
}

public sealed class DepthScaleNode : IVisionNodeExecutor
{
    public string Type => "image.depthScale";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        var sourceMat = source.Mat;
        if (sourceMat.Empty()) throw new InvalidOperationException("image.depthScale requires a non-empty image.");
        PreprocessP1Diagnostics.RequirePixelBudget(node, Type, sourceMat);
        var sourceBits = sourceMat.Depth() switch
        {
            MatType.CV_8U => 8,
            MatType.CV_16U => 16,
            _ => throw new InvalidOperationException($"image.depthScale supports 8-bit and 16-bit integer images; received depth {sourceMat.Depth()}.")
        };

        var inputBits = node.GetInt("inputBits", 0);
        if (inputBits == 0) inputBits = sourceBits;
        if (inputBits is < 8 or > 16) throw new InvalidOperationException("image.depthScale inputBits must be 0 or within 8..16.");
        if (inputBits > 8 && sourceBits != 16)
            throw new InvalidOperationException($"image.depthScale inputBits={inputBits} requires a 16-bit container; the image is {sourceBits}-bit.");
        var alignment = node.GetString("alignment", "low").Trim().ToLowerInvariant();
        if (alignment is not ("low" or "high"))
            throw new InvalidOperationException("image.depthScale alignment must be low or high.");
        if (alignment == "high" && sourceBits != 16)
            throw new InvalidOperationException("image.depthScale alignment=high requires a 16-bit container.");
        var rightShift = alignment == "high" ? sourceBits - inputBits : 0;
        var effectiveInputMax = ((1 << inputBits) - 1) << rightShift;

        var outputBits = node.GetString("outputBits", "8").Trim();
        var targetBits = outputBits switch
        {
            "8" => 8,
            "16" => 16,
            _ => throw new InvalidOperationException($"image.depthScale outputBits '{outputBits}' is not supported (8 | 16).")
        };
        var scale = node.GetDouble("scale", 0);
        var offset = node.GetDouble("offset", 0);
        if (!double.IsFinite(offset)) throw new InvalidOperationException("image.depthScale offset must be finite.");
        if (!double.IsFinite(scale) || scale < 0) throw new InvalidOperationException("image.depthScale scale must be finite and >= 0 (0=auto).");
        var overflowPolicy = ResultFileWriter.Choice(node, "overflowPolicy", "fail", "fail", "saturate");
        var autoScale = ((1 << targetBits) - 1.0) / ((1 << inputBits) - 1.0);
        if (scale <= 0) scale = autoScale;

        var targetMax = (1 << targetBits) - 1;
        var containerScale = scale / (1 << rightShift);
        var channels = sourceMat.Channels();
        var sampleCount = (long)sourceMat.Width * sourceMat.Height;
        long overflowPixels = 0;
        double maxClipAmount = 0;
        if (sourceBits == 8)
        {
            sourceMat.GetArray(out byte[] values);
            CountOverflow(values, channels, scale, offset, targetMax, rightShift, ref overflowPixels, ref maxClipAmount);
        }
        else
        {
            sourceMat.GetArray(out ushort[] values);
            CountOverflow(values, channels, scale, offset, targetMax, rightShift, ref overflowPixels, ref maxClipAmount);
        }
        var overflowRatio = sampleCount == 0 ? 0 : (double)overflowPixels / sampleCount;
        // 上采样同样可能越界：16 位容器里的 8 位数据乘大 scale，或任意映射配大 offset。
        // 溢出保护必须与位深方向无关，否则只会漏掉“看起来安全”的 8→16。
        if (overflowPolicy == "fail" && overflowPixels > 0)
            throw new InvalidOperationException(
                $"image.depthScale would clip {overflowPixels} pixels (ratio {overflowRatio:P2}, max clip {maxClipAmount:0.####}, {inputBits}->{targetBits} bits); set overflowPolicy=saturate to acknowledge the loss.");

        Mat? output = null;
        try
        {
            output = new Mat();
            sourceMat.ConvertTo(output, targetBits == 8 ? MatType.CV_8U : MatType.CV_16U, containerScale, offset);
            cancellationToken.ThrowIfCancellationRequested();
            var image = VisionImage.Own(output);
            output = null;
            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var diagnostics = CoordinateValidation.Diagnostics(Type, ("inputBits", inputBits),
                    ("outputBits", targetBits), ("containerBits", sourceBits), ("alignment", alignment),
                    ("rightShift", rightShift), ("effectiveInputMax", effectiveInputMax),
                    ("logicalScale", scale), ("scaleUsed", containerScale), ("offsetUsed", offset),
                    ("autoScale", autoScale), ("channels", image.Mat.Channels()),
                    ("overflowPolicy", overflowPolicy), ("overflowPixelCount", overflowPixels),
                    ("overflowRatio", overflowRatio), ("maxClipAmount", maxClipAmount),
                    ("overflowCheck", "all mappings; pixel counted once when any channel clips"),
                    ("downscale", targetBits < inputBits));
                return new NodeExecutorResult(
                    new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(image),
                        ["inputBits"] = VisionValue.Integer(inputBits),
                        ["outputBits"] = VisionValue.Integer(targetBits),
                        ["scaleUsed"] = VisionValue.Double(containerScale),
                        ["offsetUsed"] = VisionValue.Double(offset),
                        ["overflowPolicy"] = VisionValue.String(overflowPolicy),
                        ["overflowPixelCount"] = VisionValue.Integer(overflowPixels),
                        ["overflowRatio"] = VisionValue.Double(overflowRatio),
                        ["maxClipAmount"] = VisionValue.Double(maxClipAmount),
                        ["diagnostics"] = VisionValue.String(diagnostics)
                    },
                    new Dictionary<string, object?>
                    {
                        ["inputBits"] = inputBits, ["outputBits"] = targetBits, ["scaleUsed"] = containerScale,
                        ["offsetUsed"] = offset, ["autoScale"] = autoScale, ["alignment"] = alignment,
                        ["rightShift"] = rightShift, ["effectiveInputMax"] = effectiveInputMax,
                        ["channels"] = image.Mat.Channels(), ["overflowPolicy"] = overflowPolicy,
                        ["overflowPixelCount"] = overflowPixels, ["overflowRatio"] = overflowRatio,
                        ["maxClipAmount"] = maxClipAmount, ["algorithmBackend"] = "opencv",
                        ["diagnostics"] = diagnostics
                    });
            }, cancellationToken));
        }
        finally
        {
            output?.Dispose();
        }
    }
    private static void CountOverflow<T>(T[] values, int channels, double scale, double offset,
        double targetMax, int rightShift, ref long overflowPixels, ref double maxClipAmount) where T : unmanaged
    {
        for (var index = 0; index < values.Length; index += channels)
        {
            var clipped = false;
            for (var channel = 0; channel < channels && index + channel < values.Length; channel++)
            {
                var raw = Convert.ToDouble(values[index + channel]) / (1 << rightShift);
                var mapped = raw * scale + offset;
                var clip = Math.Max(0d, Math.Max(-mapped, mapped - targetMax));
                if (clip <= 0) continue;
                clipped = true;
                maxClipAmount = Math.Max(maxClipAmount, clip);
            }
            if (clipped) overflowPixels++;
        }
    }
}

public sealed class ChannelMixNode : IVisionNodeExecutor
{
    public string Type => "image.channelMix";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        var sourceMat = source.Mat;
        if (sourceMat.Empty()) throw new InvalidOperationException("image.channelMix requires a non-empty image.");
        PreprocessP1Diagnostics.RequirePixelBudget(node, Type, sourceMat);
        if (sourceMat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException("image.channelMix requires an 8-bit image; convert 16-bit sources with image.depthScale first.");
        var channelCount = sourceMat.Channels();
        if (channelCount is < 1 or > 4)
            throw new InvalidOperationException($"image.channelMix supports 1..4 channel images; received {channelCount}.");

        var weights = new[]
        {
            node.GetDouble("weight1", .114), node.GetDouble("weight2", .587),
            node.GetDouble("weight3", .299), node.GetDouble("weight4", 0)
        };
        for (var i = 0; i < channelCount; i++)
        {
            if (!double.IsFinite(weights[i])) throw new InvalidOperationException($"image.channelMix weight{i + 1} must be finite.");
            // OpenCV 走 CV_32F 卷积核：有限 double 超出 float 范围会静默变成 Inf 并饱和输出。
            if (!float.IsFinite((float)weights[i]))
                throw new InvalidOperationException(
                    $"image.channelMix weight{i + 1} = {weights[i]:R} is not representable as a finite float32 value; keep |weight| <= {float.MaxValue:R}.");
        }
        var used = weights.Take(channelCount).ToArray();
        if (used.All(w => Math.Abs(w) < 1e-12))
            throw new InvalidOperationException("image.channelMix all weights are zero; a mix needs at least one nonzero weight.");
        var normalize = node.GetBool("normalize", true);
        var normalizeEpsilon = node.GetDouble("normalizeEpsilon", 1e-9);
        if (!double.IsFinite(normalizeEpsilon) || normalizeEpsilon <= 0)
            throw new InvalidOperationException("image.channelMix normalizeEpsilon must be finite and > 0.");
        var normalizationFactor = 1d;
        if (normalize)
        {
            var sum = used.Sum();
            if (Math.Abs(sum) < normalizeEpsilon)
                throw new InvalidOperationException($"image.channelMix weights sum to {sum:R}, below normalizeEpsilon={normalizeEpsilon:R}; set normalize=false for an explicitly signed mix.");
            normalizationFactor = sum;
            used = used.Select(w => w / sum).ToArray();
        }
        var offset = node.GetDouble("offset", 0);
        if (!double.IsFinite(offset)) throw new InvalidOperationException("image.channelMix offset must be finite.");
        if (!float.IsFinite((float)offset))
            throw new InvalidOperationException(
                $"image.channelMix offset = {offset:R} is not representable as a finite float32 value; keep |offset| <= {float.MaxValue:R}.");

        Mat? output = null;
        try
        {
            output = PreprocessEnhancementAlgorithms.MixChannels(sourceMat, used, offset);
            cancellationToken.ThrowIfCancellationRequested();
            var image = VisionImage.Own(output);
            output = null;
            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    channelOrder = channelCount == 4 ? "BGRA" : channelCount == 3 ? "BGR" : "gray",
                    channels = channelCount,
                    channelIndices = Enumerable.Range(0, channelCount).ToArray(),
                    weights = used.Select(w => Math.Round(w, 6)).ToArray(),
                    normalizationFactor,
                    normalize,
                    normalizeEpsilon,
                    offset,
                    alphaWeight = channelCount == 4 ? (double?)used[3] : null,
                    outputAlpha = "opaque gray"
                });
                var saturation = PreprocessP1Diagnostics.ByteSaturation(image.Mat, 255);
                var diagnostics = CoordinateValidation.Diagnostics(Type, ("channels", channelCount),
                    ("inputChannels", channelCount), ("outputChannels", 1),
                    ("channelsMeaning", "input channel count; the output is always one gray channel"),
                    ("channelOrder", channelCount == 4 ? "BGRA" : channelCount == 3 ? "BGR" : "gray"),
                    ("channelIndices", Enumerable.Range(0, channelCount).ToArray()),
                    ("weight4Meaning", channelCount == 4 ? "alpha" : "unused"),
                    ("normalize", normalize), ("normalizeEpsilon", normalizeEpsilon),
                    ("normalizationFactor", normalizationFactor), ("offset", offset),
                    ("saturatedLowPixels", saturation.Low), ("saturatedHighPixels", saturation.High),
                    ("saturatedRatio", saturation.Ratio),
                    ("weights", string.Join(",", used.Select(w => w.ToString("0.####")))));
                return new NodeExecutorResult(
                    new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(image),
                        ["channels"] = VisionValue.Integer(channelCount),
                        ["inputChannels"] = VisionValue.Integer(channelCount),
                        ["outputChannels"] = VisionValue.Integer(1),
                        ["weightsJson"] = VisionValue.String(payload),
                        ["diagnostics"] = VisionValue.String(diagnostics)
                    },
                    new Dictionary<string, object?>
                    {
                        ["channels"] = channelCount, ["inputChannels"] = channelCount, ["outputChannels"] = 1,
                        ["normalize"] = normalize, ["offset"] = offset,
                        ["normalizationFactor"] = normalizationFactor, ["saturatedRatio"] = saturation.Ratio,
                        ["weightsJson"] = payload, ["algorithmBackend"] = "opencv",
                        ["diagnostics"] = diagnostics
                    });
            }, cancellationToken));
        }
        finally
        {
            output?.Dispose();
        }
    }
}
