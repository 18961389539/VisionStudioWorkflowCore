using VisionStudio.Api.Infrastructure;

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

    private static void MapCoreEndpoints(IEndpointRouteBuilder app)
    {
        app.MapSecurityEndpoints();
        app.MapLicenseEndpoints();
        app.MapCriticalActionEndpoints();
        app.MapTaskEndpoints();
        app.MapSystemEndpoints();
        app.MapPluginEndpoints();
        app.MapPluginWorkerEndpoints();
        app.MapScriptWorkerEndpoints();
        app.MapPluginBenchmarkEndpoints();
        app.MapPluginPackageEndpoints();
        app.MapDiagnosticsEndpoints();
        app.MapMetricsEndpoints();
        app.MapObservabilityEndpoints();
        app.MapCalibrationEndpoints();
        app.MapModelAssetEndpoints();
        app.MapTemplateAssetEndpoints();
        app.MapMatchingEndpoints();
        app.MapCameraEndpoints();
        app.MapLightControllerEndpoints();
        app.MapOpticalTuningEndpoints();
        app.MapCameraFeatureProfileEndpoints();
        app.MapCameraSynchronizationEndpoints();
        app.MapMediaEndpoints();
        app.MapHardwareProvenanceEndpoints();
    app.MapDeviceEndpoints();
    app.MapStationHandshakeEndpoints();
    app.MapRobotEndpoints();
        app.MapWorkflowExecutionEndpoints();
        app.MapDebugSessionEndpoints();
        app.MapJobEndpoints();
        app.MapProductRecipeEndpoints();
        app.MapRecipeParameterEndpoints();
        app.MapProductionEndpoints();
        app.MapProductionWorkstationEndpoints();
        app.MapRecipeDeliveryEndpoints();
        app.MapTraceEndpoints();
        app.MapInvestigationEndpoints();
        app.MapFailureAnalysisEndpoints();
        app.MapAcceptanceReportEndpoints();
        app.MapSpcEndpoints();
        app.MapMetrologyEndpoints();
        app.MapThreeDReportEndpoints();
        app.MapDefectGovernanceEndpoints();
        app.MapOcrTemplateEndpoints();
        app.MapModelGovernanceEndpoints();
        app.MapReplayEndpoints();
        app.MapDatasetValidationEndpoints();
        app.MapModelPackageEndpoints();
        app.MapParameterTuningEndpoints();
        app.MapAiEndpoints();
        app.MapWorkflowModuleEndpoints();
        app.MapWorkflowStoreEndpoints();
        app.MapEngineeringTemplateEndpoints();
        app.MapUpgradeCompatibilityEndpoints();
        app.MapScriptEndpoints();
        app.MapNotificationEndpoints();
        app.MapShadowEndpoints();
    }
}
