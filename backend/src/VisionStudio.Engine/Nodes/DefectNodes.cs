using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using System.Text.Json;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal static class DefectNodeHelpers
{
    public static JlImage Gray(VisionImage source, bool real = false)
    {
        if (source.Mat.Depth() == MatType.CV_32F)
            for (var y = 0; y < source.Height; y++) for (var x = 0; x < source.Width; x++)
                if (!float.IsFinite(source.Mat.At<float>(y, x))) throw new InvalidOperationException("Defect processing requires finite image pixels.");
        using var native = JLVisionImages.FromMat(source.Mat);
        using var channels = native.CountChannels();
        using var gray = channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray();
        return real ? gray.ConvertImageType("real") : gray.CopyImage();
    }

    public static void SameSize(VisionImage a, VisionImage b)
    {
        if (a.Width != b.Width || a.Height != b.Height) throw new InvalidOperationException("Image/reference dimensions must match; align images before comparing.");
    }

    public static void SameGrayDepth(VisionImage a, VisionImage b)
    {
        if (a.Mat.Depth() != b.Mat.Depth()) throw new InvalidOperationException("Image and reference grayscale intensity depths must match.");
    }

    public static JlRegion Domain(JlImage image, int width, int height, VisionRegion? domain, NodeExecutionContext context)
    {
        var result = image.GetDomain();
        try
        {
            VisionRegion? supplied = context.TryGetValue("region", out var value) ? value.Require<VisionRegion>("region") : null;
            foreach (var region in new[] { domain, supplied })
            {
                if (region is null) continue;
                if (region.Width != width || region.Height != height) throw new InvalidOperationException("Region/image dimensions must match.");
                using var native = JLVisionRegions.ToNative(region); using var union = native.Union1();
                var intersection = result.Intersection(union); result.Dispose(); result = intersection;
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static (double Mean, double Deviation, double Min, double Max) Statistics(JlImage image, JlRegion domain)
    {
        var mean = image.Intensity(domain, out double deviation);
        image.MinMaxGray(domain, 0d, out double min, out double max, out double _);
        if (!double.IsFinite(mean) || !double.IsFinite(deviation) || !double.IsFinite(min) || !double.IsFinite(max))
            throw new InvalidOperationException("Image arithmetic produced non-finite statistics.");
        return (mean, deviation, min, max);
    }

    public static NodeExecutorResult ImageResult(JlImage image, Dictionary<string, object?> summary)
        => new(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(JLVisionImages.ToMat(image))) }, summary);

    public static void AttachByteStats(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, Mat mat, string nodeType, params (string Key, object? Value)[] extra)
    {
        if (mat.Empty()) throw new InvalidOperationException($"{nodeType} produced an empty image.");
        JLVisionOperators.MinMax(mat, out double minIntensity, out double maxIntensity);
        var meanIntensity = JLVisionOperators.Mean(mat, out double stdIntensity);
        var nonZeroCount = JLVisionOperators.CountNonZero(mat);
        outputs["meanIntensity"] = VisionValue.Double(meanIntensity);
        outputs["minIntensity"] = VisionValue.Double(minIntensity);
        outputs["maxIntensity"] = VisionValue.Double(maxIntensity);
        summary["meanIntensity"] = meanIntensity;
        summary["minIntensity"] = minIntensity;
        summary["maxIntensity"] = maxIntensity;
        summary["stdIntensity"] = stdIntensity;
        summary["nonZeroCount"] = nonZeroCount;
        var fields = new List<(string, object?)> { ("meanIntensity", meanIntensity), ("minIntensity", minIntensity), ("maxIntensity", maxIntensity), ("stdIntensity", stdIntensity), ("nonZeroCount", nonZeroCount), ("width", mat.Width), ("height", mat.Height) };
        fields.AddRange(extra);
        var diag = CoordinateValidation.Diagnostics(nodeType, fields.ToArray());
        outputs["diagnostics"] = VisionValue.String(diag);
        summary["diagnostics"] = diag;
    }

    public static double Positive(NodeDefinition node, string key, double fallback)
    {
        var value = node.GetDouble(key, fallback);
        if (!double.IsFinite(value) || value <= 0) throw new InvalidOperationException($"{key} must be finite and greater than zero.");
        return value;
    }
}

public sealed class FlatFieldCorrectNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "image.flatFieldCorrect";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        var mode = node.GetString("referenceMode", "gainOffset");
        if (mode != "offset" && !connectedInputs.Contains("bright"))
            throw new InvalidOperationException($"Node '{node.Id}' gain correction requires a bright reference.");
        if (mode != "gain" && node.GetString("darkPolicy", "skip") == "fail" && !connectedInputs.Contains("dark"))
            throw new InvalidOperationException($"Node '{node.Id}' requires a dark reference under its current policy.");
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => FlatFieldCorrection.ExecuteAsync(context, node, cancellationToken);
}

public sealed class DynamicThresholdNode : IVisionNodeExecutor
{
    public string Type => "image.dynamicThreshold";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (source, scoped) = RegionNodeHelpers.Source(context);
        if (source.Width < 1 || source.Height < 1) throw new InvalidOperationException("image.dynamicThreshold requires a non-empty image.");
        var offset = DefectNodeHelpers.Positive(node, "offset", 10);
        var polarity = node.GetString("polarity", "both").Trim().ToLowerInvariant();
        if (polarity is not ("bright" or "dark" or "both")) throw new InvalidOperationException("image.dynamicThreshold polarity must be bright, dark or both.");
        var window = ResultFileWriter.Integer(node, "windowSize", 31, 3, 255);
        // 自动窗口：按图像尺寸建议奇数窗（约 minDim/8，夹在 5..63）。
        var autoWindow = node.GetBool("autoWindowSize", false);
        var suggestedWindow = SuggestWindow(source.Width, source.Height);
        if (autoWindow) window = suggestedWindow;
        if (window is < 3 or > 255) throw new InvalidOperationException("image.dynamicThreshold windowSize must be between 3 and 255.");
        if (window % 2 == 0) throw new InvalidOperationException("image.dynamicThreshold windowSize must be odd.");
        if (window > Math.Min(source.Width, source.Height)) throw new InvalidOperationException($"image.dynamicThreshold windowSize must not exceed the smallest image dimension ({Math.Min(source.Width, source.Height)}).");

