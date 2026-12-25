using System.Security.Claims;
using VisionStudio.Abstractions;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Endpoints;

public static class LicenseEndpoints
{
    public static IEndpointRouteBuilder MapLicenseEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/license");

        group.MapGet("/fingerprint", (CommercialLicenseService service) =>
            Results.Ok(service.GetFingerprint()))
            .RequireAuthorization(SecurityPolicies.Operator)
            .Produces<DeviceFingerprintInfo>();

        group.MapGet("/status", async (CommercialLicenseService service, CancellationToken ct) =>
            Results.Ok(await service.GetCurrentStatusAsync(ct)))
            .RequireAuthorization(SecurityPolicies.Operator)
            .Produces<LicenseStatusDto>();

        group.MapPost("/verify", async (HttpContext http, CommercialLicenseService service, CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "system";
            return Results.Ok(await service.VerifyAndAuditAsync(actor, ct));
        }).RequireAuthorization(SecurityPolicies.Engineer)
          .Produces<LicenseStatusDto>();

        group.MapPost("/import", async (
            CommercialLicenseManifest manifest,
            HttpContext http,
            CommercialLicenseService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "admin";
            return Results.Ok(await service.ImportLicenseAsync(manifest, actor, ct));
        }).RequireAuthorization(SecurityPolicies.Administrator)
          .WithAudit("license.import", "license")
          .Produces<LicenseStatusDto>();

        group.MapGet("/revocations", async (CommercialLicenseService service, CancellationToken ct) =>
            Results.Ok(await service.ListRevocationsAsync(ct)))
            .RequireAuthorization(SecurityPolicies.Engineer)
            .Produces<IReadOnlyList<RevokedLicenseEntry>>();

        group.MapPost("/revocations", async (
            LicenseRevocationManifest crl,
            HttpContext http,
            CommercialLicenseService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "admin";
            return Results.Ok(await service.ImportCrlAsync(crl, actor, ct));
        }).RequireAuthorization(SecurityPolicies.Administrator)
          .WithAudit("license.crl.import", "license-crl")
          .Produces<CrlVerificationResult>();

        group.MapGet("/audit", async (int? limit, string? eventType, CommercialLicenseService service, CancellationToken ct) =>
            Results.Ok(await service.QueryAuditAsync(limit ?? 100, eventType, ct)))
            .RequireAuthorization(SecurityPolicies.Engineer)
            .Produces<IReadOnlyList<LicenseAuditLogEntry>>();

        return app;
    }
}
