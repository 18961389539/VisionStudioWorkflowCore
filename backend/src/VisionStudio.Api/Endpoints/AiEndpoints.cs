using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;
using VisionStudio.AI.RootCause;
using VisionStudio.Api.AI;
using VisionStudio.Api.Media;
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

        app.MapGet("/api/ai/root-cause/{reportId}", (
                string reportId,
                RootCauseAnalysisService service) =>
            {
                var report = service.GetReport(reportId);
                return report is null ? Results.NotFound() : Results.Ok(report);
            })
            .Produces<RootCauseReport>()
            .RequireEngineer("ai.root_cause.read", "ai");

        app.MapPost("/api/ai/root-cause/{reportId}/replay-verify", (
                string reportId,
                ReplayVerificationResult request,
                HttpContext context,
                RootCauseAnalysisService service) =>
            {
                var report = service.ApplyReplayVerification(reportId, request);
                if (report is null) return Results.NotFound();
                AuditContext.SetTarget(context, report.ReportId);
                return Results.Ok(report);
            })
            .Produces<RootCauseReport>()
            .RequireEngineer("ai.root_cause.replay_verify", "ai")
            .WithAudit("ai.root_cause.replay_verify", "ai");

        app.MapPost("/api/ai/root-cause/{reportId}/confirm", (
                string reportId,
                RootCauseConfirmation request,
                HttpContext context,
                RootCauseAnalysisService service) =>
            {
                var confirmed = string.IsNullOrWhiteSpace(request.ConfirmedBy)
                    ? request with { ConfirmedBy = context.User.Identity?.Name }
                    : request;
                var report = service.ConfirmSuspect(reportId, confirmed);
                if (report is null) return Results.NotFound();
                AuditContext.SetTarget(context, report.ReportId);
                return Results.Ok(report);
            })
            .Produces<RootCauseReport>()
            .RequireEngineer("ai.root_cause.confirm", "ai")
            .WithAudit("ai.root_cause.confirm", "ai");

        app.MapPost("/api/ai/optimization/roi", (
                VisionStudio.Optimization.RoiOptimizationRequest request) =>
                Results.Ok(VisionStudio.Optimization.RoiOptimizationService.Optimize(request)))
            .Produces<VisionStudio.Optimization.RoiOptimizationResult>()
            .RequireEngineer("ai.optimization.roi", "ai");

        app.MapPost("/api/ai/solutions/propose", async (
                VisionStudio.AI.Workflow.SolutionProposalRequest request,
                HttpContext context,
                OfflineReplayService replay,
                MediaLibraryService media,
                VisionStudio.Engine.Runtime.VisionWorkflowCompiler compiler,
                CancellationToken ct) =>
            {
                var hasImages = request.Samples.Any(s => !string.IsNullOrWhiteSpace(s.ImageRef));
                var sampleRunner = hasImages ? new RealImageSolutionSampleRunner(replay, media) : null;
                IReadOnlyList<string> ValidateWf(VisionStudio.Abstractions.WorkflowDefinition wf)
                {
                    try
                    {
                        compiler.Compile(wf);
                        return [];
                    }
                    catch (Exception ex)
                    {
                        return [ex.Message];
                    }
                }
                var pipeline = new VisionStudio.AI.Workflow.SolutionProposalPipeline(sampleRunner, ValidateWf);
                var report = await pipeline.ProposeAsync(request, ct);
                AuditContext.SetTarget(context, report.ProposalId);
                return Results.Ok(report);
            })
            .Produces<VisionStudio.AI.Workflow.SolutionProposalReport>()
            .RequireEngineer("ai.solutions.propose", "ai");

        // AI 自动生成检测方案全流程会话：样本质量分析 → 多目标拆解 → 算法推荐 → 迭代参数搜索与独立验证 → 影子运行/批准/回滚。
        app.MapPost("/api/ai/solutions/sessions", async (
                StartSolutionSessionRequest request,
                HttpContext context,
                SolutionProposalSessionService service,
                CancellationToken ct) =>
            {
                var actor = context.User.Identity?.Name;
                var session = await service.StartSessionAsync(request, actor, ct);
                AuditContext.SetTarget(context, session.SessionId);
                return Results.Ok(session);
            })
            .Produces<VisionStudio.AI.Workflow.SolutionProposalSession>()
            .RequireEngineer("ai.solutions.session.start", "ai")
            .WithAudit("ai.solutions.session.start", "ai");

        app.MapGet("/api/ai/solutions/sessions", async (int? take, SolutionProposalSessionService service, CancellationToken ct) =>
                Results.Ok(await service.ListAsync(take ?? 50, ct)))
            .Produces<IReadOnlyList<VisionStudio.AI.Workflow.SolutionProposalSession>>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapGet("/api/ai/solutions/sessions/{id}", async (string id, SolutionProposalSessionService service, CancellationToken ct) =>
                Results.Ok(await service.GetAsync(id, ct)))
            .Produces<VisionStudio.AI.Workflow.SolutionProposalSession>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/ai/solutions/sessions/{id}/shadow", async (
                string id,
                StartSolutionShadowRequest? request,
                HttpContext context,
                SolutionProposalSessionService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.StartShadowRunAsync(id, request ?? new StartSolutionShadowRequest(), actor, ct));
            })
            .Produces<VisionStudio.Api.Shadow.ShadowValidationReport>()
            .RequireEngineer("ai.solutions.session.shadow", "ai")
            .WithAudit("ai.solutions.session.shadow", "ai");

        app.MapPost("/api/ai/solutions/sessions/{id}/approve", async (
                string id,
                ApproveSolutionRequest? request,
                HttpContext context,
                SolutionProposalSessionService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.ApproveAsync(id, request ?? new ApproveSolutionRequest(), actor, ct));
            })
            .Produces<SolutionApprovalResult>()
            .RequireEngineer("ai.solutions.session.approve", "ai")
            .WithAudit("ai.solutions.session.approve", "ai");

        app.MapPost("/api/ai/solutions/sessions/{id}/rollback", async (
                string id,
                RollbackSolutionRequest? request,
                HttpContext context,
                SolutionProposalSessionService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.RollbackAsync(id, request ?? new RollbackSolutionRequest(), actor, ct));
            })
            .Produces<VisionStudio.AI.Workflow.SolutionProposalSession>()
            .RequireEngineer("ai.solutions.session.rollback", "ai")
            .WithAudit("ai.solutions.session.rollback", "ai");

        app.MapPost("/api/ai/solutions/sessions/{id}/reject", async (
                string id,
                OptimizationDecisionRequest? request,
                HttpContext context,
                SolutionProposalSessionService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await service.RejectAsync(id, request?.Note, actor, ct));
            })
            .Produces<VisionStudio.AI.Workflow.SolutionProposalSession>()
            .RequireEngineer("ai.solutions.session.reject", "ai")
            .WithAudit("ai.solutions.session.reject", "ai");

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