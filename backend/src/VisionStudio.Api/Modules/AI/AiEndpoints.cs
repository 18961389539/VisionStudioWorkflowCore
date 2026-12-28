using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;
using VisionStudio.AI.RootCause;
using VisionStudio.AI.Workflow;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Shadow;
using VisionStudio.Optimization;

namespace VisionStudio.Api.Modules.AI;

/// <summary>
/// AI 视觉调试助手端点：诊断、自然语言生成流程、参数优化与建议追溯。
/// 所有端点要求授权并自动写入审计链；没有任何发布/设备动作端点。
/// </summary>
public static class AiEndpoints
{
    public static IEndpointRouteBuilder MapAiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/ai/status", async (AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.GetStatusAsync(ct)))
            .Produces<AiStatusResult>()
            .RequireEngineer(AiAudit.Status);

        app.MapPost("/api/ai/diagnostics/circle", async (
                CircleDiagnosticRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var response = await service.DiagnoseCircleAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, response.SuggestionId);
                return Results.Ok(response);
            })
            .Produces<CircleDiagnosticResponse>()
            .RequireEngineer(AiAudit.DiagnoseCircle);

        // 通用节点诊断：12 类视觉节点通过 INodeTuningAdvisor 接入，前端按 advisor 描述动态生成指标输入。
        app.MapGet("/api/ai/diagnostics/advisors", (AiApplicationService service) =>
                Results.Ok(service.ListDiagnosticAdvisors()))
            .Produces<IReadOnlyList<NodeDiagnosisAdvisorDescriptor>>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        app.MapPost("/api/ai/diagnostics/node", async (
                NodeDiagnosisRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var response = await service.DiagnoseNodeAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, response.SuggestionId);
                return Results.Ok(response);
            })
            .Produces<NodeDiagnosisResponse>()
            .RequireEngineer(AiAudit.DiagnoseNode);

        app.MapPost("/api/ai/workflows/draft", async (
                WorkflowDraftRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var response = await service.DraftWorkflowAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, response.DraftId);
                return Results.Ok(response);
            })
            .Produces<WorkflowDraftResult>()
            .RequireEngineer(AiAudit.WorkflowDraft);

        app.MapPost("/api/ai/workflows/validate", (WorkflowValidateRequest request, AiApplicationService service) =>
                Results.Ok(service.ValidateWorkflow(request)))
            .Produces<WorkflowValidateResult>()
            .RequireEngineer(AiAudit.WorkflowValidate);

        app.MapPost("/api/ai/optimization/plan", (OptimizationPlanRequest request, AiApplicationService service) =>
                Results.Ok(service.PlanOptimization(request)))
            .Produces<OptimizationPlan>()
            .RequireEngineer(AiAudit.OptimizationPlan);

        app.MapPost("/api/ai/optimization/rank", async (
                OptimizationRankRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var response = await service.RankOptimizationAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, response.SuggestionId);
                return Results.Ok(response);
            })
            .Produces<OptimizationRankResponse>()
            .RequireEngineer(AiAudit.OptimizationRank);

        // 自动调参闭环：自然语言需求 + 已标注数据集 → 隔离回放验证/独立复核/前后对比报告。
        // 会话在后台运行，前端轮询；不会自动发布配方或触发设备动作。
        app.MapPost("/api/ai/optimization/sessions", async (
                StartOptimizationSessionRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var session = await service.StartOptimizationSessionAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, session.SessionId);
                return Results.Ok(session);
            })
            .Produces<OptimizationSession>()
            .RequireEngineer(AiAudit.OptimizationSessionStart)
            .WithIdempotency();

        app.MapGet("/api/ai/optimization/sessions", async (int? take, AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.ListOptimizationSessionsAsync(take, ct)))
            .Produces<IReadOnlyList<OptimizationSession>>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        app.MapGet("/api/ai/optimization/sessions/{id}", async (string id, AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.GetOptimizationSessionAsync(id, ct)))
            .Produces<OptimizationSession>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        app.MapPost("/api/ai/optimization/sessions/{id}/adopt", async (
                string id,
                OptimizationDecisionRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.AdoptOptimizationSessionAsync(id, request, context, ct));
            })
            .Produces<OptimizationAdoptionResult>()
            .RequireEngineer(AiAudit.OptimizationSessionAdopt)
            .WithIdempotency();

        app.MapPost("/api/ai/optimization/sessions/{id}/reject", async (
                string id,
                OptimizationDecisionRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.RejectOptimizationSessionAsync(id, request, context.User.Identity?.Name, ct));
            })
            .Produces<OptimizationSession>()
            .RequireEngineer(AiAudit.OptimizationSessionReject)
            .WithIdempotency();

        app.MapPost("/api/ai/root-cause/analyze", (
                RootCauseAnalysisRequest request,
                HttpContext context,
                AiApplicationService service) =>
            {
                var report = service.AnalyzeRootCause(request);
                AuditContext.SetTarget(context, report.ReportId);
                return Results.Ok(report);
            })
            .Produces<RootCauseReport>()
            .RequireEngineer(AiAudit.RootCauseAnalyze);

        app.MapGet("/api/ai/root-cause/{reportId}", (
                string reportId,
                AiApplicationService service) =>
            {
                var report = service.GetRootCauseReport(reportId);
                return report is null ? Results.NotFound() : Results.Ok(report);
            })
            .Produces<RootCauseReport>()
            .RequireEngineer(AiAudit.RootCauseRead);

        app.MapPost("/api/ai/root-cause/{reportId}/replay-verify", (
                string reportId,
                ReplayVerificationResult request,
                HttpContext context,
                AiApplicationService service) =>
            {
                var report = service.ApplyReplayVerification(reportId, request);
                if (report is null) return Results.NotFound();
                AuditContext.SetTarget(context, report.ReportId);
                return Results.Ok(report);
            })
            .Produces<RootCauseReport>()
            .RequireEngineer(AiAudit.RootCauseReplayVerify);

        app.MapPost("/api/ai/root-cause/{reportId}/confirm", (
                string reportId,
                RootCauseConfirmation request,
                HttpContext context,
                AiApplicationService service) =>
            {
                var report = service.ConfirmRootCause(reportId, request, context.User.Identity?.Name);
                if (report is null) return Results.NotFound();
                AuditContext.SetTarget(context, report.ReportId);
                return Results.Ok(report);
            })
            .Produces<RootCauseReport>()
            .RequireEngineer(AiAudit.RootCauseConfirm);

        app.MapPost("/api/ai/optimization/roi", (
                RoiOptimizationRequest request,
                AiApplicationService service) =>
                Results.Ok(service.OptimizeRoi(request)))
            .Produces<RoiOptimizationResult>()
            .RequireEngineer(AiAudit.OptimizationRoi);

        app.MapPost("/api/ai/solutions/propose", async (
                SolutionProposalRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var report = await service.ProposeSolutionAsync(request, ct);
                AuditContext.SetTarget(context, report.ProposalId);
                return Results.Ok(report);
            })
            .Produces<SolutionProposalReport>()
            .RequireEngineer(AiAudit.SolutionsPropose);

        // AI 自动生成检测方案全流程会话：样本质量分析 → 多目标拆解 → 算法推荐 → 迭代参数搜索与独立验证 → 影子运行/批准/回滚。
        app.MapPost("/api/ai/solutions/sessions", async (
                StartSolutionSessionRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var session = await service.StartSolutionSessionAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, session.SessionId);
                return Results.Ok(session);
            })
            .Produces<SolutionProposalSession>()
            .RequireEngineer(AiAudit.SolutionsSessionStart);

        app.MapGet("/api/ai/solutions/sessions", async (int? take, AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.ListSolutionSessionsAsync(take, ct)))
            .Produces<IReadOnlyList<SolutionProposalSession>>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        app.MapGet("/api/ai/solutions/sessions/{id}", async (string id, AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.GetSolutionSessionAsync(id, ct)))
            .Produces<SolutionProposalSession>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        app.MapPost("/api/ai/solutions/sessions/{id}/shadow", async (
                string id,
                StartSolutionShadowRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.StartSolutionShadowRunAsync(id, request, context.User.Identity?.Name, ct));
            })
            .Produces<ShadowValidationReport>()
            .RequireEngineer(AiAudit.SolutionsSessionShadow);

        app.MapPost("/api/ai/solutions/sessions/{id}/approve", async (
                string id,
                ApproveSolutionRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.ApproveSolutionAsync(id, request, context.User.Identity?.Name, ct));
            })
            .Produces<SolutionApprovalResult>()
            .RequireEngineer(AiAudit.SolutionsSessionApprove);

        app.MapPost("/api/ai/solutions/sessions/{id}/rollback", async (
                string id,
                RollbackSolutionRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.RollbackSolutionAsync(id, request, context.User.Identity?.Name, ct));
            })
            .Produces<SolutionProposalSession>()
            .RequireEngineer(AiAudit.SolutionsSessionRollback);

        app.MapPost("/api/ai/solutions/sessions/{id}/reject", async (
                string id,
                OptimizationDecisionRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.RejectSolutionAsync(id, request, context.User.Identity?.Name, ct));
            })
            .Produces<SolutionProposalSession>()
            .RequireEngineer(AiAudit.SolutionsSessionReject);

        app.MapGet("/api/ai/suggestions", async (int? take, AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.ListSuggestionsAsync(take, ct)))
            .Produces<IReadOnlyList<AiSuggestionSummary>>()
            .RequireEngineer(AiAudit.SuggestionsList);

        app.MapGet("/api/ai/suggestions/{id}", async (string id, AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.GetSuggestionAsync(id, ct)))
            .Produces<AiSuggestionRecord>()
            .RequireEngineer(AiAudit.SuggestionsRead);

        app.MapPost("/api/ai/suggestions/{id}/apply", async (
                string id,
                AiSuggestionApplyRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.ApplySuggestionAsync(id, context.User.Identity?.Name, request, ct));
            })
            .Produces<AiSuggestionRecord>()
            .RequireEngineer(AiAudit.SuggestionsApply);

        app.MapPost("/api/ai/suggestions/{id}/undo", async (
                string id,
                AiSuggestionUndoRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.UndoSuggestionAsync(id, context.User.Identity?.Name, request, ct));
            })
            .Produces<AiSuggestionUndoResult>()
            .RequireEngineer(AiAudit.SuggestionsUndo);

        app.MapPost("/api/ai/suggestions/{id}/reject", async (
                string id,
                AiSuggestionStatusRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.RejectSuggestionAsync(id, context.User.Identity?.Name, request, ct));
            })
            .Produces<AiSuggestionRecord>()
            .RequireEngineer(AiAudit.SuggestionsReject);

        // 工业安全边界：先生成修改计划，默认不执行；高危操作需审批；执行前自动创建版本；执行后自动回归。
        app.MapPost("/api/ai/plans", async (
                CreateAiModificationPlanRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var plan = await service.CreatePlanAsync(request, context.User, ct);
                AuditContext.SetTarget(context, plan.PlanId);
                return Results.Ok(plan);
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer(AiAudit.PlansCreate);

        app.MapPost("/api/ai/plans/from-suggestion/{suggestionId}", async (
                string suggestionId,
                CreatePlanFromSuggestionRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var plan = await service.CreatePlanFromSuggestionAsync(suggestionId, request, context.User, ct);
                AuditContext.SetTarget(context, plan.PlanId);
                return Results.Ok(plan);
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer(AiAudit.PlansCreateFromSuggestion);

        app.MapPost("/api/ai/plans/from-optimization/{sessionId}", async (
                string sessionId,
                CreatePlanFromOptimizationRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var plan = await service.CreatePlanFromOptimizationAsync(sessionId, request, context.User, ct);
                AuditContext.SetTarget(context, plan.PlanId);
                return Results.Ok(plan);
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer(AiAudit.PlansCreateFromOptimization);

        app.MapPost("/api/ai/plans/from-solution/{sessionId}", async (
                string sessionId,
                CreatePlanFromSolutionRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var plan = await service.CreatePlanFromSolutionAsync(sessionId, request, context.User, ct);
                AuditContext.SetTarget(context, plan.PlanId);
                return Results.Ok(plan);
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer(AiAudit.PlansCreateFromSolution);

        app.MapGet("/api/ai/plans", async (int? take, AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.ListPlansAsync(take, ct)))
            .Produces<IReadOnlyList<AiModificationPlan>>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        app.MapGet("/api/ai/plans/{id}", async (string id, AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.GetPlanAsync(id, ct)))
            .Produces<AiModificationPlan>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        app.MapPost("/api/ai/plans/{id}/execute", async (
                string id,
                ExecuteAiModificationPlanRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                var approvalId = context.Request.Headers[CriticalActionMiddleware.ApprovalHeader].FirstOrDefault();
                var outcome = await service.ExecutePlanAsync(id, request, context.User, approvalId, ct);
                return outcome.ApprovalRequired is not null
                    ? Results.Json(outcome.ApprovalRequired, statusCode: StatusCodes.Status202Accepted)
                    : Results.Ok(outcome.Plan);
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer(AiAudit.PlansExecute)
            .WithIdempotency();

        app.MapPost("/api/ai/plans/{id}/rollback", async (
                string id,
                RollbackAiModificationPlanRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                AuditContext.SetTarget(context, id);
                return Results.Ok(await service.RollbackPlanAsync(id, request, context.User, ct));
            })
            .Produces<AiModificationPlan>()
            .RequireEngineer(AiAudit.PlansRollback)
            .WithIdempotency();

        app.MapGet("/api/ai/audit/traces", async (int? take, AiApplicationService service, CancellationToken ct) =>
                Results.Ok(await service.ListAuditTracesAsync(take, ct)))
            .Produces<IReadOnlyList<AiInvocationTrace>>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        app.MapGet("/api/ai/audit/traces/{traceId}", async (string traceId, AiApplicationService service, CancellationToken ct) =>
            {
                var trace = await service.GetAuditTraceAsync(traceId, ct);
                return trace is null ? Results.NotFound() : Results.Ok(trace);
            })
            .Produces<AiInvocationTrace>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        // 只读调查型 Agent：串联追溯统计、Run 对比、节点耗时与审计变更，绝不直接修改任何配置。
        app.MapPost("/api/ai/investigate", async (
                AiInvestigationRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var report = await service.InvestigateAsync(request, context.User, ct);
                AuditContext.SetTarget(context, report.InvestigationId);
                return Results.Ok(report);
            })
            .Produces<AiInvestigationReport>()
            .RequireEngineer(AiAudit.Investigate);

        // 历史成功案例检索 (Case Memory)
        app.MapGet("/api/ai/cases", async (
                string? q,
                string? nodeType,
                int? take,
                AiApplicationService service,
                CancellationToken ct) =>
                Results.Ok(await service.SearchCasesAsync(q, nodeType, take, ct)))
            .Produces<IReadOnlyList<AiCaseMatchResult>>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        app.MapGet("/api/ai/cases/recommend", async (
                string? q,
                string? nodeType,
                int? take,
                AiApplicationService service,
                CancellationToken ct) =>
                Results.Ok(await service.RecommendCasesAsync(q, nodeType, take, ct)))
            .Produces<IReadOnlyList<AiCaseParameterRecommendation>>()
            .RequireAuthorization(AiAuthorization.EngineerPolicy);

        // LLM 约束工作流生成与重构（强制通过编译器校验，不直接修改现场工作流）
        app.MapPost("/api/ai/workflows/refactor", async (
                AiWorkflowRefactorRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.RefactorWorkflowAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.SuggestionId);
                return Results.Ok(result);
            })
            .Produces<AiWorkflowRefactorResult>()
            .RequireEngineer(AiAudit.WorkflowRefactor);

        // 光学调优 AI 顾问（只读推荐与诊断，绝不直接下发相机/光源硬件指令）
        app.MapPost("/api/ai/optical/recommend", async (
                OpticalAiRecommendRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.RecommendOpticalAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<OpticalAiRecommendResponse>()
            .RequireEngineer(AiAudit.OpticalRecommend);

        app.MapPost("/api/ai/optical/sessions/{sessionId}/diagnose", async (
                string sessionId,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.DiagnoseOpticalSessionAsync(sessionId, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<OpticalAiDiagnoseResponse>()
            .RequireEngineer(AiAudit.OpticalDiagnose);

        // 脚本引擎 AI 助手（仅返回候选源码/Diff/审查报告，不自动写入或自动批准）
        app.MapPost("/api/ai/scripts/generate", async (
                ScriptAiGenerateRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.GenerateScriptAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ScriptAiGenerateResponse>()
            .RequireEngineer(AiAudit.ScriptsGenerate);

        app.MapPost("/api/ai/scripts/fix", async (
                ScriptAiFixRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.FixScriptAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ScriptAiFixResponse>()
            .RequireEngineer(AiAudit.ScriptsFix);

        app.MapPost("/api/ai/scripts/review", async (
                ScriptAiReviewRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ReviewScriptAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ScriptAiReviewResponse>()
            .RequireEngineer(AiAudit.ScriptsReview);

        // 缺陷与模型治理 AI 评估（只读排序与风险评估，绝不自动激活模型或修改阈值）
        app.MapPost("/api/ai/defect/review-prioritize", async (
                DefectReviewPrioritizeRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.PrioritizeDefectReviewsAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.EvaluationId);
                return Results.Ok(result);
            })
            .Produces<DefectReviewPrioritizeResponse>()
            .RequireEngineer(AiAudit.DefectReviewPrioritize);

        app.MapPost("/api/ai/models/shadow-evaluate", async (
                ModelShadowEvaluateRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.EvaluateModelShadowAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.EvaluationId);
                return Results.Ok(result);
            })
            .Produces<ModelShadowEvaluateResponse>()
            .RequireEngineer(AiAudit.ModelsShadowEvaluate);

        app.MapPost("/api/ai/models/ground-truth-evaluate", async (
                ModelGroundTruthEvaluateRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.EvaluateModelGroundTruthAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.EvaluationId);
                return Results.Ok(result);
            })
            .Produces<ModelGroundTruthEvaluateResponse>()
            .RequireEngineer(AiAudit.ModelsShadowEvaluate);

        // SPC 趋势异常归因与根因排查联动（只读分析）
        app.MapPost("/api/ai/spc/explain", async (
                SpcAiExplainRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainSpcAsync(request, context.User.Identity?.Name, ct);
                AuditContext.SetTarget(context, result.ExplanationId);
                return Results.Ok(result);
            })
            .Produces<SpcAiExplainResponse>()
            .RequireEngineer(AiAudit.SpcExplain);

        // 标定向导 AI 误差诊断与补采引导（只读，不自动采图或覆盖资产）
        app.MapPost("/api/ai/calibration/diagnose", async (
                CalibrationAiDiagnoseRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.DiagnoseCalibrationAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.SessionId);
                return Results.Ok(result);
            })
            .Produces<CalibrationAiDiagnoseResponse>()
            .RequireEngineer(AiAudit.CalibrationDiagnose);

        // 计量与 MSA/GR&R AI 结论摘要（只读分析）
        app.MapPost("/api/ai/metrology/studies/{studyId}/explain", async (
                string studyId,
                MetrologyAiExplainRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainMetrologyStudyAsync(studyId, request, context.User, ct);
                AuditContext.SetTarget(context, result.ExplanationId);
                return Results.Ok(result);
            })
            .Produces<MetrologyAiExplainResponse>()
            .RequireEngineer(AiAudit.MetrologyExplain);

        // 产线智能交接班摘要与告警降噪聚合（只读，不自动写入备注或确认报警）
        app.MapPost("/api/ai/operations/handoff-summary", async (
                HandoffSummaryRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.GenerateHandoffSummaryAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.SummaryId);
                return Results.Ok(result);
            })
            .Produces<HandoffSummaryResponse>()
            .RequireAuthorization(AiAuthorization.ResultsReadPolicy)
            .WithServiceUsageAudit(AiAudit.OperationsHandoffSummary);

        app.MapPost("/api/ai/operations/alarms/correlate", async (
                AlarmCorrelateRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.CorrelateAlarmsAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.CorrelationId);
                return Results.Ok(result);
            })
            .Produces<AlarmCorrelateResponse>()
            .RequireAuthorization(AiAuthorization.ResultsReadPolicy)
            .WithServiceUsageAudit(AiAudit.OperationsAlarmsCorrelate);

        // 相机与硬件同步调试 AI 诊断（只读，不下发网卡或相机命令）
        app.MapPost("/api/ai/camera-sync/groups/{groupId}/diagnose", async (
                string groupId,
                CameraSyncAiDiagnoseRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.DiagnoseCameraSyncGroupAsync(groupId, request, context.User, ct);
                AuditContext.SetTarget(context, result.DiagnosisId);
                return Results.Ok(result);
            })
            .Produces<CameraSyncAiDiagnoseResponse>()
            .RequireEngineer(AiAudit.CameraSyncDiagnose);

        // 升级兼容性 AI 解读（只读预检与报告解读，不自动执行迁移）
        app.MapPost("/api/ai/upgrade/explain", async (
                UpgradeAiExplainRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainUpgradeAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<UpgradeAiExplainResponse>()
            .RequireAdministrator(AiAudit.UpgradeExplain);

        // 部署预检与现场诊断摘要 AI 解读（只读）
        app.MapPost("/api/ai/diagnostics/preflight-explain", async (
                PreflightAiExplainRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainPreflightAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<DiagnosticsAiExplainResponse>()
            .RequireEngineer(AiAudit.DiagnosticsPreflightExplain);

        app.MapPost("/api/ai/diagnostics/center-explain", async (
                CenterDiagnosticsAiExplainRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainDiagnosticsCenterAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<DiagnosticsAiExplainResponse>()
            .RequireEngineer(AiAudit.DiagnosticsCenterExplain);

        // 配方发布与产线切换风险评估（只读）
        app.MapPost("/api/ai/delivery/preflight-risk", async (
                DeliveryRiskEvaluateRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.EvaluateDeliveryPreflightRiskAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<DeliveryRiskEvaluateResponse>()
            .RequireEngineer(AiAudit.DeliveryPreflightRisk);

        // 验收报告摘要与插件基准性能退化解读（只读）
        app.MapPost("/api/ai/acceptance/summarize", async (
                AcceptanceSummaryAiRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.SummarizeAcceptanceAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<AcceptanceSummaryAiResponse>()
            .RequireEngineer(AiAudit.AcceptanceSummarize);

        app.MapPost("/api/ai/plugins/benchmark-explain", async (
                BenchmarkExplainAiRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainBenchmarksAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<BenchmarkExplainAiResponse>()
            .RequireEngineer(AiAudit.PluginsBenchmarkExplain);

        // 机器人/工位握手只读诊断（绝不触发运动或设备 ACK）
        app.MapPost("/api/ai/devices/handshake-diagnose", async (
                HandshakeAiDiagnoseRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.DiagnoseHandshakeAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<HandshakeAiDiagnoseResponse>()
            .RequireEngineer(AiAudit.DevicesHandshakeDiagnose);

        // 媒体库与数据集质量体检（只读）
        app.MapPost("/api/ai/datasets/health-check", async (
                DatasetHealthCheckRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.CheckDatasetHealthAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<DatasetHealthCheckResponse>()
            .RequireEngineer(AiAudit.DatasetsHealthCheck);

        // OCR 规则推导与模板/模型资产清理影响评估（只读）
        app.MapPost("/api/ai/ocr/suggest-rules", async (
                OcrRuleSuggestRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.SuggestOcrRulesAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<OcrRuleSuggestResponse>()
            .RequireEngineer(AiAudit.OcrSuggestRules);

        app.MapPost("/api/ai/templates/gc-explain", async (
                TemplateGcExplainRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainAssetGcAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<TemplateGcExplainResponse>()
            .RequireEngineer(AiAudit.TemplatesGcExplain);

        // 离线回放与影子运行分歧 AI 分析（只读）
        app.MapPost("/api/ai/shadow/explain-disagreements", async (
                ShadowDisagreementExplainRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainShadowDisagreementsAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ShadowDisagreementExplainResponse>()
            .RequireEngineer(AiAudit.ShadowExplainDisagreements);

        // 安全审计与高危审批上下文 AI 辅助（严格只读，绝不自动审批/拒绝）
        app.MapPost("/api/ai/security/audit-explain", async (
                SecurityAuditExplainRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainSecurityAuditAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<SecurityAuditExplainResponse>()
            .RequireAdministrator(AiAudit.SecurityAuditExplain);

        app.MapPost("/api/ai/security/approval-context", async (
                ApprovalContextExplainRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.ExplainApprovalContextAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<ApprovalContextExplainResponse>()
            .RequireEngineer(AiAudit.SecurityApprovalContext);

        // 工程模板与可复用子流程模块 AI 推荐（只读）
        app.MapPost("/api/ai/templates/recommend", async (
                TemplateRecommendRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.RecommendTemplatesAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<TemplateRecommendResponse>()
            .RequireEngineer(AiAudit.TemplatesRecommend);

        // 告警通知聚合摘要草稿生成（只读，不自动外发 HTTP 通知）
        app.MapPost("/api/ai/notifications/summarize", async (
                NotificationSummarizeRequest? request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.SummarizeNotificationsAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.AuditTraceId);
                return Results.Ok(result);
            })
            .Produces<NotificationSummarizeResponse>()
            .RequireAuthorization(AiAuthorization.ResultsReadPolicy)
            .WithServiceUsageAudit(AiAudit.NotificationsSummarize);

        // 将已验证有效的 AI 建议/修改计划/排查结论脱敏沉淀至 Case Memory
        app.MapPost("/api/ai/cases/promote", async (
                PromoteAiCaseRequest request,
                HttpContext context,
                AiApplicationService service,
                CancellationToken ct) =>
            {
                var result = await service.PromoteCaseAsync(request, context.User, ct);
                AuditContext.SetTarget(context, result.CaseId);
                return Results.Ok(result);
            })
            .Produces<PromoteAiCaseResponse>()
            .RequireEngineer(AiAudit.CasesPromote);

        return app;
    }
}
