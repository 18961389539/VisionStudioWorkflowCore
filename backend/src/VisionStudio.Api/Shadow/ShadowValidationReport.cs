using System.Text;
using System.Text.Json;

namespace VisionStudio.Api.Shadow;

public sealed record ShadowValidationReport(
    string ShadowSessionId,
    string StationId,
    string? PrimaryLabel,
    string? CandidateLabel,
    bool Active,
    DateTimeOffset StartedAt,
    DateTimeOffset? StoppedAt,
    ShadowComparisonMetrics Metrics,
    ShadowResourceStatus ResourceStatus,
    IReadOnlyList<ShadowDisagreementRecord> RecentDisagreements,
    string Summary,
    DateTimeOffset GeneratedAt)
{
    public string ExportMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Shadow Mode 配方验证报告（{ShadowSessionId}）");
        sb.AppendLine();
        sb.AppendLine($"- 工位：{StationId}");
        sb.AppendLine($"- 正式配方：{PrimaryLabel ?? "Primary"}");
        sb.AppendLine($"- 候选配方：{CandidateLabel ?? "Candidate"}");
        sb.AppendLine($"- 生成时间：{GeneratedAt:O}");
        sb.AppendLine();
        sb.AppendLine("| 指标 | 正式配方 | 候选配方 |");
        sb.AppendLine("| --- | --- | --- |");
        sb.AppendLine($"| 检测数量 | {Metrics.TotalCompared} | {Metrics.TotalCompared} |");
        sb.AppendLine($"| OK 数量 | {Metrics.PrimaryOk} | {Metrics.ShadowOk} |");
        sb.AppendLine($"| NG 数量 | {Metrics.PrimaryNg} | {Metrics.ShadowNg} |");
        sb.AppendLine($"| REVIEW 数量 | {Metrics.PrimaryReview} | {Metrics.ShadowReview} |");
        sb.AppendLine($"| 异常数量 | {Metrics.PrimaryError} | {Metrics.ShadowError} |");
        sb.AppendLine($"| 平均耗时 | {Metrics.PrimaryAverageDurationMs:0.#}ms | {Metrics.ShadowAverageDurationMs:0.#}ms |");
        sb.AppendLine($"| P99 耗时 | {Metrics.PrimaryP99DurationMs:0.#}ms | {Metrics.ShadowP99DurationMs:0.#}ms |");
        sb.AppendLine($"| 判定不一致 | {Metrics.DisagreementCount} 件 | {Metrics.DisagreementCount} 件 |");
        sb.AppendLine();
        sb.AppendLine("| 帧核验指标 | 值 |");
        sb.AppendLine("| --- | --- |");
        sb.AppendLine($"| 有效可比样本 | {Metrics.ValidComparableCount} |");
        sb.AppendLine($"| 有效一致率 | {(Metrics.AgreementRate is { } agreement ? agreement.ToString("P2") : "无有效可比样本")} |");
        sb.AppendLine($"| 有效可比差异 | {Metrics.ComparableDisagreementCount} |");
        sb.AppendLine($"| 未核验（缺少一侧或双方摘要） | {Metrics.FrameMissingCount} |");
        sb.AppendLine($"| 错帧（双方摘要不同） | {Metrics.FrameConsistencyMismatched} |");
        sb.AppendLine($"| 帧核验覆盖率 | {(Metrics.FrameVerificationCoverageRate is { } coverage ? coverage.ToString("P2") : "无样本")} |");
        sb.AppendLine($"| 同帧率 | {(Metrics.FrameSameRate is { } sameFrame ? sameFrame.ToString("P2") : "无有效可比样本")} |");
        sb.AppendLine();
        sb.AppendLine($"说明：{Summary}");
        return sb.ToString();
    }

    public string ExportJson()
        => JsonSerializer.Serialize(this, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
}
