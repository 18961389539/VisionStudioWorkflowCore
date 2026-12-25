using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Defect;

public sealed class DefectModule : IApiModule
{
    public static string ModuleName => "Defect";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<DefectValidator>();
        services.AddSingleton<DefectApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => DefectAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
        => endpoints.MapDefectEndpoints();
}
