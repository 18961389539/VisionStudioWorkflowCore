using Microsoft.AspNetCore.Authorization;

namespace VisionStudio.Api.Modules.Workflow;

public sealed class WorkflowModule : IApiModule
{
    public static string ModuleName => "Workflow";

    public static void ConfigureServices(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.AddSingleton<WorkflowValidator>();
        services.AddScoped<WorkflowApplicationService>();
    }

    public static void ConfigureAuthorization(AuthorizationBuilder authorization)
        => WorkflowAuthorization.Configure(authorization);

    public static void MapEndpoints(IEndpointRouteBuilder endpoints)
        => endpoints.MapWorkflowModuleEndpointsEntry();
}
