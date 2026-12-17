using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class AcquireImageImprovementTests
{
    private static NodeDefinition Def(string json)
        => new("acquire", "image.acquire", "Acquire", null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Context() => new(new Dictionary<string, VisionValue>());

    [Fact]
    public async Task LatestFrameAgeGate_RejectsStaleFrame_AndZeroKeepsLegacyBehaviour()
    {
        var device = new TestCamera(
            "stale-cam",
            new CameraSettings(TargetFps: 50, TriggerMode: CameraTriggerMode.Continuous),
            timestamp: () => DateTimeOffset.UtcNow.AddSeconds(-5));
        await using var manager = new CameraManager();
        manager.Register(device);
        await manager.StartAsync(device.Id);
        await WaitUntilAsync(() => manager.GetLatestSequence(device.Id) > 0);
        var node = new AcquireImageNode(manager);

        var stale = await Assert.ThrowsAsync<InvalidOperationException>(() => node.ExecuteAsync(
            Context(),
            Def("""{"cameraId":"stale-cam","frameMode":"Latest","timeoutMs":500,"maxFrameAgeMs":1000}"""),
            CancellationToken.None).AsTask());
        Assert.Contains("maxFrameAgeMs=1000", stale.Message);
        Assert.Contains("stale frame rejected", stale.Message);

        // Default 0 keeps the historical behaviour: reuse the latest frame without an age gate.
        var legacy = await node.ExecuteAsync(
            Context(),
            Def("""{"cameraId":"stale-cam","frameMode":"Latest","timeoutMs":500}"""),
            CancellationToken.None);
        using var legacyImage = legacy.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(8, legacyImage.Width);

        // Triggered captures wait for a newer sequence, so the Latest reuse gate is not applied.
        var triggered = await node.ExecuteAsync(
            Context(),
            Def("""{"cameraId":"stale-cam","frameMode":"Latest","triggerBeforeGrab":true,"timeoutMs":500,"maxFrameAgeMs":1000}"""),
            CancellationToken.None);
        using var triggeredImage = triggered.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(8, triggeredImage.Width);
    }

    [Fact]
    public async Task LatestFrameAgeGate_AcceptsFreshFrame_AndReportsFrameAge()
    {
        var device = new TestCamera(
            "fresh-cam",
            new CameraSettings(TargetFps: 50, TriggerMode: CameraTriggerMode.Continuous),
            timestamp: () => DateTimeOffset.UtcNow);
        await using var manager = new CameraManager();
        manager.Register(device);
        await manager.StartAsync(device.Id);
        await WaitUntilAsync(() => manager.GetLatestSequence(device.Id) > 0);
        var node = new AcquireImageNode(manager);

        var result = await node.ExecuteAsync(
            Context(),
            Def("""{"cameraId":"fresh-cam","frameMode":"Latest","timeoutMs":500,"maxFrameAgeMs":1000}"""),
            CancellationToken.None);
        using var image = result.Outputs["image"].Require<VisionImage>("image");
        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"maxFrameAgeMs\":1000", diagnostics);
        Assert.Contains("\"frameAgeMs\":", diagnostics);
        Assert.False(result.Outputs.ContainsKey("triggerToFrameMs"));
    }

    [Fact]
    public async Task TriggeredAcquire_OutputsNumericTriggerToFrameLatency()
    {
        var device = new TestCamera(
            "trigger-cam",
            new CameraSettings(TargetFps: 10, TriggerMode: CameraTriggerMode.Software),
            delayMs: 15);
        await using var manager = new CameraManager();
        manager.Register(device);
        var node = new AcquireImageNode(manager);

        var result = await node.ExecuteAsync(
            Context(),
            Def("""{"cameraId":"trigger-cam","frameMode":"Latest","triggerBeforeGrab":true,"timeoutMs":1000,"autoStart":true}"""),
            CancellationToken.None);
        using var image = result.Outputs["image"].Require<VisionImage>("image");
        var latencyPort = result.Outputs["triggerToFrameMs"];
        Assert.Equal(VisionDataType.Double, latencyPort.Type);
        var latency = latencyPort.Require<double>("triggerToFrameMs");
        Assert.True(double.IsFinite(latency));
        Assert.True(latency >= 0d);
    }

    [Fact]
    public async Task SettingsFailure_RecordsRollbackResultsSeparately_AndRestoresDevice()
    {
        var device = new TestCamera(
            "rollback-cam",
            new CameraSettings(ExposureUs: 5000, GainDb: 0, TargetFps: 10, TriggerMode: CameraTriggerMode.Continuous),
            reject: settings => settings.GainDb > 0);
        await using var manager = new CameraManager();
        manager.Register(device);
        var node = new AcquireImageNode(manager);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => node.ExecuteAsync(
            Context(),
            Def("""{"cameraId":"rollback-cam","exposureUs":8000,"gainDb":12,"autoStart":false}"""),
            CancellationToken.None).AsTask());

        Assert.Contains("rejected gainDb=12", error.Message);
        Assert.Contains("exposureUs=restored (original 5000)", error.Message);
        Assert.Contains("gainDb=restored (original 0)", error.Message);
        Assert.Contains("No frame was acquired.", error.Message);
        Assert.Equal(5000, device.Settings.ExposureUs);
        Assert.Equal(0, device.Settings.GainDb);
    }

    [Fact]
    public async Task SettingsFailure_WhenCombinedRollbackFails_RecordsExposureFailureAndGainRestore()
    {
        var device = new TestCamera(
            "rollback-fail-cam",
            new CameraSettings(ExposureUs: 5000, GainDb: 0, TargetFps: 10, TriggerMode: CameraTriggerMode.Continuous),
            reject: settings => settings.GainDb > 0 || (settings.ExposureUs == 5000 && settings.GainDb == 0));
        await using var manager = new CameraManager();
        manager.Register(device);
        var node = new AcquireImageNode(manager);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => node.ExecuteAsync(
            Context(),
            Def("""{"cameraId":"rollback-fail-cam","exposureUs":8000,"gainDb":12,"autoStart":false}"""),
            CancellationToken.None).AsTask());

        Assert.Contains("exposureUs=failed (original 5000:", error.Message);
        Assert.Contains("gainDb=restored (original 0)", error.Message);
        Assert.Equal(8000, device.Settings.ExposureUs);
        Assert.Equal(0, device.Settings.GainDb);
    }

    [Fact]
    public void Catalog_DeclaresFrameAgeGateAndTriggerLatencyPort()
    {
        var item = BuiltInNodeCatalog.Require("image.acquire");
        var port = Assert.Single(item.Outputs, output => output.Name == "triggerToFrameMs");
        Assert.Equal(VisionDataType.Double, port.DataType);
        Assert.False(port.Required);
        var parameter = Assert.Single(item.Parameters, parameter => parameter.Name == "maxFrameAgeMs");
        Assert.Equal(0d, Convert.ToDouble(parameter.DefaultValue));
        Assert.Equal(0d, parameter.Min);
        Assert.NotNull(parameter.Description);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Condition was not reached by the test deadline.");
            await Task.Delay(10);
        }
    }

    private sealed class TestCamera(
        string id,
        CameraSettings? settings = null,
        Func<DateTimeOffset>? timestamp = null,
        Func<CameraSettings, bool>? reject = null,
        int delayMs = 0) : ICameraDevice
    {
        private long _frames;
        private int _applyCalls;

        public string Id { get; } = id;
        public string Name => "Test Camera";
        public string Driver => "test";
        public string? Source => null;
        public CameraState State { get; private set; } = CameraState.Closed;
        public long FramesCaptured => Interlocked.Read(ref _frames);
        public string? LastError => null;
        public CameraSettings Settings { get; private set; } = settings ?? new CameraSettings();
        public CameraCapabilities Capabilities { get; } = new();
        public int ApplyCalls => Volatile.Read(ref _applyCalls);

        public Task OpenAsync(CancellationToken cancellationToken = default) { State = CameraState.Open; return Task.CompletedTask; }
        public Task CloseAsync(CancellationToken cancellationToken = default) { State = CameraState.Closed; return Task.CompletedTask; }
        public Task StartAsync(CancellationToken cancellationToken = default) { State = CameraState.Streaming; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken = default) { if (State != CameraState.Closed) State = CameraState.Open; return Task.CompletedTask; }

        public Task ApplySettingsAsync(CameraSettings settings, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _applyCalls);
            if (reject?.Invoke(settings) == true) throw new InvalidOperationException("simulated device rejection");
            Settings = settings.Normalize();
            return Task.CompletedTask;
        }

        public Task ExecuteSoftwareTriggerAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async ValueTask<VisionFrame> GrabAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (delayMs > 0) await Task.Delay(delayMs, cancellationToken);
            var sequence = Interlocked.Increment(ref _frames);
            var frameTimestamp = timestamp?.Invoke() ?? DateTimeOffset.UtcNow;
            return new VisionFrame(Id, sequence, frameTimestamp, new Mat(8, 8, MatType.CV_8UC1, Scalar.All(1)), "Mono8");
        }

        public ValueTask DisposeAsync()
        {
            State = CameraState.Closed;
            return ValueTask.CompletedTask;
        }
    }
}
