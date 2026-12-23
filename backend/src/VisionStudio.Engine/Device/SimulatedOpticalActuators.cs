using System.Collections.Concurrent;

namespace VisionStudio.Engine.Device;

/// <summary>电动对焦/变焦执行器模拟器：支持连续位置调节与手动模式回退模拟。</summary>
public sealed class SimulatedFocusActuatorDevice : IFocusActuatorDevice
{
    private readonly object _gate = new();
    private bool _connected;
    private double _positionMm;
    private string? _lastError;
    private DateTimeOffset _updatedAt = DateTimeOffset.UtcNow;

    public SimulatedFocusActuatorDevice(
        string id = "focus-sim-1",
        string name = "Simulated Motorized Focus Lens",
        bool isMotorized = true,
        double minPositionMm = 0.0,
        double maxPositionMm = 50.0,
        double initialPositionMm = 25.0,
        double stepResolutionMm = 0.05)
    {
        Id = id;
        Name = name;
        IsMotorized = isMotorized;
        MinPositionMm = minPositionMm;
        MaxPositionMm = maxPositionMm;
        StepResolutionMm = stepResolutionMm;
        _positionMm = Math.Clamp(initialPositionMm, minPositionMm, maxPositionMm);
    }

    public string Id { get; }
    public string Name { get; }
    public bool IsMotorized { get; }
    public double MinPositionMm { get; }
    public double MaxPositionMm { get; }
    public double StepResolutionMm { get; }
    public bool IsConnected { get { lock (_gate) return _connected; } }

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _connected = true;
            _lastError = null;
            _updatedAt = DateTimeOffset.UtcNow;
        }
        return Task.CompletedTask;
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

    public Task MoveToAsync(double positionMm, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(positionMm) || positionMm < MinPositionMm || positionMm > MaxPositionMm)
            throw new ArgumentOutOfRangeException(nameof(positionMm), $"Focus position must be in [{MinPositionMm}, {MaxPositionMm}] mm.");

        lock (_gate)
        {
            if (!_connected) throw new InvalidOperationException($"Focus actuator '{Id}' is not connected.");
            _positionMm = positionMm;
            _lastError = null;
            _updatedAt = DateTimeOffset.UtcNow;
        }
        return Task.CompletedTask;
    }

    public Task<FocusActuatorStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(new FocusActuatorStatus(
                Id, Name, _connected, IsMotorized, _positionMm,
                MinPositionMm, MaxPositionMm, StepResolutionMm,
                IsHomed: _connected, _lastError, _updatedAt));
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) _connected = false;
        return ValueTask.CompletedTask;
    }
}

/// <summary>偏振器模拟器：支持 Bypass / LinearAngle (0..180°) / Crossed / Manual 模式。</summary>
public sealed class SimulatedPolarizerDevice : IPolarizerDevice
{
    private readonly object _gate = new();
    private bool _connected;
    private PolarizerMode _mode;
    private double _angleDeg;
    private string? _lastError;
    private DateTimeOffset _updatedAt = DateTimeOffset.UtcNow;

    public SimulatedPolarizerDevice(
        string id = "polarizer-sim-1",
        string name = "Simulated Motorized Polarizer",
        bool isMotorized = true,
        PolarizerMode initialMode = PolarizerMode.Bypass,
        double initialAngleDeg = 0.0)
    {
        Id = id;
        Name = name;
        IsMotorized = isMotorized;
        _mode = initialMode;
        _angleDeg = Math.Clamp(initialAngleDeg, 0.0, 180.0);
    }

    public string Id { get; }
    public string Name { get; }
    public bool IsMotorized { get; }
    public bool IsConnected { get { lock (_gate) return _connected; } }

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _connected = true;
            _lastError = null;
            _updatedAt = DateTimeOffset.UtcNow;
        }
        return Task.CompletedTask;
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

    public Task SetPolarizationAsync(PolarizerMode mode, double angleDeg, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(angleDeg) || angleDeg < 0.0 || angleDeg > 180.0)
            throw new ArgumentOutOfRangeException(nameof(angleDeg), "Polarizer angle must be in [0, 180] degrees.");

        lock (_gate)
        {
            if (!_connected) throw new InvalidOperationException($"Polarizer '{Id}' is not connected.");
            _mode = mode;
            _angleDeg = mode == PolarizerMode.Crossed ? 90.0 : angleDeg;
            _lastError = null;
            _updatedAt = DateTimeOffset.UtcNow;
        }
        return Task.CompletedTask;
    }

    public Task<PolarizerStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(new PolarizerStatus(
                Id, Name, _connected, IsMotorized, _mode, _angleDeg,
                MinAngleDeg: 0.0, MaxAngleDeg: 180.0, _lastError, _updatedAt));
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) _connected = false;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Process-level registry for focus actuators and polarizers used by optical tuning.</summary>
public sealed class OpticalActuatorRegistry : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, IFocusActuatorDevice> _focusDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IPolarizerDevice> _polarizers = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public void RegisterFocus(IFocusActuatorDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_focusDevices.TryAdd(device.Id, device))
            throw new InvalidOperationException($"Focus actuator '{device.Id}' is already registered.");
    }

    public void RegisterPolarizer(IPolarizerDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_polarizers.TryAdd(device.Id, device))
            throw new InvalidOperationException($"Polarizer '{device.Id}' is already registered.");
    }

    public IFocusActuatorDevice? FindFocus(string? id)
        => string.IsNullOrWhiteSpace(id) ? null : _focusDevices.GetValueOrDefault(id);

    public IPolarizerDevice? FindPolarizer(string? id)
        => string.IsNullOrWhiteSpace(id) ? null : _polarizers.GetValueOrDefault(id);

    public async Task<IReadOnlyList<FocusActuatorStatus>> ListFocusAsync(CancellationToken ct = default)
    {
        var list = new List<FocusActuatorStatus>();
        foreach (var d in _focusDevices.Values.OrderBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
            list.Add(await d.GetStatusAsync(ct));
        return list;
    }

    public async Task<IReadOnlyList<PolarizerStatus>> ListPolarizersAsync(CancellationToken ct = default)
    {
        var list = new List<PolarizerStatus>();
        foreach (var d in _polarizers.Values.OrderBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
            list.Add(await d.GetStatusAsync(ct));
        return list;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var d in _focusDevices.Values) { try { await d.DisposeAsync(); } catch { /* best-effort: 聚焦设备释放失败不阻断其余清理 */ } }
        foreach (var d in _polarizers.Values) { try { await d.DisposeAsync(); } catch { /* best-effort: 偏振片释放失败不阻断其余清理 */ } }
        _focusDevices.Clear();
        _polarizers.Clear();
    }
}
