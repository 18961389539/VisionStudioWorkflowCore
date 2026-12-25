using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Api;

internal sealed class TraceRunLifecycleStore
{
    /// <summary>生产 OK 周期落库时每个端口最多保留的轮廓条数；NG/调试/回放保留全量。</summary>
    private const int MaxPersistedSnapshotContours = 100;

    private readonly IVisionStudioDbFactory _dbFactory;
    private readonly TraceArtifactStore _artifacts;
    private readonly TraceQueryService _queries;
    private readonly JsonSerializerOptions _json;
    private readonly IExternalTraceSink? _externalSink;

    public TraceRunLifecycleStore(
        IVisionStudioDbFactory dbFactory,
        TraceArtifactStore artifacts,
        TraceQueryService queries,
        JsonSerializerOptions json,
        IExternalTraceSink? externalSink = null)
    {
        _dbFactory = dbFactory;
        _artifacts = artifacts;
        _queries = queries;
        _json = json;
        _externalSink = externalSink;
    }

    public async Task BeginAsync(
        string runId,
        DateTimeOffset startedAt,
        WorkflowDefinition workflow,
        RunTraceContext context,
        CancellationToken ct,
        bool strongDurability = false)
    {
        var embeddedWorkflow = string.IsNullOrWhiteSpace(context.JobId) || context.JobVersion is null
            ? JsonSerializer.Serialize(workflow, _json)
            : null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct, strongDurability);
        await using var tx = await _dbFactory.BeginImmediateTransactionAsync(db, ct);
        if (await db.RunTraces.AnyAsync(x => x.RunId == runId, ct))
        {
            await tx.CommitAsync(ct);
            return;
        }
        db.RunTraces.Add(new RunTraceEntity
        {
            RunId = runId,
            StartedAt = startedAt,
            Source = context.Source,
            JobId = context.JobId,
            JobVersion = context.JobVersion,
            WorkflowId = workflow.Id,
            WorkflowName = workflow.Name,
            WorkflowHash = context.WorkflowHash,
            DependencyManifestHash = context.DependencyManifestHash,
            ExecutionStatus = "Running",
            Disposition = "PENDING",
            TotalDurationMs = 0,
            NodeCount = 0,
            OverlayCount = 0,
            HasPreview = false,
            PreviewRelativePath = null,
            PreviewBytes = 0,
            Error = null,
            Note = context.Note,
            NodeReportsJson = "[]",
            WorkflowJson = embeddedWorkflow,
            OverlaysJson = "[]",
            ErrorCode = null,
            StationId = context.StationId,
            ProductCode = context.ProductCode,
            StorageTier = "Hot"
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<RunTraceRecord> RecordAsync(
        WorkflowRunResult result,
        WorkflowDefinition workflow,
        RunTraceContext context,
        CancellationToken ct,
        bool strongDurability = false)
    {
        var startedAt = result.StartedAt ?? DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(result.TotalDurationMs);
        // 处置态统一大写（2026-12-01）：值域是 OK/NG/REVIEW/ERROR/PENDING（展示也全大写，不影响文案），
        // 但脚本可以通过 qualityDisposition 给出任意大小写。此前库内混存大小写，查询只能对列套
        // UPPER() 比较，导致 ix_run_traces_disposition_started 完全用不上。
        var resolvedDisposition = context.Source == "Debug" && string.IsNullOrWhiteSpace(result.QualityDisposition) && result.Success
            ? VisionStudio.Abstractions.QualityDisposition.Review
            : VisionStudio.Abstractions.QualityDispositions.Resolve(
                result.Success,
                result.QualityDisposition,
                result.ErrorCode,
                string.Equals(result.DebugState, "Cancelled", StringComparison.OrdinalIgnoreCase));
        var disposition = VisionStudio.Abstractions.QualityDispositions.ToWireString(resolvedDisposition);
        var executionStatus = result.Success
            ? "Complete"
            : result.ErrorCode == VisionRunErrorCodes.Cancelled ? "Cancelled" : "Failed";
        var wantsPreview = result.PreviewJpeg is { Length: > 0 } && _artifacts.ShouldPersistPreview(result.RunId, disposition);

        // 生产 OK 周期占绝大多数：落库时压缩空输入/输出与超长轮廓，NG/调试/回放保留完整报告。
        // 只影响持久化 JSON，不影响运行结果在接口上的实时返回。
        var nodeReports = CompactNodeReportsForTrace(result.NodeReports, disposition, context.Source);

        var record = new RunTraceRecord(
            result.RunId, startedAt, context.Source, context.JobId, context.JobVersion,
            workflow.Id, workflow.Name, context.WorkflowHash, context.DependencyManifestHash,
            executionStatus, disposition, result.TotalDurationMs, nodeReports.Count,
            result.Overlays.Count, false, false, null, result.Error, context.Note, nodeReports, result.ErrorCode,
            InitialDisposition: disposition,
            StationId: context.StationId,
            ProductCode: context.ProductCode);

        var nodesJson = JsonSerializer.Serialize(nodeReports, _json);
        var embeddedWorkflow = string.IsNullOrWhiteSpace(record.JobId) || record.JobVersion is null
            ? JsonSerializer.Serialize(workflow, _json)
            : null;
        var overlaysJson = JsonSerializer.Serialize(result.Overlays, _json);
        var initialDisposition = record.InitialDisposition ?? record.Disposition;
        var recordSha256 = TraceRecordHashHelper.ComputeRecordSha256(new RunTraceEntity
        {
            RunId = record.RunId,
            StartedAt = record.StartedAt,
            Source = record.Source,
            JobId = record.JobId,
            JobVersion = record.JobVersion,
            WorkflowId = record.WorkflowId,
            WorkflowName = record.WorkflowName,
            WorkflowHash = record.WorkflowHash,
            DependencyManifestHash = record.DependencyManifestHash,
            ExecutionStatus = record.ExecutionStatus,
            InitialDisposition = initialDisposition,
            Disposition = record.Disposition,
            TotalDurationMs = record.TotalDurationMs,
            NodeCount = record.NodeCount,
            OverlayCount = record.OverlayCount,
            ErrorCode = record.ErrorCode,
            Error = record.Error,
            StationId = record.StationId,
            ProductCode = record.ProductCode,
            NodeReportsJson = nodesJson,
            OverlaysJson = overlaysJson,
            ReviewHistoryJson = "[]"
        });
        record = record with { RecordSha256 = recordSha256 };

        await using (var db = await _dbFactory.CreateDbContextAsync(ct, strongDurability))
        await using (var transaction = await _dbFactory.BeginImmediateTransactionAsync(db, ct))
        {
            // 周期的起始行已由 BeginAsync 写入：这里直接一条 UPDATE，省掉每周期一次 SELECT
            // 与 EF 变更跟踪（2026-12-01）。未经过 BeginAsync 的调用方（直接调用/迁移路径）
            // 仍回退为插入，语义与旧实现一致。
            var updated = await db.RunTraces
                .Where(x => x.RunId == record.RunId)
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.StartedAt, record.StartedAt)
                        .SetProperty(x => x.Source, record.Source)
                        .SetProperty(x => x.JobId, record.JobId)
                        .SetProperty(x => x.JobVersion, record.JobVersion)
                        .SetProperty(x => x.WorkflowId, record.WorkflowId)
                        .SetProperty(x => x.WorkflowName, record.WorkflowName)
                        .SetProperty(x => x.WorkflowHash, record.WorkflowHash)
                        .SetProperty(x => x.DependencyManifestHash, record.DependencyManifestHash)
                        .SetProperty(x => x.ExecutionStatus, record.ExecutionStatus)
                        .SetProperty(x => x.Disposition, record.Disposition)
                        .SetProperty(x => x.InitialDisposition, record.InitialDisposition ?? record.Disposition)
                        .SetProperty(x => x.TotalDurationMs, record.TotalDurationMs)
                        .SetProperty(x => x.NodeCount, record.NodeCount)
                        .SetProperty(x => x.OverlayCount, record.OverlayCount)
                        .SetProperty(x => x.Error, record.Error)
                        .SetProperty(x => x.Note, record.Note)
                        .SetProperty(x => x.NodeReportsJson, nodesJson)
                        .SetProperty(x => x.WorkflowJson, embeddedWorkflow)
                        .SetProperty(x => x.OverlaysJson, overlaysJson)
                        .SetProperty(x => x.ErrorCode, record.ErrorCode)
                        .SetProperty(x => x.StationId, record.StationId)
                        .SetProperty(x => x.ProductCode, record.ProductCode)
                        .SetProperty(x => x.RecordSha256, recordSha256),
                    ct);
            if (updated == 0)
            {
                db.RunTraces.Add(new RunTraceEntity
                {
                    RunId = record.RunId,
                    StartedAt = record.StartedAt,
                    Source = record.Source,
                    JobId = record.JobId,
                    JobVersion = record.JobVersion,
                    WorkflowId = record.WorkflowId,
                    WorkflowName = record.WorkflowName,
                    WorkflowHash = record.WorkflowHash,
                    DependencyManifestHash = record.DependencyManifestHash,
                    ExecutionStatus = record.ExecutionStatus,
                    Disposition = record.Disposition,
                    InitialDisposition = initialDisposition,
                    TotalDurationMs = record.TotalDurationMs,
                    NodeCount = record.NodeCount,
                    OverlayCount = record.OverlayCount,
                    Error = record.Error,
                    Note = record.Note,
                    NodeReportsJson = nodesJson,
                    WorkflowJson = embeddedWorkflow,
                    OverlaysJson = overlaysJson,
                    ErrorCode = record.ErrorCode,
                    StationId = record.StationId,
                    ProductCode = record.ProductCode,
                    StorageTier = record.StorageTier,
                    RecordSha256 = recordSha256
                });
            }

            var observations = nodeReports
                .Where(x => x.ExecutionSequence > 0)
                .OrderBy(x => x.ExecutionSequence)
                .Select(report => new RunNodeObservationEntity
                {
                    RunId = result.RunId,
                    ExecutionSequence = report.ExecutionSequence,
                    NodeId = report.NodeId,
                    NodeType = report.NodeType,
                    Phase = report.Phase.ToString(),
                    Success = report.Success,
                    StartOffsetMs = Math.Max(0, report.StartOffsetMs),
                    EndOffsetMs = Math.Max(report.StartOffsetMs, report.EndOffsetMs),
                    DurationMs = Math.Max(0, report.DurationMs),
                    Error = report.Error
                })
                .ToList();
            if (observations.Count > 0) db.RunNodeObservations.AddRange(observations);

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        ObservabilitySignals.RecordWorkflow(record.RunId, record.Disposition, record.ExecutionStatus, record.Source, record.TotalDurationMs);

        if (result.ReplayInput is { Png.Length: > 0 } replay && _artifacts.ShouldPersistReplayInput(result.RunId, disposition, record.Source))
            record = await _artifacts.PersistReplayInputAsync(record, replay, startedAt, ct);

        if (result.ReplayFrameSet is { Frames.Count: > 0 } replayFrameSet && _artifacts.ShouldPersistReplayInput(result.RunId, disposition, record.Source))
            record = await _artifacts.PersistReplayFrameSetAsync(record, replayFrameSet, startedAt, ct);

        if (_externalSink is { IsEnabled: true })
        {
            try { await _externalSink.PublishTraceAsync(record, ct); } catch { /* best-effort external sink */ }
        }

        if (!wantsPreview || result.PreviewJpeg is not { Length: > 0 } jpeg) return record;
        return await _artifacts.PersistPreviewAsync(record, jpeg, startedAt, ct);
    }

    public async Task<RunTraceRecord> UpdateDispositionAsync(
        string runId, UpdateDispositionRequest request, CancellationToken ct, string? actor = null)
    {
        var parsed = VisionStudio.Abstractions.QualityDispositions.Parse(request.Disposition);
        var isExplicitUnknown = string.Equals(request.Disposition?.Trim(), "UNKNOWN", StringComparison.OrdinalIgnoreCase);
        if (parsed == VisionStudio.Abstractions.QualityDisposition.Unknown && !isExplicitUnknown)
            throw new ApiValidationException("Disposition must be OK, NG, REVIEW, ERROR, SKIPPED, CANCELLED or UNKNOWN.");
        var nextDisposition = VisionStudio.Abstractions.QualityDispositions.ToWireString(parsed);
        var now = DateTimeOffset.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await _dbFactory.BeginImmediateTransactionAsync(db, ct);
        var existing = await db.RunTraces
            .Where(x => x.RunId == runId)
            .Select(x => new { x.Disposition, x.InitialDisposition, x.ReviewHistoryJson })
            .FirstOrDefaultAsync(ct);
        if (existing is null) throw new ApiNotFoundException($"Trace '{runId}' was not found.");

        var previous = existing.Disposition;
        var initialDisposition = string.IsNullOrWhiteSpace(existing.InitialDisposition)
            ? previous
            : existing.InitialDisposition;
        var history = string.IsNullOrWhiteSpace(existing.ReviewHistoryJson)
            ? new List<TraceReviewEntry>()
            : (JsonSerializer.Deserialize<List<TraceReviewEntry>>(existing.ReviewHistoryJson, _json) ?? []);
        history.Add(new TraceReviewEntry(previous, nextDisposition, now, actor, request.Note));
        var nextHistoryJson = JsonSerializer.Serialize(history, _json);

        var affected = await db.RunTraces
            .Where(x => x.RunId == runId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Disposition, nextDisposition)
                .SetProperty(x => x.InitialDisposition, initialDisposition)
                .SetProperty(x => x.ReviewedDisposition, nextDisposition)
                .SetProperty(x => x.ReviewedAt, now)
                .SetProperty(x => x.ReviewedBy, actor)
                .SetProperty(x => x.ReviewNote, request.Note)
                .SetProperty(x => x.ReviewHistoryJson, nextHistoryJson)
                .SetProperty(x => x.Note, request.Note), ct);
        if (affected == 0) throw new ApiNotFoundException($"Trace '{runId}' was not found.");
        await TraceIntegrityService.RecomputeAndPersistRecordHashAsync(db, runId, ct);
        await transaction.CommitAsync(ct);
        ObservabilitySignals.RecordDispositionReview(previous, nextDisposition);
        return await _queries.GetAsync(runId, ct) ?? throw new InvalidDataException($"Trace '{runId}' could not be read.");
    }