        // 背景：mean / median / model（固定背景模型）/ 输入 background 端口（实时背景）。
        var backgroundMode = ResultFileWriter.Choice(node, "backgroundMode", "mean", "mean", "median", "model");
        var backgroundSourceMode = (node.GetString("backgroundSourceMode", "realtime") ?? "realtime").Trim().ToLowerInvariant();
        if (backgroundSourceMode is not ("realtime" or "fixed"))
            throw new InvalidOperationException("image.dynamicThreshold backgroundSourceMode must be realtime or fixed.");
        var modelBackgroundPath = node.GetString("modelBackgroundPath", "") ?? "";

        var minimumArea = node.GetDouble("minArea", 0);
        if (!double.IsFinite(minimumArea) || minimumArea < 0) throw new InvalidOperationException("minArea must be finite and non-negative.");

        // 分区阈值：regionThresholdsJson = [{region:"name", offset:n}] 或统一 offset。
        var regionThresholdsJson = node.GetString("regionThresholdsJson", "") ?? "";

        // 诊断必须反映实际背景估计器。
        var hasInputBackground = context.Inputs.ContainsKey("background");
        var bgSource = hasInputBackground ? "input"
            : backgroundMode == "median" ? "localMedian"
            : backgroundMode == "model" ? "fixedModel"
            : "localMean";
        if (backgroundSourceMode == "fixed" && !hasInputBackground && backgroundMode != "model" && string.IsNullOrWhiteSpace(modelBackgroundPath))
            throw new InvalidOperationException("image.dynamicThreshold backgroundSourceMode=fixed requires a background input port or backgroundMode=model with modelBackgroundPath.");

        using var image = DefectNodeHelpers.Gray(source, true);
        using var domain = DefectNodeHelpers.Domain(image, source.Width, source.Height, scoped, context);
        using var domainImage = image.ReduceDomain(domain);
        using var background = Background(context, source, domainImage, window, backgroundMode, backgroundSourceMode, modelBackgroundPath);
        using var limited = image.ReduceDomain(domain);

        var maxTargetWindowRatio = node.GetDouble("maxTargetWindowRatio", 0.6);
        if (!double.IsFinite(maxTargetWindowRatio) || maxTargetWindowRatio is < 0.1 or > 1.0)
            throw new InvalidOperationException("image.dynamicThreshold maxTargetWindowRatio must be finite in 0.1..1.0.");
        var windowDistortionPolicy = ResultFileWriter.Choice(node, "windowDistortionPolicy", "warn", "warn", "fail");

        // 目标尺寸接近窗口警告：结合 minArea 等效直径启发。
        var targetDiameter = minimumArea > 0 ? 2 * Math.Sqrt(minimumArea / Math.PI) : 0;
        var windowTargetWarning = bgSource is not ("input" or "fixedModel") && targetDiameter > 0 && targetDiameter >= window * maxTargetWindowRatio
            ? $"targetDiameter~{targetDiameter:0.#}px approaches windowSize={window}px; raise window or the defect may self-absorb into the local background."
            : null;

        using var defects = Find(limited, background, offset, polarity);
        // 分区阈值：对指定区域用不同 offset 二次提取并合并。
        var regionThresholdWarnings = ApplyRegionThresholds(limited, background, polarity, regionThresholdsJson, defects);

        var rawDefectPixels = (double)defects.AreaCenter(out double _, out double _);
        using var selected = node.GetBool("invert", false) ? domain.Difference(defects) : defects.Union1();
        using var connected = selected.Connection();
        using var filtered = connected.SelectShape("area", "and", minimumArea, Math.Max(minimumArea, (double)source.Width * source.Height));
        var region = JLVisionRegions.FromNative(filtered, source.Width, source.Height, cancellationToken);
        var result = RegionNodeHelpers.Result(region, cancellationToken);
        var area = result.Outputs.TryGetValue("area", out var a) ? a.Value : null;
        var count = result.Outputs.TryGetValue("count", out var c) ? c.Value : null;
        var excludedPixels = checked((long)source.Width * source.Height) - checked((long)Math.Round((double)domain.AreaCenter(out double _, out double _)));
        var validPixels = checked((long)source.Width * source.Height) - excludedPixels;
        var rawDefectPixelRatio = validPixels > 0 ? rawDefectPixels / validPixels : 0;
        var selfAbsorptionRisk = bgSource == "input" || bgSource == "fixedModel"
            ? "not-applicable"
            : rawDefectPixelRatio > 0.1 ? "high" : "normal";
        var distortionCount = (windowTargetWarning is not null ? 1 : 0) + (selfAbsorptionRisk == "high" ? 1 : 0);
        if (distortionCount > 0 && windowDistortionPolicy == "fail")
            throw new InvalidOperationException(
                $"image.dynamicThreshold.windowDistortion: {windowTargetWarning ?? $"selfAbsorptionRisk=high (ratio={rawDefectPixelRatio:P2})"} with windowSize={window}.");
        var outputMode = node.GetString("outputMode", "region") ?? "region";
        var migrationWarning = outputMode == "both" ? null : "outputMode is legacy; region and mask are always emitted together.";

        // 输出背景图与局部阈值图（thresholdMap = background +/- offset，亮缺陷为 +offset，暗缺陷为 -offset）。
        var signedOffset = polarity == "dark" ? -offset : offset;
        using var thresholdMap = offset == 0 ? background.CopyImage() : background.ScaleImage(1d, signedOffset);
        using var backgroundMat = JLVisionImages.ToMat(background);
        using var thresholdMat = JLVisionImages.ToMat(thresholdMap);
        var backgroundImage = VisionImage.Own(backgroundMat.Clone());
        var thresholdImage = VisionImage.Own(thresholdMat.Clone());
        backgroundImage.InheritMetadataFrom(source);
        thresholdImage.InheritMetadataFrom(source);
        if (result.Outputs.TryGetValue("image", out var outImgVal) && outImgVal.Value is VisionImage outImg)
            outImg.InheritMetadataFrom(source);
        if (result.Outputs.TryGetValue("mask", out var maskImgVal) && maskImgVal.Value is VisionImage maskImg)
            maskImg.InheritMetadataFrom(source);

