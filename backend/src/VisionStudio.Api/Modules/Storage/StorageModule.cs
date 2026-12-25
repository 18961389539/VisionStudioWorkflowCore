using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Storage;

public sealed class StorageModule : IApiModule
{
    public static string ModuleName => "Storage";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<StorageValidator>();
        services.AddSingleton<StorageApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => StorageAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapStorageRoutes();
        endpoints.MapMediaRoutes();
    }
}
