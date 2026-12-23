using System.Security.Claims;
using VisionStudio.Api.Optical;
using VisionStudio.Api.Security;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Endpoints;

public sealed record OpticalEvaluateCandidateRequest(
    string Stage,
    OpticalCandidateConfig Config,
    OpticalObjectiveWeights? Weights = null,
    OpticalRoi? TargetRoi = null,
    OpticalRoi? BackgroundRoi = null,
    OpticalDefectObservation? DefectObservation = null);

public sealed record OpticalManualConfirmRequest(
    double? FocusPositionMm = null,
    PolarizerMode? PolarizerMode = null,
    double? PolarizerAngleDeg = null);

public static class OpticalTuningEndpoints
{
    public static IEndpointRouteBuilder MapOpticalTuningEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/optical-tuning").RequireAuthorization(SecurityPolicies.Engineer);

        api.MapGet("/sessions", (OpticalDebugSessionService service) =>
            Results.Ok(service.ListSessions()))
            .Produces<IReadOnlyList<OpticalDebugSessionInfo>>();

        api.MapPost("/sessions", async (
            StartOpticalDebugSessionRequest request,
            HttpContext http,
            OpticalDebugSessionService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.StartAsync(request, actor, ct));
        }).Produces<OpticalDebugSessionInfo>().RequireDeviceEdit("optical.debug.start", "camera");

        api.MapGet("/sessions/{sessionId}", (string sessionId, OpticalDebugSessionService service) =>
            Results.Ok(service.GetSession(sessionId)))
            .Produces<OpticalDebugSessionInfo>();

        api.MapPost("/sessions/{sessionId}/evaluate", async (
            string sessionId,
            OpticalEvaluateCandidateRequest request,
            OpticalDebugSessionService service,
            CancellationToken ct) =>
            Results.Ok(await service.ApplyAndEvaluateAsync(
                sessionId,
                string.IsNullOrWhiteSpace(request.Stage) ? "Manual" : request.Stage,
                request.Config,
                request.Weights,
                request.TargetRoi,
                request.BackgroundRoi,
                request.DefectObservation,
                ct)))
            .Produces<OpticalTrialOutcome>().RequireDeviceEdit("optical.debug.evaluate", "camera");

        api.MapPost("/sessions/{sessionId}/auto-optimize", async (
            string sessionId,
            OpticalAutoTuneRequest request,
            OpticalTuningOptimizer optimizer,
            CancellationToken ct) =>
            Results.Ok(await optimizer.RunAsync(sessionId, request, ct)))
            .Produces<OpticalAutoTuneResult>().RequireDeviceEdit("optical.debug.autoOptimize", "camera");

        api.MapPost("/sessions/{sessionId}/confirm-manual", async (
            string sessionId,
            OpticalManualConfirmRequest request,
            OpticalDebugSessionService service,
            CancellationToken ct) =>
            Results.Ok(await service.ConfirmManualStepAsync(
                sessionId, request.FocusPositionMm, request.PolarizerMode, request.PolarizerAngleDeg, ct)))
            .Produces<OpticalDebugSessionInfo>().RequireDeviceEdit("optical.debug.confirmManual", "camera");

        api.MapPost("/sessions/{sessionId}/restore-baseline", async (
            string sessionId,
            OpticalDebugSessionService service,
            CancellationToken ct) =>
            Results.Ok(await service.RestoreBaselineAsync(sessionId, ct)))
            .Produces<OpticalDebugSessionInfo>().RequireDeviceEdit("optical.debug.restoreBaseline", "camera");

        api.MapDelete("/sessions/{sessionId}", async (
            string sessionId,
            bool? restoreBaseline,
            OpticalDebugSessionService service,
            CancellationToken ct) =>
            Results.Ok(await service.CloseAsync(sessionId, restoreBaseline ?? false, ct)))
            .Produces<OpticalDebugSessionInfo>().RequireDeviceEdit("optical.debug.close", "camera");

        return app;
    }
}
