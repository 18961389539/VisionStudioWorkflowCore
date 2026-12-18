namespace VisionStudio.Engine.Hardware;

/// <summary>
/// 确定性网络/链路故障与抖动配置：供相机、PLC、机器人、光源控制器与串口模拟器共用。
/// </summary>
public sealed record NetworkFaultProfile(
    int MinDelayMs = 0,
    int MaxDelayMs = 0,
    double PacketDropRate = 0,
    double TimeoutRate = 0,
    int DisconnectAfterOperations = 0,
    int AutoRecoverAfterFailures = 0,
    int Seed = 20261218)
{
    public static NetworkFaultProfile None { get; } = new();
}

public sealed record NetworkFaultStats(
    long TotalOperations,
    long DelayedOperations,
    long DroppedOperations,
    long TimeoutOperations,
    long SimulatedDisconnects,
    long Recoveries,
    double LastLatencyMs,
    bool LinkDisconnected);

/// <summary>
/// 线程安全的网络抖动、丢包、超时与断线重连注入器。
/// </summary>
public sealed class NetworkFaultInjector
{
    private readonly object _gate = new();
    private Random _random;
    private NetworkFaultProfile _profile;
    private long _totalOps;
    private long _delayedOps;
    private long _droppedOps;
    private long _timeoutOps;
    private long _disconnects;
    private long _recoveries;
    private double _lastLatencyMs;
    private bool _linkDisconnected;
    private string? _disconnectReason;
    private int _remainingManualFailures;
    private int _failuresSinceDisconnect;

    public NetworkFaultInjector(NetworkFaultProfile? profile = null)
    {
        _profile = Normalize(profile ?? NetworkFaultProfile.None);
        _random = new Random(_profile.Seed);
    }

    public NetworkFaultProfile Profile
    {
        get { lock (_gate) return _profile; }
        set
        {
            lock (_gate)
            {
                _profile = Normalize(value ?? NetworkFaultProfile.None);
                _random = new Random(_profile.Seed);
            }
        }
    }

    public void InjectDisconnect(string? reason = null)
    {
        lock (_gate)
        {
            _linkDisconnected = true;
            _disconnectReason = reason ?? "Simulated link disconnect.";
            _failuresSinceDisconnect = 0;
            _disconnects++;
        }
    }

    public void InjectTransientFailures(int count)
    {
        lock (_gate)
        {
            _remainingManualFailures = Math.Max(0, count);
        }
    }

    public void ResetLink()
    {
        lock (_gate)
        {
            if (_linkDisconnected) _recoveries++;
            _linkDisconnected = false;
            _disconnectReason = null;
            _failuresSinceDisconnect = 0;
            _remainingManualFailures = 0;
        }
    }

    public NetworkFaultStats SnapshotStats()
    {
        lock (_gate)
        {
            return new NetworkFaultStats(
                _totalOps, _delayedOps, _droppedOps, _timeoutOps,
                _disconnects, _recoveries, _lastLatencyMs, _linkDisconnected);
        }
    }

    public async Task ApplyAsync(string operationName, CancellationToken cancellationToken = default)
    {
        int delayMs = 0;
        string? throwKind = null;
        string? message = null;

        lock (_gate)
        {
            _totalOps++;

            if (_linkDisconnected)
            {
                if (_profile.AutoRecoverAfterFailures > 0 && _failuresSinceDisconnect >= _profile.AutoRecoverAfterFailures)
                {
                    _linkDisconnected = false;
                    _disconnectReason = null;
                    _failuresSinceDisconnect = 0;
                    _recoveries++;
                }
                else
                {
                    _failuresSinceDisconnect++;
                    _droppedOps++;
                    throwKind = "disconnect";
                    message = $"{operationName}: {_disconnectReason ?? "Link is disconnected."}";
                }
            }

            if (throwKind is null && _profile.DisconnectAfterOperations > 0 && _totalOps % _profile.DisconnectAfterOperations == 0)
            {
                _linkDisconnected = true;
                _disconnectReason = $"Scheduled disconnect after {_profile.DisconnectAfterOperations} operations.";
                _failuresSinceDisconnect = 1;
                _disconnects++;
                _droppedOps++;
                throwKind = "disconnect";
                message = $"{operationName}: {_disconnectReason}";
            }

            if (throwKind is null && _remainingManualFailures > 0)
            {
                _remainingManualFailures--;
                _droppedOps++;
                throwKind = "drop";
                message = $"{operationName}: Injected transient link failure.";
            }

            if (throwKind is null && _profile.MaxDelayMs > 0)
            {
                var min = Math.Min(_profile.MinDelayMs, _profile.MaxDelayMs);
                var max = Math.Max(_profile.MinDelayMs, _profile.MaxDelayMs);
                delayMs = min == max ? min : _random.Next(min, max + 1);
                if (delayMs > 0) _delayedOps++;
                _lastLatencyMs = delayMs;
            }
            else if (throwKind is null)
            {
                _lastLatencyMs = 0;
            }

            if (throwKind is null && _profile.TimeoutRate > 0 && _random.NextDouble() < _profile.TimeoutRate)
            {
                _timeoutOps++;
                throwKind = "timeout";
                message = $"{operationName}: Simulated network timeout.";
            }
            else if (throwKind is null && _profile.PacketDropRate > 0 && _random.NextDouble() < _profile.PacketDropRate)
            {
                _droppedOps++;
                throwKind = "drop";
                message = $"{operationName}: Simulated packet drop.";
            }
        }

        if (delayMs > 0)
            await Task.Delay(delayMs, cancellationToken);

        if (throwKind == "timeout") throw new TimeoutException(message);
        if (throwKind is "drop" or "disconnect") throw new IOException(message);
    }

    private static NetworkFaultProfile Normalize(NetworkFaultProfile profile) => profile with
    {
        MinDelayMs = Math.Clamp(profile.MinDelayMs, 0, 60_000),
        MaxDelayMs = Math.Clamp(profile.MaxDelayMs, 0, 60_000),
        PacketDropRate = Math.Clamp(profile.PacketDropRate, 0, 1),
        TimeoutRate = Math.Clamp(profile.TimeoutRate, 0, 1),
        DisconnectAfterOperations = Math.Max(0, profile.DisconnectAfterOperations),
        AutoRecoverAfterFailures = Math.Max(0, profile.AutoRecoverAfterFailures)
    };
}
