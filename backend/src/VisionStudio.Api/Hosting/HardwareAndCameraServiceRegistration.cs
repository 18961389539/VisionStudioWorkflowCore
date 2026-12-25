using VisionStudio.Abstractions;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Provenance;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Camera.Basler;
using VisionStudio.Camera.Hikrobot;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Optical;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Api.Hosting;

internal static class HardwareAndCameraServiceRegistration
{
    internal static IServiceCollection AddVisionHardwareAndAdapters(
        this IServiceCollection services,
        IConfiguration configuration,
        string dataRoot)
    {
        services.AddSingleton<CameraManager>();
        services.AddSingleton(_ =>
        {
            var manager = new LightControllerManager();
            manager.Register(new SimulatedLightController("light-sim-1", "Simulated 4-CH LED Controller", channelCount: 4));
            return manager;
        });
        services.AddSingleton(_ =>
        {
            var registry = new OpticalActuatorRegistry();
            registry.RegisterFocus(new SimulatedFocusActuatorDevice("focus-sim-1", "Simulated Motorized Focus Lens"));
            registry.RegisterPolarizer(new SimulatedPolarizerDevice("polarizer-sim-1", "Simulated Motorized Polarizer"));
            return registry;
        });
        services.AddSingleton<VisionStudio.Api.Optical.OpticalDebugSessionService>();
        services.AddSingleton<VisionStudio.Api.Optical.OpticalTuningOptimizer>();
        services.AddSingleton<VisionStudio.Api.Operations.FailureAnalysisCenterService>();
        services.AddSingleton<VisionStudio.Api.Operations.AcceptanceReportService>();
        services.AddSingleton<CameraFeatureProfileStore>(sp => new CameraFeatureProfileStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        var cameraAdapters = configuration.GetSection("CameraAdapters").Get<CameraAdapterOptions>() ?? new CameraAdapterOptions();
        services.AddSingleton(_ => new BaslerPylonCameraAdapterProvider(cameraAdapters.BaslerAssemblyPath));
        services.AddSingleton(_ => new HikrobotMvsCameraAdapterProvider(cameraAdapters.HikrobotAssemblyPath));
        services.AddSingleton<ICameraAdapterProvider>(sp => sp.GetRequiredService<BaslerPylonCameraAdapterProvider>());
        services.AddSingleton<ICameraAdapterProvider>(sp => sp.GetRequiredService<HikrobotMvsCameraAdapterProvider>());
        services.AddSingleton<ICameraActionCommandProvider>(sp => sp.GetRequiredService<BaslerPylonCameraAdapterProvider>());
        services.AddSingleton<ICameraActionCommandProvider>(sp => sp.GetRequiredService<HikrobotMvsCameraAdapterProvider>());
        services.AddSingleton<CameraSynchronizationGroupStore>(sp => new CameraSynchronizationGroupStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<CameraSynchronizationRunStore>(sp => new CameraSynchronizationRunStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<CameraSynchronizationCommissioningStore>(sp => new CameraSynchronizationCommissioningStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<CameraSynchronizationService>();
        services.AddSingleton<CameraSynchronizationCommissioningService>();
        services.AddSingleton<GigENetworkDiagnosticsService>();
        services.AddSingleton<ISynchronizedFrameSetService>(sp => sp.GetRequiredService<CameraSynchronizationService>());
        services.AddSingleton<MediaLibraryService>();
        services.AddSingleton(_ => new HardwareProvenanceStore(Path.Combine(dataRoot, "provenance")));
        services.AddSingleton<VendorProvenanceProbeRegistry>();
        services.AddSingleton<HardwareProvenanceService>();
        services.Configure<RobotTraceRetentionOptions>(configuration.GetSection("RobotTraceRetention"));
        services.AddSingleton<RobotCommandTraceStore>();
        services.AddSingleton<IRobotCommandObserver>(sp => sp.GetRequiredService<RobotCommandTraceStore>());
        services.AddSingleton<RobotManager>();
        services.AddSingleton<DeviceManager>();
        services.AddSingleton<FileDeviceResultSequenceStore>();
        services.AddSingleton<IDeviceResultSequenceStore>(sp => sp.GetRequiredService<FileDeviceResultSequenceStore>());
        services.AddSingleton<StationHandshakeService>();

        services.AddSingleton<IAssetHealthProvider, CameraAssetHealthProvider>();
        services.AddSingleton<IAssetHealthProvider, DeviceAssetHealthProvider>();
        services.AddSingleton<IAssetHealthProvider, RobotAssetHealthProvider>();
        services.AddSingleton<DiagnosticsCenterService>();
        services.AddSingleton<DiagnosticBundleService>();
        services.AddSingleton<DeploymentPreflightService>();
        services.AddSingleton<FieldDiagnosticPackageService>();
        services.AddSingleton<FieldReproPackageService>();
        services.AddSingleton(_ => new DeviceProfileStore(Path.Combine(dataRoot, "devices")));

        var tcpSimulatorPort = configuration.GetValue("RobotTcpSimulator:Port", 40501);
        services.AddSingleton(_ => new TcpRobotSimulatorServer(tcpSimulatorPort));

        // 离线回放读盘授权：默认可读数据根与媒体库根，现场如需额外根目录用 VisionStudio:ReplayInputRoots 显式放开。
        services.AddSingleton<IReplayInputResolver>(provider =>
            new ConfiguredReplayInputResolver(configuration, provider.GetRequiredService<IWebHostEnvironment>()));

        // R02：租约接管必须由设备层活动状态判定（TTL 到期不是"设备可用"的证据）。
        services.AddSingleton<IDeviceActivityProbe, DeviceActivityProbe>();
        services.AddSingleton(sp => new DeviceLeaseRegistry(
            timeProvider: null,
            probe: sp.GetRequiredService<IDeviceActivityProbe>()));
        // A02：设备/机器人/相机的真实命令派发边界共用租约注册表作为所有权闸门——
        // 失去所有权（换代/撤销）的旧执行在派发前被拒绝。惰性解析打破
        // "管理器 → 闸门 → 注册表 → 活动探针 → 管理器" 的构造环。
        services.AddSingleton<IDeviceCommandOwnershipGate>(sp =>
            new LazyDeviceCommandOwnershipGate(() => sp.GetRequiredService<DeviceLeaseRegistry>()));
        // device.tcpRequest 的长连接池按 endpoint 复用连接；跨节点实例共享同一端点连接。
        services.AddSingleton<ITcpRequestConnectionPool, TcpRequestConnectionPool>();
        return services;
    }
}
