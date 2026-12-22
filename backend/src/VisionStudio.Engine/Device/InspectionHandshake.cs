namespace VisionStudio.Engine.Device;

/// <summary>PLC 握手状态（对应 Trigger→Busy→采集→Inspecting→ResultReady→写入PLC→AwaitingAck→Ack→Ready 时序）。</summary>
public enum PlcHandshakeState
{
    Ready,
    Busy,
    Inspecting,
    ResultReady,
    AwaitingAck,
    Faulted
}

/// <summary>单次检测的关联票据：把一次检测和触发/工件/帧/配方/相机/结果显式绑定。</summary>
public sealed record InspectionTicket(
    string PartId,
    long FrameId,
    string RecipeVersion,
    string CameraSerialNumber,
    long TriggerId,
    DateTimeOffset Timestamp,
    string? ResultId = null);

/// <summary>握手决策：是否接受、当前状态、稳定原因码与可读消息。</summary>
public sealed record HandshakeDecision(bool Accepted, PlcHandshakeState State, string ReasonCode, string Message);

/// <summary>握手会话配置：有限容量去重缓存 + 可选的写入/ACK 超时。</summary>
public sealed record PlcHandshakeOptions(
    int HistoryCapacity = 4096,
    TimeSpan? PlcWriteTimeout = null,
    TimeSpan? AckTimeout = null);

/// <summary>
/// 可持久化的握手快照，用于断电/重启后的恢复。恢复 AwaitingAck 状态时保留 Current/PendingResultId，
/// 强制下一次交互必须携带匹配的 ResultId 完成 ACK，避免把上一件结果当成本件、或提前清除未确认结果。
/// </summary>
public sealed record PlcHandshakeSnapshot(
    string StationId,
    PlcHandshakeState State,
    InspectionTicket? Current,
    string? PendingResultId,
    DateTimeOffset? ResultReadyAt,
    DateTimeOffset? AwaitingAckAt,
    IReadOnlyList<string> ProcessedInspections,
    IReadOnlyList<string> PublishedResults);

/// <summary>
/// 标准化 PLC 握手会话：把每次检测绑定到 TriggerId/PartId/FrameId/RecipeVersion/CameraSerialNumber/ResultId/Timestamp，
/// 并显式防止以下现场事故：
/// - 重复检测：同一 (PartId, FrameId, TriggerId) 二次触发被拒（有限容量历史去重，容量可配置）；
/// - 重复输出：同一 ResultId 二次发布被拒（有限容量历史去重）；
/// - 错位剔除：采集帧号/工件与当前票据不一致被拒；
/// - 上一件结果被下一件使用：上一件未 ACK（Ready 未回落）前不接受新触发；
/// - 结果被提前清除：ACK 只允许在结果已写入 PLC（AwaitingAck）后进行；
/// - ACK 串号：ACK 必须携带与 PendingResultId 一致的 ResultId，否则拒绝并保留结果；
/// - 写入/ACK 超时：通过 <see cref="Poll(DateTimeOffset)"/> 检测并进入 Faulted；
/// - 断电重启：通过 <see cref="Export"/> / <see cref="Restore"/> 恢复握手现场。
/// 纯状态机、无设备依赖，可单测；设备读写仍由 device.writeVisionResult / DeviceManager 承担。
/// 注意：对 PLC/数据库/机器人等有外部影响的写入，重试必须以 ResultId 幂等去重，避免重复执行。
/// </summary>
public sealed class PlcHandshakeSession
{
    private readonly PlcHandshakeOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly BoundedSet _processedInspections;
    private readonly BoundedSet _publishedResults;

    private DateTimeOffset? _resultReadyAt;
    private DateTimeOffset? _awaitingAckAt;

    public PlcHandshakeSession(PlcHandshakeOptions? options = null, Func<DateTimeOffset>? clock = null, string stationId = "default")
    {
        _options = options ?? new PlcHandshakeOptions();
        if (_options.HistoryCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "HistoryCapacity must be >= 1.");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        StationId = string.IsNullOrWhiteSpace(stationId) ? "default" : stationId;
        _processedInspections = new BoundedSet(_options.HistoryCapacity);
        _publishedResults = new BoundedSet(_options.HistoryCapacity);
    }

    public string StationId { get; }

    public PlcHandshakeState State { get; private set; } = PlcHandshakeState.Ready;

    public InspectionTicket? Current { get; private set; }

    public string? PendingResultId { get; private set; }

