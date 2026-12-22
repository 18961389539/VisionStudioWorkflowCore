using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>卡尺测量诊断：边缘极性、阈值、搜索距离。</summary>
public sealed class CaliperTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "measure.caliper";
    public override string AdvisorId => "caliper";
    public override string Title => "卡尺测量诊断";
    public override IReadOnlyList<string> SupportedNodeTypes =>
        ["measure.caliper", "measure.caliperWidth", "measure.caliperLine", "measure.caliperArray", "measure.fuzzyCaliper", "measure.fuzzyEdge"];
    public override IReadOnlyList<string> MetricHints =>
        ["validEdges", "expectedEdges", "meanContrast", "polarityMismatchRatio", "edgeOffsetPx"];
    public override IReadOnlyList<string> ParameterHints =>
        ["edgeThreshold", "polarity", "sampleWidth", "direction", "sigma"];
    public override IReadOnlyList<string> Capabilities => ["edge-polarity", "threshold", "search-distance"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var thresholdName = context.Parameters?.ContainsKey("edgeThreshold") == true ? "edgeThreshold" : "minContrast";
        var threshold = Number(context, thresholdName, 12);
        var searchName = context.Parameters?.ContainsKey("sampleWidth") == true ? "sampleWidth"
            : context.Parameters?.ContainsKey("searchDistance") == true ? "searchDistance" : "radialBand";
        var searchDistance = Number(context, searchName, 10);
        var polarity = Text(context, "polarity") ?? "Any";
        var validEdges = Metric(context, "validEdges") ?? Metric(context, "edgeCount");
        var expectedEdges = Metric(context, "expectedEdges");
        var meanContrast = Metric(context, "meanContrast");
        var mismatch = Metric(context, "polarityMismatchRatio");
        var offset = Metric(context, "edgeOffsetPx");

        draft.Observe($"edgeThreshold={Format(threshold)}");
        draft.Observe($"searchParameter={searchName}:{Format(searchDistance)}");
        draft.Observe($"polarity={polarity}");
        if (validEdges is { } valid) draft.Observe($"validEdges={Format(valid)}" + (expectedEdges is { } expected ? $"/{Format(expected)}" : string.Empty));
        if (meanContrast is { } contrast) draft.Observe($"meanContrast={Format(contrast)}");

        if (validEdges is { } edges)
        {
            var required = expectedEdges ?? Metric(context, "minRequiredEdges");
            if (required is > 0 && edges < required * 0.6)
            {
                draft.Finding("insufficient-edges", "Critical",
                    $"有效边缘 {Format(edges)} 少于期望 {Format(required ?? 0)} 的 60%；搜索距离或对比度阈值可能过严，导致边缘漏检。");
                draft.Recommend(searchName, Format(searchDistance), Format(Math.Round(searchDistance * 1.5, 4)),
                    "扩大卡尺搜索距离，让目标边缘落入采样范围。", 0.86, "Low");
                draft.Recommend(thresholdName, Format(threshold), Format(Math.Max(1, Math.Round(threshold * 0.7, 3))),
                    "降低边缘阈值以保留弱边缘；调整后用验证数据集回归。", 0.78, "Medium");
            }
        }

        if (meanContrast is { } mean && mean < threshold)
        {
            draft.Finding("low-edge-contrast", "Warning",
                $"平均边缘对比度 {Format(mean)} 低于阈值 {Format(threshold)}；请同时排查照明/曝光与阈值设置。");
            draft.Recommend(thresholdName, Format(threshold), Format(Math.Max(1, Math.Round(threshold * 0.7, 3))),
                "对比度偏低时可适度降低边缘阈值以保留弱边缘。", 0.78, "Medium");
        }

        if (mismatch is { } ratio && ratio > 0.3)
        {
            var flipped = polarity.Equals("positive", StringComparison.OrdinalIgnoreCase) || polarity.Equals("bright", StringComparison.OrdinalIgnoreCase)
                ? (polarity.Equals("positive", StringComparison.OrdinalIgnoreCase) ? "negative" : "dark")
                : polarity.Equals("negative", StringComparison.OrdinalIgnoreCase) || polarity.Equals("dark", StringComparison.OrdinalIgnoreCase)
                    ? (polarity.Equals("negative", StringComparison.OrdinalIgnoreCase) ? "positive" : "bright")
                    : "Any";
            draft.Finding("polarity-mismatch", "Warning",
                $"边缘极性不匹配比例 {Percent(ratio)}；当前 polarity='{polarity}' 可能与实际明暗跳变方向相反。");
            draft.Recommend("polarity", polarity, flipped,
                "按实际边缘明暗跳变方向翻转极性（无法确定时先用 Any 定位，再固化方向）。", 0.82, "Medium");
        }

        if (offset is { } edgeOffset && searchDistance > 0 && edgeOffset > searchDistance * 0.8)
        {
            draft.Finding("edge-near-search-boundary", "Warning",
                $"边缘偏移 {Format(edgeOffset)}px 接近搜索距离 {Format(searchDistance)}px 的边界，弱边缘可能被截断。");
            draft.Recommend(searchName, Format(searchDistance), Format(Math.Round(searchDistance * 1.5, 4)),
                "扩大搜索距离，避免目标边缘落在搜索边界之外。", 0.8, "Low");
        }

        return Finalize(context, draft);
    }
}