    public async Task<int> SweepStaleRunsAsync(TimeSpan maximumAge, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - maximumAge;
        const string fallbackError = "No final record was written; the run outcome is unknown.";
        const string suffix = "Marked unknown: no finalization was recorded.";
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.RunTraces
            .Where(x => x.ExecutionStatus == "Running" && x.StartedAt < cutoff)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ExecutionStatus, "Unknown")
                .SetProperty(x => x.Error, x => x.Error ?? fallbackError)
                .SetProperty(x => x.Note, x => string.IsNullOrEmpty(x.Note) ? suffix : x.Note + " | " + suffix), ct);
    }

    private static IReadOnlyList<NodeRunReport> CompactNodeReportsForTrace(
        IReadOnlyList<NodeRunReport> reports, string disposition, string source)
    {
        if (!disposition.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
            !source.StartsWith("ProductionRuntime", StringComparison.OrdinalIgnoreCase))
            return reports;

        NodeRunReport[]? compacted = null;
        for (var index = 0; index < reports.Count; index++)
        {
            var report = reports[index];
            var inputs = CompactSnapshots(report.Inputs);
            var outputs = CompactSnapshots(report.Outputs);
            if (ReferenceEquals(inputs, report.Inputs) && ReferenceEquals(outputs, report.Outputs)) continue;
            compacted ??= reports.ToArray();
            compacted[index] = report with { Inputs = inputs, Outputs = outputs };
        }
        return compacted ?? reports;
    }

    private static IReadOnlyDictionary<string, VisionValueSnapshot>? CompactSnapshots(
        IReadOnlyDictionary<string, VisionValueSnapshot>? snapshots)
    {
        // 空端口不写进追溯 JSON：生产中多数控制/值流节点都没有输入或输出。
        if (snapshots is null || snapshots.Count == 0) return null;

        Dictionary<string, VisionValueSnapshot>? compacted = null;
        foreach (var pair in snapshots)
        {
            var compact = CompactSnapshot(pair.Value);
            if (ReferenceEquals(compact, pair.Value)) continue;
            if (compacted is null)
            {
                compacted = new Dictionary<string, VisionValueSnapshot>(snapshots.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var existing in snapshots) compacted[existing.Key] = existing.Value;
            }
            compacted[pair.Key] = compact;
        }
        return compacted ?? snapshots;
    }

    private static VisionValueSnapshot CompactSnapshot(VisionValueSnapshot snapshot)
    {
        if (snapshot.Type != nameof(VisionDataType.Contour) ||
            snapshot.Value is not IReadOnlyList<VisionContour> contours ||
            contours.Count <= MaxPersistedSnapshotContours)
            return snapshot;

        return snapshot with
        {
            Display = $"{snapshot.Display} · trace keeps first {MaxPersistedSnapshotContours}",
            Value = contours.Take(MaxPersistedSnapshotContours).ToArray()
        };
    }
}
