namespace VisionStudio.Api.Modules.Camera;

public static class CameraAudit
{
    public static readonly ApiAuditDefinition Discover = new("camera.discover", "camera");
    public static readonly ApiAuditDefinition RegisterVendor = new("camera.register.vendor", "camera");
    public static readonly ApiAuditDefinition RegisterFile = new("camera.register.file", "camera");
    public static readonly ApiAuditDefinition Open = new("camera.open", "camera");
    public static readonly ApiAuditDefinition Close = new("camera.close", "camera");
    public static readonly ApiAuditDefinition Start = new("camera.start", "camera");
    public static readonly ApiAuditDefinition Stop = new("camera.stop", "camera");
    public static readonly ApiAuditDefinition UpdateSettings = new("camera.settings.update", "camera");
    public static readonly ApiAuditDefinition Trigger = new("camera.trigger", "camera");

    public static readonly ApiAuditDefinition ReadCommissioning = new("camera.commissioning.read", "camera");
    public static readonly ApiAuditDefinition ListFeatures = new("camera.features.list", "camera");
    public static readonly ApiAuditDefinition ApplyCommissioning = new("camera.commissioning.apply", "camera");
    public static readonly ApiAuditDefinition UpdateFeature = new("camera.feature.update", "camera");
    public static readonly ApiAuditDefinition ListProfiles = new("camera.profile.list", "camera-profile");
    public static readonly ApiAuditDefinition GetProfile = new("camera.profile.get", "camera-profile");
    public static readonly ApiAuditDefinition CaptureProfile = new("camera.profile.capture", "camera-profile");
    public static readonly ApiAuditDefinition ImportProfile = new("camera.profile.import", "camera-profile");
    public static readonly ApiAuditDefinition ApplyProfile = new("camera.profile.apply", "camera-profile");
    public static readonly ApiAuditDefinition DeleteProfile = new("camera.profile.delete", "camera-profile");

    public static readonly ApiAuditDefinition SyncList = new("camera.sync.list", "camera-sync");
    public static readonly ApiAuditDefinition SyncGet = new("camera.sync.get", "camera-sync");
    public static readonly ApiAuditDefinition SyncStatus = new("camera.sync.status", "camera-sync");
    public static readonly ApiAuditDefinition SyncRunsList = new("camera.sync.runs.list", "camera-sync");
    public static readonly ApiAuditDefinition SyncRunsGet = new("camera.sync.runs.get", "camera-sync");
    public static readonly ApiAuditDefinition SyncStatistics = new("camera.sync.statistics", "camera-sync");
    public static readonly ApiAuditDefinition SyncPtpDiagnostics = new("camera.sync.ptp-diagnostics", "camera-sync");
    public static readonly ApiAuditDefinition SyncGigeNetworkDiagnostics = new("camera.sync.gige-network-diagnostics", "camera-sync");
    public static readonly ApiAuditDefinition SyncGigeNetworkTestStart = new("camera.sync.gige-network-test.start", "camera-sync");
    public static readonly ApiAuditDefinition SyncGigeNetworkTestReport = new("camera.sync.gige-network-test.report", "camera-sync");
    public static readonly ApiAuditDefinition SyncCommissioningList = new("camera.sync.commissioning.list", "camera-sync");
    public static readonly ApiAuditDefinition SyncCommissioningStart = new("camera.sync.commissioning.start", "camera-sync");
    public static readonly ApiAuditDefinition SyncCommissioningGet = new("camera.sync.commissioning.get", "camera-sync");
    public static readonly ApiAuditDefinition SyncCommissioningCancel = new("camera.sync.commissioning.cancel", "camera-sync");
    public static readonly ApiAuditDefinition SyncCommissioningReport = new("camera.sync.commissioning.report", "camera-sync");
    public static readonly ApiAuditDefinition SyncCommissioningReportHtml = new("camera.sync.commissioning.report.html", "camera-sync");
    public static readonly ApiAuditDefinition SyncValidate = new("camera.sync.validate", "camera-sync");
    public static readonly ApiAuditDefinition SyncSave = new("camera.sync.save", "camera-sync");
    public static readonly ApiAuditDefinition SyncDelete = new("camera.sync.delete", "camera-sync");
    public static readonly ApiAuditDefinition SyncTrigger = new("camera.sync.trigger", "camera-sync");
    public static readonly ApiAuditDefinition SyncSchedule = new("camera.sync.schedule", "camera-sync");

    public static readonly ApiAuditDefinition OpticalDebugStart = new("optical.debug.start", "camera");
    public static readonly ApiAuditDefinition OpticalDebugEvaluate = new("optical.debug.evaluate", "camera");
    public static readonly ApiAuditDefinition OpticalDebugAutoOptimize = new("optical.debug.autoOptimize", "camera");
    public static readonly ApiAuditDefinition OpticalDebugConfirmManual = new("optical.debug.confirmManual", "camera");
    public static readonly ApiAuditDefinition OpticalDebugRestoreBaseline = new("optical.debug.restoreBaseline", "camera");
    public static readonly ApiAuditDefinition OpticalDebugClose = new("optical.debug.close", "camera");
}
