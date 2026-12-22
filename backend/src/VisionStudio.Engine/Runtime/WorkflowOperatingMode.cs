namespace VisionStudio.Engine.Runtime;

/// <summary>工作流运行模式（2026-12 生产/调试隔离）。</summary>
public enum WorkflowOperatingMode
{
    /// <summary>编辑模式：设计画布，可改参数/连线、单节点验证，但不接触产线设备。</summary>
    Edit,
    /// <summary>调试模式：允许单节点/断点执行；PLC 写入与机器人动作需显式授权，默认可干跑。</summary>
    Debug,
    /// <summary>生产模式：锁定配方，禁止改连线/单节点执行；PLC 写入与机器人动作按生产流程执行。</summary>
    Production,
    /// <summary>离线回放：用现场异常图片复现，绝不触碰真实设备（PLC/机器人一律禁止）。</summary>
    OfflineReplay
}

/// <summary>受模式管控的操作。</summary>
public enum WorkflowOperation
{
    EditParameters,
    EditConnections,
    ExecuteNode,
    PlcWrite,
    RobotAction
}

/// <summary>操作在某模式下的判定结果。</summary>
public enum ModeDecision
{
    Allowed,
    RequiresAuthorization,
    Denied
}

/// <summary>中间图像缓存策略。</summary>
public enum ImageCachePolicy
{
    OnDemand,
    Full,
    ByPolicy
}

/// <summary>配方版本锁定策略。</summary>
public enum RecipeVersionLockPolicy
{
    NotRequired,
    Optional,
    Required
}

/// <summary>异常自动恢复策略。</summary>
public enum AutoRecoveryPolicy
{
    Optional,
    ByPolicy
}

/// <summary>单个操作的能力项：判定 + 可读原因。</summary>
public sealed record WorkflowModeCapability(WorkflowOperation Operation, ModeDecision Decision, string Reason);

/// <summary>一种运行模式的完整能力画像。</summary>
public sealed record WorkflowModeProfile(
    WorkflowOperatingMode Mode,
    IReadOnlyDictionary<WorkflowOperation, WorkflowModeCapability> Operations,
    ImageCachePolicy ImageCache,
    RecipeVersionLockPolicy RecipeVersionLock,
    AutoRecoveryPolicy AutoRecovery);

/// <summary>违反运行模式约束时抛出；<see cref="ErrorCode"/> 为稳定 code，供 API/前端本地化。</summary>
public sealed class WorkflowModeViolationException : InvalidOperationException
{
    public WorkflowModeViolationException(string errorCode, string message)
        : base($"workflow-mode[{errorCode}]: {message}")
        => ErrorCode = errorCode;

    public string ErrorCode { get; }
}

/// <summary>
/// 生产/调试/编辑/离线回放模式的**单一事实来源**（能力矩阵）。
///
/// 各执行闸门（API、运行时、设备/机器人动作、单节点执行、配方保存）应统一调用
/// <see cref="Ensure"/> 判定，而不是各自硬编码布尔。矩阵与需求表一一对应：
/// - 修改参数：编辑/调试允许，生产受控（需授权）；
/// - 修改连线：编辑允许，调试受控，生产禁止；
/// - 单节点执行：编辑/调试允许，生产禁止；
/// - PLC 真实写入：编辑禁止，调试授权开启，生产允许，离线回放禁止；
/// - 机器人动作：编辑禁止，调试授权开启，生产按流程，离线回放禁止；
/// - 中间图像缓存：编辑按需、调试完整、生产按策略、离线回放完整；
/// - 配方版本锁定：编辑否、调试可选、生产/离线回放必须；
/// - 异常自动恢复：编辑/调试可选、生产按策略、离线回放可选。
/// </summary>
public static class WorkflowModePolicy
{
    private static readonly WorkflowOperatingMode[] Modes =
    [
        WorkflowOperatingMode.Edit,
        WorkflowOperatingMode.Debug,
        WorkflowOperatingMode.Production,
        WorkflowOperatingMode.OfflineReplay
    ];

