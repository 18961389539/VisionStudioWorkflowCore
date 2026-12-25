using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Modules.AI;
using VisionStudio.Api.Modules.Camera;
using VisionStudio.Api.Modules.Defect;
using VisionStudio.Api.Modules.Device;
using VisionStudio.Api.Modules.Diagnostics;
using VisionStudio.Api.Modules.Metrology;
using VisionStudio.Api.Modules.ModelPackage;
using VisionStudio.Api.Modules.Plugin;
using VisionStudio.Api.Modules.Production;
using VisionStudio.Api.Modules.Security;
using VisionStudio.Api.Modules.Station;
using VisionStudio.Api.Modules.Storage;
using VisionStudio.Api.Modules.Traceability;
using VisionStudio.Api.Modules.Workflow;

namespace VisionStudio.Api.Endpoints;

public static class EndpointMapping
{
    public static IEndpointRouteBuilder MapVisionStudioApi(this IEndpointRouteBuilder app)
    {
        var versioned = new VersionedEndpointRouteBuilder(app);
        MapCoreEndpoints(versioned);
        versioned.Commit();
        return app;
    }

    private static void MapModule(IEndpointRouteBuilder app, string module, Action<IEndpointRouteBuilder> map)
    {
        var scoped = new ModuleScopedEndpointRouteBuilder(app, module);
        map(scoped);
        scoped.Commit();
    }

