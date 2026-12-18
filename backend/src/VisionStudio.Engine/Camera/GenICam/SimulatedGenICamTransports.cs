using System.Collections.Concurrent;
using System.Globalization;
using OpenCvSharp;
using VisionStudio.Engine.Hardware;

namespace VisionStudio.Engine.Camera;

/// <summary>
/// IEEE 1588 PTP 多相机时间同步域模拟器：
/// 维护主时钟（Grandmaster）与多台从属相机的时钟偏移、ppm 漂移、网络抖动与失锁/保持状态，
/// 供 GigE Vision 多相机同步触发、Action Command 定时广播与 PTP 漂移守卫测试。
/// </summary>
public sealed class SimulatedPtpClockDomain
{
    private readonly object _gate = new();
    private readonly long _baseEpochNs;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly ConcurrentDictionary<string, SlaveClockState> _slaves = new(StringComparer.OrdinalIgnoreCase);

    public SimulatedPtpClockDomain(string masterClockId = "ptp-gm-00:11:22:ff:fe:33:44:55")
    {
        MasterClockId = masterClockId;
        _baseEpochNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
    }

    public string MasterClockId { get; }

    public sealed class SlaveClockState
    {
        public bool Enabled { get; set; } = true;
        public CameraPtpClockState State { get; set; } = CameraPtpClockState.Locked;
        public long BaseOffsetFromMasterNs { get; set; }
        public double DriftPpm { get; set; }
        public long JitterAmplitudeNs { get; set; } = 500;
        public long TickFrequencyHz { get; set; } = 1_000_000_000;
        public string? FaultReason { get; set; }
    }

    public SlaveClockState ConfigureCamera(
        string cameraId,
        CameraPtpClockState state = CameraPtpClockState.Locked,
        long baseOffsetNs = 120,
        double driftPpm = 0.0,
        long jitterNs = 300,
        bool enabled = true)
    {
        var slave = _slaves.GetOrAdd(cameraId, _ => new SlaveClockState());
        lock (_gate)
        {
            slave.Enabled = enabled;
            slave.State = enabled ? state : CameraPtpClockState.Disabled;
            slave.BaseOffsetFromMasterNs = baseOffsetNs;
            slave.DriftPpm = driftPpm;
            slave.JitterAmplitudeNs = Math.Max(0, jitterNs);
            slave.FaultReason = null;
            return slave;
        }
    }

    public void InjectClockFault(string cameraId, CameraPtpClockState state, long offsetNs, string reason)
    {
        var slave = _slaves.GetOrAdd(cameraId, _ => new SlaveClockState());
        lock (_gate)
        {
            slave.State = state;
            slave.BaseOffsetFromMasterNs = offsetNs;
            slave.FaultReason = reason;
        }
    }

    public long GetMasterTimeNs() => _baseEpochNs + (long)Math.Round(_clock.Elapsed.TotalNanoseconds);

    public (long DeviceTimestampNs, long OffsetFromMasterNs, CameraTimeSynchronizationStatus Status) Sample(string cameraId, string driver)
    {
        var slave = _slaves.GetOrAdd(cameraId, _ => new SlaveClockState());
        lock (_gate)
        {
            var elapsedSec = _clock.Elapsed.TotalSeconds;
            var masterNs = GetMasterTimeNs();
            var driftNs = (long)Math.Round(elapsedSec * slave.DriftPpm * 1000d);
            var jitterNs = slave.JitterAmplitudeNs > 0
                ? (long)Math.Round(Math.Sin(elapsedSec * 7.3 + cameraId.Length) * slave.JitterAmplitudeNs)
                : 0L;
            var offsetNs = slave.Enabled ? slave.BaseOffsetFromMasterNs + driftNs + jitterNs : 0L;
            var deviceNs = masterNs + offsetNs;

            var status = new CameraTimeSynchronizationStatus(
                CameraId: cameraId,
                Driver: driver,
                PtpSupported: true,
                PtpEnabled: slave.Enabled,
                State: slave.Enabled ? slave.State : CameraPtpClockState.Disabled,
                OffsetFromMasterNs: slave.Enabled ? offsetNs : null,
                DeviceTimestampNs: deviceNs,
                MasterClockId: slave.Enabled ? MasterClockId : null,
                DeviceTickFrequencyHz: slave.TickFrequencyHz,
                Error: slave.FaultReason,
                CapturedAt: DateTimeOffset.UtcNow);
            return (deviceNs, offsetNs, status);
        }
    }
}

