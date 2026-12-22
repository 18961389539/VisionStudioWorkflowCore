using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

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

            using var combinedMask = finiteMask is null ? null : PreprocessGapNodeAlgorithms.CombineMasks(roiMask, finiteMask);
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
                PreprocessGapNodeAlgorithms.MeasureExtendedQuality(prepared, effectiveMask, brightness, contrast, sharpness, noiseSigma);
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

}
