using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Camera;

public sealed class CameraModule : IApiModule
{
    public static string ModuleName => "Camera";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<CameraValidator>();
        services.AddSingleton<CameraApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => CameraAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapCameraEndpoints();
        endpoints.MapCameraFeatureProfileEndpoints();
        endpoints.MapCameraSynchronizationEndpoints();
        endpoints.MapOpticalTuningEndpoints();
    }
}
