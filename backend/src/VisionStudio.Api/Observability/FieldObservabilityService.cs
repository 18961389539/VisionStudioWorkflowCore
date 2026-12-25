using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api;

/// <summary>
/// 现场排障读模型。指标计数来自 <see cref="ObservabilitySignals"/>，
/// 运行状态来自生产运行时与 <see cref="ObservabilityRuntime"/> 的最近一次采样，
/// 执行摘要、失败原因、配方变更和追溯链路来自已落库的追溯与发布历史。
/// </summary>
public sealed class FieldObservabilityService(
    ProductionRuntimeService production,
    TraceabilityStore traces,
    IVisionStudioDbFactory dbFactory,
    NodeDurationStatistics durations,
    ObservabilityRuntime observability)
{
    public async Task<FieldObservabilityReport> GetAsync(int take, CancellationToken ct)
    {
        take = Math.Clamp(take, 1, 100);
        var resources = observability.Sample();
        var signals = ObservabilitySignals.Snapshot();
        var status = production.Status;
        var stations = production.ListStatuses();
        var stats = await traces.StatsAsync(30, ct);
        var recent = await LoadRecentAsync(take, ct);
        var lastFailure = await LoadLastFailureAsync(ct);
        var recipes = await LoadRecipeChangesAsync(100, ct);

        var runtime = new FieldRuntimeStatus(
            status.State.ToString(),
            status.JobId,
            status.LockedJobVersion,
            status.CurrentRunId,
            status.CycleCount,
            status.OkCount,
            status.NgCount,
            status.ErrorCount,
            status.ConsecutiveFailures,
            status.LastDurationMs,
            status.LastDisposition,
            status.LastError ?? stations.Select(x => x.LastError).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
            status.ProductionLocked || stations.Any(x => x.ProductionLocked),
            stations.Count,
            resources.Devices.Count(x => x.Connected),
            resources.Devices.Count,
            resources.Cameras.Count(x => x.State is "Running" or "WaitingTrigger"),
            resources.Cameras.Count);

        return new FieldObservabilityReport(
            DateTimeOffset.UtcNow,
            runtime,
            lastFailure,
            recent,
            observability.Reconnects(100),
            RankNodes(durations.Snapshot(), signals),
            recipes,
            resources,
            signals.AlgorithmBackends
                .OrderByDescending(x => x.Value)
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new FieldBackendCount(x.Key, x.Value))
                .ToArray(),
            new FieldQualityCounts(signals.FalsePositives, signals.ManualReviews, stats.Review, stats.Ng, stats.Errors, signals.FalseNegatives),
            signals);
    }

    public async Task<ResultTraceChain> GetTraceChainAsync(string runId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runId))
            throw new ApiValidationException("Run id is required.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var trace = await db.RunTraces
            .Where(x => x.RunId == runId)
            .Select(x => new
            {
                x.RunId,
                x.StartedAt,
                x.Source,
                x.JobId,
                x.JobVersion,
                x.WorkflowId,
                x.WorkflowName,
                x.WorkflowHash,
                x.DependencyManifestHash,
                x.ExecutionStatus,
                x.Disposition,
                x.TotalDurationMs,
                x.NodeCount,
                x.OverlayCount,
                x.HasPreview,
                x.HasReplayInput,
                x.Error,
                x.ErrorCode,
                x.Note
            })
            .FirstOrDefaultAsync(ct)
            ?? throw new ApiNotFoundException($"Trace '{runId}' was not found.");

        var steps = await db.RunNodeObservations
            .Where(x => x.RunId == runId)
            .OrderBy(x => x.ExecutionSequence)
            .Select(x => new ResultTraceStep(
                x.ExecutionSequence,
                x.NodeId,
                x.NodeType,
                x.Phase,
                x.Success,
                x.StartOffsetMs,
                x.DurationMs,
                x.Error,
                ""))
            .ToListAsync(ct);

        var withBackend = steps
            .Select(x => x with { AlgorithmBackend = NodeContractCatalog.ResolveBackend(x.NodeType) })
            .ToArray();

        return new ResultTraceChain(
            trace.RunId,
            trace.StartedAt,
            trace.Source,
            trace.JobId,
            trace.JobVersion,
            trace.WorkflowId,
            trace.WorkflowName,
            trace.WorkflowHash,
            trace.DependencyManifestHash,
            trace.ExecutionStatus,
            trace.Disposition,
            trace.TotalDurationMs,
            trace.NodeCount,
            trace.OverlayCount,
            trace.HasPreview,
            trace.HasReplayInput,
            trace.Error,
            trace.ErrorCode,
            trace.Note,
            withBackend);
    }

    private async Task<IReadOnlyList<FieldExecutionSummary>> LoadRecentAsync(int take, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.RunTraces
            .OrderByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.RunId)
            .Take(take)
            .Select(x => new FieldExecutionSummary(
                x.RunId,
                x.StartedAt,
                x.Source,
                x.JobId,
                x.JobVersion,
                x.WorkflowId,
                x.WorkflowName,
                x.ExecutionStatus,
                x.Disposition,
                x.TotalDurationMs,
                x.NodeCount,
                x.ErrorCode,
                x.Error))
            .ToListAsync(ct);
    }

    private async Task<FieldFailureSummary?> LoadLastFailureAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.RunTraces
            .Where(x => x.ExecutionStatus == "Failed" || x.Disposition == "ERROR")
            .OrderByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.RunId)
            .Select(x => new FieldFailureSummary(
                x.RunId,
                x.StartedAt,
                x.WorkflowName,
                x.Disposition,
                x.ExecutionStatus,
                x.ErrorCode,
                x.Error,
                x.JobId,
                x.JobVersion))
            .FirstOrDefaultAsync(ct);
    }

    private async Task<IReadOnlyList<FieldRecipeChange>> LoadRecipeChangesAsync(int take, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.JobPublicationHistory
            .OrderByDescending(x => x.Seq)
            .Take(take)
            .Select(x => new FieldRecipeChange(x.Seq, x.JobId, x.Version, x.Action, x.At, x.DependencyManifestHash))
            .ToListAsync(ct);
    }

    private static IReadOnlyList<FieldNodeDurationRank> RankNodes(
        IReadOnlyList<NodeDurationStatistic> statistics,
        ObservabilitySignalSnapshot signals)
    {
        var ranks = new List<FieldNodeDurationRank>(statistics.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var statistic in statistics)
        {
            seen.Add(statistic.NodeType);
            signals.NodeExecutions.TryGetValue(statistic.NodeType, out var executions);
            signals.NodeFailures.TryGetValue(statistic.NodeType, out var failures);
            signals.NodeLastDurationMs.TryGetValue(statistic.NodeType, out var last);
            ranks.Add(new FieldNodeDurationRank(
                statistic.NodeType,
                statistic.Samples,
                statistic.P50Ms,
                statistic.P95Ms,
                statistic.MaxMs,
                statistic.TimeoutCount,
                executions,
                failures,
                last));
        }

        foreach (var pair in signals.NodeFailures.Where(x => !seen.Contains(x.Key)).OrderByDescending(x => x.Value))
        {
            signals.NodeExecutions.TryGetValue(pair.Key, out var executions);
            signals.NodeLastDurationMs.TryGetValue(pair.Key, out var last);
            ranks.Add(new FieldNodeDurationRank(pair.Key, 0, 0, 0, 0, 0, executions, pair.Value, last));
        }

        return ranks
            .OrderByDescending(x => x.P95Ms)
            .ThenByDescending(x => x.Failures)
            .ThenBy(x => x.NodeType, StringComparer.Ordinal)
            .ToArray();
    }
}
