using System.Security.Claims;
using Microsoft.Extensions.Options;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules.Security;

public sealed class SecurityApplicationService(
    SecurityStore securityStore,
    ServiceTokenStore serviceTokenStore,
    AuditEventStore auditStore,
    CommercialLicenseService licenseService,
    CriticalActionApprovalStore approvalStore,
    SecurityValidator validator,
    IOptions<SecurityOptions> securityOptions)
{
    public SecurityOptions Options => securityOptions.Value;

    public async Task<SecurityStatus> GetAuthStatusAsync(CancellationToken ct)
    {
        var opts = Options;
        return new SecurityStatus(
            opts.Enabled,
            opts.Enabled && !await securityStore.HasUsersAsync(ct),
            opts.Enabled && opts.AutoLoginAdmin);
    }

    public Task<SecurityUserDto> BootstrapAdminAsync(BootstrapAdminRequest request, CancellationToken ct)
        => securityStore.BootstrapAdministratorAsync(request, ct);

    public Task<LoginResponse> LoginAsync(LoginRequest request, CancellationToken ct)
        => securityStore.LoginAsync(request, ct);

    public Task<LoginResponse> AutoLoginAdminAsync(CancellationToken ct)
        => securityStore.AutoLoginAdministratorAsync(Options.AutoLoginUsername, Options.AutoLoginDisplayName, ct);

    public Task LogoutAsync(string? token, CancellationToken ct)
        => token is not null ? securityStore.LogoutAsync(token, ct) : Task.CompletedTask;

    public Task ChangePasswordAsync(ClaimsPrincipal user, ChangePasswordRequest request, CancellationToken ct)
        => securityStore.ChangePasswordAsync(validator.RequireUserId(user), request.CurrentPassword, request.NewPassword, ct);

    public Task<IReadOnlyList<SecurityUserDto>> ListUsersAsync(CancellationToken ct)
        => securityStore.ListUsersAsync(ct);

    public Task<SecurityUserDto> CreateUserAsync(CreateSecurityUserRequest request, CancellationToken ct)
        => securityStore.CreateUserAsync(request, ct);

    public Task<SecurityUserDto> UpdateUserAsync(string id, UpdateSecurityUserRequest request, CancellationToken ct)
        => securityStore.UpdateUserAsync(id, request, ct);

    public Task ResetPasswordAsync(string id, ResetPasswordRequest request, CancellationToken ct)
        => securityStore.ResetPasswordAsync(id, request.Password, ct);

    public Task<SecurityUserDto> UnlockUserAsync(string id, CancellationToken ct)
        => securityStore.UnlockAsync(id, ct);

    public Task<IReadOnlyList<ServiceTokenDto>> ListServiceTokensAsync(CancellationToken ct)
        => serviceTokenStore.ListAsync(ct);

    public Task<ServiceTokenCreated> CreateServiceTokenAsync(CreateServiceTokenRequest request, string? actor, CancellationToken ct)
        => serviceTokenStore.CreateAsync(request, actor, ct);

    public Task<ServiceTokenCreated> RotateServiceTokenAsync(string id, CancellationToken ct)
        => serviceTokenStore.RotateAsync(id, ct);

    public Task<ServiceTokenDto> RevokeServiceTokenAsync(string id, CancellationToken ct)
        => serviceTokenStore.RevokeAsync(id, ct);

    public Task<IReadOnlyList<AuditEventDto>> ListAuditEventsAsync(int? offset, int? limit, string? username, string? action, CancellationToken ct)
        => auditStore.ListAsync(offset ?? 0, limit ?? 100, username, action, ct);

    public Task<AuditChainVerification> VerifyAuditChainAsync(CancellationToken ct)
        => auditStore.VerifyChainAsync(ct);

    public DeviceFingerprintInfo GetLicenseFingerprint()
        => licenseService.GetFingerprint();

    public Task<LicenseStatusDto> GetLicenseStatusAsync(CancellationToken ct)
        => licenseService.GetCurrentStatusAsync(ct);

    public Task<LicenseStatusDto> VerifyLicenseAsync(string actor, CancellationToken ct)
        => licenseService.VerifyAndAuditAsync(actor, ct);

    public Task<LicenseStatusDto> ImportLicenseAsync(CommercialLicenseManifest manifest, string actor, CancellationToken ct)
        => licenseService.ImportLicenseAsync(manifest, actor, ct);

    public Task<IReadOnlyList<RevokedLicenseEntry>> ListLicenseRevocationsAsync(CancellationToken ct)
        => licenseService.ListRevocationsAsync(ct);

    public Task<CrlVerificationResult> ImportLicenseCrlAsync(LicenseRevocationManifest crl, string actor, CancellationToken ct)
        => licenseService.ImportCrlAsync(crl, actor, ct);

    public Task<IReadOnlyList<LicenseAuditLogEntry>> QueryLicenseAuditAsync(int? limit, string? eventType, CancellationToken ct)
        => licenseService.QueryAuditAsync(limit ?? 100, eventType, ct);

    public async Task<IReadOnlyList<CriticalActionApprovalDto>> ListApprovalsAsync(string? status, ClaimsPrincipal user, CancellationToken ct)
    {
        var role = user.FindFirstValue(ClaimTypes.Role);
        var seeAll = SecurityCapabilities.Satisfies(role, SecurityCapabilities.AuditRead);
        return await approvalStore.ListAsync(status, user.Identity?.Name, seeAll, ct);
    }

    public async Task<CriticalActionApprovalDto> GetApprovalAsync(string id, ClaimsPrincipal user, CancellationToken ct)
    {
        var row = await approvalStore.GetAsync(id, ct) ?? throw new ApiNotFoundException("The critical action approval was not found.");
        var role = user.FindFirstValue(ClaimTypes.Role);
        if (!SecurityCapabilities.Satisfies(role, SecurityCapabilities.AuditRead) &&
            !string.Equals(row.RequestedBy, user.Identity?.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiNotFoundException("The critical action approval was not found.");
        }
        return row;
    }

    public async Task<CriticalActionApprovalDto> DecideApprovalAsync(
        string id,
        bool approve,
        string? note,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var approver = validator.RequireApproverIdentity(user);
        var existing = await approvalStore.GetAsync(id, ct) ?? throw new ApiNotFoundException("The critical action approval was not found.");
        var definition = CriticalActionCatalog.Find(existing.ActionId)
            ?? throw new ApiConflictException($"The approval references unknown critical action '{existing.ActionId}'.");
        if (string.Equals(existing.RequestedBy, approver, StringComparison.OrdinalIgnoreCase))
            throw new ApiConflictException("The approver must be a different person than the requester (two-person rule).");
        var role = user.FindFirstValue(ClaimTypes.Role);
        if (!SecurityCapabilities.Satisfies(role, definition.Capability))
            throw new ApiForbiddenException($"Approving '{definition.Id}' requires the {definition.Capability} capability.");
        return await approvalStore.DecideAsync(id, approver, approve, note, ct);
    }
}
