namespace VisionStudio.Api.Modules.ModelPackage;

public static class ModelPackageAudit
{
    public static readonly ApiAuditDefinition Preflight = new("model-package.preflight", "model-package");
    public static readonly ApiAuditDefinition Import = new("model-package.import", "model-package");
    public static readonly ApiAuditDefinition Smoke = new("model-package.smoke", "model-package");
    public static readonly ApiAuditDefinition Delete = new("model-package.delete", "model-package");
    public static readonly ApiAuditDefinition CreateVersion = new("model-package.version.create", "model-package");
    public static readonly ApiAuditDefinition Rollback = new("model-package.rollback", "model-package");
    public static readonly ApiAuditDefinition Compare = new("model-package.compare", "model-package");
    public static readonly ApiAuditDefinition Promote = new("model-package.promote", "model-package");

    public static readonly ApiAuditDefinition RecordShadowComparison = new("onnx.shadow.record", "onnx-shadow");

    public static readonly ApiAuditDefinition ModelAssetCreate = new("model-asset.create", "model-assets");
    public static readonly ApiAuditDefinition ModelAssetCreateVersion = new("model-asset.version.create", "model-assets");
    public static readonly ApiAuditDefinition ModelAssetImport = new("model-asset.import", "model-assets");
    public static readonly ApiAuditDefinition ModelAssetGc = new("model-asset.gc", "model-assets");
    public static readonly ApiAuditDefinition ModelAssetUpdate = new("model-asset.update", "model-assets");
    public static readonly ApiAuditDefinition ModelAssetDelete = new("model-asset.delete", "model-assets");
    public static readonly ApiAuditDefinition ModelAssetExtract = new("model-asset.extract", "model-assets");

    public static readonly ApiAuditDefinition TemplateAssetCreate = new("template-asset.create", "template-assets");
    public static readonly ApiAuditDefinition TemplateAssetCreateVersion = new("template-asset.version.create", "template-assets");
    public static readonly ApiAuditDefinition TemplateAssetDelete = new("template-asset.delete", "template-assets");
}
