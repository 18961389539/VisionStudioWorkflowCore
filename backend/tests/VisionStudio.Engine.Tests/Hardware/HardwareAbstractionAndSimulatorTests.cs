using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Hardware;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Engine.Tests;

public sealed class HardwareAbstractionAndSimulatorTests
{
    [Fact]
    public async Task GenICam_GigEVision_Usb3Vision_And_DomesticAdapters_DiscoverCreateAndGrab()
    {
        var ptp = new SimulatedPtpClockDomain();
        ICameraAdapterProvider[] providers =
        [
            new GenICamCameraAdapterProvider(ptpDomain: ptp),
            new GigEVisionCameraAdapterProvider(ptpDomain: ptp),
            new Usb3VisionCameraAdapterProvider(),
            new DahengGalaxyCameraAdapterProvider(allowSimulationFallback: true, ptpDomain: ptp),
            new MindVisionCameraAdapterProvider(allowSimulationFallback: true)
        ];

        foreach (var provider in providers)
        {
            Assert.True(provider.IsSdkAvailable, provider.Driver);
            var discovered = await provider.DiscoverAsync();
            Assert.NotEmpty(discovered);

            await using var cam = provider.Create(new CameraAdapterRegistration(
                Id: $"cam-{provider.Driver}",
                Name: $"{provider.Vendor} Test",
                SerialNumber: discovered[0].SerialNumber));
            await cam.OpenAsync();
            await cam.StartAsync();

            var features = await ((ICameraFeatureProvider)cam).ListFeaturesAsync();
            Assert.Contains(features, f => f.Key == "ExposureTime");

            var profileResult = await ((ICameraFeatureProvider)cam).ApplyCommissioningProfileAsync(
                new CameraCommissioningProfile(
                    Acquisition: new CameraSettings(ExposureUs: 4500, GainDb: 3),
                    PtpEnabled: true,
                    PacketSizeBytes: provider.Driver is "gige-vision" or "genicam" or "daheng-galaxy" ? 9000 : null));
            Assert.Contains("Acquisition", profileResult.AppliedFeatures);

            using var frame = await cam.GrabAsync(TimeSpan.FromSeconds(2));
            Assert.False(frame.Image.Empty());
            Assert.NotNull(frame.DeviceTimestampNs);

            var telemetry = ((ICameraTelemetryProvider)cam).GetTelemetry();
            Assert.NotNull(telemetry.Transport);
            Assert.True(telemetry.Transport!.HasNativeCounters);

            await cam.StopAsync();
            await cam.CloseAsync();
        }

        // GigE Vision Action Command broadcast
        var gige = new GigEVisionCameraAdapterProvider(ptpDomain: ptp);
        var ack = await gige.IssueActionCommandAsync(new CameraActionCommandRequest(
            DeviceKey: 0x1001,
            GroupKey: 0x10,
            GroupMask: 0xFF,
            ScheduledDeviceTimeNs: ptp.GetMasterTimeNs() + 5_000_000));
        Assert.True(ack.Scheduled);
        Assert.Equal(1, ack.AcknowledgedDevices);
    }

    [Fact]
    public async Task CameraSimulator_WithJitterAndDisconnect_RecoversViaAcquisitionWorker()
    {
        var faults = new NetworkFaultInjector(new NetworkFaultProfile(
            MinDelayMs: 5,
            MaxDelayMs: 15,
            AutoRecoverAfterFailures: 1));
        var provider = new SimulatedCameraAdapterProvider(GenICamTransportKind.GigEVision, faults);
        await using var device = provider.Create(new CameraAdapterRegistration("sim-cam-jitter", "Simulated Jitter Cam"));

        using var hub = new CameraFrameHub(4);
        await using var worker = new CameraAcquisitionWorker(device, hub);
        await worker.StartAsync();

        using var first = await hub.WaitForNextAsync(0, TimeSpan.FromSeconds(5));
        Assert.NotNull(first);

        // Inject link drop; worker automatically reconnects once AutoRecoverAfterFailures triggers
        faults.InjectDisconnect("Simulated fiber unplug");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && worker.Snapshot().ReconnectCount < 1)
            await Task.Delay(50);

