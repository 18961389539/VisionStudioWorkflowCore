using System.Globalization;
using System.Text;

namespace VisionStudio.Engine.Maintenance;

/// <summary>一条标定版本的有效期与归属信息（来自 CalibrationWorkspace 的版本/发布记录）。</summary>
public sealed record CalibrationExpiryRecord(
    string CalibrationId,
    string Version,
    DateTimeOffset? ValidFrom = null,
    DateTimeOffset? ValidUntil = null,
    string? StationId = null,
    string? AssetType = null);

public enum CalibrationExpiryStatus
{
    Valid,
    ExpiringSoon,
    Expired,
    NotYetValid,
    NoExpiry
}

public sealed record CalibrationExpiryItem(
    string CalibrationId,
    string Version,
    CalibrationExpiryStatus Status,
    int? DaysRemaining,
    string Message);

public sealed record CalibrationExpiryReport(
    IReadOnlyList<CalibrationExpiryItem> Items,
    int ValidCount,
    int ExpiringSoonCount,
    int ExpiredCount,
    int NotYetValidCount,
    int NoExpiryCount);

/// <summary>
/// 标定有效性巡检（2026-12）：集中扫描标定版本的 validFrom/validUntil，给出已过期、临近到期、
/// 尚未生效与无期限的清单与到期天数，供“标定到期巡检/预警看板”使用。纯函数、可单测。
/// </summary>
public static class CalibrationExpiryInspector
{
    public static CalibrationExpiryReport Inspect(
        IEnumerable<CalibrationExpiryRecord> records, DateTimeOffset now, int warningDays = 30)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (warningDays < 0) warningDays = 0;
        var items = new List<CalibrationExpiryItem>();

        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record);
            var label = $"{record.CalibrationId}@{record.Version}";
            if (record.ValidFrom is { } from && now < from)
            {
                items.Add(new CalibrationExpiryItem(record.CalibrationId, record.Version, CalibrationExpiryStatus.NotYetValid,
                    null, $"{label} 尚未生效（{from:yyyy-MM-dd} 起生效）。"));
                continue;
            }
            if (record.ValidUntil is not { } until)
            {
                items.Add(new CalibrationExpiryItem(record.CalibrationId, record.Version, CalibrationExpiryStatus.NoExpiry,
                    null, $"{label} 未设置有效期（视为长期有效，建议补有效期以便巡检）。"));
                continue;
            }

            var days = (int)Math.Ceiling((until - now).TotalDays);
            if (days <= 0)
            {
                items.Add(new CalibrationExpiryItem(record.CalibrationId, record.Version, CalibrationExpiryStatus.Expired,
                    days, $"{label} 已于 {until:yyyy-MM-dd} 过期（{Math.Abs(days)} 天前），请重新标定并发布。"));
            }
            else if (days <= warningDays)
            {
                items.Add(new CalibrationExpiryItem(record.CalibrationId, record.Version, CalibrationExpiryStatus.ExpiringSoon,
                    days, $"{label} 将于 {until:yyyy-MM-dd} 到期（剩余 {days} 天），请安排复标。"));
            }
            else
            {
                items.Add(new CalibrationExpiryItem(record.CalibrationId, record.Version, CalibrationExpiryStatus.Valid,
                    days, $"{label} 有效，剩余 {days} 天。"));
            }
        }

        var ordered = items
            .OrderBy(item => Rank(item.Status))
            .ThenBy(item => item.DaysRemaining ?? int.MaxValue)
            .ThenBy(item => item.CalibrationId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new CalibrationExpiryReport(
            ordered,
            ordered.Count(item => item.Status == CalibrationExpiryStatus.Valid),
            ordered.Count(item => item.Status == CalibrationExpiryStatus.ExpiringSoon),
            ordered.Count(item => item.Status == CalibrationExpiryStatus.Expired),
            ordered.Count(item => item.Status == CalibrationExpiryStatus.NotYetValid),
            ordered.Count(item => item.Status == CalibrationExpiryStatus.NoExpiry));
    }

    /// <summary>生成可读巡检报告（Markdown 表），用于看板/交接。</summary>
    public static string RenderMarkdown(CalibrationExpiryReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        sb.AppendLine("# 标定到期巡检");
        sb.AppendFormat("- 有效 {0}，临近到期 {1}，已过期 {2}，未生效 {3}，无期限 {4}\n",
            report.ValidCount, report.ExpiringSoonCount, report.ExpiredCount, report.NotYetValidCount, report.NoExpiryCount);
        sb.AppendLine();
        sb.AppendLine("| 标定 | 版本 | 状态 | 剩余天数 | 说明 |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var item in report.Items)
            sb.AppendFormat("| {0} | {1} | {2} | {3} | {4} |\n",
                item.CalibrationId, item.Version, StatusText(item.Status),
                item.DaysRemaining?.ToString(CultureInfo.InvariantCulture) ?? "-", item.Message);
        return sb.ToString();
    }

    private static int Rank(CalibrationExpiryStatus status) => status switch
    {
        CalibrationExpiryStatus.Expired => 0,
        CalibrationExpiryStatus.ExpiringSoon => 1,
        CalibrationExpiryStatus.NotYetValid => 2,
        CalibrationExpiryStatus.NoExpiry => 3,
        _ => 4
    };

    private static string StatusText(CalibrationExpiryStatus status) => status switch
    {
        CalibrationExpiryStatus.Valid => "有效",
        CalibrationExpiryStatus.ExpiringSoon => "临近到期",
        CalibrationExpiryStatus.Expired => "已过期",
        CalibrationExpiryStatus.NotYetValid => "未生效",
        _ => "无期限"
    };
}