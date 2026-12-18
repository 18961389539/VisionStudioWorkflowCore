using System.Globalization;

namespace VisionStudio.Engine;

/// <summary>
/// 参数密集 Stable 节点的场景预设（2026-12-18）。
///
/// <see cref="ParameterTierCatalog"/> 只把首屏收到 8 个参数。现场要一起动的仍是一组联动旋钮：
/// 形状/模板匹配的金字塔层数、角度步长和最小分数；推理的置信度、NMS 和输出上限；
/// 卡尺的对比度、投影宽度和平滑。预设把其中一组写成可一次套用的起点，不改搜索几何、
/// 模型文件或网络输入尺寸，也不改变执行器按名字读参的方式。
///
/// 匹配预设会把 parameterSource 设为 manual，避免下一次训练的自动调参把这组手调值盖掉。
/// 形状匹配的金字塔层数和角度步长属于训练参数，套用后需要重新训练。
/// </summary>
public static class ParameterPresetCatalog
{
    /// <summary>预设不得改写的身份参数：几何、模型契约、角度/尺度窗口。</summary>
    private static readonly HashSet<string> IdentityParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "startX", "startY", "endX", "endY", "centerX", "centerY", "radius",
        "templatePath", "templateAssetId", "templateAssetVersion", "modelAssetId", "modelAssetVersion", "modelAssetSha256",
        "modelPath", "packagePath", "outputName", "protoOutputName", "scoreOutputName", "mapOutputName",
        "inputWidth", "inputHeight", "labels", "numKeypoints", "keypointDims", "layout", "letterbox", "swapRB",
        "scale", "meanB", "meanG", "meanR", "nominalWidth", "angleStartDeg", "angleEndDeg",
        "searchAngleStartDeg", "searchAngleEndDeg", "angleRangeDeg", "trainingAngleRangeDeg",
        "searchScaleMinPercent", "searchScaleMaxPercent",
        "scaleMinPercent", "scaleMaxPercent", "scaleTolerancePercent", "scaleToleranceXPercent", "scaleToleranceYPercent"
    };

    public static IReadOnlyDictionary<string, IReadOnlyList<ParameterPreset>> Presets { get; } = Build();

    public static NodeCatalogItem Apply(NodeCatalogItem item)
    {
        if (!Presets.TryGetValue(item.Type, out var presets)) return item;
        Validate(item, presets);
        return item with { ParameterPresets = presets };
    }

    private static Dictionary<string, IReadOnlyList<ParameterPreset>> Build()
    {
        var presets = new Dictionary<string, IReadOnlyList<ParameterPreset>>(StringComparer.OrdinalIgnoreCase)
        {
            ["match.shape"] =
            [
                Scene("speed", "High speed",
                    "Manual recipe for cycle time: pyramid 5, 4° training step, min score 0.7, greediness 0.9, no local deformation. Coarser levels can miss small features. Retrain after applying.",
                    ("parameterSource", "manual"), ("pyramidLevels", 5), ("angleStepDeg", 4),
                    ("minScore", 0.7), ("greediness", 0.9), ("maxDeformationPx", 0)),
                Scene("balanced", "Balanced",
                    "Manual recipe at the catalog starting point: automatic pyramid, 1° step, min score 0.6, greediness 0.8. Retrain if the pyramid or angle step changed.",
                    ("parameterSource", "manual"), ("pyramidLevels", 0), ("angleStepDeg", 1),
                    ("minScore", 0.6), ("greediness", 0.8), ("maxDeformationPx", 0)),
                Scene("accuracy", "High accuracy",
                    "Manual recipe that keeps fine edges: pyramid 2, 0.5° step, min score 0.5, greediness 0.2, 2 px local deformation. Slower, and it requires a retrain.",
                    ("parameterSource", "manual"), ("pyramidLevels", 2), ("angleStepDeg", 0.5),
                    ("minScore", 0.5), ("greediness", 0.2), ("maxDeformationPx", 2)),
                Scene("weak-contrast", "Weak contrast",
                    "Manual recipe for faint edges: feature contrast 2, clutter contrast 2, min score 0.45, pyramid 2, greediness 0.4, runtime contrast gates off. Retrain after applying.",
                    ("parameterSource", "manual"), ("pyramidLevels", 2), ("angleStepDeg", 1),
                    ("minScore", 0.45), ("minContrast", 2), ("clutterContrast", 2),
                    ("greediness", 0.4), ("runtimeContrastThreshold", 0), ("contrastFractionThreshold", 0),
                    ("maxDeformationPx", 1))
            ],
            ["match.template"] =
            [
                Scene("speed", "High speed",
                    "Manual recipe for cycle time: pyramid 5, 10° search step, min score 0.7. The next run rebuilds the NCC model. The angle and scale windows are left unchanged.",
                    ("parameterSource", "manual"), ("pyramidLevels", 5), ("angleStepDeg", 10), ("minScore", 0.7)),
                Scene("balanced", "Balanced",
                    "Manual recipe at the catalog starting point: automatic pyramid, 5° step, min score 0.5. The next run rebuilds the NCC model.",
                    ("parameterSource", "manual"), ("pyramidLevels", 0), ("angleStepDeg", 5), ("minScore", 0.5)),
                Scene("accuracy", "High accuracy",
                    "Manual recipe for a finer angle search: pyramid 2, 1° step, min score 0.4. Slower. The next run rebuilds the NCC model.",
                    ("parameterSource", "manual"), ("pyramidLevels", 2), ("angleStepDeg", 1), ("minScore", 0.4)),
                Scene("weak-contrast", "Weak contrast",
                    "Manual recipe for faint grayscale correlation: pyramid 2, 2° step, min score 0.35. Polarity and the angle window stay as they are.",
                    ("parameterSource", "manual"), ("pyramidLevels", 2), ("angleStepDeg", 2), ("minScore", 0.35))
            ],
            ["inference.detection"] =
            [
                Scene("speed", "High speed",
                    "Fewer candidates for line speed: confidence 0.5, NMS 0.5, at most 20 boxes, greedy NMS. Model path and input size stay unchanged.",
                    ("confidenceThreshold", 0.5), ("nmsThreshold", 0.5), ("maxCount", 20), ("nmsVariant", "greedy")),
                Scene("balanced", "Balanced",
                    "Catalog starting point: confidence 0.25, NMS 0.45, 100 boxes, greedy NMS.",
                    ("confidenceThreshold", 0.25), ("nmsThreshold", 0.45), ("maxCount", 100), ("nmsVariant", "greedy")),
                Scene("recall", "High recall",
                    "Fewer misses: confidence 0.1, NMS 0.6, up to 300 boxes, greedy NMS. Expect more false candidates to review.",
                    ("confidenceThreshold", 0.1), ("nmsThreshold", 0.6), ("maxCount", 300), ("nmsVariant", "greedy")),
                Scene("crowded", "Crowded parts",
                    "Separate touching boxes: confidence 0.3, DIoU NMS at 0.3, up to 200 boxes.",
                    ("confidenceThreshold", 0.3), ("nmsThreshold", 0.3), ("maxCount", 200), ("nmsVariant", "diou"))
            ],
            ["inference.classification"] =
            [
                Scene("speed", "High speed",
                    "Single view, top-1, accept only confidence ≥ 0.7. Disagreement gating is off.",
                    ("minimumConfidence", 0.7), ("topK", 1), ("multiCrop", "none"), ("maxViewDisagreement", 0)),
                Scene("balanced", "Balanced",
                    "Single view, top-5, no confidence floor. Disagreement gating is off.",
                    ("minimumConfidence", 0), ("topK", 5), ("multiCrop", "none"), ("maxViewDisagreement", 0)),
                Scene("accuracy", "High accuracy",
                    "Five-crop probability average, top-5, confidence floor 0.35, reject views that disagree by more than 0.2. Several times slower.",
                    ("minimumConfidence", 0.35), ("topK", 5), ("multiCrop", "five"),
                    ("aggregation", "probability"), ("maxViewDisagreement", 0.2))
            ],
            ["inference.anomaly"] =
            [
                Scene("strict", "Strict",
                    "Fewer false alarms: image threshold 0.7 plus a 0.05 margin, and at least 1% of the map must be hot. Manual threshold, not per-frame Otsu.",
                    ("threshold", 0.7), ("scoreMargin", 0.05), ("minAnomalyAreaFraction", 0.01),
                    ("thresholdMode", "manual"), ("useSeparateMapThreshold", false)),
                Scene("balanced", "Balanced",
                    "Catalog starting point: threshold 0.5, no margin, no area gate, manual threshold.",
                    ("threshold", 0.5), ("scoreMargin", 0), ("minAnomalyAreaFraction", 0),
                    ("thresholdMode", "manual"), ("useSeparateMapThreshold", false)),
                Scene("sensitive", "Sensitive",
                    "Fewer misses: threshold 0.3, no margin and no area gate. Manual threshold. Expect more alarms to review.",
                    ("threshold", 0.3), ("scoreMargin", 0), ("minAnomalyAreaFraction", 0),
                    ("thresholdMode", "manual"), ("useSeparateMapThreshold", false))
            ],
            ["inference.segmentation"] =
            [
                Scene("strict", "Strict",
                    "Logits layout: binary threshold 0.7 and low-confidence mark at 0.65. Class-map layouts ignore the binary threshold.",
                    ("binaryThreshold", 0.7), ("lowConfidenceThreshold", 0.65)),
                Scene("balanced", "Balanced",
                    "Logits layout: binary threshold 0.5 and low-confidence mark at 0.5.",
                    ("binaryThreshold", 0.5), ("lowConfidenceThreshold", 0.5)),
                Scene("sensitive", "Sensitive",
                    "Logits layout: binary threshold 0.35 and low-confidence mark at 0.35, so faint classes survive.",
                    ("binaryThreshold", 0.35), ("lowConfidenceThreshold", 0.35))
            ],
            ["inference.obb"] =
            [
                Scene("speed", "High speed",
                    "Confidence 0.45, rotated IoU 0.5, at most 20 boxes. Model path and input size stay unchanged.",
                    ("confidenceThreshold", 0.45), ("nmsThreshold", 0.5), ("maxCount", 20)),
                Scene("balanced", "Balanced",
                    "Catalog starting point: confidence 0.25, rotated IoU 0.45, 100 boxes.",
                    ("confidenceThreshold", 0.25), ("nmsThreshold", 0.45), ("maxCount", 100)),
                Scene("recall", "High recall",
                    "Fewer misses: confidence 0.1, rotated IoU 0.6, up to 200 boxes.",
                    ("confidenceThreshold", 0.1), ("nmsThreshold", 0.6), ("maxCount", 200))
            ],
            ["inference.pose"] =
            [
                Scene("speed", "High speed",
                    "Confidence 0.45, NMS 0.5, draw keypoints from 0.6, at most 10 people.",
                    ("confidenceThreshold", 0.45), ("nmsThreshold", 0.5), ("keypointThreshold", 0.6), ("maxCount", 10)),
                Scene("balanced", "Balanced",
                    "Catalog starting point: confidence 0.25, NMS 0.45, keypoint 0.5, 100 people.",
                    ("confidenceThreshold", 0.25), ("nmsThreshold", 0.45), ("keypointThreshold", 0.5), ("maxCount", 100)),
                Scene("accuracy", "High accuracy",
                    "Keep faint poses and joints: confidence 0.15, NMS 0.4, keypoint 0.35, up to 50 people.",
                    ("confidenceThreshold", 0.15), ("nmsThreshold", 0.4), ("keypointThreshold", 0.35), ("maxCount", 50))
            ],
            ["inference.instanceSegmentation"] =
            [
                Scene("speed", "High speed",
                    "Confidence 0.45, NMS 0.5, mask threshold 0.6, at most 20 instances.",
                    ("confidenceThreshold", 0.45), ("nmsThreshold", 0.5), ("maskThreshold", 0.6), ("maxCount", 20)),
                Scene("balanced", "Balanced",
                    "Catalog starting point: confidence 0.25, NMS 0.45, mask threshold 0.5, 100 instances.",
                    ("confidenceThreshold", 0.25), ("nmsThreshold", 0.45), ("maskThreshold", 0.5), ("maxCount", 100)),
                Scene("recall", "High recall",
                    "Keep faint instances and partial masks: confidence 0.1, NMS 0.55, mask threshold 0.35, up to 200 instances.",
                    ("confidenceThreshold", 0.1), ("nmsThreshold", 0.55), ("maskThreshold", 0.35), ("maxCount", 200))
            ],
            ["measure.caliper"] =
            [
                Scene("normal", "Normal edge",
                    "Ordinary edge: threshold 12, projection 5 px, sigma 1, whole-pixel position, ambiguity gate off.",
                    ("edgeThreshold", 12), ("sampleWidth", 5), ("sigma", 1), ("refine", "none"), ("ambiguityMargin", 0)),
                Scene("weak-contrast", "Weak contrast",
                    "Faint edge: threshold 6, projection 9 px, sigma 1.4, subpixel refine, ambiguity gate off so a weak but real edge is kept.",
                    ("edgeThreshold", 6), ("sampleWidth", 9), ("sigma", 1.4), ("refine", "parabolic"), ("ambiguityMargin", 0)),
                Scene("noisy", "Noisy edge",
                    "Suppress speckle: threshold 22, projection 11 px, sigma 2.5, subpixel refine, reject a runner-up within 6 gray levels.",
                    ("edgeThreshold", 22), ("sampleWidth", 11), ("sigma", 2.5), ("refine", "parabolic"), ("ambiguityMargin", 6)),
                Scene("subpixel", "Subpixel",
                    "Fine position: threshold 8, projection 5 px, sigma 0.6, parabolic refine, ambiguity margin 2.",
                    ("edgeThreshold", 8), ("sampleWidth", 5), ("sigma", 0.6), ("refine", "parabolic"), ("ambiguityMargin", 2))
            ],
            ["measure.caliperLine"] =
            [
                Scene("normal", "Normal edge",
                    "Ordinary edge: contrast 12, projection 5 px, sigma 1, 9 calipers, whole-pixel positions.",
                    ("minContrast", 12), ("sampleWidth", 5), ("sigma", 1), ("refine", "none"), ("caliperCount", 9)),
                Scene("weak-contrast", "Weak contrast",
                    "Faint edge: contrast 5, projection 9 px, sigma 1.4, 15 calipers, subpixel refine.",
                    ("minContrast", 5), ("sampleWidth", 9), ("sigma", 1.4), ("refine", "parabolic"), ("caliperCount", 15)),
                Scene("noisy", "Noisy edge",
                    "Suppress speckle: contrast 22, projection 11 px, sigma 2.5, 15 calipers, subpixel refine.",
                    ("minContrast", 22), ("sampleWidth", 11), ("sigma", 2.5), ("refine", "parabolic"), ("caliperCount", 15)),
                Scene("subpixel", "Subpixel",
                    "Fine line: contrast 8, projection 5 px, sigma 0.6, 21 calipers, at least 5 valid points, parabolic refine.",
                    ("minContrast", 8), ("sampleWidth", 5), ("sigma", 0.6), ("refine", "parabolic"),
                    ("caliperCount", 21), ("minValidCalipers", 5))
            ],
            ["measure.caliperCircle"] =
            [
                Scene("normal", "Normal edge",
                    "Ordinary circle: contrast 8, projection 3 px, sigma 1, radial half-width 8 px, 72 spokes by count.",
                    ("samplingMode", "count"), ("minContrast", 8), ("sampleWidth", 3), ("sigma", 1), ("radialBand", 8), ("caliperCount", 72)),
                Scene("weak-contrast", "Weak contrast",
                    "Faint or off-nominal circle: contrast 4, projection 7 px, sigma 1.2, radial half-width 16 px, 96 spokes by count.",
                    ("samplingMode", "count"), ("minContrast", 4), ("sampleWidth", 7), ("sigma", 1.2), ("radialBand", 16), ("caliperCount", 96)),
                Scene("noisy", "Noisy edge",
                    "Suppress speckle: contrast 18, projection 11 px, sigma 2.4, radial half-width 10 px, 72 spokes by count.",
                    ("samplingMode", "count"), ("minContrast", 18), ("sampleWidth", 11), ("sigma", 2.4), ("radialBand", 10), ("caliperCount", 72)),
                Scene("subpixel", "Subpixel",
                    "Fine circle: contrast 8, projection 3 px, sigma 0.6, radial half-width 5 px, 144 spokes by count.",
                    ("samplingMode", "count"), ("minContrast", 8), ("sampleWidth", 3), ("sigma", 0.6), ("radialBand", 5), ("caliperCount", 144))
            ],
            ["measure.caliperWidth"] =
            [
                Scene("normal", "Normal edge",
                    "Ordinary pair: threshold 12, projection 5 px. Polarity and nominal width stay as they are.",
                    ("edgeThreshold", 12), ("sampleWidth", 5)),
                Scene("weak-contrast", "Weak contrast",
                    "Faint pair: threshold 6, projection 9 px.",
                    ("edgeThreshold", 6), ("sampleWidth", 9)),
                Scene("noisy", "Noisy edge",
                    "Suppress speckle: threshold 20, projection 11 px.",
                    ("edgeThreshold", 20), ("sampleWidth", 11))
            ],
            ["measure.caliperArray"] =
            [
                Scene("normal", "Normal edge",
                    "Ordinary array: threshold 12, projection 5 px, 9 stations, half of them must be valid.",
                    ("edgeThreshold", 12), ("sampleWidth", 5), ("caliperCount", 9), ("minValidRatio", 0.5)),
                Scene("weak-contrast", "Weak contrast",
                    "Faint edges: threshold 6, projection 9 px, 15 stations, accept when 40% are valid.",
                    ("edgeThreshold", 6), ("sampleWidth", 9), ("caliperCount", 15), ("minValidRatio", 0.4)),
                Scene("noisy", "Noisy edge",
                    "Suppress speckle and require agreement: threshold 20, projection 11 px, 15 stations, 70% must be valid.",
                    ("edgeThreshold", 20), ("sampleWidth", 11), ("caliperCount", 15), ("minValidRatio", 0.7))
            ]
        };
        return presets;
    }

    private static ParameterPreset Scene(string id, string label, string description, params (string Name, object Value)[] values)
    {
        var map = new Dictionary<string, object>(values.Length, StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            if (!map.TryAdd(name, value))
                throw new InvalidOperationException($"Scene preset '{id}' sets '{name}' twice.");
        }
        return new ParameterPreset(id, label, description, map);
    }

    private static void Validate(NodeCatalogItem item, IReadOnlyList<ParameterPreset> presets)
    {
        if (presets.Count < 2)
            throw new InvalidOperationException($"'{item.Type}' needs at least two scene presets.");

        var parameters = item.Parameters.ToDictionary(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var preset in presets)
        {
            if (string.IsNullOrWhiteSpace(preset.Id) || !ids.Add(preset.Id))
                throw new InvalidOperationException($"'{item.Type}' has a missing or duplicate preset id '{preset.Id}'.");
            if (string.IsNullOrWhiteSpace(preset.Label) || string.IsNullOrWhiteSpace(preset.Description))
                throw new InvalidOperationException($"'{item.Type}' preset '{preset.Id}' needs a label and a description.");
            if (preset.Values.Count < 2)
                throw new InvalidOperationException($"'{item.Type}' preset '{preset.Id}' must set at least two linked parameters.");

            foreach (var (name, value) in preset.Values)
            {
                if (IdentityParameters.Contains(name))
                    throw new InvalidOperationException($"'{item.Type}' preset '{preset.Id}' must not set identity parameter '{name}'.");
                if (!parameters.TryGetValue(name, out var parameter) || parameter.Internal)
                    throw new InvalidOperationException($"'{item.Type}' preset '{preset.Id}' references unknown parameter '{name}'.");
                ValidateValue(item.Type, preset.Id, parameter, value);
            }
        }
    }

    private static void ValidateValue(string nodeType, string presetId, ParameterDescriptor parameter, object value)
    {
        switch (parameter.Type)
        {
            case "number":
                if (value is not (byte or short or int or long or float or double or decimal))
                    throw new InvalidOperationException($"'{nodeType}' preset '{presetId}' sets '{parameter.Name}' to a non-number.");
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (parameter.Min is { } min && number < min || parameter.Max is { } max && number > max)
                    throw new InvalidOperationException(
                        $"'{nodeType}' preset '{presetId}' sets '{parameter.Name}' to {number}, outside {parameter.Min}..{parameter.Max}.");
                if (parameter.Integer && number != Math.Truncate(number))
                    throw new InvalidOperationException($"'{nodeType}' preset '{presetId}' sets integer parameter '{parameter.Name}' to {number}.");
                return;
            case "boolean":
                if (value is not bool)
                    throw new InvalidOperationException($"'{nodeType}' preset '{presetId}' sets '{parameter.Name}' to a non-boolean.");
                return;
            case "select":
                if (value is not string text
                    || parameter.Options is null
                    || !parameter.Options.Any(option => string.Equals(option.Value, text, StringComparison.Ordinal)))
                    throw new InvalidOperationException($"'{nodeType}' preset '{presetId}' sets '{parameter.Name}' to '{value}', which is not an option.");
                return;
            default:
                throw new InvalidOperationException(
                    $"'{nodeType}' preset '{presetId}' cannot set '{parameter.Name}' because its type is '{parameter.Type}'.");
        }
    }
}
