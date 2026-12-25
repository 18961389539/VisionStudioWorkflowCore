using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Api;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Imaging;

namespace VisionStudio.Api.Tests;

public sealed class FrameSetReplayApiTests
{
    [Fact]
    public async Task SynchronizedFrameSet_RunReplayAndDatasetValidation_AreHardwareFreeAndConsistent()
    {
        using var factory = new FrameSetApiFactory();
        await SeedGroupAsync(factory);
        using var client = factory.CreateClient();
        _ = await client.GetAsync("/api/health");

        var workflow = Workflow();
        var run = await client.PostAsJsonAsync("/api/run", workflow);
        var runBody = await run.Content.ReadAsStringAsync();
        Assert.True(run.IsSuccessStatusCode, runBody);
        using var runDoc = JsonDocument.Parse(runBody);
        Assert.True(runDoc.RootElement.GetProperty("success").GetBoolean(), runBody);
        var runId = runDoc.RootElement.GetProperty("runId").GetString()!;
        Assert.Equal(1, factory.Sync.Calls);

        var traces = factory.Services.GetRequiredService<TraceabilityStore>();
        var baseline = await traces.GetAsync(runId, default);
        Assert.NotNull(baseline);
        Assert.True(baseline!.HasReplayFrameSet);
        Assert.Equal("sync", baseline.ReplayFrameSetSourceNodeId);
        var manifestPath = traces.FindReplayFrameSetManifestPath(runId);
        Assert.NotNull(manifestPath);
        var database = factory.Services.GetRequiredService<SqliteMetadataDatabase>();
        var artifactsRoot = Path.Combine(database.DataRoot, "artifacts");
        var manifest = await ReplayFrameSetManifest.ValidateStoredAsync(manifestPath!, artifactsRoot, default);
        Assert.Equal(2, manifest.Frames.Length);

        var context = await client.GetFromJsonAsync<JsonElement>($"/api/traces/{runId}/replay/context");
        Assert.True(context.GetProperty("replayable").GetBoolean());
        Assert.True(context.GetProperty("hasReplayFrameSet").GetBoolean());

        var replayResponse = await client.PostAsJsonAsync($"/api/traces/{runId}/replay", new { workflow = (object?)null });
        var replayBody = await replayResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
        using var replayDoc = JsonDocument.Parse(replayBody);
        Assert.True(replayDoc.RootElement.GetProperty("success").GetBoolean(), replayBody);
        Assert.False(replayDoc.RootElement.GetProperty("dispositionChanged").GetBoolean(), replayBody);
        Assert.Equal(baseline.Disposition, replayDoc.RootElement.GetProperty("qualityDisposition").GetString());
        Assert.Equal(1, factory.Sync.Calls);

        var create = await client.PostAsJsonAsync("/api/validation/datasets",
            new { name = "FrameSet Dataset", description = "synchronized replay" });
        create.EnsureSuccessStatusCode();
        using var createdDoc = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var datasetId = createdDoc.RootElement.GetProperty("dataset").GetProperty("id").GetString()!;

        var add = await client.PostAsJsonAsync($"/api/validation/datasets/{datasetId}/items", new
        {
            items = new[] { new { sourceKind = "TRACE", sourceRef = runId, expectedDisposition = "OK" } }
        });
        var addBody = await add.Content.ReadAsStringAsync();
        Assert.True(add.IsSuccessStatusCode, addBody);
        using var addedDoc = JsonDocument.Parse(addBody);
        var item = addedDoc.RootElement.GetProperty("items").EnumerateArray().Single();
        Assert.True(item.GetProperty("replayReady").GetBoolean(), addBody);

        var start = await client.PostAsJsonAsync($"/api/validation/datasets/{datasetId}/runs",
            new { sourceWorkflowRunId = runId });
        var startBody = await start.Content.ReadAsStringAsync();
        Assert.True(start.IsSuccessStatusCode, startBody);
        using var startDoc = JsonDocument.Parse(startBody);
        var validationRunId = startDoc.RootElement.GetProperty("runId").GetString()!;

        JsonElement completed = default;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            completed = await client.GetFromJsonAsync<JsonElement>($"/api/validation/runs/{validationRunId}");
            if (!string.Equals(completed.GetProperty("status").GetString(), "Running", StringComparison.OrdinalIgnoreCase)) break;
            await Task.Delay(100);
        }
        Assert.Equal("Completed", completed.GetProperty("status").GetString());
        var results = completed.GetProperty("results");
        Assert.Equal(1, results.GetArrayLength());
        var result = results[0];
        Assert.Equal("OK", result.GetProperty("actualDisposition").GetString());
        Assert.Equal("TRUE_OK", result.GetProperty("classification").GetString());
        Assert.Equal(1, factory.Sync.Calls);
    }

    [Fact]
    public async Task FrameSetReplay_RejectsTamperedPersistedFrameWithoutCallingHardware()
    {
        using var factory = new FrameSetApiFactory();
        await SeedGroupAsync(factory);
        using var client = factory.CreateClient();
        _ = await client.GetAsync("/api/health");

        var run = await client.PostAsJsonAsync("/api/run", Workflow());
        var runBody = await run.Content.ReadAsStringAsync();
        Assert.True(run.IsSuccessStatusCode, runBody);
        using var runDoc = JsonDocument.Parse(runBody);
        var runId = runDoc.RootElement.GetProperty("runId").GetString()!;

        var traces = factory.Services.GetRequiredService<TraceabilityStore>();
        var manifestPath = traces.FindReplayFrameSetManifestPath(runId);
        Assert.NotNull(manifestPath);
        var framePath = Path.Combine(Path.GetDirectoryName(manifestPath!)!, "frames", "0000-cam-a.png");
        await using (var stream = new FileStream(framePath, FileMode.Append, FileAccess.Write))
            await stream.WriteAsync(new byte[] { 0 });

        var replay = await client.PostAsJsonAsync($"/api/traces/{runId}/replay", new { workflow = (object?)null });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        using var replayDoc = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
        Assert.False(replayDoc.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("integrity", replayDoc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, factory.Sync.Calls);
    }

    private static Task SeedGroupAsync(FrameSetApiFactory factory)
    {
        var cameras = factory.Services.GetRequiredService<CameraManager>();
        cameras.Register(new DummyCameraDevice("cam-a"));
        cameras.Register(new DummyCameraDevice("cam-b"));
        return factory.Services.GetRequiredService<CameraSynchronizationGroupStore>()
            .UpsertAsync(new CameraSynchronizationGroupRequest("group-1", "Group 1", "device-ptp", ["cam-a", "cam-b"]));
    }

    private sealed class DummyCameraDevice(string id) : ICameraDevice
    {
        public string Id { get; } = id;
        public string Name => Id;
        public string Driver => "dummy";
        public string? Source => null;
        public CameraState State { get; private set; } = CameraState.Open;
        public long FramesCaptured => 0;
        public string? LastError => null;
        public CameraSettings Settings { get; private set; } = new();
        public CameraCapabilities Capabilities => new();
        public Task OpenAsync(CancellationToken cancellationToken = default) { State = CameraState.Open; return Task.CompletedTask; }
        public Task CloseAsync(CancellationToken cancellationToken = default) { State = CameraState.Closed; return Task.CompletedTask; }
        public Task StartAsync(CancellationToken cancellationToken = default) { State = CameraState.Streaming; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken = default) { State = CameraState.Open; return Task.CompletedTask; }
        public Task ApplySettingsAsync(CameraSettings settings, CancellationToken cancellationToken = default) { Settings = settings; return Task.CompletedTask; }
        public Task ExecuteSoftwareTriggerAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask<VisionFrame> GrabAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("FakeSynchronizedFrameSetService handles synchronized capture.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static object Workflow() => new
    {
        id = "frameset-e2e",
        name = "FrameSet E2E",
        nodes = new object[]
        {
            new
            {
                id = "sync", type = "camera.syncCapture", name = "Synchronized Capture",
                position = new { x = 0, y = 0 },
                parameters = new { groupId = "group-1", minCameraCount = 2, requireGroupedTrigger = true }
            },
            new
            {
                id = "fuse", type = "image.fuse", name = "Fuse Frames",
                position = new { x = 320, y = 0 },
                parameters = new { sourceMode = "frameSet", mode = "mean", alignmentPolicy = "legacy" }
            },
            new
            {
                id = "result", type = "flow.result", name = "Result Disposition",
                position = new { x = 640, y = 0 },
                parameters = new { okLabel = "OK", ngLabel = "NG", reviewLabel = "REVIEW" }
            }
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "sync", sourcePort = "next", targetNodeId = "fuse", targetPort = "exec", kind = "control" },
            new { id = "d1", sourceNodeId = "sync", sourcePort = "frameSet", targetNodeId = "fuse", targetPort = "frameSet", kind = "data" },
            new { id = "c2", sourceNodeId = "fuse", sourcePort = "next", targetNodeId = "result", targetPort = "exec", kind = "control" },
            new { id = "d2", sourceNodeId = "sync", sourcePort = "withinTolerance", targetNodeId = "result", targetPort = "pass", kind = "data" }
        }
    };

    private sealed class FrameSetApiFactory : IsolatedApiFactory
    {
        public FakeSynchronizedFrameSetService Sync { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Security:Enabled", "false");
            builder.UseSetting("RobotTcpSimulator:Enabled", "false");
            builder.UseSetting("RobotTcpSimulator:Port", "0");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISynchronizedFrameSetService>();
                services.AddSingleton<ISynchronizedFrameSetService>(Sync);
            });
        }
    }

    private sealed class FakeSynchronizedFrameSetService : ISynchronizedFrameSetService
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<VisionFrameSet> CaptureAsync(SynchronizedFrameSetCaptureRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            var timestamp = new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.Zero);
            var first = VisionImage.Own(new Mat(6, 8, MatType.CV_8UC1, Scalar.All(10)));
            var second = VisionImage.Own(new Mat(6, 8, MatType.CV_8UC1, Scalar.All(30)));
            var frameSet = new VisionFrameSet(
                request.GroupId, "device-ptp", 8, true,
                new Dictionary<string, IVisionImage> { ["cam-a"] = first, ["cam-b"] = second },
                new Dictionary<string, VisionFrameSetFrameInfo>
                {
                    ["cam-a"] = new("cam-a", 1, timestamp, 1000, 42, "Mono8"),
                    ["cam-b"] = new("cam-b", 2, timestamp.AddMicroseconds(8), 1008, 42, "Mono8")
                });
            return Task.FromResult(frameSet);
        }
    }
}
