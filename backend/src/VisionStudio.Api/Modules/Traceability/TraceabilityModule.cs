using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Traceability;

public sealed class TraceabilityModule : IApiModule
{
    public static string ModuleName => "Traceability";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<TraceabilityValidator>();
        services.AddSingleton<TraceabilityApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => TraceabilityAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapTraceRoutes();
        endpoints.MapInvestigationRoutes();
        endpoints.MapFailureAnalysisRoutes();
        endpoints.MapAcceptanceReportRoutes();
        endpoints.MapReplayRoutes();
        endpoints.MapShadowRoutes();
    }
}
