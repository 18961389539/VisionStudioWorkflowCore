using VisionStudio.Api.Security;

namespace VisionStudio.Api.Tests.Security;

/// <summary>
/// 角色→能力矩阵与关键操作目录的契约测试（2026-12-18 权限细化）。
/// 这组测试是 SecurityCapabilities 单一事实源的看门人：矩阵被改会在这里红，
/// 不允许在策略注册或端点里"顺手放行"。
/// </summary>
public sealed class CriticalActionModelTests
{
    [Theory]
    [InlineData(SecurityRoles.Operator, SecurityCapabilities.RunControl, true)]
    [InlineData(SecurityRoles.Operator, SecurityCapabilities.ProcessEdit, false)]
    [InlineData(SecurityRoles.Operator, SecurityCapabilities.VisionEdit, false)]
    [InlineData(SecurityRoles.Operator, SecurityCapabilities.DeviceEdit, false)]
    [InlineData(SecurityRoles.Operator, SecurityCapabilities.Administration, false)]
    [InlineData(SecurityRoles.Operator, SecurityCapabilities.AuditRead, false)]
    [InlineData(SecurityRoles.ProcessEngineer, SecurityCapabilities.ProcessEdit, true)]
    [InlineData(SecurityRoles.ProcessEngineer, SecurityCapabilities.VisionEdit, false)]
    [InlineData(SecurityRoles.VisionEngineer, SecurityCapabilities.VisionEdit, true)]
    [InlineData(SecurityRoles.VisionEngineer, SecurityCapabilities.DeviceEdit, false)]
    [InlineData(SecurityRoles.DeviceEngineer, SecurityCapabilities.DeviceEdit, true)]
    [InlineData(SecurityRoles.DeviceEngineer, SecurityCapabilities.ProcessEdit, false)]
    [InlineData(SecurityRoles.Auditor, SecurityCapabilities.AuditRead, true)]
    [InlineData(SecurityRoles.Auditor, SecurityCapabilities.RunControl, false)]
    [InlineData(SecurityRoles.Auditor, SecurityCapabilities.Administration, false)]
    // 遗留 Engineer：全部三个工程域能力（存量账号行为不变），但没有 administration/audit-read。
    [InlineData(SecurityRoles.Engineer, SecurityCapabilities.ProcessEdit, true)]
    [InlineData(SecurityRoles.Engineer, SecurityCapabilities.VisionEdit, true)]
    [InlineData(SecurityRoles.Engineer, SecurityCapabilities.DeviceEdit, true)]
    [InlineData(SecurityRoles.Engineer, SecurityCapabilities.Administration, false)]
    [InlineData(SecurityRoles.Administrator, SecurityCapabilities.Administration, true)]
    [InlineData(SecurityRoles.Administrator, SecurityCapabilities.AuditRead, true)]
    [InlineData(SecurityRoles.Administrator, SecurityCapabilities.ProcessEdit, true)]
    public void RoleCapabilityMatrix_MatchesRoleDesign(string role, string capability, bool expected)
        => Assert.Equal(expected, SecurityCapabilities.Satisfies(role, capability));

    [Fact]
    public void EveryValidRole_HasAtLeastOneCapabilityMapping()
    {
        foreach (var role in SecurityRoles.All)
        {
            Assert.True(SecurityCapabilities.CapabilitiesOf(role).Count > 0,
                $"角色 '{role}' 没有能力映射——新角色必须在 SecurityCapabilities 登记。");
        }
        Assert.False(SecurityCapabilities.Satisfies("NotARole", SecurityCapabilities.RunControl));
        Assert.False(SecurityCapabilities.Satisfies(null, SecurityCapabilities.RunControl));
    }

    [Fact]
    public void ProcessEditRoles_OnlyContainProcessEngineerLegacyEngineerAndAdministrator()
        => Assert.Equal(
            [SecurityRoles.Administrator, SecurityRoles.Engineer, SecurityRoles.ProcessEngineer],
            SecurityCapabilities.RolesWith(SecurityCapabilities.ProcessEdit));

    [Fact]
    public void CriticalActionCatalog_CoversTheNineCriticalOperations()
    {
        var ids = CriticalActionCatalog.All.Select(definition => definition.Id).ToArray();
        Assert.Equal(13, ids.Length);
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
        foreach (var definition in CriticalActionCatalog.All)
        {
            Assert.True(SecurityCapabilities.All.Contains(definition.Capability, StringComparer.Ordinal),
                $"关键操作 '{definition.Id}' 的 Capability '{definition.Capability}' 不在词汇表中。");
            if (definition.ConfirmSource is not null)
            {
                Assert.Matches("^(route|body):\\w+$", definition.ConfirmSource);
            }
        }
    }

    [Theory]
    [InlineData(CriticalActionCatalog.RecipePublish, CriticalActionMode.Approve)]
    [InlineData(CriticalActionCatalog.CalibrationModify, CriticalActionMode.Confirm)]
    [InlineData(CriticalActionCatalog.CameraParameters, CriticalActionMode.Confirm)]
    [InlineData(CriticalActionCatalog.JudgmentThresholds, CriticalActionMode.Approve)]
    [InlineData(CriticalActionCatalog.PluginInstall, CriticalActionMode.Approve)]
    [InlineData(CriticalActionCatalog.ResultsDelete, CriticalActionMode.Approve)]
    [InlineData(CriticalActionCatalog.BackupRestore, CriticalActionMode.Approve)]
    [InlineData(CriticalActionCatalog.ProductionRecipeSwitch, CriticalActionMode.Confirm)]
    [InlineData(CriticalActionCatalog.SecurityConfig, CriticalActionMode.Approve)]
    public void CriticalActionModes_MatchTheEnforcementDesign(string actionId, CriticalActionMode mode)
        => Assert.Equal(mode, CriticalActionCatalog.Find(actionId)?.Mode);

    [Fact]
    public void UnknownActionId_IsNotInCatalog_AndKnownIdsResolve()
    {
        Assert.Null(CriticalActionCatalog.Find("no.such.action"));
        Assert.Null(CriticalActionCatalog.Find(null));
        foreach (var definition in CriticalActionCatalog.All)
            Assert.Same(definition, CriticalActionCatalog.Find(definition.Id));

        // 端点标注的 ID 若拼错，WithCriticalAction 在主机启动时会抛 ArgumentException——
        // CriticalActionGateTests 能启动真实主机即证明所有端点标注都指向已登记 ID。
    }
}
