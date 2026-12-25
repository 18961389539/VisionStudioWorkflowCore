using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Modules.Station;

public sealed class StationApplicationService(
    StationHandshakeService handshakes,
    StationValidator validator)
{
    public IReadOnlyList<VisionStationHandshakeView> List()
        => handshakes.List();

    public VisionStationHandshakeView GetSnapshot(string stationId)
        => handshakes.GetSnapshot(validator.ValidateStationId(stationId));

    public VisionStationHandshakeDecision Trigger(string stationId, StationHandshakeTriggerRequest request)
        => handshakes.Trigger(validator.ValidateStationId(stationId), new VisionStationCycleTicket(
            request.CycleId, request.RecipeVersion, request.CameraSerialNumber,
            request.ExpectedFrameId, request.PartId, request.TriggeredAt));

    public VisionStationHandshakeDecision MarkFrameAcquired(string stationId, StationHandshakeFrameRequest request)
        => handshakes.MarkFrameAcquired(validator.ValidateStationId(stationId), request.CycleId, request.FrameId);

    public VisionStationHandshakeDecision CompleteInspection(string stationId, StationHandshakeCompleteRequest request)
        => handshakes.CompleteInspection(validator.ValidateStationId(stationId), request.CycleId, request.Result);

    public VisionStationHandshakeDecision MarkResultPublishedToPlc(string stationId, StationHandshakeCycleRequest request)
        => handshakes.MarkResultPublishedToPlc(validator.ValidateStationId(stationId), request.CycleId, request.ResultId);

    public VisionStationHandshakeDecision AcknowledgeResult(string stationId, StationHandshakeCycleRequest request)
        => handshakes.AcknowledgeResult(validator.ValidateStationId(stationId), request.CycleId, request.ResultId);

    public VisionStationHandshakeDecision ReadResult(string stationId, StationHandshakeCycleRequest request)
        => handshakes.ReadResult(validator.ValidateStationId(stationId), request.CycleId);

    public VisionStationHandshakeDecision FailCycle(string stationId, StationHandshakeFailRequest request)
        => handshakes.FailCycle(
            validator.ValidateStationId(stationId),
            request.CycleId,
            request.Code ?? StationHandshakeStatusCodes.Exception,
            request.Message);

    public VisionStationHandshakeDecision CancelCycle(string stationId, StationHandshakeCancelRequest request)
        => handshakes.CancelCycle(validator.ValidateStationId(stationId), request.CycleId, request.Message);

    public VisionStationHandshakeDecision RecordException(string stationId, StationHandshakeCancelRequest request)
        => handshakes.RecordException(validator.ValidateStationId(stationId), request.CycleId, request.Message);

    public VisionStationHandshakeDecision SetRecipe(string stationId, StationHandshakeRecipeRequest request)
        => handshakes.SetRecipe(validator.ValidateStationId(stationId), request.RecipeVersion);

    public VisionStationHandshakeDecision Disconnect(string stationId, StationHandshakeDisconnectRequest? request)
        => handshakes.Disconnect(validator.ValidateStationId(stationId), request?.Reason);

    public VisionStationHandshakeDecision Reconnect(string stationId)
        => handshakes.Reconnect(validator.ValidateStationId(stationId));

    public VisionStationHandshakeDecision Resync(string stationId)
        => handshakes.Resync(validator.ValidateStationId(stationId));

    public VisionStationHandshakeDecision Fault(string stationId, StationHandshakeFaultRequest request)
        => handshakes.Fault(validator.ValidateStationId(stationId), request.Code, request.Message);

    public VisionStationHandshakeDecision Reset(string stationId)
        => handshakes.Reset(validator.ValidateStationId(stationId));
}
