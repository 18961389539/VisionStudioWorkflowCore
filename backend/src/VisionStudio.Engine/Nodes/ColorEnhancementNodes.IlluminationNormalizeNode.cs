using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class IlluminationNormalizeNode : IVisionNodeExecutor
{
    public string Type => "image.illuminationNormalize";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var window = node.GetInt("windowSize", 51);
        if (window is < 3 or > 255 || window % 2 == 0)
            throw new InvalidOperationException("Window size must be an odd integer in 3..255.");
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

        using var gray = RecognitionImageHelpers.ToGray8(source.Mat);
        var started = Stopwatch.StartNew();
        var qualityBefore = ctx.QualityBefore;
        using var gray32 = new Mat();
        gray.ConvertTo(gray32, MatType.CV_32F);

        using var background = ColorEnhancementNodeAlgorithms.EstimateIlluminationBackground(gray32, flatFieldImage?.Mat, effectiveEstimator, window, border);

        using var normalized = ColorEnhancementNodeAlgorithms.NormalizeIllumination(
            gray32, background, minimum, operation, target, out var floorHitCount);

        using var output = new Mat();
        normalized.ConvertTo(output, MatType.CV_8U);
        cancellationToken.ThrowIfCancellationRequested();

        // Measure non-uniformity before & after on low-frequency background
        var nonUniformityBefore = ColorEnhancementNodeAlgorithms.MeasureNonUniformity(background);
        using var output32 = new Mat();
        output.ConvertTo(output32, MatType.CV_32F);
        var nonUniformityAfter = ColorEnhancementNodeAlgorithms.MeasureBoxSmoothedNonUniformity(output32, window, border);

        var (distBeforeJson, beforeMean) = SummarizeDistribution(gray);
        var (distAfterJson, _) = SummarizeDistribution(output);
        var illuminationDrift = referenceMean > 0 ? (beforeMean - referenceMean) / referenceMean : 0d;

        var result = DefectNodeHelpers.ImageResult(output.Clone(), new()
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
