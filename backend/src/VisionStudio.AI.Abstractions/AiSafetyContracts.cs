using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.AI.Abstractions;

/// <summary>AI 修改计划状态（默认只生成计划，不直接执行）。</summary>
public static class AiPlanStatuses
{
    public const string Planned = "Planned";
    public const string PendingApproval = "PendingApproval";
    public const string Approved = "Approved";
    public const string Executed = "Executed";
    public const string RolledBack = "RolledBack";
    public const string Rejected = "Rejected";
    public const string Failed = "Failed";
}

/// <summary>AI 修改涉及的安全域分类。</summary>
public static class AiSafetyDomains
{
    public const string OfflineAlgorithm = "OfflineAlgorithm";
    public const string JudgmentThreshold = "JudgmentThreshold";
    public const string Calibration = "Calibration";
    public const string ProductionRun = "ProductionRun";
    public const string DataDeletion = "DataDeletion";
    public const string DeviceConfig = "DeviceConfig";
}

/// <summary>AI 修改风险等级。</summary>
public static class AiRiskLevels
{
    public const string Low = "Low";
    public const string Medium = "Medium";
    public const string High = "High";
    public const string Critical = "Critical";
}

/// <summary>单条结构化参数变更条目。</summary>
public sealed record AiStructuredParameterChange(
    string ChangeId,
    string NodeId,
    string NodeType,
    string? NodeLabel,
    string Parameter,
    JsonElement? BeforeValue,
    JsonElement? AfterValue,
    string ChangeType,
    string RiskLevel,
    string SafetyDomain,
    string Reason,
    IReadOnlyList<string> AffectedNodeIds);

/// <summary>修改计划的汇总影响范围。</summary>
public sealed record AiPlanImpactScope(
    IReadOnlyList<string> AffectedNodeIds,
    IReadOnlyList<string> DownstreamNodeIds,
    IReadOnlyList<string> AffectedDomains,
    string? AffectedWorkflowId,
    string? AffectedJobId,
    string HighestRiskLevel,
    bool TouchesProduction,
    bool TouchesCalibration,
    bool TouchesDataDeletion,
    bool TouchesJudgmentThresholds,
    bool RequiresApproval,
    string? RequiredCriticalActionId,
    string? RequiredCapability,
    string Summary);

/// <summary>统一回归验收状态。</summary>
public static class AiRegressionStatuses
{
    public const string Passed = "Passed";
    public const string Failed = "Failed";
    public const string InsufficientEvidence = "InsufficientEvidence";
    public const string PendingReview = "PendingReview";
    public const string Timeout = "Timeout";
    public const string CompileOnly = "CompileOnly";
    public const string Cancelled = "Cancelled";
}

/// <summary>按样本编号逐一对比基线与候选方案的回归差异，防止“总数不变但新增漏检工件”。</summary>
public sealed record AiRegressionSampleDiff(
    IReadOnlyList<string> NewFalseNegatives,
    IReadOnlyList<string> NewFalsePositives,
    IReadOnlyList<string> ResolvedFalseNegatives,
    IReadOnlyList<string> NewErrors);

/// <summary>执行后自动回归测试结果。</summary>
public sealed record AiRegressionResult(
    string Status,
    bool CompilePassed,
    IReadOnlyList<string> CompileErrors,
    IReadOnlyList<string> CompileWarnings,
    string? DatasetId,
    string? ValidationRunId,
    int TotalSamples,
    int PassedSamples,
    double? Accuracy,
    double? FalseOkRate,
    double? FalseNgRate,
    double? P99DurationMs,
    string Message,
    DateTimeOffset ExecutedAt,
    double? Coverage = null,
    IReadOnlyList<string>? EvidenceIssues = null,
    AiRegressionSampleDiff? SampleDiff = null);

/// <summary>AI 修改计划：先生成计划并分析影响范围，经权限/审批闸门后才允许执行。</summary>
public sealed record AiModificationPlan(
    string PlanId,
    string SourceKind,
    string? SourceId,
    string Title,
    string Summary,
    string Status,
    string? WorkflowId,
    string? JobId,
    string? DatasetId,
    WorkflowDefinition? BeforeWorkflow,
    WorkflowDefinition? ProposedWorkflow,
    IReadOnlyList<AiStructuredParameterChange> Changes,
    AiPlanImpactScope ImpactScope,
    bool RequiresApproval,
    string? RequiredCriticalActionId,
    string? ApprovalId,
    string? PreExecutionVersionId,
    string? PreExecutionRevision,
    string? PostExecutionRevision,
    AiRegressionResult? RegressionResult,
    string? AuditTraceId,
    string? CreatedBy,
    DateTimeOffset CreatedAt,
    string? ExecutedBy = null,
    DateTimeOffset? ExecutedAt = null,
    string? RolledBackBy = null,
    DateTimeOffset? RolledBackAt = null,
    string? Error = null,
    string? BaseRevision = null);

