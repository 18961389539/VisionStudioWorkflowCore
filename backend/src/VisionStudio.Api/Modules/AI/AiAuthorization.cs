using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.AI;

public static class AiAuthorization
{
    public const string EngineerPolicy = SecurityPolicies.Engineer;
    public const string ResultsReadPolicy = SecurityPolicies.ResultsRead;
    public const string AdministratorPolicy = SecurityPolicies.Administrator;

    public static void Configure(AuthorizationBuilder authorization)
    {
        // AI 边界当前沿用 SecurityPolicies.Engineer / ResultsRead / Administrator。
        _ = authorization;
    }
}
