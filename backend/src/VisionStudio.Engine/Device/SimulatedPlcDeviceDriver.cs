using System.Collections.Concurrent;
using System.Diagnostics;
using VisionStudio.Engine.Hardware;
using VisionStudio.Engine.Provenance;

namespace VisionStudio.Engine.Device;

/// <summary>
/// 工业 PLC 模拟器（支持批量读写、协议诊断、网络抖动注入与断线重连模拟）。
/// </summary>
public sealed class SimulatedPlcDeviceDriver :
    IDeviceDriver,
    IDeviceBatchDriver,
    IDeviceDiagnosticsProvider,
    IHardwareProvenanceProvider
{
    private readonly ConcurrentDictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DeviceTagDefinition> _tags;
    private readonly object _gate = new();
    private readonly NetworkFaultInjector _faults;
    private DeviceConnectionState _state = DeviceConnectionState.Disconnected;
    private string? _error;
    private long _transactions;
    private long _batchReads;
    private long _batchWrites;
    private double _lastRoundTripMs;
    private double _totalRoundTripMs;
    private DateTimeOffset? _lastTransactionAt;
    private string? _lastProtocolError;
    private long _cycleCounter;

    public SimulatedPlcDeviceDriver(
        string id = "sim-plc-1",
        string name = "Simulated Industrial PLC",
        string protocol = "Simulated/ModbusTCP",
        NetworkFaultInjector? faultInjector = null)
    {
        Id = id;
        Name = name;
        Protocol = protocol;
        _faults = faultInjector ?? new NetworkFaultInjector();
        Tags =
        [
            new("ready", "PLC Ready", "00001", DeviceTagDataType.Boolean, false),
            new("trigger", "Vision Trigger", "00002", DeviceTagDataType.Boolean, true),
            new("resultReady", "Result Ready", "00003", DeviceTagDataType.Boolean, true),
            new("resultOk", "Result OK", "00004", DeviceTagDataType.Boolean, true),
            new("hostHeartbeat", "Host Heartbeat", "00005", DeviceTagDataType.Boolean, true),
            new("deviceHeartbeat", "PLC Heartbeat", "00006", DeviceTagDataType.Boolean, false),
            new("resultX", "Result X", "40001", DeviceTagDataType.Double, true, "mm"),
            new("resultY", "Result Y", "40003", DeviceTagDataType.Double, true, "mm"),
            new("resultR", "Result R", "40005", DeviceTagDataType.Double, true, "deg"),
            new("cycleCounter", "Cycle Counter", "40007", DeviceTagDataType.Integer, false),
            new("recipe", "Recipe", "40009", DeviceTagDataType.Integer, true),
            new("statusText", "Status Text", "STR001", DeviceTagDataType.String, true)
        ];
        _tags = Tags.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var tag in Tags)
            _values[tag.Id] = tag.DataType switch
            {
                DeviceTagDataType.Boolean => false,
                DeviceTagDataType.Integer => 0L,
                DeviceTagDataType.Double => 0d,
                DeviceTagDataType.String => string.Empty,
                _ => null
            };
        _values["ready"] = true;
        _values["statusText"] = "Simulated PLC Ready";
    }

    public string Id { get; }
    public string Name { get; }
    public string Vendor => "VisionStudio";
    public string Model => "Simulated PLC";
    public string Driver => "SimulatedPlc";
    public string Protocol { get; }
    public string Endpoint => $"sim-plc://{Id}";
    public NetworkFaultInjector FaultInjector => _faults;
    public DeviceConnectionState ConnectionState { get { lock (_gate) return _state; } }
    public string? Error { get { lock (_gate) return _error; } }
    public IReadOnlyList<DeviceTagDefinition> Tags { get; }

    public DeviceDriverCapabilities Capabilities { get; } = new(
        SupportsBatchRead: true,
        SupportsBatchWrite: true,
        SupportsDiagnostics: true,
        RealIo: false,
        SupportsString: true);

    public DeviceProtocolDiagnostics ProtocolDiagnostics
    {
        get
        {
            lock (_gate)
            {
                return new DeviceProtocolDiagnostics(
                    _transactions,
                    _batchReads,
                    _batchWrites,
                    Math.Round(_lastRoundTripMs, 3),
                    _transactions == 0 ? 0 : Math.Round(_totalRoundTripMs / _transactions, 3),
                    _lastTransactionAt,
                    _lastProtocolError);
            }
        }
    }

    public void InjectDisconnect(string? reason = null)
    {
        _faults.InjectDisconnect(reason);
        lock (_gate)
        {
            _state = DeviceConnectionState.Faulted;
            _error = reason ?? "Simulated PLC disconnect.";
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _state = DeviceConnectionState.Connecting;
            _error = null;
        }
        try
        {
            await _faults.ApplyAsync("PLC.Connect", cancellationToken);
            lock (_gate)
            {
                _state = DeviceConnectionState.Connected;
                _error = null;
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _state = DeviceConnectionState.Faulted;
                _error = ex.Message;
                _lastProtocolError = ex.Message;
            }
            throw new DeviceDisconnectedException($"Simulated PLC '{Id}' connect failed: {ex.Message}");
        }
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _state = DeviceConnectionState.Disconnected;
            _error = null;
        }
        return Task.CompletedTask;
    }

    public async Task<DeviceTagSample> ReadAsync(string tagId, CancellationToken cancellationToken = default)
    {
        var list = await ReadManyAsync([tagId], cancellationToken);
        return list[0];
    }

    public async Task WriteAsync(string tagId, object? value, CancellationToken cancellationToken = default)
        => await WriteManyAsync(new Dictionary<string, object?> { [tagId] = value }, cancellationToken);

    public async Task<IReadOnlyList<DeviceTagSample>> ReadManyAsync(IReadOnlyList<string> tagIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tagIds);
        EnsureConnected();
        var sw = Stopwatch.StartNew();
        try
        {
            await _faults.ApplyAsync("PLC.ReadMany", cancellationToken);
            var hb = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 500) % 2 == 0;
            _values["deviceHeartbeat"] = hb;
            var now = DateTimeOffset.UtcNow;
            var samples = new List<DeviceTagSample>(tagIds.Count);
            foreach (var id in tagIds)
            {
                var tag = RequireTag(id);
                _values.TryGetValue(tag.Id, out var v);
                samples.Add(new DeviceTagSample(Id, tag.Id, tag.DataType, v, DeviceTagQuality.Good, now));
            }
            sw.Stop();
            RecordTransaction(sw.Elapsed.TotalMilliseconds, batchRead: tagIds.Count > 1, batchWrite: false, null);
            return samples;
        }
        catch (TimeoutException ex)
        {
            sw.Stop();
            RecordFault(sw.Elapsed.TotalMilliseconds, ex.Message);
            throw new DeviceProtocolTimeoutException(ex.Message);
        }
        catch (IOException ex)
        {
            sw.Stop();
            RecordFault(sw.Elapsed.TotalMilliseconds, ex.Message);
            throw new DeviceDisconnectedException(ex.Message);
        }
    }

    public async Task WriteManyAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        EnsureConnected();
        var sw = Stopwatch.StartNew();
        try
        {
            await _faults.ApplyAsync("PLC.WriteMany", cancellationToken);
            foreach (var (key, val) in values)
            {
                var tag = RequireTag(key);
                if (!tag.Writable)
                    throw new DeviceWriteNotAllowedException($"Tag '{tag.Id}' ({tag.Address}) is read-only.");
                _values[tag.Id] = DeviceValueConversion.ConvertTo(tag.DataType, val);
                if (tag.Id.Equals("resultReady", StringComparison.OrdinalIgnoreCase) && val is true)
                    _values["cycleCounter"] = Interlocked.Increment(ref _cycleCounter);
            }
            sw.Stop();
            RecordTransaction(sw.Elapsed.TotalMilliseconds, batchRead: false, batchWrite: values.Count > 1, null);
        }
        catch (TimeoutException ex)
        {
            sw.Stop();
            RecordFault(sw.Elapsed.TotalMilliseconds, ex.Message);
            throw new DeviceProtocolTimeoutException(ex.Message);
        }
        catch (IOException ex)
        {
            sw.Stop();
            RecordFault(sw.Elapsed.TotalMilliseconds, ex.Message);
            throw new DeviceDisconnectedException(ex.Message);
        }
    }

    public HardwareProvenanceData GetHardwareProvenance() => new(
        Manufacturer: Vendor,
        ProductName: Name,
        Model: Model,
        SerialNumber: Id,
        HardwareRevision: "sim-v2",
        FirmwareVersion: "simulated",
        ControllerVersion: Protocol,
        Attributes: new Dictionary<string, string> { ["simulation"] = "true", ["batchIo"] = "true" });

    private void EnsureConnected()
    {
        lock (_gate)
        {
            if (_state != DeviceConnectionState.Connected)
                throw new DeviceDisconnectedException($"Simulated PLC '{Id}' is {_state}.");
        }
    }

    private DeviceTagDefinition RequireTag(string id)
        => _tags.TryGetValue(id, out var tag)
            ? tag
            : throw new DeviceTagNotFoundException($"Tag '{id}' does not exist on simulated PLC '{Id}'.");

    private void RecordTransaction(double ms, bool batchRead, bool batchWrite, string? err)
    {
        lock (_gate)
        {
            _transactions++;
            if (batchRead) _batchReads++;
            if (batchWrite) _batchWrites++;
            _lastRoundTripMs = ms;
            _totalRoundTripMs += ms;
            _lastTransactionAt = DateTimeOffset.UtcNow;
            _lastProtocolError = err;
        }
    }

    private void RecordFault(double ms, string error)
    {
        lock (_gate)
        {
            _state = DeviceConnectionState.Faulted;
            _error = error;
            _lastRoundTripMs = ms;
            _lastTransactionAt = DateTimeOffset.UtcNow;
            _lastProtocolError = error;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
