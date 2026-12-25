using VisionStudio.AI.Abstractions;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.AI;

/// <summary>
/// AI 模块边界内部协作契约（业务请求/响应 DTO 定义在 VisionStudio.Api.AI 与 VisionStudio.AI.*）。
/// </summary>
public sealed record AiPlanExecutionOutcome(
    AiModificationPlan? Plan,
    CriticalActionApprovalRequired? ApprovalRequired);
