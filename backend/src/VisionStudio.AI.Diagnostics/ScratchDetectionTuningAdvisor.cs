using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>划痕检测诊断：对比度、长度、方向。</summary>
public sealed class ScratchDetectionTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "defect.scratch";
    public override string AdvisorId => "scratch-detection";
    public override string Title => "划痕检测诊断";
    public override IReadOnlyList<string> SupportedNodeTypes => ["defect.scratch", "defect.edgeDefect", "defect.localTexture"];
    public override IReadOnlyList<string> MetricHints =>
        ["scratchCount", "contrast", "minContrast", "maxLength", "minLength", "meanLength", "orientationDeg", "expectedOrientationDeg", "orientationSpreadDeg", "falsePositiveRatio"];
    public override IReadOnlyList<string> ParameterHints =>
        ["minContrast", "low", "high", "minLength", "maxScratchWidth", "directionToleranceDeg", "minConfidence"];
    public override IReadOnlyList<string> Capabilities => ["contrast", "length", "orientation"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var count = Metric(context, "scratchCount") ?? Metric(context, "count");
        var contrast = Metric(context, "contrast");
        var minContrast = Number(context, "minContrast", Number(context, "low", 3));
        var minLength = Number(context, "minLength", 10);
        var maxLength = Number(context, "maxLength", 0);
        var meanLength = Metric(context, "meanLength");
        var orientation = Metric(context, "orientationDeg");
        var expectedOrientation = Metric(context, "expectedOrientationDeg") ?? ParameterNumber(context, "orientationStartDeg");
        var tolerance = Number(context, "directionToleranceDeg", Metric(context, "orientationToleranceDeg", 30));
        var spread = Metric(context, "orientationSpreadDeg");
        var falsePositiveRatio = Metric(context, "falsePositiveRatio");

        draft.Observe($"minContrast={Format(minContrast)}");
        draft.Observe($"minLength={Format(minLength)}");
        if (count is { } countValue) draft.Observe($"scratchCount={Format(countValue)}");
        if (contrast is { } contrastValue) draft.Observe($"contrast={Format(contrastValue)}");

        if (contrast is { } measuredContrast && measuredContrast < minContrast)
        {
            draft.Finding("low-scratch-contrast", "Warning",
                $"划痕对比度 {Format(measuredContrast)} 低于门槛 {Format(minContrast)}；深色/细小划痕会被漏检。");
            var contrastParam = context.Parameters?.ContainsKey("minContrast") == true ? "minContrast"
                : context.Parameters?.ContainsKey("low") == true ? "low" : "minContrast";
            draft.Recommend(contrastParam, Format(minContrast), Format(Math.Max(1, Math.Round(minContrast * 0.8, 3))),
                "小幅降低对比度门槛保留弱划痕，并用 NG 样本回归确认误报。", 0.78, "Medium");
            draft.Recommend("minConfidence", Format(Number(context, "minConfidence", 0.25)), Format(Math.Max(0.1, Math.Round(Number(context, "minConfidence", 0.25) * 0.8, 3))),
                "降低最小置信度门槛可避免低对比度划痕被提前过滤。", 0.64, "Medium");
        }

        if (maxLength > 0 && meanLength is { } mean && mean > maxLength)
        {
            draft.Finding("scratch-length-exceeds-max", "Warning",
                $"平均划痕长度 {Format(mean)} 超过 maxLength={Format(maxLength)} 设置；可能存在长划痕被截断或参数不匹配。");
            draft.Recommend("maxLength", Format(maxLength), Format(Math.Round(mean * 1.2, 3)),
                "确认目标划痕长度范围后，把上限提高到覆盖真实长划痕。", 0.72, "Medium");
        }
        if (count is > 0 && meanLength is { } meanValue && meanValue < minLength)
        {
            draft.Finding("scratch-length-below-min", "Warning",
                $"平均划痕长度 {Format(meanValue)} 小于 minLength={Format(minLength)}，临界划痕可能被长度筛选剔除。");
            draft.Recommend("minLength", Format(minLength), Format(Math.Max(2, Math.Round(meanValue * 0.8, 3))),
                "降低最小长度门槛，保留临界长度的真实划痕。", 0.7, "Medium");
        }

        if (orientation is { } actualOrientation && expectedOrientation is { } expected)
        {
            var diff = Math.Abs(actualOrientation - expected);
            diff = Math.Min(diff, 180 - diff);
            if (diff > tolerance)
            {
                draft.Finding("orientation-deviation", "Warning",
                    $"划痕主方向 {Format(actualOrientation)}° 偏离期望方向 {Format(expected)}° 达 {Format(diff)}°，超过容差 {Format(tolerance)}°。");
                draft.Recommend("directionToleranceDeg", Format(tolerance), Format(Math.Min(180, Math.Round(diff * 1.3, 3))),
                    "若工件划痕方向存在工艺波动，适度放宽容差；否则先核对 ROI/传送方向。", 0.7, "Medium");
            }
        }
        if (spread is { } spreadValue && tolerance > 0 && spreadValue > tolerance * 2)
        {
            draft.Finding("orientation-unstable", "Warning",
                $"划痕方向离散度 {Format(spreadValue)}° 过大（容差 {Format(tolerance)}°），可能存在噪声纹理干扰或方向约束不足。");
            draft.Recommend("directionToleranceDeg", Format(tolerance), Format(Math.Max(5, Math.Round(tolerance * 0.7, 3))),
                "收紧方向容差可以抑制随机噪声误检；先确认划痕方向分布再做调整。", 0.62, "High");
        }

        if (falsePositiveRatio is { } fp && fp > 0.1)
        {
            draft.Finding("scratch-false-positives", "Warning",
                $"划痕误报比例 {Percent(fp)} 偏高；纹理背景或过强阈值响应被误判为划痕。");
            draft.Recommend("minContrast", Format(minContrast), Format(Math.Round(minContrast * 1.15, 3)),
                "适度提高对比度门槛以压掉背景纹理误报，同时检查 minLinearity/长度筛选。", 0.72, "Medium");
        }

        return Finalize(context, draft);
    }
}
