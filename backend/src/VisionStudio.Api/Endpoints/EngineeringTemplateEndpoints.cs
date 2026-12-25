using System.Security.Claims;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Endpoints;

public static class EngineeringTemplateEndpoints
{
    public static IEndpointRouteBuilder MapEngineeringTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/templates").RequireAuthorization(SecurityPolicies.Engineer);

        group.MapGet("/", async (EngineeringTemplateStore store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(ct)))
            .Produces<IReadOnlyList<EngineeringTemplateSummary>>();

        group.MapPost("/", async (
            CreateEngineeringTemplateRequest request,
            HttpContext http,
            EngineeringTemplateStore store,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await store.CreateAsync(request, actor, ct));
        }).WithAudit("template.create", "engineering-template")
          .Produces<EngineeringTemplateDetail>();

        group.MapGet("/{templateId}", async (string templateId, EngineeringTemplateStore store, CancellationToken ct) =>
            Results.Ok(await store.GetAsync(templateId, ct)))
            .Produces<EngineeringTemplateDetail>();

        group.MapGet("/{templateId}/versions/{version:int}", async (string templateId, int version, EngineeringTemplateStore store, CancellationToken ct) =>
            Results.Ok(await store.GetVersionAsync(templateId, version, ct)))
            .Produces<EngineeringTemplateVersionDetail>();

        group.MapPost("/{templateId}/versions", async (
            string templateId,
            AppendEngineeringTemplateVersionRequest request,
            HttpContext http,
            EngineeringTemplateStore store,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await store.AppendVersionAsync(templateId, request, actor, ct));
        }).WithAudit("template.version.create", "engineering-template")
          .Produces<EngineeringTemplateVersionDetail>();

        group.MapPost("/{templateId}/versions/{version:int}/preflight", async (
            string templateId,
            int version,
            IReadOnlyList<DeviceOverrideEntry>? deviceOverrides,
            EngineeringTemplateStore store,
            CancellationToken ct) =>
            Results.Ok(await store.PreflightAsync(templateId, version, deviceOverrides, ct)))
            .Produces<TemplatePreflightResult>();

        group.MapPost("/{templateId}/versions/{version:int}/instantiate", async (
            string templateId,
            int version,
            InstantiateEngineeringTemplateRequest request,
            HttpContext http,
            EngineeringTemplateStore store,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await store.InstantiateAsync(templateId, version, request, actor, ct));
        }).WithAudit("template.instantiate", "engineering-template")
          .Produces<InstantiateEngineeringTemplateResult>();

        group.MapGet("/{templateId}/diff", async (
            string templateId,
            int fromVersion,
            int toVersion,
            EngineeringTemplateStore store,
            CancellationToken ct) =>
            Results.Ok(await store.DiffVersionsAsync(templateId, fromVersion, toVersion, ct)))
            .Produces<TemplateDiffResult>();

        group.MapGet("/{templateId}/versions/{version:int}/diff-project/{jobId}", async (
            string templateId,
            int version,
            string jobId,
            int? jobVersion,
            EngineeringTemplateStore store,
            CancellationToken ct) =>
            Results.Ok(await store.DiffAgainstProjectAsync(templateId, version, jobId, jobVersion, ct)))
            .Produces<TemplateDiffResult>();

        group.MapGet("/projects/{jobId}/snapshots", async (string jobId, EngineeringTemplateStore store, CancellationToken ct) =>
            Results.Ok(await store.ListProjectSnapshotsAsync(jobId, ct)))
            .Produces<IReadOnlyList<EngineeringProjectSnapshotInfo>>();

        group.MapPost("/projects/{jobId}/rollback/{snapshotId}", async (
            string jobId,
            string snapshotId,
            HttpContext http,
            EngineeringTemplateStore store,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await store.RollbackProjectAsync(jobId, snapshotId, actor, ct));
        }).WithAudit("template.project.rollback", "engineering-template")
          .Produces<JobVersionSnapshot>();

        return app;
    }
}
