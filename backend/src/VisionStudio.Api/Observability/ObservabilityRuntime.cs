using System.Diagnostics;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api;

/// <summary>
/// 周期采样设备、相机、插件 Worker、内存、SQLite WAL 与磁盘剩余空间。
/// 采样结果同时喂给现场排障接口和 Prometheus 文本；OpenTelemetry Meter 的可观测回调不放在这里，
/// 避免抓取线程再去碰设备管理器。重连记录只在计数上升时追加，启动时的存量不算新重连。
/// </summary>
public sealed class ObservabilityRuntime : BackgroundService
{
    private const int MaxReconnects = 200;
    private readonly CameraManager _cameras;
    private readonly DeviceManager _devices;
    private readonly PluginWorkerSupervisor _pluginWorkers;
    private readonly ScriptWorkerSupervisor _scriptWorkers;
    private readonly SqliteMetadataDatabase _database;
    private readonly ILogger<ObservabilityRuntime> _logger;
    private readonly int _intervalMs;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _reconnectCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FieldReconnectRecord> _reconnects = [];
    private ObservabilitySample _current = Empty();
    private TimeSpan? _lastCpuTime;
    private long _lastCpuTimestamp;

    public ObservabilityRuntime(
        CameraManager cameras,
        DeviceManager devices,
        PluginWorkerSupervisor pluginWorkers,
        ScriptWorkerSupervisor scriptWorkers,
        SqliteMetadataDatabase database,
        IConfiguration configuration,
        ILogger<ObservabilityRuntime> logger)
    {
        _cameras = cameras;
        _devices = devices;
        _pluginWorkers = pluginWorkers;
        _scriptWorkers = scriptWorkers;
        _database = database;
        _logger = logger;
        _intervalMs = Math.Clamp(configuration.GetValue("OpenTelemetry:SampleIntervalMs", 1000), 200, 60_000);
    }

    public ObservabilitySample Current
    {
        get { lock (_gate) return _current; }
    }

    public IReadOnlyList<FieldReconnectRecord> Reconnects(int take)
    {
        lock (_gate)
            return _reconnects.TakeLast(Math.Clamp(take, 1, MaxReconnects)).Reverse().ToArray();
    }

    public ObservabilitySample Sample()
    {
        lock (_gate)
        {
            try { _current = Capture(); }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Observability sample failed; the previous sample is kept.");
            }
            return _current;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Sample();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_intervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                Sample();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private ObservabilitySample Capture()
    {
        var devices = new List<ObservabilityDeviceSample>();
        try
        {
            foreach (var device in _devices.List())
            {
                devices.Add(new ObservabilityDeviceSample(
                    device.Id,
                    device.Name,
                    device.Protocol,
                    device.ConnectionState.ToString(),
                    device.ConnectionState == DeviceConnectionState.Connected,
                    device.Stats.ReconnectCount,
                    device.Diagnostics.LastRoundTripMs,
                    device.Diagnostics.AverageRoundTripMs,
                    device.Error));
                ObserveReconnect("device", device.Id, device.Name, device.Stats.ReconnectCount, device.ConnectionState.ToString(), device.Error);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Device observability sample failed.");
        }

        var cameras = new List<ObservabilityCameraSample>();
        try
        {
            var signals = VisionStudio.Engine.Diagnostics.ObservabilitySignals.Snapshot();
            foreach (var camera in _cameras.List())
            {
                var dropped = camera.Acquisition.DriverDroppedFrames + (camera.Acquisition.Transport?.LostFrames ?? 0);
                double lastAcqMs = 0;
                signals.CameraAcquisitionLastDurationMs?.TryGetValue(camera.Id, out lastAcqMs);
                cameras.Add(new ObservabilityCameraSample(
                    camera.Id,
                    camera.Name,
                    camera.Acquisition.AcquisitionState.ToString(),
                    camera.Acquisition.ActualFps,
                    dropped,
                    camera.Acquisition.FramesPublished,
                    camera.Acquisition.ReconnectCount,
                    camera.Error ?? camera.Acquisition.RuntimeError,
                    camera.Acquisition.RingOverwrites,
                    lastAcqMs));
                ObserveReconnect("camera", camera.Id, camera.Name, camera.Acquisition.ReconnectCount, camera.Acquisition.AcquisitionState.ToString(), camera.Error);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Camera observability sample failed.");
        }

        var workers = new List<ObservabilityWorkerSample>();
        try
        {
            foreach (var worker in _pluginWorkers.Status)
                workers.Add(ToWorker(worker, "plugin"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Plugin worker observability sample failed.");
        }

        try
        {
            workers.Add(ToWorker(_scriptWorkers.Status, "script"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Script worker observability sample failed.");
        }

        long memory = _current.MemoryBytes;
        long heap = _current.ManagedHeapBytes;
        double cpuPercent = _current.CpuUsagePercent;
        double cpuSeconds = _current.TotalProcessorTimeSeconds;
        try
        {
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            memory = process.WorkingSet64;
            heap = GC.GetTotalMemory(false);
            var nowCpu = process.TotalProcessorTime;
            var nowTick = Stopwatch.GetTimestamp();
            cpuSeconds = Math.Round(nowCpu.TotalSeconds, 3);
            if (_lastCpuTime is { } prevCpu && _lastCpuTimestamp > 0)
            {
                var wallSeconds = (nowTick - _lastCpuTimestamp) / (double)Stopwatch.Frequency;
                if (wallSeconds > 0.05)
                {
                    var cpuDelta = (nowCpu - prevCpu).TotalSeconds;
                    cpuPercent = Math.Clamp(Math.Round(cpuDelta / (wallSeconds * Math.Max(1, Environment.ProcessorCount)) * 100d, 2), 0d, 100d);
                }
            }
            _lastCpuTime = nowCpu;
            _lastCpuTimestamp = nowTick;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Process memory/CPU sample failed.");
        }

        var wal = WalBytes(_database.DatabasePath);
        var disk = _current.DiskFreeBytes;
        try
        {
            var root = Path.GetPathRoot(_database.DataRoot);
            if (!string.IsNullOrWhiteSpace(root))
                disk = new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Disk free-space sample failed.");
        }

        return new ObservabilitySample(DateTimeOffset.UtcNow, memory, heap, wal, disk, devices, cameras, workers, cpuPercent, cpuSeconds);
    }

    private void ObserveReconnect(string kind, string id, string name, long count, string state, string? error)
    {
        var key = kind + ":" + id;
        if (!_reconnectCounts.TryGetValue(key, out var previous))
        {
            _reconnectCounts[key] = count;
            return;
        }

        if (count <= previous)
        {
            _reconnectCounts[key] = count;
            return;
        }

        _reconnects.Add(new FieldReconnectRecord(DateTimeOffset.UtcNow, kind, id, name, count, count - previous, state, error));
        if (_reconnects.Count > MaxReconnects)
            _reconnects.RemoveRange(0, _reconnects.Count - MaxReconnects);
        _reconnectCounts[key] = count;
    }

    private static ObservabilityWorkerSample ToWorker(PluginWorkerStatus status, string kind) => new(
        status.PluginId,
        kind,
        status.State,
        status.BusyWorkers,
        status.RunningWorkers,
        status.PoolSize,
        status.RestartCount,
        status.CircuitOpen,
        status.WorkingSetBytes,
        status.LastError);

    private static long WalBytes(string databasePath)
    {
        try
        {
            var wal = databasePath + "-wal";
            return File.Exists(wal) ? new FileInfo(wal).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static ObservabilitySample Empty() => new(
        DateTimeOffset.UtcNow, 0, 0, 0, 0, [], [], []);
}
