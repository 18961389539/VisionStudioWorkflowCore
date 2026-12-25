using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Station;

public sealed class StationModule : IApiModule
{
    public static string ModuleName => "Station";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<StationValidator>();
        services.AddSingleton<StationApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => StationAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
        => endpoints.MapStationHandshakeEndpoints();
}