/// <summary>
/// 工业 GenICam（GigE Vision / USB3 Vision / 国产仿真）传输模拟器：
/// 支持网络抖动、丢包/超时与断线重连注入，支持 GigE Vision 巨帧/重传遥测、USB3 带宽遥测及 PTP 时间戳。
/// </summary>
public sealed class SimulatedGenICamTransport : IGenICamTransport
{
    private readonly ConcurrentDictionary<string, GenICamFeatureNode> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly NetworkFaultInjector _faults;
    private readonly SimulatedPtpClockDomain? _ptpDomain;
    private readonly object _gate = new();
    private bool _connected;
    private bool _acquiring;
    private long _sequence;
    private long _receivedBytes;
    private long _receivedPackets;
    private long _resentPackets;
    private long _lastTriggerId;

    public SimulatedGenICamTransport(
        GenICamDeviceInfo deviceInfo,
        NetworkFaultInjector? faultInjector = null,
        SimulatedPtpClockDomain? ptpDomain = null)
    {
        DeviceInfo = deviceInfo;
        _faults = faultInjector ?? new NetworkFaultInjector();
        _ptpDomain = ptpDomain;
        InitializeNodeMap();
    }

    public GenICamTransportKind TransportKind => DeviceInfo.Transport;
    public string TransportName => TransportKind switch
    {
        GenICamTransportKind.GigEVision => "GigE Vision (GVCP/GVSP)",
        GenICamTransportKind.Usb3Vision => "USB3 Vision (U3V)",
        _ => TransportKind.ToString()
    };
    public bool IsConnected { get { lock (_gate) return _connected; } }
    public GenICamDeviceInfo DeviceInfo { get; }
    public NetworkFaultInjector FaultInjector => _faults;

