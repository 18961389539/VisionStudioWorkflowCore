using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>二值化诊断：阈值、光照变化。</summary>
public sealed class ThresholdTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "image.threshold";
    public override string AdvisorId => "threshold";
    public override string Title => "二值化诊断";
    public override IReadOnlyList<string> SupportedNodeTypes =>
        ["image.threshold", "image.threshold.adaptive", "image.dynamicThreshold", "jlvision.threshold", "region.segmentThreshold"];
    public override IReadOnlyList<string> MetricHints =>
        ["threshold", "backgroundMean", "foregroundMean", "foregroundRatio", "lightingVariation", "saturatedRatio", "noiseRatio"];
    public override IReadOnlyList<string> ParameterHints =>
        ["threshold", "blockSize", "c", "method", "invert"];
    public override IReadOnlyList<string> Capabilities => ["threshold", "lighting-variation"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var threshold = Number(context, "threshold", Metric(context, "threshold", 128));
        var background = Metric(context, "backgroundMean");
        var foreground = Metric(context, "foregroundMean");
        var ratio = Metric(context, "foregroundRatio");
        var variation = Metric(context, "lightingVariation");
        var saturated = Metric(context, "saturatedRatio");
        var noise = Metric(context, "noiseRatio");
        var method = Text(context, "method") ?? Text(context, "mode") ?? "manual";
        double? suggested = null;
        if (background is { } bgMeanValue && foreground is { } fgMeanValue)
            suggested = Math.Round((bgMeanValue + fgMeanValue) / 2, 3);

        draft.Observe($"threshold={Format(threshold)}");
        draft.Observe($"method={method}");
        if (background is { } bgShown) draft.Observe($"backgroundMean={Format(bgShown)}");
        if (foreground is { } fgShown) draft.Observe($"foregroundMean={Format(fgShown)}");
        if (ratio is { } ratioValue) draft.Observe($"foregroundRatio={Format(ratioValue)}");

        if (ratio is { } foregroundRatio && (foregroundRatio < 0.005 || foregroundRatio > 0.95))
        {
            var extreme = foregroundRatio < 0.005 ? "几乎全黑" : "几乎全白";
            draft.Finding("threshold-extreme", "Critical",
                $"前景比例 {Percent(foregroundRatio)}（{extreme}）；当前阈值 {Format(threshold)} 未落在背景/前景灰度之间。");
            if (suggested is { } midpoint)
                draft.Recommend("threshold", Format(threshold), Format(midpoint),
                    "按背景均值与前景均值的中点重设阈值：" + $"({Format(background!.Value)}+{Format(foreground!.Value)})/2={Format(midpoint)}。", 0.82, "Medium");
            else
                draft.Recommend("threshold", Format(threshold), Format(Math.Round(threshold * (foregroundRatio < 0.005 ? 0.8 : 1.2), 3)),
                    "当前阈值导致分割极端，先把阈值向中间灰度移动并核对前景比例。", 0.65, "Medium");
        }
        else if (background is { } bgClass && foreground is { } fgClass)
        {
            var low = Math.Min(bgClass, fgClass);
            var high = Math.Max(bgClass, fgClass);
            if (threshold <= low || threshold >= high)
            {
                var midpoint = Math.Round((low + high) / 2, 3);
                draft.Finding("threshold-outside-classes", "Warning",
                    $"阈值 {Format(threshold)} 不在背景/前景均值区间 [{Format(low)}, {Format(high)}] 内，分割不稳定。");
                draft.Recommend("threshold", Format(threshold), Format(midpoint),
                    "使用背景/前景均值中点或直方图双峰谷值，使阈值落在两类之间。", 0.8, "Medium");
            }
        }

        if (variation is { } variationValue && variationValue > 0.2)
        {
            draft.Finding("uneven-lighting", "Warning",
                $"光照变化强度 {Percent(variationValue)} 偏高；全局固定阈值在画面不同区域会产生不同分割结果。");
            var adaptiveMethod = context.Parameters?.ContainsKey("method") == true ? "method" : "mode";
            var canSwitchAdaptive = context.Parameters?.ContainsKey("method") == true || context.Parameters?.ContainsKey("mode") == true;
            if (canSwitchAdaptive)
                draft.Recommend(adaptiveMethod, method, "adaptive",
                    "切换到自适应阈值（局部均值/高斯）以吸收光照梯度；同时检查光源均匀性。", 0.78, "Low");
            else
                draft.Recommend("threshold", Format(threshold), Format(Math.Round(threshold, 3)),
                    "光照不均匀时单纯调整全局阈值无法根治；请先改善照明，或改用自适应阈值节点。", 0.55, "Medium");
            if (context.Parameters?.ContainsKey("blockSize") == true)
            {
                var blockSize = Number(context, "blockSize", 31);
                var suggestedBlock = Math.Max(3, blockSize > 15 ? blockSize - 2 : blockSize + 2);
                if (suggestedBlock % 2 == 0) suggestedBlock -= 1;
                draft.Recommend("blockSize", Format(blockSize), Format(suggestedBlock),
                    "光照变化明显时缩小自适应块大小（奇数），让局部阈值更贴合光照梯度。", 0.6, "Medium");
            }
        }

        if (saturated is { } saturatedValue && saturatedValue > 0.03)
        {
            draft.Finding("saturated-region", "Warning",
                $"饱和像素占比 {Percent(saturatedValue)}；过曝区域失去灰度梯度，任何阈值都无法正确分割。");
            draft.Observe($"saturatedRatio={Percent(saturatedValue)}");
        }

        if (noise is { } noiseValue && noiseValue > 0.1)
        {
            draft.Finding("noisy-segmentation", "Warning",
                $"阈值化噪声比例 {Percent(noiseValue)} 偏高；建议在二值化前加轻度滤波并核对阈值稳定性。");
            draft.Observe($"noiseRatio={Percent(noiseValue)}");
        }

        return Finalize(context, draft);
    }
}
