using VisionStudio.Api.Contracts;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Provenance;
using VisionStudio.Api.Security;
using VisionStudio.Engine;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Api.Modules.Device;

public sealed class DeviceApplicationService(
    DeviceManager devices,
    DeviceProfileStore profiles,
    RobotManager robots,
    RobotCommandTraceStore robotTraces,
    TcpRobotSimulatorServer robotSimulator,
    LightControllerManager lights,
    OpticalActuatorRegistry opticalActuators,
    HardwareProvenanceService provenance,
    ProductionRuntimeService production,
    DeviceLeaseRegistry leases,
    DeviceActionAuthorizationService actionAuth,
    DeviceValidator validator,
    ILoggerFactory loggerFactory)
{
    public IReadOnlyList<DeviceAddressTemplate> GetAddressTemplates() =>
    [
        new("NModbusTcpDeviceDriver", "Modbus TCP", ["C:0", "DI:0", "HR:0", "IR:0"], "0-based addresses. Boolean uses C/DI; Integer and Double use two registers (Int32 / Float32). 32-bit order: ABCD/CDAB/BADC/DCBA."),
        new("S7NetPlusDeviceDriver", "Siemens S7", ["DB10.DBX0.0", "DB10.DBW2", "DB10.DBD4", "M10.0", "MW20", "MD24"], "S7.Net Plus absolute addresses. Double uses a DWord address and is decoded as IEEE754 float32.")
    ];

    public Task<DeviceDescriptor> RegisterModbusTcpAsync(ModbusTcpRegistrationRequest request, CancellationToken ct)
    {
        var profile = new DeviceProfile(
            request.Id, "modbus-tcp", request.Name, request.Host, request.Port, request.TimeoutMs,
            request.UnitId, request.RegisterOrder, Tags: request.Tags ?? Array.Empty<DeviceTagDefinition>());
        return RegisterDeviceAsync(profile, ct);
    }

    public Task<DeviceDescriptor> RegisterS7Async(S7NetPlusRegistrationRequest request, CancellationToken ct)
    {
        var profile = new DeviceProfile(
            request.Id, "s7", request.Name, request.Host, request.Port, request.TimeoutMs,
            CpuType: request.CpuType, Rack: request.Rack, Slot: request.Slot,
            Tags: request.Tags ?? Array.Empty<DeviceTagDefinition>());
        return RegisterDeviceAsync(profile, ct);
    }

    public Task<IReadOnlyList<DeviceProfile>> ListProfilesAsync(CancellationToken ct)
        => profiles.ListAsync(ct);

    public async Task<bool> DeleteDeviceAsync(string id, CancellationToken ct)
    {
        production.EnsureDependencyMutationAllowed("device", id);
        await validator.ValidateDeleteDeviceAsync(id, profiles, ct);
        if (!await devices.RemoveAsync(id, ct))
            return false;
        await profiles.DeleteAsync(id, ct);
        return true;
    }

    public Task<IReadOnlyList<DeviceTagSample>> ReadAllFreshAsync(string id, CancellationToken ct)
        => devices.ReadAllFreshAsync(id, autoConnect: true, cancellationToken: ct);

    public async Task<DeviceDescriptor> WriteManyTagsAsync(string id, DeviceBatchWriteRequest request, CancellationToken ct)
    {
        // 请求期硬件租约：写操作执行期间独占该设备（TTL 仅作为释放路径丢失时的兜底）
        using var lease = leases.AcquireManualOrThrow("device", id, $"Cannot write device '{id}'");
        // A02：进入所有权环境——真实派发边界据此校验租约代次（失去所有权的旧调用被拒绝）。
        using var commandScope = DeviceCommandOwnership.Enter(lease);
        // R01：统一动作授权——未闭合的安全意图阻断所有设备动作入口，并在动作前耐久登记本次意图。
        using var intent = actionAuth.BeginManualIntent("device.writeTags", [id], []);
        await devices.WriteManyAsync(id, request.Values, autoConnect: true, cancellationToken: ct);
        // F02：写入确认成功才解除意图；抛异常/取消时由 Dispose 保留为 Unknown（阻断后续动作）。
        intent.Complete();
        return devices.Get(id);
    }

    public IReadOnlyList<DeviceDescriptor> ListDevices() => devices.List();

    public DeviceDescriptor GetDevice(string id) => devices.Get(id);

    public async Task<DeviceDescriptor> ConnectDeviceAsync(string id, CancellationToken ct)
    {
        await devices.ConnectAsync(id, ct);
        return devices.Get(id);
    }

    public async Task<DeviceDescriptor> DisconnectDeviceAsync(string id, CancellationToken ct)
    {
        await devices.DisconnectAsync(id, ct);
        return devices.Get(id);
    }

    public async Task<DeviceDescriptor> UpdateDeviceSettingsAsync(string id, DeviceRuntimeSettings request, CancellationToken ct)
    {
        production.EnsureDependencyMutationAllowed("device", id);
        devices.ApplySettings(id, request);
        await profiles.UpdateSettingsAsync(id, request, ct);
        return devices.Get(id);
    }

    public Task<DeviceTagSample> ReadTagAsync(string id, string tagId, bool? fresh, CancellationToken ct)
        => devices.ReadTagAsync(id, tagId, fresh ?? false, autoConnect: true, ct);

    public async Task<DeviceTagSample> WriteTagAsync(string id, string tagId, DeviceTagWriteRequest request, CancellationToken ct)
    {
        using var lease = leases.AcquireManualOrThrow("device", id, $"Cannot write device '{id}'");
        // A02：进入所有权环境——真实派发边界据此校验租约代次（失去所有权的旧调用被拒绝）。
        using var commandScope = DeviceCommandOwnership.Enter(lease);
        using var intent = actionAuth.BeginManualIntent("device.writeTag", [id], []);
        await devices.WriteTagAsync(id, tagId, request.Value, autoConnect: true, ct);
        // F02：写入确认成功才解除意图（读回验证通过后再 Complete）。
        var readBack = await devices.ReadTagAsync(id, tagId, fresh: true, autoConnect: true, cancellationToken: ct);
        intent.Complete();
        return readBack;
    }

    public IReadOnlyList<RobotDescriptor> ListRobots() => robots.List();

    public async Task<RobotDescriptor> ConnectRobotAsync(string id, CancellationToken ct)
    {
        await robots.ConnectAsync(id, ct);
        return robots.Get(id);
    }

    public async Task<RobotDescriptor> DisconnectRobotAsync(string id, CancellationToken ct)
    {
        await robots.DisconnectAsync(id, ct);
        return robots.Get(id);
    }

    public async Task<RobotDescriptor> StopRobotAsync(string id, CancellationToken ct)
    {
        await robots.StopAsync(id, ct);
        return robots.Get(id);
    }

    public async Task<RobotDescriptor> ResetRobotFaultAsync(string id, CancellationToken ct)
    {
        await robots.ResetFaultAsync(id, ct);
        return robots.Get(id);
    }

    public async Task<RobotDescriptor> UpdateRobotSettingsAsync(string id, RobotRuntimeSettings request, CancellationToken ct)
    {
        production.EnsureDependencyMutationAllowed("robot", id);
        await robots.ApplySettingsAsync(id, request, ct);
        return robots.Get(id);
    }

    public async Task<object> ExecuteRobotTargetAsync(string id, RobotPanelTargetRequest request, CancellationToken ct)
    {
        // 请求期硬件租约：指令执行期间独占该机器人（TTL 仅作为释放路径丢失时的兜底）
        using var lease = leases.AcquireManualOrThrow("robot", id, $"Cannot command robot '{id}'");
        // A02：进入所有权环境——真实派发边界据此校验租约代次（失去所有权的旧调用被拒绝）。
        using var commandScope = DeviceCommandOwnership.Enter(lease);
        // R01：统一动作授权 + 动作前耐久登记（命令可能被取消/中断，意图必须可追溯）。
        using var intent = actionAuth.BeginManualIntent("robot.command", [], [id]);
        var target = new VisionRobotTarget2D(
            request.X, request.Y, request.RDeg, request.Frame, request.Unit, request.Robot, request.GuidanceMode);

        if (request.Action.Equals("Handshake", StringComparison.OrdinalIgnoreCase))
        {
            var result = await robots.ExecuteHandshakeAsync(id, target, new RobotCommandPolicy(
                TimeoutMs: request.TimeoutMs,
                MaxRetries: request.MaxRetries,
                RetryDelayMs: request.RetryDelayMs,
                AutoConnect: true,
                WaitForComplete: request.WaitForInPosition,
                AutoAck: request.AutoAck), ct);
            // Fix2：只有**确认完成且不再忙碌**的握手才能解除意图——非等待握手会返回
            // Completed=false（机器人仍 Busy），"指令已受理"不等于"动作已完成"。
            if (result.Completed && !result.Robot.Busy)
                intent.Complete();
            else
                intent.MarkUnknown($"robot handshake returned completed={result.Completed}, busy={result.Robot.Busy}");
            return new { result, robot = robots.Get(id) };
        }

        RobotCommandReceipt receipt;
        if (request.Action.Equals("SendTarget", StringComparison.OrdinalIgnoreCase))
        {
            receipt = await robots.SendTargetAsync(id, target, autoConnect: true, ct: ct);
            // F02：仅下发（未等待完成）是异步命令——"指令已被接受"不等于"动作已完成"。
            // 意图保留为 Unknown，直到完成/停止确认或管理员核对。
            intent.MarkUnknown("robot target was accepted without a completion confirmation");
        }
        else
        {
            receipt = await robots.MoveAsync(
                id,
                target,
                autoConnect: true,
                waitForInPosition: request.WaitForInPosition,
                timeout: TimeSpan.FromMilliseconds(Math.Clamp(request.TimeoutMs, 50, 120000)),
                ct: ct);
            if (request.WaitForInPosition) intent.Complete();
            else intent.MarkUnknown("robot move was issued without waiting for an in-position confirmation");
        }

        return new { receipt, robot = robots.Get(id) };
    }

    public async Task<RobotDescriptor> AcknowledgeRobotCommandAsync(string id, long commandId, CancellationToken ct)
    {
        await robots.AcknowledgeAsync(id, commandId, ct);
        return robots.Get(id);
    }

    public Task<IReadOnlyList<RobotCommandTraceRecord>> ListRobotTracesAsync(int? take, string? robotId, CancellationToken ct)
        => robotTraces.ListAsync(take ?? 100, robotId, ct);

    public Task<RobotCommandTraceRecord?> GetRobotTraceAsync(string traceId, CancellationToken ct)
        => robotTraces.GetAsync(traceId, ct);

    public object GetTcpRobotSimulatorStatus() => new
    {
        running = robotSimulator.Running,
        host = "127.0.0.1",
        port = robotSimulator.Port,
        protocol = "newline-delimited JSON request/response"
    };

    public Task<IReadOnlyList<LightControllerDescriptor>> ListLightsAsync(CancellationToken ct)
        => lights.ListAsync(ct);

    public Task<LightControllerDescriptor> GetLightAsync(string id, CancellationToken ct)
        => lights.GetAsync(id, ct);

    public async Task<LightControllerDescriptor> ConnectLightAsync(string id, CancellationToken ct)
    {
        await lights.ConnectAsync(id, ct);
        return await lights.GetAsync(id, ct);
    }

    public async Task<LightControllerDescriptor> DisconnectLightAsync(string id, CancellationToken ct)
    {
        await lights.DisconnectAsync(id, ct);
        return await lights.GetAsync(id, ct);
    }

    public async Task<LightControllerDescriptor> UpdateLightChannelsAsync(string id, LightChannelsUpdateRequest request, CancellationToken ct)
    {
        production.EnsureDependencyMutationAllowed("device", id);
        using var lease = leases.AcquireManualOrThrow(DeviceLeaseResourceKinds.Device, id, $"Update light controller '{id}' channels");
        using var commandScope = DeviceCommandOwnership.Enter(lease);
        using var intent = actionAuth.BeginManualIntent("light.channels.update", [id], []);
        try
        {
            await lights.ApplyChannelsAsync(id, request.Channels, ct);
            intent.Complete();
            return await lights.GetAsync(id, ct);
        }
        catch (Exception ex)
        {
            intent.MarkUnknown($"light channel update failed: {ex.Message}");
            throw;
        }
    }

    public async Task<object> ListOpticalActuatorsAsync(CancellationToken ct)
    {
        var focus = await opticalActuators.ListFocusAsync(ct);
        var polarizers = await opticalActuators.ListPolarizersAsync(ct);
        return new { focus, polarizers };
    }

    public Task<IReadOnlyList<HardwareProvenanceSnapshot>> ListHardwareProvenanceAsync(CancellationToken ct)
        => provenance.ListAsync(ct);

    public Task<HardwareProvenanceSnapshot> CaptureHardwareProvenanceAsync(string kind, string id, CancellationToken ct)
        => provenance.CaptureAsync(kind, id, ct);

    public Task<HardwareProvenanceSnapshot> UpsertHardwareProvenanceAsync(string kind, string id, HardwareProvenanceDeclaration request, CancellationToken ct)
    {
        kind = validator.NormalizeProvenanceKind(kind);
        production.EnsureDependencyMutationAllowed(kind, id);
        return provenance.UpsertAsync(kind, id, request, ct);
    }

    public Task<bool> DeleteHardwareProvenanceAsync(string kind, string id, CancellationToken ct)
    {
        kind = validator.NormalizeProvenanceKind(kind);
        production.EnsureDependencyMutationAllowed(kind, id);
        return provenance.DeleteDeclarationAsync(kind, id, ct);
    }

    /// <summary>
    /// R3-03（2026-10-13 R3 审查）：注册的成功/失败语义必须与状态一致。
    /// </summary>
    private async Task<DeviceDescriptor> RegisterDeviceAsync(DeviceProfile profile, CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("DeviceRegistration");
        validator.ValidateRegistration(profile);
        var driver = DeviceDriverFactory.Create(profile);
        devices.Register(driver);
        try
        {
            await profiles.SaveAsync(profile, ct);
        }
        catch (OperationCanceledException)
        {
            await RollBackRegistrationAsync(profile.Id, logger);
            throw;
        }
        catch (Exception ex)
        {
            await RollBackRegistrationAsync(profile.Id, logger);
            throw new ApiConflictException(
                $"Device '{profile.Id}' was not registered: its profile could not be persisted ({ex.Message}). " +
                "The runtime registration was rolled back; fix the cause and register again.", ex);
        }
        return devices.Get(profile.Id);
    }

    private async Task RollBackRegistrationAsync(string id, ILogger logger)
    {
        try
        {
            await devices.RemoveAsync(id, CancellationToken.None);
        }
        catch (Exception cleanupError)
        {
            logger.LogError(cleanupError,
                "Failed to roll back device registration '{DeviceId}' after a persistence failure; the runtime entry may remain until restart.",
                id);
        }
    }
}
