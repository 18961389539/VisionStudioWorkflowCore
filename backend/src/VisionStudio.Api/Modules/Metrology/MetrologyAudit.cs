namespace VisionStudio.Api.Modules.Metrology;

public static class MetrologyAudit
{
    public static readonly ApiAuditDefinition Read = new("metrology.read", "metrology");
    public static readonly ApiAuditDefinition CreateStudy = new("metrology.study.create", "metrology");
    public static readonly ApiAuditDefinition DeleteStudy = new("metrology.study.delete", "metrology");

    public static readonly ApiAuditDefinition SpcRead = new("spc.read", "spc");

    public static readonly ApiAuditDefinition ThreeDRead = new("metrology.3d.read", "metrology");
    public static readonly ApiAuditDefinition ThreeDExport = new("metrology.3d.export", "metrology");

    public static readonly ApiAuditDefinition CalibrationCaptureGrid = new("calibration.capture-grid", "calibration");
    public static readonly ApiAuditDefinition CalibrationSolve = new("calibration.solve", "calibration");
    public static readonly ApiAuditDefinition CalibrationCreate = new("calibration.create", "calibration");
    public static readonly ApiAuditDefinition CalibrationCreateVersion = new("calibration.version.create", "calibration");
    public static readonly ApiAuditDefinition CalibrationPublish = new("calibration.publish", "calibration");
    public static readonly ApiAuditDefinition CalibrationRollback = new("calibration.rollback", "calibration");
    public static readonly ApiAuditDefinition CalibrationIntrinsicCreate = new("calibration.intrinsic-asset.create", "calibration");
    public static readonly ApiAuditDefinition CalibrationIntrinsicCreateVersion = new("calibration.intrinsic-asset.version.create", "calibration");
    public static readonly ApiAuditDefinition CalibrationIntrinsicPublish = new("calibration.intrinsic-asset.publish", "calibration");
    public static readonly ApiAuditDefinition CalibrationIntrinsicRollback = new("calibration.intrinsic-asset.rollback", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardCreate = new("calibration.wizard.create", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardDelete = new("calibration.wizard.delete", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardAddView = new("calibration.wizard.add-view", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardAddViewImage = new("calibration.wizard.add-view-image", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardSetEnabled = new("calibration.wizard.set-enabled", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardRemoveView = new("calibration.wizard.remove-view", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardCalibrate = new("calibration.wizard.calibrate", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardImport = new("calibration.wizard.import", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardPreview = new("calibration.wizard.preview", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardDisableOutliers = new("calibration.wizard.disable-outliers", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardHandEye = new("calibration.wizard.handeye", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardHandEyeSave = new("calibration.wizard.handeye.save", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardHandEyeDelete = new("calibration.wizard.handeye.delete", "calibration");
    public static readonly ApiAuditDefinition CalibrationHandEyeAssetCreate = new("calibration.handeye-asset.create", "calibration");
    public static readonly ApiAuditDefinition CalibrationHandEyeAssetCreateVersion = new("calibration.handeye-asset.version.create", "calibration");
    public static readonly ApiAuditDefinition CalibrationHandEyeAssetPublish = new("calibration.handeye-asset.publish", "calibration");
    public static readonly ApiAuditDefinition CalibrationHandEyeAssetRollback = new("calibration.handeye-asset.rollback", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardHandEye3D = new("calibration.wizard.handeye3d", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardHandEye3DSave = new("calibration.wizard.handeye3d.save", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardHandEye3DDelete = new("calibration.wizard.handeye3d.delete", "calibration");
    public static readonly ApiAuditDefinition CalibrationHandEye3DAssetCreate = new("calibration.handeye3d-asset.create", "calibration");
    public static readonly ApiAuditDefinition CalibrationHandEye3DAssetCreateVersion = new("calibration.handeye3d-asset.version.create", "calibration");
    public static readonly ApiAuditDefinition CalibrationHandEye3DAssetPublish = new("calibration.handeye3d-asset.publish", "calibration");
    public static readonly ApiAuditDefinition CalibrationHandEye3DAssetRollback = new("calibration.handeye3d-asset.rollback", "calibration");
    public static readonly ApiAuditDefinition CalibrationWizardDualCamera = new("calibration.wizard.dual-camera", "calibration");

    public static readonly ApiAuditDefinition MatchingAutoTune = new("matching.auto-tune", "matching");

    public static readonly ApiAuditDefinition OcrTemplateCreate = new("ocr.template.create", "ocr-template");
    public static readonly ApiAuditDefinition OcrTemplateUpdateRules = new("ocr.template.update_rules", "ocr-template");
    public static readonly ApiAuditDefinition OcrTemplateActivate = new("ocr.template.activate", "ocr-template");
}