    public static WorkflowModeProfile Profile(WorkflowOperatingMode mode) => mode switch
    {
        WorkflowOperatingMode.Edit => new(
            mode,
            Matrix(
                (WorkflowOperation.EditParameters, ModeDecision.Allowed, "编辑模式下可自由修改参数。"),
                (WorkflowOperation.EditConnections, ModeDecision.Allowed, "编辑模式下可自由修改连线。"),
                (WorkflowOperation.ExecuteNode, ModeDecision.Allowed, "编辑模式下可执行单个节点进行验证。"),
                (WorkflowOperation.PlcWrite, ModeDecision.Denied, "编辑模式禁止 PLC 真实写入。"),
                (WorkflowOperation.RobotAction, ModeDecision.Denied, "编辑模式禁止机器人动作。")),
            ImageCachePolicy.OnDemand,
            RecipeVersionLockPolicy.NotRequired,
            AutoRecoveryPolicy.Optional),

        WorkflowOperatingMode.Debug => new(
            mode,
            Matrix(
                (WorkflowOperation.EditParameters, ModeDecision.Allowed, "调试模式下可修改参数。"),
                (WorkflowOperation.EditConnections, ModeDecision.RequiresAuthorization, "调试模式下修改连线需授权，避免误改在线配方。"),
                (WorkflowOperation.ExecuteNode, ModeDecision.Allowed, "调试模式允许单节点执行。"),
                (WorkflowOperation.PlcWrite, ModeDecision.RequiresAuthorization, "调试模式 PLC 写入需显式授权开启。"),
                (WorkflowOperation.RobotAction, ModeDecision.RequiresAuthorization, "调试模式机器人动作需显式授权开启。")),
            ImageCachePolicy.Full,
            RecipeVersionLockPolicy.Optional,
            AutoRecoveryPolicy.Optional),

        WorkflowOperatingMode.Production => new(
            mode,
            Matrix(
                (WorkflowOperation.EditParameters, ModeDecision.RequiresAuthorization, "生产模式修改参数需授权（受控变更）。"),
                (WorkflowOperation.EditConnections, ModeDecision.Denied, "生产模式禁止修改连线。"),
                (WorkflowOperation.ExecuteNode, ModeDecision.Denied, "生产模式禁止单节点执行。"),
                (WorkflowOperation.PlcWrite, ModeDecision.Allowed, "生产模式允许 PLC 真实写入。"),
                (WorkflowOperation.RobotAction, ModeDecision.Allowed, "生产模式机器人动作按生产流程执行。")),
            ImageCachePolicy.ByPolicy,
            RecipeVersionLockPolicy.Required,
            AutoRecoveryPolicy.ByPolicy),

        WorkflowOperatingMode.OfflineReplay => new(
            mode,
            Matrix(
                (WorkflowOperation.EditParameters, ModeDecision.Allowed, "离线回放用于现场异常图片调试，可自由修改参数。"),
                (WorkflowOperation.EditConnections, ModeDecision.Allowed, "离线回放不接触生产设备，可调整连线。"),
                (WorkflowOperation.ExecuteNode, ModeDecision.Allowed, "离线回放允许单节点执行。"),
                (WorkflowOperation.PlcWrite, ModeDecision.Denied, "离线回放绝不进行 PLC 真实写入。"),
                (WorkflowOperation.RobotAction, ModeDecision.Denied, "离线回放绝不驱动机器人。")),
            ImageCachePolicy.Full,
            RecipeVersionLockPolicy.Required,
            AutoRecoveryPolicy.Optional),

        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown operating mode.")
    };

    /// <summary>全部模式画像（供 API/前端渲染能力矩阵）。</summary>
    public static IReadOnlyList<WorkflowModeProfile> All() => Modes.Select(Profile).ToArray();

    public static ModeDecision Capability(WorkflowOperatingMode mode, WorkflowOperation operation)
        => Profile(mode).Operations[operation].Decision;

    public static bool IsAllowed(WorkflowOperatingMode mode, WorkflowOperation operation)
        => Capability(mode, operation) == ModeDecision.Allowed;

    public static bool RequiresAuthorization(WorkflowOperatingMode mode, WorkflowOperation operation)
        => Capability(mode, operation) == ModeDecision.RequiresAuthorization;

    /// <summary>
    /// 判定操作是否可执行：Denied 抛 <c>{mode}.{op}.denied</c>；
    /// 需授权且未授权抛 <c>{mode}.{op}.authorizationRequired</c>。返回该操作的原因文本。
    /// </summary>
    public static string Ensure(WorkflowOperatingMode mode, WorkflowOperation operation, bool authorized = false)
    {
        var capability = Profile(mode).Operations[operation];
        switch (capability.Decision)
        {
            case ModeDecision.Denied:
                throw new WorkflowModeViolationException(
                    $"{mode}.{operation}.denied",
                    $"{mode} 模式禁止 {operation}：{capability.Reason}");
            case ModeDecision.RequiresAuthorization when !authorized:
                throw new WorkflowModeViolationException(
                    $"{mode}.{operation}.authorizationRequired",
                    $"{mode} 模式下 {operation} 需显式授权：{capability.Reason}");
            default:
                return capability.Reason;
        }
    }

    private static IReadOnlyDictionary<WorkflowOperation, WorkflowModeCapability> Matrix(
        params (WorkflowOperation Operation, ModeDecision Decision, string Reason)[] entries)
        => entries.ToDictionary(
            entry => entry.Operation,
            entry => new WorkflowModeCapability(entry.Operation, entry.Decision, entry.Reason));
}