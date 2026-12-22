using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>模板匹配诊断：相似度、角度、搜索区域。</summary>
public sealed class TemplateMatchTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "match.template";
    public override string AdvisorId => "template-match";
    public override string Title => "模板匹配诊断";
    public override IReadOnlyList<string> SupportedNodeTypes =>
        ["match.template", "match.shape", "match.feature", "match.homography"];
    public override IReadOnlyList<string> MetricHints =>
        ["score", "angleDeg", "matchCount", "expectedCount", "clutterRatio", "overlapRatio", "searchAreaRatio"];
    public override IReadOnlyList<string> ParameterHints =>
        ["minScore", "angleRangeDeg", "angleStepDeg", "maxTargets", "minCenterDistance"];
    public override IReadOnlyList<string> Capabilities => ["match-score", "pose-angle", "search-area"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var score = Metric(context, "score");
        var minScore = Number(context, "minScore", 0.5);
        var angle = Metric(context, "angleDeg");
        var angleRange = Number(context, "angleRangeDeg", 0);
        var matchCount = Metric(context, "matchCount");
        var expectedCount = Metric(context, "expectedCount");
        var clutter = Metric(context, "clutterRatio");
        var overlap = Metric(context, "overlapRatio");
        var searchAreaRatio = Metric(context, "searchAreaRatio");

        draft.Observe($"minScore={Format(minScore)}");
        if (score is { } scoreValue) draft.Observe($"score={Format(scoreValue)}");
        if (angle is { } angleShown) draft.Observe($"angleDeg={Format(angleShown)}");
        if (searchAreaRatio is { } area) draft.Observe($"searchAreaRatio={Format(area)}");

        if (score is { } scoreResult && scoreResult < minScore)
        {
            var suggested = Math.Round(Math.Max(0.1, minScore - 0.05), 3);
            draft.Finding("low-match-score", "Warning",
                $"匹配得分 {Format(scoreResult)} 低于门槛 {Format(minScore)}；可能模板/光照变化、角度超范围或搜索区域不完整。");
            draft.Recommend("minScore", Format(minScore), Format(suggested),
                "在确认误匹配可控的前提下，小幅降低相似度门槛（不超过 0.05）；并优先检查模板质量与光照。", 0.74, "Medium");
        }
        else if (score is { } near && minScore > 0 && near >= minScore && near < minScore + 0.08)
        {
            draft.Finding("match-score-margin-small", "Warning",
                $"匹配得分 {Format(near)} 仅略高于门槛 {Format(minScore)}，光照或工件批次波动容易导致漏匹配。");
            draft.Recommend("minScore", Format(minScore), Format(Math.Round(Math.Max(0.1, minScore - 0.03), 3)),
                "保留 3% 左右安全裕量，避免边缘样本被门槛拦截。", 0.62, "Medium");
        }

        if (angle is { } measuredAngle && angleRange > 0 && Math.Abs(measuredAngle) >= angleRange * 0.45)
        {
            var nextRange = Math.Min(360, Math.Ceiling(angleRange * 1.25));
            draft.Finding("angle-near-range-boundary", "Warning",
                $"匹配角度 {Format(measuredAngle)}° 接近角度搜索范围 ±{Format(angleRange / 2)}° 的边界，角度波动会产生漏匹配。");
            draft.Recommend("angleRangeDeg", Format(angleRange), Format(nextRange),
                "扩大角度搜索范围并保持步进不变，覆盖工件旋转边界。", 0.78, "Low");
        }

        if (matchCount is { } count && expectedCount is { } expected && count > expected)
        {
            draft.Finding("too-many-matches-possible-clutter", "Warning",
                $"匹配数量 {Format(count)} 超过期望 {Format(expected)}；搜索区域可能过大或背景杂物干扰。");
            if (searchAreaRatio is > 0.6)
                draft.Recommend("searchRoi", "当前搜索区域", "将搜索 ROI 缩小到工件可能出现的区域",
                    "搜索区域占图像比例过大时，相似纹理容易产生误匹配；优先收紧 ROI（画布 ROI 叠加层）。", 0.7, "Medium");
            draft.Recommend("minScore", Format(minScore), Format(Math.Min(0.95, Math.Round(minScore + 0.05, 3))),
                "提高相似度门槛以抑制弱误匹配。", 0.64, "Medium");
        }

        if ((clutter is { } clutterValue && clutterValue > 0.3) || (overlap is { } overlapValue && overlapValue > 0.2))
        {
            draft.Finding("cluttered-search-area", "Warning",
                "搜索区域背景杂乱或候选框重叠比例偏高，存在误匹配风险。");
            draft.Recommend("searchRoi", "当前搜索区域", "缩小搜索 ROI 并排除干扰纹理",
                "限制搜索区域可降低背景干扰；若为多目标，请提高 minCenterDistance 或 maxTargets 约束。", 0.72, "Medium");
            if (context.Parameters?.ContainsKey("minCenterDistance") == true)
            {
                var distance = Number(context, "minCenterDistance", 0);
                draft.Recommend("minCenterDistance", Format(distance), Format(Math.Max(distance + 5, distance * 1.2)),
                    "增大候选中心最小距离，抑制重叠误匹配。", 0.65, "Medium");
            }
        }

        return Finalize(context, draft);
    }
}
