using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class ImageSharpenNode : IVisionNodeExecutor
{
    public string Type => "image.sharpen";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var window = node.GetInt("windowSize", 5);
        if (window is < 3 or > 255 || window % 2 == 0)
            throw new InvalidOperationException("Window size must be an odd integer in 3..255.");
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

        using var gray = RecognitionImageHelpers.ToGray8(source.Mat);
        using var gray32 = new Mat();
        gray.ConvertTo(gray32, MatType.CV_32F);

        using var detail = ColorEnhancementNodeAlgorithms.ComputeSharpenDetail(
            gray32, method, window, threshold, out var maxDetail, out var meanDetail);

        var effectiveAmount = usageScope == "measurement" ? Math.Min(amount, metrologyMaxAmount) : amount;
        var metrologyCapped = usageScope == "measurement" && amount > metrologyMaxAmount;
        var amountUsed = maxOvershoot > 0 && maxDetail > 1e-12 ? Math.Min(effectiveAmount, maxOvershoot / maxDetail) : effectiveAmount;

        using var sharpened = ColorEnhancementNodeAlgorithms.ApplySharpen(
            gray32, detail, amountUsed, edgeProtection, out var overshootRatio, out var ringingRatio);

        using var output = new Mat();
        sharpened.ConvertTo(output, MatType.CV_8U);
        cancellationToken.ThrowIfCancellationRequested();

        var result = DefectNodeHelpers.ImageResult(output.Clone(), new()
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
}
