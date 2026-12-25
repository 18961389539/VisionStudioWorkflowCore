using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Diagnostics;

public static class DiagnosticsAuthorization
{
    public const string OperatorPolicy = SecurityPolicies.Operator;
    public const string EngineerPolicy = SecurityPolicies.Engineer;
    public const string AdministratorPolicy = SecurityPolicies.Administrator;

    public static void Configure(AuthorizationBuilder authorization)
    {
        _ = authorization;
    }
}
