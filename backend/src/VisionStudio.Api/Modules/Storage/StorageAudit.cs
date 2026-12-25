namespace VisionStudio.Api.Modules.Storage;

public static class StorageAudit
{
    public static readonly ApiAuditDefinition Cleanup = new("storage.cleanup", "storage");
    public static readonly ApiAuditDefinition BackupCreate = new("storage.backup.create", "storage");
    public static readonly ApiAuditDefinition BackupDelete = new("storage.backup.delete", "storage");
    public static readonly ApiAuditDefinition Restore = new("storage.restore", "storage");
    public static readonly ApiAuditDefinition BackupDrill = new("storage.backup.drill", "storage");
    public static readonly ApiAuditDefinition TieringRun = new("storage.tiering.run", "storage");
    public static readonly ApiAuditDefinition MaintenanceRecover = new("storage.maintenance.recover", "storage");

    public static readonly ApiAuditDefinition MediaSourceRead = new("media.source.read", "media");
    public static readonly ApiAuditDefinition MediaLinkRead = new("media.link.read", "media");
    public static readonly ApiAuditDefinition MediaCollectionCreate = new("media.collection.create", "media");
    public static readonly ApiAuditDefinition MediaLinkCreate = new("media.link.create", "media");
    public static readonly ApiAuditDefinition MediaImport = new("media.import", "media");
    public static readonly ApiAuditDefinition MediaLinkDelete = new("media.link.delete", "media");
    public static readonly ApiAuditDefinition MediaItemDelete = new("media.item.delete", "media");
    public static readonly ApiAuditDefinition MediaBulk = new("media.bulk", "media");
    public static readonly ApiAuditDefinition MediaManifestRead = new("media.manifest.read", "media");
    public static readonly ApiAuditDefinition MediaManifestVerify = new("media.manifest.verify", "media");
    public static readonly ApiAuditDefinition MediaIntegrityRead = new("media.integrity.read", "media");
    public static readonly ApiAuditDefinition MediaMaintenance = new("media.maintenance", "media");
}
