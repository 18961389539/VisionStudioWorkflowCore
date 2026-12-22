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
        var colorDeviationBefore = PreprocessGapNodeAlgorithms.MeasureLabChroma(sourceMat, mask);
        var colorDeviationAfter = PreprocessGapNodeAlgorithms.MeasureLabChroma(balanced.Image, mask);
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

}
