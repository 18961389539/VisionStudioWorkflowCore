using System.Security.Claims;
using VisionStudio.Abstractions;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Security;

public static class SecurityEndpoints
{
    public static IEndpointRouteBuilder MapSecurityRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/auth/status", async (SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetAuthStatusAsync(ct)))
            .AllowAnonymous().Produces<SecurityStatus>();

        app.MapPost("/api/auth/bootstrap", async (BootstrapAdminRequest request, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.Username);
            return Results.Ok(await service.BootstrapAdminAsync(request, ct));
        }).AllowAnonymous().RequireRateLimiting("auth").WithAudit(SecurityAudit.Bootstrap)
            .Produces<SecurityUserDto>();

        app.MapPost("/api/auth/login", async (LoginRequest request, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.Username);
            var session = await service.LoginAsync(request, ct);
            AppendSessionCookie(http, service.Options, session.Token, session.ExpiresAt);
            return Results.Ok(new SessionUserResponse(session.ExpiresAt, session.User));
        }).AllowAnonymous().RequireRateLimiting("auth").WithAudit(SecurityAudit.Login)
            .Produces<SessionUserResponse>();

        app.MapPost("/api/auth/auto-login", async (HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            var security = service.Options;
            if (!security.Enabled || !security.AutoLoginAdmin) return Results.NotFound();
            AuditContext.SetTarget(http, security.AutoLoginUsername);
            var session = await service.AutoLoginAdminAsync(ct);
            AppendSessionCookie(http, security, session.Token, session.ExpiresAt);
            return Results.Ok(new SessionUserResponse(session.ExpiresAt, session.User));
        }).AllowAnonymous().RequireRateLimiting("auth").WithAudit(SecurityAudit.AutoLogin)
            .Produces<SessionUserResponse>();

        app.MapPost("/api/auth/logout", async (HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            var token = http.Request.Cookies[service.Options.CookieName] ?? Bearer(http.Request.Headers.Authorization.ToString());
            await service.LogoutAsync(token, ct);
            http.Response.Cookies.Delete(service.Options.CookieName, SessionCookieOptions(http));
            return Results.Ok(new LogoutResponse(true));
        }).WithAudit(SecurityAudit.Logout).Produces<LogoutResponse>();

        app.MapGet("/api/auth/me", (ClaimsPrincipal user) => Results.Ok(new CurrentUserResponse(
            user.FindFirstValue(ClaimTypes.NameIdentifier),
            user.Identity?.Name,
            user.FindFirstValue("display_name"),
            user.FindFirstValue(ClaimTypes.Role))))
            .Produces<CurrentUserResponse>();

        app.MapPost("/api/auth/change-password", async (ChangePasswordRequest request, ClaimsPrincipal user, SecurityApplicationService service, CancellationToken ct) =>
        {
            await service.ChangePasswordAsync(user, request, ct);
            return Results.Ok(new ChangePasswordResult(true, true));
        }).WithAudit(SecurityAudit.ChangePassword).Produces<ChangePasswordResult>();

        app.MapGet("/api/security/users", async (SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListUsersAsync(ct)))
            .RequireAuthorization(SecurityAuthorization.AdministratorPolicy).Produces<IReadOnlyList<SecurityUserDto>>();

        app.MapPost("/api/security/users", async (CreateSecurityUserRequest request, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.Username);
            return Results.Ok(await service.CreateUserAsync(request, ct));
        }).RequireAuthorization(SecurityAuthorization.AdministratorPolicy).WithAudit(SecurityAudit.CreateUser)
            .WithCriticalAction(CriticalActionCatalog.SecurityConfig)
            .Produces<SecurityUserDto>();

        app.MapPut("/api/security/users/{id}", async (string id, UpdateSecurityUserRequest request, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, id);
            return Results.Ok(await service.UpdateUserAsync(id, request, ct));
        }).RequireAuthorization(SecurityAuthorization.AdministratorPolicy).WithAudit(SecurityAudit.UpdateUser)
            .WithCriticalAction(CriticalActionCatalog.SecurityConfig)
            .Produces<SecurityUserDto>();

        app.MapPost("/api/security/users/{id}/reset-password", async (string id, ResetPasswordRequest request, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, id);
            await service.ResetPasswordAsync(id, request, ct);
            return Results.Ok(new ResetPasswordResult(true, true));
        }).RequireAuthorization(SecurityAuthorization.AdministratorPolicy).WithAudit(SecurityAudit.ResetPassword)
            .WithCriticalAction(CriticalActionCatalog.SecurityConfig)
            .Produces<ResetPasswordResult>();

        app.MapPost("/api/security/users/{id}/unlock", async (string id, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, id);
            return Results.Ok(await service.UnlockUserAsync(id, ct));
        }).RequireAuthorization(SecurityAuthorization.AdministratorPolicy).WithAudit(SecurityAudit.UnlockUser)
            .WithCriticalAction(CriticalActionCatalog.SecurityConfig)
            .Produces<SecurityUserDto>();

        app.MapGet("/api/security/service-tokens", async (SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListServiceTokensAsync(ct)))
            .RequireAuthorization(SecurityAuthorization.AdministratorPolicy).Produces<IReadOnlyList<ServiceTokenDto>>();

        app.MapPost("/api/security/service-tokens", async (CreateServiceTokenRequest request, HttpContext http, ClaimsPrincipal user, SecurityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.Name);
            return Results.Ok(await service.CreateServiceTokenAsync(request, user.Identity?.Name, ct));
        }).RequireAdministrator(SecurityAudit.CreateServiceToken)
            .WithCriticalAction(CriticalActionCatalog.SecurityConfig).Produces<ServiceTokenCreated>();

        app.MapPost("/api/security/service-tokens/{id}/rotate", async (string id, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, id);
            return Results.Ok(await service.RotateServiceTokenAsync(id, ct));
        }).RequireAdministrator(SecurityAudit.RotateServiceToken)
            .WithCriticalAction(CriticalActionCatalog.SecurityConfig).Produces<ServiceTokenCreated>();

        app.MapPost("/api/security/service-tokens/{id}/revoke", async (string id, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, id);
            return Results.Ok(await service.RevokeServiceTokenAsync(id, ct));
        }).RequireAdministrator(SecurityAudit.RevokeServiceToken)
            .WithCriticalAction(CriticalActionCatalog.SecurityConfig).Produces<ServiceTokenDto>();

        app.MapGet("/api/audit", async (int? offset, int? limit, string? username, string? action, SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListAuditEventsAsync(offset, limit, username, action, ct)))
            .RequireAuthorization(SecurityAuthorization.AuditReadPolicy).Produces<IReadOnlyList<AuditEventDto>>();

        app.MapGet("/api/security/audit/verify", async (SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.VerifyAuditChainAsync(ct)))
            .RequireAdministrator(SecurityAudit.VerifyAuditChain).Produces<AuditChainVerification>();

        return app;
    }

    public static IEndpointRouteBuilder MapLicenseRoutes(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/license");

        group.MapGet("/fingerprint", (SecurityApplicationService service) =>
            Results.Ok(service.GetLicenseFingerprint()))
            .RequireAuthorization(SecurityAuthorization.OperatorPolicy)
            .Produces<DeviceFingerprintInfo>();

        group.MapGet("/status", async (SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetLicenseStatusAsync(ct)))
            .RequireAuthorization(SecurityAuthorization.OperatorPolicy)
            .Produces<LicenseStatusDto>();

        group.MapPost("/verify", async (HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "system";
            return Results.Ok(await service.VerifyLicenseAsync(actor, ct));
        }).RequireAuthorization(SecurityAuthorization.EngineerPolicy)
          .Produces<LicenseStatusDto>();

        group.MapPost("/import", async (CommercialLicenseManifest manifest, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "admin";
            return Results.Ok(await service.ImportLicenseAsync(manifest, actor, ct));
        }).RequireAuthorization(SecurityAuthorization.AdministratorPolicy)
          .WithAudit(SecurityAudit.ImportLicense)
          .Produces<LicenseStatusDto>();

        group.MapGet("/revocations", async (SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListLicenseRevocationsAsync(ct)))
            .RequireAuthorization(SecurityAuthorization.EngineerPolicy)
            .Produces<IReadOnlyList<RevokedLicenseEntry>>();

        group.MapPost("/revocations", async (LicenseRevocationManifest crl, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "admin";
            return Results.Ok(await service.ImportLicenseCrlAsync(crl, actor, ct));
        }).RequireAuthorization(SecurityAuthorization.AdministratorPolicy)
          .WithAudit(SecurityAudit.ImportLicenseCrl)
          .Produces<CrlVerificationResult>();

        group.MapGet("/audit", async (int? limit, string? eventType, SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.QueryLicenseAuditAsync(limit, eventType, ct)))
            .RequireAuthorization(SecurityAuthorization.EngineerPolicy)
            .Produces<IReadOnlyList<LicenseAuditLogEntry>>();

        return app;
    }

    public static IEndpointRouteBuilder MapCriticalActionRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/critical-actions/approvals", async (string? status, ClaimsPrincipal user, SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListApprovalsAsync(status, user, ct)))
            .RequireAuthorization().Produces<IReadOnlyList<CriticalActionApprovalDto>>();

        app.MapGet("/api/critical-actions/approvals/{id}", async (string id, ClaimsPrincipal user, SecurityApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetApprovalAsync(id, user, ct)))
            .RequireAuthorization().Produces<CriticalActionApprovalDto>();

        app.MapPost("/api/critical-actions/approvals/{id}/approve", async (string id, ApproveCriticalActionRequest? request,
            ClaimsPrincipal user, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            var decision = await service.DecideApprovalAsync(id, true, request?.Note, user, ct);
            AuditContext.SetTarget(http, id);
            return Results.Ok(decision);
        }).RequireAuthorization(SecurityAuthorization.EngineerPolicy).WithAudit(SecurityAudit.ApproveCriticalAction)
          .Produces<CriticalActionApprovalDto>();

        app.MapPost("/api/critical-actions/approvals/{id}/reject", async (string id, ApproveCriticalActionRequest? request,
            ClaimsPrincipal user, HttpContext http, SecurityApplicationService service, CancellationToken ct) =>
        {
            var decision = await service.DecideApprovalAsync(id, false, request?.Note, user, ct);
            AuditContext.SetTarget(http, id);
            return Results.Ok(decision);
        }).RequireAuthorization(SecurityAuthorization.EngineerPolicy).WithAudit(SecurityAudit.RejectCriticalAction)
          .Produces<CriticalActionApprovalDto>();

        return app;
    }

    private static void AppendSessionCookie(HttpContext http, SecurityOptions options, string token, DateTimeOffset expires)
        => http.Response.Cookies.Append(options.CookieName, token, SessionCookieOptions(http, expires));

    private static CookieOptions SessionCookieOptions(HttpContext http, DateTimeOffset? expires = null)
        => new()
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            IsEssential = true,
            Path = "/",
            Expires = expires
        };

    private static string? Bearer(string header)
        => header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
}