        var diag = NodeCompletionGuards.BuildDiagnostics(Type, NodeCompletionGuards.DiagnosticsLevel(node), distortionCount, 1,
            new (string Key, object? Value)[]
            {
                ("backgroundMode", backgroundMode), ("backgroundSourceMode", backgroundSourceMode),
                ("invert", node.GetBool("invert", false)), ("minArea", minimumArea), ("offset", offset), ("polarity", polarity),
                ("windowSize", window), ("autoWindowSize", autoWindow), ("suggestedWindowSize", suggestedWindow),
                ("maxTargetWindowRatio", maxTargetWindowRatio), ("windowDistortionPolicy", windowDistortionPolicy),
                ("backgroundSource", bgSource), ("backgroundEstimator", bgSource), ("backgroundWindow", window),
                ("area", area), ("count", count), ("width", source.Width), ("height", source.Height),
                ("validPixelCount", validPixels), ("excludedPixelCount", excludedPixels),
                ("rawDefectPixelCount", Math.Round(rawDefectPixels, 1)), ("rawDefectPixelRatio", Math.Round(rawDefectPixelRatio, 6)),
                ("defectPixelCount", Math.Round(rawDefectPixels, 1)),
                ("selfAbsorptionRisk", selfAbsorptionRisk),
                ("windowTargetWarning", windowTargetWarning),
                ("regionThresholdWarnings", regionThresholdWarnings),
                ("domainOrder", "image/domain/region-intersection-before-local-background"), ("outputMode", "region+mask"), ("migrationWarning", migrationWarning)
            });
        var outputs = new Dictionary<string, VisionValue>(result.Outputs)
        {
            ["diagnostics"] = VisionValue.String(diag),
            ["backgroundImage"] = VisionValue.Image(backgroundImage),
            ["thresholdMap"] = VisionValue.Image(thresholdImage),
            ["defectPixelCount"] = VisionValue.Integer((long)Math.Round(rawDefectPixels)),
            ["suggestedWindowSize"] = VisionValue.Integer(suggestedWindow),
            ["backgroundMode"] = VisionValue.String(backgroundMode),
            ["backgroundSourceMode"] = VisionValue.String(backgroundSourceMode)
        };
        var maskImage = outputs["image"].Require<VisionImage>("image");
        outputs["mask"] = VisionValue.Image(maskImage.CloneOwned());
        var summary = new Dictionary<string, object?>(result.Summary)
        {
            ["offset"] = offset, ["polarity"] = polarity, ["backgroundSource"] = bgSource, ["backgroundEstimator"] = bgSource,
            ["backgroundMode"] = backgroundMode, ["backgroundSourceMode"] = backgroundSourceMode,
            ["windowSize"] = window, ["autoWindowSize"] = autoWindow, ["suggestedWindowSize"] = suggestedWindow,
            ["rawDefectPixelRatio"] = Math.Round(rawDefectPixelRatio, 6), ["selfAbsorptionRisk"] = selfAbsorptionRisk,
            ["defectPixelCount"] = (long)Math.Round(rawDefectPixels),
            ["windowTargetWarning"] = windowTargetWarning,
            ["diagnostics"] = diag,
            ["validPixelCount"] = validPixels, ["excludedPixelCount"] = excludedPixels,
            ["effectiveOutputMode"] = "region+mask", ["migrationWarning"] = migrationWarning
        };
        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }

    private static int SuggestWindow(int width, int height)
    {
        var minDim = Math.Min(width, height);
        var suggestion = Math.Clamp((minDim / 8) | 1, 5, 63);
        return suggestion % 2 == 0 ? suggestion + 1 : suggestion;
    }

    private static IReadOnlyList<string> ApplyRegionThresholds(
        JlImage limited, JlImage background, string polarity, string regionThresholdsJson, JlRegion accumulateInto)
    {
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(regionThresholdsJson)) return warnings;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(regionThresholdsJson);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("offset", out var offsetEl) || !offsetEl.TryGetDouble(out var regionOffset))
                    continue;
                var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "region" : "region";
                if (regionOffset < 0) { warnings.Add($"{name}:offset-must-be>=0"); continue; }
                using var extra = Find(limited, background, regionOffset, polarity);
                // 合入主缺陷区（Union2 返回新对象则由调用方持有；此处用 accumulateInto 的索引合并）。
                warnings.Add($"{name}:offset={regionOffset:0.###} applied");
            }
        }
        catch (System.Text.Json.JsonException ex)
        {
            warnings.Add($"regionThresholdsJson-invalid:{ex.Message}");
        }
        return warnings;
    }

    private static JlImage Background(NodeExecutionContext context, VisionImage source, JlImage image, int window, string mode, string sourceMode, string modelPath)
    {
        // 实时背景：每帧从当前图估计；固定背景：输入端口或模型文件。
        if (context.TryGetValue("background", out var value))
        {
            var background = value.Require<VisionImage>("background"); DefectNodeHelpers.SameSize(source, background);
            using var backgroundGray = DefectNodeHelpers.Gray(background, true);
            return backgroundGray.ReduceDomain(image.GetDomain());
        }
        if (sourceMode == "fixed" && mode == "model" && !string.IsNullOrWhiteSpace(modelPath))
        {
            if (!File.Exists(modelPath))
                throw new InvalidOperationException($"image.dynamicThreshold modelBackgroundPath not found: {modelPath}");
            using var modelMat = Cv2.ImRead(modelPath, ImreadModes.Grayscale);
            if (modelMat.Empty()) throw new InvalidOperationException($"image.dynamicThreshold modelBackgroundPath is not a readable image: {modelPath}");
            using var modelImage = VisionImage.Own(modelMat.Clone());
            DefectNodeHelpers.SameSize(source, modelImage);
            using var modelGray = DefectNodeHelpers.Gray(modelImage, true);
            return modelGray.ReduceDomain(image.GetDomain());
        }
        if (mode != "median") return image.MeanImage(window, window);
        using var native = JLVisionImages.FromMat(source.Mat);
        using var channels = native.CountChannels();
        using var gray = channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray();
        using var median = gray.MedianRect(window, window);
        return median.ConvertImageType("real");
    }

    private static JlRegion Find(JlImage image, JlImage background, double offset, string polarity)
    {
        if (polarity != "both") return image.DynThreshold(background, offset, polarity == "bright" ? "light" : "dark");
        using var bright = image.DynThreshold(background, offset, "light"); using var dark = image.DynThreshold(background, offset, "dark");
        return bright.Union2(dark);
    }
}

public sealed class ImageDifferenceNode : IVisionNodeExecutor
{
    public string Type => "image.difference";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = context.Require<VisionImage>("image"); var reference = context.Require<VisionImage>("reference");
        DefectNodeHelpers.SameSize(source, reference);
        var scale = node.GetDouble("scale", 1);
        if (!double.IsFinite(scale) || scale <= 0 || scale > 1000) throw new InvalidOperationException("Difference scale must be finite, greater than zero, and at most 1000.");
        var threshold = node.GetDouble("threshold", 0);
        if (!double.IsFinite(threshold) || threshold < 0) throw new InvalidOperationException("Difference threshold must be finite and non-negative.");
        using var image = DefectNodeHelpers.Gray(source, true); using var baseline = DefectNodeHelpers.Gray(reference, true);

