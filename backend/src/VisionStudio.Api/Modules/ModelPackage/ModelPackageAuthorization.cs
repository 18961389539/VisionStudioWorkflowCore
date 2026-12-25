using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.ModelPackage;

public static class ModelPackageAuthorization
{
    public const string ReadPolicy = SecurityPolicies.Engineer;
    public const string MutatePolicy = SecurityPolicies.Engineer;

    public static void Configure(AuthorizationBuilder authorization)
    {
        _ = authorization;
    }
}
