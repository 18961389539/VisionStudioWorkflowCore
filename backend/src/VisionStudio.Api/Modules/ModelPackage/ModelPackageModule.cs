using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.ModelPackage;

public sealed class ModelPackageModule : IApiModule
{
    public static string ModuleName => "ModelPackage";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<ModelPackageValidator>();
        services.AddSingleton<ModelPackageApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => ModelPackageAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
        => endpoints.MapModelPackageEndpoints();
}