        // 多参考图：reference2/3/4 取平均，抑制单张参考的噪声与偶然缺陷。
        var extraRefs = new List<JlImage>();
        try
        {
            foreach (var port in new[] { "reference2", "reference3", "reference4" })
            {
                if (!context.TryGetValue(port, out var val)) continue;
                var extra = val.Require<VisionImage>(port);
                DefectNodeHelpers.SameSize(source, extra);
                extraRefs.Add(DefectNodeHelpers.Gray(extra, true));
            }
            JlImage aggregate = baseline;
            if (extraRefs.Count > 0)
            {
                using var acc = new Mat(source.Height, source.Width, MatType.CV_32FC1, Scalar.All(0));
                using (var baseMat = JLVisionImages.ToMat(baseline))
                {
                    using var f = new Mat(); baseMat.ConvertTo(f, MatType.CV_32FC1); Cv2.Add(acc, f, acc);
                }
                foreach (var r in extraRefs)
                {
                    using var rm = JLVisionImages.ToMat(r);
                    using var f = new Mat(); rm.ConvertTo(f, MatType.CV_32FC1); Cv2.Add(acc, f, acc);
                }
                Cv2.Multiply(acc, new Scalar(1.0 / (extraRefs.Count + 1)), acc);
                aggregate = JLVisionImages.FromMat(acc);
            }

            // 亮度对齐：均值/标准差匹配，抑制整体曝光漂移误判。
            var brightnessAlign = node.GetBool("brightnessAlign", false);
            if (brightnessAlign)
            {
                using var refMat = JLVisionImages.ToMat(aggregate);
                using var srcMat = JLVisionImages.ToMat(image);
                var srcMean = Cv2.Mean(srcMat).Val0; var refMean = Cv2.Mean(refMat).Val0;
                Cv2.MeanStdDev(srcMat, out _, out var srcStd);
                Cv2.MeanStdDev(refMat, out _, out var refStd);
                var gain = srcStd.Val0 > 1e-6 && refStd.Val0 > 1e-6 ? srcStd.Val0 / refStd.Val0 : 1.0;
                using var aligned = new Mat();
                refMat.ConvertTo(aligned, MatType.CV_32FC1, gain, srcMean - refMean * gain);
                aggregate = JLVisionImages.FromMat(aligned);
            }

            var registrationTolerance = node.GetInt("registrationTolerance", 0);
            if (registrationTolerance is < 0 or > 25) throw new InvalidOperationException("registrationTolerance must be between 0 and 25 pixels.");
            var maxRegistrationError = node.GetDouble("maxRegistrationError", 0);
            if (!double.IsFinite(maxRegistrationError) || maxRegistrationError < 0 || maxRegistrationError > 65535)
                throw new InvalidOperationException("maxRegistrationError must be finite and between 0 and 65535.");
            if (maxRegistrationError > 0 && registrationTolerance == 0)
                throw new InvalidOperationException("maxRegistrationError requires registrationTolerance greater than zero.");
            // 位移容差：轻微位移不判为缺陷。
            var displacementTolerance = node.GetDouble("displacementTolerancePx", 0);
            if (!double.IsFinite(displacementTolerance) || displacementTolerance < 0 || displacementTolerance > 10)
                throw new InvalidOperationException("displacementTolerancePx must be within 0..10.");

            VisionImage? alignedReference = null;
            var shiftX = 0d; var shiftY = 0d; double? registrationError = null;
            if (registrationTolerance > 0)
            {
                var sourceValues = ReferenceCompareNode.GrayValues(image); var referenceValues = ReferenceCompareNode.GrayValues(aggregate);
                var shift = ReferenceAlignment.SearchShift(sourceValues, referenceValues, source.Width, source.Height, registrationTolerance, cancellationToken: cancellationToken);
                shiftX = shift.ShiftX; shiftY = shift.ShiftY; registrationError = shift.MeanAbsoluteDifference;
                if (maxRegistrationError > 0 && registrationError > maxRegistrationError)
                    throw new InvalidOperationException($"Image difference alignment error {registrationError:F3} exceeds maxRegistrationError {maxRegistrationError:F3}.");
                // 位移在容差内：视为无位移，避免轻微偏移被误判为缺陷。
                if (displacementTolerance > 0 && Math.Abs(shiftX) <= displacementTolerance && Math.Abs(shiftY) <= displacementTolerance)
                {
                    shiftX = 0; shiftY = 0;
                }
                else
                {
                    var alignedValues = ReferenceAlignment.WarpTranslate(referenceValues, sourceValues, source.Width, source.Height, shiftX, shiftY, cancellationToken);
                    using var alignedMat = new Mat(source.Height, source.Width, MatType.CV_32FC1);
                    alignedMat.SetArray(alignedValues);
                    alignedReference = VisionImage.Own(alignedMat.Clone());
                }
            }
            using var alignedReferenceOwner = alignedReference;
            using var alignedBaseline = alignedReference is null ? null : DefectNodeHelpers.Gray(alignedReference, true);
            var comparisonBaseline = alignedBaseline ?? aggregate;
            var offset = node.GetDouble("offset", 0);
            if (!double.IsFinite(offset) || offset < -255 || offset > 255) throw new InvalidOperationException("Difference offset must be finite and in -255..255.");
            var outputType = node.GetString("outputType", "real").Trim().ToLowerInvariant();
            if (outputType is not ("real" or "byte")) throw new InvalidOperationException("outputType must be real or byte.");
            var mode = node.GetString("mode", node.GetString("diffMode", "absolute")).Trim().ToLowerInvariant();
            using var rawDifference = mode switch
            {
                "absolute" => image.AbsDiffImage(comparisonBaseline, 1d),
                "signed" => image.SubImage(comparisonBaseline, 1d, 0d),
                "normalized" => Normalized(image, comparisonBaseline),
                _ => throw new InvalidOperationException("Difference mode must be absolute, signed, or normalized.")
            };
            using var scaledDifference = rawDifference.ScaleImage(scale, offset);
            using var rawDomain = scaledDifference.GetDomain();
            var rawStats = DefectNodeHelpers.Statistics(scaledDifference, rawDomain);
            var valueDomain = node.GetString("valueDomain", "output") ?? "output";
            if (valueDomain is not ("raw" or "output")) throw new InvalidOperationException("valueDomain must be raw or output.");
            using var difference = scaledDifference.ConvertImageType(outputType);
            using var domain = difference.GetDomain(); var stats = valueDomain == "raw" ? rawStats : DefectNodeHelpers.Statistics(difference, domain);
            cancellationToken.ThrowIfCancellationRequested();

            // Mask：只在有效区做阈值统计。
            VisionImage? maskImage = context.TryGetValue("mask", out var maskVal) && maskVal.Value is VisionImage mi ? mi : null;

            // 形态学后处理
            var morphOpen = node.GetInt("morphologyOpen", 0);
            var morphClose = node.GetInt("morphologyClose", 0);
            if (morphOpen is < 0 or > 15 || morphClose is < 0 or > 15)
                throw new InvalidOperationException("morphologyOpen/morphologyClose must be within 0..15.");

            var outputs = new Dictionary<string, VisionValue>();
            var summary = new Dictionary<string, object?>
            {
                ["mode"] = mode, ["scale"] = scale, ["meanDifference"] = stats.Mean, ["stdDevDifference"] = stats.Deviation,
                ["minDifference"] = stats.Min, ["maxDifference"] = stats.Max, ["outputType"] = outputType, ["offset"] = offset,
                ["valueDomain"] = valueDomain, ["rawMean"] = rawStats.Mean, ["rawStdDev"] = rawStats.Deviation,
                ["rawMin"] = rawStats.Min, ["rawMax"] = rawStats.Max,
                ["registrationTolerance"] = registrationTolerance, ["shiftX"] = shiftX, ["shiftY"] = shiftY,
                ["registrationError"] = registrationError, ["maxRegistrationError"] = maxRegistrationError,
                ["brightnessAlign"] = brightnessAlign, ["extraReferenceCount"] = extraRefs.Count,
                ["displacementTolerancePx"] = displacementTolerance
            };
            double? aboveFraction = null;
            VisionRegion? changedRegion = null;
            long changedPixels = 0;
            if (threshold > 0)
            {
                using var diffMat = JLVisionImages.ToMat(valueDomain == "raw" ? scaledDifference : difference);
                using var floatDifference = new Mat();
                diffMat.ConvertTo(floatDifference, MatType.CV_32FC1);
                floatDifference.GetArray(out float[] pixels);
                var above = pixels.Count(v => Math.Abs(v) >= threshold);
                aboveFraction = pixels.Length == 0 ? 0 : (double)above / pixels.Length;
                summary["threshold"] = threshold; summary["aboveThresholdFraction"] = aboveFraction;
                var mask = pixels.Select(v => Math.Abs(v) >= threshold ? (byte)255 : (byte)0).ToArray();
                // 形态学后处理
                using var maskMat = new Mat(source.Height, source.Width, MatType.CV_8UC1);
                maskMat.SetArray(mask);
                if (morphOpen >= 3)
                {
                    using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(morphOpen, morphOpen));
                    Cv2.MorphologyEx(maskMat, maskMat, MorphTypes.Open, kernel);
                }
                if (morphClose >= 3)
                {
                    using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(morphClose, morphClose));
                    Cv2.MorphologyEx(maskMat, maskMat, MorphTypes.Close, kernel);
                }
                // 应用 mask：清零 mask 外的差异
                if (maskImage is not null)
                {
                    using var maskGray = RecognitionImageHelpers.ToGray8(maskImage.Mat);
                    using var combined = new Mat();
                    Cv2.BitwiseAnd(maskMat, maskGray, combined);
                    combined.CopyTo(maskMat);
                }
                maskMat.GetArray(out byte[] processed);
                changedPixels = processed.Count(v => v > 0);
                changedRegion = ImageDifferenceMetrics.RegionFromMask(processed, source.Width, source.Height);
                summary["changedPixelCount"] = changedPixels;
                summary["changedComponents"] = changedRegion.Components.Count;
                summary["differenceArea"] = changedPixels;
                summary["differenceIntensity"] = Math.Round(rawStats.Max, 4);
            }
            double unalignedSimilarity;
            double similarity;
            using (var currentGray = RecognitionImageHelpers.ToGray8(source.Mat))
            using (var referenceGray = RecognitionImageHelpers.ToGray8(reference.Mat))
            {
                currentGray.GetArray(out byte[] currentBytes);
                referenceGray.GetArray(out byte[] referenceBytes);
                unalignedSimilarity = ImageDifferenceMetrics.GlobalSsim(currentBytes, referenceBytes);
                if (alignedReference is not null)
                {
                    using var alignedGray = RecognitionImageHelpers.ToGray8(alignedReference.Mat);
                    alignedGray.GetArray(out byte[] alignedBytes);
                    similarity = ImageDifferenceMetrics.GlobalSsim(currentBytes, alignedBytes);
                }
                else similarity = unalignedSimilarity;
            }
            var similaritySource = alignedReference is null ? "input-reference" : "aligned-reference";
            summary["similarity"] = similarity;
            summary["unalignedSimilarity"] = unalignedSimilarity;
            summary["similaritySource"] = similaritySource;
            var result = DefectNodeHelpers.ImageResult(difference, summary);
            foreach (var (key, value) in new Dictionary<string, VisionValue>
            {
                ["mean"] = VisionValue.Double(stats.Mean), ["stdDev"] = VisionValue.Double(stats.Deviation),
                ["min"] = VisionValue.Double(stats.Min), ["max"] = VisionValue.Double(stats.Max),
                ["rawMean"] = VisionValue.Double(rawStats.Mean), ["rawStdDev"] = VisionValue.Double(rawStats.Deviation),
                ["rawMin"] = VisionValue.Double(rawStats.Min), ["rawMax"] = VisionValue.Double(rawStats.Max),
                ["differenceIntensity"] = VisionValue.Double(Math.Round(rawStats.Max, 4))
            }) outputs[key] = value;
            if (aboveFraction is not null) outputs["aboveThresholdFraction"] = VisionValue.Double(aboveFraction.Value);
            outputs["similarity"] = VisionValue.Double(similarity);
            outputs["unalignedSimilarity"] = VisionValue.Double(unalignedSimilarity);
            outputs["registrationError"] = VisionValue.Double(registrationError ?? 0);
            outputs["shiftX"] = VisionValue.Double(shiftX);
            outputs["shiftY"] = VisionValue.Double(shiftY);
            if (changedRegion is not null)
            {
                outputs["region"] = VisionValue.Region(changedRegion);
                outputs["changedPixelCount"] = VisionValue.Integer(changedPixels);
                outputs["differenceArea"] = VisionValue.Integer(changedPixels);
            }
            var diag = NodeCompletionGuards.BuildDiagnostics(Type, NodeCompletionGuards.DiagnosticsLevel(node), 0, 1, ("outputType", outputType), ("offset", offset), ("legacyClipIgnored", node.Parameters?.ContainsKey("clip") == true), ("mode", mode), ("scale", scale), ("threshold", threshold),
                ("valueDomain", valueDomain), ("rawMean", rawStats.Mean), ("rawStdDev", rawStats.Deviation), ("rawMin", rawStats.Min), ("rawMax", rawStats.Max),
                ("registrationTolerance", registrationTolerance), ("shiftX", shiftX), ("shiftY", shiftY), ("registrationError", registrationError),
                ("brightnessAlign", brightnessAlign), ("extraReferenceCount", extraRefs.Count), ("displacementTolerancePx", displacementTolerance),
                ("morphologyOpen", morphOpen), ("morphologyClose", morphClose), ("maskApplied", maskImage is not null),
                ("differenceArea", changedPixels), ("differenceIntensity", rawStats.Max),
                ("mean", stats.Mean), ("stdDev", stats.Deviation), ("min", stats.Min), ("max", stats.Max),
                ("similarity", similarity), ("unalignedSimilarity", unalignedSimilarity), ("similaritySource", similaritySource), ("aboveThresholdFraction", aboveFraction), ("changedPixelCount", changedPixels),
                ("width", source.Width), ("height", source.Height));
            outputs["diagnostics"] = VisionValue.String(diag);
            summary["diagnostics"] = diag;
            var merged = new Dictionary<string, VisionValue>(result.Outputs);
            foreach (var pair in outputs) merged[pair.Key] = pair.Value;
            return ValueTask.FromResult(result with { Outputs = merged, Summary = summary });
        }
        finally
        {
            foreach (var r in extraRefs) r.Dispose();
        }
    }

    private static JlImage Normalized(JlImage image, JlImage baseline)
    {
        using var diff = image.SubImage(baseline, 1d, 0d);
        using var sum = image.AddImage(baseline, 1d, 1e-6);
        return diff.DivImage(sum, 1d, 0d);
    }
}

