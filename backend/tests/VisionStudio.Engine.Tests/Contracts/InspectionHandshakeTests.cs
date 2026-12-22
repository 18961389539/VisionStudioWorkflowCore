using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Tests;

public sealed class InspectionHandshakeTests
{
    private static InspectionTicket Ticket(string part, long frame = 10, long trigger = 1, string result = null!)
        => new(part, frame, "recipe-v1", "CAM-1", trigger, DateTimeOffset.UnixEpoch, result);

    /// <summary>走到 ResultReady（结果已生成、尚未写 PLC）。</summary>
    private static PlcHandshakeSession AtResultReady(string part = "P1", long frame = 10, long trigger = 1, string result = "R1")
    {
        var session = new PlcHandshakeSession();
        session.Trigger(Ticket(part, frame, trigger));
        session.FrameAcquired(frame);
        session.PublishResult(result);
        return session;
    }

    /// <summary>走到 AwaitingAck（结果已写入 PLC、等待 ACK）。</summary>
    private static PlcHandshakeSession AtAwaitingAck()
    {
        var session = AtResultReady();
        session.MarkResultPublishedToPlc();
        return session;
    }

    [Fact]
    public void HappyPathWalksThroughStates()
    {
        var session = new PlcHandshakeSession();
        Assert.Equal(PlcHandshakeState.Ready, session.State);

        Assert.True(session.Trigger(Ticket("P1")).Accepted);
        Assert.Equal(PlcHandshakeState.Busy, session.State);
        Assert.True(session.FrameAcquired(10).Accepted);
        Assert.Equal(PlcHandshakeState.Inspecting, session.State);
        Assert.True(session.PublishResult("R1").Accepted);
        Assert.Equal(PlcHandshakeState.ResultReady, session.State);
        Assert.True(session.MarkResultPublishedToPlc().Accepted);
        Assert.Equal(PlcHandshakeState.AwaitingAck, session.State);
        Assert.True(session.Acknowledge("R1").Accepted);
        Assert.Equal(PlcHandshakeState.Ready, session.State);
    }

    [Fact]
    public void DuplicateInspectionIsRejected()
    {
        var session = new PlcHandshakeSession();
        session.Trigger(Ticket("P1"));
        session.FrameAcquired(10);
        session.PublishResult("R1");
        session.MarkResultPublishedToPlc();
        session.Acknowledge("R1");

        var replay = session.Trigger(Ticket("P1"));
        Assert.False(replay.Accepted);
        Assert.Equal("duplicate-inspection", replay.ReasonCode);
    }

    [Fact]
    public void FrameMismatchIsRejected()
    {
        var session = new PlcHandshakeSession();
        session.Trigger(Ticket("P1", frame: 10));
        var decision = session.FrameAcquired(11);
        Assert.False(decision.Accepted);
        Assert.Equal("frame-mismatch", decision.ReasonCode);
        Assert.Equal(PlcHandshakeState.Busy, session.State);
    }

    [Fact]
    public void DuplicateResultIdIsRejectedAcrossParts()
    {
        var session = new PlcHandshakeSession();
        session.Trigger(Ticket("P1", trigger: 1));
        session.FrameAcquired(10);
        Assert.True(session.PublishResult("R1").Accepted);
        session.MarkResultPublishedToPlc();
        session.Acknowledge("R1");

        session.Trigger(Ticket("P2", frame: 20, trigger: 2));
        session.FrameAcquired(20);
        var duplicate = session.PublishResult("R1");
        Assert.False(duplicate.Accepted);
        Assert.Equal("duplicate-result", duplicate.ReasonCode);
    }

    [Fact]
    public void NewTriggerRejectedUntilPreviousIsAcknowledged()
    {
        var session = new PlcHandshakeSession();
        session.Trigger(Ticket("P1", trigger: 1));
        session.FrameAcquired(10);
        session.PublishResult("R1");

        // 上一件结果未 Ack → 拒绝下一件，防止上一件结果被下一件使用。
        var blocked = session.Trigger(Ticket("P2", frame: 20, trigger: 2));
        Assert.False(blocked.Accepted);
        Assert.Equal("busy", blocked.ReasonCode);

        session.MarkResultPublishedToPlc();
        session.Acknowledge("R1");
        Assert.True(session.Trigger(Ticket("P2", frame: 20, trigger: 2)).Accepted);
    }

    [Fact]
    public void InvalidTicketIsRejected()
    {
        var session = new PlcHandshakeSession();
        var decision = session.Trigger(new InspectionTicket("", 10, "", "", 1, DateTimeOffset.UnixEpoch));
        Assert.False(decision.Accepted);
        Assert.Equal("invalid-ticket", decision.ReasonCode);
    }

