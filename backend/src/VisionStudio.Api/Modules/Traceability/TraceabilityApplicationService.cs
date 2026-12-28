using VisionStudio.Abstractions;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Operations;
using VisionStudio.Api.Shadow;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Reporting;

namespace VisionStudio.Api.Modules.Traceability;

public sealed class TraceabilityApplicationService(
    TraceabilityStore traces,
    RunObservabilityService observability,
    TraceAnalysisService analysis,
    TraceArchiveService archives,
    TraceDebugPackageService debugPkg,
    TraceFileIndexService indexService,
    TraceIntegrityService integrity,
    InvestigationCaseService investigations,
    FailureAnalysisCenterService failureAnalysis,
    AcceptanceReportService acceptanceReports,
    OfflineReplayService replay,
    FieldReproPackageService repro,
    ShadowRunService shadow,
    TraceabilityValidator validator)
{
    public Task<IReadOnlyList<RunTraceRecord>> ListTracesAsync(int? take, string? jobId, string? disposition, CancellationToken ct)
        => traces.ListAsync(take ?? 100, jobId, disposition, ct);

    public Task<TracePage> PageTracesAsync(
        int? offset, int? limit, string? jobId, int? jobVersion, string? disposition,
        string? executionStatus, string? source, string? runIdPrefix, string? workflow,
        string? errorCode, DateTimeOffset? from, DateTimeOffset? to, bool? includeReports, CancellationToken ct)
        => traces.PageAsync(new TraceQuery(
            offset ?? 0, limit ?? 50, jobId, jobVersion, disposition,
            executionStatus, source, runIdPrefix, workflow, errorCode, from, to, includeReports ?? true), ct);

    public Task<TraceStats> GetTraceStatsAsync(
        int? days, bool? allTime, string? jobId, int? jobVersion, string? disposition,
        string? executionStatus, string? source, string? runIdPrefix, string? workflow,
        string? errorCode, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var filtered = allTime == true || jobId is not null || jobVersion is not null || disposition is not null ||
            executionStatus is not null || source is not null || runIdPrefix is not null ||
            workflow is not null || errorCode is not null || from is not null || to is not null;
        return filtered
            ? traces.StatsAsync(new TraceQuery(0, 0, jobId, jobVersion, disposition, executionStatus, source, runIdPrefix, workflow, errorCode, from, to), ct)
            : traces.StatsAsync(days ?? 7, ct);
    }

    public Task<RunTraceRecord?> GetTraceAsync(string runId, CancellationToken ct)
    {
        validator.ValidateRunId(runId);
        return traces.GetAsync(runId, ct);
    }

    public Task<RunObservabilitySnapshot> GetObservabilityAsync(string runId, int? days, int? history, CancellationToken ct)
        => observability.GetAsync(runId, days ?? 7, history ?? 100, ct);

    public Task<RunTraceComparison> CompareTracesAsync(string runId, string? baselineRunId, CancellationToken ct)
        => analysis.CompareAsync(runId, baselineRunId, ct);

    public Task<FailureSignatureAnalysis> AnalyzeFailureSignatureAsync(string runId, int? days, int? take, CancellationToken ct)
        => analysis.AnalyzeFailureAsync(runId, days ?? 30, take ?? 12, ct);

    public async Task<RunTraceRecord> UpdateDispositionAsync(string runId, UpdateDispositionRequest request, string? actor, CancellationToken ct)
    {
        var existing = await traces.GetAsync(runId, ct);
        var previousDisposition = existing?.Disposition ?? "UNKNOWN";
        var updated = await traces.UpdateDispositionAsync(runId, request, ct, actor);
        if ((string.Equals(previousDisposition, "NG", StringComparison.OrdinalIgnoreCase) && string.Equals(updated.Disposition, "OK", StringComparison.OrdinalIgnoreCase))
            || (string.Equals(previousDisposition, "OK", StringComparison.OrdinalIgnoreCase) && string.Equals(updated.Disposition, "NG", StringComparison.OrdinalIgnoreCase)))
        {
            try { await failureAnalysis.AnalyzeTraceAsync(runId, previousDisposition, updated.Disposition, ct); } catch { /* best-effort side analysis */ }
        }
        return updated;
    }

    public string? FindPreviewPath(string runId) => traces.FindPreviewPath(runId);
    public Task<WorkflowDefinition?> GetWorkflowSnapshotAsync(string runId, CancellationToken ct) => traces.GetWorkflowSnapshotAsync(runId, ct);
    public Task<RuntimeDependencyManifest?> GetDependencyManifestAsync(string runId, CancellationToken ct) => traces.GetDependencyManifestAsync(runId, ct);
    public Task<IReadOnlyList<VisionOverlay>?> GetOverlaysAsync(string runId, CancellationToken ct) => traces.GetOverlaysAsync(runId, ct);

    public Task<TraceArchiveDescriptor> ExportTracesAsync(TraceExportRequest request, CancellationToken ct)
        => archives.ExportOrArchiveAsync(request with { MarkAsArchived = false, PurgeLocalArtifactsAfterArchive = false }, ct);

    public Task<TraceArchiveDescriptor> ExportSingleRunAsync(string runId, TraceSingleRunExportRequest? request, CancellationToken ct)
        => archives.ExportSingleRunAsync(runId, request, ct);

    public Task<(byte[] Bytes, string FileName)> CreateDebugPackageAsync(string runId, TraceDebugPackageRequest? request, CancellationToken ct)
        => debugPkg.CreateAsync(runId, request, ct);

    public Task<TraceArchiveDescriptor> ArchiveTracesAsync(TraceExportRequest request, CancellationToken ct)
        => archives.ExportOrArchiveAsync(request with { MarkAsArchived = true }, ct);

    public Task<TraceFileIndexRebuildResult> RebuildIndexAsync(CancellationToken ct) => indexService.RebuildIndexAsync(ct);
    public Task<IReadOnlyList<TraceArchiveDescriptor>> ListArchivesAsync(CancellationToken ct) => archives.ListArchivesAsync(ct);
    public string? FindArchivePath(string archiveId) => archives.FindArchivePath(archiveId);
    public Task<TraceArchiveVerificationReport> VerifyArchiveAsync(string archiveId, CancellationToken ct) => archives.VerifyArchiveAsync(archiveId, ct);
    public Task<RunIntegrityReport> VerifyRunIntegrityAsync(string runId, CancellationToken ct) => integrity.VerifyRunAsync(runId, ct);
    public Task<TraceIntegrityBatchReport> VerifyBatchIntegrityAsync(TraceIntegrityVerifyRequest? request, CancellationToken ct) => integrity.VerifyBatchAsync(request, ct);

    public Task<IReadOnlyList<InvestigationCaseSummary>> ListInvestigationsAsync(int? take, string? status, CancellationToken ct)
        => investigations.ListAsync(take ?? 100, status, ct);
    public Task<InvestigationTrendDashboard> GetInvestigationTrendsAsync(int? days, int? top, CancellationToken ct)
        => investigations.TrendsAsync(days ?? 30, top ?? 8, ct);
    public Task<InvestigationCaseDetail?> GetInvestigationForTraceAsync(string runId, CancellationToken ct)
        => investigations.GetForTraceAsync(runId, ct);
    public Task<InvestigationCaseDetail?> GetInvestigationAsync(string id, CancellationToken ct)
        => investigations.GetAsync(id, ct);
    public Task<InvestigationCaseDetail> TrackInvestigationFromTraceAsync(string runId, TrackInvestigationRequest? request, CancellationToken ct)
        => investigations.TrackFromTraceAsync(runId, request, ct);
    public Task<InvestigationCaseDetail> UpdateInvestigationAsync(string id, UpdateInvestigationCaseRequest request, CancellationToken ct)
        => investigations.UpdateAsync(id, request, ct);
    public Task<IReadOnlyList<InvestigationVerificationEvidence>> GetInvestigationEvidenceAsync(string id, CancellationToken ct)
        => investigations.GetVerificationEvidenceAsync(id, ct);
    public Task<InvestigationVerificationEvidence> EvaluateInvestigationEvidenceAsync(string id, CreateInvestigationVerificationRequest request, CancellationToken ct)
        => investigations.EvaluateVerificationAsync(id, request, ct);

    public IReadOnlyList<FailureAnalysisRecord> ListFailureAnalyses(string? direction, string? status, int? take)
        => failureAnalysis.List(direction, status, take ?? 100);
    public FailureAnalysisRecord GetFailureAnalysis(string analysisId) => failureAnalysis.Get(analysisId);
    public Task<FailureAnalysisRecord> AnalyzeNgRunAsync(string runId, CancellationToken ct)
        => failureAnalysis.AnalyzeNgRunAsync(runId, ct);
    public Task<FailureAnalysisRecord> AnalyzeTraceFailureAsync(string runId, AnalyzeTraceFailureRequest? request, CancellationToken ct)
        => failureAnalysis.AnalyzeTraceAsync(runId, request?.OriginalDisposition ?? "NG", request?.UpdatedDisposition ?? "OK", ct);
    public Task<FailureAnalysisRecord> VerifyFailureOnDatasetAsync(string analysisId, VerifyFailureAnalysisRequest request, CancellationToken ct)
        => failureAnalysis.VerifyOnIndependentDatasetAsync(analysisId, request, ct);
    public Task<FailureAnalysisRecord> PromoteFailureCandidateAsync(string analysisId, PromoteFailureAnalysisCandidateRequest request, string actor, CancellationToken ct)
        => failureAnalysis.PromoteToCandidateRecipeAsync(analysisId, request, actor, ct);

    public IReadOnlyList<AcceptanceReport> ListAcceptanceReports() => acceptanceReports.List();
    public AcceptanceReport GetAcceptanceReport(string reportId) => acceptanceReports.Get(reportId);
    public Task<AcceptanceReport> GenerateAcceptanceReportAsync(GenerateAcceptanceReportRequest request, string actor, CancellationToken ct)
        => acceptanceReports.GenerateAsync(request, actor, ct);
    public byte[] ExportAcceptanceExcel(string reportId) => AcceptanceExcelExporter.Build(acceptanceReports.Get(reportId));
    public Task<byte[]> ExportAcceptancePdfAsync(string reportId, CancellationToken ct) => acceptanceReports.ExportPdfAsync(reportId, ct);
    public string BuildAcceptanceHtml(string reportId) => AcceptanceHtmlReportBuilder.Build(acceptanceReports.Get(reportId));

    public Task<OfflineReplayContext> GetReplayContextAsync(string runId, CancellationToken ct) => replay.GetContextAsync(runId, ct);
    public string? FindReplayInputPath(string runId) => traces.FindReplayInputPath(runId);
    public Task<OfflineReplayResult> ExecuteReplayAsync(string runId, OfflineReplayRequest request, CancellationToken ct) => replay.ExecuteAsync(runId, request, ct);
    public Task<(byte[] Bytes, string ResolvedId)> CreateReproPackageAsync(string runId, bool? includeLogs, bool? redact, CancellationToken ct)
        => repro.CreateAsync(new FieldReproPackageRequest(runId, includeLogs ?? true, redact ?? false), ct);

    public ShadowValidationReport StartShadow(StartShadowRunRequest request) => shadow.StartShadow(request);
    public ShadowValidationReport StopShadow(string? stationId) => shadow.StopShadow(stationId);
    public ShadowValidationReport GetShadowReport(string? stationId) => shadow.GetReport(stationId);
    public IReadOnlyList<ShadowDisagreementRecord> ListShadowDisagreements(string? stationId, int? take) => shadow.ListDisagreements(stationId, take ?? 500);
    public ShadowDisagreementRecord ReviewShadowDisagreement(string disagreementId, ReviewShadowDisagreementRequest request) => shadow.ReviewDisagreement(disagreementId, request);
    public Task<ValidationDatasetDetail> CreateShadowReviewDatasetAsync(CreateShadowReviewDatasetRequest request, CancellationToken ct)
        => shadow.CreateReviewDatasetAsync(request.StationId, request.Name, ct, request.ConfirmedOnly);
}