    private static void MapCoreEndpoints(IEndpointRouteBuilder app)
    {
        MapModule(app, "Security", static r => Modules.Security.SecurityEndpoints.MapSecurityRoutes(r));
        MapModule(app, "License", static r => Modules.Security.SecurityEndpoints.MapLicenseRoutes(r));
        MapModule(app, "CriticalAction", static r => Modules.Security.SecurityEndpoints.MapCriticalActionRoutes(r));
        MapModule(app, "Task", static r => ProductionEndpoints.MapTaskEndpoints(r));
        MapModule(app, "System", static r => r.MapSystemEndpoints());
        MapModule(app, "Plugin", static r => Modules.Plugin.PluginEndpoints.MapPluginRegistryEndpoints(r));
        MapModule(app, "PluginWorker", static r => Modules.Plugin.PluginEndpoints.MapPluginWorkerEndpoints(r));
        MapModule(app, "ScriptWorker", static r => Modules.Plugin.PluginEndpoints.MapScriptWorkerEndpoints(r));
        MapModule(app, "PluginBenchmark", static r => Modules.Plugin.PluginEndpoints.MapPluginBenchmarkEndpoints(r));
        MapModule(app, "PluginPackage", static r => Modules.Plugin.PluginEndpoints.MapPluginPackageEndpoints(r));
        MapModule(app, "Diagnostics", static r => Modules.Diagnostics.DiagnosticsEndpoints.MapDiagnosticsRoutes(r));
        MapModule(app, "Metrics", static r => r.MapMetricsEndpoints());
        MapModule(app, "Observability", static r => Modules.Diagnostics.DiagnosticsEndpoints.MapObservabilityRoutes(r));
        MapModule(app, "Calibration", static r => Modules.Metrology.MetrologyEndpoints.MapCalibrationEndpoints(r));
        MapModule(app, "ModelAsset", static r => Modules.ModelPackage.ModelPackageEndpoints.MapModelAssetEndpoints(r));
        MapModule(app, "TemplateAsset", static r => Modules.ModelPackage.ModelPackageEndpoints.MapTemplateAssetEndpoints(r));
        MapModule(app, "Matching", static r => Modules.Metrology.MetrologyEndpoints.MapMatchingEndpoints(r));
        MapModule(app, "Camera", static r => r.MapCameraEndpoints());
        MapModule(app, "LightController", static r => r.MapLightControllerEndpoints());
        MapModule(app, "OpticalTuning", static r => r.MapOpticalTuningEndpoints());
        MapModule(app, "CameraFeatureProfile", static r => r.MapCameraFeatureProfileEndpoints());
        MapModule(app, "CameraSynchronization", static r => r.MapCameraSynchronizationEndpoints());
        MapModule(app, "Media", static r => Modules.Storage.StorageEndpoints.MapMediaRoutes(r));
        MapModule(app, "HardwareProvenance", static r => r.MapHardwareProvenanceEndpoints());
        MapModule(app, "Device", static r => r.MapDeviceEndpoints());
        MapModule(app, "StationHandshake", static r => r.MapStationHandshakeEndpoints());
        MapModule(app, "Robot", static r => r.MapRobotEndpoints());
        MapModule(app, "WorkflowExecution", static r => WorkflowEndpoints.MapWorkflowExecutionEndpoints(r));
        MapModule(app, "DebugSession", static r => WorkflowEndpoints.MapDebugSessionEndpoints(r));
        MapModule(app, "Job", static r => ProductionEndpoints.MapJobEndpoints(r));
        MapModule(app, "ProductRecipe", static r => ProductionEndpoints.MapProductRecipeEndpoints(r));
        MapModule(app, "RecipeParameter", static r => ProductionEndpoints.MapRecipeParameterEndpoints(r));
        MapModule(app, "Production", static r => ProductionEndpoints.MapProductionEndpoints(r));
        MapModule(app, "ProductionWorkstation", static r => ProductionEndpoints.MapProductionWorkstationEndpoints(r));
        MapModule(app, "RecipeDelivery", static r => ProductionEndpoints.MapRecipeDeliveryEndpoints(r));
        MapModule(app, "Storage", static r => Modules.Storage.StorageEndpoints.MapStorageRoutes(r));
        MapModule(app, "Trace", static r => Modules.Traceability.TraceabilityEndpoints.MapTraceRoutes(r));
        MapModule(app, "Investigation", static r => Modules.Traceability.TraceabilityEndpoints.MapInvestigationRoutes(r));
        MapModule(app, "FailureAnalysis", static r => Modules.Traceability.TraceabilityEndpoints.MapFailureAnalysisRoutes(r));
        MapModule(app, "AcceptanceReport", static r => Modules.Traceability.TraceabilityEndpoints.MapAcceptanceReportRoutes(r));
        MapModule(app, "Metrology", static r => Modules.Metrology.MetrologyEndpoints.MapStudyAndSpcEndpoints(r));
        MapModule(app, "ThreeDReport", static r => Modules.Metrology.MetrologyEndpoints.MapThreeDReportEndpoints(r));
        MapModule(app, "DefectGovernance", static r => DefectModule.MapEndpoints(r));
        MapModule(app, "OcrTemplate", static r => Modules.Metrology.MetrologyEndpoints.MapOcrTemplateEndpoints(r));
        MapModule(app, "Replay", static r => Modules.Traceability.TraceabilityEndpoints.MapReplayRoutes(r));
        MapModule(app, "DatasetValidation", static r => r.MapDatasetValidationEndpoints());
        MapModule(app, "ModelPackage", static r => Modules.ModelPackage.ModelPackageEndpoints.MapPackageAndGovernanceEndpoints(r));
        MapModule(app, "ParameterTuning", static r => WorkflowEndpoints.MapParameterTuningEndpoints(r));
        MapModule(app, "Ai", static r => AiModule.MapEndpoints(r));
        MapModule(app, "WorkflowModule", static r => WorkflowEndpoints.MapWorkflowModuleEndpoints(r));
        MapModule(app, "WorkflowStore", static r => WorkflowEndpoints.MapWorkflowStoreEndpoints(r));
        MapModule(app, "EngineeringTemplate", static r => WorkflowEndpoints.MapEngineeringTemplateEndpoints(r));
        MapModule(app, "UpgradeCompatibility", static r => WorkflowEndpoints.MapUpgradeCompatibilityEndpoints(r));
        MapModule(app, "Script", static r => WorkflowEndpoints.MapScriptEndpoints(r));
        MapModule(app, "Notification", static r => Modules.Diagnostics.DiagnosticsEndpoints.MapNotificationRoutes(r));
        MapModule(app, "Shadow", static r => Modules.Traceability.TraceabilityEndpoints.MapShadowRoutes(r));
    }
}
