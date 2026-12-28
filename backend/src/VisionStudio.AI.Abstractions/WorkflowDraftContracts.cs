using VisionStudio.Abstractions;

namespace VisionStudio.AI.Abstractions;

/// <summary>
/// 自然语言生成流程请求。HoleCount 缺省时由需求文本推断（支持“四个/4个”等写法）。
/// </summary>
public sealed record WorkflowDraftRequest(
    string Requirement,
    string? WorkflowId = null,
    string? Name = null,
    string? CameraId = null,
    int? HoleCount = null);

/// <summary>生成过程中做出的假设，必须在工程师确认界面原样展示。</summary>
public sealed record WorkflowDraftAssumption(string Code, string Message);

/// <summary>走现有 VisionWorkflowCompiler 的编译验证结果。</summary>
public sealed record WorkflowDraftValidation(
    string Status,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

/// <summary>从自然语言需求解析出的结构化检测需求，用于确定性生成工作流。</summary>
public sealed record WorkflowRequirementSpec(
    string Feature,
    int Count,
    string Measurement,
    double? Nominal,
    double? Tolerance,
    string Unit,
    bool CheckSpacing,
    bool WritePLC,
    bool RequireCalibration,
    bool CheckSize = true);

/// <summary>候选工作流草案。Workflow 只是内存文档，API 不会自动保存或发布。</summary>
public sealed record WorkflowDraftResult(
    string DraftId,
    string WorkflowId,
    string Name,
    WorkflowDefinition Workflow,
    IReadOnlyList<string> Steps,
    IReadOnlyList<WorkflowDraftAssumption> Assumptions,
    IReadOnlyList<string> RequiredConfirmations,
    WorkflowDraftValidation Validation,
    string Rationale,
    WorkflowRequirementSpec? RequirementSpec = null);

/// <summary>对任意候选工作流执行编译验证（AI 生成结果与手工修改共用同一入口）。</summary>
public sealed record WorkflowValidateRequest(WorkflowDefinition Workflow);

public sealed record WorkflowValidateResult(
    bool Valid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> OrderedNodeIds);