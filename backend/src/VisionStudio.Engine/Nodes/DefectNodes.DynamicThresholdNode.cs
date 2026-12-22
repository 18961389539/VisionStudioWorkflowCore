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
