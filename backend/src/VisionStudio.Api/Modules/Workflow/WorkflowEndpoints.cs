using System.Security.Claims;
using VisionStudio.Abstractions;
using VisionStudio.Api.Contracts;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Workflow;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;
using VisionStudio.Engine.Scripting;
using VisionStudio.Scripting;

namespace VisionStudio.Api.Modules.Workflow;

public static class WorkflowEndpoints
{
    public static IEndpointRouteBuilder MapWorkflowModuleEndpointsEntry(this IEndpointRouteBuilder app)
    {
        app.MapWorkflowExecutionEndpoints();
        app.MapWorkflowModuleEndpoints();
        app.MapWorkflowStoreEndpoints();
        app.MapEngineeringTemplateEndpoints();
        app.MapUpgradeCompatibilityEndpoints();
        app.MapDebugSessionEndpoints();
        app.MapScriptEndpoints();
        app.MapParameterTuningEndpoints();
        return app;
    }

    public static IEndpointRouteBuilder MapWorkflowExecutionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/compile", async (
            WorkflowDefinition workflow,
            HttpContext http,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var actor = http.User?.Identity?.Name ?? "engineer";
            return Results.Ok(await service.CompileAsync(workflow, actor, ct));
        }).RequireAuthorization(WorkflowAuthorization.EngineerPolicy)
            .Produces<WorkflowCompileResponse>();

        app.MapPost("/api/validate", async (
            WorkflowDefinition workflow,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var (success, failure) = await service.ValidateAsync(workflow, ct);
            return success is not null ? Results.Ok(success) : Results.BadRequest(failure);
        }).RequireAuthorization(WorkflowAuthorization.EngineerPolicy)
            .Produces<WorkflowValidationSuccess>()
            .Produces<WorkflowValidationFailure>(StatusCodes.Status400BadRequest);

        app.MapPost("/api/run", async (
            WorkflowDefinition workflow,
            WorkflowApplicationService service,
            RunStore store,
            CancellationToken ct) =>
        {
            var result = await service.RunAdhocAsync(workflow, ct);
            return EndpointResults.StoreAndMapRunResult(result, store);
        }).RequireRunTrigger(WorkflowAudit.RunAdhoc.Action, WorkflowAudit.RunAdhoc.Resource)
            .Produces<WorkflowRunResult>();

        app.MapPost("/api/debug/run", async (
            DebugRunRequest request,
            WorkflowApplicationService service,
            RunStore store,
            CancellationToken ct) =>
        {
            var result = await service.RunDebugAsync(request, ct);
            return EndpointResults.StoreAndMapRunResult(result, store);
        }).RequireEngineer(WorkflowAudit.RunDebug)
            .Produces<WorkflowRunResult>();

        app.MapGet("/api/runs/{runId}/preview", (string runId, WorkflowApplicationService service) =>
            service.TryGetRunArtifact(runId, out var artifact) && artifact.PreviewJpeg is { Length: > 0 } jpeg
                ? Results.File(jpeg, "image/jpeg")
                : Results.NotFound());

        app.MapGet("/api/runs/{runId}/overlays", (string runId, WorkflowApplicationService service) =>
            service.TryGetRunArtifact(runId, out var artifact)
                ? Results.Ok(new { artifact.Width, artifact.Height, artifact.Overlays })
                : Results.NotFound());

        app.MapGet("/api/runs/{runId}/images", (string runId, WorkflowApplicationService service) =>
            service.TryGetRunArtifact(runId, out var artifact)
                ? Results.Ok(new
                {
                    runId,
                    images = artifact.NodeImages
                        .Select(x => new { x.NodeId, x.PortName, x.Width, x.Height, x.ContentType, bytes = x.Bytes.Length })
                        .ToArray()
                })
                : Results.NotFound());

        app.MapGet("/api/runs/{runId}/nodes/{nodeId}/image", (string runId, string nodeId, string? portName, WorkflowApplicationService service) =>
        {
            var nodeImages = service.TryGetRunArtifact(runId, out var artifact)
                ? artifact.NodeImages.Where(x => x.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase)).ToArray()
                : [];
            var image = portName is null
                ? nodeImages.FirstOrDefault(x => x.PortName.Equals("image", StringComparison.OrdinalIgnoreCase)) ?? nodeImages.FirstOrDefault()
                : nodeImages.FirstOrDefault(x => x.PortName.Equals(portName, StringComparison.OrdinalIgnoreCase));
            return image is null ? Results.NotFound() : Results.File(image.Bytes, image.ContentType);
        });

        app.MapGet("/api/runs/{runId}/nodes/{nodeId}/caliper-edge-diagnostics", (
            string runId, string nodeId, WorkflowApplicationService service) =>
        {
            var capture = service.TryGetRunArtifact(runId, out var artifact)
                ? artifact.CaliperEdgeDiagnostics?.FirstOrDefault(x => x.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase))
                : null;
            if (capture is null) return Results.NotFound(new { error = "此运行没有单边缘卡尺诊断数据，或数据已被清理。请重新运行节点。" });
            var data = capture.Data;
            return Results.Ok(new
            {
                runId, nodeId, capture.ExecutionSequence,
                data.ImageWidth, data.ImageHeight, data.CoordinateFrame, data.Start, data.End,
                data.ProfileStart, data.ProfileEnd, data.Clipped, data.StartOffset, data.Spacing,
                data.MinContrast, data.SampleWidth, data.Polarity, data.Direction, data.Refine,
                data.Found, data.Reason, data.EdgePosition, data.EdgePoint, data.EdgeStrength, data.FitError,
                data.SelectedCandidateIndex, data.Candidates,
                profile = data.Profile.Select(value => double.IsFinite(value) ? (double?)value : null).ToArray(),
                sampleCount = data.Profile.Length, validSampleCount = data.Profile.Count(double.IsFinite)
            });
        }).RequireAuthorization(WorkflowAuthorization.EngineerPolicy);

        app.MapGet("/api/runs/{runId}/nodes/{nodeId}/caliper-diagnostics", (
            string runId, string nodeId, int? spokeIndex, WorkflowApplicationService service) =>
        {
            var capture = service.TryGetRunArtifact(runId, out var artifact)
                ? artifact.CaliperDiagnostics?.FirstOrDefault(x => x.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase))
                : null;
            if (capture is null) return Results.NotFound(new { error = "此运行没有卡尺诊断数据，或数据已被清理。请重新运行节点。" });
            var data = capture.Data;
            if (spokeIndex is { } index)
            {
                if (index < 0 || index >= data.Spokes.Count)
                    return Results.BadRequest(new { error = "卡尺序号超出本次运行的采样范围。" });
                var spoke = data.Spokes[index];
                return Results.Ok(new
                {
                    runId, nodeId, capture.ExecutionSequence,
                    spoke.Index, spoke.AngleDeg, spoke.Status, spoke.StartRadius, spoke.Spacing,
                    spoke.ProfileStart, spoke.ProfileEnd, spoke.Clipped, spoke.EdgeRadius, spoke.EdgeStrength, spoke.EdgePoint,
                    profile = spoke.Profile.Select(value => double.IsFinite(value) ? (double?)value : null).ToArray(),
                    spoke.Candidates
                });
            }
            return Results.Ok(new
            {
                runId, nodeId, capture.ExecutionSequence,
                data.ImageWidth, data.ImageHeight, data.CoordinateFrame, data.Center, data.NominalRadius, data.RadialBand,
                data.MinContrast, data.SampleWidth, data.Polarity, data.SearchDirection, data.Found, data.Reason,
                spokes = data.Spokes.Select(spoke => new
                {
                    spoke.Index, spoke.AngleDeg, spoke.Start, spoke.End, spoke.Status,
                    spoke.ProfileStart, spoke.ProfileEnd, spoke.Clipped, spoke.EdgePoint,
                    spoke.EdgeRadius, spoke.EdgeStrength, sampleCount = spoke.Profile.Length,
                    validSampleCount = spoke.Profile.Count(double.IsFinite), candidateCount = spoke.Candidates.Count
                }).ToArray()
            });
        }).RequireAuthorization(WorkflowAuthorization.EngineerPolicy);

        return app;
    }

    public static IEndpointRouteBuilder MapWorkflowModuleEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/modules", async (WorkflowApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListModulesAsync(ct)))
            .Produces<IReadOnlyList<WorkflowModuleDescriptor>>()
            .RequireAuthorization(WorkflowAuthorization.EngineerPolicy);

        app.MapPost("/api/modules/extract", async (
            ExtractWorkflowModuleRequest request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ExtractModuleAsync(request, ct)))
            .Produces<ExtractWorkflowModuleResult>()
            .RequireEngineer(WorkflowAudit.ModuleExtract);

        app.MapGet("/api/modules/{id}", async (string id, WorkflowApplicationService service, CancellationToken ct) =>
        {
            var module = await service.GetModuleAsync(id, ct);
            return module is null ? Results.NotFound() : Results.Ok(module);
        }).Produces<WorkflowModuleDescriptor>()
            .RequireAuthorization(WorkflowAuthorization.EngineerPolicy);

        app.MapGet("/api/modules/{id}/versions/{version:int}", async (
            string id,
            int version,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var snapshot = await service.GetModuleVersionAsync(id, version, ct);
            return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
        }).Produces<WorkflowModuleVersion>()
            .RequireAuthorization(WorkflowAuthorization.EngineerPolicy);

        app.MapPost("/api/modules/{id}/versions", async (
            string id,
            SaveWorkflowModuleVersionRequest request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.AddModuleVersionAsync(id, request, ct)))
            .Produces<WorkflowModuleVersion>()
            .RequireEngineer(WorkflowAudit.ModuleVersionCreate);

        app.MapPost("/api/modules/expand", async (
            ExpandWorkflowModulesRequest request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ExpandModulesAsync(request, ct)))
            .RequireAuthorization(WorkflowAuthorization.EngineerPolicy);

        app.MapPost("/api/modules/validate", async (
            ExpandWorkflowModulesRequest request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var (valid, payload) = await service.ValidateModulesAsync(request, ct);
            return valid ? Results.Ok(payload) : Results.BadRequest(payload);
        }).RequireAuthorization(WorkflowAuthorization.EngineerPolicy);

        return app;
    }

    public static IEndpointRouteBuilder MapWorkflowStoreEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/workflows", async (WorkflowApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListWorkflowsAsync(ct)))
            .Produces<IReadOnlyList<WorkflowDocumentSummary>>();

        app.MapGet("/api/workflows/legacy-nodes", async (WorkflowApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ExecuteLegacyNodeMigrationAsync(write: false, ct)))
            .Produces<LegacyNodeMigrationReport>()
            .RequireAdministrator(WorkflowAudit.LegacyNodesRead);

        app.MapPost("/api/workflows/legacy-nodes/migrate", async (
            LegacyNodeMigrateRequest? request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ExecuteLegacyNodeMigrationAsync(request?.Write == true, ct)))
            .Produces<LegacyNodeMigrationReport>()
            .RequireAdministrator(WorkflowAudit.LegacyNodesMigrate)
            .WithIdempotency();

        app.MapPut("/api/workflows/{id}", async (
            string id,
            WorkflowDefinition workflow,
            string? expectedRevision,
            WorkflowApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            var revision = await service.SaveWorkflowAsync(id, workflow, expectedRevision, ct);
            http.Response.Headers["X-Workflow-Revision"] = revision;
            return Results.NoContent();
        }).RequireEngineer(WorkflowAudit.WorkflowSave)
            .WithIdempotency();

        app.MapPost("/api/workflows/{id}/overwrite", async (
            string id,
            WorkflowForceOverwriteRequest request,
            WorkflowApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            var (reason, revision) = await service.ForceOverwriteWorkflowAsync(id, request, ct);
            AuditContext.SetTarget(http, $"force-overwrite: {reason}");
            http.Response.Headers["X-Workflow-Revision"] = revision;
            return Results.NoContent();
        }).RequireAdministrator(WorkflowAudit.WorkflowForceOverwrite)
            .WithIdempotency();

        app.MapGet("/api/workflows/{id}", async (
            string id,
            WorkflowApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            var loaded = await service.LoadWorkflowWithRevisionAsync(id, ct);
            if (loaded is not { } found) return Results.NotFound();
            if (found.Revision is { } revision)
                http.Response.Headers["X-Workflow-Revision"] = revision;
            return Results.Ok(found.Workflow);
        }).Produces<WorkflowDefinition>();

        app.MapDelete("/api/workflows/{id}", async (string id, WorkflowApplicationService service, CancellationToken ct) =>
        {
            try
            {
                return await service.DeleteWorkflowAsync(id, ct) ? Results.NoContent() : Results.NotFound();
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireEngineer(WorkflowAudit.WorkflowDelete);

        app.MapGet("/api/workflows/{id}/versions", async (string id, WorkflowApplicationService service, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await service.ListWorkflowVersionsAsync(id, ct));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).Produces<IReadOnlyList<WorkflowStore.WorkflowVersionSummary>>()
            .RequireAuthorization(WorkflowAuthorization.EngineerPolicy);

        app.MapPost("/api/workflows/{id}/versions/{versionId}/restore", async (
            string id,
            string versionId,
            WorkflowApplicationService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            try
            {
                var revision = await service.RestoreWorkflowVersionAsync(id, versionId, ct);
                AuditContext.SetTarget(http, $"{id}@{versionId}");
                http.Response.Headers["X-Workflow-Revision"] = revision;
                return Results.Ok(new { workflowId = id, restoredVersionId = versionId, revision });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireEngineer(WorkflowAudit.WorkflowVersionRestore)
            .WithIdempotency();

        return app;
    }

    public static IEndpointRouteBuilder MapEngineeringTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/templates").RequireAuthorization(WorkflowAuthorization.EngineerPolicy);

        group.MapGet("/", async (WorkflowApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListTemplatesAsync(ct)))
            .Produces<IReadOnlyList<EngineeringTemplateSummary>>();

        group.MapPost("/", async (
            CreateEngineeringTemplateRequest request,
            HttpContext http,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.CreateTemplateAsync(request, actor, ct));
        }).WithAudit(WorkflowAudit.TemplateCreate)
            .Produces<EngineeringTemplateDetail>();

        group.MapGet("/{templateId}", async (string templateId, WorkflowApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetTemplateAsync(templateId, ct)))
            .Produces<EngineeringTemplateDetail>();

        group.MapGet("/{templateId}/versions/{version:int}", async (
            string templateId,
            int version,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetTemplateVersionAsync(templateId, version, ct)))
            .Produces<EngineeringTemplateVersionDetail>();

        group.MapPost("/{templateId}/versions", async (
            string templateId,
            AppendEngineeringTemplateVersionRequest request,
            HttpContext http,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.AppendTemplateVersionAsync(templateId, request, actor, ct));
        }).WithAudit(WorkflowAudit.TemplateVersionCreate)
            .Produces<EngineeringTemplateVersionDetail>();

        group.MapPost("/{templateId}/versions/{version:int}/preflight", async (
            string templateId,
            int version,
            IReadOnlyList<DeviceOverrideEntry>? deviceOverrides,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.PreflightTemplateAsync(templateId, version, deviceOverrides, ct)))
            .Produces<TemplatePreflightResult>();

        group.MapPost("/{templateId}/versions/{version:int}/instantiate", async (
            string templateId,
            int version,
            InstantiateEngineeringTemplateRequest request,
            HttpContext http,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.InstantiateTemplateAsync(templateId, version, request, actor, ct));
        }).WithAudit(WorkflowAudit.TemplateInstantiate)
            .Produces<InstantiateEngineeringTemplateResult>();

        group.MapGet("/{templateId}/diff", async (
            string templateId,
            int fromVersion,
            int toVersion,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.DiffTemplateVersionsAsync(templateId, fromVersion, toVersion, ct)))
            .Produces<TemplateDiffResult>();

        group.MapGet("/{templateId}/versions/{version:int}/diff-project/{jobId}", async (
            string templateId,
            int version,
            string jobId,
            int? jobVersion,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.DiffTemplateAgainstProjectAsync(templateId, version, jobId, jobVersion, ct)))
            .Produces<TemplateDiffResult>();

        group.MapGet("/projects/{jobId}/snapshots", async (string jobId, WorkflowApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListTemplateProjectSnapshotsAsync(jobId, ct)))
            .Produces<IReadOnlyList<EngineeringProjectSnapshotInfo>>();

        group.MapPost("/projects/{jobId}/rollback/{snapshotId}", async (
            string jobId,
            string snapshotId,
            HttpContext http,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.RollbackTemplateProjectAsync(jobId, snapshotId, actor, ct));
        }).WithAudit(WorkflowAudit.TemplateProjectRollback)
            .Produces<JobVersionSnapshot>();

        return app;
    }

    public static IEndpointRouteBuilder MapUpgradeCompatibilityEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/catalog/contracts", (WorkflowApplicationService service) =>
            Results.Ok(service.ListNodeContracts()))
            .Produces<IReadOnlyList<NodeContractMetadata>>();

        app.MapGet("/api/catalog/contracts/{nodeType}", (string nodeType, WorkflowApplicationService service) =>
            Results.Ok(service.GetNodeContract(nodeType)))
            .Produces<NodeContractMetadata>();

        app.MapPost("/api/upgrade/preflight", async (
            UpgradePreflightRequest? request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GenerateUpgradePreflightAsync(request, ct)))
            .Produces<UpgradePreflightBundle>()
            .RequireAdministrator(WorkflowAudit.UpgradePreflight);

        app.MapGet("/api/upgrade/reports", async (WorkflowApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListUpgradeReportsAsync(ct)))
            .Produces<IReadOnlyList<UpgradePreflightSummary>>()
            .RequireAdministrator(WorkflowAudit.UpgradeReportsList);

        app.MapGet("/api/upgrade/reports/{bundleId}", async (
            string bundleId,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var report = await service.GetUpgradeReportAsync(bundleId, ct);
            return report is null ? Results.NotFound() : Results.Ok(report);
        }).Produces<UpgradePreflightBundle>()
            .RequireAdministrator(WorkflowAudit.UpgradeReportsRead);

        app.MapPost("/api/workflows/migrate-contracts", async (
            ContractMigrationExecutionRequest? request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ExecuteWorkflowContractMigrationAsync(request, ct)))
            .Produces<ContractMigrationExecutionResult>()
            .RequireAdministrator(WorkflowAudit.WorkflowContractsMigrate);

        return app;
    }

    public static IEndpointRouteBuilder MapDebugSessionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/debug/sessions", async (
            DebugSessionCreateRequest request,
            WorkflowApplicationService service,
            RunStore store,
            CancellationToken ct) =>
        {
            var (sessionId, result) = await service.CreateDebugSessionAsync(request, ct);
            return MapSessionRun(sessionId, "create", result, store);
        }).Produces<DebugSessionRunResponse>()
            .RequireEngineer(WorkflowAudit.DebugSessionCreate);

        app.MapPost("/api/debug/sessions/{sessionId}/continue", async (
            string sessionId,
            WorkflowApplicationService service,
            RunStore store,
            CancellationToken ct) =>
        {
            var result = await service.ContinueDebugSessionAsync(sessionId, ct);
            return MapSessionRun(sessionId, "continue", result, store);
        }).Produces<DebugSessionRunResponse>()
            .RequireEngineer(WorkflowAudit.DebugSessionContinue);

        app.MapPost("/api/debug/sessions/{sessionId}/run-node", async (
            string sessionId,
            DebugSessionRunNodeRequest request,
            WorkflowApplicationService service,
            RunStore store,
            CancellationToken ct) =>
        {
            var result = await service.RunDebugSessionNodeAsync(sessionId, request.NodeId, ct);
            return MapSessionRun(sessionId, "run-node", result, store);
        }).Produces<DebugSessionRunResponse>()
            .RequireEngineer(WorkflowAudit.DebugSessionRunNode);

        app.MapGet("/api/debug/sessions/{sessionId}", async (
            string sessionId,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetDebugSessionSnapshotAsync(sessionId, ct)))
            .Produces<DebugSessionSnapshotResponse>()
            .RequireEngineer(WorkflowAudit.DebugSessionRead);

        app.MapDelete("/api/debug/sessions/{sessionId}", async (
            string sessionId,
            WorkflowApplicationService service) =>
            await service.DeleteDebugSessionAsync(sessionId) ? Results.NoContent() : Results.NotFound())
            .RequireEngineer(WorkflowAudit.DebugSessionDelete);

        app.MapGet("/api/debug/result-lock/{workflowId}", (
            string workflowId,
            ResultLockStore locks) =>
        {
            var current = locks.Get(workflowId);
            return current is null ? Results.NotFound() : Results.Ok(current);
        }).Produces<ResultLockRecord>()
            .Produces(StatusCodes.Status404NotFound)
            .RequireEngineer(WorkflowAudit.DebugSessionRead);

        app.MapPut("/api/debug/result-lock/{workflowId}", (
            string workflowId,
            SetResultLockRequest request,
            HttpContext http,
            ResultLockStore locks) =>
            Results.Ok(locks.Set(workflowId, request, http.User?.Identity?.Name ?? "engineer")))
            .Produces<ResultLockRecord>()
            .RequireEngineer(WorkflowAudit.DebugSessionCreate);

        app.MapDelete("/api/debug/result-lock/{workflowId}", (
            string workflowId,
            ResultLockStore locks) =>
            locks.Clear(workflowId) ? Results.NoContent() : Results.NotFound())
            .RequireEngineer(WorkflowAudit.DebugSessionDelete);

        return app;
    }

    public static IEndpointRouteBuilder MapScriptEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/scripts/validate", (
            ScriptValidateRequest request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(service.ValidateScript(request.Source, ct)))
            .Produces<ScriptValidationResult>()
            .RequireEngineer(WorkflowAudit.ScriptValidate);

        app.MapPost("/api/scripts/complete", (
            ScriptCompletionRequest request,
            WorkflowApplicationService service) =>
            Results.Ok(service.CompleteScript(request.Source, request.Offset, request.Ports)))
            .Produces<IReadOnlyList<ScriptCompletionItem>>()
            .RequireEngineer(WorkflowAudit.ScriptComplete);

        app.MapPost("/api/scripts/format", (
            ScriptFormatRequest request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(service.FormatScript(request.Source, ct)))
            .Produces<ScriptFormatResult>()
            .RequireEngineer(WorkflowAudit.ScriptFormat);

        app.MapGet("/api/scripts/approvals", async (WorkflowApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListScriptApprovalsAsync(ct)))
            .Produces<IReadOnlyList<ScriptApprovalRecord>>()
            .RequireEngineer(WorkflowAudit.ScriptApprovalsRead);

        app.MapPost("/api/scripts/approvals", async (
            ScriptApprovalRequest request,
            ClaimsPrincipal user,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var approver = user.Identity?.Name;
            if (string.IsNullOrWhiteSpace(approver))
                return Results.Problem("Approver identity is required.", statusCode: StatusCodes.Status401Unauthorized);
            return Results.Ok(await service.ApproveScriptAsync(request, approver, ct));
        }).Produces<ScriptApprovalRecord>()
            .RequireAdministrator(WorkflowAudit.ScriptApprove);

        app.MapDelete("/api/scripts/approvals/{sourceSha256}", async (
            string sourceSha256,
            string? reason,
            ClaimsPrincipal user,
            WorkflowApplicationService service,
            CancellationToken ct) =>
        {
            var revoker = user.Identity?.Name;
            if (string.IsNullOrWhiteSpace(revoker))
                return Results.Problem("Revoker identity is required.", statusCode: StatusCodes.Status401Unauthorized);
            var revoked = await service.RevokeScriptAsync(sourceSha256, revoker, reason, ct);
            return revoked is null ? Results.NotFound() : Results.Ok(revoked);
        }).Produces<ScriptApprovalRecord>()
            .Produces(StatusCodes.Status404NotFound)
            .RequireAdministrator(WorkflowAudit.ScriptRevoke);

        return app;
    }

    public static IEndpointRouteBuilder MapParameterTuningEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/tuning/preview", async (
            ParameterTuningPreviewRequest request,
            WorkflowApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.PreviewTuningAsync(request, ct)))
            .Produces<ParameterTuningPreviewResult>()
            .RequireEngineer(WorkflowAudit.TuningPreview);

        app.MapGet("/api/tuning/history/{workflowId}", (
            string workflowId,
            ParameterHistoryStore history) =>
            Results.Ok(history.List(workflowId)))
            .Produces<IReadOnlyList<ParameterHistoryEntry>>()
            .RequireEngineer(WorkflowAudit.TuningPreview);

        app.MapPost("/api/tuning/history/{workflowId}", (
            string workflowId,
            AppendParameterHistoryRequest request,
            HttpContext http,
            ParameterHistoryStore history) =>
            Results.Ok(history.Append(workflowId, request, http.User?.Identity?.Name ?? "engineer")))
            .Produces<ParameterHistoryEntry>()
            .RequireEngineer(WorkflowAudit.TuningPreview);

        app.MapDelete("/api/tuning/history/{workflowId}", (
            string workflowId,
            ParameterHistoryStore history) =>
        {
            history.Clear(workflowId);
            return Results.NoContent();
        }).RequireEngineer(WorkflowAudit.TuningPreview);

        return app;
    }

    private static IResult MapSessionRun(string sessionId, string operation, WorkflowRunResult result, RunStore store)
    {
        store.Put(result);
        var response = new DebugSessionRunResponse(
            sessionId,
            operation,
            result.RunId,
            result.Success,
            result.TotalDurationMs,
            result.PreviewAvailable,
            result.PreviewWidth,
            result.PreviewHeight,
            result.Overlays,
            result.NodeReports,
            result.Error,
            result.DebugState,
            result.HaltNodeId,
            result.HaltReason,
            result.QualityDisposition,
            result.ControlFlowDecisions,
            "Workflow Core + Recursive Structured IR + VisionPipelineExecutor");
        return result.Success ? Results.Ok(response) : Results.BadRequest(response);
    }
}
