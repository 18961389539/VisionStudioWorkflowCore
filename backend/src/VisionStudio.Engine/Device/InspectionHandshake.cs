namespace VisionStudio.Engine.Device;

/// <summary>PLC 握手状态（对应 Trigger→Busy→采集→Inspecting→ResultReady→Ack→Ready 时序）。</summary>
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

/// <summary>
/// 标准化 PLC 握手会话：把每次检测绑定到 TriggerId/PartId/FrameId/RecipeVersion/CameraSerialNumber/ResultId/Timestamp，
/// 并显式防止以下现场事故：
/// - 重复检测：同一 (PartId, FrameId, TriggerId) 二次触发被拒；
/// - 重复输出：同一 ResultId 二次发布被拒；
/// - 错位剔除：采集帧号/工件与当前票据不一致被拒；
/// - 上一件结果被下一件使用：上一件未 Ack（Ready 未回落）前不接受新触发。
/// 纯状态机、无设备依赖，可单测；设备读写仍由 device.writeVisionResult / DeviceManager 承担。
/// </summary>
public sealed class PlcHandshakeSession
{
    private readonly HashSet<string> _processedInspections = new(StringComparer.Ordinal);
    private readonly HashSet<string> _publishedResults = new(StringComparer.Ordinal);

    public PlcHandshakeState State { get; private set; } = PlcHandshakeState.Ready;

    public InspectionTicket? Current { get; private set; }

    public string? PendingResultId { get; private set; }

    /// <summary>PLC 触发：Ready 时受理并进入 Busy；不在 Ready（上一件未消费）一律拒绝。</summary>
    public HandshakeDecision Trigger(InspectionTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (State != PlcHandshakeState.Ready)
            return Reject("busy", $"Previous inspection for part '{Current?.PartId}' is not acknowledged yet; state={State}.");

        if (string.IsNullOrWhiteSpace(ticket.PartId)
            || string.IsNullOrWhiteSpace(ticket.RecipeVersion)
            || string.IsNullOrWhiteSpace(ticket.CameraSerialNumber)
            || ticket.FrameId < 0 || ticket.TriggerId < 0)
            return Reject("invalid-ticket", "Ticket requires PartId/RecipeVersion/CameraSerialNumber and non-negative FrameId/TriggerId.");

        var key = $"{ticket.PartId}|{ticket.FrameId}|{ticket.TriggerId}";
        if (!_processedInspections.Add(key))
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
        if (!_publishedResults.Add(resultId))
            return Reject("duplicate-result", $"ResultId '{resultId}' was already published; refusing duplicate output.");

        PendingResultId = resultId;
        State = PlcHandshakeState.ResultReady;
        return Accept("accepted-result", $"Result '{resultId}' bound to part '{Current?.PartId}'.");
    }

    /// <summary>结果已写入 PLC，等待 PLC Ack。</summary>
    public HandshakeDecision MarkResultPublishedToPlc()
    {
        if (State != PlcHandshakeState.ResultReady)
            return Reject("invalid-state", $"MarkResultPublishedToPlc requires ResultReady; state={State}.");
        State = PlcHandshakeState.AwaitingAck;
        return Accept("awaiting-ack", $"Result '{PendingResultId}' published; awaiting PLC ack.");
    }

    /// <summary>PLC 确认并清除 Ready：回到 Ready，可接受下一件（清除上一件结果，防被下一件复用）。</summary>
    public HandshakeDecision Acknowledge()
    {
        if (State is not (PlcHandshakeState.ResultReady or PlcHandshakeState.AwaitingAck))
            return Reject("invalid-state", $"Ack is only valid after a result is ready; state={State}.");
        var part = Current?.PartId;
        Current = null;
        PendingResultId = null;
        State = PlcHandshakeState.Ready;
        return Accept("acknowledged", $"Part '{part}' acknowledged; ready for next trigger.");
    }

    public HandshakeDecision Fault(string reason)
    {
        State = PlcHandshakeState.Faulted;
        return new HandshakeDecision(false, State, "faulted", reason);
    }

    private HandshakeDecision Accept(string code, string message) => new(true, State, code, message);

    private HandshakeDecision Reject(string code, string message) => new(false, State, code, message);
}