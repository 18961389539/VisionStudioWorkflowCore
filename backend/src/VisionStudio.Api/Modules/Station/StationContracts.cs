using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Modules.Station;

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
