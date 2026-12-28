using System.Security.Claims;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.RootCause;
using VisionStudio.AI.Workflow;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Security;
using VisionStudio.Api.Shadow;
using VisionStudio.Engine.Runtime;
using VisionStudio.Optimization;

namespace VisionStudio.Api.Modules.AI;

internal sealed class AiApplicationService(
    AiValidator validator,
    AiAssistantService assistant,
    NodeTuningAdvisorRegistry advisors,
    OptimizationSessionService optimizationSessions,
    RootCauseAnalysisService rootCause,
    OfflineReplayService replay,
    MediaLibraryService media,
    VisionWorkflowCompiler compiler,
    SolutionProposalSessionService solutionSessions,
    AiModificationPlanService plans,
    AiInvocationAuditStore auditStore,
    AiInvestigationAgentService investigationAgent,
    AiCaseMemoryStore caseMemory,
    AiWorkflowRefactorService workflowRefactor,
    OpticalAiAdvisorService opticalAdvisor,
    ScriptAiAssistantService scriptAssistant,
    GovernanceAiService governance,
    SpcAiAnalysisService spcAnalysis,
    CalibrationAiAdvisorService calibrationAdvisor,
    MetrologyAiService metrology,
    OperationsAiService operations,
    CameraSyncAiService cameraSync,
    UpgradeCompatibilityAiService upgradeCompatibility,
    FieldDiagnosticsAiService fieldDiagnostics,
    DeliveryRiskAiService deliveryRisk,
    AcceptanceBenchmarkAiService acceptanceBenchmark,
    RobotHandshakeAiService robotHandshake,
    DatasetMediaAiService datasetMedia,
    TemplateOcrAiService templateOcr,
    ReplayShadowAiService replayShadow,
    SecurityGovernanceAiService securityGovernance,
    TemplateModuleAiService templateModule,
    NotificationAiService notification,
    AiCasePromotionService casePromotion,
    TaskStatusService tasks)
{
    public Task<AiStatusResult> GetStatusAsync(CancellationToken ct)
        => assistant.GetStatusAsync(ct);

    public Task<CircleDiagnosticResponse> DiagnoseCircleAsync(CircleDiagnosticRequest request, string? actor, CancellationToken ct)
        => assistant.DiagnoseCircleAsync(request, actor, ct);

    public IReadOnlyList<NodeDiagnosisAdvisorDescriptor> ListDiagnosticAdvisors()
        => advisors.Descriptors;

    public Task<NodeDiagnosisResponse> DiagnoseNodeAsync(NodeDiagnosisRequest request, string? actor, CancellationToken ct)
        => assistant.DiagnoseNodeAsync(request, actor, ct);

    public Task<WorkflowDraftResult> DraftWorkflowAsync(WorkflowDraftRequest request, string? actor, CancellationToken ct)
        => assistant.DraftWorkflowAsync(request, actor, ct);

    public WorkflowValidateResult ValidateWorkflow(WorkflowValidateRequest request)
    {
        var workflow = validator.ValidateWorkflowRequest(request);
        return assistant.ValidateWorkflow(workflow);
    }

    public OptimizationPlan PlanOptimization(OptimizationPlanRequest request)
        => assistant.PlanOptimization(request);

    public Task<OptimizationRankResponse> RankOptimizationAsync(OptimizationRankRequest request, string? actor, CancellationToken ct)
        => assistant.RankOptimizationAsync(request, actor, ct);

    public Task<OptimizationSession> StartOptimizationSessionAsync(StartOptimizationSessionRequest request, string? actor, CancellationToken ct)
        => optimizationSessions.StartAsync(request, actor, ct);

    public Task<IReadOnlyList<OptimizationSession>> ListOptimizationSessionsAsync(int? take, CancellationToken ct)
        => optimizationSessions.ListAsync(take ?? 50, ct);

    public Task<OptimizationSession> GetOptimizationSessionAsync(string id, CancellationToken ct)
        => optimizationSessions.GetAsync(id, ct);

    public Task<OptimizationAdoptionResult> AdoptOptimizationSessionAsync(
        string id,
        OptimizationDecisionRequest? request,
        HttpContext context,
        CancellationToken ct)
    {
        var actor = context.User.Identity?.Name;
        return tasks.TrackAsync("ai.optimization.adopt", context, id, () => optimizationSessions.AdoptAsync(id, request, actor, ct), ct);
    }

    public Task<OptimizationSession> RejectOptimizationSessionAsync(string id, OptimizationDecisionRequest? request, string? actor, CancellationToken ct)
        => optimizationSessions.RejectAsync(id, request, actor, ct);

    public RootCauseReport AnalyzeRootCause(RootCauseAnalysisRequest request)
        => rootCause.Analyze(request);

    public RootCauseReport? GetRootCauseReport(string reportId)
        => rootCause.GetReport(reportId);

    public RootCauseReport? ApplyReplayVerification(string reportId, ReplayVerificationResult request)
        => rootCause.ApplyReplayVerification(reportId, request);

    public RootCauseReport? ConfirmRootCause(string reportId, RootCauseConfirmation request, string? actor)
    {
        var confirmed = string.IsNullOrWhiteSpace(request.ConfirmedBy)
            ? request with { ConfirmedBy = actor }
            : request;
        return rootCause.ConfirmSuspect(reportId, confirmed);
    }

    public RoiOptimizationResult OptimizeRoi(RoiOptimizationRequest request)
        => RoiOptimizationService.Optimize(request);

    public Task<SolutionProposalReport> ProposeSolutionAsync(SolutionProposalRequest request, CancellationToken ct)
    {
        var hasImages = request.Samples.Any(s => !string.IsNullOrWhiteSpace(s.ImageRef));
        var sampleRunner = hasImages ? new RealImageSolutionSampleRunner(replay, media) : null;
        IReadOnlyList<string> ValidateWf(WorkflowDefinition wf)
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
        var pipeline = new SolutionProposalPipeline(sampleRunner, ValidateWf);
        return pipeline.ProposeAsync(request, ct);
    }

    public Task<SolutionProposalSession> StartSolutionSessionAsync(StartSolutionSessionRequest request, string? actor, CancellationToken ct)
        => solutionSessions.StartSessionAsync(request, actor, ct);

    public Task<IReadOnlyList<SolutionProposalSession>> ListSolutionSessionsAsync(int? take, CancellationToken ct)
        => solutionSessions.ListAsync(take ?? 50, ct);

    public Task<SolutionProposalSession> GetSolutionSessionAsync(string id, CancellationToken ct)
        => solutionSessions.GetAsync(id, ct);

    public Task<ShadowValidationReport> StartSolutionShadowRunAsync(string id, StartSolutionShadowRequest? request, string? actor, CancellationToken ct)
        => solutionSessions.StartShadowRunAsync(id, request ?? new StartSolutionShadowRequest(), actor, ct);

    public Task<SolutionApprovalResult> ApproveSolutionAsync(string id, ApproveSolutionRequest? request, string? actor, CancellationToken ct)
        => solutionSessions.ApproveAsync(id, request ?? new ApproveSolutionRequest(), actor, ct);

    public Task<SolutionProposalSession> RollbackSolutionAsync(string id, RollbackSolutionRequest? request, string? actor, CancellationToken ct)
        => solutionSessions.RollbackAsync(id, request ?? new RollbackSolutionRequest(), actor, ct);

    public Task<SolutionProposalSession> RejectSolutionAsync(string id, OptimizationDecisionRequest? request, string? actor, CancellationToken ct)
        => solutionSessions.RejectAsync(id, request?.Note, actor, ct);

    public Task<IReadOnlyList<AiSuggestionSummary>> ListSuggestionsAsync(int? take, CancellationToken ct)
        => assistant.ListSuggestionsAsync(take ?? 100, ct);

    public Task<AiSuggestionRecord> GetSuggestionAsync(string id, CancellationToken ct)
        => assistant.GetSuggestionAsync(id, ct);

    public Task<AiSuggestionRecord> ApplySuggestionAsync(string id, string? actor, AiSuggestionApplyRequest? request, CancellationToken ct)
        => assistant.ApplySuggestionAsync(id, actor, request, ct);

    public Task<AiSuggestionUndoResult> UndoSuggestionAsync(string id, string? actor, AiSuggestionUndoRequest? request, CancellationToken ct)
        => assistant.UndoSuggestionAsync(id, actor, request, ct);

    public Task<AiSuggestionRecord> RejectSuggestionAsync(string id, string? actor, AiSuggestionStatusRequest? request, CancellationToken ct)
        => assistant.RejectSuggestionAsync(id, actor, request?.Note, ct);

    public Task<AiModificationPlan> CreatePlanAsync(CreateAiModificationPlanRequest request, ClaimsPrincipal user, CancellationToken ct)
        => plans.CreatePlanAsync(request, user, ct);

    public Task<AiModificationPlan> CreatePlanFromSuggestionAsync(string suggestionId, CreatePlanFromSuggestionRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => plans.CreatePlanFromSuggestionAsync(suggestionId, request, user, ct);

    public Task<AiModificationPlan> CreatePlanFromOptimizationAsync(string sessionId, CreatePlanFromOptimizationRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => plans.CreatePlanFromOptimizationAsync(sessionId, request, user, ct);

    public Task<AiModificationPlan> CreatePlanFromSolutionAsync(string sessionId, CreatePlanFromSolutionRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => plans.CreatePlanFromSolutionAsync(sessionId, request, user, ct);

    public Task<IReadOnlyList<AiModificationPlan>> ListPlansAsync(int? take, CancellationToken ct)
        => plans.ListAsync(take ?? 50, ct);

    public Task<AiModificationPlan> GetPlanAsync(string id, CancellationToken ct)
        => plans.GetAsync(id, ct);

    public async Task<AiPlanExecutionOutcome> ExecutePlanAsync(
        string id,
        ExecuteAiModificationPlanRequest? request,
        ClaimsPrincipal user,
        string? approvalId,
        CancellationToken ct)
    {
        try
        {
            var executed = await plans.ExecutePlanAsync(id, request, user, approvalId, ct);
            return new AiPlanExecutionOutcome(executed, null);
        }
        catch (AiApprovalRequiredException ex)
        {
            return new AiPlanExecutionOutcome(
                null,
                new CriticalActionApprovalRequired(
                    ex.ApprovalId,
                    ex.ActionId,
                    ex.Target,
                    "Pending",
                    nameof(CriticalActionMode.Approve),
                    ex.Message,
                    null,
                    ex.ApproverCapability));
        }
    }

    public Task<AiModificationPlan> RollbackPlanAsync(string id, RollbackAiModificationPlanRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => plans.RollbackPlanAsync(id, request, user, ct);

    public Task<IReadOnlyList<AiInvocationTrace>> ListAuditTracesAsync(int? take, CancellationToken ct)
        => auditStore.ListAsync(take ?? 100, ct);

    public Task<AiInvocationTrace?> GetAuditTraceAsync(string traceId, CancellationToken ct)
        => auditStore.GetAsync(traceId, ct);

    public Task<AiInvestigationReport> InvestigateAsync(AiInvestigationRequest request, ClaimsPrincipal user, CancellationToken ct)
        => investigationAgent.InvestigateAsync(request, user, ct);

    public Task<IReadOnlyList<AiCaseMatchResult>> SearchCasesAsync(string? q, string? nodeType, int? take, CancellationToken ct)
    {
        var types = validator.NormalizeNodeTypes(nodeType);
        return caseMemory.SearchAsync(q, types, take ?? 20, ct);
    }

    public Task<IReadOnlyList<AiCaseParameterRecommendation>> RecommendCasesAsync(string? q, string? nodeType, int? take, CancellationToken ct)
    {
        var types = validator.NormalizeNodeTypes(nodeType);
        return caseMemory.RecommendFromHistoryAsync(q, types, take ?? 5, ct);
    }

    public Task<AiWorkflowRefactorResult> RefactorWorkflowAsync(AiWorkflowRefactorRequest request, ClaimsPrincipal user, CancellationToken ct)
        => workflowRefactor.RefactorAsync(request, user, ct);

    public Task<OpticalAiRecommendResponse> RecommendOpticalAsync(OpticalAiRecommendRequest request, string? actor, CancellationToken ct)
        => opticalAdvisor.RecommendAsync(request, actor, ct);

    public Task<OpticalAiDiagnoseResponse> DiagnoseOpticalSessionAsync(string sessionId, string? actor, CancellationToken ct)
        => opticalAdvisor.DiagnoseSessionAsync(sessionId, actor, ct);

    public Task<ScriptAiGenerateResponse> GenerateScriptAsync(ScriptAiGenerateRequest request, ClaimsPrincipal user, CancellationToken ct)
        => scriptAssistant.GenerateAsync(request, user, ct);

    public Task<ScriptAiFixResponse> FixScriptAsync(ScriptAiFixRequest request, ClaimsPrincipal user, CancellationToken ct)
        => scriptAssistant.FixAsync(request, user, ct);

    public Task<ScriptAiReviewResponse> ReviewScriptAsync(ScriptAiReviewRequest request, ClaimsPrincipal user, CancellationToken ct)
        => scriptAssistant.ReviewAsync(request, user, ct);

    public Task<DefectReviewPrioritizeResponse> PrioritizeDefectReviewsAsync(DefectReviewPrioritizeRequest request, ClaimsPrincipal user, CancellationToken ct)
        => governance.PrioritizeDefectReviewsAsync(request, user, ct);

    public Task<ModelShadowEvaluateResponse> EvaluateModelShadowAsync(ModelShadowEvaluateRequest request, ClaimsPrincipal user, CancellationToken ct)
        => governance.EvaluateModelShadowAsync(request, user, ct);

    public Task<ModelGroundTruthEvaluateResponse> EvaluateModelGroundTruthAsync(ModelGroundTruthEvaluateRequest request, ClaimsPrincipal user, CancellationToken ct)
        => governance.EvaluateModelsAgainstGroundTruthAsync(request, user, ct);

    public Task<SpcAiExplainResponse> ExplainSpcAsync(SpcAiExplainRequest request, string? actor, CancellationToken ct)
        => spcAnalysis.ExplainAsync(request, actor, ct);

    public Task<CalibrationAiDiagnoseResponse> DiagnoseCalibrationAsync(CalibrationAiDiagnoseRequest request, ClaimsPrincipal user, CancellationToken ct)
        => calibrationAdvisor.DiagnoseAsync(request, user, ct);

    public Task<MetrologyAiExplainResponse> ExplainMetrologyStudyAsync(string studyId, MetrologyAiExplainRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => metrology.ExplainStudyAsync(studyId, request, user, ct);

    public Task<HandoffSummaryResponse> GenerateHandoffSummaryAsync(HandoffSummaryRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => operations.GenerateHandoffSummaryAsync(request ?? new HandoffSummaryRequest(), user, ct);

    public Task<AlarmCorrelateResponse> CorrelateAlarmsAsync(AlarmCorrelateRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => operations.CorrelateAlarmsAsync(request ?? new AlarmCorrelateRequest(), user, ct);

    public Task<CameraSyncAiDiagnoseResponse> DiagnoseCameraSyncGroupAsync(string groupId, CameraSyncAiDiagnoseRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => cameraSync.DiagnoseGroupAsync(groupId, request, user, ct);

    public Task<UpgradeAiExplainResponse> ExplainUpgradeAsync(UpgradeAiExplainRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => upgradeCompatibility.ExplainAsync(request ?? new UpgradeAiExplainRequest(), user, ct);

    public Task<DiagnosticsAiExplainResponse> ExplainPreflightAsync(PreflightAiExplainRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => fieldDiagnostics.ExplainPreflightAsync(request ?? new PreflightAiExplainRequest(), user, ct);

    public Task<DiagnosticsAiExplainResponse> ExplainDiagnosticsCenterAsync(CenterDiagnosticsAiExplainRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => fieldDiagnostics.ExplainCenterSummaryAsync(request ?? new CenterDiagnosticsAiExplainRequest(), user, ct);

    public Task<DeliveryRiskEvaluateResponse> EvaluateDeliveryPreflightRiskAsync(DeliveryRiskEvaluateRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => deliveryRisk.EvaluateAsync(request ?? new DeliveryRiskEvaluateRequest(), user, ct);

    public Task<AcceptanceSummaryAiResponse> SummarizeAcceptanceAsync(AcceptanceSummaryAiRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => acceptanceBenchmark.SummarizeAcceptanceAsync(request ?? new AcceptanceSummaryAiRequest(), user, ct);

    public Task<BenchmarkExplainAiResponse> ExplainBenchmarksAsync(BenchmarkExplainAiRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => acceptanceBenchmark.ExplainBenchmarksAsync(request ?? new BenchmarkExplainAiRequest(), user, ct);

    public Task<HandshakeAiDiagnoseResponse> DiagnoseHandshakeAsync(HandshakeAiDiagnoseRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => robotHandshake.DiagnoseAsync(request ?? new HandshakeAiDiagnoseRequest(), user, ct);

    public Task<DatasetHealthCheckResponse> CheckDatasetHealthAsync(DatasetHealthCheckRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => datasetMedia.CheckHealthAsync(request ?? new DatasetHealthCheckRequest(), user, ct);

    public Task<OcrRuleSuggestResponse> SuggestOcrRulesAsync(OcrRuleSuggestRequest request, ClaimsPrincipal user, CancellationToken ct)
        => templateOcr.SuggestOcrRulesAsync(request, user, ct);

    public Task<TemplateGcExplainResponse> ExplainAssetGcAsync(TemplateGcExplainRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => templateOcr.ExplainAssetGcAsync(request ?? new TemplateGcExplainRequest("Template"), user, ct);

    public Task<ShadowDisagreementExplainResponse> ExplainShadowDisagreementsAsync(ShadowDisagreementExplainRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => replayShadow.ExplainShadowDisagreementsAsync(request ?? new ShadowDisagreementExplainRequest(), user, ct);

    public Task<SecurityAuditExplainResponse> ExplainSecurityAuditAsync(SecurityAuditExplainRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => securityGovernance.ExplainAuditAsync(request ?? new SecurityAuditExplainRequest(), user, ct);

    public Task<ApprovalContextExplainResponse> ExplainApprovalContextAsync(ApprovalContextExplainRequest request, ClaimsPrincipal user, CancellationToken ct)
        => securityGovernance.ExplainApprovalContextAsync(request, user, ct);

    public Task<TemplateRecommendResponse> RecommendTemplatesAsync(TemplateRecommendRequest request, ClaimsPrincipal user, CancellationToken ct)
        => templateModule.RecommendAsync(request, user, ct);

    public Task<NotificationSummarizeResponse> SummarizeNotificationsAsync(NotificationSummarizeRequest? request, ClaimsPrincipal user, CancellationToken ct)
        => notification.SummarizeAsync(request ?? new NotificationSummarizeRequest(), user, ct);

    public Task<PromoteAiCaseResponse> PromoteCaseAsync(PromoteAiCaseRequest request, ClaimsPrincipal user, CancellationToken ct)
        => casePromotion.PromoteAsync(request, user, ct);
}
