using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Station;

public static class StationAuthorization
{
    public const string ReadPolicy = SecurityPolicies.StationRead;
    public const string ControlPolicy = SecurityPolicies.StationControl;

    public static void Configure(AuthorizationBuilder authorization)
    {
        // Station 边界当前沿用 SecurityPolicies.StationRead、SecurityPolicies.StationControl 与 Engineer。
        _ = authorization;
    }
}
