using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using System.Text.Json;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class DynamicThresholdNode : IVisionNodeExecutor
{
    public string Type => "image.dynamicThreshold";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var (source, scoped) = RegionNodeHelpers.Source(context);
        if (source.Width < 1 || source.Height < 1) throw new InvalidOperationException("image.dynamicThreshold requires a non-empty image.");
        var offset = DefectNodeHelpers.Positive(node, "offset", 10);
        var polarity = (node.GetString("polarity", "both") ?? "both").Trim().ToLowerInvariant();
        if (polarity is not ("bright" or "dark" or "both")) throw new InvalidOperationException("image.dynamicThreshold polarity must be bright, dark or both.");
        var window = ResultFileWriter.Integer(node, "windowSize", 31, 3, 255);
        var autoWindow = node.GetBool("autoWindowSize", false);
        var suggestedWindow = SuggestWindow(source.Width, source.Height);
        if (autoWindow) window = suggestedWindow;
        if (window is < 3 or > 255) throw new InvalidOperationException("image.dynamicThreshold windowSize must be between 3 and 255.");
        if (window % 2 == 0) throw new InvalidOperationException("image.dynamicThreshold windowSize must be odd.");
        if (window > Math.Min(source.Width, source.Height)) throw new InvalidOperationException($"image.dynamicThreshold windowSize must not exceed the smallest image dimension ({Math.Min(source.Width, source.Height)}).");

        var rawBackgroundMode = node.GetString("backgroundMode", "mean") ?? "mean";
        var backgroundMode = NormalizeBackgroundMode(rawBackgroundMode);
        var requestedBackgroundSourceMode = (node.GetString("backgroundSourceMode", "realtime") ?? "realtime").Trim().ToLowerInvariant();
        if (requestedBackgroundSourceMode is not ("realtime" or "fixed"))
            throw new InvalidOperationException("image.dynamicThreshold backgroundSourceMode must be realtime or fixed.");
        var modelBackgroundPath = node.GetString("modelBackgroundPath", "") ?? "";

        var minimumArea = node.GetDouble("minArea", 0);
        if (!double.IsFinite(minimumArea) || minimumArea < 0) throw new InvalidOperationException("minArea must be finite and non-negative.");
        var stdDevFactor = node.GetDouble("stdDevFactor", 3);
        if (!double.IsFinite(stdDevFactor) || stdDevFactor is < 0 or > 20)
            throw new InvalidOperationException("image.dynamicThreshold stdDevFactor must be finite in 0..20.");
        var sauvolaK = node.GetDouble("sauvolaK", 0.2);
        if (!double.IsFinite(sauvolaK) || sauvolaK is < 0 or > 1)
            throw new InvalidOperationException("image.dynamicThreshold sauvolaK must be finite in 0..1.");
        var sauvolaR = node.GetDouble("sauvolaR", 128);
        if (!double.IsFinite(sauvolaR) || sauvolaR <= 0 || sauvolaR > 65535)
            throw new InvalidOperationException("image.dynamicThreshold sauvolaR must be finite in (0, 65535].");
        var rollingBallRadius = ResultFileWriter.Integer(node, "rollingBallRadius", 0, 0, 2000);
        if (rollingBallRadius > Math.Max(source.Width, source.Height))
            throw new InvalidOperationException($"image.dynamicThreshold rollingBallRadius must not exceed the largest image dimension ({Math.Max(source.Width, source.Height)}).");
        var polynomialDegree = ResultFileWriter.Integer(node, "polynomialDegree", 2, 1, 3);

        var regionThresholdsJson = node.GetString("regionThresholdsJson", "") ?? "";
        var maxTargetWindowRatio = node.GetDouble("maxTargetWindowRatio", 0.6);
        if (!double.IsFinite(maxTargetWindowRatio) || maxTargetWindowRatio is < 0.1 or > 1.0)
            throw new InvalidOperationException("image.dynamicThreshold maxTargetWindowRatio must be finite in 0.1..1.0.");
        var windowDistortionPolicy = ResultFileWriter.Choice(node, "windowDistortionPolicy", "warn", "warn", "fail");

        using var image = DefectNodeHelpers.Gray(source, true);
        using var domain = DefectNodeHelpers.Domain(image, source.Width, source.Height, scoped, context);
        var suppliedRegion = context.TryGetValue("region", out var regionValue) ? regionValue.Require<VisionRegion>("region") : null;

        var backgroundWarnings = new List<string>();
        Mat? suppliedBackground = null;
        Mat? medianBackground = null;
        try
        {
            string backgroundEstimator;
            string effectiveSourceMode;
            string modelMode;
            if (context.TryGetValue("background", out var backgroundValue))
            {
                var background = backgroundValue.Require<VisionImage>("background");
                DefectNodeHelpers.SameSize(source, background);
                using var backgroundGray = DefectNodeHelpers.Gray(background, true);
                suppliedBackground = JLVisionImages.ToMat(backgroundGray);
                backgroundEstimator = "input";
                effectiveSourceMode = requestedBackgroundSourceMode == "fixed" ? "fixed" : "realtime";
                modelMode = "input";
                if (backgroundMode == "model")
                    backgroundWarnings.Add("background input port is connected; modelBackgroundPath is not used.");
            }
            else if (backgroundMode == "model")
            {
                if (string.IsNullOrWhiteSpace(modelBackgroundPath))
                    throw new InvalidOperationException("image.dynamicThreshold backgroundMode=model requires modelBackgroundPath or a connected background input port.");
                suppliedBackground = LoadModelBackground(source, modelBackgroundPath);
                backgroundEstimator = "fixedModel";
                effectiveSourceMode = "fixed";
                modelMode = "model";
            }
            else if (requestedBackgroundSourceMode == "fixed")
            {
                throw new InvalidOperationException("image.dynamicThreshold backgroundSourceMode=fixed requires a background input port or backgroundMode=model with modelBackgroundPath.");
            }
            else
            {
                effectiveSourceMode = "realtime";
                modelMode = backgroundMode;
                backgroundEstimator = backgroundMode switch
                {
                    "mean" => "localMean",
                    "median" => "localMedian",
                    "gaussian" => "localGaussian",
                    "morphologicalOpening" => "morphologicalOpening",
                    "morphologicalClosing" => "morphologicalClosing",
                    "rollingBall" => "rollingBall",
                    "polynomialSurface" => "polynomialSurface",
                    "localMeanStdDev" => "localMeanStdDev",
                    "sauvola" => "sauvola",
                    _ => throw new InvalidOperationException($"image.dynamicThreshold backgroundMode '{rawBackgroundMode}' is not supported.")
                };
                if (backgroundMode == "median") medianBackground = ComputeMedianBackground(source, window);
            }

            using var grayMat = JLVisionImages.ToMat(image);
            var domainRegion = JLVisionRegions.FromNative(domain, source.Width, source.Height, cancellationToken);
            using var domainMask = JLVisionRegions.Mask(domainRegion);
            using var model = DynamicThresholdAlgorithms.BuildModel(grayMat, domainMask, modelMode,
                window, rollingBallRadius, polynomialDegree, sauvolaK, sauvolaR,
                suppliedBackground, medianBackground, cancellationToken);
            using var thresholds = DynamicThresholdAlgorithms.BuildGlobalThresholds(
                grayMat, domainMask, model, modelMode, offset, polarity, stdDevFactor, cancellationToken);

            var parsedRegions = DynamicThresholdRegionParser.Parse(regionThresholdsJson, source.Width, source.Height, suppliedRegion, polarity);
            var regionReport = new DynamicThresholdRegionReport(parsedRegions.InvalidEntries, parsedRegions.Warnings);
            foreach (var spec in parsedRegions.Specs)
            {
                if (spec.Error is not null || spec.Geometry is null)
                {
                    var reason = spec.Error ?? "missing-geometry";
                    var skippedWarning = spec.Offset is { } skippedOffset
                        ? $"{spec.Name}: offset={skippedOffset:0.###} skipped:{reason}"
                        : $"{spec.Name}: skipped:{reason}";
                    regionReport.Warnings.Add(skippedWarning);
                    continue;
                }
                var geometry = spec.Geometry;
                using var regionMask = geometry.Kind == RegionGeometryKind.Rect
                    ? DynamicThresholdAlgorithms.CreateRectMask(source.Width, source.Height,
                        geometry.Rect.X, geometry.Rect.Y, geometry.Rect.Width, geometry.Rect.Height)
                    : DynamicThresholdAlgorithms.CreateComponentMask(source.Width, source.Height,
                        suppliedRegion!.Components[geometry.ComponentIndex].Runs);
                var regionOffset = spec.Offset ?? 0;
                var stats = DynamicThresholdAlgorithms.ApplyRegionOverride(
                    grayMat, domainMask, model, modelMode, stdDevFactor, thresholds, regionMask,
                    regionOffset, spec.Polarity, spec.Disabled, cancellationToken);
                string warning;
                if (spec.Disabled)
                    warning = spec.Offset is { } disabledOffset
                        ? $"{spec.Name}: offset={disabledOffset:0.###} disabled (region cleared)"
                        : $"{spec.Name}: disabled (region cleared)";
                else
                    warning = $"{spec.Name}: offset={regionOffset:0.###} applied";
                regionReport.AddApplied(spec, geometry.Rect, spec.Disabled, stats, warning);
            }

            var totalPixels = checked((long)source.Width * source.Height);
            var validPixels = DynamicThresholdAlgorithms.CountNonZero(domainMask);
            var excludedPixels = checked(totalPixels - validPixels);
            var rawDefectPixels = (double)DynamicThresholdAlgorithms.CountNonZero(thresholds.DefectMask);
            var rawDefectPixelRatio = validPixels > 0 ? rawDefectPixels / validPixels : 0;
            var targetDiameter = minimumArea > 0 ? 2 * Math.Sqrt(minimumArea / Math.PI) : 0;
            var windowTargetWarning = backgroundEstimator is not ("input" or "fixedModel") && targetDiameter > 0 && targetDiameter >= window * maxTargetWindowRatio
                ? $"targetDiameter~{targetDiameter:0.#}px approaches windowSize={window}px; raise window or the defect may self-absorb into the local background."
                : null;
            var selfAbsorptionRisk = backgroundEstimator is "input" or "fixedModel"
                ? "not-applicable"
                : rawDefectPixelRatio > 0.1 ? "high" : "normal";
            var distortionCount = (windowTargetWarning is not null ? 1 : 0) + (selfAbsorptionRisk == "high" ? 1 : 0);
            if (distortionCount > 0 && windowDistortionPolicy == "fail")
                throw new InvalidOperationException(
                    $"image.dynamicThreshold.windowDistortion: {windowTargetWarning ?? $"selfAbsorptionRisk=high (ratio={rawDefectPixelRatio:P2})"} with windowSize={window}.");
            var outputMode = node.GetString("outputMode", "region") ?? "region";
            var migrationWarning = outputMode == "both" ? null : "outputMode is legacy; region and mask are always emitted together.";

            using var contrast = DynamicThresholdAlgorithms.BuildLocalContrast(grayMat, model);
            using var selectedMask = DynamicThresholdAlgorithms.ApplyInvert(thresholds.DefectMask, domainMask, node.GetBool("invert", false));
            using var filteredMask = DynamicThresholdAlgorithms.FilterMinArea(selectedMask, minimumArea, cancellationToken);
            var region = JlVisionThresholdNodeAlgorithms.MaskToRegion(filteredMask, cancellationToken);
            var result = RegionNodeHelpers.Result(region, cancellationToken);
            var area = result.Outputs.TryGetValue("area", out var a) ? a.Value : null;
            var count = result.Outputs.TryGetValue("count", out var c) ? c.Value : null;
            var finalArea = area is null ? 0d : Convert.ToDouble(area);
            var finalCount = count is null ? 0L : Convert.ToInt64(count);
            var regionStatisticsJson = regionReport.BuildJson(offset, polarity, backgroundEstimator,
                thresholds.GlobalDetectedPixels, (long)Math.Round(rawDefectPixels), finalArea, finalCount);

            var bgStats = DynamicThresholdAlgorithms.IntensityStatistics(model.Background, domainMask, cancellationToken);
            var noiseStats = DynamicThresholdAlgorithms.IntensityStatistics(model.LocalStd, domainMask, cancellationToken);
            var contrastStats = DynamicThresholdAlgorithms.IntensityStatistics(contrast, domainMask, cancellationToken);
            var warningCount = backgroundWarnings.Count + regionReport.Warnings.Count;
            var diag = NodeCompletionGuards.BuildDiagnostics(Type, NodeCompletionGuards.DiagnosticsLevel(node), warningCount, 1,
                new (string Key, object? Value)[]
                {
                    ("backgroundMode", backgroundMode), ("backgroundModeRequested", rawBackgroundMode),
                    ("backgroundModeEffective", modelMode), ("backgroundAlgorithm", modelMode),
                    ("backgroundSourceMode", effectiveSourceMode), ("backgroundSourceModeRequested", requestedBackgroundSourceMode),
                    ("backgroundEstimator", backgroundEstimator), ("backgroundEstimatorDetail", model.Detail),
                    ("backgroundSource", backgroundEstimator),
                    ("backgroundWindow", window), ("stdDevFactor", stdDevFactor), ("sauvolaK", sauvolaK), ("sauvolaR", sauvolaR),
                    ("rollingBallRadius", rollingBallRadius), ("polynomialDegree", polynomialDegree),
                    ("backgroundWarnings", backgroundWarnings),
                    ("backgroundMin", bgStats.Min), ("backgroundMax", bgStats.Max), ("backgroundMean", bgStats.Mean),
                    ("noiseMin", noiseStats.Min), ("noiseMax", noiseStats.Max), ("noiseMean", noiseStats.Mean),
                    ("localContrastMin", contrastStats.Min), ("localContrastMax", contrastStats.Max), ("localContrastMean", contrastStats.Mean),
                    ("invert", node.GetBool("invert", false)), ("minArea", minimumArea), ("offset", offset), ("polarity", polarity),
                    ("windowSize", window), ("autoWindowSize", autoWindow), ("suggestedWindowSize", suggestedWindow),
                    ("maxTargetWindowRatio", maxTargetWindowRatio), ("windowDistortionPolicy", windowDistortionPolicy),
                    ("area", area), ("count", count), ("width", source.Width), ("height", source.Height),
                    ("validPixelCount", validPixels), ("excludedPixelCount", excludedPixels),
                    ("rawDefectPixelCount", Math.Round(rawDefectPixels, 1)), ("rawDefectPixelRatio", Math.Round(rawDefectPixelRatio, 6)),
                    ("defectPixelCount", Math.Round(rawDefectPixels, 1)),
                    ("globalDefectPixelCount", thresholds.GlobalDetectedPixels),
                    ("globalThresholdMin", thresholds.GlobalMinThreshold), ("globalThresholdMax", thresholds.GlobalMaxThreshold), ("globalThresholdMean", thresholds.GlobalMeanThreshold),
                    ("regionOverrideCount", regionReport.AppliedCount + regionReport.DisabledCount),
                    ("appliedRegionCount", regionReport.AppliedCount), ("disabledRegionCount", regionReport.DisabledCount),
                    ("skippedRegionCount", regionReport.SkippedCount),
                    ("selfAbsorptionRisk", selfAbsorptionRisk), ("windowTargetWarning", windowTargetWarning),
                    ("regionThresholdWarnings", regionReport.Warnings),
                    ("effectiveThresholdMapSource", polarity == "dark" ? "thresholdMapDark" : "thresholdMapBright"),
                    ("domainOrder", "image/domain/region-intersection-before-local-background"),
                    ("outputMode", "region+mask"), ("migrationWarning", migrationWarning)
                });
            var outputs = new Dictionary<string, VisionValue>(result.Outputs)
            {
                ["diagnostics"] = VisionValue.String(diag),
                ["backgroundImage"] = ImageOutput(model.Background, source),
                ["thresholdMapBright"] = ImageOutput(thresholds.Bright, source),
                ["thresholdMapDark"] = ImageOutput(thresholds.Dark, source),
                ["thresholdMap"] = ImageOutput(thresholds.Effective, source),
                ["effectiveThresholdMap"] = ImageOutput(thresholds.Effective, source),
                ["noiseMap"] = ImageOutput(model.LocalStd, source),
                ["localContrastMap"] = ImageOutput(contrast, source),
                ["regionStatisticsJson"] = VisionValue.String(regionStatisticsJson),
                ["defectPixelCount"] = VisionValue.Integer((long)Math.Round(rawDefectPixels)),
                ["suggestedWindowSize"] = VisionValue.Integer(suggestedWindow),
                ["backgroundMode"] = VisionValue.String(backgroundMode),
                ["backgroundSourceMode"] = VisionValue.String(effectiveSourceMode)
            };
            var maskImage = outputs["image"].Require<VisionImage>("image");
            maskImage.InheritMetadataFrom(source);
            outputs["mask"] = VisionValue.Image(maskImage.CloneOwned());
            var summary = new Dictionary<string, object?>(result.Summary)
            {
                ["offset"] = offset, ["polarity"] = polarity, ["backgroundSource"] = backgroundEstimator,
                ["backgroundEstimator"] = backgroundEstimator, ["backgroundEstimatorDetail"] = model.Detail,
                ["backgroundMode"] = backgroundMode, ["backgroundModeEffective"] = modelMode,
                ["backgroundAlgorithm"] = modelMode, ["backgroundSourceMode"] = effectiveSourceMode,
                ["requestedBackgroundSourceMode"] = requestedBackgroundSourceMode,
                ["windowSize"] = window, ["autoWindowSize"] = autoWindow, ["suggestedWindowSize"] = suggestedWindow,
                ["rawDefectPixelRatio"] = Math.Round(rawDefectPixelRatio, 6), ["selfAbsorptionRisk"] = selfAbsorptionRisk,
                ["defectPixelCount"] = (long)Math.Round(rawDefectPixels),
                ["windowTargetWarning"] = windowTargetWarning,
                ["diagnostics"] = diag,
                ["validPixelCount"] = validPixels, ["excludedPixelCount"] = excludedPixels,
                ["effectiveOutputMode"] = "region+mask", ["migrationWarning"] = migrationWarning,
                ["regionThresholdWarnings"] = regionReport.Warnings,
                ["regionStatisticsJson"] = regionStatisticsJson,
                ["appliedRegionCount"] = regionReport.AppliedCount,
                ["disabledRegionCount"] = regionReport.DisabledCount,
                ["skippedRegionCount"] = regionReport.SkippedCount
            };
            return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
        }
        finally
        {
            suppliedBackground?.Dispose();
            medianBackground?.Dispose();
        }
    }

    private static VisionValue ImageOutput(Mat mat, VisionImage source)
    {
        var image = VisionImage.Own(mat.Clone());
        image.InheritMetadataFrom(source);
        return VisionValue.Image(image);
    }

    private static Mat LoadModelBackground(VisionImage source, string modelPath)
    {
        if (!File.Exists(modelPath))
            throw new InvalidOperationException($"image.dynamicThreshold modelBackgroundPath not found: {modelPath}");
        using var modelMat = Cv2.ImRead(modelPath, ImreadModes.Grayscale);
        if (modelMat.Empty())
            throw new InvalidOperationException($"image.dynamicThreshold modelBackgroundPath is not a readable image: {modelPath}");
        if (modelMat.Width != source.Width || modelMat.Height != source.Height)
            throw new InvalidOperationException($"image.dynamicThreshold modelBackgroundPath dimensions must match source image ({source.Width}x{source.Height}); got {modelMat.Width}x{modelMat.Height}.");
        return DynamicThresholdAlgorithms.ToFloat32(modelMat);
    }

    private static Mat ComputeMedianBackground(VisionImage source, int window)
    {
        using var native = JLVisionImages.FromMat(source.Mat);
        using var channels = native.CountChannels();
        using var gray = channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray();
        using var median = gray.MedianRect(window, window);
        using var medianMat = JLVisionImages.ToMat(median);
        return DynamicThresholdAlgorithms.ToFloat32(medianMat);
    }

    private static string NormalizeBackgroundMode(string raw)
    {
        var value = raw.Trim().ToLowerInvariant();
        return value switch
        {
            "mean" or "localmean" => "mean",
            "median" or "localmedian" => "median",
            "gaussian" or "gaussianblur" => "gaussian",
            "morphologicalopening" or "morphological_opening" or "morphopen" or "opening" or "open" => "morphologicalOpening",
            "morphologicalclosing" or "morphological_closing" or "morphclose" or "closing" or "close" => "morphologicalClosing",
            "rollingball" or "rolling_ball" or "rolling-ball" => "rollingBall",
            "polynomialsurface" or "polynomial_surface" or "polynomial" or "surface" => "polynomialSurface",
            "localmeanstddev" or "local_mean_stddev" or "meanstddev" or "localmeanstd" or "local_mean_plus_stddev" => "localMeanStdDev",
            "sauvola" => "sauvola",
            "model" => "model",
            _ => throw new InvalidOperationException($"image.dynamicThreshold backgroundMode '{raw}' is not supported. Supported: mean, median, gaussian, morphologicalOpening, morphologicalClosing, rollingBall, polynomialSurface, localMeanStdDev, sauvola, model.")
        };
    }

    private static int SuggestWindow(int width, int height)
    {
        var minDim = Math.Min(width, height);
        var suggestion = Math.Clamp((minDim / 8) | 1, 5, 63);
        return suggestion % 2 == 0 ? suggestion + 1 : suggestion;
    }
}
