using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.AI;

public sealed class AiModule : IApiModule
{
    public static string ModuleName => "Ai";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<AiValidator>();
        services.AddSingleton<AiApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => AiAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
        => endpoints.MapAiEndpoints();
}
