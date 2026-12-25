using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using VisionStudio.AI.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.AI;

/// <summary>
/// AI 工业安全守卫（服务层防绕过闸门）：
/// - 禁止服务令牌或匿名身份在启用安全边界时执行高危 AI 计划；
/// - 校验调用方角色是否持有目标安全域所需 Capability；
/// - 对涉及生产运行、删除数据、修改标定或判定阈值的计划，强制通过 CriticalActionApprovalStore 完成二人审批；
/// - 所有放行/拒绝均写入 AuditEventStore，禁止 AI 绕过权限与审计接口。
/// </summary>
public sealed class AiSafetyGuard(
    CriticalActionApprovalStore approvals,
    AuditEventStore audit,
    IOptions<SecurityOptions> securityOptions,
    IHostEnvironment environment,
    IConfiguration configuration)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<string?> EnsureCanExecuteAsync(
        AiModificationPlan plan,
        ClaimsPrincipal? user,
        string? approvalId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var securityEnabled = securityOptions.Value.Enabled;
        var bypassTesting = !environment.IsProduction()
            && string.Equals(configuration["Security:TestingBypassCriticalActions"], "true", StringComparison.OrdinalIgnoreCase);

        if (securityEnabled)
        {
            if (user?.Identity?.IsAuthenticated != true)
                throw new ApiForbiddenException("执行 AI 修改计划需要已认证的人类会话，禁止匿名绕过权限接口。");

            if (user.HasClaim(c => c.Type == SecurityClaims.ServiceTokenId))
            {
                await audit.RecordSystemEventAsync(
                    "ai.plan.execute.service-token-denied", "ai-plan", plan.PlanId,
                    user.Identity?.Name ?? "service-token", ct: ct).ConfigureAwait(false);
                throw new ApiForbiddenException("禁止使用服务令牌执行 AI 修改计划；必须由人类工程师发起。");
            }

            var role = user.FindFirstValue(ClaimTypes.Role);
            var requiredCapability = plan.ImpactScope.RequiredCapability ?? SecurityCapabilities.ProcessEdit;
            if (!SecurityCapabilities.Satisfies(role, requiredCapability))
            {
                await audit.RecordSystemEventAsync(
                    "ai.plan.execute.capability-denied", "ai-plan", plan.PlanId,
                    user.Identity?.Name ?? "unknown", ct: ct).ConfigureAwait(false);
                throw new ApiForbiddenException($"当前角色缺少执行该 AI 计划所需的权限能力 '{requiredCapability}'。");
            }
        }

        if (!plan.RequiresApproval || !securityEnabled || bypassTesting)
        {
            return approvalId;
        }

        var actionId = plan.RequiredCriticalActionId
            ?? throw new ApiConflictException("高危 AI 修改计划缺少登记的关键操作 ID，拒绝执行。");
        var definition = CriticalActionCatalog.Find(actionId)
            ?? throw new ApiConflictException($"未登记的关键操作 '{actionId}'，拒绝执行。");

        var actor = user?.Identity?.Name ?? "unknown";
        var payloadSha256 = ComputePlanDigest(plan);

        if (string.IsNullOrWhiteSpace(approvalId))
        {
            var pending = await approvals.CreatePendingAsync(
                definition.Id,
                plan.PlanId,
                payloadSha256,
                $"AI Plan Execute: {plan.Title} ({plan.PlanId})",
                actor,
                user?.FindFirstValue(ClaimTypes.NameIdentifier),
                ct).ConfigureAwait(false);
            await audit.RecordSystemEventAsync(
                $"critical.{definition.Id}.approval-requested", "ai-plan", plan.PlanId, actor, ct: ct).ConfigureAwait(false);
            throw new AiApprovalRequiredException(
                pending.Id,
                definition.Id,
                plan.PlanId,
                definition.Capability,
                $"该 AI 修改计划涉及高危操作（{string.Join("、", plan.ImpactScope.AffectedDomains)}），已创建审批单 '{pending.Id}'，需另一名持有 '{definition.Capability}' 权限的工程师批准后方可继续执行。");
        }

        var approval = await approvals.GetAsync(approvalId.Trim(), ct).ConfigureAwait(false);
        if (approval is null
            || !string.Equals(approval.ActionId, definition.Id, StringComparison.Ordinal)
            || !string.Equals(approval.Target, plan.PlanId, StringComparison.Ordinal)
            || !string.Equals(approval.PayloadSha256, payloadSha256, StringComparison.OrdinalIgnoreCase))
        {
            await audit.RecordSystemEventAsync(
                $"critical.{definition.Id}.approval-mismatch", "ai-plan", plan.PlanId, actor, ct: ct).ConfigureAwait(false);
            throw new ApiConflictException("审批单与当前 AI 修改计划不匹配（动作、目标或计划内容已变化），请重新发起审批。");
        }

        if (!await approvals.TryConsumeAsync(approval.Id, actor, ct).ConfigureAwait(false))
        {
            await audit.RecordSystemEventAsync(
                $"critical.{definition.Id}.approval-not-ready", "ai-plan", plan.PlanId, actor, ct: ct).ConfigureAwait(false);
            throw new ApiConflictException($"审批单 '{approval.Id}' 当前状态为 '{approval.Status}'，尚未由另一名授权人员批准或已被消费。");
        }

        await audit.RecordSystemEventAsync(
            $"critical.{definition.Id}.approved-consumed", "ai-plan", plan.PlanId, actor, ct: ct).ConfigureAwait(false);
        return approval.Id;
    }

    public static string ComputePlanDigest(AiModificationPlan plan)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            plan.PlanId,
            plan.WorkflowId,
            plan.JobId,
            plan.Changes,
            plan.ImpactScope.AffectedDomains,
            plan.RequiredCriticalActionId
        }, JsonOptions);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}

/// <summary>需要二人审批时抛出的结构化异常，由端点映射为 202 Accepted + 审批单信息。</summary>
public sealed class AiApprovalRequiredException(
    string approvalId,
    string actionId,
    string target,
    string approverCapability,
    string message) : Exception(message)
{
    public string ApprovalId { get; } = approvalId;
    public string ActionId { get; } = actionId;
    public string Target { get; } = target;
    public string ApproverCapability { get; } = approverCapability;
}
