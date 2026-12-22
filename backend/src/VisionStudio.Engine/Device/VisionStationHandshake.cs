namespace VisionStudio.Engine.Device;

/// <summary>
/// Pure, deterministic vision-station handshake state machine. It binds every inspection to a unique CycleId,
/// prevents duplicate production actions, rejects stale cross-cycle result reads, preserves a Done/Result
/// across disconnects and restarts for re-confirmation, applies recipe switches only to future cycles, and
/// returns stable status codes for every timeout/cancel/exception path. Persistence/transport live in hosts.
/// </summary>
public sealed class VisionStationHandshakeSession
{
    private readonly VisionStationHandshakeOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly BoundedHistory _processedCycles;
    private readonly BoundedHistory _publishedResults;
    private readonly BoundedHistory _processedPlcTriggers;
    private readonly Dictionary<string, long> _lastFrameIdByCamera = new(StringComparer.OrdinalIgnoreCase);

    private bool _connected = true;
    private string _recipeVersion;
    private VisionStationCycleTicket? _current;
    private long? _acquiredFrameId;
    private VisionStationResult? _result;
    private string? _faultCode;
    private string _lastStatusCode = StationHandshakeStatusCodes.PollOk;
    private DateTimeOffset? _triggeredAt;
    private DateTimeOffset? _frameAcquiredAt;
    private DateTimeOffset? _resultReadyAt;
    private DateTimeOffset? _resultPublishedAt;
    private DateTimeOffset? _lastAckTimestamp;
    private string? _lastAcknowledgedCycleId;
    private string? _lastAcknowledgedResultId;
    private DateTimeOffset _updatedAt;

