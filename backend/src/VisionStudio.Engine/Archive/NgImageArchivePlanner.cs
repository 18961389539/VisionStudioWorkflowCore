using System.Globalization;
using System.Text;

namespace VisionStudio.Engine.Archive;

/// <summary>候选归档项：一次检测产出的图片与判定结果（来自运行结果/追溯记录）。</summary>
public sealed record ArchiveCandidate(
    string SourceKey,
    bool Pass,
    string? DefectType = null,
    string? StationId = null,
    string? PartId = null,
    string? ContentHash = null,
    DateTimeOffset? Timestamp = null);

/// <summary>
/// NG 归档策略。默认只归档 NG（Pass=false），按日期分目录，无配额、按内容哈希去重。
/// 目录约定与 output.saveImage 一致：<c>Base/[yyyy-MM-dd]/NG|OK/</c>。
/// </summary>
public sealed record NgArchivePolicy(
    bool NgOnly = true,
    bool SplitByDate = true,
    string BaseDirectory = "artifacts/ng",
    string Extension = ".png",
    int? MaxArchiveCount = null,
    bool DedupeByContentHash = true);

/// <summary>一条归档条目：源引用 → 目标路径 + 归档元数据（用于索引清单）。</summary>
public sealed record ArchiveEntry(
    string SourceKey,
    string TargetPath,
    string Disposition,
    string? DefectType,
    string? StationId,
    string? PartId,
    DateTimeOffset Timestamp);

/// <summary>被跳过/淘汰的候选：稳定 reason（ok-filtered / duplicate / quota-evicted）。</summary>
public sealed record ArchiveSkipped(string SourceKey, string Reason);

/// <summary>归档编排结果：要写入的条目 + 跳过清单 + 超配额淘汰清单。</summary>
public sealed record NgArchivePlan(
    IReadOnlyList<ArchiveEntry> Entries,
    IReadOnlyList<ArchiveSkipped> Skipped,
    IReadOnlyList<ArchiveSkipped> Evicted,
    int TotalNg,
    int ArchivedNg);

/// <summary>
/// NG 图片自动归档编排服务（2026-12，纯逻辑）。
/// 站在 output.saveImage 之上做“批量编排”：按判定过滤（默认 NG）、内容哈希去重、按日期/结果分目录、
/// 配额淘汰（保留最新 N 张）、生成索引清单。真正的落盘复制交给归档 sink / output.saveImage 节点。
/// 纯函数、可单测，便于在“失败即归档”闭环里稳定复现决策。
/// </summary>
public static class NgImageArchivePlanner
{
    private static readonly char[] InvalidChars = "<>:\"/\\|?*".ToCharArray();

    public static NgArchivePlan Plan(
        IEnumerable<ArchiveCandidate> candidates, NgArchivePolicy? policy, DateTimeOffset now, int existingArchiveCount = 0)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var options = policy ?? new NgArchivePolicy();
        var skipped = new List<ArchiveSkipped>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ng = new List<(ArchiveCandidate Candidate, ArchiveEntry Entry)>();

        foreach (var candidate in candidates)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            if (options.NgOnly && candidate.Pass)
            {
                skipped.Add(new ArchiveSkipped(candidate.SourceKey, "ok-filtered"));
                continue;
            }

            var dedupeKey = options.DedupeByContentHash && !string.IsNullOrWhiteSpace(candidate.ContentHash)
                ? "h:" + candidate.ContentHash
                : "s:" + candidate.SourceKey;
            if (!seen.Add(dedupeKey))
            {
                skipped.Add(new ArchiveSkipped(candidate.SourceKey, "duplicate"));
                continue;
            }

