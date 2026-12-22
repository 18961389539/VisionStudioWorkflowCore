namespace VisionStudio.Engine.Device;

/// <summary>Unified vision station handshake state: Trigger+CycleId → Busy/Ack → Inspecting → Done/Result → ResultAck → Ready.</summary>
public enum VisionStationHandshakeState
{
    Ready,
    Busy,
    Inspecting,
    ResultReady,
    AwaitingResultAck,
    Faulted
}

/// <summary>Stable, machine-readable handshake status codes for PLC/robot protocol mapping.</summary>
public static class StationHandshakeStatusCodes
{
    public const string AcceptedTrigger = "ACCEPTED_TRIGGER";
    public const string FrameAccepted = "FRAME_ACCEPTED";
    public const string ResultReady = "RESULT_READY";
    public const string AlreadyCompleted = "ALREADY_COMPLETED";
    public const string AwaitingResultAck = "AWAITING_RESULT_ACK";
    public const string AlreadyPublished = "ALREADY_PUBLISHED";
    public const string Acknowledged = "ACKNOWLEDGED";
    public const string AlreadyAcknowledged = "ALREADY_ACKNOWLEDGED";
    public const string ResultForCycle = "RESULT_FOR_CYCLE";
    public const string PollOk = "POLL_OK";
    public const string Resynced = "RESYNCED";
    public const string ReconnectedResync = "RECONNECTED_RESYNC";
    public const string RecipeSwitched = "RECIPE_SWITCHED";
    public const string ResetAccepted = "RESET";
    public const string DuplicateCycle = "DUPLICATE_CYCLE";
    public const string CycleInProgress = "CYCLE_IN_PROGRESS";
    public const string InvalidTicket = "INVALID_TICKET";
    public const string InvalidCycle = "INVALID_CYCLE";
    public const string InvalidFrame = "INVALID_FRAME";
    public const string InvalidResult = "INVALID_RESULT";
    public const string InvalidRecipe = "INVALID_RECIPE";
    public const string InvalidState = "INVALID_STATE";
    public const string FrameAlreadyAcquired = "FRAME_ALREADY_ACQUIRED";
    public const string FrameMismatch = "FRAME_MISMATCH";
    public const string StaleFrame = "STALE_FRAME";
    public const string DuplicatePlcTrigger = "DUPLICATE_PLC_TRIGGER";
    public const string CycleMismatch = "CYCLE_MISMATCH";
    public const string StaleCycle = "STALE_CYCLE";
    public const string RecipeMismatch = "RECIPE_MISMATCH";
    public const string ResultNotReady = "RESULT_NOT_READY";
    public const string ResultIdMismatch = "RESULT_ID_MISMATCH";
    public const string DuplicateResult = "DUPLICATE_RESULT";
    public const string PublishRequired = "PUBLISH_REQUIRED";
    public const string Disconnected = "DISCONNECTED";
    public const string CameraTimeout = "CAMERA_TIMEOUT";
    public const string CycleTimeout = "CYCLE_TIMEOUT";
    public const string Cancelled = "CANCELLED";
    public const string Exception = "EXCEPTION";
    public const string SoftwareRestart = "SOFTWARE_RESTART";
    public const string ResultWriteTimeout = "RESULT_WRITE_TIMEOUT";
    public const string ResultAckTimeout = "RESULT_ACK_TIMEOUT";
    public const string Faulted = "FAULTED";
}

/// <summary>One PLC trigger bound to a unique CycleId; recipe/camera are captured for the cycle lifetime.</summary>
public sealed record VisionStationCycleTicket(
    string CycleId,
    string RecipeVersion,
    string CameraSerialNumber,
    long? ExpectedFrameId = null,
    string? PartId = null,
    DateTimeOffset? TriggeredAt = null,
    string? PlcTriggerId = null);

/// <summary>PLC请求 → 工站周期 → 相机真实帧 → 视觉运行 → 结果发布 → PLC确认 → 产品条码的完整追溯链。</summary>
public sealed record ProductionCycleTraceLink(
    string? PlcTriggerId,
    string CycleId,
    string? CameraSerialNumber,
    long? HardwareFrameId,
    DateTimeOffset? CaptureTimestamp,
    string RunId,
    string? ResultId,
    DateTimeOffset? AckTimestamp,
    string? ProductSn);

/// <summary>Result payload bound to exactly one cycle; ResultId is the idempotency key across writes/restarts.</summary>
public sealed record VisionStationResult(
    string ResultId,
    string Outcome,
    string? Code = null,
    string? Message = null,
    IReadOnlyDictionary<string, string>? Data = null,
    double? Score = null);

/// <summary>Protocol view exposed to PLC/HMI/robot and persisted in diagnostics.</summary>
public sealed record VisionStationHandshakeView(
    string StationId,
    VisionStationHandshakeState State,
    bool Connected,
    string RecipeVersion,
    VisionStationCycleTicket? CurrentCycle,
    long? AcquiredFrameId,
    VisionStationResult? Result,
    string? FaultCode,
    string? LastStatusCode,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ResultPublishedAt,
    bool Busy,
    bool Ack,
    bool Done,
    bool Ready,
    int RetainedCycleCount,
    int RetainedResultCount,
    DateTimeOffset? LastAckTimestamp = null,
    string? LastAcknowledgedCycleId = null,
    string? LastAcknowledgedResultId = null);

/// <summary>Every transition returns an explicit decision/status code; Result is only returned for the matching CycleId.</summary>
public sealed record VisionStationHandshakeDecision(
    bool Accepted,
    VisionStationHandshakeState State,
    string StatusCode,
    string Message,
    string? CycleId = null,
    VisionStationResult? Result = null,
    VisionStationHandshakeView? View = null);

public sealed record VisionStationHandshakeOptions(
    int HistoryCapacity = 131_072,
    TimeSpan? CameraTimeout = null,
    TimeSpan? CycleTimeout = null,
    TimeSpan? ResultWriteTimeout = null,
    TimeSpan? ResultAckTimeout = null,
    string? InitialRecipeVersion = null);

public sealed record VisionStationHandshakeSnapshot(
    string StationId,
    VisionStationHandshakeState State,
    VisionStationCycleTicket? CurrentCycle,
    long? AcquiredFrameId,
    VisionStationResult? Result,
    string RecipeVersion,
    string? FaultCode,
    string? LastStatusCode,
    DateTimeOffset? TriggeredAt,
    DateTimeOffset? FrameAcquiredAt,
    DateTimeOffset? ResultReadyAt,
    DateTimeOffset? ResultPublishedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string> ProcessedCycles,
    IReadOnlyList<string> PublishedResults,
    IReadOnlyDictionary<string, long>? LastFrameIdByCamera = null,
    IReadOnlyList<string>? ProcessedPlcTriggerIds = null,
    DateTimeOffset? LastAckTimestamp = null,
    string? LastAcknowledgedCycleId = null,
    string? LastAcknowledgedResultId = null);