    /// <summary>PLC 触发：Ready 时受理并进入 Busy；不在 Ready（上一件未消费/故障）一律拒绝。</summary>
    public HandshakeDecision Trigger(InspectionTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (State == PlcHandshakeState.Faulted)
            return Reject("faulted", "Session is faulted (write/ack timeout or explicit fault); call Reset after operator intervention.");
        if (State != PlcHandshakeState.Ready)
            return Reject("busy", $"Previous inspection for part '{Current?.PartId}' is not acknowledged yet; state={State}.");

        if (string.IsNullOrWhiteSpace(ticket.PartId)
            || string.IsNullOrWhiteSpace(ticket.RecipeVersion)
            || string.IsNullOrWhiteSpace(ticket.CameraSerialNumber)
            || ticket.FrameId < 0 || ticket.TriggerId < 0)
            return Reject("invalid-ticket", "Ticket requires PartId/RecipeVersion/CameraSerialNumber and non-negative FrameId/TriggerId.");

        var key = $"{ticket.PartId}|{ticket.FrameId}|{ticket.TriggerId}";
        if (!_processedInspections.TryAdd(key))
            return Reject("duplicate-inspection", $"Trigger {ticket.TriggerId} for part '{ticket.PartId}' frame {ticket.FrameId} was already inspected.");

        Current = ticket;
        State = PlcHandshakeState.Busy;
        return Accept("accepted-trigger", $"Part '{ticket.PartId}' frame {ticket.FrameId} accepted.");
    }

    /// <summary>图像采集完成：帧号必须与票据一致（防错位），进入 Inspecting。</summary>
    public HandshakeDecision FrameAcquired(long frameId)
    {
        if (State != PlcHandshakeState.Busy)
            return Reject("invalid-state", $"Frame acquisition is only valid in Busy state; state={State}.");
        if (Current is null || frameId != Current.FrameId)
            return Reject("frame-mismatch", $"Acquired frame {frameId} does not match ticket frame {Current?.FrameId}.");
        State = PlcHandshakeState.Inspecting;
        return Accept("accepted-frame", $"Frame {frameId} bound to part '{Current.PartId}'.");
    }

    /// <summary>发布检测结果：同一 ResultId 只能发布一次（防重复输出）。</summary>
    public HandshakeDecision PublishResult(string resultId)
    {
        if (State != PlcHandshakeState.Inspecting)
            return Reject("invalid-state", $"Result can only be published while Inspecting; state={State}.");
        if (string.IsNullOrWhiteSpace(resultId))
            return Reject("invalid-result-id", "ResultId is required.");
        if (!_publishedResults.TryAdd(resultId))
            return Reject("duplicate-result", $"ResultId '{resultId}' was already published; refusing duplicate output.");

        PendingResultId = resultId;
        _resultReadyAt = _clock();
        State = PlcHandshakeState.ResultReady;
        return Accept("accepted-result", $"Result '{resultId}' bound to part '{Current?.PartId}'.");
    }

    /// <summary>结果已成功写入 PLC：进入 AwaitingAck，开始等待 PLC ACK（此阶段才允许 ACK）。</summary>
    public HandshakeDecision MarkResultPublishedToPlc()
    {
        if (State != PlcHandshakeState.ResultReady)
            return Reject("invalid-state", $"MarkResultPublishedToPlc requires ResultReady; state={State}.");
        State = PlcHandshakeState.AwaitingAck;
        _awaitingAckAt = _clock();
        return Accept("awaiting-ack", $"Result '{PendingResultId}' published; awaiting PLC ack.");
    }

    /// <summary>
    /// PLC ACK 并清除 Ready：仅在结果已写入 PLC（AwaitingAck）后有效，且 ACK 携带的 ResultId 必须与
    /// PendingResultId 一致；不一致一律拒绝并保留结果，避免清除错误工件的结果。
    /// </summary>
    public HandshakeDecision Acknowledge(string resultId)
    {
        if (string.IsNullOrWhiteSpace(resultId))
            return Reject("invalid-result-id", "ACK requires the ResultId being acknowledged.");
        if (State == PlcHandshakeState.ResultReady)
            return Reject("plc-write-required",
                $"Result '{PendingResultId}' is not confirmed written to the PLC yet; call MarkResultPublishedToPlc before Acknowledge.");
        if (State != PlcHandshakeState.AwaitingAck)
            return Reject("invalid-state", $"ACK is only valid while awaiting PLC ack; state={State}.");
        if (!string.Equals(resultId, PendingResultId, StringComparison.Ordinal))
            return Reject("ack-result-mismatch",
                $"PLC ACK ResultId '{resultId}' does not match pending result '{PendingResultId}'; refusing to clear the wrong part's result.");

        var part = Current?.PartId;
        Current = null;
        PendingResultId = null;
        _resultReadyAt = null;
        _awaitingAckAt = null;
        State = PlcHandshakeState.Ready;
        return Accept("acknowledged", $"Part '{part}' acknowledged; ready for next trigger.");
    }

