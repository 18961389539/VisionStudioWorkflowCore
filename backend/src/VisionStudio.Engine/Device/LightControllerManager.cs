using System.Collections.Concurrent;

namespace VisionStudio.Engine.Device;

public sealed record LightControllerDescriptor(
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

/// <summary>Process-level manager for multi-channel light controllers.</summary>
public sealed class LightControllerManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ILightControllerDevice> _devices =
        new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public void Register(ILightControllerDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_devices.TryAdd(device.Id, device))
            throw new InvalidOperationException($"Light controller '{device.Id}' is already registered.");
    }

    public bool TryGet(string id, out ILightControllerDevice? device) => _devices.TryGetValue(id, out device);

    public ILightControllerDevice Require(string id) =>
        Volatile.Read(ref _disposed) != 0
            ? throw new ObjectDisposedException(nameof(LightControllerManager))
            : _devices.TryGetValue(id, out var device)
                ? device
                : throw new KeyNotFoundException($"Light controller '{id}' is not registered.");

    public async Task<IReadOnlyList<LightControllerDescriptor>> ListAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<LightControllerDescriptor>();
        foreach (var device in _devices.Values.OrderBy(d => d.Id, StringComparer.OrdinalIgnoreCase))
        {
            items.Add(await GetDescriptorAsync(device, cancellationToken));
        }
        return items;
    }

    public async Task<LightControllerDescriptor> GetAsync(string id, CancellationToken cancellationToken = default)
        => await GetDescriptorAsync(Require(id), cancellationToken);

    public Task ConnectAsync(string id, CancellationToken cancellationToken = default)
        => Require(id).ConnectAsync(cancellationToken);

    public Task DisconnectAsync(string id, CancellationToken cancellationToken = default)
        => Require(id).DisconnectAsync(cancellationToken);

    public async Task ApplyChannelsAsync(string id, IReadOnlyList<LightChannelState> channels, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var device = Require(id);
        if (!device.IsConnected)
            await device.ConnectAsync(cancellationToken);

        foreach (var ch in channels)
        {
            await device.SetChannelEnabledAsync(ch.Channel, ch.Enabled, cancellationToken);
            await device.SetChannelIntensityAsync(ch.Channel, ch.Intensity, cancellationToken);
            await device.SetStrobeAsync(ch.Channel, ch.StrobeDurationUs, ch.TriggerSource, cancellationToken);
        }
    }

    public async Task<bool> RemoveAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!_devices.TryRemove(id, out var device)) return false;
        await device.DisposeAsync();
        return true;
    }

    private static async Task<LightControllerDescriptor> GetDescriptorAsync(ILightControllerDevice device, CancellationToken cancellationToken)
    {
        var status = await device.GetStatusAsync(cancellationToken);
        return new LightControllerDescriptor(
            status.Id,
            status.Name,
            status.Vendor,
            status.Model,
            status.Connected,
            status.ChannelCount,
            status.Channels,
            status.TemperatureC,
            status.TriggerCount,
            status.LastError,
            status.UpdatedAt);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var device in _devices.Values)
        {
            try { await device.DisposeAsync(); } catch { /* best-effort: 单个光源释放失败不阻断其余设备清理 */ }
        }
        _devices.Clear();
    }
}
