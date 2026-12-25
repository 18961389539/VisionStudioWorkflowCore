using VisionStudio.Api.Infrastructure;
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
        services.Configure<LicenseOptions>(configuration.GetSection(LicenseOptions.SectionName));
        services.AddSingleton<CommercialLicenseService>();
        services.AddSingleton<EngineeringTemplateStore>();
        services.AddVisionHostedServices();
        return services;
    }
}