    /// <summary>
    /// 轮询超时：ResultReady 阶段超过 PlcWriteTimeout → 写入超时；AwaitingAck 阶段超过 AckTimeout → ACK 超时。
    /// 超时进入 Faulted，必须由操作员 <see cref="Reset"/> 后才能继续，避免带着未知结果继续生产。
    /// </summary>
    public HandshakeDecision Poll(DateTimeOffset now)
    {
        if (State == PlcHandshakeState.ResultReady
            && _options.PlcWriteTimeout is { } writeTimeout
            && _resultReadyAt is { } readyAt
            && now - readyAt > writeTimeout)
        {
            State = PlcHandshakeState.Faulted;
            return new HandshakeDecision(false, State, "plc-write-timeout",
                $"Result '{PendingResultId}' was not written to the PLC within {writeTimeout}.");
        }

        if (State == PlcHandshakeState.AwaitingAck
            && _options.AckTimeout is { } ackTimeout
            && _awaitingAckAt is { } awaitingAt
            && now - awaitingAt > ackTimeout)
        {
            State = PlcHandshakeState.Faulted;
            return new HandshakeDecision(false, State, "ack-timeout",
                $"PLC did not ACK result '{PendingResultId}' within {ackTimeout}.");
        }

        return Accept("poll-ok", $"state={State}.");
    }

    /// <summary>使用会话时钟轮询超时。</summary>
    public HandshakeDecision Poll() => Poll(_clock());

    /// <summary>显式故障（如 PLC 写入返回错误）。进入 Faulted，必须 Reset 后才能继续。</summary>
    public HandshakeDecision Fault(string reason)
    {
        State = PlcHandshakeState.Faulted;
        return new HandshakeDecision(false, State, "faulted", reason);
    }

    /// <summary>操作员确认故障已排除后复位到 Ready（清除未完成结果）。仅 Faulted 状态可调用。</summary>
    public HandshakeDecision Reset()
    {
        if (State != PlcHandshakeState.Faulted)
            return Reject("invalid-state", $"Reset is only valid from Faulted; state={State}.");
        Current = null;
        PendingResultId = null;
        _resultReadyAt = null;
        _awaitingAckAt = null;
        State = PlcHandshakeState.Ready;
        return Accept("reset", "Fault cleared by operator; ready for next trigger.");
    }

    /// <summary>导出可持久化快照，用于断电/重启恢复。</summary>
    public PlcHandshakeSnapshot Export() => new(
        StationId,
        State,
        Current,
        PendingResultId,
        _resultReadyAt,
        _awaitingAckAt,
        _processedInspections.Snapshot(),
        _publishedResults.Snapshot());

    /// <summary>从快照恢复会话；恢复 AwaitingAck 时保留 Current/PendingResultId，强制匹配 ACK 才能清除。</summary>
    public static PlcHandshakeSession Restore(
        PlcHandshakeSnapshot snapshot, PlcHandshakeOptions? options = null, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var session = new PlcHandshakeSession(options, clock, snapshot.StationId);
        session.State = snapshot.State;
        session.Current = snapshot.Current;
        session.PendingResultId = snapshot.PendingResultId;
        session._resultReadyAt = snapshot.ResultReadyAt;
        session._awaitingAckAt = snapshot.AwaitingAckAt;
        session._processedInspections.Seed(snapshot.ProcessedInspections);
        session._publishedResults.Seed(snapshot.PublishedResults);
        return session;
    }

    private HandshakeDecision Accept(string code, string message) => new(true, State, code, message);

    private HandshakeDecision Reject(string code, string message) => new(false, State, code, message);

    /// <summary>FIFO 有界集合：容量满后淘汰最旧项，避免长期运行内存无界增长。</summary>
    private sealed class BoundedSet
    {
        private readonly int _capacity;
        private readonly HashSet<string> _set;
        private readonly Queue<string> _order;

        public BoundedSet(int capacity)
        {
            _capacity = Math.Max(1, capacity);
            _set = new HashSet<string>(StringComparer.Ordinal);
            _order = new Queue<string>(_capacity);
        }

        public bool TryAdd(string value)
        {
            if (!_set.Add(value)) return false;
            _order.Enqueue(value);
            while (_set.Count > _capacity)
                _set.Remove(_order.Dequeue());
            return true;
        }

        public void Seed(IEnumerable<string> values)
        {
            foreach (var value in values) TryAdd(value);
        }

        public IReadOnlyList<string> Snapshot() => _order.ToArray();
    }
}

/// <summary>
/// 按工站隔离的握手会话管理器：每个工站拥有独立状态，互不干扰（多工站并发生产）。
/// </summary>
public sealed class PlcHandshakeStationManager
{
    private readonly object _gate = new();
    private readonly Dictionary<string, PlcHandshakeSession> _sessions = new(StringComparer.Ordinal);
    private readonly PlcHandshakeOptions _options;
    private readonly Func<DateTimeOffset> _clock;

    public PlcHandshakeStationManager(PlcHandshakeOptions? options = null, Func<DateTimeOffset>? clock = null)
    {
        _options = options ?? new PlcHandshakeOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public PlcHandshakeSession GetOrCreate(string stationId)
    {
        if (string.IsNullOrWhiteSpace(stationId))
            throw new ArgumentException("stationId is required.", nameof(stationId));
        lock (_gate)
        {
            if (!_sessions.TryGetValue(stationId, out var session))
            {
                session = new PlcHandshakeSession(_options, _clock, stationId);
                _sessions[stationId] = session;
            }
            return session;
        }
    }

    public IReadOnlyDictionary<string, PlcHandshakeSession> Snapshot()
    {
        lock (_gate)
            return _sessions.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }
}