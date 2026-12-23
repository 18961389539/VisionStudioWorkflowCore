using System.Text;

namespace VisionStudio.AI.RootCause;

/// <summary>生成可解释、附带四级证据等级、可点击证据与证据评分依据的根因分析报告。</summary>
public static class RootCauseReportBuilder
{
    public static RootCauseReport Build(
        string question,
        ChangePointResult changePoint,
        IReadOnlyList<RootCauseSuspect> suspects,
        IReadOnlyList<RootCauseEvidenceItem> allEvidence,
        IReadOnlyList<string> unchangedControls,
        DateTimeOffset generatedAt,
        IReadOnlyList<RootCauseTimelineEvent>? postAnomalyChanges = null,
        string? reportId = null)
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
            var label = primary.ConclusionKind switch
            {
                RootCauseConclusionKind.ConfirmedCause => "已确认根因",
                RootCauseConclusionKind.CorrelatedSuspect => "主要嫌疑（相关性推断）",
                _ => "已观测变化（待验证相关性）"
            };
            var levelLabel = FormatEvidenceLevel(primary.EvidenceLevel);
            sb.AppendLine($"{label}：{primary.Title}｜证据等级：{levelLabel}｜证据评分：{primary.EvidenceScore}/100（{primary.ScoreSummary}）");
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

        if (postAnomalyChanges is { Count: > 0 })
        {
            sb.AppendLine("异常发生后的排查/变更记录（不作为原始根因）：");
            foreach (var pac in postAnomalyChanges)
                sb.AppendLine($"- {pac.Timestamp:HH:mm:ss} {pac.Summary}");
        }

        return new RootCauseReport(
            ReportId: string.IsNullOrWhiteSpace(reportId) ? $"rc-{Guid.NewGuid():N}" : reportId,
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
            GeneratedAt: generatedAt,
            PostAnomalyChanges: postAnomalyChanges);
    }

    public static string FormatEvidenceLevel(EvidenceLevel level) => level switch
    {
        EvidenceLevel.L1_ChangeDetected => "L1（已检测到变化）",
        EvidenceLevel.L2_StatisticallyCorrelated => "L2（与异常存在统计相关）",
        EvidenceLevel.L3_ReplayVerified => "L3（已通过历史图像回放验证）",
        EvidenceLevel.L4_Confirmed => "L4（已通过受控复验或工程师确认）",
        _ => level.ToString()
    };
}
