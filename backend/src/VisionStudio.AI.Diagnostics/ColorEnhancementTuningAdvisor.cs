using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>色彩分类与白平衡诊断：色差漂移、通道增益失衡、饱和度/高光溢出与色彩空间切换。</summary>
public sealed class ColorEnhancementTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "color.classify";
    public override string AdvisorId => "color-enhancement";
    public override string Title => "色彩分类与白平衡诊断";
    public override IReadOnlyList<string> SupportedNodeTypes => ["color.classify", "image.whiteBalance"];
    public override IReadOnlyList<string> MetricHints =>
        ["deltaE", "channelGainImbalance", "meanSaturation", "highlightClipRatio", "classificationConfidence"];
    public override IReadOnlyList<string> ParameterHints =>
        ["deltaETolerance", "redGainMin", "redGainMax", "greenGainMin", "greenGainMax", "blueGainMin", "blueGainMax", "colorSpace"];
    public override IReadOnlyList<string> Capabilities =>
        ["color-drift", "white-balance", "color-space"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var deltaE = Metric(context, "deltaE");
        var gainImbalance = Metric(context, "channelGainImbalance");
        var meanSaturation = Metric(context, "meanSaturation");
        var highlightClip = Metric(context, "highlightClipRatio");
        var confidence = Metric(context, "classificationConfidence");

        var deltaETolerance = Number(context, "deltaETolerance", 3.0);
        var redGainMin = Number(context, "redGainMin", 0.7);
        var redGainMax = Number(context, "redGainMax", 1.5);
        var blueGainMin = Number(context, "blueGainMin", 0.7);
        var blueGainMax = Number(context, "blueGainMax", 1.5);
        var colorSpace = Text(context, "colorSpace") ?? "RGB";

        draft.Observe($"colorSpace={colorSpace}");
        draft.Observe($"deltaETolerance={Format(deltaETolerance)}");
        if (deltaE is { } de) draft.Observe($"deltaE={Format(de)}");
        if (gainImbalance is { } gi) draft.Observe($"channelGainImbalance={Format(gi)}");
        if (confidence is { } conf) draft.Observe($"classificationConfidence={Format(conf)}");

        if (deltaE is { } deltaVal && deltaVal > deltaETolerance)
        {
            var severity = deltaVal > deltaETolerance * 2.0 ? "Critical" : "Warning";
            draft.Finding("color-delta-e-drift", severity,
                $"色差 ΔE={Format(deltaVal)} 超过容限 {Format(deltaETolerance)}；光源色温漂移或白平衡未对齐导致颜色判定偏移。");
            draft.Recommend("deltaETolerance", Format(deltaETolerance), Format(Math.Round(deltaVal * 1.15, 2)),
                "若现场批次存在可接受色差波动，可适度放宽色差容限；建议优先校准光源与白平衡参考。", 0.72, "Medium");
            if (!string.Equals(colorSpace, "Lab", StringComparison.OrdinalIgnoreCase))
                draft.Recommend("colorSpace", colorSpace, "Lab",
                    "切换至感知均匀的 Lab 色彩空间，将亮度(L)与色度(a/b)解耦以提升色差判定稳定性。", 0.82, "Low");
        }

        if (gainImbalance is { } imbalance && imbalance > 0.2)
        {
            draft.Finding("white-balance-gain-imbalance", "Warning",
                $"白平衡 R/G/B 通道增益失衡（失衡度 {Format(imbalance)}）；偏色会直接拉偏颜色分类边界。");
            draft.Recommend("redGainMin", Format(redGainMin), Format(Math.Max(redGainMin, 0.85)),
                "收紧红色通道增益下限，防止自动白平衡过度抑制 R 通道。", 0.76, "Low");
            draft.Recommend("redGainMax", Format(redGainMax), Format(Math.Min(redGainMax, 1.25)),
                "收紧红色通道增益上限，抑制偏红环境下的过补偿。", 0.76, "Low");
            draft.Recommend("blueGainMin", Format(blueGainMin), Format(Math.Max(blueGainMin, 0.85)),
                "收紧蓝色通道增益下限，稳定冷色光下的白平衡。", 0.76, "Low");
            draft.Recommend("blueGainMax", Format(blueGainMax), Format(Math.Min(blueGainMax, 1.25)),
                "收紧蓝色通道增益上限，避免 B 通道增益过高引入色噪。", 0.76, "Low");
        }

        if (meanSaturation is { } sat && sat < 0.2)
        {
            draft.Finding("low-color-saturation", "Warning",
                $"平均饱和度 {Format(sat)} 偏低；低饱和色彩在 RGB 空间极易受亮度噪声混淆。");
            var targetSpace = string.Equals(colorSpace, "HSV", StringComparison.OrdinalIgnoreCase) ? "Lab" : "HSV";
            draft.Recommend("colorSpace", colorSpace, targetSpace,
                $"切换至 {targetSpace} 色彩空间分离色相/色度分量，提升低饱和目标的区分度。", 0.8, "Low");
        }

        if (highlightClip is { } clip && clip > 0.05)
        {
            draft.Finding("highlight-color-clipping", "Warning",
                $"高光溢出比例 {Percent(clip)} 偏高；单通道饱和截断会导致高光区颜色失真并降低分类置信度。");
            draft.Recommend("redGainMax", Format(redGainMax), Format(Math.Max(1.0, Math.Round(redGainMax * 0.85, 2))),
                "降低红色通道增益上限以避免高光通道饱和溢出。", 0.78, "Low");
            draft.Recommend("blueGainMax", Format(blueGainMax), Format(Math.Max(1.0, Math.Round(blueGainMax * 0.85, 2))),
                "降低蓝色通道增益上限，同时建议检查相机曝光与光源亮度。", 0.78, "Low");
        }

        if (confidence is { } confVal && confVal < 0.65)
        {
            var severity = confVal < 0.4 ? "Critical" : "Warning";
            draft.Finding("low-color-classification-confidence", severity,
                $"颜色分类置信度 {Format(confVal)} 偏低；可能由光源波动、饱和度不足或高光溢出引起。");
            if (!string.Equals(colorSpace, "Lab", StringComparison.OrdinalIgnoreCase))
                draft.Recommend("colorSpace", colorSpace, "Lab",
                    "改用 Lab 色彩空间进行颜色分类，降低光照亮度变化对分类置信度的影响。", 0.84, "Low");
        }

        return Finalize(context, draft);
    }
}
