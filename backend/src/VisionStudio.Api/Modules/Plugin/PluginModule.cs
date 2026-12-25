using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Plugin;

public sealed class PluginModule : IApiModule
{
    public static string ModuleName => "Plugin";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<PluginValidator>();
        services.AddSingleton<PluginApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => PluginAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
        => endpoints.MapPluginEndpoints();
}
