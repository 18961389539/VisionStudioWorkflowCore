using System.Diagnostics;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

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
            if (ctx.RoiMask is not null) ColorEnhancementNodeAlgorithms.BitwiseAnd(ctx.RoiMask, inputMask, combinedMask);
            else inputMask.CopyTo(combinedMask);
        }

        var started = Stopwatch.StartNew();
        var qualityBefore = ctx.QualityBefore;

        try
        {
            var effectiveMask = combinedMask ?? ctx.RoiMask;
            if (effectiveMask is not null && ColorEnhancementNodeAlgorithms.CountNonZero(effectiveMask) <= 0)
                throw new InvalidOperationException("image.contrastNormalize.emptyMask: mask/ROI selects no pixels.");

            var useLegacyJl = VisionAlgorithmRuntime.SupportsJLVision
                && sourceMat.Depth() == MatType.CV_8U
                && method is "minmax" or "percentile"
                && referenceMode == "auto"
                && channelMode == "gray"
                && !ignoreZeroBackground
                && effectiveMask is null
                && ctx.OutputBitDepthSetting is "auto" or "8";

            if (useLegacyJl)
            {
                return ExecuteLegacyJl(
                    ctx, source, sourceMat, tail, low, high, method, referenceMode, channelMode,
                    ignoreZeroBackground, emptyPolicy, started, qualityBefore, cancellationToken);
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
                    ColorEnhancementNodeAlgorithms.ExecuteManagedNormalize(
                        working, effectiveMask, method, referenceMode, channelMode, ignoreZeroBackground,
                        tail, low, high, emptyPolicy, zscoreSigma, lockedMin, lockedMax, lockedMean, lockedStd, targetDepth);

                var outImg = VisionImage.Own(outMat);
                var validMaskOut = effectiveMask is not null ? VisionImage.Own(effectiveMask.Clone()) : null;
                var dynRatio = dynBefore > 1e-9 ? dynAfter / dynBefore : 1d;
                var clippedRatio = totalSamples == 0 ? 0d : (double)clippedPixels / totalSamples;
                var meanIntensity = ColorEnhancementNodeAlgorithms.MeasureFiniteMean(outMat);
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

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteLegacyJl(
        PreprocessContext ctx,
        VisionImage source,
        Mat sourceMat,
        double tail,
        double low,
        double high,
        string method,
        string referenceMode,
        string channelMode,
        bool ignoreZeroBackground,
        string emptyPolicy,
        Stopwatch started,
        PreprocessP1Diagnostics.QualitySnapshot? qualityBefore,
        CancellationToken cancellationToken)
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

}
