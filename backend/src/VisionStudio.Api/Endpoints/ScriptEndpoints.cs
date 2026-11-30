using System.Security.Claims;
using VisionStudio.Api.Security;
using VisionStudio.Engine.Scripting;
using VisionStudio.Scripting;

namespace VisionStudio.Api.Endpoints;

public static class ScriptEndpoints
{
    public static IEndpointRouteBuilder MapScriptEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/scripts/validate", (ScriptValidateRequest request, CancellationToken ct) =>
                Results.Ok(ScriptEditorService.Validate(request.Source, ct)))
            .Produces<ScriptValidationResult>().RequireEngineer("script.validate", "script");

        app.MapPost("/api/scripts/complete", (ScriptCompletionRequest request) =>
                Results.Ok(ScriptEditorService.Complete(request.Source, request.Offset, request.Ports)))
            .Produces<IReadOnlyList<ScriptCompletionItem>>().RequireEngineer("script.complete", "script");

        app.MapPost("/api/scripts/format", (ScriptFormatRequest request, CancellationToken ct) =>
                Results.Ok(ScriptEditorService.Format(request.Source, ct)))
            .Produces<ScriptFormatResult>().RequireEngineer("script.format", "script");

        app.MapGet("/api/scripts/approvals", async (FileScriptApprovalStore store, CancellationToken ct) =>
                Results.Ok(await store.ListAsync(ct)))
            .Produces<IReadOnlyList<ScriptApprovalRecord>>().RequireEngineer("script.approvals.read", "script");

        app.MapPost("/api/scripts/approvals", async (ScriptApprovalRequest request, ClaimsPrincipal user,
                FileScriptApprovalStore store, CancellationToken ct) =>
            {
                var approver = user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(approver))
                    return Results.Problem("Approver identity is required.", statusCode: StatusCodes.Status401Unauthorized);
                var approval = await store.ApproveAsync(request.SourceSha256, approver, request.Role, request.Note, ct);
                return Results.Ok(approval);
            })
            .Produces<ScriptApprovalRecord>().RequireAdministrator("script.approve", "script");

        app.MapDelete("/api/scripts/approvals/{sourceSha256}", async (string sourceSha256, string? reason,
                ClaimsPrincipal user, FileScriptApprovalStore store, CancellationToken ct) =>
            {
                var revoker = user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(revoker))
                    return Results.Problem("Revoker identity is required.", statusCode: StatusCodes.Status401Unauthorized);
                var revoked = await store.RevokeAsync(sourceSha256, revoker, reason, ct);
                return revoked is null ? Results.NotFound() : Results.Ok(revoked);
            })
            .Produces<ScriptApprovalRecord>().Produces(StatusCodes.Status404NotFound)
            .RequireAdministrator("script.revoke", "script");

        return app;
    }
}

public sealed record ScriptApprovalRequest(string SourceSha256, string? Role, string? Note);

public sealed record ScriptValidateRequest(string Source);

public sealed record ScriptCompletionRequest(string Source, int Offset, IReadOnlyList<string>? Ports);

public sealed record ScriptFormatRequest(string Source);
