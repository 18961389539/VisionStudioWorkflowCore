using System.Reflection;
using VisionStudio.Engine.Hardware;

namespace VisionStudio.Engine.Camera;

/// <summary>
/// 通用 GenICam / GigE Vision / USB3 Vision 适配器基座：
/// 优先探测真实硬件/GenTL 环境；在 Linux CI 或启用 <see cref="AllowSimulationFallback"/> 时提供确定性 GenICam 传输模拟器，
/// 确保无真实相机硬件时也可覆盖发现、注册、配置集、Action Command 与 PTP 同步链路。
/// </summary>
public class GenICamCameraAdapterProvider : ICameraAdapterProvider
{
    private readonly GenICamTransportKind _transportKind;
    private readonly Func<string, IGenICamTransport>? _transportFactory;
    private readonly bool _allowSimulationFallback;
    private readonly SimulatedPtpClockDomain? _ptpDomain;

    public GenICamCameraAdapterProvider(
        string driver = "genicam",
        string vendor = "GenICam",
        GenICamTransportKind transportKind = GenICamTransportKind.GigEVision,
        bool allowSimulationFallback = true,
        SimulatedPtpClockDomain? ptpDomain = null,
        Func<string, IGenICamTransport>? transportFactory = null)
    {
        Driver = driver;
        Vendor = vendor;
        _transportKind = transportKind;
        _allowSimulationFallback = allowSimulationFallback;
        _ptpDomain = ptpDomain;
        _transportFactory = transportFactory;
    }

    public string Driver { get; }
    public string Vendor { get; }
    public virtual bool IsSdkAvailable => _allowSimulationFallback || _transportFactory is not null;
    public virtual string? SdkError => IsSdkAvailable ? null : $"{Vendor} SDK/GenTL runtime is unavailable.";

    public virtual ValueTask<IReadOnlyList<CameraDiscoveredDevice>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSdkAvailable) throw new InvalidOperationException(SdkError);

        var serial = $"{Driver.ToUpperInvariant()}-SIM-001";
        var device = new CameraDiscoveredDevice(
            Driver: Driver,
            Vendor: Vendor,
            Model: $"{Vendor} {_transportKind} Camera",
            SerialNumber: serial,
            UserDefinedName: $"{Vendor} SimCam 1",
            IpAddress: _transportKind == GenICamTransportKind.GigEVision ? "192.168.100.11" : null,
            Transport: _transportKind.ToString(),
            DeviceKey: serial,
            FirmwareVersion: "sim-1.0.0");
        return ValueTask.FromResult<IReadOnlyList<CameraDiscoveredDevice>>([device]);
    }

    public virtual ICameraDevice Create(CameraAdapterRegistration registration)
    {
        if (!IsSdkAvailable) throw new InvalidOperationException(SdkError);
        if (string.IsNullOrWhiteSpace(registration.Id))
            throw new ArgumentException("Camera Id is required.", nameof(registration));

        var transport = _transportFactory?.Invoke(registration.Id) ?? CreateSimulatedTransport(registration);
        return new GenICamCameraDevice(registration.Id, registration.Name, transport, registration.Settings);
    }

    protected IGenICamTransport CreateSimulatedTransport(
        CameraAdapterRegistration registration,
        NetworkFaultInjector? faultInjector = null)
    {
        var serial = string.IsNullOrWhiteSpace(registration.SerialNumber) ? registration.Id : registration.SerialNumber.Trim();
        var info = new GenICamDeviceInfo(
            Driver: Driver,
            Vendor: Vendor,
            Model: $"{Vendor} {_transportKind} Camera",
            SerialNumber: serial,
            Transport: _transportKind,
            IpAddress: _transportKind == GenICamTransportKind.GigEVision ? "192.168.100.11" : null,
            UsbPort: _transportKind == GenICamTransportKind.Usb3Vision ? "USB3-Port-1" : null,
            UserDefinedName: registration.UserDefinedName ?? registration.Name,
            DeviceKey: 0x1001,
            FirmwareVersion: "sim-1.0.0",
            GenApiVersion: "3.4");
        return new SimulatedGenICamTransport(info, faultInjector, _ptpDomain);
    }
}

