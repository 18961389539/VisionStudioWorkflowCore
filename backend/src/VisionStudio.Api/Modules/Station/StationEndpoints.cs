using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Modules.Station;

public static class StationEndpoints
{
    public static IEndpointRouteBuilder MapStationHandshakeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/station-handshake");

        group.MapGet("", (StationApplicationService service) => Results.Ok(service.List()))
            .Produces<IReadOnlyList<VisionStationHandshakeView>>()
            .RequireAuthorization(StationAuthorization.ReadPolicy);
        group.MapGet("/{stationId}", (string stationId, StationApplicationService service) => Results.Ok(service.GetSnapshot(stationId)))
            .Produces<VisionStationHandshakeView>()
            .RequireAuthorization(StationAuthorization.ReadPolicy);

        group.MapPost("/{stationId}/trigger", (string stationId, StationHandshakeTriggerRequest request, StationApplicationService service) =>
            Results.Ok(service.Trigger(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Trigger);
        group.MapPost("/{stationId}/frame-acquired", (string stationId, StationHandshakeFrameRequest request, StationApplicationService service) =>
            Results.Ok(service.MarkFrameAcquired(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.FrameAcquired);
        group.MapPost("/{stationId}/complete", (string stationId, StationHandshakeCompleteRequest request, StationApplicationService service) =>
            Results.Ok(service.CompleteInspection(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Complete);
        group.MapPost("/{stationId}/publish", (string stationId, StationHandshakeCycleRequest request, StationApplicationService service) =>
            Results.Ok(service.MarkResultPublishedToPlc(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Publish);
        group.MapPost("/{stationId}/ack", (string stationId, StationHandshakeCycleRequest request, StationApplicationService service) =>
            Results.Ok(service.AcknowledgeResult(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Ack);
        group.MapPost("/{stationId}/read-result", (string stationId, StationHandshakeCycleRequest request, StationApplicationService service) =>
            Results.Ok(service.ReadResult(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ReadPolicy)
            .WithAudit(StationAudit.ReadResult);
        group.MapPost("/{stationId}/fail", (string stationId, StationHandshakeFailRequest request, StationApplicationService service) =>
            Results.Ok(service.FailCycle(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Fail);
        group.MapPost("/{stationId}/cancel", (string stationId, StationHandshakeCancelRequest request, StationApplicationService service) =>
            Results.Ok(service.CancelCycle(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Cancel);
        group.MapPost("/{stationId}/exception", (string stationId, StationHandshakeCancelRequest request, StationApplicationService service) =>
            Results.Ok(service.RecordException(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Exception);
        group.MapPost("/{stationId}/recipe", (string stationId, StationHandshakeRecipeRequest request, StationApplicationService service) =>
            Results.Ok(service.SetRecipe(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Recipe);
        group.MapPost("/{stationId}/disconnect", (string stationId, StationHandshakeDisconnectRequest? request, StationApplicationService service) =>
            Results.Ok(service.Disconnect(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Disconnect);
        group.MapPost("/{stationId}/reconnect", (string stationId, StationApplicationService service) =>
            Results.Ok(service.Reconnect(stationId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ControlPolicy)
            .WithAudit(StationAudit.Reconnect);
        group.MapPost("/{stationId}/resync", (string stationId, StationApplicationService service) =>
            Results.Ok(service.Resync(stationId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireAuthorization(StationAuthorization.ReadPolicy)
            .WithAudit(StationAudit.Resync);
        group.MapPost("/{stationId}/fault", (string stationId, StationHandshakeFaultRequest request, StationApplicationService service) =>
            Results.Ok(service.Fault(stationId, request)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireEngineer(StationAudit.Fault);
        group.MapPost("/{stationId}/reset", (string stationId, StationApplicationService service) =>
            Results.Ok(service.Reset(stationId)))
            .Produces<VisionStationHandshakeDecision>()
            .RequireEngineer(StationAudit.Reset);

        return app;
    }
}
