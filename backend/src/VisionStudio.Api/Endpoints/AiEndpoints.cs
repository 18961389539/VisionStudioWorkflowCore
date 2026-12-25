using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;
using VisionStudio.AI.RootCause;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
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
            .RequireEngineer("ai.optimization.session.start", "ai")
            .WithIdempotency();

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
                Infrastructure.TaskStatusService tasks,
                OptimizationSessionService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var actor = context.User.Identity?.Name;
                return Results.Ok(await tasks.TrackAsync("ai.optimization.adopt", context, id, () => service.AdoptAsync(id, request, actor, ct), ct));
            })
            .Produces<OptimizationAdoptionResult>()
            .RequireEngineer("ai.optimization.session.adopt", "ai")
            .WithAudit("ai.optimization.session.adopt", "ai")
            .WithIdempotency();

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
            .WithAudit("ai.optimization.session.reject", "ai")
            .WithIdempotency();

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

        // 工业安全边界：先生成修改计划，默认不执行；高危操作需审批；执行前自动创建版本；执行后自动回归。
        app.MapPost("/api/ai/plans", async (
                CreateAiModificationPlanRequest request,
                HttpContext context,
                AiModificationPlanService service,
                CancellationToken ct) =>
            {
                var plan = await service.CreatePlanAsync(request, context.User, ct);
                AuditContext.SetTarget(context, plan.PlanId);
                return Results.Ok(plan);
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer("ai.plans.create", "ai");

        app.MapPost("/api/ai/plans/from-suggestion/{suggestionId}", async (
                string suggestionId,
                CreatePlanFromSuggestionRequest? request,
                HttpContext context,
                AiModificationPlanService service,
                CancellationToken ct) =>
            {
                var plan = await service.CreatePlanFromSuggestionAsync(suggestionId, request, context.User, ct);
                AuditContext.SetTarget(context, plan.PlanId);
                return Results.Ok(plan);
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer("ai.plans.create.from-suggestion", "ai");

        app.MapPost("/api/ai/plans/from-optimization/{sessionId}", async (
                string sessionId,
                CreatePlanFromOptimizationRequest? request,
                HttpContext context,
                AiModificationPlanService service,
                CancellationToken ct) =>
            {
                var plan = await service.CreatePlanFromOptimizationAsync(sessionId, request, context.User, ct);
                AuditContext.SetTarget(context, plan.PlanId);
                return Results.Ok(plan);
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer("ai.plans.create.from-optimization", "ai");

        app.MapPost("/api/ai/plans/from-solution/{sessionId}", async (
                string sessionId,
                CreatePlanFromSolutionRequest? request,
                HttpContext context,
                AiModificationPlanService service,
                CancellationToken ct) =>
            {
                var plan = await service.CreatePlanFromSolutionAsync(sessionId, request, context.User, ct);
                AuditContext.SetTarget(context, plan.PlanId);
                return Results.Ok(plan);
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer("ai.plans.create.from-solution", "ai");

        app.MapGet("/api/ai/plans", async (int? take, AiModificationPlanService service, CancellationToken ct) =>
                Results.Ok(await service.ListAsync(take ?? 50, ct)))
            .Produces<IReadOnlyList<AiModificationPlan>>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapGet("/api/ai/plans/{id}", async (string id, AiModificationPlanService service, CancellationToken ct) =>
                Results.Ok(await service.GetAsync(id, ct)))
            .Produces<AiModificationPlan>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/ai/plans/{id}/execute", async (
                string id,
                ExecuteAiModificationPlanRequest? request,
                HttpContext context,
                AiModificationPlanService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var approvalId = context.Request.Headers[CriticalActionMiddleware.ApprovalHeader].FirstOrDefault();
                try
                {
                    var executed = await service.ExecutePlanAsync(id, request, context.User, approvalId, ct);
                    return Results.Ok(executed);
                }
                catch (AiApprovalRequiredException ex)
                {
                    return Results.Json(new CriticalActionApprovalRequired(
                        ex.ApprovalId,
                        ex.ActionId,
                        ex.Target,
                        "Pending",
                        nameof(CriticalActionMode.Approve),
                        ex.Message,
                        null,
                        ex.ApproverCapability), statusCode: StatusCodes.Status202Accepted);
                }
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer("ai.plans.execute", "ai")
            .WithIdempotency();

        app.MapPost("/api/ai/plans/{id}/rollback", async (
                string id,
                RollbackAiModificationPlanRequest? request,
                HttpContext context,
                AiModificationPlanService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.RollbackPlanAsync(id, request, context.User, ct));
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer("ai.plans.rollback", "ai")
            .WithIdempotency();

        app.MapGet("/api/ai/audit/traces", async (int? take, VisionStudio.AI.Knowledge.AiInvocationAuditStore store, CancellationToken ct) =>
                Results.Ok(await store.ListAsync(take ?? 100, ct)))
            .Produces<IReadOnlyList<AiInvocationTrace>>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapGet("/api/ai/audit/traces/{traceId}", async (string traceId, VisionStudio.AI.Knowledge.AiInvocationAuditStore store, CancellationToken ct) =>
            {
                var trace = await store.GetAsync(traceId, ct);
                return trace is null ? Results.NotFound() : Results.Ok(trace);
            })
            .Produces<AiInvocationTrace>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        // 只读调查型 Agent：串联追溯统计、Run 对比、节点耗时与审计变更，绝不直接修改任何配置。
        app.MapPost("/api/ai/investigate", async (
                AiInvestigationRequest request,
                HttpContext context,
                AiInvestigationAgentService agent,
                CancellationToken ct) =>
            {
                var report = await agent.InvestigateAsync(request, context.User, ct);
                AuditContext.SetTarget(context, report.InvestigationId);
                return Results.Ok(report);
            })
            .Produces<AiInvestigationReport>()
            .RequireEngineer("ai.investigate", "ai");

        // 历史成功案例检索 (Case Memory)
        app.MapGet("/api/ai/cases", async (
                string? q,
                string? nodeType,
                int? take,
                VisionStudio.AI.Knowledge.AiCaseMemoryStore store,
                CancellationToken ct) =>
            {
                var types = string.IsNullOrWhiteSpace(nodeType) ? null : new[] { nodeType.Trim() };
                return Results.Ok(await store.SearchAsync(q, types, take ?? 20, ct));
            })
            .Produces<IReadOnlyList<AiCaseMatchResult>>()
            .RequireAuthorization(SecurityPolicies.Engineer);

        // LLM 约束工作流生成与重构（强制通过编译器校验，不直接修改现场工作流）
        app.MapPost("/api/ai/workflows/refactor", async (
                AiWorkflowRefactorRequest request,
                HttpContext context,
                AiWorkflowRefactorService service,
                CancellationToken ct) =>
            {
                var result = await service.RefactorAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.SuggestionId);
                return Results.Ok(result);
            })
            .Produces<AiWorkflowRefactorResult>()
            .RequireEngineer("ai.workflow.refactor", "ai");

        // 光学调优 AI 顾问（只读推荐与诊断，绝不直接下发相机/光源硬件指令）
        app.MapPost("/api/ai/optical/recommend", async (
                OpticalAiRecommendRequest request,
                HttpContext context,
                OpticalAiAdvisorService service,
                CancellationToken ct) =>
            {
                var result = await service.RecommendAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<OpticalAiRecommendResponse>()
            .RequireEngineer("ai.optical.recommend", "ai");

        app.MapPost("/api/ai/optical/sessions/{sessionId}/diagnose", async (
                string sessionId,
                HttpContext context,
                OpticalAiAdvisorService service,
                CancellationToken ct) =>
            {
                var result = await service.DiagnoseSessionAsync(sessionId, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<OpticalAiDiagnoseResponse>()
            .RequireEngineer("ai.optical.diagnose", "ai");

        // 脚本引擎 AI 助手（仅返回候选源码/Diff/审查报告，不自动写入或自动批准）
        app.MapPost("/api/ai/scripts/generate", async (
                ScriptAiGenerateRequest request,
                HttpContext context,
                ScriptAiAssistantService service,
                CancellationToken ct) =>
            {
                var result = await service.GenerateAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ScriptAiGenerateResponse>()
            .RequireEngineer("ai.scripts.generate", "ai");

        app.MapPost("/api/ai/scripts/fix", async (
                ScriptAiFixRequest request,
                HttpContext context,
                ScriptAiAssistantService service,
                CancellationToken ct) =>
            {
                var result = await service.FixAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ScriptAiFixResponse>()
            .RequireEngineer("ai.scripts.fix", "ai");

        app.MapPost("/api/ai/scripts/review", async (
                ScriptAiReviewRequest request,
                HttpContext context,
                ScriptAiAssistantService service,
                CancellationToken ct) =>
            {
                var result = await service.ReviewAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ScriptAiReviewResponse>()
            .RequireEngineer("ai.scripts.review", "ai");

        // 缺陷与模型治理 AI 评估（只读排序与风险评估，绝不自动激活模型或修改阈值）
        app.MapPost("/api/ai/defect/review-prioritize", async (
                DefectReviewPrioritizeRequest request,
                HttpContext context,
                GovernanceAiService service,
                CancellationToken ct) =>
            {
                var result = await service.PrioritizeDefectReviewsAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.EvaluationId);
                return Results.Ok(result);
            })
            .Produces<DefectReviewPrioritizeResponse>()
            .RequireEngineer("ai.defect.review_prioritize", "ai");

        app.MapPost("/api/ai/models/shadow-evaluate", async (
                ModelShadowEvaluateRequest request,
                HttpContext context,
                GovernanceAiService service,
                CancellationToken ct) =>
            {
                var result = await service.EvaluateModelShadowAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.EvaluationId);
                return Results.Ok(result);
            })
            .Produces<ModelShadowEvaluateResponse>()
            .RequireEngineer("ai.models.shadow_evaluate", "ai");

        // SPC 趋势异常归因与根因排查联动（只读分析）
        app.MapPost("/api/ai/spc/explain", async (
                SpcAiExplainRequest request,
                HttpContext context,
                SpcAiAnalysisService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, result.ExplanationId);
                return Results.Ok(result);
            })
            .Produces<SpcAiExplainResponse>()
            .RequireEngineer("ai.spc.explain", "ai");

        // 标定向导 AI 误差诊断与补采引导（只读，不自动采图或覆盖资产）
        app.MapPost("/api/ai/calibration/diagnose", async (
                CalibrationAiDiagnoseRequest request,
                HttpContext context,
                CalibrationAiAdvisorService service,
                CancellationToken ct) =>
            {
                var result = await service.DiagnoseAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.SessionId);
                return Results.Ok(result);
            })
            .Produces<CalibrationAiDiagnoseResponse>()
            .RequireEngineer("ai.calibration.diagnose", "ai");

        // 计量与 MSA/GR&R AI 结论摘要（只读分析）
        app.MapPost("/api/ai/metrology/studies/{studyId}/explain", async (
                string studyId,
                MetrologyAiExplainRequest? request,
                HttpContext context,
                MetrologyAiService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainStudyAsync(studyId, request, context.User, ct);
                AuditContext.SetTarget(context, result.ExplanationId);
                return Results.Ok(result);
            })
            .Produces<MetrologyAiExplainResponse>()
            .RequireEngineer("ai.metrology.explain", "ai");

        // 产线智能交接班摘要与告警降噪聚合（只读，不自动写入备注或确认报警）
        app.MapPost("/api/ai/operations/handoff-summary", async (
                HandoffSummaryRequest? request,
                HttpContext context,
                OperationsAiService service,
                CancellationToken ct) =>
            {
                var result = await service.GenerateHandoffSummaryAsync(request ?? new HandoffSummaryRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.SummaryId);
                return Results.Ok(result);
            })
            .Produces<HandoffSummaryResponse>()
            .RequireResultsRead("ai.operations.handoff_summary", "ai");

        app.MapPost("/api/ai/operations/alarms/correlate", async (
                AlarmCorrelateRequest? request,
                HttpContext context,
                OperationsAiService service,
                CancellationToken ct) =>
            {
                var result = await service.CorrelateAlarmsAsync(request ?? new AlarmCorrelateRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.CorrelationId);
                return Results.Ok(result);
            })
            .Produces<AlarmCorrelateResponse>()
            .RequireResultsRead("ai.operations.alarms_correlate", "ai");

        // 相机与硬件同步调试 AI 诊断（只读，不下发网卡或相机命令）
        app.MapPost("/api/ai/camera-sync/groups/{groupId}/diagnose", async (
                string groupId,
                CameraSyncAiDiagnoseRequest? request,
                HttpContext context,
                CameraSyncAiService service,
                CancellationToken ct) =>
            {
                var result = await service.DiagnoseGroupAsync(groupId, request, context.User, ct);
                AuditContext.SetTarget(context, result.DiagnosisId);
                return Results.Ok(result);
            })
            .Produces<CameraSyncAiDiagnoseResponse>()
            .RequireEngineer("ai.camera_sync.diagnose", "ai");

        // 升级兼容性 AI 解读（只读预检与报告解读，不自动执行迁移）
        app.MapPost("/api/ai/upgrade/explain", async (
                UpgradeAiExplainRequest? request,
                HttpContext context,
                UpgradeCompatibilityAiService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainAsync(request ?? new UpgradeAiExplainRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<UpgradeAiExplainResponse>()
            .RequireAdministrator("ai.upgrade.explain", "ai");

        // 部署预检与现场诊断摘要 AI 解读（只读）
        app.MapPost("/api/ai/diagnostics/preflight-explain", async (
                PreflightAiExplainRequest? request,
                HttpContext context,
                FieldDiagnosticsAiService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainPreflightAsync(request ?? new PreflightAiExplainRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<DiagnosticsAiExplainResponse>()
            .RequireEngineer("ai.diagnostics.preflight_explain", "ai");

        app.MapPost("/api/ai/diagnostics/center-explain", async (
                CenterDiagnosticsAiExplainRequest? request,
                HttpContext context,
                FieldDiagnosticsAiService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainCenterSummaryAsync(request ?? new CenterDiagnosticsAiExplainRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<DiagnosticsAiExplainResponse>()
            .RequireEngineer("ai.diagnostics.center_explain", "ai");

        // 配方发布与产线切换风险评估（只读）
        app.MapPost("/api/ai/delivery/preflight-risk", async (
                DeliveryRiskEvaluateRequest? request,
                HttpContext context,
                DeliveryRiskAiService service,
                CancellationToken ct) =>
            {
                var result = await service.EvaluateAsync(request ?? new DeliveryRiskEvaluateRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<DeliveryRiskEvaluateResponse>()
            .RequireEngineer("ai.delivery.preflight_risk", "ai");

        // 验收报告摘要与插件基准性能退化解读（只读）
        app.MapPost("/api/ai/acceptance/summarize", async (
                AcceptanceSummaryAiRequest? request,
                HttpContext context,
                AcceptanceBenchmarkAiService service,
                CancellationToken ct) =>
            {
                var result = await service.SummarizeAcceptanceAsync(request ?? new AcceptanceSummaryAiRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<AcceptanceSummaryAiResponse>()
            .RequireEngineer("ai.acceptance.summarize", "ai");

        app.MapPost("/api/ai/plugins/benchmark-explain", async (
                BenchmarkExplainAiRequest? request,
                HttpContext context,
                AcceptanceBenchmarkAiService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainBenchmarksAsync(request ?? new BenchmarkExplainAiRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<BenchmarkExplainAiResponse>()
            .RequireEngineer("ai.plugins.benchmark_explain", "ai");

        // 机器人/工位握手只读诊断（绝不触发运动或设备 ACK）
        app.MapPost("/api/ai/devices/handshake-diagnose", async (
                HandshakeAiDiagnoseRequest? request,
                HttpContext context,
                RobotHandshakeAiService service,
                CancellationToken ct) =>
            {
                var result = await service.DiagnoseAsync(request ?? new HandshakeAiDiagnoseRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<HandshakeAiDiagnoseResponse>()
            .RequireEngineer("ai.devices.handshake_diagnose", "ai");

        // 媒体库与数据集质量体检（只读）
        app.MapPost("/api/ai/datasets/health-check", async (
                DatasetHealthCheckRequest? request,
                HttpContext context,
                DatasetMediaAiService service,
                CancellationToken ct) =>
            {
                var result = await service.CheckHealthAsync(request ?? new DatasetHealthCheckRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<DatasetHealthCheckResponse>()
            .RequireEngineer("ai.datasets.health_check", "ai");

        // OCR 规则推导与模板/模型资产清理影响评估（只读）
        app.MapPost("/api/ai/ocr/suggest-rules", async (
                OcrRuleSuggestRequest request,
                HttpContext context,
                TemplateOcrAiService service,
                CancellationToken ct) =>
            {
                var result = await service.SuggestOcrRulesAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<OcrRuleSuggestResponse>()
            .RequireEngineer("ai.ocr.suggest_rules", "ai");

        app.MapPost("/api/ai/templates/gc-explain", async (
                TemplateGcExplainRequest? request,
                HttpContext context,
                TemplateOcrAiService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainAssetGcAsync(request ?? new TemplateGcExplainRequest("Template"), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<TemplateGcExplainResponse>()
            .RequireEngineer("ai.templates.gc_explain", "ai");

        // 离线回放与影子运行分歧 AI 分析（只读）
        app.MapPost("/api/ai/shadow/explain-disagreements", async (
                ShadowDisagreementExplainRequest? request,
                HttpContext context,
                ReplayShadowAiService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainShadowDisagreementsAsync(request ?? new ShadowDisagreementExplainRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ShadowDisagreementExplainResponse>()
            .RequireEngineer("ai.shadow.explain_disagreements", "ai");

        // 安全审计与高危审批上下文 AI 辅助（严格只读，绝不自动审批/拒绝）
        app.MapPost("/api/ai/security/audit-explain", async (
                SecurityAuditExplainRequest? request,
                HttpContext context,
                SecurityGovernanceAiService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainAuditAsync(request ?? new SecurityAuditExplainRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<SecurityAuditExplainResponse>()
            .RequireAdministrator("ai.security.audit_explain", "ai");

        app.MapPost("/api/ai/security/approval-context", async (
                ApprovalContextExplainRequest request,
                HttpContext context,
                SecurityGovernanceAiService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainApprovalContextAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ApprovalContextExplainResponse>()
            .RequireEngineer("ai.security.approval_context", "ai");

        // 工程模板与可复用子流程模块 AI 推荐（只读）
        app.MapPost("/api/ai/templates/recommend", async (
                TemplateRecommendRequest request,
                HttpContext context,
                TemplateModuleAiService service,
                CancellationToken ct) =>
            {
                var result = await service.RecommendAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<TemplateRecommendResponse>()
            .RequireEngineer("ai.templates.recommend", "ai");

        // 告警通知聚合摘要草稿生成（只读，不自动外发 HTTP 通知）
        app.MapPost("/api/ai/notifications/summarize", async (
                NotificationSummarizeRequest? request,
                HttpContext context,
                NotificationAiService service,
                CancellationToken ct) =>
            {
                var result = await service.SummarizeAsync(request ?? new NotificationSummarizeRequest(), context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<NotificationSummarizeResponse>()
            .RequireResultsRead("ai.notifications.summarize", "ai");

        // 将已验证有效的 AI 建议/修改计划/排查结论脱敏沉淀至 Case Memory
        app.MapPost("/api/ai/cases/promote", async (
                PromoteAiCaseRequest request,
                HttpContext context,
                AiCasePromotionService service,
                CancellationToken ct) =>
            {
                var result = await service.PromoteAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.CaseId);
                return Results.Ok(result);
            })
            .Produces<PromoteAiCaseResponse>()
            .RequireEngineer("ai.cases.promote", "ai");

        return app;
    }
}