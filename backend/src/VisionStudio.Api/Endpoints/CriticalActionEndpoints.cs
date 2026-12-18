using System.Security.Claims;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;

namespace VisionStudio.Api;

/// <summary>
/// 关键操作审批单的查询与裁决端点（2026-12-18）。
/// 裁决者必须持有该操作的 Capability（与申请人同域或管理员）且不是申请人本人（二人规则在
/// Store 层兜底重复强制）；审计员/管理员可浏览全部审批单，其余人只看自己的申请。
/// </summary>
public static class CriticalActionEndpoints
{
    public static void MapCriticalActionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/critical-actions/approvals", async (string? status, ClaimsPrincipal user,
            CriticalActionApprovalStore store, CancellationToken ct) =>
        {
            var role = user.FindFirstValue(ClaimTypes.Role);
            var seeAll = SecurityCapabilities.Satisfies(role, SecurityCapabilities.AuditRead);
            var rows = await store.ListAsync(status, user.Identity?.Name, seeAll, ct);
            return Results.Ok(rows);
        }).RequireAuthorization(SecurityPolicies.Operator).Produces<IReadOnlyList<CriticalActionApprovalDto>>();

        app.MapGet("/api/critical-actions/approvals/{id}", async (string id, ClaimsPrincipal user,
            CriticalActionApprovalStore store, CancellationToken ct) =>
        {
            var row = await store.GetAsync(id, ct) ?? throw new ApiNotFoundException("The critical action approval was not found.");
            var role = user.FindFirstValue(ClaimTypes.Role);
            if (!SecurityCapabilities.Satisfies(role, SecurityCapabilities.AuditRead) &&
                !string.Equals(row.RequestedBy, user.Identity?.Name, StringComparison.OrdinalIgnoreCase))
                throw new ApiNotFoundException("The critical action approval was not found.");
            return Results.Ok(row);
        }).RequireAuthorization(SecurityPolicies.Operator).Produces<CriticalActionApprovalDto>();

        app.MapPost("/api/critical-actions/approvals/{id}/approve", async (string id, ApproveCriticalActionRequest? request,
            ClaimsPrincipal user, HttpContext http, CriticalActionApprovalStore store, CancellationToken ct) =>
        {
            var approver = user.Identity?.Name ?? throw new ApiValidationException("Approver identity is required.");
            var decision = await DecideAsync(id, approver, true, request?.Note, user, store, ct);
            AuditContext.SetTarget(http, id);
            return Results.Ok(decision);
        }).RequireAuthorization(SecurityPolicies.Engineer).WithAudit("critical.approval.approve", "critical-approval")
          .Produces<CriticalActionApprovalDto>();

        app.MapPost("/api/critical-actions/approvals/{id}/reject", async (string id, ApproveCriticalActionRequest? request,
            ClaimsPrincipal user, HttpContext http, CriticalActionApprovalStore store, CancellationToken ct) =>
        {
            var approver = user.Identity?.Name ?? throw new ApiValidationException("Approver identity is required.");
            var decision = await DecideAsync(id, approver, false, request?.Note, user, store, ct);
            AuditContext.SetTarget(http, id);
            return Results.Ok(decision);
        }).RequireAuthorization(SecurityPolicies.Engineer).WithAudit("critical.approval.reject", "critical-approval")
          .Produces<CriticalActionApprovalDto>();
    }

    /// <summary>裁决前校验：申请人≠批准人（Store 兜底重复校验）+ 批准人持有该操作的 Capability。</summary>
    private static async Task<CriticalActionApprovalDto> DecideAsync(
        string id, string approver, bool approve, string? note,
        ClaimsPrincipal user, CriticalActionApprovalStore store, CancellationToken ct)
    {
        var existing = await store.GetAsync(id, ct) ?? throw new ApiNotFoundException("The critical action approval was not found.");
        var definition = CriticalActionCatalog.Find(existing.ActionId)
            ?? throw new ApiConflictException($"The approval references unknown critical action '{existing.ActionId}'.");
        if (string.Equals(existing.RequestedBy, approver, StringComparison.OrdinalIgnoreCase))
            throw new ApiConflictException("The approver must be a different person than the requester (two-person rule).");
        var role = user.FindFirstValue(ClaimTypes.Role);
        if (!SecurityCapabilities.Satisfies(role, definition.Capability))
            throw new ApiForbiddenException($"Approving '{definition.Id}' requires the {definition.Capability} capability.");
        return await store.DecideAsync(id, approver, approve, note, ct);
    }
}

public sealed record ApproveCriticalActionRequest(string? Note);
