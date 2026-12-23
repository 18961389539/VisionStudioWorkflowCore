using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using VisionStudio.Api.Optical;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 2026-12-23 复查问题 4 回归：手动调焦未确认前不得采图/评分/写入最佳试验；
/// 确认后丢弃旧缓冲帧、等待稳定并只产生一次有效试验；恢复基线必须核对回读且独立超时；
/// 全部候选违反约束时不得推荐或留用。
/// </summary>
public sealed class OpticalManualDebugSessionTests
{
    [Fact]
    public async Task ManualStep_PausesWithoutCaptureHistoryOrBestTrial()
    {
        var camera = new FixedFrameCamera("optical-cam-manual");
        var focus = new ManualFocusActuator("focus-manual-test", initialPositionMm: 25.0);
        using var factory = CreateFactory();
        RegisterDevices(factory, camera, focus);
        using var client = factory.CreateClient();

        var started = await StartSessionAsync(client, camera.Id, focus.Id);
        var sessionId = started["sessionId"]!.GetValue<string>();

        var evaluate = await client.PostAsJsonAsync($"/api/optical-tuning/sessions/{sessionId}/evaluate", new
        {
            stage = "Focus",
            config = new
            {
                exposureUs = 5000,
                gainDb = 0,
                lightChannels = Array.Empty<object>(),
                focusPositionMm = 30.0
            }
        });
        Assert.Equal(HttpStatusCode.OK, evaluate.StatusCode);
        var outcome = JsonNode.Parse(await evaluate.Content.ReadAsStringAsync())!;

        Assert.True(outcome["requiresManualAction"]!.GetValue<bool>());
        Assert.Null(outcome["trial"]);
        Assert.Contains("30.00", outcome["manualActionPrompt"]!.GetValue<string>());
        Assert.Equal(30.0, outcome["pendingConfig"]!["focusPositionMm"]!.GetValue<double>());

        var session = outcome["session"]!;
        Assert.Equal("AwaitingManualConfirmation", session["status"]!.GetValue<string>());
        Assert.Empty(session["history"]!.AsArray());
        Assert.Null(session["bestTrial"]);
        Assert.Equal(0, camera.FramesCaptured);
        Assert.Equal(25.0, session["hardwareReadback"]!["focusPositionMm"]!.GetValue<double>());
    }

