using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Production;

public sealed class ProductionModule : IApiModule
{
    public static string ModuleName => "Production";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<ProductionValidator>();
        services.AddScoped<ProductionApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => ProductionAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
        => endpoints.MapProductionModuleEndpoints();
}
