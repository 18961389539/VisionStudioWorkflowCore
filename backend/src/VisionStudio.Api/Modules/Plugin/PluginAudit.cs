namespace VisionStudio.Api.Modules.Plugin;

public static class PluginAudit
{
    public static readonly ApiAuditDefinition Rescan = new("plugin.rescan", "plugin-registry");

    public static readonly ApiAuditDefinition PackagePreflight = new("plugin.package.preflight", "plugin-package");
    public static readonly ApiAuditDefinition PackageInstall = new("plugin.package.install", "plugin-package");
    public static readonly ApiAuditDefinition PackageSelectVersion = new("plugin.package.select-version", "plugin-package");
    public static readonly ApiAuditDefinition PackageRollback = new("plugin.package.rollback", "plugin-package");
    public static readonly ApiAuditDefinition PackageRemoveVersion = new("plugin.package.remove-version", "plugin-package");

    public static readonly ApiAuditDefinition PublisherTrust = new("plugin.publisher.trust", "plugin-publisher");
    public static readonly ApiAuditDefinition PublisherUntrust = new("plugin.publisher.untrust", "plugin-publisher");

    public static readonly ApiAuditDefinition AllowlistRead = new("plugin.allowlist.read", "plugin-package");
    public static readonly ApiAuditDefinition AllowlistAllow = new("plugin.allowlist.allow", "plugin-package");
    public static readonly ApiAuditDefinition AllowlistRevoke = new("plugin.allowlist.revoke", "plugin-package");

    public static readonly ApiAuditDefinition BenchmarkStart = new("plugin-benchmark.start", "plugin-benchmark");
    public static readonly ApiAuditDefinition BenchmarkCancel = new("plugin-benchmark.cancel", "plugin-benchmark");

    public static readonly ApiAuditDefinition WorkerRestart = new("plugin-worker.restart", "plugin-worker");
    public static readonly ApiAuditDefinition WorkerPerformanceReset = new("plugin-worker.performance.reset", "plugin-worker");

    public static readonly ApiAuditDefinition ScriptWorkerStatus = new("script.worker.status", "script");
    public static readonly ApiAuditDefinition ScriptWorkerRestart = new("script.worker.restart", "script");
}
