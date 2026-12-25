using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Production;

public static class ProductionAuthorization
{
    public const string StationReadPolicy = SecurityPolicies.StationRead;
    public const string StationControlPolicy = SecurityPolicies.StationControl;
    public const string StationDeliveryPolicy = SecurityPolicies.StationDelivery;
    public const string ResultsReadPolicy = SecurityPolicies.ResultsRead;
    public const string OperatorPolicy = SecurityPolicies.Operator;
    public const string EngineerPolicy = SecurityPolicies.Engineer;
    public const string AdministratorPolicy = SecurityPolicies.Administrator;

    public static void Configure(AuthorizationBuilder authorization)
    {
        _ = authorization;
    }
}
