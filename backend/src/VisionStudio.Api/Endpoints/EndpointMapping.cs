namespace VisionStudio.Api.Endpoints;

public static class EndpointMapping
{
    public static IEndpointRouteBuilder MapVisionStudioApi(this IEndpointRouteBuilder app)
    {
        app.MapSecurityEndpoints();
        app.MapCriticalActionEndpoints();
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
        app.MapSpcEndpoints();
        app.MapMetrologyEndpoints();
        app.MapReplayEndpoints();
        app.MapDatasetValidationEndpoints();
        app.MapModelPackageEndpoints();
        app.MapParameterTuningEndpoints();
        app.MapAiEndpoints();
        app.MapWorkflowModuleEndpoints();
        app.MapWorkflowStoreEndpoints();
        app.MapUpgradeCompatibilityEndpoints();
        app.MapScriptEndpoints();
        app.MapNotificationEndpoints();
        app.MapShadowEndpoints();
        return app;
    }
}
