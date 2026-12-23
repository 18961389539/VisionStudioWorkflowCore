namespace VisionStudio.Engine.Device;

public sealed record FocusActuatorStatus(
    string Id,
    string Name,
    bool Connected,
    bool Motorized,
    double PositionMm,
    double MinPositionMm,
    double MaxPositionMm,
    double StepResolutionMm,
    bool IsHomed,
    string? LastError,
    DateTimeOffset UpdatedAt);

/// <summary>电动对焦/变焦执行器硬件抽象契约；无电动执行器时可由 IsMotorized=false 走手动调节回退。</summary>
public interface IFocusActuatorDevice : IAsyncDisposable
{
    string Id { get; }
    string Name { get; }
    bool IsConnected { get; }
    bool IsMotorized { get; }
    double MinPositionMm { get; }
    double MaxPositionMm { get; }

    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task MoveToAsync(double positionMm, CancellationToken cancellationToken = default);
    Task<FocusActuatorStatus> GetStatusAsync(CancellationToken cancellationToken = default);
}

public enum PolarizerMode
{
    Bypass,
    LinearAngle,
    Crossed,
    Manual
}

public sealed record PolarizerStatus(
    string Id,
    string Name,
    bool Connected,
    bool Motorized,
    PolarizerMode Mode,
    double AngleDeg,
    double MinAngleDeg,
    double MaxAngleDeg,
    string? LastError,
    DateTimeOffset UpdatedAt);

/// <summary>偏振片/偏振模块硬件抽象契约；支持电动偏振角度切换与手动偏振配置回退。</summary>
public interface IPolarizerDevice : IAsyncDisposable
{
    string Id { get; }
    string Name { get; }
    bool IsConnected { get; }
    bool IsMotorized { get; }

    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task SetPolarizationAsync(PolarizerMode mode, double angleDeg, CancellationToken cancellationToken = default);
    Task<PolarizerStatus> GetStatusAsync(CancellationToken cancellationToken = default);
}
