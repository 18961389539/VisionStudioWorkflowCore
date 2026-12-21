using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Tests;

public sealed class InspectionHandshakeTests
{
    private static InspectionTicket Ticket(string part, long frame = 10, long trigger = 1, string result = null!)
        => new(part, frame, "recipe-v1", "CAM-1", trigger, DateTimeOffset.UnixEpoch, result);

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
        Assert.True(session.Acknowledge().Accepted);
        Assert.Equal(PlcHandshakeState.Ready, session.State);
    }

    [Fact]
    public void DuplicateInspectionIsRejected()
    {
        var session = new PlcHandshakeSession();
        session.Trigger(Ticket("P1"));
        session.FrameAcquired(10);
        session.PublishResult("R1");
        session.Acknowledge();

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
        session.Acknowledge();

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

        session.Acknowledge();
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
}