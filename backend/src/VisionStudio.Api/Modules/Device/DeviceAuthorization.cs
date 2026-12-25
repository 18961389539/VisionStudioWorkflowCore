using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Device;

public static class DeviceAuthorization
{
    public const string OperatorPolicy = SecurityPolicies.Operator;
    public const string EngineerPolicy = SecurityPolicies.Engineer;

    public static void Configure(AuthorizationBuilder authorization)
    {
        // Device / Robot / Light / Provenance 边界当前沿用 SecurityPolicies.Operator 与 SecurityPolicies.Engineer。
        _ = authorization;
    }
}
