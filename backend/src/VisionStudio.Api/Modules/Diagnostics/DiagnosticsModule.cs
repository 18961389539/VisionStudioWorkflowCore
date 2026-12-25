using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Diagnostics;

public sealed class DiagnosticsModule : IApiModule
{
    public static string ModuleName => "Diagnostics";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<DiagnosticsValidator>();
        services.AddSingleton<DiagnosticsApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => DiagnosticsAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapDiagnosticsRoutes();
        endpoints.MapObservabilityRoutes();
        endpoints.MapNotificationRoutes();
    }
}
