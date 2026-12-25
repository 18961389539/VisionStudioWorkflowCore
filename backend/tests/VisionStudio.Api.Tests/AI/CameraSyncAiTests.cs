using System.Security.Claims;
using Microsoft.Data.Sqlite;
using OpenCvSharp;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Abstractions;
using VisionStudio.Api.AI;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Api.Tests.AI;

public sealed class CameraSyncAiTests
{
    private static (
        CameraSyncAiService Service,
        CameraSynchronizationGroupStore GroupStore,
        CameraSynchronizationRunStore RunStore,
        CameraManager Cameras,
        AiInvocationAuditStore AuditStore,
        TempWebHostEnvironment Env) CreateSut()
    {
        var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var groupStore = new CameraSynchronizationGroupStore(db);
        var runStore = new CameraSynchronizationRunStore(db);
        var cameras = new CameraManager();
        var actionProvider = new FakeActionCommandProvider();
        var syncService = new CameraSynchronizationService(groupStore, runStore, cameras, [actionProvider]);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-camsync-audit.json"));
        var service = new CameraSyncAiService(syncService, providers, auditStore, gigeDiagnostics: null, cameras: cameras);
        return (service, groupStore, runStore, cameras, auditStore, env);
    }

    private static ClaimsPrincipal CreateEngineerPrincipal(string name = "qa-engineer") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    [Fact]
    public async Task DiagnoseGroup_HealthyGroup_ReturnsHealthyAndWritesAudit()
    {
        var (service, groupStore, runStore, cameras, auditStore, env) = CreateSut();
        try
        {
            var camA = new FakeDiagCamera("cam-a", exposureUs: 5000, packetSizeBytes: 8192, ptpState: CameraPtpClockState.Locked, ptpOffsetNs: 150);
            var camB = new FakeDiagCamera("cam-b", exposureUs: 5000, packetSizeBytes: 8192, ptpState: CameraPtpClockState.Locked, ptpOffsetNs: 220);
            cameras.Register(camA);
            cameras.Register(camB);
            await cameras.StartAsync(camA.Id);
            await cameras.StartAsync(camB.Id);

            var group = await groupStore.UpsertAsync(new CameraSynchronizationGroupRequest(
                Id: "sync-healthy",
                Name: "Healthy Sync Group",
                Driver: "fake-sync",
                CameraIds: [camA.Id, camB.Id],
                DeviceKey: 7,
                GroupKey: 3,
                GroupMask: 15,
                RequirePtpLocked: true,
                MaxPtpOffsetNs: 1_000_000,
                MaxTriggerSkewUs: 100));

            var baseTime = DateTimeOffset.UtcNow.AddMinutes(-5);
            for (var i = 0; i < 25; i++)
            {
                var at = baseTime.AddSeconds(i);
                await runStore.RecordAsync(new CameraSynchronizationRunRecord(
                    RunId: $"run-ok-{i:D2}",
                    GroupId: group.Id,
                    GroupConfigurationHash: group.ConfigurationHash,
                    Source: "commissioning",
                    Scheduled: true,
                    RequestedAt: at.AddMilliseconds(-20),
                    CompletedAt: at,
                    DurationMs: 20,
                    ScheduledDeviceTimeNs: 10_000_000_000L + i * 1_000_000L,
                    TimestampBasis: "device-ptp",
                    TriggerSkewUs: 12.5,
                    MaxAllowedSkewUs: 100,
                    WithinTolerance: true,
                    Outcome: "Completed",
                    Error: null,
                    Command: null,
                    Frames:
                    [
                        new CameraSynchronizationFrameResult(camA.Id, i + 1, at, 10_000_000_000L, i + 1),
                        new CameraSynchronizationFrameResult(camB.Id, i + 1, at, 10_000_012_500L, i + 1)
                    ],
                    PtpSnapshots:
                    [
                        new CameraTimeSynchronizationStatus(camA.Id, "fake-sync", true, true, CameraPtpClockState.Locked, 150, 10_000_000_000L, "gm-01", 1_000_000_000L, CapturedAt: at),
                        new CameraTimeSynchronizationStatus(camB.Id, "fake-sync", true, true, CameraPtpClockState.Locked, 220, 10_000_000_000L, "gm-01", 1_000_000_000L, CapturedAt: at)
                    ],
                    TransportSnapshots:
                    [
                        new CameraTransportTelemetry(camA.Id, "fake-sync", true, "vendor", at, ReceivedFrames: 100 + i, LostFrames: 0, ReceivedPackets: 2000 + i * 20, LostPackets: 0, ResendRequests: 0, BufferUnderruns: 0, ThroughputMbps: 250),
                        new CameraTransportTelemetry(camB.Id, "fake-sync", true, "vendor", at, ReceivedFrames: 100 + i, LostFrames: 0, ReceivedPackets: 2000 + i * 20, LostPackets: 0, ResendRequests: 0, BufferUnderruns: 0, ThroughputMbps: 250)
                    ]));
            }

            var response = await service.DiagnoseGroupAsync(
                group.Id,
                new CameraSyncAiDiagnoseRequest(HistoryLimit: 50, MinimumSamples: 20, UseAiNarrative: false),
                CreateEngineerPrincipal("alice"));

            Assert.Equal(group.Id, response.GroupId);
            Assert.Equal("Healthy", response.OverallHealth);
            Assert.False(response.HardwareCommandIssued);
            Assert.Empty(response.Findings);
            Assert.Equal("local-rules", response.ProviderId);
            Assert.False(response.AiUsed);
            Assert.False(string.IsNullOrWhiteSpace(response.Narrative));

            var trace = await auditStore.GetAsync(response.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("camera-sync-diagnose", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.NotEmpty(trace.ToolCalls);
        }
        finally
        {
            await cameras.DisposeAsync();
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task DiagnoseGroup_PtpAndGigEPacketLossAndTriggerTimeout_ReportsFindingsAndWritesAudit()
    {
        var (service, groupStore, runStore, cameras, auditStore, env) = CreateSut();
        try
        {
            var camA = new FakeDiagCamera("cam-a", exposureUs: 5000, packetSizeBytes: 1500, ptpState: CameraPtpClockState.Slave, ptpOffsetNs: 2_500_000);
            var camB = new FakeDiagCamera("cam-b", exposureUs: 5000, packetSizeBytes: 1500, ptpState: CameraPtpClockState.Locked, ptpOffsetNs: 400);
            cameras.Register(camA);
            cameras.Register(camB);
            await cameras.StartAsync(camA.Id);
            await cameras.StartAsync(camB.Id);

            var group = await groupStore.UpsertAsync(new CameraSynchronizationGroupRequest(
                Id: "sync-faulty",
                Name: "Faulty Sync Group",
                Driver: "fake-sync",
                CameraIds: [camA.Id, camB.Id],
                DeviceKey: 7,
                GroupKey: 3,
                GroupMask: 15,
                RequirePtpLocked: true,
                MaxPtpOffsetNs: 1_000_000,
                MaxTriggerSkewUs: 100));

            var baseTime = DateTimeOffset.UtcNow.AddMinutes(-3);
            for (var i = 0; i < 6; i++)
            {
                var at = baseTime.AddSeconds(i);
                var isTimeout = i == 5;
                await runStore.RecordAsync(new CameraSynchronizationRunRecord(
                    RunId: $"run-bad-{i:D2}",
                    GroupId: group.Id,
                    GroupConfigurationHash: group.ConfigurationHash,
                    Source: "commissioning",
                    Scheduled: false,
                    RequestedAt: at.AddMilliseconds(-50),
                    CompletedAt: at,
                    DurationMs: 50,
                    ScheduledDeviceTimeNs: null,
                    TimestampBasis: "device-ptp",
                    TriggerSkewUs: isTimeout ? null : 240.0,
                    MaxAllowedSkewUs: 100,
                    WithinTolerance: isTimeout ? null : false,
                    Outcome: isTimeout ? "Failed" : "Completed",
                    Error: isTimeout ? "Frame capture timed out waiting for cam-a" : null,
                    Command: null,
                    Frames: [],
                    PtpSnapshots:
                    [
                        new CameraTimeSynchronizationStatus(camA.Id, "fake-sync", true, true, CameraPtpClockState.Slave, 2_500_000, 10_000_000_000L, "gm-02", 1_000_000_000L, CapturedAt: at),
                        new CameraTimeSynchronizationStatus(camB.Id, "fake-sync", true, true, CameraPtpClockState.Locked, 400, 10_000_000_000L, "gm-01", 1_000_000_000L, CapturedAt: at)
                    ],
                    TransportSnapshots:
                    [
                        new CameraTransportTelemetry(camA.Id, "fake-sync", true, "vendor", at,
                            ReceivedFrames: 100 + i * 10, LostFrames: i * 2,
                            ReceivedPackets: 1000 + i * 100, LostPackets: i * 15,
                            ResendRequests: i * 10, BufferUnderruns: i, ThroughputMbps: 420),
                        new CameraTransportTelemetry(camB.Id, "fake-sync", true, "vendor", at,
                            ReceivedFrames: 100 + i * 10, LostFrames: 0,
                            ReceivedPackets: 1000 + i * 100, LostPackets: 0,
                            ResendRequests: 0, BufferUnderruns: 0, ThroughputMbps: 420)
                    ]));
            }

            var response = await service.DiagnoseGroupAsync(
                group.Id,
                new CameraSyncAiDiagnoseRequest(HistoryLimit: 50, MinimumSamples: 5, UseAiNarrative: false),
                CreateEngineerPrincipal("bob"));

            Assert.Equal("Critical", response.OverallHealth);
            Assert.False(response.HardwareCommandIssued);

            Assert.Contains(response.Findings, f => f.Category == "PTP" && f.Severity == "Critical");
            Assert.Contains(response.Findings, f => f.Category == "GigENetwork" && f.Title.Contains("丢包"));
            Assert.Contains(response.Findings, f => f.Category == "GigENetwork" && f.Title.Contains("巨帧"));
            Assert.Contains(response.Findings, f => f.Category == "GigENetwork" && f.Title.Contains("接收缓冲"));
            Assert.Contains(response.Findings, f => f.Category == "Trigger" && f.Title.Contains("超时"));
            Assert.Contains(response.Findings, f => f.Category == "Trigger" && f.Title.Contains("抖动"));

            var trace = await auditStore.GetAsync(response.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("camera-sync-diagnose", trace.Purpose);
            Assert.Equal("bob", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
        }
        finally
        {
            await cameras.DisposeAsync();
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task DiagnoseGroup_ExposureWindowMismatch_ReportsExposureFinding()
    {
        var (service, groupStore, _, cameras, auditStore, env) = CreateSut();
        try
        {
            var camA = new FakeDiagCamera("cam-a", exposureUs: 2000, packetSizeBytes: 8192, triggerDelayUs: 0);
            var camB = new FakeDiagCamera("cam-b", exposureUs: 12000, packetSizeBytes: 8192, triggerDelayUs: 250);
            cameras.Register(camA);
            cameras.Register(camB);
            await cameras.StartAsync(camA.Id);
            await cameras.StartAsync(camB.Id);

            var group = await groupStore.UpsertAsync(new CameraSynchronizationGroupRequest(
                Id: "sync-exp-mismatch",
                Name: "Exposure Mismatch Group",
                Driver: "fake-sync",
                CameraIds: [camA.Id, camB.Id],
                DeviceKey: 7,
                GroupKey: 3,
                GroupMask: 15,
                RequirePtpLocked: true,
                MaxPtpOffsetNs: 1_000_000,
                MaxTriggerSkewUs: 100));

            var response = await service.DiagnoseGroupAsync(
                group.Id,
                new CameraSyncAiDiagnoseRequest(UseAiNarrative: false),
                CreateEngineerPrincipal("carol"));

            Assert.Contains(response.Findings, f => f.Category == "ExposureWindow" && f.Severity == "Critical" && f.Title.Contains("曝光窗口错配"));
            Assert.Contains(response.Findings, f => f.Category == "ExposureWindow" && f.Title.Contains("硬触发延迟参数不一致"));

            var trace = await auditStore.GetAsync(response.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("carol", trace.Actor);
        }
        finally
        {
            await cameras.DisposeAsync();
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    private sealed class FakeActionCommandProvider : ICameraActionCommandProvider
    {
        public string Driver => "fake-sync";
        public CameraActionCommandCapabilities ActionCommandCapabilities { get; } = new(Immediate: true, Scheduled: true);
        public Task<CameraActionCommandResult> IssueActionCommandAsync(CameraActionCommandRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new CameraActionCommandResult(Driver, request.ScheduledDeviceTimeNs is not null, request.ScheduledDeviceTimeNs, DateTimeOffset.UtcNow, 2, []));
    }

    private sealed class FakeDiagCamera(
        string id,
        double exposureUs = 5000,
        int packetSizeBytes = 8192,
        CameraPtpClockState ptpState = CameraPtpClockState.Locked,
        long ptpOffsetNs = 100,
        double triggerDelayUs = 0) : ICameraDevice, ICameraFeatureProvider, ICameraSynchronizationProvider
    {
        public string Id => id;
        public string Name => id;
        public string Driver => "fake-sync";
        public string? Source => id;
        public CameraState State { get; private set; } = CameraState.Closed;
        public long FramesCaptured => 0;
        public string? LastError => null;
        public CameraSettings Settings { get; private set; } = new(
            ExposureUs: exposureUs,
            TriggerMode: CameraTriggerMode.External,
            ExternalTriggerSource: "Action1");
        public CameraCapabilities Capabilities { get; } = new();
        public CameraCommissioningCapabilities CommissioningCapabilities { get; } = new(Ptp: true, ActionCommand: true);
        public string? CommissioningProfileHash => "diag-profile";

        public Task OpenAsync(CancellationToken cancellationToken = default) { State = CameraState.Open; return Task.CompletedTask; }
        public Task CloseAsync(CancellationToken cancellationToken = default) { State = CameraState.Closed; return Task.CompletedTask; }
        public Task StartAsync(CancellationToken cancellationToken = default) { State = CameraState.Streaming; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken = default) { if (State != CameraState.Closed) State = CameraState.Open; return Task.CompletedTask; }
        public Task ApplySettingsAsync(CameraSettings settings, CancellationToken cancellationToken = default) { Settings = settings; return Task.CompletedTask; }
        public Task ExecuteSoftwareTriggerAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async ValueTask<VisionFrame> GrabAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            await Task.Delay(timeout, cancellationToken);
            throw new CameraFrameTimeoutException("timeout");
        }
        public Task<IReadOnlyList<CameraFeatureDescriptor>> ListFeaturesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CameraFeatureDescriptor>>([]);
        public Task<CameraCommissioningProfile> ReadCommissioningProfileAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CameraCommissioningProfile(
                Acquisition: Settings,
                PacketSizeBytes: packetSizeBytes,
                TriggerDelayUs: triggerDelayUs,
                PtpEnabled: true,
                ActionDeviceKey: 7,
                ActionGroupKey: 3,
                ActionGroupMask: 15));
        public Task<CameraCommissioningApplyResult> ApplyCommissioningProfileAsync(CameraCommissioningProfile profile, CancellationToken cancellationToken = default)
            => Task.FromResult(new CameraCommissioningApplyResult(profile, "hash", [], []));
        public Task SetFeatureAsync(string key, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<CameraTimeSynchronizationStatus> GetTimeSynchronizationStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CameraTimeSynchronizationStatus(Id, Driver, true, true, ptpState, ptpOffsetNs, 10_000_000_000L + ptpOffsetNs, "gm-01", 1_000_000_000L, CapturedAt: DateTimeOffset.UtcNow));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
