using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api;

/// <summary>
/// 追溯查询的筛选与统计口径。从 <c>TraceabilityStore.cs</c> 拆出：主文件已到 600 行体积预算，
/// 而这两块恰好是"同一份筛选语义的两个消费者"（分页、统计），单独成文件便于一起改。
/// </summary>
public sealed partial class TraceabilityStore
{
    private static IQueryable<RunTraceEntity> ApplyTraceFilter(IQueryable<RunTraceEntity> source, TraceQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.JobId))
        {
            var jid = query.JobId.Trim();
            source = source.Where(x => x.JobId == jid);
        }
        if (query.JobVersion is { } version)
            source = source.Where(x => x.JobVersion == version);
        if (!string.IsNullOrWhiteSpace(query.Disposition))
        {
            // 直接等值比较：写入端与迁移 v42 已保证库内 Disposition 为大写，
            // 套 UPPER() 会让 ix_run_traces_disposition_started 失效。
            var d = query.Disposition.Trim().ToUpperInvariant();
            source = source.Where(x => x.Disposition == d);
        }
        if (!string.IsNullOrWhiteSpace(query.ExecutionStatus))
        {
            // ExecutionStatus 的值是 Complete / Cancelled / Failed（首字母大写，展示在用），
            // 不能像 disposition 那样归一，故这里保留大小写不敏感比较。
            var es = query.ExecutionStatus.Trim().ToUpperInvariant();
            source = source.Where(x => x.ExecutionStatus.ToUpper() == es);
        }
        if (!string.IsNullOrWhiteSpace(query.Source))
        {
            var src = query.Source.Trim();
            source = source.Where(x => x.Source == src);
        }
        if (!string.IsNullOrWhiteSpace(query.RunIdPrefix))
        {
            var prefix = query.RunIdPrefix.Trim() + "%";
            source = source.Where(x => EF.Functions.Like(x.RunId, prefix));
        }
        if (!string.IsNullOrWhiteSpace(query.WorkflowKeyword))
        {
            var kw = "%" + query.WorkflowKeyword.Trim() + "%";
            source = source.Where(x => EF.Functions.Like(x.WorkflowName, kw) || EF.Functions.Like(x.WorkflowId, kw));
        }
        if (!string.IsNullOrWhiteSpace(query.ErrorCode))
        {
            var ec = query.ErrorCode.Trim().ToUpperInvariant();
            source = source.Where(x => x.ErrorCode != null && x.ErrorCode.ToUpper() == ec);
        }
        if (query.From is { } from) source = source.Where(x => x.StartedAt >= from);
        if (query.To is { } to) source = source.Where(x => x.StartedAt <= to);
        if (!string.IsNullOrWhiteSpace(query.WorkflowHash))
        {
            var hash = query.WorkflowHash.Trim();
            source = source.Where(x => x.WorkflowHash != null && x.WorkflowHash == hash);
        }
        return source;
    }

    private static async Task<TraceStats> ComputeStatsAsync(IQueryable<RunTraceEntity> query, CancellationToken ct)
    {
        var agg = await query
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                // 同上：库内已归一为大写，这里去掉 UPPER() 才能走索引/减少每行函数调用。
                Ok = g.Sum(x => x.Disposition == "OK" ? 1 : 0),
                Ng = g.Sum(x => x.Disposition == "NG" ? 1 : 0),
                Review = g.Sum(x => x.Disposition == "REVIEW" ? 1 : 0),
                Error = g.Sum(x => x.Disposition == "ERROR" ? 1 : 0),
                Unknown = g.Sum(x => x.Disposition == "UNKNOWN" ? 1 : 0),
                Skipped = g.Sum(x => x.Disposition == "SKIPPED" ? 1 : 0),
                Cancelled = g.Sum(x => x.Disposition == "CANCELLED" ? 1 : 0),
                InitialOk = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "OK" ? 1 : 0),
                InitialNg = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "NG" ? 1 : 0),
                InitialReview = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "REVIEW" ? 1 : 0),
                InitialError = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "ERROR" ? 1 : 0),
                InitialUnknown = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "UNKNOWN" ? 1 : 0),
                InitialSkipped = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "SKIPPED" ? 1 : 0),
                InitialCancelled = g.Sum(x => (x.InitialDisposition ?? x.Disposition) == "CANCELLED" ? 1 : 0),
                ManualReviewTotal = g.Sum(x => x.ReviewedDisposition != null ? 1 : 0),
                ManualReviewPassed = g.Sum(x => x.ReviewedDisposition == "OK" ? 1 : 0),
                ManualReviewRejected = g.Sum(x => x.ReviewedDisposition == "NG" ? 1 : 0),
                Avg = g.Average(x => x.TotalDurationMs)
            })
            .FirstOrDefaultAsync(ct);
        if (agg is null)
        {
            var emptyMetrics = VisionStudio.Abstractions.QualityDispositions.ComputeMetrics(new VisionStudio.Abstractions.QualityDispositionCounts());
            return new TraceStats(0, 0, 0, 0, 0, 0, QualityMetrics: emptyMetrics);
        }

        var currentCounts = new VisionStudio.Abstractions.QualityDispositionCounts(
            agg.Ok, agg.Ng, agg.Review, agg.Error, agg.Unknown, agg.Skipped, agg.Cancelled);
        var initialCounts = new VisionStudio.Abstractions.QualityDispositionCounts(
            agg.InitialOk, agg.InitialNg, agg.InitialReview, agg.InitialError, agg.InitialUnknown, agg.InitialSkipped, agg.InitialCancelled);
        var manualCounts = new VisionStudio.Abstractions.ManualReviewCounts(
            agg.ManualReviewTotal, agg.ManualReviewPassed, agg.ManualReviewRejected);
        var metrics = VisionStudio.Abstractions.QualityDispositions.ComputeMetrics(currentCounts, initialCounts, manualCounts);
        return new TraceStats(
            agg.Total, agg.Ok, agg.Ng, agg.Review, agg.Error, agg.Avg,
            agg.Unknown, agg.Skipped, agg.Cancelled,
            agg.InitialOk, agg.InitialNg, agg.InitialReview,
            agg.ManualReviewTotal, agg.ManualReviewPassed, metrics);
    }
}
