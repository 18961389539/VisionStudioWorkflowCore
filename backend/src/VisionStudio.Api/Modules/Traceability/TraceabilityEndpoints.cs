using System.Security.Claims;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Operations;
using VisionStudio.Api.Security;
using VisionStudio.Api.Shadow;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Reporting;

namespace VisionStudio.Api.Modules.Traceability;

public static class TraceabilityEndpoints
{
    public static IEndpointRouteBuilder MapTraceRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/traces", async (int? take, string? jobId, string? disposition, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListTracesAsync(take, jobId, disposition, ct)))
            .RequireResultsRead(TraceabilityAudit.TraceRead).Produces<IReadOnlyList<RunTraceRecord>>();

        app.MapGet("/api/traces/page", async (
            int? offset, int? limit, string? jobId, int? jobVersion, string? disposition, string? executionStatus,
            string? source, string? runIdPrefix, string? workflow, string? errorCode,
            DateTimeOffset? from, DateTimeOffset? to, bool? includeReports,
            TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.PageTracesAsync(offset, limit, jobId, jobVersion, disposition, executionStatus, source, runIdPrefix, workflow, errorCode, from, to, includeReports, ct)))
            .RequireResultsRead(TraceabilityAudit.TraceRead).Produces<TracePage>();

        app.MapGet("/api/traces/stats", async (
            int? days, bool? allTime, string? jobId, int? jobVersion, string? disposition, string? executionStatus,
            string? source, string? runIdPrefix, string? workflow, string? errorCode,
            DateTimeOffset? from, DateTimeOffset? to, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetTraceStatsAsync(days, allTime, jobId, jobVersion, disposition, executionStatus, source, runIdPrefix, workflow, errorCode, from, to, ct)))
            .RequireResultsRead(TraceabilityAudit.TraceRead).Produces<TraceStats>();

        app.MapGet("/api/traces/{runId}", async (string runId, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var trace = await service.GetTraceAsync(runId, ct);
            return trace is null ? Results.NotFound() : Results.Ok(trace);
        }).RequireResultsRead(TraceabilityAudit.TraceRead).Produces<RunTraceRecord>();

        app.MapGet("/api/traces/{runId}/observability", async (string runId, int? days, int? history, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetObservabilityAsync(runId, days, history, ct)))
            .Produces<RunObservabilitySnapshot>();

        app.MapGet("/api/traces/{runId}/compare", async (string runId, string? baselineRunId, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CompareTracesAsync(runId, baselineRunId, ct)))
            .Produces<RunTraceComparison>();

        app.MapGet("/api/traces/{runId}/failure-signature", async (string runId, int? days, int? take, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.AnalyzeFailureSignatureAsync(runId, days, take, ct)))
            .Produces<FailureSignatureAnalysis>();

        app.MapPut("/api/traces/{runId}/disposition", async (
            string runId, UpdateDispositionRequest request, HttpContext context, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.UpdateDispositionAsync(runId, request, context.User.Identity?.Name, ct)))
            .RequireOperator(TraceabilityAudit.UpdateDisposition)
            .Produces<RunTraceRecord>();

        app.MapGet("/api/traces/{runId}/preview", (string runId, TraceabilityApplicationService service) =>
        {
            var path = service.FindPreviewPath(runId);
            return path is null ? Results.NotFound() : Results.File(path, "image/jpeg");
        });

        app.MapGet("/api/traces/{runId}/workflow", async (string runId, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var workflow = await service.GetWorkflowSnapshotAsync(runId, ct);
            return workflow is null ? Results.NotFound() : Results.Ok(workflow);
        }).Produces<WorkflowDefinition>();

        app.MapGet("/api/traces/{runId}/dependencies", async (string runId, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var manifest = await service.GetDependencyManifestAsync(runId, ct);
            return manifest is null ? Results.NotFound() : Results.Ok(manifest);
        }).RequireAuthorization(TraceabilityAuthorization.EngineerPolicy).Produces<RuntimeDependencyManifest>();

        app.MapGet("/api/traces/{runId}/overlays", async (string runId, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var overlays = await service.GetOverlaysAsync(runId, ct);
            return overlays is null ? Results.NotFound() : Results.Ok(overlays);
        }).Produces<IReadOnlyList<VisionOverlay>>();

