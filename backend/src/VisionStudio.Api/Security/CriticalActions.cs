using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Security;

/// <summary>
/// 关键操作的强制方式（2026-12-18）。
/// Confirm —— 二次确认：操作者本人回显确认短语（资源标识），防误触、防"手一抖改了标定"；
/// Approve —— 审批：二人规则，另一名持能力者批准后才执行，防单人独断。
/// </summary>
public enum CriticalActionMode
{
    Confirm,
    Approve,
}

/// <summary>
/// 一条关键操作定义。
/// <param name="ConfirmSource">
/// Confirm 模式的短语来源："route:{name}" 取路由值，"body:{field}" 取 JSON 请求体字段
/// （大小写不敏感）；null 表示以 <paramref name="Id"/> 本身为短语。
/// </param>
/// </summary>
public sealed record CriticalActionDefinition(
    string Id,
    CriticalActionMode Mode,
    string Capability,
    string Description,
    string? ConfirmSource = null);

/// <summary>
/// 关键操作目录：九项高危动作的唯一登记表（角色矩阵之外的第二道闸）。
///
/// 语义分工：端点的 RequireXxx 策略回答"谁可以发起"；本目录回答"发起之后还差什么"——
/// 回显确认短语（Confirm）或拿到另一名同能力者的批准（Approve）。
/// 审批人判定也走 <see cref="SecurityCapabilities"/>：持有该操作 Capability 且不是申请人本人。
/// </summary>
public static class CriticalActionCatalog
{
    public const string RecipePublish = "recipe.publish";
    public const string CalibrationModify = "calibration.modify";
    public const string CameraParameters = "camera.parameters";
    public const string JudgmentThresholds = "judgment.thresholds";
    public const string PluginInstall = "plugin.install";
    public const string ResultsDelete = "results.delete";
    public const string BackupRestore = "backup.restore";
    public const string ProductionRecipeSwitch = "production.recipe.switch";
    public const string SecurityConfig = "security.config";
    public const string AiPlanExecuteProduction = "ai.plan.execute.production";
    public const string AiPlanExecuteCalibration = "ai.plan.execute.calibration";
    public const string AiPlanExecuteDelete = "ai.plan.execute.delete";
    public const string AiPlanExecuteThresholds = "ai.plan.execute.thresholds";

    public static readonly IReadOnlyList<CriticalActionDefinition> All =
    [
        // 发布配方：影响产线判定基线，二人审批（工艺域能力者批准），目标绑定配方/交付 ID。
        new(RecipePublish, CriticalActionMode.Approve, SecurityCapabilities.ProcessEdit,
            "Publish a recipe to production", "route:id"),
        // 修改标定：视觉域，调试现场高频，回显资产 ID 二次确认即可。
        new(CalibrationModify, CriticalActionMode.Confirm, SecurityCapabilities.VisionEdit,
            "Modify or publish a calibration asset", "route:id"),
        // 修改相机参数：设备域，回显相机 ID。
        new(CameraParameters, CriticalActionMode.Confirm, SecurityCapabilities.DeviceEdit,
            "Modify camera parameters", "route:id"),
        // 修改判定阈值：直接改变 OK/NG 判定基线，二人审批，目标绑定工单 ID。
        new(JudgmentThresholds, CriticalActionMode.Approve, SecurityCapabilities.ProcessEdit,
            "Modify judgment thresholds or recipe parameter values", "route:id"),
        // 安装插件：引入可执行代码，二人审批（管理员域）。
        new(PluginInstall, CriticalActionMode.Approve, SecurityCapabilities.Administration,
            "Install, activate or roll back a plugin package"),
        // 删除历史结果：不可逆数据丢失，二人审批（管理员域），目标绑定备份 ID（清理类无 ID 时为空）。
        new(ResultsDelete, CriticalActionMode.Approve, SecurityCapabilities.Administration,
            "Delete or clean up historical results", "route:backupId"),
        // 恢复备份：覆盖当前数据，二人审批，目标绑定备份 ID。
        new(BackupRestore, CriticalActionMode.Approve, SecurityCapabilities.Administration,
            "Restore a backup over current data", "body:BackupId"),
        // 切换生产配方：产线换型，回显配方/工单 ID 二次确认。
        new(ProductionRecipeSwitch, CriticalActionMode.Confirm, SecurityCapabilities.ProcessEdit,
            "Switch the production recipe of stations", "body:JobId"),
        // 修改安全配置：账号/令牌/权限变更，二人审批（另一名管理员）。
        new(SecurityConfig, CriticalActionMode.Approve, SecurityCapabilities.Administration,
            "Modify security configuration: users, roles, tokens", "route:id"),
        // AI 修改计划涉及生产运行/配方切换/发布：二人审批（工艺域能力者批准）。
        new(AiPlanExecuteProduction, CriticalActionMode.Approve, SecurityCapabilities.ProcessEdit,
            "Execute an AI modification plan affecting production run or recipes", "route:id"),
        // AI 修改计划涉及标定：二人审批（视觉域能力者批准）。
        new(AiPlanExecuteCalibration, CriticalActionMode.Approve, SecurityCapabilities.VisionEdit,
            "Execute an AI modification plan affecting calibration", "route:id"),
        // AI 修改计划涉及数据删除：二人审批（管理员域批准）。
        new(AiPlanExecuteDelete, CriticalActionMode.Approve, SecurityCapabilities.Administration,
            "Execute an AI modification plan involving data deletion", "route:id"),
        // AI 修改计划涉及判定阈值：二人审批（工艺域能力者批准）。
        new(AiPlanExecuteThresholds, CriticalActionMode.Approve, SecurityCapabilities.ProcessEdit,
            "Execute an AI modification plan modifying judgment thresholds", "route:id"),
    ];

    private static readonly Dictionary<string, CriticalActionDefinition> Index =
        All.ToDictionary(definition => definition.Id, StringComparer.Ordinal);

    /// <summary>按 ID 查定义；未登记 ID 返回 null（中间件把未登记视为配置错误并拒绝执行）。</summary>
    public static CriticalActionDefinition? Find(string? id)
        => id is not null && Index.TryGetValue(id, out var definition) ? definition : null;
}

/// <summary>端点元数据：该端点是关键操作，执行前必须经 <see cref="CriticalActionMiddleware"/>。</summary>
public sealed record CriticalActionMetadata(string ActionId);

public static class CriticalActionEndpointExtensions
{
    /// <summary>
    /// 标记端点为关键操作（与 RequireXxx / WithAudit 组合使用）。
    /// actionId 必须是 <see cref="CriticalActionCatalog"/> 已登记 ID——拼写错误在这里暴露，
    /// 而不是在生产上变成"看起来有防护其实没人拦"。
    /// </summary>
    public static TBuilder WithCriticalAction<TBuilder>(this TBuilder builder, string actionId) where TBuilder : IEndpointConventionBuilder
    {
        if (CriticalActionCatalog.Find(actionId) is null)
            throw new ArgumentException($"Unknown critical action '{actionId}'. Register it in {nameof(CriticalActionCatalog)} first.", nameof(actionId));
        builder.WithMetadata(new CriticalActionMetadata(actionId));
        return builder;
    }
}
