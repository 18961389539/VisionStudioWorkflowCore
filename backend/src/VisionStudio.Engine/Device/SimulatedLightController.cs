using System.Globalization;
using VisionStudio.Engine.Hardware;
using VisionStudio.Engine.Provenance;

namespace VisionStudio.Engine.Device;

/// <summary>
/// 多通道工业光源控制器模拟器：支持亮度调节（0..255）、开关通道、频闪脉宽（us）、
/// 软/硬触发计数、网络/串口抖动与断线重连注入，并提供标准 ASCII 协议指令解析供串口模拟器挂接。
/// </summary>
public sealed class SimulatedLightController : ILightControllerDevice, IHardwareProvenanceProvider
{
    private readonly object _gate = new();
    private readonly LightChannelState[] _channels;
    private readonly NetworkFaultInjector _faults;
    private bool _connected;
    private long _triggerCount;
    private string? _lastError;
    private DateTimeOffset _updatedAt = DateTimeOffset.UtcNow;

    public SimulatedLightController(
        string id = "light-sim-1",
        string name = "Simulated LED Light Controller",
        int channelCount = 4,
        NetworkFaultInjector? faultInjector = null)
    {
        Id = id;
        Name = name;
        ChannelCount = Math.Clamp(channelCount, 1, 16);
        _faults = faultInjector ?? new NetworkFaultInjector();
        _channels = Enumerable.Range(1, ChannelCount)
            .Select(ch => new LightChannelState(ch, Enabled: false, Intensity: 128, StrobeDurationUs: 150, TriggerSource: "Software"))
            .ToArray();
    }