        app.MapPost("/api/traces/export", async (TraceExportRequest request, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ExportTracesAsync(request, ct)))
            .RequireAuthorization(TraceabilityAuthorization.EngineerPolicy).Produces<TraceArchiveDescriptor>();

        app.MapPost("/api/traces/{runId}/export", async (string runId, TraceSingleRunExportRequest? request, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ExportSingleRunAsync(runId, request, ct)))
            .RequireAuthorization(TraceabilityAuthorization.EngineerPolicy).Produces<TraceArchiveDescriptor>();

        app.MapPost("/api/traces/{runId}/debug-package", async (string runId, TraceDebugPackageRequest? request, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var (bytes, fileName) = await service.CreateDebugPackageAsync(runId, request, ct);
            return Results.File(bytes, "application/zip", fileName);
        }).RequireAuthorization(TraceabilityAuthorization.EngineerPolicy);

        app.MapPost("/api/traces/archive", async (TraceExportRequest request, HttpContext http, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, "trace-archive");
            return Results.Ok(await service.ArchiveTracesAsync(request, ct));
        }).RequireAdministrator(TraceabilityAudit.ArchiveTraces).WithIdempotency().Produces<TraceArchiveDescriptor>();

        app.MapPost("/api/traces/index/rebuild", async (HttpContext http, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, "trace-file-index-rebuild");
            return Results.Ok(await service.RebuildIndexAsync(ct));
        }).RequireAdministrator(TraceabilityAudit.RebuildIndex).WithIdempotency().Produces<TraceFileIndexRebuildResult>();

        app.MapGet("/api/traces/archives", async (TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListArchivesAsync(ct)))
            .RequireAuthorization(TraceabilityAuthorization.EngineerPolicy).Produces<IReadOnlyList<TraceArchiveDescriptor>>();

        app.MapGet("/api/traces/archives/{archiveId}/download", (string archiveId, TraceabilityApplicationService service) =>
        {
            var path = service.FindArchivePath(archiveId);
            return path is null ? Results.NotFound() : Results.File(path, "application/zip", $"{archiveId}.vsarchive");
        }).RequireAuthorization(TraceabilityAuthorization.EngineerPolicy);

        app.MapPost("/api/traces/archives/{archiveId}/verify", async (string archiveId, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.VerifyArchiveAsync(archiveId, ct)))
            .RequireAuthorization(TraceabilityAuthorization.EngineerPolicy).Produces<TraceArchiveVerificationReport>();

        app.MapGet("/api/traces/{runId}/integrity", async (string runId, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.VerifyRunIntegrityAsync(runId, ct)))
            .RequireResultsRead(TraceabilityAudit.TraceRead).Produces<RunIntegrityReport>();

        app.MapPost("/api/traces/integrity/verify", async (TraceIntegrityVerifyRequest? request, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.VerifyBatchIntegrityAsync(request, ct)))
            .RequireAuthorization(TraceabilityAuthorization.EngineerPolicy).Produces<TraceIntegrityBatchReport>();

        return app;
    }

    public static IEndpointRouteBuilder MapInvestigationRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/investigations", async (int? take, string? status, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListInvestigationsAsync(take, status, ct)))
            .Produces<IReadOnlyList<InvestigationCaseSummary>>();

        app.MapGet("/api/investigations/trends", async (int? days, int? top, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetInvestigationTrendsAsync(days, top, ct)))
            .Produces<InvestigationTrendDashboard>();

        app.MapGet("/api/investigations/for-trace/{runId}", async (string runId, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var item = await service.GetInvestigationForTraceAsync(runId, ct);
            return item is null ? Results.NotFound() : Results.Ok(item);
        }).Produces<InvestigationCaseDetail>();

        app.MapGet("/api/investigations/{id}", async (string id, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var item = await service.GetInvestigationAsync(id, ct);
            return item is null ? Results.NotFound() : Results.Ok(item);
        }).Produces<InvestigationCaseDetail>();

        app.MapPost("/api/investigations/from-trace/{runId}", async (string runId, TrackInvestigationRequest? request, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.TrackInvestigationFromTraceAsync(runId, request, ct)))
            .Produces<InvestigationCaseDetail>().RequireEngineer(TraceabilityAudit.TrackInvestigation);

        app.MapPut("/api/investigations/{id}", async (string id, UpdateInvestigationCaseRequest request, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.UpdateInvestigationAsync(id, request, ct)))
            .Produces<InvestigationCaseDetail>().RequireEngineer(TraceabilityAudit.UpdateInvestigation);

        app.MapGet("/api/investigations/{id}/verification-evidence", async (string id, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetInvestigationEvidenceAsync(id, ct)))
            .Produces<IReadOnlyList<InvestigationVerificationEvidence>>()
            .RequireAuthorization(TraceabilityAuthorization.EngineerPolicy);

        app.MapPost("/api/investigations/{id}/verification-evidence", async (string id, CreateInvestigationVerificationRequest request, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.EvaluateInvestigationEvidenceAsync(id, request, ct)))
            .Produces<InvestigationVerificationEvidence>()
            .RequireEngineer(TraceabilityAudit.EvaluateVerification);

        return app;
    }

    public static IEndpointRouteBuilder MapFailureAnalysisRoutes(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/failure-analysis").RequireAuthorization(TraceabilityAuthorization.EngineerPolicy);

        api.MapGet("/", (string? direction, string? status, int? take, TraceabilityApplicationService service) =>
            Results.Ok(service.ListFailureAnalyses(direction, status, take)))
            .Produces<IReadOnlyList<FailureAnalysisRecord>>();

        api.MapGet("/{analysisId}", (string analysisId, TraceabilityApplicationService service) =>
            Results.Ok(service.GetFailureAnalysis(analysisId)))
            .Produces<FailureAnalysisRecord>();

        api.MapPost("/analyze-ng/{runId}", async (string runId, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.AnalyzeNgRunAsync(runId, ct)))
            .Produces<FailureAnalysisRecord>().RequireEngineer(TraceabilityAudit.AnalyzeFailure);

        api.MapPost("/analyze-trace/{runId}", async (string runId, AnalyzeTraceFailureRequest? request, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.AnalyzeTraceFailureAsync(runId, request, ct)))
            .Produces<FailureAnalysisRecord>().RequireEngineer(TraceabilityAudit.AnalyzeFailure);

        api.MapPost("/{analysisId}/verify-dataset", async (string analysisId, VerifyFailureAnalysisRequest request, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.VerifyFailureOnDatasetAsync(analysisId, request, ct)))
            .Produces<FailureAnalysisRecord>().RequireEngineer(TraceabilityAudit.VerifyFailure);

        api.MapPost("/{analysisId}/promote-candidate", async (string analysisId, PromoteFailureAnalysisCandidateRequest request, HttpContext http, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.PromoteFailureCandidateAsync(analysisId, request, actor, ct));
        }).Produces<FailureAnalysisRecord>().RequireEngineer(TraceabilityAudit.PromoteFailure);

        return app;
    }

    public static IEndpointRouteBuilder MapAcceptanceReportRoutes(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/acceptance-reports").RequireAuthorization(TraceabilityAuthorization.EngineerPolicy);

        api.MapGet("/", (TraceabilityApplicationService service) =>
            Results.Ok(service.ListAcceptanceReports()))
            .Produces<IReadOnlyList<AcceptanceReport>>();

        api.MapGet("/{reportId}", (string reportId, TraceabilityApplicationService service) =>
            Results.Ok(service.GetAcceptanceReport(reportId)))
            .Produces<AcceptanceReport>();

        api.MapPost("/generate", async (GenerateAcceptanceReportRequest request, HttpContext http, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.GenerateAcceptanceReportAsync(request, actor, ct));
        }).Produces<AcceptanceReport>().RequireEngineer(TraceabilityAudit.GenerateAcceptance);

        api.MapGet("/{reportId}/export/excel", (string reportId, TraceabilityApplicationService service) =>
            Results.File(service.ExportAcceptanceExcel(reportId),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"{reportId}.xlsx"));

        api.MapGet("/{reportId}/export/pdf", async (string reportId, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.File(await service.ExportAcceptancePdfAsync(reportId, ct), "application/pdf", $"{reportId}.pdf"));

        api.MapGet("/{reportId}/preview.html", (string reportId, TraceabilityApplicationService service) =>
            Results.Content(service.BuildAcceptanceHtml(reportId), "text/html; charset=utf-8"));

        return app;
    }

    public static IEndpointRouteBuilder MapReplayRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/traces/{runId}/replay/context", async (string runId, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetReplayContextAsync(runId, ct)))
            .RequireAuthorization(TraceabilityAuthorization.EngineerPolicy).Produces<OfflineReplayContext>();

        app.MapGet("/api/traces/{runId}/replay/input", (string runId, TraceabilityApplicationService service) =>
        {
            var path = service.FindReplayInputPath(runId);
            return path is null ? Results.NotFound() : Results.File(path, "image/png");
        }).RequireAuthorization(TraceabilityAuthorization.EngineerPolicy);

        app.MapPost("/api/traces/{runId}/replay", async (string runId, OfflineReplayRequest request, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var result = await service.ExecuteReplayAsync(runId, request, ct);
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        }).RequireEngineer(TraceabilityAudit.ReplayExecute)
          .Produces<OfflineReplayResult>()
          .Produces<OfflineReplayResult>(StatusCodes.Status400BadRequest);

        app.MapGet("/api/traces/{runId}/repro-package", async (string runId, bool? includeLogs, bool? redact, TraceabilityApplicationService service, CancellationToken ct) =>
        {
            var (bytes, resolvedId) = await service.CreateReproPackageAsync(runId, includeLogs, redact, ct);
            return Results.File(bytes, "application/zip", $"VisionStudio-Repro-{resolvedId}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");
        }).RequireEngineer(TraceabilityAudit.ReproPackage)
          .WithAudit(TraceabilityAudit.ReproPackage)
          .Produces<byte[]>();

        return app;
    }

    public static IEndpointRouteBuilder MapShadowRoutes(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/shadow/start", (StartShadowRunRequest request, TraceabilityApplicationService service) =>
            Results.Ok(service.StartShadow(request)))
            .Produces<ShadowValidationReport>()
            .RequireEngineer(TraceabilityAudit.ShadowStart);

        app.MapPost("/api/shadow/stop", (string? stationId, TraceabilityApplicationService service) =>
            Results.Ok(service.StopShadow(stationId)))
            .Produces<ShadowValidationReport>()
            .RequireEngineer(TraceabilityAudit.ShadowStop);

        app.MapGet("/api/shadow/report", (string? stationId, TraceabilityApplicationService service) =>
            Results.Ok(service.GetShadowReport(stationId)))
            .Produces<ShadowValidationReport>()
            .RequireOperator(TraceabilityAudit.ShadowReportRead);

        app.MapGet("/api/shadow/report/export", (string? stationId, string? format, TraceabilityApplicationService service) =>
        {
            var report = service.GetShadowReport(stationId);
            return string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
                ? Results.Text(report.ExportJson(), "application/json")
                : Results.Text(report.ExportMarkdown(), "text/markdown");
        }).RequireOperator(TraceabilityAudit.ShadowReportExport);

        app.MapGet("/api/shadow/disagreements", (string? stationId, int? take, TraceabilityApplicationService service) =>
            Results.Ok(service.ListShadowDisagreements(stationId, take)))
            .Produces<IReadOnlyList<ShadowDisagreementRecord>>()
            .RequireOperator(TraceabilityAudit.ShadowDisagreementsRead);

        app.MapPost("/api/shadow/disagreements/{disagreementId}/review", (string disagreementId, ReviewShadowDisagreementRequest request, TraceabilityApplicationService service) =>
            Results.Ok(service.ReviewShadowDisagreement(disagreementId, request)))
            .Produces<ShadowDisagreementRecord>()
            .RequireEngineer(TraceabilityAudit.ShadowDisagreementsReview);

        app.MapPost("/api/shadow/disagreements/dataset", async (CreateShadowReviewDatasetRequest request, TraceabilityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CreateShadowReviewDatasetAsync(request, ct)))
            .Produces<ValidationDatasetDetail>()
            .RequireEngineer(TraceabilityAudit.ShadowDisagreementsDataset);

        return app;
    }
}
