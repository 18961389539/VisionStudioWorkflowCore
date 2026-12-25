using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Workflow;

public static class WorkflowAuthorization
{
    public const string EngineerPolicy = SecurityPolicies.Engineer;
    public const string AdministratorPolicy = SecurityPolicies.Administrator;

    public static void Configure(AuthorizationBuilder authorization)
    {
        _ = authorization;
    }
}