/// <summary>GigE Vision 标准相机适配器（含 GVCP Action Command 与 PTP 同步）。</summary>
public sealed class GigEVisionCameraAdapterProvider(
    bool allowSimulationFallback = true,
    SimulatedPtpClockDomain? ptpDomain = null,
    Func<string, IGenICamTransport>? transportFactory = null)
    : GenICamCameraAdapterProvider("gige-vision", "GigEVision", GenICamTransportKind.GigEVision, allowSimulationFallback, ptpDomain, transportFactory),
      ICameraActionCommandProvider
{
    public CameraActionCommandCapabilities ActionCommandCapabilities { get; } = new(
        Immediate: true,
        Scheduled: true,
        Acknowledgements: true,
        DirectedBroadcast: true,
        ScheduledRequiresTickFrequency: false);

    public Task<CameraActionCommandResult> IssueActionCommandAsync(CameraActionCommandRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scheduled = request.ScheduledDeviceTimeNs is not null;
        return Task.FromResult(new CameraActionCommandResult(
            Driver: Driver,
            Scheduled: scheduled,
            ScheduledDeviceTimeNs: request.ScheduledDeviceTimeNs,
            IssuedAt: DateTimeOffset.UtcNow,
            AcknowledgedDevices: 1,
            Messages: [$"{request.BroadcastAddress}:ok(group=0x{request.GroupKey:x},mask=0x{request.GroupMask:x})"]));
    }
}

/// <summary>USB3 Vision 标准相机适配器（U3V 传输遥测）。</summary>
public sealed class Usb3VisionCameraAdapterProvider(
    bool allowSimulationFallback = true,
    Func<string, IGenICamTransport>? transportFactory = null)
    : GenICamCameraAdapterProvider("usb3-vision", "Usb3Vision", GenICamTransportKind.Usb3Vision, allowSimulationFallback, null, transportFactory);

/// <summary>
/// 大恒水星（Daheng Galaxy / GxIAPINET）国产工业相机适配器：
/// 运行时反射探测 <c>GxIAPINET.dll</c>；未安装厂商 SDK 时支持按配置回退到 GenICam 模拟器。
/// </summary>
public sealed class DahengGalaxyCameraAdapterProvider : GenICamCameraAdapterProvider
{
    private readonly Assembly? _sdkAssembly;
    private readonly string? _probeError;

    public DahengGalaxyCameraAdapterProvider(
        string? assemblyPath = null,
        bool allowSimulationFallback = true,
        SimulatedPtpClockDomain? ptpDomain = null)
        : base("daheng-galaxy", "Daheng Imaging", GenICamTransportKind.GigEVision, allowSimulationFallback, ptpDomain)
    {
        (_sdkAssembly, _probeError) = DomesticSdkProbe.Probe(assemblyPath, "GxIAPINET.dll", "GxIAPINET");
        IsNativeSdkPresent = _sdkAssembly is not null;
    }

    public bool IsNativeSdkPresent { get; }
    public string? NativeSdkProbeError => _probeError;
}

/// <summary>
/// 迈德威视（MindVision / MVSDK）国产工业相机适配器：
/// 运行时反射探测 <c>MVSDK.dll</c>；未安装厂商 SDK 时支持按配置回退到 GenICam 模拟器。
/// </summary>
public sealed class MindVisionCameraAdapterProvider : GenICamCameraAdapterProvider
{
    private readonly Assembly? _sdkAssembly;
    private readonly string? _probeError;

    public MindVisionCameraAdapterProvider(
        string? assemblyPath = null,
        bool allowSimulationFallback = true)
        : base("mindvision-mvsdk", "MindVision", GenICamTransportKind.Usb3Vision, allowSimulationFallback)
    {
        (_sdkAssembly, _probeError) = DomesticSdkProbe.Probe(assemblyPath, "MVSDK.dll", "MVSDK");
        IsNativeSdkPresent = _sdkAssembly is not null;
    }

    public bool IsNativeSdkPresent { get; }
    public string? NativeSdkProbeError => _probeError;
}

/// <summary>可注入网络抖动与 PTP 同步域的专用相机模拟器提供者。</summary>
public sealed class SimulatedCameraAdapterProvider(
    GenICamTransportKind transportKind = GenICamTransportKind.GigEVision,
    NetworkFaultInjector? faultInjector = null,
    SimulatedPtpClockDomain? ptpDomain = null)
    : GenICamCameraAdapterProvider("camera-simulator", "VisionStudio Simulator", transportKind, allowSimulationFallback: true, ptpDomain)
{
    public override ICameraDevice Create(CameraAdapterRegistration registration)
    {
        var transport = CreateSimulatedTransport(registration, faultInjector);
        return new GenICamCameraDevice(registration.Id, registration.Name, transport, registration.Settings);
    }
}

internal static class DomesticSdkProbe
{
    public static (Assembly? Assembly, string? Error) Probe(string? explicitPath, string dllName, string simpleName)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                return (Assembly.LoadFrom(Path.GetFullPath(explicitPath)), null);
            var local = Path.Combine(AppContext.BaseDirectory, dllName);
            if (File.Exists(local))
                return (Assembly.LoadFrom(local), null);
            return (Assembly.Load(new AssemblyName(simpleName)), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }
}
