using VisionStudio.Engine.Hardware;

namespace VisionStudio.Engine.Robot;

/// <summary>
/// 可注入网络抖动与断线重连的机器人适配器包装器：
/// 在保留真实 6 位工业握手状态机的同时，对连接、下发与运动指令注入可控网络故障，
/// 用于验证 <see cref="RobotManager"/> 与产线恢复链路。
/// </summary>
public sealed class FaultInjectableRobotAdapter : IRobot2DAdapter
{
    private readonly IRobot2DAdapter _inner;
    private readonly NetworkFaultInjector _faults;

    public FaultInjectableRobotAdapter(IRobot2DAdapter inner, NetworkFaultInjector? faultInjector = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _faults = faultInjector ?? new NetworkFaultInjector();
    }

    public NetworkFaultInjector FaultInjector => _faults;
    public string Id => _inner.Id;
    public string Name => _inner.Name;
    public string Vendor => _inner.Vendor;
    public string Model => _inner.Model;
    public string Driver => _inner.Driver;
    public string BaseFrame => _inner.BaseFrame;
    public string Unit => _inner.Unit;
    public RobotCapabilities Capabilities => _inner.Capabilities;

    public RobotDescriptor Snapshot()
    {
        var snap = _inner.Snapshot();
        var stats = _faults.SnapshotStats();
        return stats.LinkDisconnected
            ? snap with { ConnectionState = RobotConnectionState.Faulted, Error = snap.Error ?? "Simulated robot link disconnected." }
            : snap;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("Robot.Connect", cancellationToken);
        await _inner.ConnectAsync(cancellationToken);
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
        => _inner.DisconnectAsync(cancellationToken);

    public async Task ApplySettingsAsync(RobotRuntimeSettings settings, CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("Robot.ApplySettings", cancellationToken);
        await _inner.ApplySettingsAsync(settings, cancellationToken);
    }

    public async Task<RobotCommandReceipt> SendTargetAsync(VisionRobotTarget2D target, CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("Robot.SendTarget", cancellationToken);
        return await _inner.SendTargetAsync(target, cancellationToken);
    }

    public async Task<RobotCommandReceipt> MoveToAsync(VisionRobotTarget2D target, CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("Robot.MoveTo", cancellationToken);
        return await _inner.MoveToAsync(target, cancellationToken);
    }

    public async Task AcknowledgeAsync(long commandId, CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("Robot.Acknowledge", cancellationToken);
        await _inner.AcknowledgeAsync(commandId, cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("Robot.Stop", cancellationToken);
        await _inner.StopAsync(cancellationToken);
    }

    public async Task ResetFaultAsync(CancellationToken cancellationToken = default)
    {
        _faults.ResetLink();
        await _inner.ResetFaultAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
