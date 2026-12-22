using VisionStudio.Api.Security;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Endpoints;

public sealed record StationHandshakeTriggerRequest(
    string CycleId,
    string RecipeVersion,
    string CameraSerialNumber,
    long? ExpectedFrameId = null,
    string? PartId = null,
    DateTimeOffset? TriggeredAt = null);

public sealed record StationHandshakeFrameRequest(string CycleId, long FrameId);
public sealed record StationHandshakeCompleteRequest(string CycleId, VisionStationResult Result);
public sealed record StationHandshakeCycleRequest(string CycleId, string? ResultId = null);
public sealed record StationHandshakeFailRequest(string CycleId, string? Code = null, string? Message = null);
public sealed record StationHandshakeCancelRequest(string CycleId, string? Message = null);
public sealed record StationHandshakeRecipeRequest(string RecipeVersion);
public sealed record StationHandshakeDisconnectRequest(string? Reason = null);
public sealed record StationHandshakeFaultRequest(string Code, string Message);

public static class StationHandshakeEndpoints
{
    public static IEndpointRouteBuilder MapStationHandshakeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/station-handshake");

        group.MapGet("", (StationHandshakeService service) => Results.Ok(service.List()))
            .Produces<IReadOnlyList<VisionStationHandshakeView>>()
            .RequireAuthorization(SecurityPolicies.StationRead);
        group.MapGet("/{stationId}", (string stationId, StationHandshakeService service) => Results.Ok(service.GetSnapshot(stationId)))
            .Produces<VisionStationHandshakeView>()
            .RequireAuthorization(SecurityPolicies.StationRead);

        group.MapPost("/{stationId}/trigger", (string stationId, StationHandshakeTriggerRequest request, StationHandshakeService service) =>
            Results.Ok(service.Trigger(stationId, new VisionStationCycleTicket(
                request.CycleId, request.RecipeVersion, request.CameraSerialNumber,
                request.ExpectedFrameId, request.PartId, request.TriggeredAt))))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/frame-acquired", (string stationId, StationHandshakeFrameRequest request, StationHandshakeService service) =>
            Results.Ok(service.MarkFrameAcquired(stationId, request.CycleId, request.FrameId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/complete", (string stationId, StationHandshakeCompleteRequest request, StationHandshakeService service) =>
            Results.Ok(service.CompleteInspection(stationId, request.CycleId, request.Result)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/publish", (string stationId, StationHandshakeCycleRequest request, StationHandshakeService service) =>
            Results.Ok(service.MarkResultPublishedToPlc(stationId, request.CycleId, request.ResultId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/ack", (string stationId, StationHandshakeCycleRequest request, StationHandshakeService service) =>
            Results.Ok(service.AcknowledgeResult(stationId, request.CycleId, request.ResultId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/read-result", (string stationId, StationHandshakeCycleRequest request, StationHandshakeService service) =>
            Results.Ok(service.ReadResult(stationId, request.CycleId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationRead);
        group.MapPost("/{stationId}/fail", (string stationId, StationHandshakeFailRequest request, StationHandshakeService service) =>
            Results.Ok(service.FailCycle(stationId, request.CycleId, request.Code ?? StationHandshakeStatusCodes.Exception, request.Message)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/cancel", (string stationId, StationHandshakeCancelRequest request, StationHandshakeService service) =>
            Results.Ok(service.CancelCycle(stationId, request.CycleId, request.Message)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/exception", (string stationId, StationHandshakeCancelRequest request, StationHandshakeService service) =>
            Results.Ok(service.RecordException(stationId, request.CycleId, request.Message)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/recipe", (string stationId, StationHandshakeRecipeRequest request, StationHandshakeService service) =>
            Results.Ok(service.SetRecipe(stationId, request.RecipeVersion)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/disconnect", (string stationId, StationHandshakeDisconnectRequest? request, StationHandshakeService service) =>
            Results.Ok(service.Disconnect(stationId, request?.Reason)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/reconnect", (string stationId, StationHandshakeService service) =>
            Results.Ok(service.Reconnect(stationId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationControl);
        group.MapPost("/{stationId}/resync", (string stationId, StationHandshakeService service) =>
            Results.Ok(service.Resync(stationId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(SecurityPolicies.StationRead);
        group.MapPost("/{stationId}/fault", (string stationId, StationHandshakeFaultRequest request, StationHandshakeService service) =>
            Results.Ok(service.Fault(stationId, request.Code, request.Message)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireEngineer("station.handshake.fault", "production");
        group.MapPost("/{stationId}/reset", (string stationId, StationHandshakeService service) =>
            Results.Ok(service.Reset(stationId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireEngineer("station.handshake.reset", "production");

        return app;
    }
}
