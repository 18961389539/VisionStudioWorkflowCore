using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Traceability;

public static class TraceabilityAuthorization
{
    public const string EngineerPolicy = SecurityPolicies.Engineer;
    public const string OperatorPolicy = SecurityPolicies.Operator;
    public const string ResultsReadPolicy = SecurityPolicies.ResultsRead;

    public static void Configure(AuthorizationBuilder authorization)
    {
        _ = authorization;
    }
}