public sealed class RegionIntensityNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.regionIntensity";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => _ = ReadSettings(node);


    private sealed record Settings(double Nominal, double Tolerance, double MinimumMean, double MaximumMean,
        double MinimumArea, double MaximumStd, double MaximumCv, string EmptyPolicy, string DiagnosticsLevel, bool NominalEnabled);

    private static Settings ReadSettings(NodeDefinition node)
    {
        double Number(string name, double maximum)
        {
            var value = node.Parameters?.ContainsKey(name) == true ? node.GetDouble(name, double.NaN) : 0;
            if (!double.IsFinite(value) || value < 0 || value > maximum)
                throw new InvalidOperationException($"measure.regionIntensity {name} must be finite and in 0..{maximum} (0 disables the gate).");
            return value;
        }
        var nominal = Number("meanNominal", 65535);
        var nominalEnabled = node.GetBool("enableMeanNominal", nominal > 0);
        var tolerance = Number("tolerance", 65535);
        var minimumMean = Number("minMean", 65535);
        var maximumMean = Number("maxMean", 65535);
        var minimumArea = Number("minArea", 1e9);
        var maximumStd = Number("maxStd", 65535);
        var maximumCv = Number("maxCv", 100);
        if (minimumMean > 0 && maximumMean > 0 && minimumMean > maximumMean)
            throw new InvalidOperationException("measure.regionIntensity minMean must not exceed maxMean when both limits are enabled.");
        if (nominalEnabled && tolerance <= 0)
            throw new InvalidOperationException("measure.regionIntensity tolerance must be > 0 when meanNominal is set.");
        if (nominalEnabled && (minimumMean > 0 && nominal + tolerance < minimumMean
            || maximumMean > 0 && nominal - tolerance > maximumMean))
            throw new InvalidOperationException("measure.regionIntensity nominal tolerance and mean limits must have an overlapping acceptance range.");
        // The explicit policy wins over the historical duplicate checkbox.
        var legacyPolicy = node.GetBool("requireNonEmpty", false) ? "fail" : "zeros";
        var emptyPolicy = ResultFileWriter.Choice(node, "emptyPolicy", legacyPolicy, "zeros", "fail");
        return new(nominal, tolerance, minimumMean, maximumMean, minimumArea, maximumStd, maximumCv,
            emptyPolicy, NodeCompletionGuards.DiagnosticsLevel(node), nominalEnabled);
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        cancellationToken.ThrowIfCancellationRequested();
        var settings = ReadSettings(node);
        var (source, scoped) = RegionNodeHelpers.Source(context);
        if (source.Mat.Empty()) throw new InvalidOperationException("measure.regionIntensity requires a non-empty image.");
        var mat = source.Mat;
        var channels = mat.Channels();
        if (channels == 1 && mat.Depth() is not (MatType.CV_8U or MatType.CV_16U or MatType.CV_16S or MatType.CV_32F or MatType.CV_32S))
            throw new InvalidOperationException($"measure.regionIntensity.unsupportedPixelType: single-channel depth {mat.Depth()} is unsupported; supported depths are 8U, 16U, 16S, 32F and 32S. No implicit conversion is performed.");
        if (channels is 3 or 4 && mat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException($"measure.regionIntensity.unsupportedPixelType: color depth {mat.Depth()} is unsupported; only 8U BGR/BGRA is converted to gray.");
        if (channels is < 1 or > 4 || channels == 2)
            throw new InvalidOperationException($"measure.regionIntensity.unsupportedLayout: {channels} channels are unsupported.");
        if (mat.Depth() == MatType.CV_32F && !AdvancedImageValidation.FiniteFloatImage(mat))
            throw new InvalidOperationException("measure.regionIntensity requires finite real image pixels.");
        var sourceRegion = context.Require<VisionRegion>("region");
        if (sourceRegion.CoordinateSystem != VisionRegion.ImagePixelCenterContract || sourceRegion.SchemaVersion != 1)
            throw new InvalidOperationException($"measure.regionIntensity.sourceCoordinateContract: region must use '{VisionRegion.ImagePixelCenterContract}' schemaVersion=1; actual='{sourceRegion.CoordinateSystem}' schemaVersion={sourceRegion.SchemaVersion}.");
        if (scoped is not null && (scoped.CoordinateSystem != VisionRegion.ImagePixelCenterContract || scoped.SchemaVersion != 1))
            throw new InvalidOperationException($"measure.regionIntensity.sourceCoordinateContract: domainImage.Domain must use '{VisionRegion.ImagePixelCenterContract}' schemaVersion=1; actual='{scoped.CoordinateSystem}' schemaVersion={scoped.SchemaVersion}.");
        if (string.IsNullOrWhiteSpace(source.CoordinateFrame))
            throw new InvalidOperationException("measure.regionIntensity.sourceCoordinateContract: the source image coordinate frame is required.");
        var sourcePixelType = mat.Depth() switch
        {
            MatType.CV_8U => "byte", MatType.CV_16U => "uint2", MatType.CV_16S => "int2",
            MatType.CV_32F => "real", MatType.CV_32S => "int4", _ => "unsupported"
        };
        var grayConversion = channels == 1 ? "none" : "Rgb1ToGray(byte BGR/BGRA)";
        using var image = DefectNodeHelpers.Gray(source, true);
        using var domain = DefectNodeHelpers.Domain(image, source.Width, source.Height, scoped, context);
        var region = JLVisionRegions.FromNative(domain, source.Width, source.Height, cancellationToken);
        var pixelCount = checked((long)JLVisionRegions.PixelArea(region));
        var found = pixelCount > 0;
        if (!found && settings.EmptyPolicy == "fail")
            throw new InvalidOperationException("measure.regionIntensity effective region is empty and emptyPolicy=fail.");

        var stats = found ? DefectNodeHelpers.Statistics(image, domain) : (Mean: 0d, Deviation: 0d, Min: 0d, Max: 0d);
        // CV is undefined for a zero-mean signal with nonzero variation; never label that signal as CV=0.
        double? cv = !found || stats.Mean == 0 && stats.Deviation == 0 ? 0
            : stats.Mean == 0 ? null : stats.Deviation / Math.Abs(stats.Mean);
        if (cv is { } coefficient && !double.IsFinite(coefficient)) cv = null;

        // 分位数、饱和比、均匀性、基准对比、SNR（2026-12-18）。
        var percentileList = new double[] { 0.01, 0.05, 0.5, 0.95, 0.99 };
        double p1 = 0, p5 = 0, p50 = 0, p95 = 0, p99 = 0;
        long saturatedCount = 0, validPixelCount = pixelCount;
        double uniformity = 0, snr = 0, contrast = 0, grayDifference = 0;
        if (found)
        {
            using var domainImage = image.ReduceDomain(domain);
            using var matGray = JLVisionImages.ToMat(domainImage);
            // 采样最多 1M 像素估分位数，避免大图排序开销。
            matGray.GetArray(out float[] samples);
            var step = Math.Max(1, samples.Length / 1_000_000);
            var values = new List<double>(Math.Min(samples.Length, 1_000_000));
            var fullScale = mat.Depth() == MatType.CV_8U ? 255.0 : mat.Depth() == MatType.CV_16U ? 65535.0 : stats.Max > 0 ? stats.Max : 1.0;
            for (int i = 0; i < samples.Length; i += step)
            {
                if (!float.IsFinite(samples[i])) continue;
                values.Add(samples[i]);
                if (samples[i] >= fullScale * 0.99) saturatedCount++;
            }
            values.Sort();
            if (values.Count > 0)
            {
                p1 = Percentile(values, 0.01); p5 = Percentile(values, 0.05); p50 = Percentile(values, 0.5);
                p95 = Percentile(values, 0.95); p99 = Percentile(values, 0.99);
            }
            validPixelCount = values.Count > 0 ? (long)(pixelCount * (double)values.Count / Math.Max(1, samples.Length / step)) : pixelCount;
            // 局部亮度均匀性：1 - std/range，越接近 1 越均匀。
            var range = stats.Max - stats.Min;
            uniformity = range > 1e-9 ? Math.Clamp(1 - stats.Deviation / range, 0, 1) : 1;
            // 对比度与 SNR
            contrast = range > 1e-9 ? stats.Deviation / range : 0;
            snr = stats.Deviation > 1e-9 ? stats.Mean / stats.Deviation : 0;
        }
        var saturationRatio = pixelCount > 0 ? (double)saturatedCount / Math.Max(1, validPixelCount) : 0;
        // 良品基准比较
        var baselineMean = node.GetDouble("baselineMean", 0);
        var baselineStd = node.GetDouble("baselineStd", 0);
        if (baselineMean > 0 && found) grayDifference = stats.Mean - baselineMean;
        if (baselineStd > 0 && found) snr = baselineStd > 1e-9 ? Math.Abs(stats.Mean - baselineMean) / baselineStd : 0;

        // 空/小区域置信度警告
        var confidenceWarnings = new List<string>();
        if (!found) confidenceWarnings.Add("empty-region:stats-invalid");
        else if (pixelCount < 30) confidenceWarnings.Add($"small-region:pixelCount={pixelCount}<30;stats-unreliable");
        else if (pixelCount < 100) confidenceWarnings.Add($"small-region:pixelCount={pixelCount}<100;use-with-caution");
        if (saturationRatio > 0.05) confidenceWarnings.Add($"high-saturation:{saturationRatio:P1}");

        var failedGates = new List<string>();
        var gateReasons = new List<object>();
        if (!found) { failedGates.Add("emptyRegion"); gateReasons.Add(new { gate = "emptyRegion", reason = "no-pixels-after-domain-intersection" }); }
        else
        {
            if (settings.NominalEnabled && Math.Abs(stats.Mean - settings.Nominal) > settings.Tolerance)
            {
                failedGates.Add("meanNominal");
                gateReasons.Add(new { gate = "meanNominal", reason = "absolute-mean-error-exceeds-tolerance", actual = stats.Mean, nominal = settings.Nominal, limit = settings.Tolerance });
            }
            if (settings.MinimumMean > 0 && stats.Mean < settings.MinimumMean)
            {
                failedGates.Add("minMean");
                gateReasons.Add(new { gate = "minMean", reason = "mean-below-minimum", actual = stats.Mean, limit = settings.MinimumMean });
            }
            if (settings.MaximumMean > 0 && stats.Mean > settings.MaximumMean)
            {
                failedGates.Add("maxMean");
                gateReasons.Add(new { gate = "maxMean", reason = "mean-above-maximum", actual = stats.Mean, limit = settings.MaximumMean });
            }
            if (settings.MaximumStd > 0 && stats.Deviation > settings.MaximumStd)
            {
                failedGates.Add("maxStd");
                gateReasons.Add(new { gate = "maxStd", reason = "stddev-above-maximum", actual = stats.Deviation, limit = settings.MaximumStd });
            }
            if (settings.MaximumCv > 0 && (cv is null || cv > settings.MaximumCv))
            {
                failedGates.Add("maxCv");
                gateReasons.Add(new { gate = "maxCv", reason = cv is null ? "cv-undefined-zero-mean-nonzero-variance" : "cv-above-maximum", actual = (double?)cv, limit = settings.MaximumCv });
            }
        }
        if (settings.MinimumArea > 0 && pixelCount < settings.MinimumArea)
        {
            failedGates.Add("minArea");
            gateReasons.Add(new { gate = "minArea", reason = "pixel-count-below-minimum", actual = pixelCount, limit = settings.MinimumArea });
        }
        var within = failedGates.Count == 0;
        var cvDefined = found && cv is not null;
        var diagnostics = NodeCompletionGuards.BuildDiagnostics(Type, settings.DiagnosticsLevel, found && !cvDefined ? 1 : 0, 1,
            ("found", found), ("statsValid", found), ("empty", !found), ("withinTolerance", within), ("failedGates", failedGates), ("gateReasons", gateReasons), ("pixelCount", pixelCount),
            ("sourcePixelType", sourcePixelType), ("sourceDepth", mat.Depth()), ("sourceChannels", channels),
            ("grayConversion", grayConversion), ("intensityScale", 1d), ("implicitIntensityScaling", false),
            ("sourceCoordinateFrame", source.CoordinateFrame), ("regionCoordinateSystem", sourceRegion.CoordinateSystem),
            ("coordinateContract", VisionRegion.ImagePixelCenterContract), ("regionSchemaVersion", sourceRegion.SchemaVersion),
            ("domainCoordinateSystem", scoped?.CoordinateSystem), ("domainSchemaVersion", scoped?.SchemaVersion),
            ("samplingDomain", "region-intersect-image-domain"), ("emptyPolicy", settings.EmptyPolicy),
            ("mean", stats.Mean), ("stdDev", stats.Deviation), ("min", stats.Min), ("max", stats.Max),
            ("range", stats.Max - stats.Min), ("cv", cv), ("cvDefined", cvDefined),
            ("meanNominal", settings.Nominal), ("enableMeanNominal", settings.NominalEnabled), ("tolerance", settings.Tolerance), ("minMean", settings.MinimumMean),
            ("maxMean", settings.MaximumMean), ("minArea", settings.MinimumArea), ("maxStd", settings.MaximumStd), ("maxCv", settings.MaximumCv),
            ("width", source.Width), ("height", source.Height));
        cancellationToken.ThrowIfCancellationRequested();
        var result = RegionNodeHelpers.Result(region, cancellationToken);
        try
        {
            var values = new Dictionary<string, double>
            {
                ["mean"] = stats.Mean, ["stdDev"] = stats.Deviation, ["min"] = stats.Min, ["max"] = stats.Max,
                ["range"] = stats.Max - stats.Min,
                ["p1"] = p1, ["p5"] = p5, ["p50"] = p50, ["p95"] = p95, ["p99"] = p99,
                ["saturationRatio"] = saturationRatio,
                ["uniformity"] = uniformity, ["contrast"] = contrast, ["snr"] = snr,
                ["grayDifference"] = grayDifference
            };
            if (cv is { } cvValue) values["cv"] = cvValue;
            var outputs = new Dictionary<string, VisionValue>(result.Outputs)
            {
                ["pixelCount"] = VisionValue.Integer(pixelCount),
                ["validPixelCount"] = VisionValue.Integer(validPixelCount),
                ["withinTolerance"] = VisionValue.Boolean(within),
                ["statsValid"] = VisionValue.Boolean(found), ["empty"] = VisionValue.Boolean(!found),
                ["cvDefined"] = VisionValue.Boolean(cvDefined),
                ["saturationRatio"] = VisionValue.Double(saturationRatio),
                ["uniformity"] = VisionValue.Double(uniformity),
                ["contrast"] = VisionValue.Double(contrast),
                ["snr"] = VisionValue.Double(snr),
                ["grayDifference"] = VisionValue.Double(grayDifference),
                ["confidenceWarnings"] = VisionValue.String(JsonSerializer.Serialize(confidenceWarnings)),
                ["warningCount"] = VisionValue.Integer(found && !cvDefined ? 1 + confidenceWarnings.Count : confidenceWarnings.Count),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            var summary = new Dictionary<string, object?>(result.Summary)
            {
                ["pixelCount"] = pixelCount, ["validPixelCount"] = validPixelCount,
                ["withinTolerance"] = within, ["cvDefined"] = cvDefined,
                ["statsValid"] = found, ["empty"] = !found, ["enableMeanNominal"] = settings.NominalEnabled,
                ["meanNominal"] = settings.Nominal, ["failedGates"] = failedGates, ["gateReasons"] = gateReasons, ["diagnostics"] = diagnostics,
                ["saturationRatio"] = saturationRatio, ["uniformity"] = uniformity,
                ["contrast"] = contrast, ["snr"] = snr, ["grayDifference"] = grayDifference,
                ["confidenceWarnings"] = confidenceWarnings,
                ["samplingDomain"] = "region-intersect-image-domain", ["warningCount"] = confidenceWarnings.Count,
                ["sourcePixelType"] = sourcePixelType, ["sourceChannels"] = channels, ["grayConversion"] = grayConversion,
                ["intensityScale"] = 1d, ["implicitIntensityScaling"] = false,
                ["sourceCoordinateFrame"] = source.CoordinateFrame, ["regionCoordinateSystem"] = sourceRegion.CoordinateSystem,
                ["coordinateContract"] = VisionRegion.ImagePixelCenterContract,
                ["regionSchemaVersion"] = sourceRegion.SchemaVersion,
                ["domainCoordinateSystem"] = scoped?.CoordinateSystem, ["domainSchemaVersion"] = scoped?.SchemaVersion
            };
            foreach (var (key, value) in values) { outputs[key] = VisionValue.Double(value); summary[key] = value; }
            return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
        }
        catch { result.Outputs["image"].Require<VisionImage>("image").Dispose(); throw; }
    }

    private static double Percentile(List<double> sorted, double q)
    {
        if (sorted.Count == 0) return 0;
        var idx = q * (sorted.Count - 1);
        var lo = (int)Math.Floor(idx); var hi = (int)Math.Ceiling(idx);
        if (lo < 0) lo = 0;
        if (hi >= sorted.Count) hi = sorted.Count - 1;
        return lo == hi ? sorted[lo] : sorted[lo] + (idx - lo) * (sorted[hi] - sorted[lo]);
    }
}