        Assert.True(worker.Snapshot().ReconnectCount >= 1);
        var afterSeq = worker.Snapshot().LastSequence;
        using var recovered = await hub.WaitForNextAsync(afterSeq, TimeSpan.FromSeconds(5));
        Assert.NotNull(recovered);
        Assert.True(faults.SnapshotStats().DelayedOperations >= 1);
        Assert.True(faults.SnapshotStats().SimulatedDisconnects >= 1);

        await worker.StopAsync();
    }

    [Fact]
    public async Task PlcSimulator_SupportsBatchIoDiagnosticsJitterAndDisconnectRecovery()
    {
        var faults = new NetworkFaultInjector(new NetworkFaultProfile(
            MinDelayMs: 2,
            MaxDelayMs: 8,
            AutoRecoverAfterFailures: 1));
        await using var plc = new SimulatedPlcDeviceDriver("sim-plc-test", "Test PLC", faultInjector: faults);
        await plc.ConnectAsync();

        await plc.WriteManyAsync(new Dictionary<string, object?>
        {
            ["resultOk"] = true,
            ["resultX"] = 12.34,
            ["resultReady"] = true
        });

        var batch = await plc.ReadManyAsync(["resultOk", "resultX", "cycleCounter"]);
        Assert.True(batch[0].AsBoolean());
        Assert.Equal(12.34, batch[1].AsDouble(), 2);
        Assert.Equal(1L, batch[2].AsInteger());
        Assert.True(plc.ProtocolDiagnostics.BatchWrites >= 1);
        Assert.True(plc.ProtocolDiagnostics.BatchReads >= 1);

        // Disconnect & reconnect
        plc.InjectDisconnect("PLC Ethernet unplug");
        await Assert.ThrowsAsync<DeviceDisconnectedException>(() => plc.ReadAsync("ready"));
        await Assert.ThrowsAsync<DeviceDisconnectedException>(() => plc.ConnectAsync());
        await plc.ConnectAsync(); // AutoRecoverAfterFailures=1 lets the next attempt succeed
        var after = await plc.ReadAsync("ready");
        Assert.True(after.AsBoolean());
    }

    [Fact]
    public async Task RobotSimulator_SupportsTcpServerJitterAndDisconnectRecovery()
    {
        await using var tcpServer = new TcpRobotSimulatorServer(0);
        await tcpServer.StartAsync();
        Assert.True(tcpServer.Running);
        Assert.True(tcpServer.Port > 0);

        var faults = new NetworkFaultInjector(new NetworkFaultProfile(MinDelayMs: 2, MaxDelayMs: 6));
        await using var robot = new FaultInjectableRobotAdapter(new VirtualAbbRobotAdapter(), faults);

        await robot.ConnectAsync();
        var target = new VisionRobotTarget2D(100, 200, 15, "RobotBase", "mm", "ABB", "Pick");
        var receipt = await robot.MoveToAsync(target);
        Assert.True(receipt.CommandId > 0);

        // Wait briefly for simulated motion completion
        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < deadline && !robot.Snapshot().InPosition)
            await Task.Delay(20);
        Assert.True(robot.Snapshot().InPosition);

        // Inject disconnect and recover via ResetFaultAsync
        faults.InjectDisconnect("Controller socket drop");
        Assert.Equal(RobotConnectionState.Faulted, robot.Snapshot().ConnectionState);
        await Assert.ThrowsAsync<IOException>(() => robot.SendTargetAsync(target));

        await robot.ResetFaultAsync();
        await robot.ConnectAsync();
        Assert.Equal(RobotConnectionState.Connected, robot.Snapshot().ConnectionState);
    }

    [Fact]
    public async Task LightControllerAndSerialSimulator_WorkWithRealSerialRequestNode()
    {
        var faults = new NetworkFaultInjector(new NetworkFaultProfile(MinDelayMs: 1, MaxDelayMs: 4));
        await using var light = new SimulatedLightController("light-1", "4CH Ring Light", channelCount: 4, faultInjector: faults);
        await light.ConnectAsync();
        await light.SetStrobeAsync(1, durationUs: 250, triggerSource: "Hardware");

        var serialFactory = SimulatedSerialTransportFactory.ForLightController(light, faults);
        var serialNode = new SerialRequestNode(transportFactory: serialFactory);

        var setIntensityNode = new NodeDefinition(
            "light-cmd-1",
            "device.serialPort",
            "Set Light Intensity",
            null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""
                {
                  "deviceId": "light-1",
                  "portName": "SIM-COM3",
                  "baudRate": 115200,
                  "payload": "SC1=210",
                  "sendTerminator": "crlf",
                  "readMode": "untilTerminator",
                  "readTerminator": "crlf",
                  "expectPattern": "OK:SC1=210",
                  "requireMatch": true
                }
                """));

        var res1 = await serialNode.ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), setIntensityNode, CancellationToken.None);
        Assert.True(res1.Outputs["matched"].Require<bool>("matched"));

        await light.SetChannelEnabledAsync(1, true);
        await light.TriggerStrobeAsync(1);
        var status = await light.GetStatusAsync();
        Assert.True(status.Connected);
        Assert.Equal(210, status.Channels[0].Intensity);
        Assert.True(status.Channels[0].Enabled);
        Assert.Equal(250, status.Channels[0].StrobeDurationUs);
        Assert.Equal(1, status.TriggerCount);

        // Simulate serial disconnect -> node fails -> ResetLink -> node recovers
        faults.InjectDisconnect("RS-232 cable unplugged");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            serialNode.ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), setIntensityNode, CancellationToken.None).AsTask());

        faults.ResetLink();
        var res2 = await serialNode.ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), setIntensityNode, CancellationToken.None);
        Assert.True(res2.Outputs["matched"].Require<bool>("matched"));
    }

    [Fact]
    public async Task PtpTimeSynchronization_TracksMultiCameraSkewDriftAndFaults()
    {
        var ptpDomain = new SimulatedPtpClockDomain("ptp-gm-line-1");
        ptpDomain.ConfigureCamera("cam-left", CameraPtpClockState.Locked, baseOffsetNs: 200, driftPpm: 0.0, jitterNs: 150);
        ptpDomain.ConfigureCamera("cam-right", CameraPtpClockState.Locked, baseOffsetNs: -350, driftPpm: 0.0, jitterNs: 150);

        var provider = new GigEVisionCameraAdapterProvider(ptpDomain: ptpDomain);
        await using var camLeft = provider.Create(new CameraAdapterRegistration("cam-left", "Left GigE"));
        await using var camRight = provider.Create(new CameraAdapterRegistration("cam-right", "Right GigE"));
        await camLeft.OpenAsync();
        await camRight.OpenAsync();
        await camLeft.StartAsync();
        await camRight.StartAsync();

        var ptpLeft = await ((ICameraSynchronizationProvider)camLeft).GetTimeSynchronizationStatusAsync();
        var ptpRight = await ((ICameraSynchronizationProvider)camRight).GetTimeSynchronizationStatusAsync();

        Assert.Equal(CameraPtpClockState.Locked, ptpLeft.State);
        Assert.Equal(CameraPtpClockState.Locked, ptpRight.State);
        Assert.Equal("ptp-gm-line-1", ptpLeft.MasterClockId);
        Assert.True(Math.Abs(ptpLeft.OffsetFromMasterNs!.Value - ptpRight.OffsetFromMasterNs!.Value) < 5_000, "Synchronized PTP skew must stay well within 5 us.");

        using var frameL = await camLeft.GrabAsync(TimeSpan.FromSeconds(1));
        using var frameR = await camRight.GrabAsync(TimeSpan.FromSeconds(1));
        Assert.NotNull(frameL.DeviceTimestampNs);
        Assert.NotNull(frameR.DeviceTimestampNs);

        // Inject PTP fault / excessive clock drift on right camera and verify guard detection
        ptpDomain.InjectClockFault("cam-right", CameraPtpClockState.Faulted, offsetNs: 2_500_000, reason: "Grandmaster announce timeout");
        var faulted = await ((ICameraSynchronizationProvider)camRight).GetTimeSynchronizationStatusAsync();
        Assert.Equal(CameraPtpClockState.Faulted, faulted.State);
        Assert.True(faulted.OffsetFromMasterNs >= 2_499_000);
        Assert.Contains("announce timeout", faulted.Error, StringComparison.OrdinalIgnoreCase);
    }
}
