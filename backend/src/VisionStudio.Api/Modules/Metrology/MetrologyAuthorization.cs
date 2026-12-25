using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Metrology;

public static class MetrologyAuthorization
{
    public const string ResultsReadPolicy = SecurityPolicies.ResultsRead;
    public const string CalibrationPolicy = SecurityPolicies.VisionEdit;
    public const string OcrTemplateReadPolicy = SecurityPolicies.Engineer;

    public static void Configure(AuthorizationBuilder authorization)
    {
        _ = authorization;
    }
}
