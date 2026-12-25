using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Plugin;

public static class PluginAuthorization
{
    public const string BenchmarkReadPolicy = SecurityPolicies.Engineer;

    public static void Configure(AuthorizationBuilder authorization)
    {
        _ = authorization;
    }
}
