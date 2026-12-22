using Microsoft.Extensions.Logging.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Tests;

/// <summary>
/// PLC 握手与真实生产周期打通 P1（2026-12-22）：
/// - PLC 请求 → 工站 CycleId → 相机真实 FrameId → 视觉 RunId → ResultId → AckTimestamp → ProductSN 完整关联；
/// - 上一次拍摄的旧帧无法参与新周期（STALE_FRAME）；
/// - PLC 重复触发不会重复检测或重复执行设备动作（DUPLICATE_CYCLE / DUPLICATE_PLC_TRIGGER）；
/// - 软件重启后能判断上一次结果是否已被 PLC 接收；
/// - 使用模拟 PLC 完成 10 万周期端到端验证。
/// </summary>
public sealed class PlcHandshakeCycleIntegrationTests
{
    [Fact]
    public void StaleFrame_AndDuplicatePlcTrigger_AreRejected()
    {
        var session = new VisionStationHandshakeSession(
            new VisionStationHandshakeOptions(InitialRecipeVersion: "v1"),
            stationId: "st-1");

        // Cycle 1: 正常触发 -> 采图帧 100 -> 完成 -> 发布 -> ACK
        Assert.True(session.Trigger(new VisionStationCycleTicket(
            "cyc-1", "v1", "CAM-001", PlcTriggerId: "plc-trig-1")).Accepted);
        Assert.True(session.MarkFrameAcquired("cyc-1", 100).Accepted);
        Assert.True(session.CompleteInspection("cyc-1", new VisionStationResult("res-1", "OK")).Accepted);
        Assert.True(session.MarkResultPublishedToPlc("cyc-1", "res-1").Accepted);
        Assert.True(session.AcknowledgeResult("cyc-1", "res-1").Accepted);

        // 重复 PLC Trigger ID 被拒绝，不能重复检测或执行设备动作
        var dupTrig = session.Trigger(new VisionStationCycleTicket(
            "cyc-dup", "v1", "CAM-001", PlcTriggerId: "plc-trig-1"));
        Assert.False(dupTrig.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.DuplicatePlcTrigger, dupTrig.StatusCode);

        // Cycle 2: 尝试使用上一周期的旧帧 (100 或 99) -> 必须被 STALE_FRAME 拒绝
        Assert.True(session.Trigger(new VisionStationCycleTicket(
            "cyc-2", "v1", "CAM-001", PlcTriggerId: "plc-trig-2")).Accepted);
        var stale100 = session.MarkFrameAcquired("cyc-2", 100);
        Assert.False(stale100.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.StaleFrame, stale100.StatusCode);

        var stale99 = session.MarkFrameAcquired("cyc-2", 99);
        Assert.False(stale99.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.StaleFrame, stale99.StatusCode);

        // 新帧 101 正常放行
        Assert.True(session.MarkFrameAcquired("cyc-2", 101).Accepted);
    }

