namespace VisionStudio.Api.Modules.AI;

public static class AiAudit
{
    public const string Resource = "ai";

    public static readonly ApiAuditDefinition Status = new("ai.status", Resource);
    public static readonly ApiAuditDefinition DiagnoseCircle = new("ai.diagnose.circle", Resource);
    public static readonly ApiAuditDefinition DiagnoseNode = new("ai.diagnose.node", Resource);
    public static readonly ApiAuditDefinition WorkflowDraft = new("ai.workflow.draft", Resource);
    public static readonly ApiAuditDefinition WorkflowValidate = new("ai.workflow.validate", Resource);
    public static readonly ApiAuditDefinition WorkflowRefactor = new("ai.workflow.refactor", Resource);

    public static readonly ApiAuditDefinition OptimizationPlan = new("ai.optimization.plan", Resource);
    public static readonly ApiAuditDefinition OptimizationRank = new("ai.optimization.rank", Resource);
    public static readonly ApiAuditDefinition OptimizationRoi = new("ai.optimization.roi", Resource);
    public static readonly ApiAuditDefinition OptimizationSessionStart = new("ai.optimization.session.start", Resource);
    public static readonly ApiAuditDefinition OptimizationSessionAdopt = new("ai.optimization.session.adopt", Resource);
    public static readonly ApiAuditDefinition OptimizationSessionReject = new("ai.optimization.session.reject", Resource);

    public static readonly ApiAuditDefinition RootCauseAnalyze = new("ai.root_cause.analyze", Resource);
    public static readonly ApiAuditDefinition RootCauseRead = new("ai.root_cause.read", Resource);
    public static readonly ApiAuditDefinition RootCauseReplayVerify = new("ai.root_cause.replay_verify", Resource);
    public static readonly ApiAuditDefinition RootCauseConfirm = new("ai.root_cause.confirm", Resource);

    public static readonly ApiAuditDefinition SolutionsPropose = new("ai.solutions.propose", Resource);
    public static readonly ApiAuditDefinition SolutionsSessionStart = new("ai.solutions.session.start", Resource);
    public static readonly ApiAuditDefinition SolutionsSessionShadow = new("ai.solutions.session.shadow", Resource);
    public static readonly ApiAuditDefinition SolutionsSessionApprove = new("ai.solutions.session.approve", Resource);
    public static readonly ApiAuditDefinition SolutionsSessionRollback = new("ai.solutions.session.rollback", Resource);
    public static readonly ApiAuditDefinition SolutionsSessionReject = new("ai.solutions.session.reject", Resource);

    public static readonly ApiAuditDefinition SuggestionsList = new("ai.suggestions.list", Resource);
    public static readonly ApiAuditDefinition SuggestionsRead = new("ai.suggestions.read", Resource);
    public static readonly ApiAuditDefinition SuggestionsApply = new("ai.suggestions.apply", Resource);
    public static readonly ApiAuditDefinition SuggestionsUndo = new("ai.suggestions.undo", Resource);
    public static readonly ApiAuditDefinition SuggestionsReject = new("ai.suggestions.reject", Resource);

    public static readonly ApiAuditDefinition PlansCreate = new("ai.plans.create", Resource);
    public static readonly ApiAuditDefinition PlansCreateFromSuggestion = new("ai.plans.create.from-suggestion", Resource);
    public static readonly ApiAuditDefinition PlansCreateFromOptimization = new("ai.plans.create.from-optimization", Resource);
    public static readonly ApiAuditDefinition PlansCreateFromSolution = new("ai.plans.create.from-solution", Resource);
    public static readonly ApiAuditDefinition PlansExecute = new("ai.plans.execute", Resource);
    public static readonly ApiAuditDefinition PlansRollback = new("ai.plans.rollback", Resource);

    public static readonly ApiAuditDefinition Investigate = new("ai.investigate", Resource);
    public static readonly ApiAuditDefinition OpticalRecommend = new("ai.optical.recommend", Resource);
    public static readonly ApiAuditDefinition OpticalDiagnose = new("ai.optical.diagnose", Resource);
    public static readonly ApiAuditDefinition ScriptsGenerate = new("ai.scripts.generate", Resource);
    public static readonly ApiAuditDefinition ScriptsFix = new("ai.scripts.fix", Resource);
    public static readonly ApiAuditDefinition ScriptsReview = new("ai.scripts.review", Resource);
    public static readonly ApiAuditDefinition DefectReviewPrioritize = new("ai.defect.review_prioritize", Resource);
    public static readonly ApiAuditDefinition ModelsShadowEvaluate = new("ai.models.shadow_evaluate", Resource);
    public static readonly ApiAuditDefinition SpcExplain = new("ai.spc.explain", Resource);
    public static readonly ApiAuditDefinition CalibrationDiagnose = new("ai.calibration.diagnose", Resource);
    public static readonly ApiAuditDefinition MetrologyExplain = new("ai.metrology.explain", Resource);
    public static readonly ApiAuditDefinition OperationsHandoffSummary = new("ai.operations.handoff_summary", Resource);
    public static readonly ApiAuditDefinition OperationsAlarmsCorrelate = new("ai.operations.alarms_correlate", Resource);
    public static readonly ApiAuditDefinition CameraSyncDiagnose = new("ai.camera_sync.diagnose", Resource);
    public static readonly ApiAuditDefinition UpgradeExplain = new("ai.upgrade.explain", Resource);
    public static readonly ApiAuditDefinition DiagnosticsPreflightExplain = new("ai.diagnostics.preflight_explain", Resource);
    public static readonly ApiAuditDefinition DiagnosticsCenterExplain = new("ai.diagnostics.center_explain", Resource);
    public static readonly ApiAuditDefinition DeliveryPreflightRisk = new("ai.delivery.preflight_risk", Resource);
    public static readonly ApiAuditDefinition AcceptanceSummarize = new("ai.acceptance.summarize", Resource);
    public static readonly ApiAuditDefinition PluginsBenchmarkExplain = new("ai.plugins.benchmark_explain", Resource);
    public static readonly ApiAuditDefinition DevicesHandshakeDiagnose = new("ai.devices.handshake_diagnose", Resource);
    public static readonly ApiAuditDefinition DatasetsHealthCheck = new("ai.datasets.health_check", Resource);
    public static readonly ApiAuditDefinition OcrSuggestRules = new("ai.ocr.suggest_rules", Resource);
    public static readonly ApiAuditDefinition TemplatesGcExplain = new("ai.templates.gc_explain", Resource);
    public static readonly ApiAuditDefinition ShadowExplainDisagreements = new("ai.shadow.explain_disagreements", Resource);
    public static readonly ApiAuditDefinition SecurityAuditExplain = new("ai.security.audit_explain", Resource);
    public static readonly ApiAuditDefinition SecurityApprovalContext = new("ai.security.approval_context", Resource);
    public static readonly ApiAuditDefinition TemplatesRecommend = new("ai.templates.recommend", Resource);
    public static readonly ApiAuditDefinition NotificationsSummarize = new("ai.notifications.summarize", Resource);
    public static readonly ApiAuditDefinition CasesPromote = new("ai.cases.promote", Resource);
}
