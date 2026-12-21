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

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedChannels: [3], AllowedDepths: [MatType.CV_8U], DefaultBackend: "managed"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var sourceMat = ctx.SourceMat;

        var mode = node.GetString("mode", "grayWorld").Trim().ToLowerInvariant();
        if (mode is not ("grayworld" or "graycard" or "whitepatch" or "manual" or "locked"))
            throw new InvalidOperationException($"image.whiteBalance mode '{mode}' is not supported (grayWorld | grayCard | whitePatch | manual | locked).");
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
        var autoEstimate = mode is "grayworld" or "graycard" or "whitepatch";
        var preserveApplied = autoEstimate && preserve;
        var qualityPassed = violations.Length == 0;
        var applyScope = roiMode == "estimateonly" ? "none" : roiMode == "estimateandapply" && roi is not null ? "roi" : "wholeImage";
        var sampleScope = roi is not null ? "roi" : "wholeImage";
        var colorDeviationBefore = MeasureLabChroma(sourceMat, mask);
        var colorDeviationAfter = MeasureLabChroma(balanced.Image, mask);
        var colorDeviationDelta = colorDeviationAfter - colorDeviationBefore;
        var cameraMetadata = source.Metadata
            .Where(kv => kv.Key.Contains("wb", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Contains("whiteBalance", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Contains("camera", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Contains("gain", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var cameraWbRecordJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            mode,
            locked = mode == "locked",
            roiApplied = roi is not null,
            roiMode,
            sampleScope,
            applyScope,
            gainR = Math.Round(gains[2], 6),
            gainG = Math.Round(gains[1], 6),
            gainB = Math.Round(gains[0], 6),
            inputGainR = Math.Round(inputGains[2], 6),
            inputGainG = Math.Round(inputGains[1], 6),
            inputGainB = Math.Round(inputGains[0], 6),
            colorDeviationBefore = Math.Round(colorDeviationBefore, 4),
            colorDeviationAfter = Math.Round(colorDeviationAfter, 4),
            colorDeviationDelta = Math.Round(colorDeviationDelta, 4),
            cameraMetadata
        });
        Mat? output = balanced.Image;
        try
        {
            var image = VisionImage.Own(output);
            output = null;
            image.InheritMetadataFrom(source);
            var updatedMeta = new Dictionary<string, string>(image.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["whiteBalanceMode"] = mode,
                ["whiteBalanceGains"] = $"{gains[2]:0.######},{gains[1]:0.######},{gains[0]:0.######}",
                ["whiteBalanceLocked"] = (mode == "locked").ToString().ToLowerInvariant()
            };
            image.SetMetadata(updatedMeta);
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
                return PreprocessContract.Finish(ctx, new NodeExecutorResult(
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
                        ["colorDeviationBefore"] = VisionValue.Double(colorDeviationBefore),
                        ["colorDeviationAfter"] = VisionValue.Double(colorDeviationAfter),
                        ["colorDeviationDelta"] = VisionValue.Double(colorDeviationDelta),
                        ["cameraWbRecordJson"] = VisionValue.String(cameraWbRecordJson),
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
                        ["colorDeviationBefore"] = colorDeviationBefore,
                        ["colorDeviationAfter"] = colorDeviationAfter,
                        ["colorDeviationDelta"] = colorDeviationDelta,
                        ["cameraWbRecordJson"] = cameraWbRecordJson,
                        ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
                    }), outputImage: image, algorithmBackend: "managed");
            }, cancellationToken));
        }
        finally
        {
            output?.Dispose();
        }
    }

    internal static double MeasureLabChroma(Mat bgr8, Mat? mask)
    {
        using var lab = new Mat();
        Cv2.CvtColor(bgr8, lab, ColorConversionCodes.BGR2Lab);
        Cv2.Split(lab, out var ch);
        try
        {
            using var a32 = new Mat();
            using var b32 = new Mat();
            ch[1].ConvertTo(a32, MatType.CV_32F, 1d, -128d);
            ch[2].ConvertTo(b32, MatType.CV_32F, 1d, -128d);
            using var chroma = new Mat();
            Cv2.Magnitude(a32, b32, chroma);
            return (mask is null ? Cv2.Mean(chroma) : Cv2.Mean(chroma, mask)).Val0;
        }
        finally
        {
            foreach (var c in ch) c.Dispose();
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

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var sourceMat = ctx.SourceMat;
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
        var qualityPolicy = node.GetString("qualityPolicy", "warn").Trim().ToLowerInvariant();
        if (qualityPolicy == "report") qualityPolicy = "warn";
        if (qualityPolicy is not ("pass" or "warn" or "fail"))
            throw new InvalidOperationException("image.qualityMetrics qualityPolicy must be pass, warn or fail.");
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
            var qualityStatus = qualityPassed ? "pass" : (qualityPolicy == "fail" ? "fail" : "warn");
            if (!qualityPassed && qualityPolicy == "fail")
                throw new InvalidOperationException(
                    $"image.qualityMetrics.qualityGateFailed: {string.Join("; ", violations)}. " +
                    $"Measured brightness={brightness:0.###}, contrast={contrast:0.###}, sharpness={sharpness:0.###}, noiseSigma={noiseSigma:0.###}, " +
                    $"saturationRatio={saturationRatio:0.####}, darkRatio={darkRatio:0.####}, entropy={entropy:0.###}, pixelCount={pixelCount}. " +
                    "Set qualityPolicy=warn or pass to keep the metrics without failing.");

            var (snr, dynamicRange, brightnessUniformity, edgeDensity, blurScore, textureStrength, colorDeviation) =
                MeasureExtendedQuality(prepared, effectiveMask, brightness, contrast, sharpness, noiseSigma);
            var warnings = (!qualityPassed && qualityPolicy == "warn") ? violations : new List<string>();

            var gateBits = sourceMat.Depth() == MatType.CV_16U && uint16Alignment == "low" ? (validBits == 0 ? (int?)null : validBits) : null;
            var (clipped, _) = PreprocessP1Diagnostics.ConversionStats(sourceMat, gateBits, uint16Scale);
            var diagnostics = PreprocessP1Diagnostics.Diagnostics(Type, "opencv",
                [
                    .. PreprocessP1Diagnostics.DepthFields(sourceMat, prepared, sourceMat.Depth() == MatType.CV_16U ? uint16Bits : null,
                        uint16Scale, clippedPixelCount: clipped, nonFinitePixelCount: invalidPixelsWholeImage),
                    ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                    ("brightness", brightness), ("contrast", contrast),
                    ("sharpness", sharpness), ("noiseSigma", noiseSigma),
                    ("snr", snr), ("dynamicRange", dynamicRange),
                    ("saturationRatio", saturationRatio), ("darkRatio", darkRatio),
                    ("brightnessUniformity", brightnessUniformity), ("edgeDensity", edgeDensity),
                    ("blurScore", blurScore), ("textureStrength", textureStrength),
                    ("colorDeviation", colorDeviation),
                    ("entropy", entropy), ("pixelCount", pixelCount),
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
                    ("qualityPolicy", qualityPolicy), ("qualityStatus", qualityStatus), ("qualityPassed", qualityPassed),
                    ("qualityViolationCount", violations.Count),
                    ("qualityViolations", violations.Count == 0 ? string.Empty : string.Join("; ", violations))
                ]);
        return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["brightness"] = VisionValue.Double(brightness), ["contrast"] = VisionValue.Double(contrast),
                ["sharpness"] = VisionValue.Double(sharpness), ["noiseSigma"] = VisionValue.Double(noiseSigma),
                ["snr"] = VisionValue.Double(snr), ["dynamicRange"] = VisionValue.Double(dynamicRange),
                ["saturationRatio"] = VisionValue.Double(saturationRatio), ["darkRatio"] = VisionValue.Double(darkRatio),
                ["brightnessUniformity"] = VisionValue.Double(brightnessUniformity), ["edgeDensity"] = VisionValue.Double(edgeDensity),
                ["blurScore"] = VisionValue.Double(blurScore), ["textureStrength"] = VisionValue.Double(textureStrength),
                ["colorDeviation"] = VisionValue.Double(colorDeviation),
                ["entropy"] = VisionValue.Double(entropy), ["pixelCount"] = VisionValue.Integer(pixelCount),
                ["invalidPixelCount"] = VisionValue.Integer(invalidPixels),
                ["invalidPixelCountWholeImage"] = VisionValue.Integer(invalidPixelsWholeImage),
                ["qualityPassed"] = VisionValue.Boolean(qualityPassed),
                ["qualityStatus"] = VisionValue.String(qualityStatus),
                ["qualityViolationCount"] = VisionValue.Integer(violations.Count),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["brightness"] = brightness, ["contrast"] = contrast, ["sharpness"] = sharpness,
                ["noiseSigma"] = noiseSigma, ["snr"] = snr, ["dynamicRange"] = dynamicRange,
                ["saturationRatio"] = saturationRatio, ["darkRatio"] = darkRatio,
                ["brightnessUniformity"] = brightnessUniformity, ["edgeDensity"] = edgeDensity,
                ["blurScore"] = blurScore, ["textureStrength"] = textureStrength,
                ["colorDeviation"] = colorDeviation,
                ["entropy"] = entropy, ["pixelCount"] = pixelCount, ["invalidPixelCount"] = invalidPixels,
                ["invalidPixelCountWholeImage"] = invalidPixelsWholeImage, ["roiApplied"] = roi is not null,
                ["qualityPolicy"] = qualityPolicy, ["qualityStatus"] = qualityStatus,
                ["qualityPassed"] = qualityPassed, ["qualityViolationCount"] = violations.Count,
                ["processingTimeMs"] = started.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
            }), algorithmBackend: "opencv", warnings: warnings));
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

    private static (double Snr, double DynamicRange, double BrightnessUniformity, double EdgeDensity, double BlurScore, double TextureStrength, double ColorDeviation)
        MeasureExtendedQuality(Mat prepared8, Mat? mask, double brightness, double contrast, double sharpness, double noiseSigma)
    {
        using var gray = prepared8.Channels() == 1 ? null : new Mat();
        var g = prepared8;
        if (gray is not null)
        {
            Cv2.CvtColor(prepared8, gray, prepared8.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            g = gray;
        }

        double minVal, maxVal;
        if (mask is null) Cv2.MinMaxLoc(g, out minVal, out maxVal);
        else Cv2.MinMaxLoc(g, out minVal, out maxVal, out _, out _, mask);
        var dynamicRange = Math.Max(0d, maxVal - minVal);

        var snr = contrast > 1e-6 ? 20d * Math.Log10(contrast / Math.Max(1e-6, noiseSigma)) : 0d;
        var blurScore = 1d / (1d + Math.Max(0d, sharpness) / 100d);

        // Brightness uniformity: 1 - CV of low-frequency illumination field
        var kSize = Math.Max(3, (Math.Min(g.Width, g.Height) / 4) | 1);
        using var g32 = new Mat();
        g.ConvertTo(g32, MatType.CV_32F);
        using var lowFreq = new Mat();
        Cv2.BoxFilter(g32, lowFreq, MatType.CV_32F, new Size(kSize, kSize));
        Scalar lfMean, lfStd;
        if (mask is null) Cv2.MeanStdDev(lowFreq, out lfMean, out lfStd);
        else Cv2.MeanStdDev(lowFreq, out lfMean, out lfStd, mask);
        var cv = lfMean.Val0 > 1e-6 ? lfStd.Val0 / lfMean.Val0 : 0d;
        var brightnessUniformity = Math.Clamp(1d - cv, 0d, 1d);

        // Edge density & texture strength via Sobel + Laplacian
        using var sx = new Mat();
        using var sy = new Mat();
        Cv2.Sobel(g32, sx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(g32, sy, MatType.CV_32F, 0, 1, 3);
        using var gradMag = new Mat();
        Cv2.Magnitude(sx, sy, gradMag);
        using var edgeMask = new Mat();
        Cv2.Compare(gradMag, Scalar.All(30.0), edgeMask, CmpTypes.GE);
        if (mask is not null) Cv2.BitwiseAnd(edgeMask, mask, edgeMask);
        var validCount = mask is null ? (long)g.Total() : Cv2.CountNonZero(mask);
        var edgeDensity = validCount == 0 ? 0d : (double)Cv2.CountNonZero(edgeMask) / validCount;

        using var lap = new Mat();
        Cv2.Laplacian(g32, lap, MatType.CV_32F, 3);
        using var absLap = new Mat();
        Cv2.Absdiff(lap, Scalar.All(0), absLap);
        var textureStrength = (mask is null ? Cv2.Mean(absLap) : Cv2.Mean(absLap, mask)).Val0;

        var colorDeviation = 0d;
        if (prepared8.Channels() >= 3)
        {
            using var bgr = new Mat();
            var color = prepared8;
            if (prepared8.Channels() == 4)
            {
                Cv2.CvtColor(prepared8, bgr, ColorConversionCodes.BGRA2BGR);
                color = bgr;
            }
            colorDeviation = WhiteBalanceNode.MeasureLabChroma(color, mask);
        }

        return (snr, dynamicRange, brightnessUniformity, edgeDensity, blurScore, textureStrength, colorDeviation);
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

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedDepths: [MatType.CV_8U, MatType.CV_16U, MatType.CV_32F], AllowRoi: false, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var sourceMat = ctx.SourceMat;
        var sourceBits = sourceMat.Depth() switch
        {
            MatType.CV_8U => 8,
            MatType.CV_16U => 16,
            MatType.CV_32F => 32,
            _ => throw new InvalidOperationException($"image.depthScale supports 8U, 16U and 32F images; received depth {sourceMat.Depth()}.")
        };

        var inputBits = node.GetInt("inputBits", 0);
        if (inputBits == 0) inputBits = sourceBits;
        if (sourceBits == 32)
        {
            if (inputBits != 32)
                throw new InvalidOperationException("image.depthScale inputBits must be 0 or 32 for 32-bit float input.");
        }
        else
        {
            if (inputBits is < 8 or > 16)
                throw new InvalidOperationException("image.depthScale inputBits must be 0 or within 8..16.");
            if (inputBits > 8 && sourceBits != 16)
                throw new InvalidOperationException($"image.depthScale inputBits={inputBits} requires a 16-bit container; the image is {sourceBits}-bit.");
        }

        var alignment = node.GetString("alignment", "low").Trim().ToLowerInvariant();
        if (alignment is not ("low" or "high"))
            throw new InvalidOperationException("image.depthScale alignment must be low or high.");
        if (alignment == "high" && sourceBits != 16)
            throw new InvalidOperationException("image.depthScale alignment=high requires a 16-bit container.");
        var rightShift = alignment == "high" ? sourceBits - inputBits : 0;
        var effectiveInputMax = sourceBits == 32 ? 1.0 : ((1 << inputBits) - 1) << rightShift;

        var outputBitsStr = node.GetString("outputBits", "8").Trim().ToLowerInvariant();
        var targetBits = outputBitsStr switch
        {
            "8" => 8,
            "16" => 16,
            "32f" or "32" => 32,
            _ => throw new InvalidOperationException($"image.depthScale outputBits '{outputBitsStr}' is not supported (8 | 16 | 32f).")
        };

        var inputUnit = node.GetString("inputUnit", "raw").Trim().ToLowerInvariant();
        if (inputUnit is not ("raw" or "mm" or "m"))
            throw new InvalidOperationException("image.depthScale inputUnit must be raw, mm or m.");
        var outputUnitRaw = node.GetString("outputUnit", "auto").Trim().ToLowerInvariant();
        if (outputUnitRaw is not ("auto" or "raw" or "mm" or "m"))
            throw new InvalidOperationException("image.depthScale outputUnit must be auto, raw, mm or m.");
        var resolvedOutputUnit = outputUnitRaw == "auto" ? inputUnit : outputUnitRaw;
        var depthScaleToMm = node.GetDouble("depthScaleToMm", 1.0);
        if (!double.IsFinite(depthScaleToMm) || depthScaleToMm <= 0)
            throw new InvalidOperationException("image.depthScale depthScaleToMm must be finite and > 0.");

        var invalidDepthValue = node.GetDouble("invalidDepthValue", 0);
        if (!double.IsFinite(invalidDepthValue))
            throw new InvalidOperationException("image.depthScale invalidDepthValue must be finite.");
        var ignoreInvalidDepth = node.GetBool("ignoreInvalidDepth", false);

        var minDepthClip = node.GetDouble("minDepthClip", 0);
        var maxDepthClip = node.GetDouble("maxDepthClip", 0);
        if (!double.IsFinite(minDepthClip) || !double.IsFinite(maxDepthClip))
            throw new InvalidOperationException("image.depthScale minDepthClip/maxDepthClip must be finite.");
        var depthClipMode = node.GetString("depthClipMode", "clamp").Trim().ToLowerInvariant();
        if (depthClipMode is not ("clamp" or "invalidate"))
            throw new InvalidOperationException("image.depthScale depthClipMode must be clamp or invalidate.");
        var minConfidence = node.GetDouble("minConfidence", 0);
        if (!double.IsFinite(minConfidence) || minConfidence < 0)
            throw new InvalidOperationException("image.depthScale minConfidence must be finite and >= 0.");

        float[]? confidenceVals = null;
        if (context.TryGetValue("confidence", out var confVal))
        {
            var confMat = confVal.Require<VisionImage>("confidence").Mat;
            if (confMat.Empty() || confMat.Size() != sourceMat.Size() || confMat.Channels() != 1)
                throw new InvalidOperationException(
                    $"image.depthScale confidence must be a non-empty single-channel image matching {sourceMat.Width}x{sourceMat.Height}.");
            using var conf32 = confMat.Depth() == MatType.CV_32F ? null : new Mat();
            if (conf32 is not null) confMat.ConvertTo(conf32, MatType.CV_32F);
            var cSrc = conf32 ?? confMat;
            using var cCont = cSrc.IsContinuous() ? null : cSrc.Clone();
            (cCont ?? cSrc).GetArray(out confidenceVals);
        }

        var scale = node.GetDouble("scale", 0);
        var offset = node.GetDouble("offset", 0);
        if (!double.IsFinite(offset)) throw new InvalidOperationException("image.depthScale offset must be finite.");
        if (!double.IsFinite(scale) || scale < 0) throw new InvalidOperationException("image.depthScale scale must be finite and >= 0 (0=auto).");
        var overflowPolicy = ResultFileWriter.Choice(node, "overflowPolicy", "fail", "fail", "saturate");

        var unitScale = ComputeUnitConversionFactor(inputUnit, resolvedOutputUnit, depthScaleToMm);
        var autoScale = (inputUnit != resolvedOutputUnit || inputUnit != "raw")
            ? unitScale
            : (sourceBits == 32 || targetBits == 32)
                ? 1.0
                : ((1 << targetBits) - 1.0) / ((1 << inputBits) - 1.0);
        if (scale <= 0) scale = autoScale;

        var targetMax = targetBits == 32 ? double.PositiveInfinity : (1 << targetBits) - 1;
        var containerScale = scale / (1 << rightShift);
        var channels = sourceMat.Channels();
        var sampleCount = (long)sourceMat.Width * sourceMat.Height;

        using var src32 = sourceMat.Depth() == MatType.CV_32F ? null : new Mat();
        if (src32 is not null) sourceMat.ConvertTo(src32, MatType.CV_32F);
        var fSrc = src32 ?? sourceMat;
        using var fCont = fSrc.IsContinuous() ? null : fSrc.Clone();
        var flatSrc = fCont ?? fSrc;
        using var flatView = channels == 1 ? null : flatSrc.Reshape(1);
        (flatView ?? flatSrc).GetArray(out float[] rawValues);

        var outFloat = new float[rawValues.Length];
        var validDepthSamples = new List<double>((int)Math.Min(sampleCount, int.MaxValue));
        long overflowPixels = 0;
        double maxClipAmount = 0;
        long validDepthPixels = 0;
        var hasClipRange = maxDepthClip > minDepthClip;

        for (var p = 0; p < sampleCount; p++)
        {
            if ((p & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var lowConf = confidenceVals is not null && minConfidence > 0 && confidenceVals[p] < minConfidence;
            var pixelClipped = false;
            var pixelValid = !lowConf;

            for (var ch = 0; ch < channels; ch++)
            {
                var idx = p * channels + ch;
                var raw = rawValues[idx] / (double)(1 << rightShift);
                var isInvalid = !double.IsFinite(raw) || (ignoreInvalidDepth && Math.Abs(raw - invalidDepthValue) <= 1e-12);
                if (lowConf || isInvalid)
                {
                    pixelValid = false;
                    outFloat[idx] = targetBits == 32 && !double.IsFinite(raw) && !ignoreInvalidDepth ? float.NaN : (float)invalidDepthValue;
                    continue;
                }

                var mapped = raw * scale + offset;
                if (hasClipRange)
                {
                    if (mapped < minDepthClip || mapped > maxDepthClip)
                    {
                        if (depthClipMode == "invalidate")
                        {
                            pixelValid = false;
                            outFloat[idx] = (float)invalidDepthValue;
                            continue;
                        }
                        mapped = Math.Clamp(mapped, minDepthClip, maxDepthClip);
                    }
                }

                if (targetBits != 32)
                {
                    var clip = Math.Max(0d, Math.Max(-mapped, mapped - targetMax));
                    if (clip > 0)
                    {
                        pixelClipped = true;
                        maxClipAmount = Math.Max(maxClipAmount, clip);
                    }
                }
                outFloat[idx] = (float)mapped;
                if (ch == 0 && pixelValid) validDepthSamples.Add(mapped);
            }

            if (pixelValid) validDepthPixels++;
            if (pixelClipped) overflowPixels++;
        }

        var overflowRatio = sampleCount == 0 ? 0 : (double)overflowPixels / sampleCount;
        if (overflowPolicy == "fail" && overflowPixels > 0)
            throw new InvalidOperationException(
                $"image.depthScale would clip {overflowPixels} pixels (ratio {overflowRatio:P2}, max clip {maxClipAmount:0.####}, {inputBits}->{targetBits} bits); set overflowPolicy=saturate to acknowledge the loss.");

        var validDepthRatio = sampleCount == 0 ? 0d : (double)validDepthPixels / sampleCount;
        double minDepth = 0, maxDepth = 0, medianDepth = 0;
        if (validDepthSamples.Count > 0)
        {
            validDepthSamples.Sort();
            minDepth = validDepthSamples[0];
            maxDepth = validDepthSamples[^1];
            var mid = validDepthSamples.Count / 2;
            medianDepth = validDepthSamples.Count % 2 == 1
                ? validDepthSamples[mid]
                : 0.5 * (validDepthSamples[mid - 1] + validDepthSamples[mid]);
        }

        Mat? output = null;
        try
        {
            using var out32Mat = new Mat(sourceMat.Rows, sourceMat.Cols, MatType.CV_32FC(channels));
            using var outFlat = channels == 1 ? null : out32Mat.Reshape(1);
            (outFlat ?? out32Mat).SetArray(outFloat);
            if (targetBits == 32)
            {
                output = out32Mat.Clone();
            }
            else
            {
                output = new Mat();
                out32Mat.ConvertTo(output, targetBits == 8 ? MatType.CV_8U : MatType.CV_16U);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var image = VisionImage.Own(output);
            output = null;
            image.InheritMetadataFrom(source);
            var updatedMeta = new Dictionary<string, string>(image.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["depthUnit"] = resolvedOutputUnit,
                ["depthScaleToMm"] = depthScaleToMm.ToString("G12", System.Globalization.CultureInfo.InvariantCulture)
            };
            image.SetMetadata(updatedMeta);

            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var diagnostics = CoordinateValidation.Diagnostics(Type, ("inputBits", inputBits),
                    ("outputBits", targetBits), ("containerBits", sourceBits), ("alignment", alignment),
                    ("rightShift", rightShift), ("effectiveInputMax", effectiveInputMax),
                    ("inputUnit", inputUnit), ("outputUnit", resolvedOutputUnit), ("depthUnit", resolvedOutputUnit),
                    ("depthScaleToMm", depthScaleToMm),
                    ("ignoreInvalidDepth", ignoreInvalidDepth), ("invalidDepthValue", invalidDepthValue),
                    ("validDepthPixels", validDepthPixels), ("validDepthRatio", validDepthRatio),
                    ("minDepth", minDepth), ("maxDepth", maxDepth), ("medianDepth", medianDepth),
                    ("minDepthClip", minDepthClip), ("maxDepthClip", maxDepthClip), ("depthClipMode", depthClipMode),
                    ("logicalScale", scale), ("scaleUsed", containerScale), ("offsetUsed", offset),
                    ("autoScale", autoScale), ("channels", image.Mat.Channels()),
                    ("overflowPolicy", overflowPolicy), ("overflowPixelCount", overflowPixels),
                    ("overflowRatio", overflowRatio), ("maxClipAmount", maxClipAmount),
                    ("overflowCheck", "all mappings; pixel counted once when any channel clips"),
                    ("downscale", targetBits < inputBits));
                return PreprocessContract.Finish(ctx, new NodeExecutorResult(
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
                        ["depthUnit"] = VisionValue.String(resolvedOutputUnit),
                        ["validDepthRatio"] = VisionValue.Double(validDepthRatio),
                        ["minDepth"] = VisionValue.Double(minDepth),
                        ["maxDepth"] = VisionValue.Double(maxDepth),
                        ["medianDepth"] = VisionValue.Double(medianDepth),
                        ["diagnostics"] = VisionValue.String(diagnostics)
                    },
                    new Dictionary<string, object?>
                    {
                        ["inputBits"] = inputBits, ["outputBits"] = targetBits, ["scaleUsed"] = containerScale,
                        ["offsetUsed"] = offset, ["autoScale"] = autoScale, ["alignment"] = alignment,
                        ["rightShift"] = rightShift, ["effectiveInputMax"] = effectiveInputMax,
                        ["inputUnit"] = inputUnit, ["outputUnit"] = resolvedOutputUnit, ["depthUnit"] = resolvedOutputUnit,
                        ["validDepthRatio"] = validDepthRatio, ["minDepth"] = minDepth, ["maxDepth"] = maxDepth, ["medianDepth"] = medianDepth,
                        ["channels"] = image.Mat.Channels(), ["overflowPolicy"] = overflowPolicy,
                        ["overflowPixelCount"] = overflowPixels, ["overflowRatio"] = overflowRatio,
                        ["maxClipAmount"] = maxClipAmount, ["algorithmBackend"] = "opencv",
                        ["diagnostics"] = diagnostics
                    }), outputImage: image, algorithmBackend: "opencv");
            }, cancellationToken));
        }
        finally
        {
            output?.Dispose();
        }
    }

    private static double ComputeUnitConversionFactor(string inputUnit, string outputUnit, double depthScaleToMm)
    {
        if (inputUnit == outputUnit) return 1.0;
        var toMm = inputUnit switch
        {
            "raw" => depthScaleToMm,
            "mm" => 1.0,
            "m" => 1000.0,
            _ => 1.0
        };
        var fromMm = outputUnit switch
        {
            "raw" => 1.0 / depthScaleToMm,
            "mm" => 1.0,
            "m" => 0.001,
            _ => 1.0
        };
        return toMm * fromMm;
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

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedDepths: [MatType.CV_8U, MatType.CV_16U, MatType.CV_32F], AllowRoi: false, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var rawSourceMat = ctx.SourceMat;
        var channelCount = rawSourceMat.Channels();
        if (channelCount is < 1 or > 4)
            throw new InvalidOperationException($"image.channelMix supports 1..4 channel images; received {channelCount}.");

        var nonFinitePolicy = node.GetString("nonFinitePolicy", "report").Trim().ToLowerInvariant();
        Mat? sanitizedSource = null;
        if (nonFinitePolicy == "zero" && ctx.NonFinitePixelCount > 0)
            sanitizedSource = PreprocessContract.SanitizeNonFinite(rawSourceMat, out _);
        var sourceMat = sanitizedSource ?? rawSourceMat;

        try
        {
            var clipPolicy = node.GetString("clipPolicy", "saturate").Trim().ToLowerInvariant();
            if (clipPolicy is not ("saturate" or "fail" or "unbounded"))
                throw new InvalidOperationException("image.channelMix clipPolicy must be saturate, fail or unbounded.");

            var targetDepth = ctx.OutputBitDepthSetting switch
            {
                "auto" => clipPolicy == "unbounded" ? MatType.CV_32F : sourceMat.Depth(),
                "8" => MatType.CV_8U,
                "16" => MatType.CV_16U,
                "32f" or "32" => MatType.CV_32F,
                _ => throw new InvalidOperationException($"image.channelMix outputBitDepth '{ctx.OutputBitDepthSetting}' is unsupported.")
            };
            if (clipPolicy == "unbounded" && targetDepth != MatType.CV_32F)
                throw new InvalidOperationException("image.channelMix clipPolicy=unbounded requires outputBitDepth=auto or 32f.");

            var normalize = node.GetBool("normalize", true);
            var normalizeEpsilon = node.GetDouble("normalizeEpsilon", 1e-9);
            if (!double.IsFinite(normalizeEpsilon) || normalizeEpsilon <= 0)
                throw new InvalidOperationException("image.channelMix normalizeEpsilon must be finite and > 0.");

            var offset = node.GetDouble("offset", 0);
            if (!double.IsFinite(offset)) throw new InvalidOperationException("image.channelMix offset must be finite.");
            if (!float.IsFinite((float)offset))
                throw new InvalidOperationException(
                    $"image.channelMix offset = {offset:R} is not representable as a finite float32 value; keep |offset| <= {float.MaxValue:R}.");

            var matrixJson = node.GetString("matrixJson", "").Trim();
            double[][] matrix;
            double[] offsets;
            if (matrixJson.Length > 0)
            {
                (matrix, offsets) = ParseMixMatrix(matrixJson, channelCount, offset);
            }
            else
            {
                var weights = new[]
                {
                    node.GetDouble("weight1", .114), node.GetDouble("weight2", .587),
                    node.GetDouble("weight3", .299), node.GetDouble("weight4", 0)
                };
                for (var i = 0; i < channelCount; i++)
                {
                    if (!double.IsFinite(weights[i])) throw new InvalidOperationException($"image.channelMix weight{i + 1} must be finite.");
                    if (!float.IsFinite((float)weights[i]))
                        throw new InvalidOperationException(
                            $"image.channelMix weight{i + 1} = {weights[i]:R} is not representable as a finite float32 value; keep |weight| <= {float.MaxValue:R}.");
                }
                matrix = [weights.Take(channelCount).ToArray()];
                offsets = [offset];
            }

            var outChannels = matrix.Length;
            var normalizationFactors = new double[outChannels];
            for (var r = 0; r < outChannels; r++)
            {
                if (matrix[r].All(w => Math.Abs(w) < 1e-12))
                    throw new InvalidOperationException($"image.channelMix row {r} weights are all zero; a mix needs at least one nonzero weight.");
                if (normalize)
                {
                    var sum = matrix[r].Sum();
                    if (Math.Abs(sum) < normalizeEpsilon)
                        throw new InvalidOperationException($"image.channelMix weights sum to {sum:R}, below normalizeEpsilon={normalizeEpsilon:R}; set normalize=false for an explicitly signed mix.");
                    normalizationFactors[r] = sum;
                    for (var c = 0; c < channelCount; c++)
                        matrix[r][c] /= sum;
                }
                else
                {
                    normalizationFactors[r] = 1d;
                }
            }

            var used = matrix[0];
            var normalizationFactor = normalizationFactors[0];

            Mat? output = null;
            try
            {
                output = PreprocessEnhancementAlgorithms.MixChannelsMatrix(
                    sourceMat, matrix, offsets, targetDepth,
                    out var overflowPixels, out var underflowPixels, out var clippedPixels);
                if (clipPolicy == "fail" && clippedPixels > 0)
                {
                    output.Dispose();
                    output = null;
                    throw new InvalidOperationException(
                        $"{Type}.overflow: {clippedPixels} pixel(s) clipped ({overflowPixels} overflow, {underflowPixels} underflow) for target depth {PreprocessP1Diagnostics.DepthName(targetDepth)}.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                var image = VisionImage.Own(output);
                output = null;
                var outColorSpace = outChannels switch
                {
                    1 => "gray",
                    3 => "srgb",
                    4 => "bgra",
                    _ => "unknown"
                };

                return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
                {
                    var payload = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        channelOrder = channelCount == 4 ? "BGRA" : channelCount == 3 ? "BGR" : "gray",
                        channels = channelCount,
                        outputChannels = outChannels,
                        channelIndices = Enumerable.Range(0, channelCount).ToArray(),
                        weights = used.Select(w => Math.Round(w, 6)).ToArray(),
                        matrix = matrix.Select(row => row.Select(w => Math.Round(w, 6)).ToArray()).ToArray(),
                        offsets = offsets.Select(o => Math.Round(o, 6)).ToArray(),
                        normalizationFactor,
                        normalizationFactors,
                        normalize,
                        normalizeEpsilon,
                        offset,
                        clipPolicy,
                        alphaWeight = channelCount == 4 ? (double?)used[3] : null,
                        outputAlpha = outChannels == 4 ? "mixed" : "opaque gray"
                    });
                    var mixMatrixJson = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        inputChannels = channelCount,
                        outputChannels = outChannels,
                        matrix = matrix.Select(row => row.Select(w => Math.Round(w, 6)).ToArray()).ToArray(),
                        offsets = offsets.Select(o => Math.Round(o, 6)).ToArray(),
                        normalize,
                        clipPolicy
                    });
                    var saturation = PreprocessP1Diagnostics.Saturation(image.Mat);
                    var diagnostics = CoordinateValidation.Diagnostics(Type,
                        ("channels", channelCount),
                        ("inputChannels", channelCount),
                        ("outputChannels", outChannels),
                        ("channelOrder", channelCount == 4 ? "BGRA" : channelCount == 3 ? "BGR" : "gray"),
                        ("channelIndices", Enumerable.Range(0, channelCount).ToArray()),
                        ("weight4Meaning", channelCount == 4 ? "alpha" : "unused"),
                        ("normalize", normalize),
                        ("normalizeEpsilon", normalizeEpsilon),
                        ("normalizationFactor", normalizationFactor),
                        ("offset", offset),
                        ("clipPolicy", clipPolicy),
                        ("overflowPixelCount", overflowPixels),
                        ("underflowPixelCount", underflowPixels),
                        ("clippedPixelCount", clippedPixels),
                        ("saturatedLowPixels", saturation.Low),
                        ("saturatedHighPixels", saturation.High),
                        ("saturatedRatio", saturation.Ratio),
                        ("saturationDomain", saturation.Domain),
                        ("weights", string.Join(",", used.Select(w => w.ToString("0.####")))));
                    return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                        new Dictionary<string, VisionValue>
                        {
                            ["image"] = VisionValue.Image(image),
                            ["channels"] = VisionValue.Integer(channelCount),
                            ["inputChannels"] = VisionValue.Integer(channelCount),
                            ["outputChannels"] = VisionValue.Integer(outChannels),
                            ["weightsJson"] = VisionValue.String(payload),
                            ["mixMatrixJson"] = VisionValue.String(mixMatrixJson),
                            ["overflowPixelCount"] = VisionValue.Integer(overflowPixels),
                            ["clippedPixelCount"] = VisionValue.Integer(clippedPixels),
                            ["diagnostics"] = VisionValue.String(diagnostics)
                        },
                        new Dictionary<string, object?>
                        {
                            ["channels"] = channelCount, ["inputChannels"] = channelCount, ["outputChannels"] = outChannels,
                            ["normalize"] = normalize, ["offset"] = offset, ["clipPolicy"] = clipPolicy,
                            ["normalizationFactor"] = normalizationFactor,
                            ["overflowPixelCount"] = overflowPixels, ["underflowPixelCount"] = underflowPixels,
                            ["clippedPixelCount"] = clippedPixels, ["saturatedRatio"] = saturation.Ratio,
                            ["weightsJson"] = payload, ["mixMatrixJson"] = mixMatrixJson,
                            ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
                        }), outputImage: image, outputColorSpace: outColorSpace, algorithmBackend: "opencv");
                }, cancellationToken));
            }
            finally
            {
                output?.Dispose();
            }
        }
        finally
        {
            sanitizedSource?.Dispose();
        }
    }

    private static (double[][] Matrix, double[] Offsets) ParseMixMatrix(string json, int inputChannels, double defaultOffset)
    {
        double[][]? parsed;
        try
        {
            parsed = System.Text.Json.JsonSerializer.Deserialize<double[][]>(json);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidOperationException($"image.channelMix matrixJson is invalid JSON: {ex.Message}", ex);
        }

        if (parsed is null || parsed.Length is < 1 or > 4)
            throw new InvalidOperationException("image.channelMix matrixJson must be a non-empty 2D array with 1..4 output rows.");

        var matrix = new double[parsed.Length][];
        var offsets = new double[parsed.Length];
        for (var r = 0; r < parsed.Length; r++)
        {
            var row = parsed[r];
            if (row is null || (row.Length != inputChannels && row.Length != inputChannels + 1))
                throw new InvalidOperationException(
                    $"image.channelMix matrixJson row {r} must have {inputChannels} weights (or {inputChannels + 1} with trailing bias); got {row?.Length ?? 0}.");
            matrix[r] = new double[inputChannels];
            for (var c = 0; c < inputChannels; c++)
            {
                if (!double.IsFinite(row[c]) || !float.IsFinite((float)row[c]))
                    throw new InvalidOperationException($"image.channelMix matrixJson[{r}][{c}] must be a finite float32-representable number.");
                matrix[r][c] = row[c];
            }
            var rowOffset = row.Length == inputChannels + 1 ? row[inputChannels] : defaultOffset;
            if (!double.IsFinite(rowOffset) || !float.IsFinite((float)rowOffset))
                throw new InvalidOperationException($"image.channelMix matrixJson row {r} bias must be a finite float32-representable number.");
            offsets[r] = rowOffset;
        }
        return (matrix, offsets);
    }
}
