namespace VisionStudio.Api.Modules.Diagnostics;

public static class DiagnosticsAudit
{
    public static readonly ApiAuditDefinition Summary = new("diagnostics.summary", "diagnostics");
    public static readonly ApiAuditDefinition VisionHealth = new("diagnostics.vision_health", "diagnostics");
    public static readonly ApiAuditDefinition VisionHealthEvaluate = new("diagnostics.vision_health.evaluate", "diagnostics");
    public static readonly ApiAuditDefinition Assets = new("diagnostics.assets", "diagnostics");
    public static readonly ApiAuditDefinition Events = new("diagnostics.events", "diagnostics");
    public static readonly ApiAuditDefinition RunCounters = new("diagnostics.run-counters", "diagnostics");
    public static readonly ApiAuditDefinition NodeDurations = new("diagnostics.node-durations", "diagnostics");
    public static readonly ApiAuditDefinition NodeSpans = new("diagnostics.node-spans", "diagnostics");
    public static readonly ApiAuditDefinition DeploymentPreflight = new("diagnostics.deployment_preflight", "diagnostics");
    public static readonly ApiAuditDefinition Bundle = new("diagnostics.bundle", "diagnostics");
    public static readonly ApiAuditDefinition FieldPackage = new("diagnostics.field-package", "diagnostics");
    public static readonly ApiAuditDefinition ReproPackage = new("diagnostics.repro_package", "diagnostics");
    public static readonly ApiAuditDefinition LogLevelRead = new("diagnostics.log_level.read", "diagnostics");
    public static readonly ApiAuditDefinition LogLevelUpdate = new("diagnostics.log_level.update", "diagnostics");
    public static readonly ApiAuditDefinition Metrics = new("diagnostics.metrics", "diagnostics");

    public static readonly ApiAuditDefinition ObservabilityField = new("observability.field", "observability");
    public static readonly ApiAuditDefinition ObservabilityTrace = new("observability.trace", "observability");

    public static readonly ApiAuditDefinition NotificationRead = new("notification.credentials.read", "notification");
    public static readonly ApiAuditDefinition NotificationWrite = new("notification.credentials.write", "notification");
    public static readonly ApiAuditDefinition NotificationDelete = new("notification.credentials.delete", "notification");

    public static readonly ApiAuditDefinition LeaseRelease = new("lease.release", "lease");
}
