using System.Security.Claims;
using VisionStudio.Api.Contracts;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Optical;
using VisionStudio.Api.Security;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Modules.Camera;

public static class CameraEndpoints
{
    public static IEndpointRouteBuilder MapCameraEndpoints(this IEndpointRouteBuilder app)
    {
        // 相机参数（曝光/增益/触发/同步）属于工程配置，改动会直接影响成像与判定（2026-12-01）。
        // 此前只有 fallback「任意已认证用户」，与标定端点同样收紧到 Engineer 及以上。
        var api = app.MapGroup(string.Empty).RequireAuthorization(CameraAuthorization.EngineerPolicy);

        api.MapGet("/api/cameras", (CameraApplicationService service) =>
            Results.Ok(service.ListCameras()))
            .Produces<IReadOnlyList<CameraDescriptor>>();

        api.MapGet("/api/cameras/adapters", (CameraApplicationService service) =>
            Results.Ok(service.ListAdapters()));

        api.MapGet("/api/cameras/discover", async (
            string? driver,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.DiscoverAsync(driver, ct)))
            .Produces<IReadOnlyList<CameraDiscoveredDevice>>()
            .RequireEngineer(CameraAudit.Discover);

        api.MapPost("/api/cameras/vendor", (
            VendorCameraRegistrationRequest request,
            CameraApplicationService service) =>
            Results.Ok(service.RegisterVendor(request)))
            .Produces<CameraDescriptor>()
            .RequireDeviceEdit(CameraAudit.RegisterVendor)
            .WithCriticalAction(CriticalActionCatalog.CameraParameters);

        api.MapPost("/api/cameras/file", (
            FileCameraRegistrationRequest request,
            CameraApplicationService service) =>
            Results.Ok(service.RegisterFile(request)))
            .Produces<CameraDescriptor>()
            .RequireDeviceEdit(CameraAudit.RegisterFile)
            .WithCriticalAction(CriticalActionCatalog.CameraParameters);

        api.MapPost("/api/cameras/{id}/open", async (
            string id,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.OpenAsync(id, ct)))
            .Produces<CameraDescriptor>()
            .RequireOperator(CameraAudit.Open);

        api.MapPost("/api/cameras/{id}/close", async (
            string id,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.CloseAsync(id, ct)))
            .Produces<CameraDescriptor>()
            .RequireOperator(CameraAudit.Close);

        api.MapPost("/api/cameras/{id}/start", async (
            string id,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.StartAsync(id, ct)))
            .Produces<CameraDescriptor>()
            .RequireOperator(CameraAudit.Start);

        api.MapPost("/api/cameras/{id}/stop", async (
            string id,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.StopAsync(id, ct)))
            .Produces<CameraDescriptor>()
            .RequireOperator(CameraAudit.Stop);

        api.MapPut("/api/cameras/{id}/settings", async (
            string id,
            CameraSettings request,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.UpdateSettingsAsync(id, request, ct)))
            .Produces<CameraDescriptor>()
            .RequireDeviceEdit(CameraAudit.UpdateSettings)
            .WithCriticalAction(CriticalActionCatalog.CameraParameters)
            .WithIdempotency();

        api.MapPost("/api/cameras/{id}/trigger", async (
            string id,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.TriggerAsync(id, ct)))
            .Produces<CameraDescriptor>()
            .RequireOperator(CameraAudit.Trigger);

        api.MapGet("/api/cameras/{id}/transport-telemetry", (
            string id,
            CameraApplicationService service) =>
            Results.Ok(service.GetTransportTelemetry(id)))
            .Produces<CameraTransportTelemetry>();

        api.MapGet("/api/cameras/{id}/preview", async (
            string id,
            int? maxWidth,
            int? quality,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.File(await service.CapturePreviewJpegAsync(id, maxWidth, quality, ct), "image/jpeg", enableRangeProcessing: false));

        return app;
    }

    public static IEndpointRouteBuilder MapCameraFeatureProfileEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/cameras/{id}/commissioning", async (
            string id,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ReadCommissioningAsync(id, ct)))
            .Produces<CameraCommissioningSnapshot>()
            .RequireEngineer(CameraAudit.ReadCommissioning);

        app.MapGet("/api/cameras/{id}/features", async (
            string id,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListFeaturesAsync(id, ct)))
            .Produces<IReadOnlyList<CameraFeatureDescriptor>>()
            .RequireEngineer(CameraAudit.ListFeatures);

        app.MapPut("/api/cameras/{id}/commissioning", async (
            string id,
            CameraCommissioningProfile request,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ApplyCommissioningAsync(id, request, ct)))
            .Produces<CameraCommissioningApplyResult>()
            .RequireDeviceEdit(CameraAudit.ApplyCommissioning)
            .WithCriticalAction(CriticalActionCatalog.CameraParameters);

        app.MapPut("/api/cameras/{id}/features/{key}", async (
            string id,
            string key,
            CameraFeatureValueRequest request,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.SetFeatureAsync(id, key, request, ct)))
            .Produces<CameraFeatureUpdateResponse>()
            .RequireDeviceEdit(CameraAudit.UpdateFeature)
            .WithCriticalAction(CriticalActionCatalog.CameraParameters);

        app.MapGet("/api/camera-feature-profiles", async (
            string? driver,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListFeatureProfilesAsync(driver, ct)))
            .Produces<IReadOnlyList<CameraFeatureProfileRecord>>()
            .RequireEngineer(CameraAudit.ListProfiles);

        app.MapGet("/api/camera-feature-profiles/{id}", async (
            string id,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetFeatureProfileAsync(id, ct)))
            .Produces<CameraFeatureProfileRecord>()
            .RequireEngineer(CameraAudit.GetProfile);

        app.MapPost("/api/camera-feature-profiles/capture", async (
            CameraFeatureProfileCaptureRequest request,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.CaptureFeatureProfileAsync(request, ct)))
            .Produces<CameraFeatureProfileRecord>()
            .RequireDeviceEdit(CameraAudit.CaptureProfile)
            .WithCriticalAction(CriticalActionCatalog.CameraParameters);

        app.MapPost("/api/camera-feature-profiles/import", async (
            CameraFeatureProfileImportRequest request,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ImportFeatureProfileAsync(request, ct)))
            .Produces<CameraFeatureProfileRecord>()
            .RequireDeviceEdit(CameraAudit.ImportProfile)
            .WithCriticalAction(CriticalActionCatalog.CameraParameters);

        app.MapPost("/api/camera-feature-profiles/{profileId}/apply/{cameraId}", async (
            string profileId,
            string cameraId,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ApplyFeatureProfileAsync(profileId, cameraId, ct)))
            .Produces<CameraFeatureProfileApplyResponse>()
            .RequireDeviceEdit(CameraAudit.ApplyProfile)
            .WithCriticalAction(CriticalActionCatalog.CameraParameters);

        app.MapDelete("/api/camera-feature-profiles/{id}", async (
            string id,
            CameraApplicationService service,
            CancellationToken ct) =>
        {
            await service.DeleteFeatureProfileAsync(id, ct);
            return Results.NoContent();
        }).RequireDeviceEdit(CameraAudit.DeleteProfile)
          .WithCriticalAction(CriticalActionCatalog.CameraParameters);

        return app;
    }

    public static IEndpointRouteBuilder MapCameraSynchronizationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/camera-sync/groups", async (CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListSyncGroupsAsync(ct)))
            .Produces<IReadOnlyList<CameraSynchronizationGroup>>()
            .RequireEngineer(CameraAudit.SyncList);

        app.MapGet("/api/camera-sync/groups/{id}", async (string id, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetSyncGroupAsync(id, ct)))
            .Produces<CameraSynchronizationGroup>()
            .RequireEngineer(CameraAudit.SyncGet);

        app.MapGet("/api/camera-sync/groups/{id}/status", async (string id, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetSyncGroupStatusAsync(id, ct)))
            .Produces<CameraSynchronizationGroupStatus>()
            .RequireOperator(CameraAudit.SyncStatus);

        app.MapGet("/api/camera-sync/runs", async (string? groupId, int? limit, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListSyncRunsAsync(groupId, limit, ct)))
            .Produces<IReadOnlyList<CameraSynchronizationRunRecord>>()
            .RequireOperator(CameraAudit.SyncRunsList);

        app.MapGet("/api/camera-sync/runs/{runId}", async (string runId, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetSyncRunAsync(runId, ct)))
            .Produces<CameraSynchronizationRunRecord>()
            .RequireOperator(CameraAudit.SyncRunsGet);

        app.MapGet("/api/camera-sync/groups/{id}/statistics", async (string id, int? limit, int? minimumSamples, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetSyncStatisticsAsync(id, limit, minimumSamples, ct)))
            .Produces<CameraSynchronizationStatistics>()
            .RequireOperator(CameraAudit.SyncStatistics);

        app.MapGet("/api/camera-sync/groups/{id}/ptp-diagnostics", async (string id, int? limit, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetSyncPtpDiagnosticsAsync(id, limit, ct)))
            .Produces<CameraSynchronizationPtpDiagnostics>()
            .RequireOperator(CameraAudit.SyncPtpDiagnostics);

        app.MapGet("/api/camera-sync/groups/{id}/gige-network-diagnostics", async (string id, int? limit, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetGigeNetworkDiagnosticsAsync(id, limit, ct)))
            .Produces<GigENetworkDiagnostics>()
            .RequireOperator(CameraAudit.SyncGigeNetworkDiagnostics);

        app.MapPost("/api/camera-sync/groups/{id}/gige-network-tests", async (string id, GigENetworkCommissioningTestRequest request, CameraApplicationService service, CancellationToken ct) =>
            Results.Accepted(value: await service.StartGigeNetworkTestAsync(id, request, ct)))
            .Produces<CameraSynchronizationCommissioningTest>(StatusCodes.Status202Accepted)
            .RequireEngineer(CameraAudit.SyncGigeNetworkTestStart);

        app.MapGet("/api/camera-sync/gige-network-tests/{testId}/report", async (string testId, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetGigeNetworkTestReportAsync(testId, ct)))
            .Produces<GigENetworkCommissioningReport>()
            .RequireOperator(CameraAudit.SyncGigeNetworkTestReport);

        app.MapGet("/api/camera-sync/groups/{id}/commissioning-tests", async (string id, int? limit, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListSyncCommissioningTestsAsync(id, limit, ct)))
            .Produces<IReadOnlyList<CameraSynchronizationCommissioningTest>>()
            .RequireOperator(CameraAudit.SyncCommissioningList);

        app.MapPost("/api/camera-sync/groups/{id}/commissioning-tests", async (string id, CameraSynchronizationCommissioningTestRequest request, CameraApplicationService service, CancellationToken ct) =>
            Results.Accepted(value: await service.StartSyncCommissioningTestAsync(id, request, ct)))
            .Produces<CameraSynchronizationCommissioningTest>(StatusCodes.Status202Accepted)
            .RequireEngineer(CameraAudit.SyncCommissioningStart);

        app.MapGet("/api/camera-sync/commissioning-tests/{testId}", async (string testId, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetSyncCommissioningTestAsync(testId, ct)))
            .Produces<CameraSynchronizationCommissioningTest>()
            .RequireOperator(CameraAudit.SyncCommissioningGet);

        app.MapPost("/api/camera-sync/commissioning-tests/{testId}/cancel", async (string testId, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CancelSyncCommissioningTestAsync(testId, ct)))
            .Produces<CameraSynchronizationCommissioningTest>()
            .RequireEngineer(CameraAudit.SyncCommissioningCancel);

        app.MapGet("/api/camera-sync/commissioning-tests/{testId}/report", async (string testId, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetSyncCommissioningReportAsync(testId, ct)))
            .Produces<CameraSynchronizationCommissioningReport>()
            .RequireOperator(CameraAudit.SyncCommissioningReport);

        app.MapGet("/api/camera-sync/commissioning-tests/{testId}/report.html", async (string testId, CameraApplicationService service, CancellationToken ct) =>
        {
            var html = await service.GetSyncCommissioningReportHtmlAsync(testId, ct);
            return Results.File(System.Text.Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8", $"camera-sync-commissioning-{testId}.html");
        }).RequireOperator(CameraAudit.SyncCommissioningReportHtml);

        app.MapPost("/api/camera-sync/groups/{id}/validate", async (string id, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ValidateSyncGroupAsync(id, ct)))
            .RequireEngineer(CameraAudit.SyncValidate);

        app.MapPut("/api/camera-sync/groups/{id}", async (
            string id, CameraSynchronizationGroupRequest request, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.SaveSyncGroupAsync(id, request, ct)))
            .Produces<CameraSynchronizationGroup>()
            .RequireEngineer(CameraAudit.SyncSave);

        app.MapDelete("/api/camera-sync/groups/{id}", async (
            string id, CameraApplicationService service, CancellationToken ct) =>
        {
            await service.DeleteSyncGroupAsync(id, ct);
            return Results.NoContent();
        }).RequireEngineer(CameraAudit.SyncDelete);

        app.MapPost("/api/camera-sync/groups/{id}/trigger", async (
            string id, CameraSynchronizationTriggerRequest request, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.TriggerSyncGroupAsync(id, request, ct)))
            .Produces<CameraSynchronizationCaptureResult>()
            .RequireOperator(CameraAudit.SyncTrigger);

        app.MapPost("/api/camera-sync/groups/{id}/schedule", async (
            string id, CameraSynchronizationTriggerRequest request, CameraApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ScheduleSyncGroupAsync(id, request, ct)))
            .Produces<CameraSynchronizationCaptureResult>()
            .RequireOperator(CameraAudit.SyncSchedule);

        return app;
    }

    public static IEndpointRouteBuilder MapOpticalTuningEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/optical-tuning").RequireAuthorization(CameraAuthorization.EngineerPolicy);

        api.MapGet("/sessions", (CameraApplicationService service) =>
            Results.Ok(service.ListOpticalSessions()))
            .Produces<IReadOnlyList<OpticalDebugSessionInfo>>();

        api.MapPost("/sessions", async (
            StartOpticalDebugSessionRequest request,
            HttpContext http,
            CameraApplicationService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.StartOpticalSessionAsync(request, actor, ct));
        }).Produces<OpticalDebugSessionInfo>()
          .RequireDeviceEdit(CameraAudit.OpticalDebugStart);

        api.MapGet("/sessions/{sessionId}", (string sessionId, CameraApplicationService service) =>
            Results.Ok(service.GetOpticalSession(sessionId)))
            .Produces<OpticalDebugSessionInfo>();

        api.MapPost("/sessions/{sessionId}/evaluate", async (
            string sessionId,
            OpticalEvaluateCandidateRequest request,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.EvaluateOpticalCandidateAsync(sessionId, request, ct)))
            .Produces<OpticalTrialOutcome>()
            .RequireDeviceEdit(CameraAudit.OpticalDebugEvaluate);

        api.MapPost("/sessions/{sessionId}/auto-optimize", async (
            string sessionId,
            OpticalAutoTuneRequest request,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.AutoOptimizeOpticalSessionAsync(sessionId, request, ct)))
            .Produces<OpticalAutoTuneResult>()
            .RequireDeviceEdit(CameraAudit.OpticalDebugAutoOptimize);

        api.MapPost("/sessions/{sessionId}/confirm-manual", async (
            string sessionId,
            OpticalManualConfirmRequest request,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ConfirmOpticalManualAsync(sessionId, request, ct)))
            .Produces<OpticalDebugSessionInfo>()
            .RequireDeviceEdit(CameraAudit.OpticalDebugConfirmManual);

        api.MapPost("/sessions/{sessionId}/restore-baseline", async (
            string sessionId,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.RestoreOpticalBaselineAsync(sessionId, ct)))
            .Produces<OpticalDebugSessionInfo>()
            .RequireDeviceEdit(CameraAudit.OpticalDebugRestoreBaseline);

        api.MapDelete("/sessions/{sessionId}", async (
            string sessionId,
            bool? restoreBaseline,
            CameraApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.CloseOpticalSessionAsync(sessionId, restoreBaseline, ct)))
            .Produces<OpticalDebugSessionInfo>()
            .RequireDeviceEdit(CameraAudit.OpticalDebugClose);

        return app;
    }
}
