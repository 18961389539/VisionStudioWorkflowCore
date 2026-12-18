using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Engine.Tests;

public sealed class DeviceRobotP0SafetyTests
{
    [Fact]
    public async Task Udp_DiscardsStaleDatagramAndAcceptsOnlyCorrelatedReply()
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)peer.Client.LocalEndPoint!;
        var responder = Task.Run(async () =>
        {
            var request = await peer.ReceiveAsync();
            await peer.SendAsync(Encoding.ASCII.GetBytes("OLD"), request.RemoteEndPoint);
            var sequence = Encoding.ASCII.GetString(request.Buffer)[4..];
            await peer.SendAsync(Encoding.ASCII.GetBytes("ACK" + sequence), request.RemoteEndPoint);
        });

        var result = await Run(new UdpMessageNode(), Def("device.udpMessage", new()
        {
            ["host"] = "127.0.0.1", ["port"] = endpoint.Port, ["payload"] = "PING",
            ["sequenceFormat"] = "ascii", ["timeoutMs"] = 2000
        }));
        await responder;

        Assert.Equal("ACK" + result.Outputs["sequence"].Require<long>("sequence"), result.Outputs["response"].Require<string>("response"));
        Assert.Equal("responseConfirmed", result.Outputs["requestState"].Require<string>("requestState"));
        Assert.False(result.Outputs["automaticRetry"].Require<bool>("automaticRetry"));
    }

    [Fact]
    public async Task Tcp_ReadTimeoutReportsSentUnconfirmedAndForbidsRetry()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var buffer = new byte[1024];
            await client.GetStream().ReadExactlyAsync(buffer.AsMemory(0, 1));
            await Task.Delay(1000);
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(), Def("device.tcpRequest", new()
        {
            ["host"] = "127.0.0.1", ["port"] = port, ["payload"] = "FIRE", ["timeoutMs"] = 100
        })));
        await peer;

        Assert.Contains("stage=read", error.Message);
        Assert.Contains("requestState=sentUnconfirmed", error.Message);
        Assert.Contains("automaticRetry=forbidden", error.Message);
    }

    [Fact]
    public async Task ReadTag_DistinguishesCacheLiveReadAndNullFromEmptyText()
    {
        var driver = new P0DeviceDriver([new("text", "Text", "", DeviceTagDataType.String, true)]);
        await using var devices = new DeviceManager();
        devices.Register(driver);
        driver.ReadValue = "SN-001";
        var node = Def("device.readTag", new() { ["deviceId"] = driver.Id, ["tagId"] = "text" });

        var live = await Run(new DeviceReadTagNode(devices), node);
        Assert.False(live.Outputs["fromCache"].Require<bool>("fromCache"));
        Assert.Equal(1L, live.Outputs["readAttempts"].Require<long>("readAttempts"));
        Assert.True(live.Outputs["hasValue"].Require<bool>("hasValue"));

        var cached = await Run(new DeviceReadTagNode(devices), node);
        Assert.True(cached.Outputs["fromCache"].Require<bool>("fromCache"));
        Assert.Equal(0L, cached.Outputs["readAttempts"].Require<long>("readAttempts"));

        driver.ReadValue = null;
        var freshNode = Def("device.readTag", new() { ["deviceId"] = driver.Id, ["tagId"] = "text", ["fresh"] = true });
        var missing = await Run(new DeviceReadTagNode(devices), freshNode);
        Assert.False(missing.Outputs["hasValue"].Require<bool>("hasValue"));
        Assert.False(missing.Outputs["textValueValid"].Require<bool>("textValueValid"));

        driver.ReadValue = "";
        var empty = await Run(new DeviceReadTagNode(devices), freshNode);
        Assert.True(empty.Outputs["hasValue"].Require<bool>("hasValue"));
        Assert.True(empty.Outputs["textValueValid"].Require<bool>("textValueValid"));
        Assert.Equal("", empty.Outputs["textValue"].Require<string>("textValue"));
    }

    [Fact]
    public async Task WriteTag_MismatchedReadbackIsNotConfirmed()
    {
        var driver = new P0DeviceDriver([new("status", "Status", "s", DeviceTagDataType.Integer, true)]);
        await using var devices = new DeviceManager();
        devices.Register(driver);
        driver.ReadValue = 2L;

        var result = await Run(new DeviceWriteTagNode(devices), Def("device.writeTag", new()
        {
            ["deviceId"] = driver.Id, ["tagId"] = "status", ["fallbackValue"] = "1", ["valueType"] = "Integer"
        }));

        Assert.False(result.Outputs["confirmed"].Require<bool>("confirmed"));
        Assert.Equal("unconfirmed", result.Outputs["writeOutcome"].Require<string>("writeOutcome"));
        Assert.False(result.Outputs["retryAllowed"].Require<bool>("retryAllowed"));
        Assert.True(result.Outputs["reconciliationRequired"].Require<bool>("reconciliationRequired"));
        Assert.Equal("manual-intent", result.Outputs["recoveryAction"].Require<string>("recoveryAction"));
        Assert.Equal("1", result.Outputs["expectedValue"].Require<string>("expectedValue"));
        Assert.Equal("2", result.Outputs["actualValue"].Require<string>("actualValue"));

        var required = Def("device.writeTag", new()
        {
            ["deviceId"] = driver.Id, ["tagId"] = "status", ["fallbackValue"] = "1", ["valueType"] = "Integer",
            ["requireConfirmation"] = true
        });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new DeviceWriteTagNode(devices), required));
        Assert.Contains("device.writeTag.unconfirmed", failure.Message);
        Assert.Equal("unconfirmed", Assert.IsType<string>(failure.Data["writeOutcome"]));
        Assert.Equal(false, failure.Data["retryAllowed"]);
        Assert.Equal(true, failure.Data["reconciliationRequired"]);
        Assert.Equal("manual-intent", failure.Data["recoveryAction"]);
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(failure.Data["commandId"])));
    }

    [Fact]
    public async Task WriteTag_ConfirmedReadbackDisablesRetryAndReconciliation()
    {
        var driver = new P0DeviceDriver([new("status", "Status", "0", DeviceTagDataType.Integer, true)]);
        await using var devices = new DeviceManager();
        devices.Register(driver);

        var result = await Run(new DeviceWriteTagNode(devices), Def("device.writeTag", new()
        {
            ["deviceId"] = driver.Id, ["tagId"] = "status", ["fallbackValue"] = "1", ["valueType"] = "Integer"
        }));

        Assert.True(result.Outputs["confirmed"].Require<bool>("confirmed"));
        Assert.Equal("confirmed", result.Outputs["writeOutcome"].Require<string>("writeOutcome"));
        Assert.False(result.Outputs["retryAllowed"].Require<bool>("retryAllowed"));
        Assert.False(result.Outputs["reconciliationRequired"].Require<bool>("reconciliationRequired"));
        Assert.Equal("none", result.Outputs["recoveryAction"].Require<string>("recoveryAction"));
        Assert.Single(driver.Writes);
    }

    [Fact]
    public async Task WriteTag_ManagerFailureIsUnknownAndRequiresManualIntentWithoutRetry()
    {
        var driver = new P0DeviceDriver([new("status", "Status", "0", DeviceTagDataType.Integer, true)])
        {
            FailWrites = _ => true
        };
        await using var devices = new DeviceManager();
        devices.Register(driver);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new DeviceWriteTagNode(devices), Def("device.writeTag", new()
        {
            ["deviceId"] = driver.Id, ["tagId"] = "status", ["fallbackValue"] = "1", ["valueType"] = "Integer"
        })));

        Assert.Contains("outcomeUnknown", failure.Message);
        Assert.Equal("outcomeUnknown", failure.Data["writeOutcome"]);
        Assert.Equal(false, failure.Data["retryAllowed"]);
        Assert.Equal(true, failure.Data["reconciliationRequired"]);
        Assert.Equal("manual-intent", failure.Data["recoveryAction"]);
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(failure.Data["commandId"])));
    }

    [Fact]
    public async Task WriteTag_PreflightFailureIsExplicitlyNotSent()
    {
        var driver = new P0DeviceDriver([new("status", "Status", "0", DeviceTagDataType.Integer, true)]);
        await using var devices = new DeviceManager();
        devices.Register(driver);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new DeviceWriteTagNode(devices), Def("device.writeTag", new()
        {
            ["deviceId"] = driver.Id, ["tagId"] = "status", ["fallbackValue"] = "not-an-integer", ["valueType"] = "Integer"
        })));

        Assert.Equal("notSent", failure.Data["writeOutcome"]);
        Assert.Equal(false, failure.Data["retryAllowed"]);
        Assert.Equal(false, failure.Data["reconciliationRequired"]);
        Assert.Equal("none", failure.Data["recoveryAction"]);
        Assert.Empty(driver.Writes);
    }

    [Fact]
    public async Task WriteVisionResult_SubstitutedCoordinateRequiresValidityTag()
    {
        var driver = P0DeviceDriver.Vision();
        await using var devices = new DeviceManager();
        devices.Register(driver);
        var node = VisionNode(driver.Id, ("missingCoordinatePolicy", "zero"), ("yValidTag", ""));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new DeviceWriteVisionResultNode(devices), node, coordinates: false));

        Assert.Contains("yValidTag", error.Message);
        Assert.Empty(driver.Writes);
    }

    [Fact]
    public async Task WriteVisionResult_PayloadFailureCompensatesWithoutReplayingPayload()
    {
        var driver = P0DeviceDriver.Vision();
        await using var devices = new DeviceManager();
        devices.Register(driver);
        driver.FailWrites = tag => tag == "resultY";
        var node = VisionNode(driver.Id, ("xValidTag", "validX"), ("yValidTag", "validY"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new DeviceWriteVisionResultNode(devices), node));

        Assert.Contains("Compensation:", error.Message);
        Assert.Contains("NOT retried", error.Message);
        Assert.Contains("readbackConfirmed=True", error.Message);
        Assert.Equal(true, error.Data["compensationConfirmed"]);
        Assert.Equal("payloadWriteUnknown", error.Data["writeOutcome"]);
        Assert.Single(driver.Writes, write => write.TagId == "resultOk");
        Assert.Equal(false, driver.Writes.Last(write => write.TagId == "resultReady").Value);
        Assert.Equal(("validY", (object?)false), driver.Writes[^1]);
    }

    [Fact]
    public async Task WriteVisionResult_UnknownReadyPublishIsReportedAndCompensationIsReadBack()
    {
        var driver = P0DeviceDriver.Vision();
        await using var devices = new DeviceManager();
        devices.Register(driver);
        var failedReadyPublish = false;
        // Fail only the Ready=1 write (Ready=0 is already recorded); the compensation write must still succeed.
        driver.FailWrites = tag => tag == "resultReady" && !failedReadyPublish
            && driver.Writes.Any(write => write.TagId == "resultReady") && (failedReadyPublish = true);
        var node = VisionNode(driver.Id, ("waitForPreviousResult", "false"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new DeviceWriteVisionResultNode(devices), node));

        Assert.Equal("readyPublishUnknown", error.Data["writeOutcome"]);
        Assert.Equal(true, error.Data["compensationConfirmed"]);
        Assert.Contains("readbackConfirmed=True", error.Message);
        Assert.Equal(false, driver.Writes.Last(write => write.TagId == "resultReady").Value);
    }

    [Fact]
    public async Task WriteVisionResult_PersistentSequenceIsIdempotentByResultId()
    {
        var driver = P0DeviceDriver.Vision();
        await using var devices = new DeviceManager();
        devices.Register(driver);
        var store = new MemorySequenceStore();
        var node = VisionNode(driver.Id, ("resultSequenceTag", "resultSeq"), ("waitForPreviousResult", "false"));
        var executor = new DeviceWriteVisionResultNode(devices, store);

        var first = await Run(executor, node, resultId: "part-1");
        Assert.Equal(1L, first.Outputs["resultSequence"].Require<long>("resultSequence"));
        Assert.Equal("persistent", first.Outputs["resultSequenceSource"].Require<string>("resultSequenceSource"));
        Assert.True(first.Outputs["sequencePersisted"].Require<bool>("sequencePersisted"));

        var retried = await Run(executor, node, resultId: "part-1");
        Assert.Equal(1L, retried.Outputs["resultSequence"].Require<long>("resultSequence"));
        Assert.Equal("idempotent-reuse", retried.Outputs["resultSequenceSource"].Require<string>("resultSequenceSource"));

        var next = await Run(executor, node, resultId: "part-2");
        Assert.Equal(2L, next.Outputs["resultSequence"].Require<long>("resultSequence"));

        Assert.Contains(driver.Writes, write => write.TagId == "resultSeq" && Equals(write.Value, 2L));
    }

    [Fact]
    public async Task WriteVisionResult_SequenceTagWithoutStoreOrInputFailsClosed()
    {
        var driver = P0DeviceDriver.Vision();
        await using var devices = new DeviceManager();
        devices.Register(driver);
        var node = VisionNode(driver.Id, ("resultSequenceTag", "resultSeq"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new DeviceWriteVisionResultNode(devices), node));

        Assert.Contains("resultSequenceUnavailable", error.Message);
        Assert.Empty(driver.Writes);
    }

    [Fact]
    public async Task ExecuteTarget_ChecksCapabilityAndWorkspaceBeforeDispatch()
    {
        await using var robots = new RobotManager();
        var adapter = new BusyRobotAdapter { Capabilities = new RobotCapabilities(IndustrialHandshake: false) };
        robots.Register(adapter);
        var target = new VisionRobotTarget2D(10, 20, 0, "RobotBase", "mm", "Test", "Manual");

        var capability = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new RobotExecuteTargetNode(robots), Def("robot.executeTarget", new() { ["robotId"] = adapter.Id }), target: target));
        Assert.Contains("capabilityDenied", capability.Message);
        Assert.Equal(0, adapter.SendCalls);
        Assert.Equal(0, adapter.MoveCalls);

        adapter.Capabilities = new RobotCapabilities();
        var bounds = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new RobotExecuteTargetNode(robots),
            Def("robot.executeTarget", new()
            {
                ["robotId"] = adapter.Id, ["enforceWorkspace"] = true,
                ["workspaceMinX"] = 500, ["workspaceMaxX"] = 600, ["workspaceMinY"] = 200, ["workspaceMaxY"] = 300
            }), target: target));
        Assert.Contains("workspaceOutOfBounds", bounds.Message);
        Assert.Equal(0, adapter.SendCalls);
        Assert.Equal(0, adapter.MoveCalls);

        var frame = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new RobotExecuteTargetNode(robots),
            Def("robot.executeTarget", new()
            {
                ["robotId"] = adapter.Id, ["enforceWorkspace"] = true,
                ["workspaceMinX"] = 0, ["workspaceMaxX"] = 100, ["workspaceMinY"] = 0, ["workspaceMaxY"] = 100
            }), target: target with { Frame = "Camera" }));
        Assert.Contains("workspaceFrameMismatch", frame.Message);
        Assert.Equal(0, adapter.SendCalls);
    }

    [Fact]
    public async Task Handshake_ExecuteTimeoutNeverResendsAndFinalStateIsReported()
    {
        await using var robots = new RobotManager();
        var adapter = new BusyRobotAdapter();
        robots.Register(adapter);
        var policy = new RobotCommandPolicy(TimeoutMs: 50, MaxRetries: 3, RetryDelayMs: 0, WaitForComplete: true, AutoAck: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => robots.ExecuteHandshakeAsync(
            adapter.Id, new VisionRobotTarget2D(1, 2, 0, "RobotBase", "mm", "Test", "Manual"), policy));

        Assert.Equal(1, adapter.SendCalls);
        Assert.Equal(1, adapter.MoveCalls);
        Assert.Contains("NOT resent", error.Message);
        Assert.Contains("FinalState=Ready", error.Message);
    }

    [Fact]
    public async Task Handshake_ErrorIsNotAcknowledgedOrRetried()
    {
        await using var robots = new RobotManager();
        var adapter = new BusyRobotAdapter { ErrorOnMove = true };
        robots.Register(adapter);
        var policy = new RobotCommandPolicy(TimeoutMs: 500, MaxRetries: 3, RetryDelayMs: 0, WaitForComplete: true, AutoAck: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => robots.ExecuteHandshakeAsync(
            adapter.Id, new VisionRobotTarget2D(1, 2, 0, "RobotBase", "mm", "Test", "Manual"), policy));

        Assert.Equal(0, adapter.AckCalls);
        Assert.Equal(1, adapter.MoveCalls);
        Assert.Contains("Error", error.Message);
    }

    [Fact]
    public async Task Guidance_RejectsFrameAndSourceMismatchBeforeTarget()
    {
        var pose = new VisionCoordinatePose2D(1, 2, 0, "RobotBase", "mm");
        var frameMismatch = Def("robot.guidance2d", new() { ["frame"] = "Camera" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RobotGuidance2DNode(), frameMismatch, pose));
        var sourceMismatch = Def("robot.guidance2d", new() { ["guidanceMode"] = "EyeInHand", ["poseSource"] = "EyeToHand" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RobotGuidance2DNode(), sourceMismatch, pose));
    }

    [Fact]
    public async Task Guidance_CameraSourceRequiresCalibrationOrTransformAsset()
    {
        // 相机来源的位姿进入 expectedFrame 依赖标定/变换资产：无依据时生成前拒绝。
        var pose = new VisionCoordinatePose2D(1, 2, 0, "RobotBase", "mm");
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RobotGuidance2DNode(),
            Def("robot.guidance2d", new() { ["poseSource"] = "EyeToHand" }), pose));
        Assert.Contains("calibrationRequired", missing.Message);

        var transformBound = await Run(new RobotGuidance2DNode(),
            Def("robot.guidance2d", new() { ["poseSource"] = "EyeToHand", ["transformAsset"] = "frame-tree-t2" }), pose);
        Assert.Equal("frame-tree-t2", transformBound.Outputs["transformAsset"].Require<string>("transformAsset"));
        Assert.Equal("bound", transformBound.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));

        var calibrationBound = await Run(new RobotGuidance2DNode(),
            Def("robot.guidance2d", new()
            {
                ["guidanceMode"] = "EyeInHand", ["poseSource"] = "EyeInHand",
                ["calibrationAsset"] = "hand-eye-1", ["calibrationVersion"] = "v2"
            }), pose);
        Assert.Equal("hand-eye-1", calibrationBound.Outputs["calibrationAsset"].Require<string>("calibrationAsset"));
        Assert.Equal("v2", calibrationBound.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
    }

    [Fact]
    public async Task Guidance_ManualSourceAndExpiredCalibration()
    {
        var pose = new VisionCoordinatePose2D(1, 2, 0, "RobotBase", "mm");
        // 位姿本就来自机器人坐标系/人工输入时没有帧变换依据要绑定。
        var manual = await Run(new RobotGuidance2DNode(),
            Def("robot.guidance2d", new() { ["guidanceMode"] = "Manual", ["poseSource"] = "RobotFrame" }), pose);
        Assert.Equal("notRequired", manual.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));

        var expired = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RobotGuidance2DNode(),
            Def("robot.guidance2d", new()
            {
                ["poseSource"] = "EyeToHand", ["calibrationAsset"] = "cal-1", ["calibrationVersion"] = "1",
                ["calibrationValidUntil"] = "2020-01-01T00:00:00Z"
            }), pose));
        Assert.Contains("calibrationExpired", expired.Message);
    }

    [Fact]
    public async Task J4Compensation_RejectsUnitFrameAndEccentricityViolations()
    {
        var target = new VisionRobotTarget2D(1, 2, 0, "RobotBase", "mm", "Test", "Manual");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new J4TcpCompensationNode(),
            Def("robot.j4TcpCompensation", new() { ["offsetUnit"] = "cm" }), target: target));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new J4TcpCompensationNode(),
            Def("robot.j4TcpCompensation", new() { ["offsetFrame"] = "Tool" }), target: target));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new J4TcpCompensationNode(),
            Def("robot.j4TcpCompensation", new() { ["tcpOffsetX"] = 10, ["maxEccentricity"] = 1 }), target: target));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new J4TcpCompensationNode(),
            Def("robot.j4TcpCompensation", new() { ["maxAngleDeg"] = 180 }), target: target with { RDeg = 350 }));
    }

    [Fact]
    public void Catalog_DeclaresNewSafetyContracts()
    {
        foreach (var type in new[] { "device.serialPort", "device.tcpRequest", "device.udpMessage" })
        {
            var item = BuiltInNodeCatalog.Require(type);
            Assert.Contains(item.Outputs, output => output.Name == "requestState");
            Assert.Contains(item.Outputs, output => output.Name == "sequence");
            Assert.Contains(item.Parameters, parameter => parameter.Name == "sequenceFormat");
        }
        Assert.Contains(BuiltInNodeCatalog.Require("device.writeTag").Outputs, output => output.Name == "confirmed");
        foreach (var output in new[] { "writeOutcome", "retryAllowed", "reconciliationRequired", "recoveryAction", "commandId" })
            Assert.Contains(BuiltInNodeCatalog.Require("device.writeTag").Outputs, item => item.Name == output);
        Assert.Contains(BuiltInNodeCatalog.Require("device.writeTag").Actions ?? [], action => action.Kind == NodeActionKind.DeviceWrite);
        Assert.Contains(BuiltInNodeCatalog.Require("robot.guidance2d").Parameters, parameter => parameter.Name == "poseSource");
        Assert.Contains(BuiltInNodeCatalog.Require("robot.guidance2d").Parameters, parameter => parameter.Name == "calibrationAsset");
        Assert.Contains(BuiltInNodeCatalog.Require("robot.guidance2d").Parameters, parameter => parameter.Name == "transformAsset");
        Assert.Contains(BuiltInNodeCatalog.Require("robot.j4TcpCompensation").Parameters, parameter => parameter.Name == "offsetUnit");
        // 序号必须能按固定相关字段定位；UDP 默认关联号，none 只能显式指定。
        Assert.Contains(BuiltInNodeCatalog.Require("device.tcpRequest").Parameters, parameter => parameter.Name == "responseSequenceOffset");
        Assert.NotEqual("none", Convert.ToString(
            BuiltInNodeCatalog.Require("device.udpMessage").Parameters.Single(parameter => parameter.Name == "sequenceFormat").DefaultValue));
    }

    private static NodeDefinition VisionNode(string deviceId, params (string Key, string Value)[] overrides)
    {
        var values = new Dictionary<string, object>
        {
            ["deviceId"] = deviceId, ["rTag"] = "", ["xValidTag"] = "validX", ["yValidTag"] = "validY", ["missingCoordinatePolicy"] = "skip"
        };
        foreach (var (key, value) in overrides) values[key] = value;
        return Def("device.writeVisionResult", values);
    }

    private static NodeDefinition Def(string type, Dictionary<string, object> values)
        => new("p0-test", type, null, null, values.ToDictionary(pair => pair.Key,
            pair => JsonSerializer.SerializeToElement(pair.Value, pair.Value.GetType())));

    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor executor, NodeDefinition node,
        VisionCoordinatePose2D? pose = null, VisionRobotTarget2D? target = null, bool coordinates = true, string? resultId = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["pass"] = VisionValue.Boolean(true)
        };
        if (resultId is { Length: > 0 }) inputs["resultId"] = VisionValue.String(resultId);
        if (coordinates)
        {
            inputs["x"] = VisionValue.Double(1);
            inputs["y"] = VisionValue.Double(2);
        }
        if (pose is { } p) inputs["pose"] = VisionValue.CoordinatePose(p);
        if (target is { } t) inputs["target"] = VisionValue.RobotTarget(t);
        return await executor.ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private sealed class MemorySequenceStore : IDeviceResultSequenceStore
    {
        private readonly Dictionary<string, long> _byKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _next = new(StringComparer.Ordinal);

        public Task<DeviceResultSequenceAllocation> AllocateAsync(
            string scope, string? idempotencyKey, long? requestedSequence, CancellationToken cancellationToken = default)
        {
            if (idempotencyKey is not null)
            {
                var key = $"{scope}|{idempotencyKey}";
                if (_byKey.TryGetValue(key, out var existing))
                    return Task.FromResult(new DeviceResultSequenceAllocation(existing, Reused: true));
                var allocated = requestedSequence ?? Next(scope);
                _byKey[key] = allocated;
                return Task.FromResult(new DeviceResultSequenceAllocation(allocated, Reused: false));
            }
            return Task.FromResult(new DeviceResultSequenceAllocation(requestedSequence ?? Next(scope), Reused: false));
        }

        private long Next(string scope)
        {
            var next = _next.GetValueOrDefault(scope) + 1;
            _next[scope] = next;
            return next;
        }
    }

    private sealed class P0DeviceDriver : IDeviceDriver
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);
        private DeviceConnectionState _state;
        public P0DeviceDriver(IReadOnlyList<DeviceTagDefinition> tags) => Tags = tags;
        public static P0DeviceDriver Vision() => new(
        [
            new("resultReady", "Ready", "0", DeviceTagDataType.Boolean, true),
            new("resultOk", "OK", "0", DeviceTagDataType.Boolean, true),
            new("resultX", "X", "0", DeviceTagDataType.Double, true),
            new("resultY", "Y", "0", DeviceTagDataType.Double, true),
            new("validX", "Valid X", "0", DeviceTagDataType.Boolean, true),
            new("validY", "Valid Y", "0", DeviceTagDataType.Boolean, true),
            new("resultSeq", "Result Sequence", "0", DeviceTagDataType.Integer, true)
        ]);
        public string Id => "p0-device";
        public string Name => "P0 Device";
        public string Vendor => "Test";
        public string Model => "Test";
        public string Driver => "Test";
        public string Protocol => "Test";
        public string Endpoint => "Test";
        public DeviceConnectionState ConnectionState => _state;
        public string? Error => null;
        public DeviceDriverCapabilities Capabilities => new();
        public IReadOnlyList<DeviceTagDefinition> Tags { get; }
        public object? ReadValue { get; set; }
        public Func<string, bool>? FailWrites { get; set; }
        public List<(string TagId, object? Value)> Writes { get; } = [];
        public Task ConnectAsync(CancellationToken cancellationToken = default) { _state = DeviceConnectionState.Connected; return Task.CompletedTask; }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) { _state = DeviceConnectionState.Disconnected; return Task.CompletedTask; }
        public Task<DeviceTagSample> ReadAsync(string tagId, CancellationToken cancellationToken = default)
        {
            var tag = Tags.Single(item => item.Id == tagId);
            var value = ReadValue ?? _values.GetValueOrDefault(tagId);
            return Task.FromResult(new DeviceTagSample(Id, tagId, tag.DataType, value, DeviceTagQuality.Good, DateTimeOffset.UtcNow));
        }
        public Task WriteAsync(string tagId, object? value, CancellationToken cancellationToken = default)
        {
            if (FailWrites?.Invoke(tagId) == true) throw new InvalidOperationException("injected write failure");
            Writes.Add((tagId, value));
            _values[tagId] = value;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ReadTag_RetriesTransientFailureAndEnforcesTimeoutMs()
    {
        var flaky = new FlakyReadDriver(failReadsBeforeSuccess: 1);
        await using var devices = new DeviceManager();
        devices.Register(flaky);
        var node = new DeviceReadTagNode(devices);

        var ok = await node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            Def("device.readTag", new() { ["deviceId"] = flaky.Id, ["tagId"] = "trigger", ["retryPolicy"] = "once", ["timeoutMs"] = 5000 }),
            CancellationToken.None);
        Assert.Equal(2L, ok.Outputs["attemptCount"].Require<long>("attemptCount"));
        Assert.Equal("ok", ok.Outputs["textValue"].Require<string>("textValue"));

        flaky.DelayReadMs = 300;
        await Assert.ThrowsAsync<TimeoutException>(() => node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            Def("device.readTag", new() { ["deviceId"] = flaky.Id, ["tagId"] = "trigger", ["fresh"] = true, ["timeoutMs"] = 50 }),
            CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task WriteTag_SuppressesRetryWithoutOptIn_AndNeverRetriesDispatchedWrites()
    {
        var driver = new P0DeviceDriver([new("status", "Status", "0", DeviceTagDataType.Integer, true)]);
        await using var devices = new DeviceManager();
        devices.Register(driver);
        var node = new DeviceWriteTagNode(devices);

        var suppressed = await node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            Def("device.writeTag", new() { ["deviceId"] = driver.Id, ["tagId"] = "status", ["fallbackValue"] = "1", ["valueType"] = "Integer", ["retryPolicy"] = "once" }),
            CancellationToken.None);
        Assert.Equal(1L, suppressed.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Contains("\"retrySuppressed\":true", suppressed.Outputs["diagnostics"].Require<string>("diagnostics"));

        driver.Writes.Clear();
        driver.FailWrites = _ => true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            Def("device.writeTag", new() { ["deviceId"] = driver.Id, ["tagId"] = "status", ["fallbackValue"] = "1", ["valueType"] = "Integer", ["retryPolicy"] = "backoff", ["allowWriteRetry"] = true }),
            CancellationToken.None).AsTask());
        Assert.Empty(driver.Writes);
    }

    private sealed class FlakyReadDriver(int failReadsBeforeSuccess) : IDeviceDriver
    {
        private int _reads;
        private DeviceConnectionState _state = DeviceConnectionState.Connected;
        public int DelayReadMs { get; set; }
        public string Id => "flaky-device";
        public string Name => "Flaky";
        public string Vendor => "Test";
        public string Model => "Test";
        public string Driver => "Test";
        public string Protocol => "Test";
        public string Endpoint => "Test";
        public DeviceConnectionState ConnectionState => _state;
        public string? Error => null;
        public DeviceDriverCapabilities Capabilities => new();
        public IReadOnlyList<DeviceTagDefinition> Tags { get; } = [new("trigger", "Trigger", "", DeviceTagDataType.String, true)];
        public Task ConnectAsync(CancellationToken cancellationToken = default) { _state = DeviceConnectionState.Connected; return Task.CompletedTask; }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) { _state = DeviceConnectionState.Disconnected; return Task.CompletedTask; }
        public async Task<DeviceTagSample> ReadAsync(string tagId, CancellationToken cancellationToken = default)
        {
            if (DelayReadMs > 0) await Task.Delay(DelayReadMs, cancellationToken);
            if (++_reads <= failReadsBeforeSuccess) throw new IOException("transient read error");
            return new DeviceTagSample(Id, tagId, DeviceTagDataType.String, "ok", DeviceTagQuality.Good, DateTimeOffset.UtcNow);
        }
        public Task WriteAsync(string tagId, object? value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BusyRobotAdapter : IRobot2DAdapter
    {
        private long _commandId;
        private bool _busy;
        private bool _error;
        private RobotHandshakeSignals _signals = RobotHandshakeSignals.Empty;
        public string Id => "p0-robot";
        public string Name => "P0 Robot";
        public string Vendor => "Test";
        public string Model => "Test";
        public string Driver => "Test";
        public string BaseFrame => "RobotBase";
        public string Unit => "mm";
        public RobotCapabilities Capabilities { get; set; } = new();
        public int SendCalls { get; private set; }
        public int MoveCalls { get; private set; }
        public int AckCalls { get; private set; }
        public bool ErrorOnMove { get; init; }
        public RobotDescriptor Snapshot() => new(Id, Name, Vendor, Model, Driver, BaseFrame, Unit,
            RobotConnectionState.Connected, _error ? RobotHandshakeState.Faulted : _busy ? RobotHandshakeState.Executing : RobotHandshakeState.Ready,
            _signals, new VisionCoordinatePose2D(0, 0, 0, BaseFrame, Unit), null, _commandId, _busy, false,
            _error ? "injected error" : null, new RobotRuntimeSettings(), Capabilities, DateTimeOffset.UtcNow);
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplySettingsAsync(RobotRuntimeSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<RobotCommandReceipt> SendTargetAsync(VisionRobotTarget2D target, CancellationToken cancellationToken = default)
        {
            SendCalls++;
            _commandId++;
            _signals = _signals with { TargetReady = true, CommandId = _commandId };
            return Task.FromResult(new RobotCommandReceipt(_commandId, Id, target, RobotHandshakeState.TargetAccepted, DateTimeOffset.UtcNow));
        }
        public Task<RobotCommandReceipt> MoveToAsync(VisionRobotTarget2D target, CancellationToken cancellationToken = default)
        {
            MoveCalls++;
            _busy = !ErrorOnMove;
            _error = ErrorOnMove;
            _signals = _signals with { Execute = true, Busy = _busy, Error = _error, ErrorCode = _error ? "injected" : null };
            return Task.FromResult(new RobotCommandReceipt(_commandId, Id, target, _error ? RobotHandshakeState.Faulted : RobotHandshakeState.Executing, DateTimeOffset.UtcNow));
        }
        public Task AcknowledgeAsync(long commandId, CancellationToken cancellationToken = default) { AckCalls++; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            _busy = false;
            _signals = _signals with { Execute = false, Busy = false };
            return Task.CompletedTask;
        }
        public Task ResetFaultAsync(CancellationToken cancellationToken = default) { _error = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
