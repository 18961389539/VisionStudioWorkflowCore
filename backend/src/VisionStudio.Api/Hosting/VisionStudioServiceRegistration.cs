using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Modules.AI;
using VisionStudio.Api.Modules.Camera;
using VisionStudio.Api.Modules.Defect;
using VisionStudio.Api.Modules.Device;
using VisionStudio.Api.Modules.Diagnostics;
using VisionStudio.Api.Modules.Metrology;
using VisionStudio.Api.Modules.ModelPackage;
using VisionStudio.Api.Modules.Plugin;
using VisionStudio.Api.Modules.Production;
using VisionStudio.Api.Modules.Security;
using VisionStudio.Api.Modules.Station;
using VisionStudio.Api.Modules.Storage;
using VisionStudio.Api.Modules.Traceability;
using VisionStudio.Api.Modules.Workflow;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Hosting;

public static class VisionStudioServiceRegistration
{
    /// <summary>来源枚举的实现体；internal 以便回归测试直接覆盖各来源组合（见 ListenBoundaryTests）。</summary>
    internal static IReadOnlyList<string> InsecurePlaintextListenSources(IConfiguration configuration)
        => HostListenSecurityValidator.InsecurePlaintextListenSources(configuration);

    public static IServiceCollection AddVisionStudioHost(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        HostListenSecurityValidator.ValidateStartupSecurityBoundaries(configuration, environment);
        var dataRoot = VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration);
        services.AddVisionObservability(configuration);
        services.AddVisionInfrastructureAndSecurity(configuration, dataRoot);
        services.AddVisionStorageAndMaintenance(configuration, environment, dataRoot);
        services.AddVisionHardwareAndAdapters(configuration, dataRoot);
        services.AddVisionExecutionRuntime(configuration);
        services.AddVisionWorkflowAndProductionServices(configuration);
        services.AddVisionTraceAndDataServices();
        services.AddVisionAi(configuration, dataRoot);
        AiModule.ConfigureServices(services, configuration, environment, dataRoot);
        services.Configure<LicenseOptions>(configuration.GetSection(LicenseOptions.SectionName));
        services.AddSingleton<CommercialLicenseService>();
        services.AddSingleton<EngineeringTemplateStore>();
        DefectModule.ConfigureServices(services, configuration, environment, dataRoot);
        ProductionModule.ConfigureServices(services, configuration, environment, dataRoot);
        WorkflowModule.ConfigureServices(services, configuration, environment, dataRoot);
        DeviceModule.ConfigureServices(services, configuration, environment, dataRoot);
        CameraModule.ConfigureServices(services, configuration, environment, dataRoot);
        StationModule.ConfigureServices(services, configuration, environment, dataRoot);
        SecurityModule.ConfigureServices(services, configuration, environment, dataRoot);
        StorageModule.ConfigureServices(services, configuration, environment, dataRoot);
        TraceabilityModule.ConfigureServices(services, configuration, environment, dataRoot);
        DiagnosticsModule.ConfigureServices(services, configuration, environment, dataRoot);
        MetrologyModule.ConfigureServices(services, configuration, environment, dataRoot);
        ModelPackageModule.ConfigureServices(services, configuration, environment, dataRoot);
        PluginModule.ConfigureServices(services, configuration, environment, dataRoot);
        services.AddVisionHostedServices();
        return services;
    }
}