    private void InitializeNodeMap()
    {
        void Set(GenICamFeatureNode node) => _nodes[node.Name] = node;
        Set(new("DeviceVendorName", "Vendor", "String", DeviceInfo.Vendor, Writable: false));
        Set(new("DeviceModelName", "Model", "String", DeviceInfo.Model, Writable: false));
        Set(new("DeviceSerialNumber", "Serial Number", "String", DeviceInfo.SerialNumber, Writable: false));
        Set(new("ExposureTime", "Exposure Time", "Float", "5000", Unit: "us", Min: 10, Max: 10_000_000));
        Set(new("Gain", "Gain", "Float", "0", Unit: "dB", Min: 0, Max: 48));
        Set(new("AcquisitionFrameRate", "Frame Rate", "Float", "30", Unit: "fps", Min: 0.2, Max: 240));
        Set(new("TriggerMode", "Trigger Mode", "Enumeration", "Off", EnumEntries: ["Off", "On"]));
        Set(new("TriggerSource", "Trigger Source", "Enumeration", "Software", EnumEntries: ["Software", "Line0", "Line1", "Action0"]));
        Set(new("TriggerDelay", "Trigger Delay", "Float", "0", Unit: "us", Min: 0, Max: 1_000_000));
        Set(new("PixelFormat", "Pixel Format", "Enumeration", "Mono8", EnumEntries: ["Mono8", "BGR8"]));
        Set(new("PtpEnable", "PTP Enable", "Boolean", "true"));
        Set(new("PtpStatus", "PTP Status", "String", "Locked", Writable: false));
        Set(new("GevTimestampTickFrequency", "Timestamp Tick Frequency", "Integer", "1000000000", Writable: false, Unit: "Hz"));

        if (TransportKind == GenICamTransportKind.GigEVision)
        {
            Set(new("GevSCPSPacketSize", "Packet Size", "Integer", "9000", Unit: "B", Min: 576, Max: 16384));
            Set(new("GevSCPD", "Inter-Packet Delay", "Integer", "0", Unit: "ticks", Min: 0, Max: 10_000_000));
        }
        else if (TransportKind == GenICamTransportKind.Usb3Vision)
        {
            Set(new("U3VLinkSpeedMbps", "USB3 Link Speed", "Integer", "5000", Writable: false, Unit: "Mbps"));
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("GenICam.Connect", cancellationToken);
        lock (_gate) _connected = true;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _connected = false;
            _acquiring = false;
        }
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<GenICamFeatureNode>> ReadNodeMapAsync(CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("GenICam.ReadNodeMap", cancellationToken);
        return _nodes.Values.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<string?> ReadFeatureAsync(string name, CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync($"GenICam.ReadFeature({name})", cancellationToken);
        return _nodes.TryGetValue(name, out var node) ? node.Value : null;
    }

    public async Task WriteFeatureAsync(string name, string value, CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync($"GenICam.WriteFeature({name})", cancellationToken);
        if (!_nodes.TryGetValue(name, out var node))
            throw new KeyNotFoundException($"GenICam feature '{name}' does not exist.");
        if (!node.Writable)
            throw new InvalidOperationException($"GenICam feature '{name}' is read-only.");
        _nodes[name] = node with { Value = value };

        if (name.Equals("PtpEnable", StringComparison.OrdinalIgnoreCase) && _ptpDomain is not null && bool.TryParse(value, out var enabled))
            _ptpDomain.ConfigureCamera(DeviceInfo.SerialNumber, enabled ? CameraPtpClockState.Locked : CameraPtpClockState.Disabled, enabled: enabled);
    }

    public async Task ExecuteCommandAsync(string commandName, CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync($"GenICam.Command({commandName})", cancellationToken);
        lock (_gate)
        {
            if (!_connected) throw new InvalidOperationException("GenICam transport is disconnected.");
            if (commandName.Equals("AcquisitionStart", StringComparison.OrdinalIgnoreCase)) _acquiring = true;
            else if (commandName.Equals("AcquisitionStop", StringComparison.OrdinalIgnoreCase)) _acquiring = false;
            else if (commandName.Equals("TriggerSoftware", StringComparison.OrdinalIgnoreCase)) _lastTriggerId++;
        }
    }

    public async ValueTask<VisionFrame> GrabFrameAsync(string cameraId, CameraSettings settings, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("GenICam.GrabFrame", cancellationToken);
        long seq;
        long trigId;
        lock (_gate)
        {
            if (!_connected || !_acquiring)
                throw new InvalidOperationException($"GenICam camera '{cameraId}' is not streaming.");
            seq = Interlocked.Increment(ref _sequence);
            trigId = _lastTriggerId;
        }

        const int width = 640;
        const int height = 480;
        var bgr = settings.OutputPixelFormat == CameraOutputPixelFormat.Bgr8;
        var exposureFactor = Math.Clamp(settings.ExposureUs / 5000d, 0.25, 3.0);
        var gainFactor = 1.0 + settings.GainDb / 24d;
        byte L(double v) => (byte)Math.Clamp(v * exposureFactor * gainFactor, 0, 255);

        var mat = bgr
            ? new Mat(height, width, MatType.CV_8UC3, new Scalar(L(20), L(28), L(24)))
            : new Mat(height, width, MatType.CV_8UC1, Scalar.All(L(24)));
        var cx = 160 + (int)((seq * 17) % 320);
        var cy = 240;
        Cv2.Circle(mat, new Point(cx, cy), 48, bgr ? new Scalar(L(220), L(220), L(220)) : Scalar.All(L(220)), -1, LineTypes.AntiAlias);
        Cv2.PutText(mat, $"{DeviceInfo.Vendor} {TransportKind} #{seq}", new Point(16, 36), HersheyFonts.HersheySimplex, 0.7,
            bgr ? new Scalar(L(180), L(220), L(180)) : Scalar.All(L(180)), 2, LineTypes.AntiAlias);

        var frameBytes = (long)width * height * (bgr ? 3 : 1);
        var pktSize = _nodes.TryGetValue("GevSCPSPacketSize", out var pktNode) && int.TryParse(pktNode.Value, out var ps) ? ps : 9000;
        var packets = Math.Max(1, (frameBytes + pktSize - 1) / pktSize);
        Interlocked.Add(ref _receivedBytes, frameBytes);
        Interlocked.Add(ref _receivedPackets, packets);
        if (_faults.SnapshotStats().DelayedOperations > 0 && TransportKind == GenICamTransportKind.GigEVision)
            Interlocked.Increment(ref _resentPackets);

        long? deviceTimestampNs = null;
        if (_ptpDomain is not null)
        {
            var (tsNs, _, status) = _ptpDomain.Sample(cameraId, DeviceInfo.Driver);
            deviceTimestampNs = tsNs;
            _nodes["PtpStatus"] = _nodes["PtpStatus"] with { Value = status.State.ToString() };
        }
        else
        {
            deviceTimestampNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        }

        return new VisionFrame(
            cameraId,
            seq,
            DateTimeOffset.UtcNow,
            mat,
            bgr ? "BGR8" : "Mono8",
            deviceTimestampNs: deviceTimestampNs,
            triggerId: trigId > 0 ? trigId : null);
    }

    public CameraDeviceTelemetry GetTelemetry()
    {
        var stats = _faults.SnapshotStats();
        var seq = Interlocked.Read(ref _sequence);
        var bytes = Interlocked.Read(ref _receivedBytes);
        var pkts = Interlocked.Read(ref _receivedPackets);
        var resent = Interlocked.Read(ref _resentPackets);
        var dropped = stats.DroppedOperations + stats.TimeoutOperations;
        var transport = new CameraTransportTelemetry(
            CameraId: DeviceInfo.SerialNumber,
            Driver: DeviceInfo.Driver,
            Native: true,
            Source: DeviceInfo.IpAddress ?? DeviceInfo.UsbPort ?? TransportName,
            CapturedAt: DateTimeOffset.UtcNow,
            ReceivedBytes: bytes,
            ReceivedFrames: seq,
            LostFrames: dropped,
            FailedFrames: dropped,
            BufferUnderruns: 0,
            ReceivedPackets: TransportKind == GenICamTransportKind.GigEVision ? pkts : null,
            LostPackets: TransportKind == GenICamTransportKind.GigEVision ? dropped : null,
            ResendRequests: TransportKind == GenICamTransportKind.GigEVision ? resent : null,
            ResentPackets: TransportKind == GenICamTransportKind.GigEVision ? resent : null,
            ThroughputMbps: TransportKind == GenICamTransportKind.Usb3Vision ? 3200.0 : 940.0);

        return new CameraDeviceTelemetry(
            DriverDroppedFrames: dropped,
            NativePixelFormat: _nodes.TryGetValue("PixelFormat", out var pf) ? pf.Value : "Mono8",
            NativeFrameId: seq,
            Transport: transport);
    }

    public async Task<CameraTimeSynchronizationStatus> GetPtpStatusAsync(string cameraId, CancellationToken cancellationToken = default)
    {
        await _faults.ApplyAsync("GenICam.GetPtpStatus", cancellationToken);
        if (_ptpDomain is not null)
            return _ptpDomain.Sample(cameraId, DeviceInfo.Driver).Status;

        var ptpEnabled = _nodes.TryGetValue("PtpEnable", out var pe) && bool.TryParse(pe.Value, out var b) && b;
        return new CameraTimeSynchronizationStatus(
            CameraId: cameraId,
            Driver: DeviceInfo.Driver,
            PtpSupported: TransportKind == GenICamTransportKind.GigEVision,
            PtpEnabled: ptpEnabled,
            State: ptpEnabled ? CameraPtpClockState.Locked : CameraPtpClockState.Disabled,
            OffsetFromMasterNs: ptpEnabled ? 0 : null,
            DeviceTimestampNs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
            MasterClockId: ptpEnabled ? "local-ptp-sim" : null,
            DeviceTickFrequencyHz: 1_000_000_000,
            CapturedAt: DateTimeOffset.UtcNow);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