            var timestamp = candidate.Timestamp ?? now;
            ng.Add((candidate, BuildEntry(candidate, options, timestamp)));
        }

        var evicted = new List<ArchiveSkipped>();
        List<ArchiveEntry> entries;
        if (options.MaxArchiveCount is { } max && max > 0)
        {
            var available = Math.Max(0, max - Math.Max(0, existingArchiveCount));
            var ordered = ng.OrderBy(item => item.Entry.Timestamp).ToList(); // 旧 → 新
            var dropCount = Math.Max(0, ordered.Count - available);
            var dropped = ordered.Take(dropCount).Select(item => item.Candidate.SourceKey).ToHashSet(StringComparer.Ordinal);
            foreach (var item in ordered.Take(dropCount))
                evicted.Add(new ArchiveSkipped(item.Candidate.SourceKey, "quota-evicted"));
            entries = ng.Where(item => !dropped.Contains(item.Candidate.SourceKey)).Select(item => item.Entry).ToList();
        }
        else
        {
            entries = ng.Select(item => item.Entry).ToList();
        }

        return new NgArchivePlan(entries, skipped, evicted, ng.Count, entries.Count);
    }

    /// <summary>生成可读归档清单（Markdown 索引，供现场追溯与交接）。</summary>
    public static string RenderManifest(NgArchivePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var sb = new StringBuilder();
        sb.AppendLine("# NG 图片归档清单");
        sb.AppendFormat("- 归档张数: {0}  (NG 总数 {1})，跳过 {2}，淘汰 {3}\n",
            plan.ArchivedNg, plan.TotalNg, plan.Skipped.Count, plan.Evicted.Count);
        sb.AppendLine();
        if (plan.Entries.Count > 0)
        {
            sb.AppendLine("| 时间 | 工站 | 产品 | 缺陷 | 目标路径 |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var entry in plan.Entries)
                sb.AppendFormat("| {0} | {1} | {2} | {3} | {4} |\n",
                    entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    entry.StationId ?? "-", entry.PartId ?? "-", entry.DefectType ?? "-", entry.TargetPath);
        }
        if (plan.Skipped.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 跳过");
            foreach (var skip in plan.Skipped) sb.AppendFormat("- {0}: {1}\n", skip.SourceKey, skip.Reason);
        }
        if (plan.Evicted.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 超配额淘汰（最旧优先）");
            foreach (var evict in plan.Evicted) sb.AppendFormat("- {0}: {1}\n", evict.SourceKey, evict.Reason);
        }
        return sb.ToString();
    }

    private static ArchiveEntry BuildEntry(ArchiveCandidate candidate, NgArchivePolicy policy, DateTimeOffset timestamp)
    {
        var disposition = candidate.Pass ? "OK" : "NG";
        var directory = policy.BaseDirectory;
        if (policy.SplitByDate)
            directory = Path.Combine(directory, timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        directory = Path.Combine(directory, disposition);

        var hash = string.IsNullOrWhiteSpace(candidate.ContentHash)
            ? Guid.NewGuid().ToString("N")[..8]
            : candidate.ContentHash![..Math.Min(8, candidate.ContentHash.Length)];
        var components = new[] { candidate.StationId, candidate.PartId, candidate.DefectType }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Select(part => Sanitize(part!))
            .ToList();
        components.Add(timestamp.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture));
        components.Add(hash);
        var fileName = Sanitize(string.Join("_", components)) + NormalizeExtension(policy.Extension);
        return new ArchiveEntry(candidate.SourceKey, Path.Combine(directory, fileName), disposition,
            candidate.DefectType, candidate.StationId, candidate.PartId, timestamp);
    }

    private static string NormalizeExtension(string extension)
    {
        var value = string.IsNullOrWhiteSpace(extension) ? ".png" : extension.Trim();
        if (!value.StartsWith('.')) value = "." + value;
        // 仅清洗控制字符/非法文件名字符，保留前导点。
        var cleaned = new string(value.Select(ch => ch < 32 || InvalidChars.Contains(ch) ? '_' : ch).ToArray());
        return cleaned.Length == 0 ? ".png" : cleaned;
    }

    private static string Sanitize(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
            sb.Append(ch < 32 || InvalidChars.Contains(ch) ? '_' : ch);
        var cleaned = sb.ToString().Trim(' ', '.');
        if (cleaned.Length == 0) cleaned = "_";
        return cleaned.Length > 180 ? cleaned[..180] : cleaned;
    }
}