using System.Security.Claims;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Security;

public sealed class SecurityValidator
{
    public string RequireApproverIdentity(ClaimsPrincipal user)
        => user.Identity?.Name ?? throw new ApiValidationException("Approver identity is required.");

    public string RequireUserId(ClaimsPrincipal user)
        => user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new ApiUnauthorizedException("Authenticated user id is required.");
}
