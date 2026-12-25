using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Security;

public static class SecurityAuthorization
{
    public const string AdministratorPolicy = SecurityPolicies.Administrator;
    public const string EngineerPolicy = SecurityPolicies.Engineer;
    public const string OperatorPolicy = SecurityPolicies.Operator;
    public const string AuditReadPolicy = SecurityPolicies.AuditRead;

    public static void Configure(AuthorizationBuilder authorization)
    {
        // 核心策略由 CoreEngineServiceRegistration 基于 SecurityCapabilities 注册。
        _ = authorization;
    }
}
