namespace VisionStudio.Engine.Camera;

public enum GenICamTransportKind
{
    Unknown = 0,
    GigEVision = 1,
    Usb3Vision = 2,
    CameraLink = 3,
    CoaXPress = 4,
    Virtual = 5
}

public sealed record GenICamFeatureNode(
    string Name,
    string DisplayName,
    string DataType,
    string Value,
    bool Readable = true,
    bool Writable = true,
    string? Unit = null,
    double? Min = null,
    double? Max = null,
    IReadOnlyList<string>? EnumEntries = null);

public sealed record GenICamDeviceInfo(
    string Driver,
    string Vendor,
    string Model,
    string SerialNumber,
    GenICamTransportKind Transport,
    string? IpAddress = null,
    string? UsbPort = null,
    string? UserDefinedName = null,
    long DeviceKey = 0,
    string? FirmwareVersion = null,
    string? GenApiVersion = null);

/// <summary>
/// 通用 GenICam / GenTL 传输层抽象。
/// GigE Vision、USB3 Vision、大恒/迈德威视 SDK 或 CI 模拟器均实现同一传输边界，
/// 使上层 <c>GenICamCameraDevice</c> 与调度逻辑无需关心底层总线差异。
/// </summary>
public interface IGenICamTransport : IAsyncDisposable
{
    GenICamTransportKind TransportKind { get; }
    string TransportName { get; }
    bool IsConnected { get; }
    GenICamDeviceInfo DeviceInfo { get; }

    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GenICamFeatureNode>> ReadNodeMapAsync(CancellationToken cancellationToken = default);
    Task<string?> ReadFeatureAsync(string name, CancellationToken cancellationToken = default);
    Task WriteFeatureAsync(string name, string value, CancellationToken cancellationToken = default);
    Task ExecuteCommandAsync(string commandName, CancellationToken cancellationToken = default);
    ValueTask<VisionFrame> GrabFrameAsync(string cameraId, CameraSettings settings, TimeSpan timeout, CancellationToken cancellationToken = default);
    CameraDeviceTelemetry GetTelemetry();
    Task<CameraTimeSynchronizationStatus> GetPtpStatusAsync(string cameraId, CancellationToken cancellationToken = default);
}