public sealed record CreateAiModificationPlanRequest(
    string Title,
    string? Summary,
    string SourceKind,
    string? SourceId,
    string? WorkflowId,
    string? JobId,
    string? DatasetId,
    WorkflowDefinition BeforeWorkflow,
    WorkflowDefinition ProposedWorkflow,
    bool? TouchesProduction = null,
    bool? TouchesCalibration = null,
    bool? TouchesDataDeletion = null,
    string? Reason = null,
    string? SystemPrompt = null,
    string? UserPrompt = null,
    string? ProviderId = null,
    string? ModelVersion = null,
    string? ExpectedRevision = null);

public sealed record ExecuteAiModificationPlanRequest(
    string? Note = null,
    string? DatasetId = null,
    bool AutoRollbackOnRegressionFailure = false,
    string? ExpectedRevision = null);

public sealed record RollbackAiModificationPlanRequest(
    string? Note = null);

public sealed record CreatePlanFromSuggestionRequest(
    WorkflowDefinition? CurrentWorkflow = null,
    string? DatasetId = null,
    string? JobId = null);

public sealed record CreatePlanFromOptimizationRequest(
    WorkflowDefinition? CurrentWorkflow = null,
    string? JobId = null);

public sealed record CreatePlanFromSolutionRequest(
    WorkflowDefinition? CurrentWorkflow = null,
    string? JobId = null);

/// <summary>AI 单次工具/顾问/编译器调用记录。</summary>
public sealed record AiToolCallRecord(
    string ToolName,
    string? ArgumentsSummary,
    string Status,
    long DurationMs,
    string? OutputSummary = null);

/// <summary>AI 完整调用审计追溯（提示词、模型版本、工具调用与最终结果）。</summary>
public sealed record AiInvocationTrace(
    string TraceId,
    string Purpose,
    string? PlanId,
    string? SuggestionId,
    string? Actor,
    string? Role,
    string? SystemPrompt,
    string? UserPrompt,
    string ProviderId,
    string ModelVersion,
    bool IsLocalProvider,
    IReadOnlyList<AiToolCallRecord> ToolCalls,
    string FinalStatus,
    string? FinalResultSummary,
    string? ApprovalId,
    string? PreExecutionVersionId,
    string? RegressionStatus,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt = null);

/// <summary>AI 调用审计记录接口（Abstractions 层解耦，Knowledge 层实现）。</summary>
public interface IAiInvocationAuditor
{
    Task<AiInvocationTrace> RecordAsync(AiInvocationTrace trace, CancellationToken cancellationToken = default);
}

public sealed record AiInvestigationRequest(
    string Question,
    string? JobId = null,
    string? WorkflowId = null,
    string? BaselineRunId = null,
    string? TargetRunId = null,
    int LookbackDays = 7,
    bool UseAiNarrative = true);

public sealed record AiInvestigationEvidence(
    string Category,
    string Title,
    string Detail,
    string Severity);

public sealed record AiInvestigationReport(
    string InvestigationId,
    string Question,
    string Summary,
    string Narrative,
    IReadOnlyList<AiInvestigationEvidence> Evidences,
    IReadOnlyList<AiToolCallRecord> ToolCalls,
    IReadOnlyList<string> RecommendedNextSteps,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>历史成功案例（症状 → 结构化参数变更 → 回归验证结果）。</summary>
public sealed record AiCaseMemoryEntry(
    string CaseId,
    string Title,
    string SymptomSummary,
    IReadOnlyList<string> NodeTypes,
    string? WorkflowId,
    string? PlanId,
    IReadOnlyList<AiStructuredParameterChange> Changes,
    double? RegressionAccuracy,
    IReadOnlyList<string> Tags,
    string ResolutionSummary,
    string? CreatedBy,
    DateTimeOffset CreatedAt,
    double? BaselineAccuracy = null,
    double? BaselineFalseNegativeRate = null,
    double? RegressionFalseNegativeRate = null,
    double? BaselineFalsePositiveRate = null,
    double? RegressionFalsePositiveRate = null,
    int? SampleCount = null);

public sealed record AiCaseMatchResult(
    AiCaseMemoryEntry Case,
    double SimilarityScore,
    IReadOnlyList<string> MatchedReasons);

public sealed record AiCaseParameterRecommendation(
    string NodeType,
    string Parameter,
    string RecommendedValue,
    int SupportingCaseCount,
    double AverageEffectivenessScore,
    double? AverageAccuracyGain,
    double? AverageFalseNegativeReduction,
    IReadOnlyList<string> SourceCaseIds,
    string Rationale);

public sealed record AiWorkflowRefactorRequest(
    string Instruction,
    WorkflowDefinition? CurrentWorkflow = null,
    string? CameraId = null,
    bool UseAiModel = true);

public sealed record AiWorkflowRefactorResult(
    string SuggestionId,
    WorkflowDefinition CandidateWorkflow,
    WorkflowValidateResult Validation,
    IReadOnlyList<string> AppliedOperations,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId);
