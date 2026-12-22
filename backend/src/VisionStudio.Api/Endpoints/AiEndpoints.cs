using VisionStudio.AI.Abstractions;
using VisionStudio.Api.AI;
using VisionStudio.Api.Security;
using VisionStudio.Optimization;

namespace VisionStudio.Api.Endpoints;

/// <summary>
/// AI 视觉调试助手端点：诊断、自然语言生成流程、参数优化与建议追溯。
/// 所有端点要求 Engineer 权限并自动写入审计链；没有任何发布/设备动作端点。
/// </summary>
public static class AiEndpoints
{
    public static IEndpointRouteBuilder MapAiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/ai/status", async (AiAssistantService service, CancellationToken ct) =>
                Results.Ok(await service.GetStatusAsync(ct)))
            .Produces<AiStatusResult>()
            .RequireEngineer("ai.status", "ai");

        app.MapPost("/api/ai/diagnostics/circle", async (
                CircleDiagnosticRequest request,
                HttpContext context,
                AiAssistantService service,
                CancellationToken ct) =>
            {
                var actor = context.User.Identity?.Name;
                var response = await service.DiagnoseCircleAsync(request, actor, ct);
                AuditContext.SetTarget(context, response.SuggestionId);
                return Results.Ok(response);
            })
            .Produces<CircleDiagnosticResponse>()
            .RequireEngineer("ai.diagnose.circle", "ai");

        app.MapPost("/api/ai/workflows/draft", async (
                WorkflowDraftRequest request,
                HttpContext context,
                AiAssistantService service,
                CancellationToken ct) =>
            {
                var actor = context.User.Identity?.Name;
                var response = await service.DraftWorkflowAsync(request, actor, ct);
                AuditContext.SetTarget(context, response.DraftId);
                return Results.Ok(response);
            })
            .Produces<WorkflowDraftResult>()
            .RequireEngineer("ai.workflow.draft", "ai");

        app.MapPost("/api/ai/workflows/validate", (WorkflowValidateRequest request, AiAssistantService service) =>
            {
                if (request.Workflow is null) throw new Infrastructure.ApiValidationException("Workflow is required.");
                return Results.Ok(service.ValidateWorkflow(request.Workflow));
            })
            .Produces<WorkflowValidateResult>()
            .RequireEngineer("ai.workflow.validate", "ai");

        app.MapPost("/api/ai/optimization/plan", (OptimizationPlanRequest request, AiAssistantService service) =>
                Results.Ok(service.PlanOptimization(request)))
            .Produces<OptimizationPlan>()
            .RequireEngineer("ai.optimization.plan", "ai");

        app.MapPost("/api/ai/optimization/rank", async (
                OptimizationRankRequest request,
                HttpContext context,
                AiAssistantService service,
                CancellationToken ct) =>
            {
                var actor = context.User.Identity?.Name;
                var response = await service.RankOptimizationAsync(request, actor, ct);
                AuditContext.SetTarget(context, response.SuggestionId);
                return Results.Ok(response);
            })
            .Produces<OptimizationRankResponse>()
            .RequireEngineer("ai.optimization.rank", "ai");

        app.MapGet("/api/ai/suggestions", async (int? take, AiAssistantService service, CancellationToken ct) =>
                Results.Ok(await service.ListSuggestionsAsync(take ?? 100, ct)))
            .Produces<IReadOnlyList<AiSuggestionSummary>>()
            .RequireEngineer("ai.suggestions.list", "ai");

        app.MapGet("/api/ai/suggestions/{id}", async (string id, AiAssistantService service, CancellationToken ct) =>
                Results.Ok(await service.GetSuggestionAsync(id, ct)))
            .Produces<AiSuggestionRecord>()
            .RequireEngineer("ai.suggestions.read", "ai");

        app.MapPost("/api/ai/suggestions/{id}/apply", async (
                string id,
                AiSuggestionStatusRequest? request,
                HttpContext context,
                AiAssistantService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.ApplySuggestionAsync(id, actor, request?.Note, ct));
            })
            .Produces<AiSuggestionRecord>()
            .RequireEngineer("ai.suggestions.apply", "ai");

        app.MapPost("/api/ai/suggestions/{id}/undo", async (
                string id,
                AiSuggestionStatusRequest? request,
                HttpContext context,
                AiAssistantService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.UndoSuggestionAsync(id, actor, request?.Note, ct));
            })
            .Produces<AiSuggestionRecord>()
            .RequireEngineer("ai.suggestions.undo", "ai");

        app.MapPost("/api/ai/suggestions/{id}/reject", async (
                string id,
                AiSuggestionStatusRequest? request,
                HttpContext context,
                AiAssistantService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.RejectSuggestionAsync(id, actor, request?.Note, ct));
            })
            .Produces<AiSuggestionRecord>()
            .RequireEngineer("ai.suggestions.reject", "ai");

        return app;
    }
}