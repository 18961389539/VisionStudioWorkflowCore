using VisionStudio.Engine.Runtime;
using Xunit;

namespace VisionStudio.Engine.Tests;

/// <summary>生产/调试/编辑/离线回放模式能力矩阵：隔离口径的唯一事实来源。</summary>
public sealed class WorkflowOperatingModeTests
{
    [Fact]
    public void EditMode_AllowsDesigningButNeverTouchesDevices()
    {
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.Edit, WorkflowOperation.EditParameters));
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.Edit, WorkflowOperation.EditConnections));
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.Edit, WorkflowOperation.ExecuteNode));
        Assert.Equal(ModeDecision.Denied, WorkflowModePolicy.Capability(WorkflowOperatingMode.Edit, WorkflowOperation.PlcWrite));
        Assert.Equal(ModeDecision.Denied, WorkflowModePolicy.Capability(WorkflowOperatingMode.Edit, WorkflowOperation.RobotAction));

        var profile = WorkflowModePolicy.Profile(WorkflowOperatingMode.Edit);
        Assert.Equal(ImageCachePolicy.OnDemand, profile.ImageCache);
        Assert.Equal(RecipeVersionLockPolicy.NotRequired, profile.RecipeVersionLock);
        Assert.Equal(AutoRecoveryPolicy.Optional, profile.AutoRecovery);
    }

    [Fact]
    public void DebugMode_RequiresAuthorizationForSideEffects()
    {
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.Debug, WorkflowOperation.ExecuteNode));
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.Debug, WorkflowOperation.EditParameters));
        Assert.Equal(ModeDecision.RequiresAuthorization, WorkflowModePolicy.Capability(WorkflowOperatingMode.Debug, WorkflowOperation.EditConnections));
        Assert.Equal(ModeDecision.RequiresAuthorization, WorkflowModePolicy.Capability(WorkflowOperatingMode.Debug, WorkflowOperation.PlcWrite));
        Assert.Equal(ModeDecision.RequiresAuthorization, WorkflowModePolicy.Capability(WorkflowOperatingMode.Debug, WorkflowOperation.RobotAction));

        var profile = WorkflowModePolicy.Profile(WorkflowOperatingMode.Debug);
        Assert.Equal(ImageCachePolicy.Full, profile.ImageCache);
        Assert.Equal(RecipeVersionLockPolicy.Optional, profile.RecipeVersionLock);
    }

    [Fact]
    public void ProductionMode_ForbidsEditingAndSingleNodeButRunsDevices()
    {
        Assert.Equal(ModeDecision.RequiresAuthorization, WorkflowModePolicy.Capability(WorkflowOperatingMode.Production, WorkflowOperation.EditParameters));
        Assert.Equal(ModeDecision.Denied, WorkflowModePolicy.Capability(WorkflowOperatingMode.Production, WorkflowOperation.EditConnections));
        Assert.Equal(ModeDecision.Denied, WorkflowModePolicy.Capability(WorkflowOperatingMode.Production, WorkflowOperation.ExecuteNode));
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.Production, WorkflowOperation.PlcWrite));
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.Production, WorkflowOperation.RobotAction));

        var profile = WorkflowModePolicy.Profile(WorkflowOperatingMode.Production);
        Assert.Equal(ImageCachePolicy.ByPolicy, profile.ImageCache);
        Assert.Equal(RecipeVersionLockPolicy.Required, profile.RecipeVersionLock);
        Assert.Equal(AutoRecoveryPolicy.ByPolicy, profile.AutoRecovery);
    }

    [Fact]
    public void OfflineReplayMode_NeverDrivesRealDevices()
    {
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.OfflineReplay, WorkflowOperation.ExecuteNode));
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.OfflineReplay, WorkflowOperation.EditParameters));
        Assert.Equal(ModeDecision.Allowed, WorkflowModePolicy.Capability(WorkflowOperatingMode.OfflineReplay, WorkflowOperation.EditConnections));
        Assert.Equal(ModeDecision.Denied, WorkflowModePolicy.Capability(WorkflowOperatingMode.OfflineReplay, WorkflowOperation.PlcWrite));
        Assert.Equal(ModeDecision.Denied, WorkflowModePolicy.Capability(WorkflowOperatingMode.OfflineReplay, WorkflowOperation.RobotAction));

        var profile = WorkflowModePolicy.Profile(WorkflowOperatingMode.OfflineReplay);
        Assert.Equal(ImageCachePolicy.Full, profile.ImageCache);
        Assert.Equal(RecipeVersionLockPolicy.Required, profile.RecipeVersionLock);
    }

    [Fact]
    public void Ensure_ThrowsDeniedAndAuthorizationRequiredWithStableCodes()
    {
        var denied = Assert.Throws<WorkflowModeViolationException>(() =>
            WorkflowModePolicy.Ensure(WorkflowOperatingMode.Edit, WorkflowOperation.PlcWrite));
        Assert.Equal("Edit.PlcWrite.denied", denied.ErrorCode);

        var needsAuth = Assert.Throws<WorkflowModeViolationException>(() =>
            WorkflowModePolicy.Ensure(WorkflowOperatingMode.Debug, WorkflowOperation.PlcWrite));
        Assert.Equal("Debug.PlcWrite.authorizationRequired", needsAuth.ErrorCode);

        // 授权后放行，并返回原因。
        var reason = WorkflowModePolicy.Ensure(WorkflowOperatingMode.Debug, WorkflowOperation.PlcWrite, authorized: true);
        Assert.False(string.IsNullOrWhiteSpace(reason));

        // 生产模式允许 PLC 写入。
        Assert.False(string.IsNullOrWhiteSpace(
            WorkflowModePolicy.Ensure(WorkflowOperatingMode.Production, WorkflowOperation.PlcWrite)));
    }

    [Fact]
    public void All_ReturnsEveryModeWithFullOperationMatrix()
    {
        var all = WorkflowModePolicy.All();
        Assert.Equal(4, all.Count);
        Assert.All(all, profile => Assert.Equal(Enum.GetValues<WorkflowOperation>().Length, profile.Operations.Count));
    }
}