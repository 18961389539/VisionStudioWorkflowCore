namespace VisionStudio.Engine.Device;

public sealed record LightChannelState(
    int Channel,
    bool Enabled,
    int Intensity,
    int StrobeDurationUs = 100,
    string TriggerSource = "Software");

public sealed record LightControllerStatus(
    string Id,
    string Name,
    string Vendor,
    string Model,
    bool Connected,
    int ChannelCount,
    IReadOnlyList<LightChannelState> Channels,
    double TemperatureC,
    long TriggerCount,
    string? LastError,
    DateTimeOffset UpdatedAt);

/// <summary>光源控制器硬件抽象契约：统一连续调光、频闪脉宽与触发源控制。</summary>
public interface ILightControllerDevice : IAsyncDisposable
{
    string Id { get; }
    string Name { get; }
    string Vendor { get; }
    string Model { get; }
    int ChannelCount { get; }
    bool IsConnected { get; }

    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task SetChannelIntensityAsync(int channel, int intensity, CancellationToken cancellationToken = default);
    Task SetChannelEnabledAsync(int channel, bool enabled, CancellationToken cancellationToken = default);
    Task SetStrobeAsync(int channel, int durationUs, string triggerSource = "Software", CancellationToken cancellationToken = default);
    Task TriggerStrobeAsync(int? channel = null, CancellationToken cancellationToken = default);
    Task<LightControllerStatus> GetStatusAsync(CancellationToken cancellationToken = default);
}
