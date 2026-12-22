using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>直线拟合诊断：异常点、拟合残差、边缘数量。</summary>
public sealed class LineFitTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "measure.fitLine";
    public override string AdvisorId => "line-fit";
    public override string Title => "直线拟合诊断";
    public override IReadOnlyList<string> SupportedNodeTypes => ["measure.fitLine"];
    public override IReadOnlyList<string> MetricHints =>
        ["pointCount", "inlierCount", "outlierCount", "rmsError", "maxError", "inlierRatio"];
    public override IReadOnlyList<string> ParameterHints =>
        ["maxRmsError", "minInlierCount", "minInlierRatio", "seedInlierThresholdPx", "maxOutlierRatio"];
    public override IReadOnlyList<string> Capabilities => ["outliers", "fit-residual", "edge-count"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var pointCount = Metric(context, "pointCount") ?? Metric(context, "edgeCount");
        var inlierCount = Metric(context, "inlierCount");
        var outlierCount = Metric(context, "outlierCount");
        var rmsError = Metric(context, "rmsError");
        var maxError = Metric(context, "maxError");
        var maxRmsLimit = Number(context, "maxRmsError", 0);
        var minInlierCount = Number(context, "minInlierCount", 0);
        var seedThreshold = Number(context, "seedInlierThresholdPx", 0);
        var maxOutlierRatio = Number(context, "maxOutlierRatio", 0);

        draft.Observe($"pointCount={Format(pointCount ?? 0)}");
        if (inlierCount is { } inliers) draft.Observe($"inlierCount={Format(inliers)}");
        if (rmsError is { } rms) draft.Observe($"rmsError={Format(rms)}px");
        if (outlierCount is { } outliers) draft.Observe($"outlierCount={Format(outliers)}");

        if (pointCount is { } total)
        {
            var required = Math.Max(2, minInlierCount);
            if (total < required || (inlierCount is { } inl && inl < required))
            {
                var effective = total < required ? total : inlierCount ?? total;
                draft.Finding("insufficient-edge-points", "Critical",
                    $"参与拟合的边缘点仅 {Format(effective)}，少于要求 {Format(required)}；拟合结果对方差和噪声非常敏感。");
                draft.Recommend("minInlierCount", Format(minInlierCount), Format(Math.Max(2, Math.Floor(Math.Min(required, effective) * 0.7))),
                    "在确认边缘确实来自直线目标后，临时降低最小内点数量要求；更应优先扩大 ROI/改善对比度。", 0.68, "Medium");
                draft.Recommend("seedInlierThresholdPx", Format(seedThreshold), Format(seedThreshold > 0 ? Math.Round(seedThreshold * 1.5, 3) : 3),
                    "放宽初始内点距离阈值，让弱边缘先进入候选集再由鲁棒拟合剔除。", 0.72, "Medium");
            }
        }

        if (outlierCount is { } outliersCount && pointCount is > 0)
        {
            var ratio = outliersCount / pointCount.Value;
            if (ratio > 0.15 || (maxOutlierRatio > 0 && ratio > maxOutlierRatio))
            {
                draft.Finding("excessive-outliers", "Warning",
                    $"离群点占比 {Percent(ratio)}（{Format(outliersCount)}/{Format(pointCount.Value)}）偏高；背景杂物或错误边缘正在拉偏直线。");
                draft.Recommend("maxOutlierRatio", Format(maxOutlierRatio), Format(Math.Round(Math.Max(ratio, maxOutlierRatio) + 0.05, 3)),
                    "若确认目标直线本身完整，可适度提高允许的离群比例上限并复核内点。", 0.7, "Medium");
                draft.Recommend("seedInlierThresholdPx", Format(seedThreshold), Format(seedThreshold > 0 ? Math.Round(seedThreshold * 1.5, 3) : 2),
                    "提高内点种子阈值后再做鲁棒拟合，减少局部反光点被当作内点的概率。", 0.66, "Medium");
            }
        }

        if (rmsError is { } rmsValue && maxRmsLimit > 0 && rmsValue > maxRmsLimit)
        {
            draft.Finding("high-fit-residual", "Critical",
                $"拟合 RMS {Format(rmsValue)}px 超过门限 {Format(maxRmsLimit)}px；边缘点可能混入非目标直线。");
            draft.Recommend("seedInlierThresholdPx", Format(seedThreshold), Format(Math.Max(1, Math.Round(rmsValue * 1.5, 3))),
                "以当前 RMS 为参考收紧/调整种子阈值并重跑鲁棒拟合。", 0.76, "Medium");
            draft.Recommend("maxRmsError", Format(maxRmsLimit), Format(Math.Round(Math.Max(rmsValue * 1.1, maxRmsLimit), 3)),
                "仅当产品确实存在允许的弯曲/噪声时，才放宽 RMS 验收门限。", 0.6, "High");
        }
        else if (maxError is { } maxErr && maxRmsLimit > 0 && maxErr > maxRmsLimit * 4)
        {
            draft.Finding("local-outlier-large", "Warning",
                $"最大单点残差 {Format(maxErr)}px 远高于 RMS 门限 {Format(maxRmsLimit)}px，存在明显离群点。");
            draft.Recommend("seedInlierThresholdPx", Format(seedThreshold), Format(Math.Max(1, Math.Round(seedThreshold > 0 ? seedThreshold * 1.2 : 2, 3))),
                "适度放宽种子阈值并启用鲁棒拟合，避免单个反光点主导直线。", 0.68, "Medium");
        }

        return Finalize(context, draft);
    }
}
