namespace VisionStudio.Api.Security;

/// <summary>
/// 角色 → 能力的唯一映射表（2026-12-18 权限模型细化）。
///
/// 角色（SecurityRoles）描述"人是谁"，能力（本表）描述"能做什么"；授权策略、
/// 关键操作审批人判定与契约测试都从这一张表推导，禁止在别处复制角色清单——
/// 两份清单漂移的代价（一处改了另一处忘）在 VisionAlgorithmRuntime.Rules 的注释里
/// 已经付过一次学费。
///
/// 能力词汇：
///   run-control     运行配方、查看结果（操作员基线；各工程师角色与管理员都持有）；
///   process-edit    修改参数、调试流程（工艺工程师）；
///   vision-edit     修改节点和算法参数、标定（视觉工程师）；
///   device-edit     修改设备配置、相机参数（设备工程师）；
///   administration  用户、权限、备份、升级（管理员）；
///   audit-read      只读查看变更和追溯（审计员）。
///
/// 兼容：历史账号的 "Engineer" 角色保留为 <see cref="SecurityRoles.Engineer"/>，
/// 持有全部三个工程域能力——升级不需要批量改账号，新增账号才使用细粒度角色。
/// </summary>
public static class SecurityCapabilities
{
    public const string RunControl = "run-control";
    public const string ProcessEdit = "process-edit";
    public const string VisionEdit = "vision-edit";
    public const string DeviceEdit = "device-edit";
    public const string Administration = "administration";
    public const string AuditRead = "audit-read";

    public static readonly string[] All = [RunControl, ProcessEdit, VisionEdit, DeviceEdit, Administration, AuditRead];

    /// <summary>角色 → 能力集合。键必须覆盖 <see cref="SecurityRoles.All"/>（契约测试锁定）。</summary>
    private static readonly IReadOnlyDictionary<string, string[]> ByRole =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            [SecurityRoles.Operator] = [RunControl],
            [SecurityRoles.ProcessEngineer] = [RunControl, ProcessEdit],
            [SecurityRoles.VisionEngineer] = [RunControl, VisionEdit],
            [SecurityRoles.DeviceEngineer] = [RunControl, DeviceEdit],
            [SecurityRoles.Engineer] = [RunControl, ProcessEdit, VisionEdit, DeviceEdit],
            [SecurityRoles.Administrator] = [RunControl, ProcessEdit, VisionEdit, DeviceEdit, Administration, AuditRead],
            [SecurityRoles.Auditor] = [AuditRead],
        };

    /// <summary>角色是否持有能力（未登记角色一律不持有）。</summary>
    public static bool Satisfies(string? role, string capability)
        => role is not null
        && ByRole.TryGetValue(role, out var capabilities)
        && capabilities.Contains(capability, StringComparer.Ordinal);

    /// <summary>角色持有的能力集合（未知角色返回空）。</summary>
    public static IReadOnlyList<string> CapabilitiesOf(string? role)
        => role is not null && ByRole.TryGetValue(role, out var capabilities) ? capabilities : [];

    /// <summary>持有该能力的角色清单（测试与授权诊断用）。</summary>
    public static IReadOnlyList<string> RolesWith(string capability)
        => ByRole.Where(pair => pair.Value.Contains(capability, StringComparer.Ordinal))
            .Select(pair => pair.Key)
            .OrderBy(role => role, StringComparer.Ordinal)
            .ToArray();
}
