using System.Text.Json;
using System.Text.Json.Serialization;
using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Tests;

public sealed class VisionStationHandshakeTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private static VisionStationCycleTicket Ticket(string cycle = "C1", string recipe = "R1", long? frame = 100, string? part = "P1")
        => new(cycle, recipe, "CAM-1", frame, part);
    private static VisionStationResult Result(string id = "RES-1", string outcome = "OK")
        => new(id, outcome, outcome == "NG" ? "TOLERANCE" : null, null, new Dictionary<string, string> { ["width"] = "12.5" }, 0.98);

    [Fact]
    public void HappyPath_EmitsBusyAck_DoneResult_AndReadyAfterResultAck()
    {
        var now = DateTimeOffset.UnixEpoch;
        var session = new VisionStationHandshakeSession(clock: () => now);
        var trigger = session.Trigger(Ticket());
        Assert.True(trigger.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.AcceptedTrigger, trigger.StatusCode);
        Assert.Equal(VisionStationHandshakeState.Busy, session.State);
        Assert.True(trigger.View!.Busy && trigger.View.Ack);
        Assert.False(trigger.View.Done || trigger.View.Ready);

        var frame = session.MarkFrameAcquired("C1", 100);
        Assert.True(frame.Accepted);
        Assert.Equal(VisionStationHandshakeState.Inspecting, session.State);
        var done = session.CompleteInspection("C1", Result());
        Assert.Equal(StationHandshakeStatusCodes.ResultReady, done.StatusCode);
        Assert.True(done.View!.Done);
        Assert.Equal("RES-1", done.View.Result!.ResultId);

        var published = session.MarkResultPublishedToPlc("C1");
        Assert.True(published.Accepted);
        Assert.Equal(VisionStationHandshakeState.AwaitingResultAck, published.State);
        var read = session.ReadResult("C1");
        Assert.True(read.Accepted); Assert.Equal("RES-1", read.Result!.ResultId); Assert.Equal("C1", read.CycleId);
        var ack = session.AcknowledgeResult("C1", "RES-1");
        Assert.Equal(StationHandshakeStatusCodes.Acknowledged, ack.StatusCode);
        Assert.Equal(VisionStationHandshakeState.Ready, session.State);
        Assert.True(session.Snapshot().Ready);
        Assert.Null(session.CurrentCycle);
    }

    [Fact]
    public void DuplicateTrigger_NeverExecutesAgain_AndNeverDisturbsActiveCycle()
    {
        var session = new VisionStationHandshakeSession();
        Assert.True(session.Trigger(Ticket()).Accepted);
        var duplicate = session.Trigger(Ticket());
        Assert.False(duplicate.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, duplicate.StatusCode);
        Assert.Equal("C1", session.CurrentCycle!.CycleId);
        Assert.Equal(VisionStationHandshakeState.Busy, session.State);

        session.MarkFrameAcquired("C1", 100);
        session.CompleteInspection("C1", Result());
        session.MarkResultPublishedToPlc("C1");
        Assert.True(session.AcknowledgeResult("C1", "RES-1").Accepted);
        var replayAfterAck = session.Trigger(Ticket());
        Assert.False(replayAfterAck.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, replayAfterAck.StatusCode);

        Assert.True(session.Trigger(Ticket("C2", "R1", 200, "P2")).Accepted);
        var oldCycleTrigger = session.Trigger(Ticket("C1", "R1", 100));
        Assert.False(oldCycleTrigger.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, oldCycleTrigger.StatusCode);
        Assert.Equal("C2", session.CurrentCycle!.CycleId);
        Assert.Equal(VisionStationHandshakeState.Busy, session.State);
    }

    [Fact]
    public void StaleAndWrongCycleReads_NeverReturnAnotherCyclesResult()
    {
        var session = new VisionStationHandshakeSession();
        session.Trigger(Ticket());
        session.MarkFrameAcquired("C1", 100);
        session.CompleteInspection("C1", Result("RES-1", "OK"));
        session.MarkResultPublishedToPlc("C1");
        Assert.True(session.AcknowledgeResult("C1", "RES-1").Accepted);

        session.Trigger(Ticket("C2", "R1", 200, "P2"));
        var oldWhileAcquiring = session.ReadResult("C1");
        Assert.False(oldWhileAcquiring.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.StaleCycle, oldWhileAcquiring.StatusCode);
        Assert.Null(oldWhileAcquiring.Result);
        session.MarkFrameAcquired("C2", 200);
        var notReady = session.ReadResult("C2");
        Assert.False(notReady.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.ResultNotReady, notReady.StatusCode);
        Assert.Null(notReady.Result);

        session.CompleteInspection("C2", Result("RES-2", "NG"));
        session.MarkResultPublishedToPlc("C2");
        var staleRead = session.ReadResult("C1");
        Assert.Equal(StationHandshakeStatusCodes.StaleCycle, staleRead.StatusCode);
        Assert.Null(staleRead.Result);
        var wrongRead = session.ReadResult("UNKNOWN");
        Assert.Equal(StationHandshakeStatusCodes.CycleMismatch, wrongRead.StatusCode);
        Assert.Null(wrongRead.Result);
        var currentRead = session.ReadResult("C2");
        Assert.True(currentRead.Accepted);
        Assert.Equal("RES-2", currentRead.Result!.ResultId);
        Assert.Equal("NG", currentRead.Result.Outcome);
    }

    [Fact]
    public void DisconnectAndReconnect_PreservesPendingDoneResult_ForReconfirmation()
    {
        var session = new VisionStationHandshakeSession();
        session.Trigger(Ticket());
        session.MarkFrameAcquired("C1", 100);
        session.CompleteInspection("C1", Result());
        session.MarkResultPublishedToPlc("C1");

        var disconnected = session.Disconnect("PLC cable unplugged");
        Assert.Equal(StationHandshakeStatusCodes.Disconnected, disconnected.StatusCode);
        Assert.False(session.Connected);
        Assert.Equal(VisionStationHandshakeState.AwaitingResultAck, session.State);
        Assert.Equal("RES-1", session.Snapshot().Result!.ResultId);
        Assert.Equal(StationHandshakeStatusCodes.Disconnected, session.Trigger(Ticket("C2")).StatusCode);
        Assert.Equal(StationHandshakeStatusCodes.Disconnected, session.AcknowledgeResult("C1", "RES-1").StatusCode);
        Assert.Equal(StationHandshakeStatusCodes.Disconnected, session.ReadResult("C1").StatusCode);

        var reconnect = session.Reconnect();
        Assert.True(reconnect.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.ReconnectedResync, reconnect.StatusCode);
        Assert.True(reconnect.View!.Connected);
        Assert.Equal(VisionStationHandshakeState.AwaitingResultAck, reconnect.View.State);
        Assert.Equal("C1", reconnect.View.CurrentCycle!.CycleId);
        Assert.Equal("RES-1", reconnect.View.Result!.ResultId);
        Assert.Equal(StationHandshakeStatusCodes.Resynced, session.Resync().StatusCode);
        Assert.Equal("RES-1", session.ReadResult("C1").Result!.ResultId);
        Assert.True(session.AcknowledgeResult("C1", "RES-1").Accepted);
        Assert.True(session.Trigger(Ticket("C2", "R1", 200)).Accepted);
    }

    [Fact]
    public void CameraTimeoutAndCancelAndException_HaveExplicitErrorResultCodes()
    {
        var now = DateTimeOffset.UnixEpoch;
        var options = new VisionStationHandshakeOptions(
            CameraTimeout: TimeSpan.FromSeconds(5), CycleTimeout: TimeSpan.FromSeconds(20),
            ResultWriteTimeout: TimeSpan.FromSeconds(5), ResultAckTimeout: TimeSpan.FromSeconds(5));
        var session = new VisionStationHandshakeSession(options, () => now);
        session.Trigger(Ticket());
        now = now.AddSeconds(6);
        var poll = session.Poll();
        Assert.False(poll.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.CameraTimeout, poll.StatusCode);
        Assert.Equal(VisionStationHandshakeState.ResultReady, session.State);
        Assert.Equal("CAMERA_TIMEOUT", session.Result!.Code);
        Assert.Equal("ERROR", session.Result.Outcome);
        Assert.Equal("C1", session.CurrentCycle!.CycleId);
        Assert.True(session.MarkResultPublishedToPlc("C1").Accepted);
        now = now.AddSeconds(6);
        var ackTimeout = session.Poll();
        Assert.Equal(StationHandshakeStatusCodes.ResultAckTimeout, ackTimeout.StatusCode);
        Assert.Equal(VisionStationHandshakeState.Faulted, session.State);
        Assert.Equal("RESULT_ACK_TIMEOUT", session.FaultCode);
        var blocked = session.Trigger(Ticket("C2", "R1", 200));
        Assert.False(blocked.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.ResultAckTimeout, blocked.StatusCode);
        Assert.True(session.Reset().Accepted);
        Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, session.Trigger(Ticket()).StatusCode);

        Assert.True(session.Trigger(Ticket("C3", "R1", 300)).Accepted);
        var cancel = session.CancelCycle("C3", "operator stopped");
        Assert.Equal(StationHandshakeStatusCodes.Cancelled, cancel.StatusCode);
        Assert.Equal("CANCELLED", session.Result!.Code);
        session.MarkResultPublishedToPlc("C3");
        session.AcknowledgeResult("C3", session.Result!.ResultId);
        Assert.True(session.Trigger(Ticket("C4", "R1", 400)).Accepted);
        var exception = session.RecordException("C4", "algorithm threw");
        Assert.Equal(StationHandshakeStatusCodes.Exception, exception.StatusCode);
        Assert.Equal("EXCEPTION", session.Result!.Code);
    }

    [Fact]
    public void CycleTimeout_ProducesExplicitErrorResult_ForBoundCycleAndFrame()
    {
        var now = DateTimeOffset.UnixEpoch;
        var options = new VisionStationHandshakeOptions(
            CameraTimeout: TimeSpan.FromSeconds(5), CycleTimeout: TimeSpan.FromSeconds(10));
        var session = new VisionStationHandshakeSession(options, () => now);
        Assert.True(session.Trigger(Ticket("C-SLOW", "R1", 77)).Accepted);
        now = now.AddSeconds(1);
        Assert.True(session.MarkFrameAcquired("C-SLOW", 77).Accepted);
        now = now.AddSeconds(11);
        var poll = session.Poll();
        Assert.False(poll.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.CycleTimeout, poll.StatusCode);
        Assert.Equal(VisionStationHandshakeState.ResultReady, session.State);
        Assert.Equal("C-SLOW", session.CurrentCycle!.CycleId);
        Assert.Equal(77, session.Snapshot().AcquiredFrameId);
        Assert.Equal("CYCLE_TIMEOUT", session.Result!.Code);
        Assert.Equal("ERROR", session.Result.Outcome);
        Assert.True(session.MarkResultPublishedToPlc("C-SLOW").Accepted);
        Assert.True(session.AcknowledgeResult("C-SLOW", session.Result.ResultId).Accepted);
        Assert.Equal(VisionStationHandshakeState.Ready, session.State);
    }

    [Fact]
    public void WriteTimeout_FaultsAndRequiresReset()
    {
        var now = DateTimeOffset.UnixEpoch;
        var session = new VisionStationHandshakeSession(new VisionStationHandshakeOptions(ResultWriteTimeout: TimeSpan.FromSeconds(5)), () => now);
        session.Trigger(Ticket());
        session.MarkFrameAcquired("C1", 100);
        session.CompleteInspection("C1", Result());
        now = now.AddSeconds(6);
        var poll = session.Poll();
        Assert.False(poll.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.ResultWriteTimeout, poll.StatusCode);
        Assert.Equal(VisionStationHandshakeState.Faulted, session.State);
        Assert.Equal("RESULT_WRITE_TIMEOUT", session.FaultCode);
        var reset = session.Reset();
        Assert.True(reset.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.ResetAccepted, reset.StatusCode);
        Assert.Equal(VisionStationHandshakeState.Ready, session.State);
        Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, session.Trigger(Ticket()).StatusCode);
    }

    [Fact]
    public void LostResultAck_DuplicatePublishAndAckAreIdempotent_AndWrongAckIsRejected()
    {
        var session = new VisionStationHandshakeSession();
        session.Trigger(Ticket());
        session.MarkFrameAcquired("C1", 100);
        session.CompleteInspection("C1", Result());
        var ackTooEarly = session.AcknowledgeResult("C1", "RES-1");
        Assert.False(ackTooEarly.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.PublishRequired, ackTooEarly.StatusCode);
        Assert.Equal(StationHandshakeStatusCodes.AwaitingResultAck, session.MarkResultPublishedToPlc("C1").StatusCode);
        var republish = session.MarkResultPublishedToPlc("C1", "RES-1");
        Assert.True(republish.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.AlreadyPublished, republish.StatusCode);
        Assert.Equal("RES-1", session.ReadResult("C1").Result!.ResultId);
        var wrongAck = session.AcknowledgeResult("C1", "OTHER");
        Assert.False(wrongAck.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.ResultIdMismatch, wrongAck.StatusCode);
        Assert.Equal(VisionStationHandshakeState.AwaitingResultAck, session.State);
        Assert.Equal("RES-1", session.Result!.ResultId);
        Assert.True(session.AcknowledgeResult("C1", "RES-1").Accepted);
        var duplicateAck = session.AcknowledgeResult("C1", "RES-1");
        Assert.True(duplicateAck.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.AlreadyAcknowledged, duplicateAck.StatusCode);
        Assert.Equal(VisionStationHandshakeState.Ready, session.State);
    }

    [Fact]
    public void SoftwareRestart_ClosesInterruptedCycleSafely_AndRestorePreservesPendingAckAndHistory()
    {
        var session = new VisionStationHandshakeSession();
        session.Trigger(Ticket());
        session.MarkFrameAcquired("C1", 100);
        var snapshot = JsonSerializer.Deserialize<VisionStationHandshakeSnapshot>(JsonSerializer.Serialize(session.Export(), Json), Json)!;
        var restored = VisionStationHandshakeSession.Restore(snapshot);
        Assert.False(restored.Connected);
        Assert.Equal(VisionStationHandshakeState.ResultReady, restored.State);
        Assert.Equal("SOFTWARE_RESTART", restored.Result!.Code);
        Assert.Equal("ERROR", restored.Result.Outcome);
        Assert.Equal("C1", restored.CurrentCycle!.CycleId);
        var reconnect = restored.Reconnect();
        Assert.Equal(StationHandshakeStatusCodes.ReconnectedResync, reconnect.StatusCode);
        Assert.Equal(VisionStationHandshakeState.ResultReady, reconnect.View!.State);
        Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, restored.Trigger(Ticket()).StatusCode);
        Assert.True(restored.MarkResultPublishedToPlc("C1").Accepted);
        Assert.True(restored.AcknowledgeResult("C1", restored.Result!.ResultId).Accepted);
        Assert.Equal(VisionStationHandshakeState.Ready, restored.State);

        session.CompleteInspection("C1", Result("RES-A", "OK"));
        session.MarkResultPublishedToPlc("C1");
        var awaitingSnapshot = JsonSerializer.Deserialize<VisionStationHandshakeSnapshot>(JsonSerializer.Serialize(session.Export(), Json), Json)!;
        var restoredAwaiting = VisionStationHandshakeSession.Restore(awaitingSnapshot);
        Assert.Equal(VisionStationHandshakeState.AwaitingResultAck, restoredAwaiting.State);
        Assert.False(restoredAwaiting.Connected);
        Assert.Equal("RES-A", restoredAwaiting.Result!.ResultId);
        Assert.Equal(StationHandshakeStatusCodes.Disconnected, restoredAwaiting.Trigger(Ticket("C2", "R1", 200)).StatusCode);
        Assert.True(restoredAwaiting.Reconnect().Accepted);
        Assert.Equal(StationHandshakeStatusCodes.ResultIdMismatch, restoredAwaiting.AcknowledgeResult("C1", "wrong").StatusCode);
        Assert.Equal("RES-A", restoredAwaiting.ReadResult("C1").Result!.ResultId);
        Assert.True(restoredAwaiting.AcknowledgeResult("C1", "RES-A").Accepted);
        Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, restoredAwaiting.Trigger(Ticket()).StatusCode);
    }

    [Fact]
    public void RecipeSwitch_MidProduction_KeepsActiveCycleAndRejectsStaleRecipeForNextCycle()
    {
        var session = new VisionStationHandshakeSession();
        Assert.True(session.SetRecipe("R1").Accepted);
        session.Trigger(Ticket("C1", "R1", 100));
        var switched = session.SetRecipe("R2");
        Assert.True(switched.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.RecipeSwitched, switched.StatusCode);
        Assert.Equal("R2", session.RecipeVersion);
        Assert.Equal("R1", session.CurrentCycle!.RecipeVersion);
        session.MarkFrameAcquired("C1", 100);
        session.CompleteInspection("C1", Result("RES-1", "OK"));
        session.MarkResultPublishedToPlc("C1");
        Assert.True(session.AcknowledgeResult("C1", "RES-1").Accepted);
        var staleRecipe = session.Trigger(Ticket("C2", "R1", 200));
        Assert.False(staleRecipe.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.RecipeMismatch, staleRecipe.StatusCode);
        Assert.True(session.Trigger(Ticket("C3", "R2", 300)).Accepted);
        Assert.Equal(StationHandshakeStatusCodes.CycleInProgress, session.Trigger(Ticket("C4", "R2", 400)).StatusCode);
    }
}