    [Fact]
    public void AcknowledgeRequiresPlcWriteFirst()
    {
        // 结果仍在 ResultReady（未写 PLC），不得被 ACK 清除。
        var session = AtResultReady();
        var ack = session.Acknowledge("R1");
        Assert.False(ack.Accepted);
        Assert.Equal("plc-write-required", ack.ReasonCode);
        Assert.Equal(PlcHandshakeState.ResultReady, session.State);
        Assert.Equal("R1", session.PendingResultId);
    }

    [Fact]
    public void AcknowledgeWithWrongResultIdIsRejectedAndKeepsResult()
    {
        // ACK 串号：PLC 回的 ResultId 与当前待确认结果不一致，必须拒绝并保留结果。
        var session = AtAwaitingAck();
        var ack = session.Acknowledge("R2");
        Assert.False(ack.Accepted);
        Assert.Equal("ack-result-mismatch", ack.ReasonCode);
        Assert.Equal(PlcHandshakeState.AwaitingAck, session.State);
        Assert.Equal("R1", session.PendingResultId);

        // 正确的 ResultId 才放行。
        Assert.True(session.Acknowledge("R1").Accepted);
        Assert.Equal(PlcHandshakeState.Ready, session.State);
    }

    [Fact]
    public void PlcWriteTimeoutFaultsSession()
    {
        var now = DateTimeOffset.UnixEpoch;
        var session = new PlcHandshakeSession(
            new PlcHandshakeOptions(PlcWriteTimeout: TimeSpan.FromSeconds(5)), () => now);
        session.Trigger(Ticket("P1"));
        session.FrameAcquired(10);
        session.PublishResult("R1");

        now = now.AddSeconds(6);
        var poll = session.Poll();
        Assert.False(poll.Accepted);
        Assert.Equal("plc-write-timeout", poll.ReasonCode);
        Assert.Equal(PlcHandshakeState.Faulted, session.State);

        // 故障态拒绝新触发，需操作员复位。
        Assert.Equal("faulted", session.Trigger(Ticket("P2", frame: 20, trigger: 2)).ReasonCode);
        Assert.True(session.Reset().Accepted);
        Assert.Equal(PlcHandshakeState.Ready, session.State);
    }

    [Fact]
    public void AckTimeoutFaultsSession()
    {
        var now = DateTimeOffset.UnixEpoch;
        var session = new PlcHandshakeSession(
            new PlcHandshakeOptions(AckTimeout: TimeSpan.FromSeconds(5)), () => now);
        session.Trigger(Ticket("P1"));
        session.FrameAcquired(10);
        session.PublishResult("R1");
        session.MarkResultPublishedToPlc();

        now = now.AddSeconds(6);
        var poll = session.Poll();
        Assert.False(poll.Accepted);
        Assert.Equal("ack-timeout", poll.ReasonCode);
        Assert.Equal(PlcHandshakeState.Faulted, session.State);
    }

    [Fact]
    public void HistoryCacheIsBounded()
    {
        var session = new PlcHandshakeSession(new PlcHandshakeOptions(HistoryCapacity: 2));
        for (var i = 1; i <= 5; i++)
        {
            session.Trigger(Ticket($"P{i}", frame: i * 10, trigger: i));
            session.FrameAcquired(i * 10);
            session.PublishResult($"R{i}");
            session.MarkResultPublishedToPlc();
            Assert.True(session.Acknowledge($"R{i}").Accepted);
        }

        var snapshot = session.Export();
        Assert.True(snapshot.ProcessedInspections.Count <= 2);
        Assert.True(snapshot.PublishedResults.Count <= 2);
    }

    [Fact]
    public void SnapshotRestorePreservesLockedAwaitingAck()
    {
        // 断电恢复场景：结果已写 PLC、ACK 未到，恢复后必须仍是 AwaitingAck 且要求匹配 ACK。
        var session = AtAwaitingAck();
        var snapshot = session.Export();

        var restored = PlcHandshakeSession.Restore(snapshot);
        Assert.Equal(PlcHandshakeState.AwaitingAck, restored.State);
        Assert.Equal("R1", restored.PendingResultId);
        Assert.False(restored.Acknowledge("R2").Accepted);
        Assert.True(restored.Acknowledge("R1").Accepted);
        Assert.Equal(PlcHandshakeState.Ready, restored.State);
    }

    [Fact]
    public void StationManagerIsolatesStations()
    {
        var manager = new PlcHandshakeStationManager();
        var stationA = manager.GetOrCreate("A");
        var stationB = manager.GetOrCreate("B");

        stationA.Trigger(Ticket("P1"));

        Assert.Equal(PlcHandshakeState.Busy, stationA.State);
        Assert.Equal(PlcHandshakeState.Ready, stationB.State);
        Assert.Same(stationA, manager.GetOrCreate("A"));
    }
}