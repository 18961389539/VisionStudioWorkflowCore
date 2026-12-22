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

    [Fact]
    public async Task Service_EightStationsConcurrent_IsolatesLocks_SeparatesReadsFromWrites_AndTracksLatencyMetrics()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-station-handshake-perf", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "handshakes.json");
        try
        {
            var options = new VisionStationHandshakeOptions(ResultWriteTimeout: null, ResultAckTimeout: null);
            var service = new StationHandshakeService(path, options);

            // 8 个工站并行执行完整握手周期
            var stationTasks = Enumerable.Range(1, 8).Select(stationIdx => Task.Run(() =>
            {
                var stationId = $"station-{stationIdx}";
                var cam = $"CAM-{stationIdx}";
                for (var c = 1; c <= 20; c++)
                {
                    var cycleId = $"{stationId}:c-{c}";
                    var resultId = $"{cycleId}:res";
                    Assert.True(service.Trigger(stationId, new VisionStationCycleTicket(cycleId, "R1", cam, c)).Accepted);
                    Assert.True(service.MarkFrameAcquired(stationId, cycleId, c).Accepted);
                    Assert.True(service.CompleteInspection(stationId, cycleId, new VisionStationResult(resultId, "OK")).Accepted);
                    Assert.Equal(resultId, service.ReadResult(stationId, cycleId).Result?.ResultId);
                    Assert.True(service.MarkResultPublishedToPlc(stationId, cycleId, resultId).Accepted);
                    Assert.True(service.AcknowledgeResult(stationId, cycleId, resultId).Accepted);
                }
            })).ToArray();
            await Task.WhenAll(stationTasks);

            var metricsAfterWrites = service.GetPersistenceMetrics();
            Assert.True(metricsAfterWrites.TotalWrites > 0);
            Assert.Equal(0, metricsAfterWrites.FailedWrites);
            Assert.True(metricsAfterWrites.MaxWriteDurationMs >= 0);
            Assert.True(metricsAfterWrites.P95WriteDurationMs >= 0);

            // 验证只读路径（List / GetSnapshot / ReadResult / IsLastResultAcknowledged）不产生任何磁盘写入
            var writesBeforeReads = metricsAfterWrites.TotalWrites;
            for (var i = 0; i < 50; i++)
            {
                _ = service.List();
                _ = service.GetSnapshot("station-1");
                _ = service.ReadResult("station-1", "station-1:c-20");
                _ = service.IsLastResultAcknowledged("station-1", out _, out _, out _);
            }
            var metricsAfterReads = service.GetPersistenceMetrics();
            Assert.Equal(writesBeforeReads, metricsAfterReads.TotalWrites);
            Assert.True(metricsAfterReads.ReadOnlyQueries >= metricsAfterWrites.ReadOnlyQueries + 200);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* temp test cleanup best effort */ }
        }
    }

    [Fact]
    public void Service_DiskFullOnPersist_FaultsAffectedStationOnly_AndRecordsFailedWriteMetric()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-station-handshake-diskfull", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "handshakes.json");
        var failStationA = false;
        try
        {
            var service = new StationHandshakeService(
                path,
                new VisionStationHandshakeOptions(ResultWriteTimeout: null, ResultAckTimeout: null),
                customPersist: (stationId, _) =>
                {
                    if (failStationA && stationId == "station-a")
                        throw new IOException("There is not enough space on the disk.");
                });

            Assert.True(service.Trigger("station-a", new VisionStationCycleTicket("A1", "R1", "CAM-1", 1)).Accepted);
            Assert.True(service.Trigger("station-b", new VisionStationCycleTicket("B1", "R1", "CAM-2", 1)).Accepted);

            // 模拟 station-a 持久化时磁盘空间不足
            failStationA = true;
            var faultedDecision = service.MarkFrameAcquired("station-a", "A1", 1);
            Assert.Equal(VisionStationHandshakeState.Faulted, faultedDecision.State);
            Assert.Equal(VisionStationHandshakeState.Faulted, service.GetSnapshot("station-a").State);
            Assert.True(service.GetPersistenceMetrics().FailedWrites >= 1);

            // station-b 不受影响，可正常完成周期
            Assert.True(service.MarkFrameAcquired("station-b", "B1", 1).Accepted);
            Assert.True(service.CompleteInspection("station-b", "B1", new VisionStationResult("RES-B1", "OK")).Accepted);
            Assert.True(service.MarkResultPublishedToPlc("station-b", "B1", "RES-B1").Accepted);
            Assert.True(service.AcknowledgeResult("station-b", "B1", "RES-B1").Accepted);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* temp test cleanup best effort */ }
        }
    }
}
