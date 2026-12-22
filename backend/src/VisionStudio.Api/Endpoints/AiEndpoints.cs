using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;
using VisionStudio.AI.RootCause;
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

        // 通用节点诊断：12 类视觉节点通过 INodeTuningAdvisor 接入，前端按 advisor 描述动态生成指标输入。
        app.MapGet("/api/ai/diagnostics/advisors", (NodeTuningAdvisorRegistry advisors) =>
                Results.Ok(advisors.Descriptors))
            .Produces<IReadOnlyList<NodeDiagnosisAdvisorDescriptor>>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/ai/diagnostics/node", async (
                NodeDiagnosisRequest request,
                HttpContext context,
                AiAssistantService service,
                CancellationToken ct) =>
            {
                var actor = context.User.Identity?.Name;
                var response = await service.DiagnoseNodeAsync(request, actor, ct);
                AuditContext.SetTarget(context, response.SuggestionId);
                return Results.Ok(response);
            })
            .Produces<NodeDiagnosisResponse>()
            .RequireEngineer("ai.diagnose.node", "ai");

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

        // 自动调参闭环：自然语言需求 + 已标注数据集 → 隔离回放验证/独立复核/前后对比报告。
        // 会话在后台运行，前端轮询；不会自动发布配方或触发设备动作。
        app.MapPost("/api/ai/optimization/sessions", async (
                StartOptimizationSessionRequest request,
                HttpContext context,
                OptimizationSessionService service,
                CancellationToken ct) =>
            {
                var actor = context.User.Identity?.Name;
                var session = await service.StartAsync(request, actor, ct);
                AuditContext.SetTarget(context, session.SessionId);
                return Results.Ok(session);
            })
            .Produces<OptimizationSession>()
            .RequireEngineer("ai.optimization.session.start", "ai");

        app.MapGet("/api/ai/optimization/sessions", async (int? take, OptimizationSessionService service, CancellationToken ct) =>
                Results.Ok(await service.ListAsync(take ?? 50, ct)))
            .Produces<IReadOnlyList<OptimizationSession>>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapGet("/api/ai/optimization/sessions/{id}", async (string id, OptimizationSessionService service, CancellationToken ct) =>
                Results.Ok(await service.GetAsync(id, ct)))
            .Produces<OptimizationSession>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/ai/optimization/sessions/{id}/adopt", async (
                string id,
                OptimizationDecisionRequest? request,
                HttpContext context,
                OptimizationSessionService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.AdoptAsync(id, request, actor, ct));
            })
            .Produces<OptimizationAdoptionResult>()
            .RequireEngineer("ai.optimization.session.adopt", "ai")
            .WithAudit("ai.optimization.session.adopt", "ai");

        app.MapPost("/api/ai/optimization/sessions/{id}/reject", async (
                string id,
                OptimizationDecisionRequest? request,
                HttpContext context,
                OptimizationSessionService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.RejectAsync(id, request, actor, ct));
            })
            .Produces<OptimizationSession>()
            .RequireEngineer("ai.optimization.session.reject", "ai")
            .WithAudit("ai.optimization.session.reject", "ai");

        app.MapPost("/api/ai/root-cause/analyze", (
                RootCauseAnalysisRequest request,
                HttpContext context,
                RootCauseAnalysisService service) =>
            {
                var report = service.Analyze(request);
                AuditContext.SetTarget(context, report.ReportId);
                return Results.Ok(report);
            })
            .Produces<RootCauseReport>()
            .RequireEngineer("ai.root_cause.analyze", "ai");

        app.MapPost("/api/ai/optimization/roi", (
                VisionStudio.Optimization.RoiOptimizationRequest request) =>
                Results.Ok(VisionStudio.Optimization.RoiOptimizationService.Optimize(request)))
            .Produces<VisionStudio.Optimization.RoiOptimizationResult>()
            .RequireEngineer("ai.optimization.roi", "ai");

        app.MapPost("/api/ai/solutions/propose", async (
                VisionStudio.AI.Workflow.SolutionProposalRequest request,
                HttpContext context,
                CancellationToken ct) =>
            {
                var pipeline = new VisionStudio.AI.Workflow.SolutionProposalPipeline();
                var report = await pipeline.ProposeAsync(request, ct);
                AuditContext.SetTarget(context, report.ProposalId);
                return Results.Ok(report);
            })
            .Produces<VisionStudio.AI.Workflow.SolutionProposalReport>()
            .RequireEngineer("ai.solutions.propose", "ai");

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
                AiSuggestionApplyRequest? request,
                HttpContext context,
                AiAssistantService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.ApplySuggestionAsync(id, actor, request, ct));
            })
            .Produces<AiSuggestionRecord>()
            .RequireEngineer("ai.suggestions.apply", "ai");

        app.MapPost("/api/ai/suggestions/{id}/undo", async (
                string id,
                AiSuggestionUndoRequest? request,
                HttpContext context,
                AiAssistantService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.UndoSuggestionAsync(id, actor, request, ct));
            })
            .Produces<AiSuggestionUndoResult>()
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