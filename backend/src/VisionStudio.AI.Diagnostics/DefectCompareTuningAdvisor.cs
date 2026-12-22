using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>缺陷对比诊断：配准偏差、差异阈值。</summary>
public sealed class DefectCompareTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "defect.referenceCompare";
    public override string AdvisorId => "defect-compare";
    public override string Title => "缺陷对比诊断";
    public override IReadOnlyList<string> SupportedNodeTypes => ["defect.referenceCompare", "defect.geometry"];
    public override IReadOnlyList<string> MetricHints =>
        ["registrationOffsetPx", "maxRegistrationOffsetPx", "registrationQuality", "diffThreshold", "maxDiffValue", "changedAreaRatio", "falsePositiveRatio"];
    public override IReadOnlyList<string> ParameterHints =>
        ["threshold", "registrationTolerance", "maxRegistrationError", "minRegistrationQuality", "minArea", "polarity"];
    public override IReadOnlyList<string> Capabilities => ["registration-offset", "difference-threshold"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var offset = Metric(context, "registrationOffsetPx") ?? Metric(context, "maxRegistrationOffsetPx");
        var maxOffset = Metric(context, "maxRegistrationOffsetPx");
        var tolerance = Number(context, "maxRegistrationError", Number(context, "registrationTolerance", 1));
        var quality = Metric(context, "registrationQuality");
        var diffThreshold = Number(context, "threshold", Metric(context, "diffThreshold", 15));
        var maxDiff = Metric(context, "maxDiffValue");
        var changedRatio = Metric(context, "changedAreaRatio");
        var falsePositiveRatio = Metric(context, "falsePositiveRatio");

        draft.Observe($"threshold={Format(diffThreshold)}");
        draft.Observe($"registrationTolerance={Format(tolerance)}px");
        if (offset is { } offsetValue) draft.Observe($"registrationOffsetPx={Format(offsetValue)}");
        if (maxDiff is { } diffValue) draft.Observe($"maxDiffValue={Format(diffValue)}");

        if (offset is { } registration && tolerance > 0 && registration > tolerance)
        {
            draft.Finding("registration-misaligned", "Critical",
                $"配准偏差 {Format(registration)}px 超过容差 {Format(tolerance)}px；参考图与待检图未对齐会导致整圈伪缺陷或漏检。");
            draft.Recommend("registrationTolerance", Format(Number(context, "registrationTolerance", tolerance)),
                Format(Math.Round(Math.Max(tolerance, registration * 1.1), 3)),
                "若偏差确实来自允许的机械定位波动，放宽配准容差；否则应先修正定位/参考图并检查 ROI。", 0.72, "Medium");
            if (context.Parameters?.ContainsKey("maxRegistrationError") == true)
                draft.Recommend("maxRegistrationError", Format(Number(context, "maxRegistrationError", 0)),
                    Format(Math.Round(Math.Max(tolerance, registration * 1.2), 3)),
                    "仅在确认配准失败属于可接受波动时同步放宽最大配准误差门限。", 0.6, "High");
        }
        if (quality is { } qualityValue && qualityValue < 0.6)
        {
            draft.Finding("low-registration-quality", "Warning",
                $"配准质量 {Format(qualityValue)} 低于 0.6；重叠区域不足或纹理特征太弱，配准结果不可靠。");
            draft.Observe($"registrationQuality={Format(qualityValue)}");
        }

        if (changedRatio is { } changed && changed < 0.001 && maxDiff is { } maxDiffValue && maxDiffValue > diffThreshold)
            draft.Finding("threshold-near-noise-floor", "Warning",
                $"差异区域比例极低（{Percent(changed)}）但最大灰度差 {Format(maxDiffValue)} 已超过阈值 {Format(diffThreshold)}，阈值处于噪声边缘。");

        if (falsePositiveRatio is { } fp && fp > 0.1)
        {
            draft.Finding("excessive-false-differences", "Warning",
                $"差异误报比例 {Percent(fp)} 偏高；差异阈值 {Format(diffThreshold)} 可能过低或参考图漂移。");
            draft.Recommend("threshold", Format(diffThreshold), Format(Math.Round(diffThreshold * 1.2, 3)),
                "适度提高差异阈值以吸收光照/噪声波动；若仍误报，请检查配准与参考图时效性。", 0.76, "Medium");
        }
        else if (changedRatio is { } changedValue && changedValue < 0.0005 && diffThreshold > 1)
        {
            draft.Finding("possible-missed-differences", "Warning",
                $"差异区域比例 {Percent(changedValue)} 极低，阈值 {Format(diffThreshold)} 可能偏高导致真实缺陷被抹掉。");
            draft.Recommend("threshold", Format(diffThreshold), Format(Math.Max(1, Math.Round(diffThreshold * 0.85, 3))),
                "小幅降低差异阈值并用已知 NG 样本确认恢复检出。", 0.68, "Medium");
        }

        return Finalize(context, draft);
    }
}