    [Fact]
    public async Task ManualConfirmation_DiscardsBufferedFrames_AndRecordsExactlyOneTrial()
    {
        var camera = new FixedFrameCamera("optical-cam-confirm", frameValue: 0);
        var focus = new ManualFocusActuator("focus-manual-confirm", initialPositionMm: 25.0);
        using var factory = CreateFactory();
        RegisterDevices(factory, camera, focus);
        using var client = factory.CreateClient();

        var started = await StartSessionAsync(client, camera.Id, focus.Id);
        var sessionId = started["sessionId"]!.GetValue<string>();

        // 先跑一次正常评估，让相机采集线程进入活跃状态（后续确认必须丢弃旧缓冲）。
        var first = await client.PostAsJsonAsync($"/api/optical-tuning/sessions/{sessionId}/evaluate", new
        {
            stage = "Exposure",
            config = new { exposureUs = 5000, gainDb = 0, lightChannels = Array.Empty<object>() }
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstOutcome = JsonNode.Parse(await first.Content.ReadAsStringAsync())!;
        Assert.NotNull(firstOutcome["trial"]);
        Assert.Single(firstOutcome["session"]!["history"]!.AsArray());
        Assert.False(firstOutcome["trial"]!["evaluation"]!["passesConstraints"]!.GetValue<bool>());
        Assert.Null(firstOutcome["session"]!["bestTrial"]);

        // 手动对焦候选：暂停，不采图也不写历史。
        var paused = await client.PostAsJsonAsync($"/api/optical-tuning/sessions/{sessionId}/evaluate", new
        {
            stage = "Focus",
            config = new
            {
                exposureUs = 5000,
                gainDb = 0,
                lightChannels = Array.Empty<object>(),
                focusPositionMm = 30.0
            }
        });
        Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
        var pausedOutcome = JsonNode.Parse(await paused.Content.ReadAsStringAsync())!;
        Assert.True(pausedOutcome["requiresManualAction"]!.GetValue<bool>());
        Assert.Single(pausedOutcome["session"]!["history"]!.AsArray());

        // 人工调节完成后画面变为合格亮度；确认时先停止采集丢弃旧帧，再等待稳定重新拍摄。
        camera.FrameValue = 128;
        var stopsBeforeConfirm = camera.StopCalls;
        var confirm = await client.PostAsJsonAsync($"/api/optical-tuning/sessions/{sessionId}/confirm-manual", new { });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var confirmed = JsonNode.Parse(await confirm.Content.ReadAsStringAsync())!;

        Assert.True(camera.StopCalls > stopsBeforeConfirm, "confirm must stop acquisition to discard stale buffered frames");
        Assert.Equal("Authorized", confirmed["status"]!.GetValue<string>());
        Assert.Null(confirmed["pendingManualPrompt"]);
        Assert.Null(confirmed["pendingConfig"]);
        Assert.Equal(2, confirmed["history"]!.AsArray().Count);
        Assert.NotNull(confirmed["bestTrial"]);
        Assert.True(confirmed["bestTrial"]!["evaluation"]!["passesConstraints"]!.GetValue<bool>());
        Assert.Equal(30.0, confirmed["bestTrial"]!["config"]!["focusPositionMm"]!.GetValue<double>());
        Assert.False(confirmed["bestTrial"]!["requiresManualAction"]!.GetValue<bool>());
        Assert.Equal(30.0, confirmed["hardwareReadback"]!["focusPositionMm"]!.GetValue<double>());

        // 重复确认不得再产生第二条有效试验。
        var duplicate = await client.PostAsJsonAsync($"/api/optical-tuning/sessions/{sessionId}/confirm-manual", new { });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var after = await client.GetFromJsonAsync<JsonObject>($"/api/optical-tuning/sessions/{sessionId}");
        Assert.NotNull(after);
        Assert.Equal(2, after!["history"]!.AsArray().Count);
    }

    [Fact]
    public async Task RestoreBaseline_FailingDevice_DoesNotReportRestored()
    {
        var camera = new FixedFrameCamera("optical-cam-restore-fail");
        var focus = new ControllableFocusActuator("focus-restore-fail", initialPositionMm: 25.0);
        using var factory = CreateFactory();
        RegisterDevices(factory, camera, focus);
        using var client = factory.CreateClient();

        var started = await StartSessionAsync(client, camera.Id, focus.Id);
        var sessionId = started["sessionId"]!.GetValue<string>();

        var apply = await client.PostAsJsonAsync($"/api/optical-tuning/sessions/{sessionId}/evaluate", new
        {
            stage = "Focus",
            config = new
            {
                exposureUs = 5000,
                gainDb = 0,
                lightChannels = Array.Empty<object>(),
                focusPositionMm = 30.0
            }
        });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);

        focus.FailMove = true;
        var restore = await client.PostAsync($"/api/optical-tuning/sessions/{sessionId}/restore-baseline", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, restore.StatusCode);

        var session = await client.GetFromJsonAsync<JsonObject>($"/api/optical-tuning/sessions/{sessionId}");
        Assert.NotNull(session);
        Assert.False(session!["baselineRestored"]!.GetValue<bool>());
        Assert.Equal("BaselineRestoreFailed", session["status"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(session["lastError"]?.GetValue<string>()));
    }

    [Fact]
    public async Task RestoreBaseline_ReadbackMismatch_DoesNotReportRestored()
    {
        var camera = new FixedFrameCamera("optical-cam-restore-readback");
        var focus = new ControllableFocusActuator("focus-restore-readback", initialPositionMm: 25.0);
        using var factory = CreateFactory();
        RegisterDevices(factory, camera, focus);
        using var client = factory.CreateClient();

        var started = await StartSessionAsync(client, camera.Id, focus.Id);
        var sessionId = started["sessionId"]!.GetValue<string>();

        var apply = await client.PostAsJsonAsync($"/api/optical-tuning/sessions/{sessionId}/evaluate", new
        {
            stage = "Focus",
            config = new
            {
                exposureUs = 5000,
                gainDb = 0,
                lightChannels = Array.Empty<object>(),
                focusPositionMm = 30.0
            }
        });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);

        focus.ReportedPositionOverride = 45.0;
        var restore = await client.PostAsync($"/api/optical-tuning/sessions/{sessionId}/restore-baseline", null);
        Assert.Equal(HttpStatusCode.Conflict, restore.StatusCode);

        var session = await client.GetFromJsonAsync<JsonObject>($"/api/optical-tuning/sessions/{sessionId}");
        Assert.NotNull(session);
        Assert.False(session!["baselineRestored"]!.GetValue<bool>());
        Assert.Equal("BaselineRestoreFailed", session["status"]!.GetValue<string>());
        var body = await restore.Content.ReadAsStringAsync();
        Assert.Contains("readback", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RestoreBaseline_UsesIndependentTimeout_AndDoesNotReportRestored()
    {
        var camera = new FixedFrameCamera("optical-cam-restore-timeout");
        var focus = new ControllableFocusActuator("focus-restore-timeout", initialPositionMm: 25.0);
        using var factory = CreateFactory(restoreTimeoutMs: 150);
        RegisterDevices(factory, camera, focus);
        using var client = factory.CreateClient();

        var started = await StartSessionAsync(client, camera.Id, focus.Id);
        var sessionId = started["sessionId"]!.GetValue<string>();

        focus.BlockMove = true;
        var restore = await client.PostAsync($"/api/optical-tuning/sessions/{sessionId}/restore-baseline", null)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, restore.StatusCode);

        var session = await client.GetFromJsonAsync<JsonObject>($"/api/optical-tuning/sessions/{sessionId}");
        Assert.NotNull(session);
        Assert.False(session!["baselineRestored"]!.GetValue<bool>());
        Assert.Equal("BaselineRestoreFailed", session["status"]!.GetValue<string>());
        Assert.Contains("timed out", session["lastError"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RestoreBaseline_VerifiedReadback_MarksRestored()
    {
        var camera = new FixedFrameCamera("optical-cam-restore-ok");
        var focus = new ControllableFocusActuator("focus-restore-ok", initialPositionMm: 25.0);
        using var factory = CreateFactory();
        RegisterDevices(factory, camera, focus);
        using var client = factory.CreateClient();

        var started = await StartSessionAsync(client, camera.Id, focus.Id);
        var sessionId = started["sessionId"]!.GetValue<string>();

        var apply = await client.PostAsJsonAsync($"/api/optical-tuning/sessions/{sessionId}/evaluate", new
        {
            stage = "Focus",
            config = new
            {
                exposureUs = 5000,
                gainDb = 0,
                lightChannels = Array.Empty<object>(),
                focusPositionMm = 30.0
            }
        });
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);

        var restore = await client.PostAsync($"/api/optical-tuning/sessions/{sessionId}/restore-baseline", null);
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        var session = JsonNode.Parse(await restore.Content.ReadAsStringAsync())!;
        Assert.True(session["baselineRestored"]!.GetValue<bool>());
        Assert.Equal("BaselineRestored", session["status"]!.GetValue<string>());
        Assert.Equal(25.0, session["hardwareReadback"]!["focusPositionMm"]!.GetValue<double>());
        Assert.Null(session["lastError"]);
    }

    [Fact]
    public async Task AutoTune_AllCandidatesViolateConstraints_DoesNotRecommendOrFinalVerify()
    {
        var camera = new FixedFrameCamera("optical-cam-dark", frameValue: 0);
        using var factory = CreateFactory();
        RegisterDevices(factory, camera, focus: null);
        using var client = factory.CreateClient();

        var started = await StartSessionAsync(client, camera.Id, focusId: null);
        var sessionId = started["sessionId"]!.GetValue<string>();

        var optimize = await client.PostAsJsonAsync($"/api/optical-tuning/sessions/{sessionId}/auto-optimize", new
        {
            optimizeExposure = true,
            optimizeGain = false,
            optimizeLightIntensity = false,
            optimizeLightCombination = false,
            optimizeFocus = false,
            optimizePolarization = false,
            optimizeMultiExposure = false,
            minExposureUs = 100,
            maxExposureUs = 2000
        });
        Assert.Equal(HttpStatusCode.OK, optimize.StatusCode);
        var result = JsonNode.Parse(await optimize.Content.ReadAsStringAsync())!;

        Assert.Null(result["bestTrial"]);
        var history = result["session"]!["history"]!.AsArray();
        Assert.NotEmpty(history);
        Assert.Null(result["session"]!["bestTrial"]);
        Assert.All(history, row =>
        {
            Assert.False(row!["evaluation"]!["passesConstraints"]!.GetValue<bool>());
            Assert.False(row["isBest"]!.GetValue<bool>());
            Assert.NotEqual("FinalVerify", row["stage"]!.GetValue<string>());
        });
    }

    private static WebApplicationFactory<Program> CreateFactory(int? restoreTimeoutMs = null)
        => new StorageVisionStudioApiFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OpticalTuning:OperationTimeoutMs", "5000");
            builder.UseSetting("OpticalTuning:RestoreTimeoutMs", (restoreTimeoutMs ?? 5000).ToString());
            builder.UseSetting("OpticalTuning:StabilizationDelayMs", "10");
        });

    private static void RegisterDevices(
        WebApplicationFactory<Program> factory,
        FixedFrameCamera camera,
        IFocusActuatorDevice? focus)
    {
        factory.Services.GetRequiredService<CameraManager>().Register(camera);
        if (focus is not null)
            factory.Services.GetRequiredService<OpticalActuatorRegistry>().RegisterFocus(focus);
    }

    private static async Task<JsonNode> StartSessionAsync(HttpClient client, string cameraId, string? focusId)
    {
        var response = await client.PostAsJsonAsync("/api/optical-tuning/sessions", new
        {
            cameraId,
            lightControllerId = (string?)null,
            focusActuatorId = focusId,
            polarizerId = (string?)null
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private sealed class FixedFrameCamera : ICameraDevice
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private long _sequence;
        private int _stopCalls;
        private int _startCalls;
        private CameraState _state = CameraState.Closed;
        private CameraSettings _settings = new(ExposureUs: 5000, GainDb: 0, TriggerMode: CameraTriggerMode.Continuous);

        public FixedFrameCamera(string id, int frameValue = 128)
        {
            Id = id;
            FrameValue = frameValue;
        }

        public string Id { get; }
        public string Name => Id;
        public string Driver => "test-fixed-frame";
        public string? Source => null;
        public CameraState State => _state;
        public long FramesCaptured => Interlocked.Read(ref _sequence);
        public string? LastError => null;
        public CameraSettings Settings => _settings;
        public CameraCapabilities Capabilities { get; } = new();
        public int FrameValue { get; set; }
        public int StopCalls => Volatile.Read(ref _stopCalls);
        public int StartCalls => Volatile.Read(ref _startCalls);

        public async Task OpenAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_state is CameraState.Closed or CameraState.Faulted) _state = CameraState.Open;
            }
            finally { _gate.Release(); }
        }

        public async Task CloseAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { _state = CameraState.Closed; }
            finally { _gate.Release(); }
        }

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            await OpenAsync(cancellationToken);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                Interlocked.Increment(ref _startCalls);
                _state = CameraState.Streaming;
            }
            finally { _gate.Release(); }
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                Interlocked.Increment(ref _stopCalls);
                if (_state == CameraState.Streaming) _state = CameraState.Open;
            }
            finally { _gate.Release(); }
        }

        public async Task ApplySettingsAsync(CameraSettings settings, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { _settings = settings.Normalize(); }
            finally { _gate.Release(); }
        }

        public Task ExecuteSoftwareTriggerAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public async ValueTask<VisionFrame> GrabAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_state == CameraState.Closed) throw new InvalidOperationException($"Camera '{Id}' is closed.");
                await Task.Delay(2, cancellationToken);
                var sequence = Interlocked.Increment(ref _sequence);
                var image = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(FrameValue));
                return new VisionFrame(Id, sequence, DateTimeOffset.UtcNow, image, "Mono8");
            }
            finally { _gate.Release(); }
        }

        public ValueTask DisposeAsync()
        {
            _gate.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ManualFocusActuator : IFocusActuatorDevice
    {
        private bool _connected;
        private double _positionMm;

        public ManualFocusActuator(string id, double initialPositionMm)
        {
            Id = id;
            _positionMm = initialPositionMm;
        }

        public string Id { get; }
        public string Name => Id;
        public bool IsConnected => _connected;
        public bool IsMotorized => false;
        public double MinPositionMm => 0;
        public double MaxPositionMm => 50;

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            _connected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _connected = false;
            return Task.CompletedTask;
        }

        public Task MoveToAsync(double positionMm, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Manual focus cannot be moved by software.");

        public Task<FocusActuatorStatus> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new FocusActuatorStatus(
                Id, Name, _connected, false, _positionMm,
                MinPositionMm, MaxPositionMm, 0.01,
                _connected, null, DateTimeOffset.UtcNow));

        public ValueTask DisposeAsync()
        {
            _connected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ControllableFocusActuator : IFocusActuatorDevice
    {
        private bool _connected;
        private double _positionMm;

        public ControllableFocusActuator(string id, double initialPositionMm)
        {
            Id = id;
            _positionMm = initialPositionMm;
        }

        public string Id { get; }
        public string Name => Id;
        public bool IsConnected => _connected;
        public bool IsMotorized => true;
        public double MinPositionMm => 0;
        public double MaxPositionMm => 50;
        public bool FailMove { get; set; }
        public bool BlockMove { get; set; }
        public double? ReportedPositionOverride { get; set; }

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            _connected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _connected = false;
            return Task.CompletedTask;
        }

        public async Task MoveToAsync(double positionMm, CancellationToken cancellationToken = default)
        {
            if (!_connected) throw new DeviceDisconnectedException($"Focus actuator '{Id}' is disconnected.");
            if (FailMove) throw new DeviceDisconnectedException($"Focus actuator '{Id}' disconnected during move.");
            if (BlockMove)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return;
            }
            _positionMm = positionMm;
        }

        public Task<FocusActuatorStatus> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new FocusActuatorStatus(
                Id, Name, _connected, true, ReportedPositionOverride ?? _positionMm,
                MinPositionMm, MaxPositionMm, 0.01,
                _connected, null, DateTimeOffset.UtcNow));

        public ValueTask DisposeAsync()
        {
            _connected = false;
            return ValueTask.CompletedTask;
        }
    }
}
