using VisionStudio.Engine.Provenance;

namespace VisionStudio.Engine.Camera;

/// <summary>
/// 通用 GenICam 相机设备实现：通过 <see cref="IGenICamTransport"/> 统一驱动
/// GigE Vision、USB3 Vision、大恒、迈德威视与 CI 模拟器，并暴露完整的遥测、特性调试与 PTP 同步接口。
/// </summary>
public sealed class GenICamCameraDevice :
    ICameraDevice,
    ICameraTelemetryProvider,
    ICameraFeatureProvider,
    ICameraSynchronizationProvider,
    IHardwareProvenanceProvider
{
    private readonly IGenICamTransport _transport;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CameraState _state = CameraState.Closed;
    private CameraSettings _settings;
    private long _framesCaptured;
    private string? _lastError;
    private string? _profileHash;

    public GenICamCameraDevice(
        string id,
        string? name,
        IGenICamTransport transport,
        CameraSettings? initialSettings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(transport);
        Id = id.Trim();
        _transport = transport;
        Name = string.IsNullOrWhiteSpace(name) ? $"{transport.DeviceInfo.Vendor} {transport.DeviceInfo.Model}" : name.Trim();
        _settings = (initialSettings ?? new CameraSettings()).Normalize();

        var isGigE = transport.TransportKind == GenICamTransportKind.GigEVision;
        Capabilities = new CameraCapabilities(
            Exposure: true,
            Gain: true,
            FrameRate: true,
            SoftwareTrigger: true,
            ExternalTrigger: true,
            HostSimulatedExternalTrigger: transport.TransportKind == GenICamTransportKind.Virtual || transport is SimulatedGenICamTransport,
            OutputPixelFormats: [CameraOutputPixelFormat.Auto, CameraOutputPixelFormat.Mono8, CameraOutputPixelFormat.Bgr8]);

        CommissioningCapabilities = new CameraCommissioningCapabilities(
            FeatureBrowser: true,
            GigENetworkTuning: isGigE,
            TriggerDelay: true,
            LineDebouncer: true,
            StrobeOutput: true,
            Ptp: isGigE || transport is SimulatedGenICamTransport,
            ActionCommand: isGigE,
            InputLines: ["Line0", "Line1", "Line2"],
            OutputLines: ["Line1", "Line2"],
            OutputSources: ["ExposureActive", "FrameTriggerWait", "UserOutput0"]);
    }

    public string Id { get; }
    public string Name { get; }
    public string Driver => _transport.DeviceInfo.Driver;
    public string? Source => _transport.DeviceInfo.IpAddress ?? _transport.DeviceInfo.UsbPort ?? _transport.TransportName;
    public CameraState State => _state;
    public long FramesCaptured => Interlocked.Read(ref _framesCaptured);
    public string? LastError => _lastError;
    public CameraSettings Settings => _settings;
    public CameraCapabilities Capabilities { get; }
    public CameraCommissioningCapabilities CommissioningCapabilities { get; }
    public string? CommissioningProfileHash => _profileHash;

    public async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_state is CameraState.Open or CameraState.Streaming && _transport.IsConnected) return;
            await _transport.ConnectAsync(cancellationToken);
            await SyncSettingsToTransportAsync(_settings, cancellationToken);
            _lastError = null;
            _state = CameraState.Open;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _state = CameraState.Faulted;
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await _transport.DisconnectAsync(cancellationToken);
            _lastError = null;
            _state = CameraState.Closed;
        }
        finally { _gate.Release(); }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await OpenAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await _transport.ExecuteCommandAsync("AcquisitionStart", cancellationToken);
            _state = CameraState.Streaming;
            _lastError = null;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _state = CameraState.Faulted;
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_transport.IsConnected)
                await _transport.ExecuteCommandAsync("AcquisitionStop", cancellationToken);
            if (_state == CameraState.Streaming) _state = CameraState.Open;
        }
        finally { _gate.Release(); }
    }

    public async Task ApplySettingsAsync(CameraSettings settings, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _settings = settings.Normalize();
            if (_transport.IsConnected)
                await SyncSettingsToTransportAsync(_settings, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task ExecuteSoftwareTriggerAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_transport.IsConnected)
                throw new InvalidOperationException($"Camera '{Id}' is not connected.");
            await _transport.ExecuteCommandAsync("TriggerSoftware", cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<VisionFrame> GrabAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_state == CameraState.Closed)
                throw new InvalidOperationException($"Camera '{Id}' is closed.");
            var frame = await _transport.GrabFrameAsync(Id, _settings, timeout, cancellationToken);
            Interlocked.Increment(ref _framesCaptured);
            _lastError = null;
            return frame;
        }
        catch (CameraFrameTimeoutException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _state = CameraState.Faulted;
            throw;
        }
        finally { _gate.Release(); }
    }

    public CameraDeviceTelemetry GetTelemetry() => _transport.GetTelemetry();

    public Task<CameraTimeSynchronizationStatus> GetTimeSynchronizationStatusAsync(CancellationToken cancellationToken = default)
        => _transport.GetPtpStatusAsync(Id, cancellationToken);

    public async Task<IReadOnlyList<CameraFeatureDescriptor>> ListFeaturesAsync(CancellationToken cancellationToken = default)
    {
        var nodes = await _transport.ReadNodeMapAsync(cancellationToken);
        return nodes.Select(n => new CameraFeatureDescriptor(
            Key: n.Name,
            DisplayName: n.DisplayName,
            Category: ClassifyFeature(n.Name),
            ValueKind: ParseKind(n.DataType),
            Value: n.Value,
            Readable: n.Readable,
            Writable: n.Writable,
            ProfileEligible: n.Writable && n.Readable,
            Unit: n.Unit,
            Min: n.Min,
            Max: n.Max,
            Options: n.EnumEntries)).ToArray();
    }

    public async Task<CameraCommissioningProfile> ReadCommissioningProfileAsync(CancellationToken cancellationToken = default)
    {
        var pkt = await TryReadIntAsync("GevSCPSPacketSize", cancellationToken);
        var delay = await TryReadLongAsync("GevSCPD", cancellationToken);
        var trigDelay = await TryReadDoubleAsync("TriggerDelay", cancellationToken);
        var ptp = await TryReadBoolAsync("PtpEnable", cancellationToken);
        var profile = CameraFeatureProfiles.Normalize(new CameraCommissioningProfile(
            SchemaVersion: 1,
            Acquisition: _settings,
            PacketSizeBytes: pkt,
            InterPacketDelayTicks: delay,
            TriggerDelayUs: trigDelay,
            TriggerInputLine: await _transport.ReadFeatureAsync("TriggerSource", cancellationToken),
            PtpEnabled: ptp));
        _profileHash = CameraFeatureProfiles.Hash(profile);
        return profile;
    }

    public async Task<CameraCommissioningApplyResult> ApplyCommissioningProfileAsync(
        CameraCommissioningProfile profile,
        CancellationToken cancellationToken = default)
    {
        var normalized = CameraFeatureProfiles.Normalize(profile);
        var applied = new List<string>();
        var skipped = new List<string>();

        if (normalized.Acquisition is { } acq)
        {
            await ApplySettingsAsync(acq, cancellationToken);
            applied.Add("Acquisition");
        }
        if (normalized.PacketSizeBytes is { } pkt)
        {
            if (await TryWriteAsync("GevSCPSPacketSize", pkt.ToString(), cancellationToken)) applied.Add("GevSCPSPacketSize");
            else skipped.Add("GevSCPSPacketSize");
        }
        if (normalized.InterPacketDelayTicks is { } scpd)
        {
            if (await TryWriteAsync("GevSCPD", scpd.ToString(), cancellationToken)) applied.Add("GevSCPD");
            else skipped.Add("GevSCPD");
        }
        if (normalized.TriggerDelayUs is { } td)
        {
            if (await TryWriteAsync("TriggerDelay", td.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken)) applied.Add("TriggerDelay");
            else skipped.Add("TriggerDelay");
        }
        if (normalized.PtpEnabled is { } ptp)
        {
            if (await TryWriteAsync("PtpEnable", ptp ? "true" : "false", cancellationToken)) applied.Add("PtpEnable");
            else skipped.Add("PtpEnable");
        }
        if (normalized.AdvancedFeatures is { Count: > 0 })
        {
            foreach (var (k, v) in normalized.AdvancedFeatures)
            {
                if (await TryWriteAsync(k, v, cancellationToken)) applied.Add(k);
                else skipped.Add(k);
            }
        }

        _profileHash = CameraFeatureProfiles.Hash(normalized);
        return new CameraCommissioningApplyResult(normalized, _profileHash, applied, skipped);
    }

    public Task SetFeatureAsync(string key, string value, CancellationToken cancellationToken = default)
        => _transport.WriteFeatureAsync(key, value, cancellationToken);

    public HardwareProvenanceData GetHardwareProvenance() => new(
        Manufacturer: _transport.DeviceInfo.Vendor,
        ProductName: Name,
        Model: _transport.DeviceInfo.Model,
        SerialNumber: _transport.DeviceInfo.SerialNumber,
        HardwareRevision: _transport.TransportKind.ToString(),
        FirmwareVersion: _transport.DeviceInfo.FirmwareVersion ?? "1.0.0",
        SoftwareVersion: typeof(GenICamCameraDevice).Assembly.GetName().Version?.ToString(),
        Attributes: new Dictionary<string, string>
        {
            ["driver"] = Driver,
            ["transport"] = _transport.TransportName,
            ["genApiVersion"] = _transport.DeviceInfo.GenApiVersion ?? "3.4"
        });

    private async Task SyncSettingsToTransportAsync(CameraSettings settings, CancellationToken ct)
    {
        await TryWriteAsync("ExposureTime", settings.ExposureUs.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        await TryWriteAsync("Gain", settings.GainDb.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        await TryWriteAsync("AcquisitionFrameRate", settings.TargetFps.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        await TryWriteAsync("TriggerMode", settings.TriggerMode == CameraTriggerMode.Continuous ? "Off" : "On", ct);
        await TryWriteAsync("TriggerSource", settings.TriggerMode == CameraTriggerMode.Software ? "Software" : settings.ExternalTriggerSource, ct);
        if (settings.OutputPixelFormat != CameraOutputPixelFormat.Auto)
            await TryWriteAsync("PixelFormat", settings.OutputPixelFormat == CameraOutputPixelFormat.Bgr8 ? "BGR8" : "Mono8", ct);
    }

    private async Task<bool> TryWriteAsync(string key, string value, CancellationToken ct)
    {
        try { await _transport.WriteFeatureAsync(key, value, ct); return true; }
        catch (Exception ex) when (ex is KeyNotFoundException or NotSupportedException or InvalidOperationException) { return false; }
    }

    private async Task<int?> TryReadIntAsync(string key, CancellationToken ct)
        => int.TryParse(await _transport.ReadFeatureAsync(key, ct), out var v) ? v : null;

    private async Task<long?> TryReadLongAsync(string key, CancellationToken ct)
        => long.TryParse(await _transport.ReadFeatureAsync(key, ct), out var v) ? v : null;

    private async Task<double?> TryReadDoubleAsync(string key, CancellationToken ct)
        => double.TryParse(await _transport.ReadFeatureAsync(key, ct), System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    private async Task<bool?> TryReadBoolAsync(string key, CancellationToken ct)
        => bool.TryParse(await _transport.ReadFeatureAsync(key, ct), out var v) ? v : null;

    private static CameraFeatureValueKind ParseKind(string dt) => dt.ToLowerInvariant() switch
    {
        "boolean" => CameraFeatureValueKind.Boolean,
        "integer" => CameraFeatureValueKind.Integer,
        "float" => CameraFeatureValueKind.Float,
        "enumeration" => CameraFeatureValueKind.Enum,
        _ => CameraFeatureValueKind.String
    };

    private static string ClassifyFeature(string name)
    {
        if (name.StartsWith("Gev", StringComparison.OrdinalIgnoreCase)) return "Transport";
        if (name.StartsWith("Ptp", StringComparison.OrdinalIgnoreCase)) return "Synchronization";
        if (name.Contains("Trigger", StringComparison.OrdinalIgnoreCase)) return "Trigger";
        if (name.Contains("Exposure", StringComparison.OrdinalIgnoreCase) || name.Contains("Gain", StringComparison.OrdinalIgnoreCase)) return "Acquisition";
        return "Device";
    }

    public async ValueTask DisposeAsync()
    {
        await _transport.DisposeAsync();
        _gate.Dispose();
    }
}
