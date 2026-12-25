namespace VisionStudio.Api.Modules.Security;

public static class SecurityAudit
{
    public static readonly ApiAuditDefinition Bootstrap = new("security.bootstrap", "security");
    public static readonly ApiAuditDefinition Login = new("auth.login", "session");
    public static readonly ApiAuditDefinition AutoLogin = new("auth.auto-login", "session");
    public static readonly ApiAuditDefinition Logout = new("auth.logout", "session");
    public static readonly ApiAuditDefinition ChangePassword = new("auth.change-password", "security-user");

    public static readonly ApiAuditDefinition CreateUser = new("security.user.create", "security-user");
    public static readonly ApiAuditDefinition UpdateUser = new("security.user.update", "security-user");
    public static readonly ApiAuditDefinition ResetPassword = new("security.user.reset-password", "security-user");
    public static readonly ApiAuditDefinition UnlockUser = new("security.user.unlock", "security-user");

    public static readonly ApiAuditDefinition CreateServiceToken = new("security.service-token.create", "service-token");
    public static readonly ApiAuditDefinition RotateServiceToken = new("security.service-token.rotate", "service-token");
    public static readonly ApiAuditDefinition RevokeServiceToken = new("security.service-token.revoke", "service-token");
    public static readonly ApiAuditDefinition VerifyAuditChain = new("security.audit.verify", "audit");

    public static readonly ApiAuditDefinition ImportLicense = new("license.import", "license");
    public static readonly ApiAuditDefinition ImportLicenseCrl = new("license.crl.import", "license-crl");

    public static readonly ApiAuditDefinition ApproveCriticalAction = new("critical.approval.approve", "critical-approval");
    public static readonly ApiAuditDefinition RejectCriticalAction = new("critical.approval.reject", "critical-approval");
}
