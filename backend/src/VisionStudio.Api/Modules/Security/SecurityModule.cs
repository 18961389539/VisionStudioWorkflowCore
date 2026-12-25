using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Security;

public sealed class SecurityModule : IApiModule
{
    public static string ModuleName => "Security";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<SecurityValidator>();
        services.AddSingleton<SecurityApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => SecurityAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapSecurityRoutes();
        endpoints.MapLicenseRoutes();
        endpoints.MapCriticalActionRoutes();
    }
}
