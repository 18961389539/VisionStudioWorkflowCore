using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Tests;

public sealed class StationHandshakeServiceTests
{
    [Fact]
    public async Task Service_PersistsAwaitingAckAndRestorationHistory_AcrossSoftwareRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-station-handshake", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "handshakes.json");
        try
        {
            var options = new VisionStationHandshakeOptions(ResultWriteTimeout: null, ResultAckTimeout: null);
            var first = new StationHandshakeService(path, options);
            Assert.True(first.Trigger("station-a", new VisionStationCycleTicket("C1", "R1", "CAM-1", 10, "P1")).Accepted);
            Assert.True(first.MarkFrameAcquired("station-a", "C1", 10).Accepted);
            Assert.True(first.CompleteInspection("station-a", "C1", new VisionStationResult("RES-1", "OK")).Accepted);
            Assert.True(first.MarkResultPublishedToPlc("station-a", "C1").Accepted);
            Assert.True(first.Trigger("station-b", new VisionStationCycleTicket("B1", "R1", "CAM-2", 20, "P2")).Accepted);
            first.MarkFrameAcquired("station-b", "B1", 20);

            var restarted = new StationHandshakeService(path, options);
            var viewA = restarted.GetSnapshot("station-a");
            Assert.False(viewA.Connected);
            Assert.Equal(VisionStationHandshakeState.AwaitingResultAck, viewA.State);
            Assert.Equal("C1", viewA.CurrentCycle?.CycleId);
            Assert.Equal("RES-1", viewA.Result?.ResultId);
            Assert.Equal(StationHandshakeStatusCodes.Disconnected, restarted.Trigger("station-a", new VisionStationCycleTicket("C2", "R1", "CAM-1", 11)).StatusCode);

            var viewB = restarted.GetSnapshot("station-b");
            Assert.False(viewB.Connected);
            Assert.Equal(VisionStationHandshakeState.ResultReady, viewB.State);
            Assert.Equal("SOFTWARE_RESTART", viewB.Result?.Code);
            Assert.Equal(StationHandshakeStatusCodes.Disconnected, restarted.Trigger("station-b", new VisionStationCycleTicket("B1", "R1", "CAM-2", 20)).StatusCode);
            Assert.True(restarted.Reconnect("station-b").Accepted);
            Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, restarted.Trigger("station-b", new VisionStationCycleTicket("B1", "R1", "CAM-2", 20)).StatusCode);

            Assert.Equal(StationHandshakeStatusCodes.ReconnectedResync, restarted.Reconnect("station-a").StatusCode);
            Assert.Equal(StationHandshakeStatusCodes.ResultIdMismatch, restarted.AcknowledgeResult("station-a", "C1", "wrong").StatusCode);
            Assert.Equal("RES-1", restarted.ReadResult("station-a", "C1").Result?.ResultId);
            Assert.Equal(StationHandshakeStatusCodes.Acknowledged, restarted.AcknowledgeResult("station-a", "C1", "RES-1").StatusCode);
            Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, restarted.Trigger("station-a", new VisionStationCycleTicket("C1", "R1", "CAM-1", 10)).StatusCode);
            Assert.True(restarted.Trigger("station-a", new VisionStationCycleTicket("C3", "R1", "CAM-1", 30)).Accepted);
            await Task.CompletedTask;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* temp test cleanup best effort */ }
        }
    }

    [Fact]
    public void Service_CorruptStore_FailsClosedInsteadOfForgettingCycleIds()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-station-handshake", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "handshakes.json");
        File.WriteAllText(path, "{not-json");
        try
        {
            Assert.Throws<InvalidDataException>(() => new StationHandshakeService(path));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* temp test cleanup best effort */ }
        }
    }
}
