using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Tests;

public sealed class VisionStationHandshakeSimulationTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [Fact]
    public void SimulatedHandshake_100000Cycles_HasNoCycleDisorder_DuplicateAction_OrStaleResultLeak()
    {
        const int cycles = 100_000;
        var nowMs = 0L;
        var clock = () => DateTimeOffset.UnixEpoch.AddMilliseconds(Interlocked.Increment(ref nowMs));
        var session = new VisionStationHandshakeSession(
            new VisionStationHandshakeOptions(HistoryCapacity: 131_072, CameraTimeout: TimeSpan.FromMinutes(5)), clock);
        var recipe = "R1";
        Require(session.SetRecipe(recipe).Accepted, "initial recipe switch failed");
        var completed = new HashSet<string>(StringComparer.Ordinal);
        var lastResultByCycle = new Dictionary<string, string>(StringComparer.Ordinal);
        var switches = 0;

        for (var i = 1; i <= cycles; i++)
        {
            var cycle = $"C{i:D7}";
            var frame = i * 3L;
            var trigger = session.Trigger(new VisionStationCycleTicket(cycle, recipe, "CAM-1", frame, $"P{i}"));
            Require(trigger.Accepted && trigger.StatusCode == StationHandshakeStatusCodes.AcceptedTrigger, $"cycle {i} trigger failed: {trigger.StatusCode} {trigger.Message}");
            Require(trigger.View is { Busy: true, Ack: true, Done: false, Ready: false } && trigger.View.CurrentCycle?.CycleId == cycle, $"cycle {i} Busy/Ack signals wrong");

            if (i % 31 == 0)
            {
                var duplicate = session.Trigger(new VisionStationCycleTicket(cycle, recipe, "CAM-1", frame, $"P{i}"));
                Require(!duplicate.Accepted && duplicate.StatusCode == StationHandshakeStatusCodes.DuplicateCycle, $"cycle {i} duplicate trigger not rejected: {duplicate.StatusCode}");
                Require(session.CurrentCycle?.CycleId == cycle && session.State == VisionStationHandshakeState.Busy, $"cycle {i} duplicate trigger disturbed active cycle");
            }

            var frameDecision = session.MarkFrameAcquired(cycle, frame);
            Require(frameDecision.Accepted && session.State == VisionStationHandshakeState.Inspecting, $"cycle {i} frame bind failed: {frameDecision.StatusCode}");
            if (i % 7 == 0)
            {
                Require(session.Disconnect("simulated link drop").StatusCode == StationHandshakeStatusCodes.Disconnected, $"cycle {i} disconnect code wrong");
                Require(session.CompleteInspection(cycle, new VisionStationResult($"R-{i:D7}", "OK")).StatusCode == StationHandshakeStatusCodes.Disconnected, $"cycle {i} disconnected action not rejected");
                var reconnect = session.Reconnect();
                Require(reconnect.Accepted && reconnect.StatusCode == StationHandshakeStatusCodes.ReconnectedResync && reconnect.View?.CurrentCycle?.CycleId == cycle, $"cycle {i} reconnect resync lost cycle");
                Require(session.Resync().StatusCode == StationHandshakeStatusCodes.Resynced, $"cycle {i} resync code wrong");
            }

            var outcome = i % 5 == 0 ? "NG" : "OK";
            var resultId = $"R{i:D7}";
            var done = session.CompleteInspection(cycle, new VisionStationResult(resultId, outcome, outcome == "NG" ? "TOLERANCE" : null,
                null, new Dictionary<string, string> { ["index"] = i.ToString() }, 0.99));
            Require(done.Accepted && done.StatusCode == StationHandshakeStatusCodes.ResultReady && done.CycleId == cycle && done.View is { Done: true }, $"cycle {i} result completion failed: {done.StatusCode}");
            Require(done.View?.Result?.ResultId == resultId && done.View.CurrentCycle?.CycleId == cycle, $"cycle {i} Done not bound to cycle/result");
            // Wrong-cycle completion is rejected and cannot alter the active cycle.
            if (i > 1)
            {
                var wrongComplete = session.CompleteInspection($"C{i - 1:D7}", new VisionStationResult($"BAD-{i}", "OK"));
                Require(!wrongComplete.Accepted && session.CurrentCycle?.CycleId == cycle, $"cycle {i} accepted stale completion");
            }

            var published = session.MarkResultPublishedToPlc(cycle, resultId);
            Require(published.Accepted && published.State == VisionStationHandshakeState.AwaitingResultAck, $"cycle {i} publish failed: {published.StatusCode}");
            if (i % 13 == 0)
            {
                var republish = session.MarkResultPublishedToPlc(cycle);
                Require(republish.Accepted && republish.StatusCode == StationHandshakeStatusCodes.AlreadyPublished, $"cycle {i} lost-ack republish not idempotent: {republish.StatusCode}");
            }

            if (i % 11 == 0 && i > 1)
            {
                var oldCycle = $"C{i - 1:D7}";
                var stale = session.ReadResult(oldCycle);
                Require(!stale.Accepted && stale.StatusCode == StationHandshakeStatusCodes.StaleCycle && stale.Result is null, $"cycle {i} old result leaked for {oldCycle}: {stale.StatusCode}");
                Require(lastResultByCycle[oldCycle] != resultId, $"cycle {i} reused result id");
            }

            var read = session.ReadResult(cycle);
            Require(read.Accepted && read.CycleId == cycle && read.Result?.ResultId == resultId && read.Result.Outcome == outcome, $"cycle {i} result read mismatch: {read.StatusCode}");
            lastResultByCycle[cycle] = read.Result!.ResultId;

            if (i % 17 == 0)
            {
                var badAck = session.AcknowledgeResult(cycle, "WRONG-RESULT");
                Require(!badAck.Accepted && badAck.StatusCode == StationHandshakeStatusCodes.ResultIdMismatch && session.State == VisionStationHandshakeState.AwaitingResultAck, $"cycle {i} wrong ACK accepted");
            }

            if (i % 97 == 0)
            {
                var nextRecipe = recipe == "R1" ? "R2" : "R1";
                var switched = session.SetRecipe(nextRecipe);
                Require(switched.Accepted && session.CurrentCycle?.RecipeVersion == recipe, $"cycle {i} recipe switch disturbed active cycle");
                var ackMid = session.AcknowledgeResult(cycle, resultId);
                Require(ackMid.Accepted && ackMid.StatusCode == StationHandshakeStatusCodes.Acknowledged && session.State == VisionStationHandshakeState.Ready, $"cycle {i} ack after recipe switch failed");
                Require(completed.Add(cycle), $"cycle {i} completed twice");
                var oldRecipeTrigger = session.Trigger(new VisionStationCycleTicket($"X{i:D7}", recipe, "CAM-1", frame + 1));
                Require(!oldRecipeTrigger.Accepted && oldRecipeTrigger.StatusCode == StationHandshakeStatusCodes.RecipeMismatch, $"cycle {i} old recipe accepted after switch: {oldRecipeTrigger.StatusCode}");
                recipe = nextRecipe;
                switches++;
                continue;
            }

            var ack = session.AcknowledgeResult(cycle, resultId);
            Require(ack.Accepted && ack.StatusCode == StationHandshakeStatusCodes.Acknowledged && ack.Result?.ResultId == resultId, $"cycle {i} ack failed: {ack.StatusCode}");
            if (i % 29 == 0)
            {
                var duplicateAck = session.AcknowledgeResult(cycle, resultId);
                Require(duplicateAck.Accepted && duplicateAck.StatusCode == StationHandshakeStatusCodes.AlreadyAcknowledged, $"cycle {i} duplicate ACK not idempotent: {duplicateAck.StatusCode}");
            }
            Require(completed.Add(cycle), $"cycle {i} completed twice");
            var view = session.Snapshot();
            Require(view.State == VisionStationHandshakeState.Ready && view.Ready && view.CurrentCycle is null && view.Result is null && view.Done is false,
                $"cycle {i} did not return to Ready: {view.State}");
        }

        Require(completed.Count == cycles, $"expected {cycles} completed cycles, got {completed.Count}");
        Require(lastResultByCycle.Count == cycles, "result ledger count mismatch");
        Require(switches > 0, "recipe switches were not exercised");
        var exported = session.Export();
        Require(exported.ProcessedCycles.Count == cycles && exported.PublishedResults.Count == cycles, "dedupe history lost cycles within capacity");
        Require(exported.State == VisionStationHandshakeState.Ready, "final state not Ready");
    }
}
