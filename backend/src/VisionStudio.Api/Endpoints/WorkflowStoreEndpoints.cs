using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;

namespace VisionStudio.Api.Endpoints;

public static class WorkflowStoreEndpoints
{
    public static IEndpointRouteBuilder MapWorkflowStoreEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/workflows", async (WorkflowStore store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(ct)))
            .Produces<IReadOnlyList<WorkflowDocumentSummary>>();

        // 字面路径必须先于 /api/workflows/{id}，避免 "legacy-nodes" 被当成文档 id。
        app.MapGet("/api/workflows/legacy-nodes", async (WorkflowStore store, IVisionStudioDbFactory db, CancellationToken ct) =>
            Results.Ok(await LegacyNodeMigrationService.ExecuteAsync(store, db, write: false, ct)))
            .Produces<LegacyNodeMigrationReport>()
            .RequireAdministrator("workflow.legacy-nodes.read", "workflow");

        app.MapPost("/api/workflows/legacy-nodes/migrate", async (
            LegacyNodeMigrateRequest? request,
            WorkflowStore store,
            IVisionStudioDbFactory db,
            CancellationToken ct) =>
            Results.Ok(await LegacyNodeMigrationService.ExecuteAsync(store, db, request?.Write == true, ct)))
            .Produces<LegacyNodeMigrationReport>()
            .RequireAdministrator("workflow.legacy-nodes.migrate", "workflow")
            .WithIdempotency();

        app.MapPut("/api/workflows/{id}", async (
            string id,
            WorkflowDefinition workflow,
            string? expectedRevision,
            WorkflowStore store,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (expectedRevision is null)
            {
                throw new Infrastructure.ApiValidationException(
                    "expectedRevision is required for interactive saves. " +
                    "Load the latest version to obtain the baseline, or use the administrator force-overwrite endpoint with a reason.");
            }
            var outcome = await store.SaveAsync(id, workflow, ct, expectedRevision);
            http.Response.Headers["X-Workflow-Revision"] = outcome.Revision;
            return Results.NoContent();
        }).RequireEngineer("workflow.save", "workflow")
          .WithIdempotency();

        // Q05：强制覆盖专用入口——仅管理员、必须给出原因、全程审计。语义上等价于
        // "无基线覆盖"，但从普通保存路径剥离：工程师角色不再能通过省略参数获得该能力。
        app.MapPost("/api/workflows/{id}/overwrite", async (
            string id,
            WorkflowForceOverwriteRequest request,
            WorkflowStore store,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Reason))
                throw new Infrastructure.ApiValidationException("A non-empty reason is required for a forced overwrite.");
            AuditContext.SetTarget(http, $"force-overwrite: {request.Reason.Trim()}");
            var outcome = await store.SaveAsync(id, request.Workflow, ct, expectedRevision: null);
            http.Response.Headers["X-Workflow-Revision"] = outcome.Revision;
            return Results.NoContent();
        }).RequireAdministrator("workflow.force-overwrite", "workflow")
          .WithIdempotency();

        app.MapGet("/api/workflows/{id}", async (string id, WorkflowStore store, HttpContext http, CancellationToken ct) =>
        {
            // R07/F04：内容与修订在同一临界区读取（同代）——响应头与 body 永远匹配；
            // 修订漂移（保存中断/外部改动）以内容为权威自愈后再返回。
            var loaded = await store.LoadWithRevisionAsync(id, ct);
            if (loaded is not { } found) return Results.NotFound();
            if (found.Revision is { } revision)
                http.Response.Headers["X-Workflow-Revision"] = revision;
            return Results.Ok(found.Workflow);
        }).Produces<WorkflowDefinition>();

        app.MapDelete("/api/workflows/{id}", async (string id, WorkflowStore store, CancellationToken ct) =>
        {
            try
            {
                return await store.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound();
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireEngineer("workflow.delete", "workflow");

        app.MapGet("/api/workflows/{id}/versions", async (string id, WorkflowStore store, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await store.ListVersionsAsync(id, ct));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).Produces<IReadOnlyList<WorkflowStore.WorkflowVersionSummary>>()
          .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/workflows/{id}/versions/{versionId}/restore", async (
            string id,
            string versionId,
            WorkflowStore store,
            HttpContext http,
            CancellationToken ct) =>
        {
            try
            {
                var outcome = await store.RestoreVersionAsync(id, versionId, ct);
                AuditContext.SetTarget(http, $"{id}@{versionId}");
                http.Response.Headers["X-Workflow-Revision"] = outcome.Revision;
                return Results.Ok(new { workflowId = id, restoredVersionId = versionId, revision = outcome.Revision });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireEngineer("workflow.version.restore", "workflow").WithIdempotency();

        return app;
    }

    /// <summary>Q05：管理员强制覆盖请求体——文档 + 必填原因（原因进入审计目标）。</summary>
    public sealed record WorkflowForceOverwriteRequest(WorkflowDefinition Workflow, string Reason);

    /// <summary>write=true 时改写已保存的流程文档；省略或 false 只返回报告。</summary>
    public sealed record LegacyNodeMigrateRequest(bool Write);
}
