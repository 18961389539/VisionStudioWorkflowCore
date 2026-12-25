using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Camera;

public static class CameraAuthorization
{
    public const string EngineerPolicy = SecurityPolicies.Engineer;
    public const string OperatorPolicy = SecurityPolicies.Operator;

    public static void Configure(AuthorizationBuilder authorization)
    {
        // Camera / FeatureProfile / Synchronization / OpticalTuning 边界当前沿用 SecurityPolicies.Engineer 与 SecurityPolicies.Operator。
        _ = authorization;
    }
}