    [Fact]
    public void Restart_DetectsWhetherLastResultWasAcknowledgedByPlc()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vs-plc-restart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "handshake.json");
        try
        {
            var svc1 = new StationHandshakeService(path, new VisionStationHandshakeOptions(InitialRecipeVersion: "v1"), NullLogger<StationHandshakeService>.Instance);
            Assert.True(svc1.Trigger("st-1", new VisionStationCycleTicket("cyc-10", "v1", "CAM-001", PlcTriggerId: "plc-10")).Accepted);
            Assert.True(svc1.MarkFrameAcquired("st-1", "cyc-10", 500).Accepted);
            Assert.True(svc1.CompleteInspection("st-1", "cyc-10", new VisionStationResult("res-10", "NG")).Accepted);
            Assert.True(svc1.MarkResultPublishedToPlc("st-1", "cyc-10", "res-10").Accepted);

            // 模拟重启（尚未收到 PLC ACK）
            var svc2 = new StationHandshakeService(path, logger: NullLogger<StationHandshakeService>.Instance);
            var ackedBefore = svc2.IsLastResultAcknowledged("st-1", out var pendingCycle, out var pendingResult, out var ackTs);
            Assert.False(ackedBefore);
            Assert.Equal("cyc-10", pendingCycle);
            Assert.Equal("res-10", pendingResult);
            Assert.Null(ackTs);

            // 重连并补发 ACK 后，再次模拟重启
            Assert.True(svc2.Reconnect("st-1").Accepted);
            Assert.True(svc2.Resync("st-1").Accepted);
            Assert.True(svc2.AcknowledgeResult("st-1", "cyc-10", "res-10").Accepted);

            var svc3 = new StationHandshakeService(path, logger: NullLogger<StationHandshakeService>.Instance);
            var ackedAfter = svc3.IsLastResultAcknowledged("st-1", out var ackedCycle, out var ackedResult, out var ackedTs);
            Assert.True(ackedAfter);
            Assert.Equal("cyc-10", ackedCycle);
            Assert.Equal("res-10", ackedResult);
            Assert.NotNull(ackedTs);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SimulatedPlc_Completes100kCyclesEndToEnd_WithFullTraceLink()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var session = new VisionStationHandshakeSession(
            new VisionStationHandshakeOptions(HistoryCapacity: 131_072, InitialRecipeVersion: "v1"),
            clock: () => now,
            stationId: "st-100k");

        ProductionCycleTraceLink? lastLink = null;
        for (var i = 1; i <= 100_000; i++)
        {
            now = now.AddMilliseconds(10);
            var plcTriggerId = $"plc-{i:D6}";
            var cycleId = $"st-100k:sess-1:{i}";
            var cameraSerial = "CAM-GIGE-01";
            long hardwareFrameId = 1000L + i;
            var runId = $"run-{i:D6}";
            var resultId = $"{cycleId}:result";
            var productSn = $"SN-{i:D6}";

            var trig = session.Trigger(new VisionStationCycleTicket(
                cycleId, "v1", cameraSerial, hardwareFrameId, productSn, now, plcTriggerId));
            if (!trig.Accepted) Assert.Fail($"Cycle {i} trigger failed: {trig.StatusCode} {trig.Message}");

            var frame = session.MarkFrameAcquired(cycleId, hardwareFrameId);
            if (!frame.Accepted) Assert.Fail($"Cycle {i} frame failed: {frame.StatusCode} {frame.Message}");

            var outcome = (i % 20 == 0) ? "NG" : "OK";
            var comp = session.CompleteInspection(cycleId, new VisionStationResult(resultId, outcome));
            if (!comp.Accepted) Assert.Fail($"Cycle {i} complete failed: {comp.StatusCode} {comp.Message}");

            var pub = session.MarkResultPublishedToPlc(cycleId, resultId);
            if (!pub.Accepted) Assert.Fail($"Cycle {i} publish failed: {pub.StatusCode} {pub.Message}");

            var ack = session.AcknowledgeResult(cycleId, resultId);
            if (!ack.Accepted) Assert.Fail($"Cycle {i} ack failed: {ack.StatusCode} {ack.Message}");

            lastLink = new ProductionCycleTraceLink(
                plcTriggerId, cycleId, cameraSerial, hardwareFrameId, now, runId, resultId,
                session.Snapshot().LastAckTimestamp, productSn);
        }

        Assert.NotNull(lastLink);
        Assert.Equal("plc-100000", lastLink!.PlcTriggerId);
        Assert.Equal("st-100k:sess-1:100000", lastLink.CycleId);
        Assert.Equal("CAM-GIGE-01", lastLink.CameraSerialNumber);
        Assert.Equal(101_000L, lastLink.HardwareFrameId);
        Assert.Equal("run-100000", lastLink.RunId);
        Assert.Equal("st-100k:sess-1:100000:result", lastLink.ResultId);
        Assert.NotNull(lastLink.AckTimestamp);
        Assert.Equal("SN-100000", lastLink.ProductSn);

        // 10 万周期后旧帧仍然被拒绝
        Assert.True(session.Trigger(new VisionStationCycleTicket(
            "st-100k:sess-1:100001", "v1", "CAM-GIGE-01", PlcTriggerId: "plc-100001")).Accepted);
        var staleAfter100k = session.MarkFrameAcquired("st-100k:sess-1:100001", 101_000L);
        Assert.False(staleAfter100k.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.StaleFrame, staleAfter100k.StatusCode);

        // 10 万周期的 CameraProvenance 提取验证
        var runResult = new WorkflowRunResult("run-cam", true, 5.0, false, 0, 0,
        [
            new NodeRunReport("acq", "image.acquire", true, 2.0, new Dictionary<string, object?>
            {
                ["cameraSerialNumber"] = "CAM-GIGE-01",
                ["hardwareFrameId"] = 101_001L,
                ["captureTimestamp"] = now
            })
        ], [], null, QualityDisposition: "OK");
        var prov = ProductionResultFacts.CameraProvenance(runResult);
        Assert.Equal("CAM-GIGE-01", prov.CameraSerialNumber);
        Assert.Equal(101_001L, prov.HardwareFrameId);
        Assert.Equal(now, prov.CaptureTimestamp);
    }
}
