using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Defect;

public static class DefectAuthorization
{
    public const string ReadPolicy = SecurityPolicies.Engineer;
    public const string MutatePolicy = SecurityPolicies.Engineer;

    public static void Configure(AuthorizationBuilder authorization)
    {
        // Defect 边界当前沿用 SecurityPolicies.Engineer（ProcessEdit / VisionEdit / DeviceEdit）。
        _ = authorization;
    }
}
