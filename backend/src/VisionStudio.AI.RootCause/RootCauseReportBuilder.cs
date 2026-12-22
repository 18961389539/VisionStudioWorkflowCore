using System.Text;

namespace VisionStudio.AI.RootCause;

/// <summary>生成可解释、附带可点击证据与相关性/已确认原因区分的根因分析报告。</summary>
public static class RootCauseReportBuilder
{
    public static RootCauseReport Build(
        string question,
        ChangePointResult changePoint,
        IReadOnlyList<RootCauseSuspect> suspects,
        IReadOnlyList<RootCauseEvidenceItem> allEvidence,
        IReadOnlyList<string> unchangedControls,
        DateTimeOffset generatedAt)
    {
        var primary = suspects.FirstOrDefault();
        var recommendedChecks = suspects
            .SelectMany(s => s.RecommendedActions)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var sb = new StringBuilder();
        if (changePoint.Detected && changePoint.AnomalyStartedAt is { } startedAt)
        {
            sb.AppendLine($"异常开始时间：{startedAt:HH:mm:ss}（{startedAt:O}）");
            sb.AppendLine($"NG 率从 {changePoint.BaselineNgRate:P1} 上升至 {changePoint.AnomalyNgRate:P1}。");
        }
        else
        {
            sb.AppendLine($"未检测到显著的 NG 率突变变点（当前整体 NG 率 {changePoint.AnomalyNgRate:P1}）。");
        }

        if (primary is not null)
        {
            var label = primary.ConclusionKind == RootCauseConclusionKind.ConfirmedCause ? "已确认原因" : "主要嫌疑（相关性推断）";
            sb.AppendLine($"{label}：{primary.Title}（置信度 {primary.Confidence:P0}）");
            sb.AppendLine("支持证据：");
            foreach (var ev in primary.SupportingEvidence)
                sb.AppendLine($"- {ev.Summary}");
            foreach (var uc in unchangedControls)
                sb.AppendLine($"- {uc}");
            if (primary.RecommendedActions.Count > 0)
                sb.AppendLine($"建议：{string.Join("；", primary.RecommendedActions)}");
        }
        else
        {
            sb.AppendLine("暂未定位到明确根因嫌疑，建议补充图像质量指标、配方变更或设备遥测数据后重试。");
        }

        return new RootCauseReport(
            ReportId: $"rc-{Guid.NewGuid():N}",
            Question: question,
            AnomalyStartedAt: changePoint.AnomalyStartedAt,
            BaselineNgRate: changePoint.BaselineNgRate,
            AnomalyNgRate: changePoint.AnomalyNgRate,
            PrimarySuspect: primary,
            Suspects: suspects,
            AllEvidence: allEvidence,
            UnchangedControls: unchangedControls,
            RecommendedChecks: recommendedChecks,
            Summary: sb.ToString().Trim(),
            GeneratedAt: generatedAt);
    }
}