    public VisionStationHandshakeSession(
        VisionStationHandshakeOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        string stationId = "default")
    {
        _options = options ?? new VisionStationHandshakeOptions();
        if (_options.HistoryCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "HistoryCapacity must be >= 1.");
        if (_options.CameraTimeout is { } camera && camera <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "CameraTimeout must be positive.");
        if (_options.CycleTimeout is { } cycle && cycle <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "CycleTimeout must be positive.");
        if (_options.ResultWriteTimeout is { } write && write <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ResultWriteTimeout must be positive.");
        if (_options.ResultAckTimeout is { } ack && ack <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ResultAckTimeout must be positive.");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _updatedAt = _clock();
        StationId = NormalizeStationId(stationId);
        _recipeVersion = string.IsNullOrWhiteSpace(_options.InitialRecipeVersion) ? string.Empty : _options.InitialRecipeVersion.Trim();
        if (_recipeVersion.Length > 128) throw new ArgumentException("InitialRecipeVersion must be at most 128 characters.", nameof(options));
        _processedCycles = new BoundedHistory(_options.HistoryCapacity);
        _publishedResults = new BoundedHistory(_options.HistoryCapacity);
        _processedPlcTriggers = new BoundedHistory(_options.HistoryCapacity);
    }

    public string StationId { get; }
    public VisionStationHandshakeState State { get; private set; } = VisionStationHandshakeState.Ready;
    public bool Connected => _connected;
    public string RecipeVersion => _recipeVersion;
    public VisionStationCycleTicket? CurrentCycle => _current;
    public VisionStationResult? Result => Clone(_result);
    public string? FaultCode => _faultCode;

    /// <summary>PLC trigger: accepts a new CycleId only in Ready; repeated/processed CycleIds are never executed again.</summary>
    public VisionStationHandshakeDecision Trigger(VisionStationCycleTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var now = _clock();
        var cycleId = ticket.CycleId?.Trim() ?? string.Empty;
        if (!_connected) return Reject(now, StationHandshakeStatusCodes.Disconnected, "Station communication is disconnected; trigger was not accepted.", cycleId);
        if (!IsToken(cycleId, 128) || !IsToken(ticket.RecipeVersion?.Trim(), 128)
            || !IsToken(ticket.CameraSerialNumber?.Trim(), 128)
            || ticket.ExpectedFrameId is < 0 || ticket.PartId is { Length: > 128 })
            return Reject(now, StationHandshakeStatusCodes.InvalidTicket,
                "Trigger requires CycleId/RecipeVersion/CameraSerialNumber (1..128 chars), optional non-negative ExpectedFrameId and PartId <=128 chars.", cycleId);
        if (_processedCycles.Contains(cycleId))
            return Reject(now, StationHandshakeStatusCodes.DuplicateCycle,
                $"CycleId '{cycleId}' was already accepted; refusing to execute production actions again.", cycleId);
        var plcTriggerId = string.IsNullOrWhiteSpace(ticket.PlcTriggerId) ? null : ticket.PlcTriggerId.Trim();
        if (plcTriggerId is not null && _processedPlcTriggers.Contains(plcTriggerId))
            return Reject(now, StationHandshakeStatusCodes.DuplicatePlcTrigger,
                $"PlcTriggerId '{plcTriggerId}' was already processed; refusing duplicate trigger.", cycleId);
        if (State == VisionStationHandshakeState.Faulted)
            return Reject(now, _faultCode ?? StationHandshakeStatusCodes.Faulted,
                $"Station handshake is faulted ({_faultCode}); operator Reset is required before new triggers.", cycleId);
        if (State != VisionStationHandshakeState.Ready)
            return Reject(now, StationHandshakeStatusCodes.CycleInProgress,
                $"Cycle '{_current?.CycleId}' is still active in state {State}; acknowledge or close it before a new trigger.", cycleId);
        var recipe = ticket.RecipeVersion!.Trim();
        if (_recipeVersion.Length == 0) _recipeVersion = recipe;
        else if (!string.Equals(_recipeVersion, recipe, StringComparison.Ordinal))
            return Reject(now, StationHandshakeStatusCodes.RecipeMismatch,
                $"Trigger recipe '{recipe}' does not match the configured production recipe '{_recipeVersion}'.", cycleId);

        _processedCycles.TryAdd(cycleId);
        if (plcTriggerId is not null) _processedPlcTriggers.TryAdd(plcTriggerId);
        var normalized = ticket with
        {
            CycleId = cycleId,
            RecipeVersion = recipe,
            CameraSerialNumber = ticket.CameraSerialNumber!.Trim(),
            PartId = string.IsNullOrWhiteSpace(ticket.PartId) ? null : ticket.PartId.Trim(),
            TriggeredAt = ticket.TriggeredAt ?? now,
            PlcTriggerId = plcTriggerId
        };
        _current = normalized;
        _acquiredFrameId = null;
        _result = null;
        _faultCode = null;
        _triggeredAt = now;
        _frameAcquiredAt = null;
        _resultReadyAt = null;
        _resultPublishedAt = null;
        State = VisionStationHandshakeState.Busy;
        return Accept(now, StationHandshakeStatusCodes.AcceptedTrigger,
            $"Cycle '{cycleId}' accepted for recipe '{recipe}' on camera '{normalized.CameraSerialNumber}'; Busy+Ack asserted.", cycleId);
    }

    /// <summary>Binds the acquired frame number to the active CycleId; mismatched frames are rejected without leaving Busy.</summary>
    public VisionStationHandshakeDecision MarkFrameAcquired(string cycleId, long frameId)
    {
        var now = _clock();
        var normalized = cycleId?.Trim() ?? string.Empty;
        if (!_connected) return Reject(now, StationHandshakeStatusCodes.Disconnected, "Station communication is disconnected.", normalized);
        if (!IsToken(normalized, 128)) return Reject(now, StationHandshakeStatusCodes.InvalidCycle, "CycleId is required.", normalized);
        if (frameId < 0) return Reject(now, StationHandshakeStatusCodes.InvalidFrame, "FrameId must be non-negative.", normalized);
        if (!MatchesCurrent(normalized, out var mismatch)) return Reject(now, mismatch, MismatchMessage(mismatch, normalized), normalized);
        if (State == VisionStationHandshakeState.Inspecting)
            return Reject(now, StationHandshakeStatusCodes.FrameAlreadyAcquired, $"Cycle '{normalized}' already acquired frame {_acquiredFrameId}; duplicate acquisition ignored.", normalized);
        if (State != VisionStationHandshakeState.Busy)
            return Reject(now, StationHandshakeStatusCodes.InvalidState, $"Frame acquisition is only valid while Busy; state={State}.", normalized);
        if (_current!.ExpectedFrameId is { } expected && expected != frameId)
            return Reject(now, StationHandshakeStatusCodes.FrameMismatch, $"Acquired frame {frameId} does not match expected frame {expected}.", normalized);
        if (_lastFrameIdByCamera.TryGetValue(_current.CameraSerialNumber, out var lastFrameId) && frameId <= lastFrameId)
            return Reject(now, StationHandshakeStatusCodes.StaleFrame,
                $"Stale frame {frameId} <= last accepted frame {lastFrameId} for camera '{_current.CameraSerialNumber}'; old frames cannot enter a new cycle.", normalized);

        _lastFrameIdByCamera[_current.CameraSerialNumber] = frameId;
        _acquiredFrameId = frameId;
        _frameAcquiredAt = now;
        State = VisionStationHandshakeState.Inspecting;
        return Accept(now, StationHandshakeStatusCodes.FrameAccepted,
            $"Frame {frameId} bound to cycle '{normalized}'.", normalized);
    }

    /// <summary>Publishes Done+Result for the active CycleId. Repeated completion of the same result is idempotent.</summary>
    public VisionStationHandshakeDecision CompleteInspection(string cycleId, VisionStationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var now = _clock();
        var normalized = cycleId?.Trim() ?? string.Empty;
        if (!_connected) return Reject(now, StationHandshakeStatusCodes.Disconnected, "Station communication is disconnected; result was not recorded.", normalized);
        if (!IsToken(normalized, 128)) return Reject(now, StationHandshakeStatusCodes.InvalidCycle, "CycleId is required.", normalized);
        if (!MatchesCurrent(normalized, out var mismatch)) return Reject(now, mismatch, MismatchMessage(mismatch, normalized), normalized);
        var requestedResultId = result.ResultId?.Trim() ?? string.Empty;
        if (State is VisionStationHandshakeState.ResultReady or VisionStationHandshakeState.AwaitingResultAck)
        {
            if (_result is not null && string.Equals(_result.ResultId, requestedResultId, StringComparison.Ordinal))
                return Accept(now, StationHandshakeStatusCodes.AlreadyCompleted, $"Cycle '{normalized}' already has result '{_result.ResultId}'.", normalized);
            return Reject(now, StationHandshakeStatusCodes.DuplicateResult, $"Cycle '{normalized}' already has result '{_result?.ResultId}'; refusing another result.", normalized);
        }
        if (State != VisionStationHandshakeState.Inspecting)
            return Reject(now, StationHandshakeStatusCodes.InvalidState, $"Result can only be completed while Inspecting; state={State}.", normalized);
        var invalid = ValidateResult(result);
        if (invalid is not null) return Reject(now, StationHandshakeStatusCodes.InvalidResult, invalid, normalized);
        if (_publishedResults.Contains(requestedResultId))
            return Reject(now, StationHandshakeStatusCodes.DuplicateResult, $"ResultId '{requestedResultId}' was already used; refusing duplicate output.", normalized);

        _publishedResults.TryAdd(requestedResultId);
        _result = Normalize(result);
        _resultReadyAt = now;
        _resultPublishedAt = null;
        State = VisionStationHandshakeState.ResultReady;
        return Accept(now, StationHandshakeStatusCodes.ResultReady, $"Done+Result '{_result.ResultId}' ready for cycle '{normalized}'.", normalized);
    }

    /// <summary>Records camera timeout / cancellation / exception as an explicit ERROR result bound to the active cycle.</summary>
    public VisionStationHandshakeDecision FailCycle(string cycleId, string code, string? message = null)
    {
        var now = _clock();
        var normalized = cycleId?.Trim() ?? string.Empty;
        if (!_connected) return Reject(now, StationHandshakeStatusCodes.Disconnected, "Station communication is disconnected; failure was not recorded.", normalized);
        if (!IsToken(normalized, 128)) return Reject(now, StationHandshakeStatusCodes.InvalidCycle, "CycleId is required.", normalized);
        if (!MatchesCurrent(normalized, out var mismatch)) return Reject(now, mismatch, MismatchMessage(mismatch, normalized), normalized);
        if (State is not (VisionStationHandshakeState.Busy or VisionStationHandshakeState.Inspecting))
            return Reject(now, StationHandshakeStatusCodes.InvalidState, $"Failure can only be recorded in Busy/Inspecting; state={State}.", normalized);
        var normalizedCode = NormalizeCode(code, StationHandshakeStatusCodes.Exception);
        return FailInternal(now, normalizedCode, message ?? $"Cycle '{normalized}' failed with {normalizedCode}.");
    }

    public VisionStationHandshakeDecision RecordCameraTimeout(string cycleId, string? message = null)
        => FailCycle(cycleId, StationHandshakeStatusCodes.CameraTimeout, message ?? "Camera acquisition timed out.");

    public VisionStationHandshakeDecision CancelCycle(string cycleId, string? message = null)
        => FailCycle(cycleId, StationHandshakeStatusCodes.Cancelled, message ?? "Cycle was cancelled.");

    public VisionStationHandshakeDecision RecordException(string cycleId, string? message = null)
        => FailCycle(cycleId, StationHandshakeStatusCodes.Exception, message ?? "Vision workflow raised an exception.");

    /// <summary>Marks the Done result as written to PLC (AwaitingResultAck). Retrying after a lost ACK is idempotent.</summary>
    public VisionStationHandshakeDecision MarkResultPublishedToPlc(string cycleId, string? resultId = null)
    {
        var now = _clock();
        var normalized = cycleId?.Trim() ?? string.Empty;
        if (!_connected) return Reject(now, StationHandshakeStatusCodes.Disconnected, "Station communication is disconnected; publication not confirmed.", normalized);
        if (!IsToken(normalized, 128)) return Reject(now, StationHandshakeStatusCodes.InvalidCycle, "CycleId is required.", normalized);
        if (!MatchesCurrent(normalized, out var mismatch)) return Reject(now, mismatch, MismatchMessage(mismatch, normalized), normalized);
        if (!MatchesResultId(resultId, out var resultMismatch))
            return Reject(now, resultMismatch, $"Published ResultId '{resultId}' does not match pending result '{_result?.ResultId}'.", normalized);
        if (State == VisionStationHandshakeState.AwaitingResultAck)
            return Accept(now, StationHandshakeStatusCodes.AlreadyPublished,
                $"Result '{_result?.ResultId}' for cycle '{normalized}' was already published; Done/Result kept for re-confirmation.", normalized);
        if (State != VisionStationHandshakeState.ResultReady)
            return Reject(now, StationHandshakeStatusCodes.InvalidState, $"Result publication requires ResultReady; state={State}.", normalized);
        _resultPublishedAt = now;
        State = VisionStationHandshakeState.AwaitingResultAck;
        return Accept(now, StationHandshakeStatusCodes.AwaitingResultAck,
            $"Result '{_result?.ResultId}' marked published; awaiting PLC ResultAck for cycle '{normalized}'.", normalized);
    }

    /// <summary>PLC ResultAck: requires AwaitingResultAck and matching CycleId (and ResultId when provided).</summary>
    public VisionStationHandshakeDecision AcknowledgeResult(string cycleId, string? resultId = null)
    {
        var now = _clock();
        var normalized = cycleId?.Trim() ?? string.Empty;
        if (!_connected) return Reject(now, StationHandshakeStatusCodes.Disconnected, "Station communication is disconnected; ACK not processed.", normalized);
        if (!IsToken(normalized, 128)) return Reject(now, StationHandshakeStatusCodes.InvalidCycle, "CycleId is required.", normalized);
        if (_current is null)
        {
            if (_processedCycles.Contains(normalized))
                return Accept(now, StationHandshakeStatusCodes.AlreadyAcknowledged,
                    $"Cycle '{normalized}' was already acknowledged and closed; duplicate ACK is idempotent.", normalized);
            return Reject(now, StationHandshakeStatusCodes.CycleMismatch, $"No active cycle matches ACK CycleId '{normalized}'.", normalized);
        }
        if (!MatchesCurrent(normalized, out var mismatch)) return Reject(now, mismatch, MismatchMessage(mismatch, normalized), normalized);
        if (State == VisionStationHandshakeState.ResultReady)
            return Reject(now, StationHandshakeStatusCodes.PublishRequired, $"Result '{_result?.ResultId}' must be published before ACK.", normalized);
        if (State != VisionStationHandshakeState.AwaitingResultAck)
            return Reject(now, StationHandshakeStatusCodes.InvalidState, $"ACK is only valid while awaiting ResultAck; state={State}.", normalized);
        if (!MatchesResultId(resultId, out var resultMismatch))
            return Reject(now, resultMismatch, $"ACK ResultId '{resultId}' does not match pending result '{_result?.ResultId}'.", normalized);

        var acknowledgedResult = _result;
        var closedCycle = normalized;
        _lastAckTimestamp = now;
        _lastAcknowledgedCycleId = closedCycle;
        _lastAcknowledgedResultId = acknowledgedResult?.ResultId;
        _current = null;
        _result = null;
        _acquiredFrameId = null;
        _triggeredAt = null;
        _frameAcquiredAt = null;
        _resultReadyAt = null;
        _resultPublishedAt = null;
        _faultCode = null;
        State = VisionStationHandshakeState.Ready;
        return Accept(now, StationHandshakeStatusCodes.Acknowledged,
            $"Cycle '{closedCycle}' result '{acknowledgedResult?.ResultId}' acknowledged; Ready for next trigger.", closedCycle) with { Result = Clone(acknowledgedResult) };
    }

    /// <summary>Robot/consumer read: only the current cycle's ready result is returned; any other CycleId gets no result.</summary>
    public VisionStationHandshakeDecision ReadResult(string cycleId)
    {
        var now = _clock();
        var normalized = cycleId?.Trim() ?? string.Empty;
        if (!_connected) return Reject(now, StationHandshakeStatusCodes.Disconnected, "Station communication is disconnected; result read rejected.", normalized);
        if (!IsToken(normalized, 128)) return Reject(now, StationHandshakeStatusCodes.InvalidCycle, "CycleId is required.", normalized);
        if (State is not (VisionStationHandshakeState.ResultReady or VisionStationHandshakeState.AwaitingResultAck) || _result is null || _current is null)
        {
            var code = _processedCycles.Contains(normalized) && _current?.CycleId != normalized
                ? StationHandshakeStatusCodes.StaleCycle : StationHandshakeStatusCodes.ResultNotReady;
            return Reject(now, code, $"No ready result for cycle '{normalized}'; state={State}.", normalized);
        }
        if (!string.Equals(_current.CycleId, normalized, StringComparison.Ordinal))
            return Reject(now, _processedCycles.Contains(normalized) ? StationHandshakeStatusCodes.StaleCycle : StationHandshakeStatusCodes.CycleMismatch,
                $"Requested cycle '{normalized}' does not match active cycle '{_current.CycleId}'; current result is never returned for another cycle.", normalized);

        return Accept(now, StationHandshakeStatusCodes.ResultForCycle,
            $"Result '{_result.ResultId}' belongs to cycle '{normalized}'.", normalized) with { Result = Clone(_result) };
    }

    /// <summary>Poll timeouts: Busy→CAMERA_TIMEOUT error result, Inspecting→CYCLE_TIMEOUT error result, publish/ack→Faulted.</summary>
    public VisionStationHandshakeDecision Poll(DateTimeOffset? at = null)
    {
        var now = at ?? _clock();
        if (!_connected) return Reject(now, StationHandshakeStatusCodes.Disconnected, "Station communication is disconnected.", _current?.CycleId);
        if (State == VisionStationHandshakeState.Busy && _options.CameraTimeout is { } cameraTimeout
            && _triggeredAt is { } triggeredAt && now - triggeredAt > cameraTimeout)
            return FailInternal(now, StationHandshakeStatusCodes.CameraTimeout,
                $"Camera acquisition for cycle '{_current?.CycleId}' exceeded {cameraTimeout}; ERROR result published for ACK.", accepted: false);
        if (State == VisionStationHandshakeState.Inspecting && _options.CycleTimeout is { } cycleTimeout
            && _triggeredAt is { } inspectStartedAt && now - inspectStartedAt > cycleTimeout)
            return FailInternal(now, StationHandshakeStatusCodes.CycleTimeout,
                $"Inspection for cycle '{_current?.CycleId}' exceeded {cycleTimeout}; ERROR result published for ACK.", accepted: false);
        if (State == VisionStationHandshakeState.ResultReady && _options.ResultWriteTimeout is { } writeTimeout
            && _resultReadyAt is { } readyAt && now - readyAt > writeTimeout)
            return Fault(now, StationHandshakeStatusCodes.ResultWriteTimeout,
                $"Result '{_result?.ResultId}' was not published to PLC within {writeTimeout}.");
        if (State == VisionStationHandshakeState.AwaitingResultAck && _options.ResultAckTimeout is { } ackTimeout
            && _resultPublishedAt is { } publishedAt && now - publishedAt > ackTimeout)
            return Fault(now, StationHandshakeStatusCodes.ResultAckTimeout,
                $"PLC did not ACK result '{_result?.ResultId}' for cycle '{_current?.CycleId}' within {ackTimeout}.");
        return Accept(now, StationHandshakeStatusCodes.PollOk, $"state={State}.", _current?.CycleId);
    }

    /// <summary>
    /// Switches the recipe for future cycles. An active cycle keeps its captured RecipeVersion so an in-flight
    /// part finishes with the recipe it started with; later triggers with the old recipe are rejected.
    /// </summary>
    public VisionStationHandshakeDecision SetRecipe(string recipeVersion)
    {
        var now = _clock();
        var normalized = recipeVersion?.Trim() ?? string.Empty;
        if (!IsToken(normalized, 128))
            return Reject(now, StationHandshakeStatusCodes.InvalidRecipe, "RecipeVersion must be 1..128 non-control characters.", _current?.CycleId);
        _recipeVersion = normalized;
        var detail = _current is null
            ? $"Configured recipe set to '{normalized}'."
            : $"Configured recipe set to '{normalized}' for future cycles; active cycle '{_current.CycleId}' keeps recipe '{_current.RecipeVersion}'.";
        return Accept(now, StationHandshakeStatusCodes.RecipeSwitched, detail, _current?.CycleId);
    }

    /// <summary>Marks the link disconnected without discarding the active cycle or pending Done/Result.</summary>
    public VisionStationHandshakeDecision Disconnect(string? reason = null)
    {
        var now = _clock();
        _connected = false;
        return Reject(now, StationHandshakeStatusCodes.Disconnected,
            string.IsNullOrWhiteSpace(reason) ? "PLC/robot communication disconnected; handshake state is preserved for resync." : reason, _current?.CycleId);
    }

    /// <summary>Reconnect and resync in one step: asserts the link and returns the exact state/Done/Result to re-confirm.</summary>
    public VisionStationHandshakeDecision Reconnect()
    {
        var now = _clock();
        _connected = true;
        var pending = _result is null ? string.Empty : $" pending Result '{_result.ResultId}' for cycle '{_current?.CycleId}' ({State})";
        return Accept(now, StationHandshakeStatusCodes.ReconnectedResync,
            $"Link reconnected; resync state={State}{pending}.", _current?.CycleId);
    }

    /// <summary>Reads the current handshake snapshot for state re-confirmation after a PLC/robot restart.</summary>
    public VisionStationHandshakeDecision Resync()
    {
        var now = _clock();
        if (!_connected) return Reject(now, StationHandshakeStatusCodes.Disconnected, "Station communication is disconnected; reconnect before resync.", _current?.CycleId);
        var pending = _result is null ? string.Empty : $" pending Result '{_result.ResultId}' for cycle '{_current?.CycleId}' ({State})";
        return Accept(now, StationHandshakeStatusCodes.Resynced, $"state={State}{pending}.", _current?.CycleId);
    }

    /// <summary>Explicit fault (e.g. persistence failure or PLC error); requires operator Reset after intervention.</summary>
    public VisionStationHandshakeDecision Fault(string code, string message)
        => Fault(_clock(), NormalizeCode(code, StationHandshakeStatusCodes.Faulted), string.IsNullOrWhiteSpace(message) ? "Station handshake faulted." : message);

    /// <summary>Clears a Faulted session after operator intervention; processed CycleIds/ResultIds stay deduplicated.</summary>
    public VisionStationHandshakeDecision Reset()
    {
        var now = _clock();
        if (State != VisionStationHandshakeState.Faulted)
            return Reject(now, StationHandshakeStatusCodes.InvalidState, $"Reset is only valid from Faulted; state={State}.", _current?.CycleId);
        _current = null;
        _result = null;
        _acquiredFrameId = null;
        _faultCode = null;
        _triggeredAt = null;
        _frameAcquiredAt = null;
        _resultReadyAt = null;
        _resultPublishedAt = null;
        State = VisionStationHandshakeState.Ready;
        return Accept(now, StationHandshakeStatusCodes.ResetAccepted, "Fault cleared by operator; Ready for next trigger.", null);
    }

    /// <summary>Current protocol view (state, derived Busy/Ack/Done/Ready signals, pending result/cycle).</summary>
    public VisionStationHandshakeView Snapshot() => CreateView();

    /// <summary>Serializable snapshot for software-restart recovery and diagnostics.</summary>
    public VisionStationHandshakeSnapshot Export() => new(
        StationId, State, _current, _acquiredFrameId, Clone(_result), _recipeVersion, _faultCode, _lastStatusCode,
        _triggeredAt, _frameAcquiredAt, _resultReadyAt, _resultPublishedAt, _updatedAt,
        _processedCycles.Snapshot(), _publishedResults.Snapshot(),
        new Dictionary<string, long>(_lastFrameIdByCamera, StringComparer.OrdinalIgnoreCase),
        _processedPlcTriggers.Snapshot(),
        _lastAckTimestamp,
        _lastAcknowledgedCycleId,
        _lastAcknowledgedResultId);

    /// <summary>
    /// Restores a snapshot after a host restart. The restored session starts disconnected so the PLC/robot must
    /// reconnect/resync. Busy/Inspecting cycles are closed with an explicit SOFTWARE_RESTART ERROR result so the
    /// same CycleId is never re-executed; AwaitingResultAck keeps its pending Done/Result for re-confirmation.
    /// </summary>
    public static VisionStationHandshakeSession Restore(
        VisionStationHandshakeSnapshot snapshot,
        VisionStationHandshakeOptions? options = null,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var session = new VisionStationHandshakeSession(options, clock, snapshot.StationId);
        var now = (clock ?? (() => DateTimeOffset.UtcNow))();
        if (!IsToken(snapshot.StationId?.Trim(), 128))
            throw new ArgumentException("Snapshot StationId is required.", nameof(snapshot));
        if (snapshot.ProcessedCycles is null || snapshot.PublishedResults is null)
            throw new ArgumentException("Snapshot history lists are required.", nameof(snapshot));
        if (snapshot.State is VisionStationHandshakeState.ResultReady or VisionStationHandshakeState.AwaitingResultAck
            && (snapshot.CurrentCycle is null || snapshot.Result is null))
            throw new ArgumentException("Snapshot with a pending result is missing its cycle or result.", nameof(snapshot));
        if (snapshot.State is VisionStationHandshakeState.Busy or VisionStationHandshakeState.Inspecting && snapshot.CurrentCycle is null)
            throw new ArgumentException("Snapshot with an active cycle is missing CurrentCycle.", nameof(snapshot));
        if (snapshot.State is VisionStationHandshakeState.Busy or VisionStationHandshakeState.Inspecting
            && !string.Equals(snapshot.CurrentCycle!.CycleId, snapshot.ProcessedCycles.LastOrDefault(), StringComparison.Ordinal)
            && snapshot.ProcessedCycles.Count > 0)
            throw new ArgumentException("Snapshot active cycle is not present in ProcessedCycles.", nameof(snapshot));

        session._connected = false;
        session._recipeVersion = snapshot.RecipeVersion?.Trim() ?? string.Empty;
        session._processedCycles.Seed(snapshot.ProcessedCycles);
        session._publishedResults.Seed(snapshot.PublishedResults);
        if (snapshot.ProcessedPlcTriggerIds is not null)
            session._processedPlcTriggers.Seed(snapshot.ProcessedPlcTriggerIds);
        if (snapshot.LastFrameIdByCamera is not null)
        {
            foreach (var pair in snapshot.LastFrameIdByCamera)
                session._lastFrameIdByCamera[pair.Key] = pair.Value;
        }
        session._lastAckTimestamp = snapshot.LastAckTimestamp;
        session._lastAcknowledgedCycleId = snapshot.LastAcknowledgedCycleId;
        session._lastAcknowledgedResultId = snapshot.LastAcknowledgedResultId;
        session._current = snapshot.CurrentCycle is null ? null : NormalizeTicket(snapshot.CurrentCycle);
        session._acquiredFrameId = snapshot.AcquiredFrameId;
        session._result = Clone(snapshot.Result);
        session._faultCode = snapshot.FaultCode;
        session._lastStatusCode = snapshot.LastStatusCode ?? StationHandshakeStatusCodes.PollOk;
        session._triggeredAt = snapshot.TriggeredAt;
        session._frameAcquiredAt = snapshot.FrameAcquiredAt;
        session._resultReadyAt = snapshot.ResultReadyAt;
        session._resultPublishedAt = snapshot.ResultPublishedAt;
        session._updatedAt = snapshot.UpdatedAt;
        session.State = snapshot.State;

        if (snapshot.State is VisionStationHandshakeState.Busy or VisionStationHandshakeState.Inspecting)
        {
            var cycle = session._current!;
            var code = StationHandshakeStatusCodes.SoftwareRestart;
            var result = new VisionStationResult($"{cycle.CycleId}:ERROR:{code}", "ERROR", code,
                $"Vision software restarted while cycle '{cycle.CycleId}' was {snapshot.State}; cycle closed as ERROR for safe ACK.");
            var resultId = result.ResultId;
            var suffix = 2;
            while (!session._publishedResults.TryAdd(resultId)) resultId = $"{result.ResultId}:{suffix++}";
            session._result = result with { ResultId = resultId };
            session._resultReadyAt = now;
            session._resultPublishedAt = null;
            session._resultReadyAt ??= now;
            session.State = VisionStationHandshakeState.ResultReady;
            session._faultCode = null;
            session._lastStatusCode = code;
            session._updatedAt = now;
        }
        else if (snapshot.State is VisionStationHandshakeState.ResultReady or VisionStationHandshakeState.AwaitingResultAck)
        {
            session._resultPublishedAt = snapshot.State == VisionStationHandshakeState.AwaitingResultAck
                ? snapshot.ResultPublishedAt ?? snapshot.ResultReadyAt ?? now : snapshot.ResultPublishedAt;
        }
        else if (snapshot.State == VisionStationHandshakeState.Ready)
        {
            session._current = null;
            session._result = null;
            session._acquiredFrameId = null;
        }
        return session;
    }

    private VisionStationHandshakeDecision FailInternal(DateTimeOffset now, string code, string message, bool accepted = true)
    {
        if (_current is null)
            return Reject(now, StationHandshakeStatusCodes.InvalidState, "No active cycle to record a failure result.", null);
        var cycle = _current.CycleId;
        var resultId = $"{cycle}:ERROR:{code}";
        var suffix = 2;
        while (!_publishedResults.TryAdd(resultId)) resultId = $"{cycle}:ERROR:{code}:{suffix++}";
        _result = new VisionStationResult(resultId, "ERROR", code, message);
        _resultReadyAt = now;
        _resultPublishedAt = null;
        _faultCode = null;
        State = VisionStationHandshakeState.ResultReady;
        var decision = new VisionStationHandshakeDecision(accepted, State, code, message, cycle, null, null);
        return Finish(now, decision);
    }

    private VisionStationHandshakeDecision Fault(DateTimeOffset now, string code, string message)
    {
        _faultCode = code;
        State = VisionStationHandshakeState.Faulted;
        return Reject(now, code, message, _current?.CycleId);
    }

    private bool MatchesCurrent(string cycleId, out string code)
    {
        if (_current is not null && string.Equals(_current.CycleId, cycleId, StringComparison.Ordinal))
        {
            code = string.Empty;
            return true;
        }
        code = _processedCycles.Contains(cycleId) ? StationHandshakeStatusCodes.StaleCycle : StationHandshakeStatusCodes.CycleMismatch;
        return false;
    }

    private bool MatchesResultId(string? resultId, out string code)
    {
        code = string.Empty;
        if (string.IsNullOrWhiteSpace(resultId)) return true;
        if (_result is not null && string.Equals(_result.ResultId, resultId.Trim(), StringComparison.Ordinal)) return true;
        code = StationHandshakeStatusCodes.ResultIdMismatch;
        return false;
    }

    private static string MismatchMessage(string code, string cycleId)
        => code == StationHandshakeStatusCodes.StaleCycle
            ? $"CycleId '{cycleId}' is an older processed cycle; stale cycle cannot affect or read the active cycle."
            : $"CycleId '{cycleId}' does not match the active cycle.";

    private VisionStationHandshakeDecision Accept(DateTimeOffset now, string code, string message, string? cycleId)
        => Finish(now, new VisionStationHandshakeDecision(true, State, code, message, cycleId, null, null));

    private VisionStationHandshakeDecision Reject(DateTimeOffset now, string code, string message, string? cycleId)
        => Finish(now, new VisionStationHandshakeDecision(false, State, code, message, cycleId, null, null));

    private VisionStationHandshakeDecision Finish(DateTimeOffset now, VisionStationHandshakeDecision decision)
    {
        _updatedAt = now;
        _lastStatusCode = decision.StatusCode;
        return decision with { View = CreateView() };
    }

    private VisionStationHandshakeView CreateView() => new(
        StationId, State, _connected, _recipeVersion, _current, _acquiredFrameId, Clone(_result), _faultCode, _lastStatusCode,
        _updatedAt, _resultPublishedAt,
        Busy: State is VisionStationHandshakeState.Busy or VisionStationHandshakeState.Inspecting,
        Ack: State is VisionStationHandshakeState.Busy or VisionStationHandshakeState.Inspecting,
        Done: State is VisionStationHandshakeState.ResultReady or VisionStationHandshakeState.AwaitingResultAck,
        Ready: _connected && State == VisionStationHandshakeState.Ready,
        RetainedCycleCount: _processedCycles.Count,
        RetainedResultCount: _publishedResults.Count,
        LastAckTimestamp: _lastAckTimestamp,
        LastAcknowledgedCycleId: _lastAcknowledgedCycleId,
        LastAcknowledgedResultId: _lastAcknowledgedResultId);

    private static VisionStationCycleTicket NormalizeTicket(VisionStationCycleTicket ticket) => ticket with
    {
        CycleId = ticket.CycleId.Trim(),
        RecipeVersion = ticket.RecipeVersion.Trim(),
        CameraSerialNumber = ticket.CameraSerialNumber.Trim(),
        PartId = string.IsNullOrWhiteSpace(ticket.PartId) ? null : ticket.PartId.Trim()
    };

    private static VisionStationResult Normalize(VisionStationResult result) => new(
        result.ResultId.Trim(), result.Outcome.Trim().ToUpperInvariant(),
        string.IsNullOrWhiteSpace(result.Code) ? null : NormalizeCode(result.Code, StationHandshakeStatusCodes.Exception),
        string.IsNullOrWhiteSpace(result.Message) ? null : result.Message.Trim(),
        result.Data is null ? null : new Dictionary<string, string>(result.Data, StringComparer.Ordinal),
        result.Score);

    private static VisionStationResult? Clone(VisionStationResult? result) => result is null ? null : Normalize(result);

    private static string? ValidateResult(VisionStationResult result)
    {
        if (!IsToken(result.ResultId?.Trim(), 256)) return "ResultId must be 1..256 non-control characters.";
        if (!IsToken(result.Outcome?.Trim(), 32)) return "Outcome must be 1..32 non-control characters.";
        if (result.Code is { Length: > 64 }) return "Result Code must be at most 64 characters.";
        if (result.Message is { Length: > 1024 }) return "Result Message must be at most 1024 characters.";
        if (result.Score is { } score && !double.IsFinite(score)) return "Result Score must be finite.";
        if (result.Data is not null)
        {
            if (result.Data.Count > 256) return "Result Data supports at most 256 entries.";
            foreach (var pair in result.Data)
                if (!IsToken(pair.Key, 128) || pair.Value is null || pair.Value.Length > 1024)
                    return "Result Data keys must be 1..128 chars and values <=1024 chars.";
        }
        return null;
    }

    private static string NormalizeCode(string? code, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(code) ? fallback : code.Trim().ToUpperInvariant();
        var filtered = new string(value.Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray());
        if (filtered.Length == 0) filtered = fallback;
        return filtered.Length <= 64 ? filtered : filtered[..64];
    }

    private static bool IsToken(string? value, int maxLength)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);

    private static string NormalizeStationId(string? stationId)
    {
        var value = string.IsNullOrWhiteSpace(stationId) ? "default" : stationId.Trim();
        if (!IsToken(value, 128)) throw new ArgumentException("stationId must be 1..128 non-control characters.", nameof(stationId));
        return value;
    }

    private sealed class BoundedHistory
    {
        private readonly int _capacity;
        private readonly HashSet<string> _set = new(StringComparer.Ordinal);
        private readonly Queue<string> _order;

        public BoundedHistory(int capacity)
        {
            _capacity = Math.Max(1, capacity);
            _order = new Queue<string>(Math.Min(_capacity, 1024));
        }

        public int Count => _set.Count;
        public bool Contains(string value) => _set.Contains(value);

        public bool TryAdd(string value)
        {
            if (!_set.Add(value)) return false;
            _order.Enqueue(value);
            while (_set.Count > _capacity) _set.Remove(_order.Dequeue());
            return true;
        }

        public void Seed(IEnumerable<string> values)
        {
            foreach (var value in values)
                if (!string.IsNullOrWhiteSpace(value)) TryAdd(value);
        }

        public IReadOnlyList<string> Snapshot() => _order.ToArray();
    }
}