    public string Id { get; }
    public string Name { get; }
    public string Vendor => "VisionStudio";
    public string Model => $"SimLight-{ChannelCount}CH";
    public int ChannelCount { get; }
    public bool IsConnected { get { lock (_gate) return _connected; } }
    public NetworkFaultInjector FaultInjector => _faults;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("LightController.Connect", cancellationToken);
        lock (_gate)
        {
            _connected = true;
            _lastError = null;
            _updatedAt = DateTimeOffset.UtcNow;
        }
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _connected = false;
            _updatedAt = DateTimeOffset.UtcNow;
        }
        return Task.CompletedTask;
    }

    public async Task SetChannelIntensityAsync(int channel, int intensity, CancellationToken cancellationToken = default)
    {
        ValidateChannel(channel);
        if (intensity is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(intensity), "Intensity must be in 0..255.");
        await ApplyIoAsync("LightController.SetIntensity", cancellationToken);
        lock (_gate)
        {
            _channels[channel - 1] = _channels[channel - 1] with { Intensity = intensity };
            _updatedAt = DateTimeOffset.UtcNow;
        }
    }

    public async Task SetChannelEnabledAsync(int channel, bool enabled, CancellationToken cancellationToken = default)
    {
        ValidateChannel(channel);
        await ApplyIoAsync("LightController.SetEnabled", cancellationToken);
        lock (_gate)
        {
            _channels[channel - 1] = _channels[channel - 1] with { Enabled = enabled };
            _updatedAt = DateTimeOffset.UtcNow;
        }
    }

    public async Task SetStrobeAsync(int channel, int durationUs, string triggerSource = "Software", CancellationToken cancellationToken = default)
    {
        ValidateChannel(channel);
        if (durationUs is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(durationUs), "Strobe duration must be 1..1000000 us.");
        await ApplyIoAsync("LightController.SetStrobe", cancellationToken);
        lock (_gate)
        {
            _channels[channel - 1] = _channels[channel - 1] with
            {
                StrobeDurationUs = durationUs,
                TriggerSource = string.IsNullOrWhiteSpace(triggerSource) ? "Software" : triggerSource.Trim()
            };
            _updatedAt = DateTimeOffset.UtcNow;
        }
    }

    public async Task TriggerStrobeAsync(int? channel = null, CancellationToken cancellationToken = default)
    {
        if (channel is { } ch) ValidateChannel(ch);
        await ApplyIoAsync("LightController.TriggerStrobe", cancellationToken);
        lock (_gate)
        {
            _triggerCount++;
            _updatedAt = DateTimeOffset.UtcNow;
        }
    }

    public async Task<LightControllerStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("LightController.GetStatus", cancellationToken);
        lock (_gate)
        {
            return new LightControllerStatus(
                Id, Name, Vendor, Model, _connected, ChannelCount,
                _channels.ToArray(),
                TemperatureC: 36.5 + (_channels.Count(c => c.Enabled) * 0.8),
                TriggerCount: _triggerCount,
                LastError: _lastError,
                UpdatedAt: _updatedAt);
        }
    }

    /// <summary>
    /// 串口/TCP ASCII 指令处理器：支持 <c>SC&lt;ch&gt;=&lt;val&gt;</c>（亮度）、<c>EN&lt;ch&gt;=0|1</c>、
    /// <c>ST&lt;ch&gt;=&lt;us&gt;</c>（脉宽）、<c>TRIG</c> 与 <c>STATUS?</c>。
    /// </summary>
    public string ProcessAsciiCommand(string rawCommand)
    {
        var cmd = (rawCommand ?? string.Empty).Trim();
        if (cmd.Length == 0) return "ERR:EMPTY\r\n";
        try
        {
            if (cmd.Equals("STATUS?", StringComparison.OrdinalIgnoreCase))
            {
                lock (_gate)
                    return $"OK:CH={ChannelCount},TRIG={_triggerCount},ON={string.Join(',', _channels.Select(c => c.Enabled ? c.Intensity : 0))}\r\n";
            }
            if (cmd.Equals("TRIG", StringComparison.OrdinalIgnoreCase))
            {
                TriggerStrobeAsync().GetAwaiter().GetResult();
                return $"OK:TRIG={Interlocked.Read(ref _triggerCount)}\r\n";
            }
            var eq = cmd.IndexOf('=');
            if (eq > 2 && int.TryParse(cmd[2..eq], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ch))
            {
                var arg = cmd[(eq + 1)..];
                if (cmd.StartsWith("SC", StringComparison.OrdinalIgnoreCase) && int.TryParse(arg, out var val))
                {
                    SetChannelIntensityAsync(ch, val).GetAwaiter().GetResult();
                    return $"OK:SC{ch}={val}\r\n";
                }
                if (cmd.StartsWith("EN", StringComparison.OrdinalIgnoreCase))
                {
                    var en = arg is "1" or "true" or "TRUE";
                    SetChannelEnabledAsync(ch, en).GetAwaiter().GetResult();
                    return $"OK:EN{ch}={(en ? 1 : 0)}\r\n";
                }
                if (cmd.StartsWith("ST", StringComparison.OrdinalIgnoreCase) && int.TryParse(arg, out var us))
                {
                    SetStrobeAsync(ch, us).GetAwaiter().GetResult();
                    return $"OK:ST{ch}={us}\r\n";
                }
            }
            return $"ERR:UNKNOWN({cmd})\r\n";
        }
        catch (Exception ex)
        {
            lock (_gate) _lastError = ex.Message;
            return $"ERR:{ex.Message}\r\n";
        }
    }

    public HardwareProvenanceData GetHardwareProvenance() => new(
        Manufacturer: Vendor,
        ProductName: Name,
        Model: Model,
        SerialNumber: Id,
        HardwareRevision: "sim-v1",
        FirmwareVersion: "simulated",
        Attributes: new Dictionary<string, string> { ["simulation"] = "true", ["channels"] = ChannelCount.ToString(CultureInfo.InvariantCulture) });

    private async Task ApplyIoAsync(string op, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_connected) throw new InvalidOperationException($"Light controller '{Id}' is not connected.");
        }
        try
        {
            await _faults.ApplyAsync(op, ct);
        }
        catch (Exception ex)
        {
            lock (_gate) _lastError = ex.Message;
            throw;
        }
    }

    private void ValidateChannel(int channel)
    {
        if (channel < 1 || channel > ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel), $"Channel must be within 1..{ChannelCount}.");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
