using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Security;

public sealed class VisionStudioAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    SecurityStore store,
    ServiceTokenStore serviceTokens,
    IOptions<SecurityOptions> securityOptions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public new const string Scheme = "VisionStudioBearer";
    private readonly SecurityOptions _security = securityOptions.Value;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!_security.Enabled)
            return AuthenticateResult.Success(CreateTicket("system", "Security Disabled", SecurityRoles.Administrator));

        var header = Request.Headers.Authorization.ToString();
        var bearer = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;

        // 服务令牌只走 Authorization 头（cookie 只承载人类会话，避免与会话 token 混淆）。
        // 认证成功后角色固定为 Service：任何人类角色策略都不会通过，只能走显式作用域策略。
        if (!string.IsNullOrWhiteSpace(bearer) && bearer.StartsWith(ServiceTokenStore.TokenPrefix, StringComparison.Ordinal))
        {
            var principal = await serviceTokens.ResolveAsync(bearer, Context.RequestAborted);
            return principal is null
                ? AuthenticateResult.Fail("Invalid, expired or revoked service token.")
                : AuthenticateResult.Success(CreateServiceTicket(principal));
        }

        var token = Request.Cookies[_security.CookieName];
        if (string.IsNullOrWhiteSpace(token)) token = bearer;
        if (string.IsNullOrWhiteSpace(token)) return AuthenticateResult.NoResult();
        var user = await store.ResolveSessionAsync(token, Context.RequestAborted);
        if (user is null) return AuthenticateResult.Fail("Invalid or expired session.");
        return AuthenticateResult.Success(CreateTicket(user.Id, user.Username, user.Role, user.DisplayName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        => WriteProblemAsync(StatusCodes.Status401Unauthorized, "Unauthorized", "Authentication is required.", "unauthorized");

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
        => WriteProblemAsync(StatusCodes.Status403Forbidden, "Forbidden", "Your role does not permit this operation.", "forbidden");

    private AuthenticationTicket CreateTicket(string id, string username, string role, string? displayName = null)
    {
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role), new Claim("display_name", displayName ?? username) };
        return new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)), Scheme);
    }

    private AuthenticationTicket CreateServiceTicket(ServiceTokenPrincipal token)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, token.Id),
            new(ClaimTypes.Name, $"service:{token.Name}"),
            new(ClaimTypes.Role, SecurityRoles.Service),
            new("display_name", token.Name),
            new(SecurityClaims.ServiceTokenId, token.Id)
        };
        claims.AddRange(token.Scopes.Select(scope => new Claim(SecurityClaims.Scope, scope)));
        return new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)), Scheme);
    }

    private async Task WriteProblemAsync(int status, string title, string detail, string code)
    {
        Response.StatusCode = status; Response.ContentType = "application/problem+json";
        var correlationId = RequestCorrelation.Get(Context);
        Response.Headers["X-Correlation-ID"] = correlationId;
        await Response.WriteAsync(JsonSerializer.Serialize(new
        {
            type = ApiExceptionHandler.ProblemTypeFor(status, code),
            title,
            status,
            detail,
            code,
            correlationId
        }));
    }
}
