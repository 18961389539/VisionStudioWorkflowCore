using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Metrology;

public sealed class MetrologyModule : IApiModule
{
    public static string ModuleName => "Metrology";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<MetrologyValidator>();
        services.AddSingleton<MetrologyApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => MetrologyAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
        => endpoints.MapMetrologyEndpoints();
}
