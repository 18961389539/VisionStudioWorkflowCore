using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenCvSharp;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Optical;
using VisionStudio.Api.Provenance;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Robot;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Tests;

public sealed class OpticalAiAdvisorTests
{
    [Fact]
    public async Task RecommendAsync_WithCaseMemoryAndOfflineLlm_ReturnsRuleConfigBoundsAndWritesAudit()
    {
        using var env = new TempWebHostEnvironment();
        var caseStore = new AiCaseMemoryStore(Path.Combine(env.ContentRootPath, "cases.json"));
        await caseStore.RecordAsync(new AiCaseMemoryEntry(
            CaseId: "case-opt-metal-01",
            Title: "不锈钢镜面划痕低角度抑反光方案",
            SymptomSummary: "不锈钢金属表面强反光导致划痕过曝",
            NodeTypes: ["optical.tuning", "image.acquire"],
            WorkflowId: null,
            PlanId: null,
            Changes: [],
            RegressionAccuracy: 0.96,
            Tags: ["金属", "反光", "偏振"],
            ResolutionSummary: "采用低角度非对称照明+90度交叉偏振，曝光降至 2200us。",
            CreatedBy: "engineer",
            CreatedAt: DateTimeOffset.UtcNow));

        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-audit.json"));
        var providers = new AiProviderRegistry(new AiProviderOptions
        {
            Enabled = true,
            OpenAiCompatible = new OpenAiCompatibleOptions { Enabled = false }
        });

        var cameras = new CameraManager();
        await using var sessions = CreateSessionService(env, cameras);
        var advisor = new OpticalAiAdvisorService(sessions, providers, auditStore, caseStore);

        var response = await advisor.RecommendAsync(
            new OpticalAiRecommendRequest(
                SceneDescription: "不锈钢金属表面划痕检测，存在明显镜面反光",
                Material: "不锈钢",
                ReflectionCharacteristic: "强镜面反光",
                MaxCycleTimeMs: 80,
                LightChannelCount: 2,
                HasMotorizedFocus: false,
                HasMotorizedPolarizer: true,
                UseAiNarrative: true),
            actor: "optical-engineer");

        Assert.False(response.AiUsed);
        Assert.Equal("local-rules", response.ProviderId);
        Assert.Contains("光学调优初始参数建议", response.Narrative);
        Assert.NotEmpty(response.MatchedCases);
        Assert.Equal("case-opt-metal-01", response.MatchedCases[0].CaseId);

        Assert.True(response.RecommendedConfig.ExposureUs <= 3000);
        Assert.Equal(PolarizerMode.Crossed, response.RecommendedConfig.PolarizerMode);
        Assert.Equal(90.0, response.RecommendedConfig.PolarizerAngleDeg);
        Assert.Equal(2, response.RecommendedConfig.LightChannels.Count);
        Assert.True(response.RecommendedConfig.LightChannels[0].Intensity > response.RecommendedConfig.LightChannels[1].Intensity);

        Assert.True(response.AutoTuneRequest.OptimizeLightCombination);
        Assert.True(response.AutoTuneRequest.OptimizePolarization);
        Assert.False(response.AutoTuneRequest.OptimizeMultiExposure);
        Assert.NotNull(response.AutoTuneRequest.Weights);
        Assert.Equal(80.0, response.AutoTuneRequest.Weights!.MaxCycleTimeMs);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("optical-ai-recommend", trace!.Purpose);
        Assert.Equal("optical-engineer", trace.Actor);
        Assert.Equal("Completed", trace.FinalStatus);
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "AiCaseMemoryStore.SearchAsync");
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "OpticalRuleEngine.Recommend");
        Assert.DoesNotContain("data:image", trace.UserPrompt ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecommendAsync_WithOnlineNarrativeClient_UsesLlmNarrativeAndAudits()
    {
        using var env = new TempWebHostEnvironment();
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-audit.json"));
        var handler = new StubLlmHttpHandler("建议先采用 2500us 曝光与 90° 交叉偏振抑制金属表面镜面高光。");
        using var httpClient = new HttpClient(handler);

        var providers = new AiProviderRegistry(new AiProviderOptions
        {
            Enabled = true,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Enabled = true,
                BaseUrl = "http://127.0.0.1:11434/v1",
                Model = "qwen2.5:7b",
                IsLocalEndpoint = true
            }
        }, httpClient);

        var cameras = new CameraManager();
        await using var sessions = CreateSessionService(env, cameras);
        var advisor = new OpticalAiAdvisorService(sessions, providers, auditStore);

        var response = await advisor.RecommendAsync(
            new OpticalAiRecommendRequest(
                SceneDescription: "铝合金外观划痕检测",
                Material: "铝合金",
                ReflectionCharacteristic: "高光反光",
                MaxCycleTimeMs: 250,
                UseAiNarrative: true),
            actor: "qa-lead");

        Assert.True(response.AiUsed);
        Assert.Equal("openai-compatible", response.ProviderId);
        Assert.Equal("qwen2.5:7b", response.ModelVersion);
        Assert.Contains("90° 交叉偏振", response.Narrative);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("openai-compatible", trace!.ProviderId);
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "AiNarrativeClient.CompleteAsync" && t.Status == "Success");
    }

    [Fact]
    public async Task DiagnoseSessionAsync_OverexposedAndStagnantSession_DetectsBottlenecksWithoutMutatingHardware()
    {
        using var env = new TempWebHostEnvironment();
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-audit.json"));
        var providers = new AiProviderRegistry(new AiProviderOptions
        {
            Enabled = true,
            OpenAiCompatible = new OpenAiCompatibleOptions { Enabled = false }
        });

        var camera = new FixedFrameCamera("optical-ai-diag-over", frameValue: 254);
        var cameras = new CameraManager();
        cameras.Register(camera);

        await using var sessions = CreateSessionService(env, cameras);
        var started = await sessions.StartAsync(new StartOpticalDebugSessionRequest(camera.Id), actor: "engineer-1");

        for (var i = 0; i < 3; i++)
        {
            await sessions.ApplyAndEvaluateAsync(
                started.SessionId,
                "Exposure",
                new OpticalCandidateConfig(
                    ExposureUs: 8000 + i * 1000,
                    GainDb: 0,
                    LightChannels: []));
        }

        var capturesBeforeDiagnose = camera.FramesCaptured;
        var advisor = new OpticalAiAdvisorService(sessions, providers, auditStore);

        var diagnosis = await advisor.DiagnoseSessionAsync(started.SessionId, actor: "engineer-1");

        Assert.False(diagnosis.HardwareCommandIssued);
        Assert.Equal(capturesBeforeDiagnose, camera.FramesCaptured);
        Assert.Equal(started.SessionId, diagnosis.SessionId);
        Assert.Equal(3, diagnosis.TotalTrials);
        Assert.False(diagnosis.AiUsed);
        Assert.Equal("local-rules", diagnosis.ProviderId);

        Assert.Contains(diagnosis.Bottlenecks, b => b.Category == "Overexposure");
        Assert.Contains(diagnosis.Bottlenecks, b => b.Category == "SpecularGlare");
        Assert.Contains(diagnosis.Bottlenecks, b => b.Category == "TuningStagnation");
        Assert.NotEmpty(diagnosis.RecommendedNextSteps);
        Assert.NotNull(diagnosis.SuggestedAutoTuneRequest);
        Assert.True(diagnosis.SuggestedAutoTuneRequest!.MaxExposureUs < 10000);
        Assert.Contains("光学调试会话诊断", diagnosis.Narrative);

        var trace = await auditStore.GetAsync(diagnosis.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("optical-ai-diagnose", trace!.Purpose);
        Assert.Equal("engineer-1", trace.Actor);
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "OpticalDebugSessionService.GetSession" && t.Status == "Success");
    }

    [Fact]
    public async Task DiagnoseSessionAsync_UnderexposedSession_DetectsUnderexposureAndSuggestsHigherExposure()
    {
        using var env = new TempWebHostEnvironment();
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-audit.json"));
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = false });

        var camera = new FixedFrameCamera("optical-ai-diag-dark", frameValue: 10);
        var cameras = new CameraManager();
        cameras.Register(camera);

        await using var sessions = CreateSessionService(env, cameras);
        var started = await sessions.StartAsync(new StartOpticalDebugSessionRequest(camera.Id), actor: "engineer-2");
        await sessions.ApplyAndEvaluateAsync(
            started.SessionId,
            "Baseline",
            new OpticalCandidateConfig(ExposureUs: 1000, GainDb: 0, LightChannels: []));

        var advisor = new OpticalAiAdvisorService(sessions, providers, auditStore);
        var diagnosis = await advisor.DiagnoseSessionAsync(started.SessionId, actor: "engineer-2");

        Assert.False(diagnosis.HardwareCommandIssued);
        Assert.Contains(diagnosis.Bottlenecks, b => b.Category == "Underexposure");
        Assert.Contains(diagnosis.RecommendedNextSteps, s => s.Contains("曝光", StringComparison.Ordinal));
    }

    private static OpticalDebugSessionService CreateSessionService(TempWebHostEnvironment env, CameraManager cameras)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [VisionStudioDataRoot.ConfigurationKey] = env.ContentRootPath,
                ["OpticalTuning:OperationTimeoutMs"] = "5000",
                ["OpticalTuning:RestoreTimeoutMs"] = "5000",
                ["OpticalTuning:StabilizationDelayMs"] = "10"
            })
            .Build();

        var db = new SqliteMetadataDatabase(env);
        var leases = new DeviceLeaseRegistry();
        var lights = new LightControllerManager();
        var actuators = new OpticalActuatorRegistry();
        var devices = new DeviceManager();
        var robots = new RobotManager();
        var registry = new VisionNodeRegistry();
        var plugins = new PluginManager(registry, NullLogger<PluginManager>.Instance);
        var dependencies = new RuntimeDependencyManifestService(
            registry, plugins, cameras, devices,
            new DeviceProfileStore(Path.Combine(env.ContentRootPath, "devices")),
            robots,
            new CalibrationAssetStore(db, new CalibrationWorkspaceService()),
            hardwareProvenance: null!);

        var safetyStore = new DeviceActionSafetyStore(env, config, NullLogger<DeviceActionSafetyStore>.Instance);
        var manualIntents = new ManualActionIntentStore(env, config, NullLogger<ManualActionIntentStore>.Instance);
        var authorization = new DeviceActionAuthorizationService(
            safetyStore,
            manualIntents,
            dependencies,
            NullLogger<DeviceActionAuthorizationService>.Instance);

        var sync = new CameraSynchronizationService(
            new CameraSynchronizationGroupStore(db),
            new CameraSynchronizationRunStore(db),
            cameras,
            Array.Empty<ICameraActionCommandProvider>());

        var production = new ProductionRuntimeService(
            new JobStore(env),
            new NoopWorkflowRunner(),
            new TraceabilityStore(env),
            new RunStore(),
            new ProductionRuntimeConfigStore(env),
            new AlarmStore(env),
            dependencies,
            new StorageCapacityService(env, db, new StaticOptionsMonitor<StorageMaintenanceOptions>(new StorageMaintenanceOptions())),
            new ProductionPtpDriftGuardService(sync),
            new ProductionSynchronizationHealthGuardService(sync),
            leases,
            NullLogger<ProductionRuntimeService>.Instance,
            safetyStore: safetyStore);

        return new OpticalDebugSessionService(
            cameras,
            lights,
            actuators,
            leases,
            authorization,
            production,
            env,
            config);
    }

    private sealed class NoopWorkflowRunner : IVisionWorkflowRunner
    {
        public Task<WorkflowRunResult> RunAsync(
            WorkflowDefinition workflow,
            VisionRunOptions? options = null,
            string? runId = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new WorkflowRunResult(
                runId ?? Guid.NewGuid().ToString("N"),
                true,
                1,
                false,
                0,
                0,
                [],
                [],
                null,
                null));
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class StubLlmHttpHandler(string replyText) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"qwen2.5:7b\"}]}", Encoding.UTF8, "application/json")
                });
            }

            var payload = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new { role = "assistant", content = replyText }
                    }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FixedFrameCamera : ICameraDevice
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private long _sequence;
        private CameraState _state = CameraState.Closed;
        private CameraSettings _settings = new(ExposureUs: 5000, GainDb: 0, TriggerMode: CameraTriggerMode.Continuous);

        public FixedFrameCamera(string id, byte frameValue)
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
        public byte FrameValue { get; }

        public Task OpenAsync(CancellationToken cancellationToken = default)
        {
            if (_state is CameraState.Closed or CameraState.Faulted) _state = CameraState.Open;
            return Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken cancellationToken = default)
        {
            _state = CameraState.Closed;
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            if (_state == CameraState.Closed) _state = CameraState.Open;
            _state = CameraState.Streaming;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            if (_state == CameraState.Streaming) _state = CameraState.Open;
            return Task.CompletedTask;
        }

        public Task ApplySettingsAsync(CameraSettings settings, CancellationToken cancellationToken = default)
        {
            _settings = settings.Normalize();
            return Task.CompletedTask;
        }

        public Task ExecuteSoftwareTriggerAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public async ValueTask<VisionFrame> GrabAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_state == CameraState.Closed) throw new InvalidOperationException($"Camera '{Id}' is closed.");
                var seq = Interlocked.Increment(ref _sequence);
                var mat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(FrameValue));
                return new VisionFrame(Id, seq, DateTimeOffset.UtcNow, mat, "Mono8");
            }
            finally
            {
                _gate.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            _gate.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
