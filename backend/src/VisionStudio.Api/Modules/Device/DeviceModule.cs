using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Device;

public sealed class DeviceModule : IApiModule
{
    public static string ModuleName => "Device";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<DeviceValidator>();
        services.AddSingleton<DeviceApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => DeviceAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapDeviceEndpoints();
        endpoints.MapRobotEndpoints();
        endpoints.MapLightControllerEndpoints();
        endpoints.MapHardwareProvenanceEndpoints();
    }
}
