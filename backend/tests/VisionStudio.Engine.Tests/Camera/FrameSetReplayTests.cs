using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Imaging;

namespace VisionStudio.Engine.Tests;

public sealed class FrameSetReplayTests
{
    private sealed record FrameSpec(string CameraId, Mat Image, long Sequence, long? TriggerId, long? DeviceTimestampNs, DateTimeOffset HostTimestamp);

    [Fact]
    public async Task Replay_roundtrips_frames_metadata_and_never_calls_hardware()
    {
        using var root = new TempDirectory();
        var host = new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.Zero);
        using var first = new Mat(3, 4, MatType.CV_16UC1, Scalar.All(1234));
        using var second = new Mat(2, 5, MatType.CV_8UC1, Scalar.All(77));
        var manifestPath = WriteBundle(root.Path, "sync-1", 8.25, true,
            [new("cam-a", first, 10, 7, 1000, host), new("cam-b", second, 11, 7, 1008, host.AddMicroseconds(8))]);
        var hardware = new CountingSyncService();
        var node = new SynchronizedCaptureNode(hardware, new RootResolver(root.Path));
        var definition = Definition(manifestPath);

        var result = await node.ExecuteAsync(Context(), definition, CancellationToken.None);
        var frameSet = Assert.IsAssignableFrom<IVisionFrameSet>(result.Outputs["frameSet"].Value);
        try
        {
            Assert.Equal(0, hardware.Calls);
            Assert.True((bool)result.Outputs["replay"].Value!);
            Assert.True((bool)result.Summary["replay"]!);
            Assert.Contains("\"replay\":true", (string)result.Outputs["diagnostics"].Value!);
            Assert.Equal("sync-1", frameSet.GroupId);
            Assert.Equal("device-ptp", frameSet.TimestampBasis);
            Assert.Equal(8.25, frameSet.TriggerSkewUs);
            Assert.True(frameSet.WithinTolerance);
            Assert.Equal(["cam-a", "cam-b"], frameSet.Frames.Keys.ToArray());
            Assert.Equal(10L, frameSet.Frames["cam-a"].Sequence);
            Assert.Equal(1008L, frameSet.Frames["cam-b"].DeviceTimestampNs);
            Assert.Equal(7L, frameSet.Frames["cam-b"].TriggerId);
            var firstMat = Assert.IsType<Mat>(frameSet.Images["cam-a"].NativeImage);
            var secondMat = Assert.IsType<Mat>(frameSet.Images["cam-b"].NativeImage);
            Assert.Equal(MatType.CV_16UC1, firstMat.Type());
            Assert.Equal(1234, firstMat.At<ushort>(1, 2));
            Assert.Equal(77, secondMat.At<byte>(1, 2));
        }
        finally
        {
            (frameSet as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task Replay_rejects_missing_frame_file()
    {
        using var root = new TempDirectory();
        using var image = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
        using var other = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(2));
        var manifestPath = WriteBundle(root.Path, "sync-1", 1, true,
            [new("cam-a", image, 1, 1, null, DateTimeOffset.UtcNow), new("cam-b", other, 2, 1, null, DateTimeOffset.UtcNow)]);
        File.Delete(Path.Combine(root.Path, "frames", "0001-cam-b.png"));

        var error = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            new SynchronizedCaptureNode(new CountingSyncService(), new RootResolver(root.Path))
                .ExecuteAsync(Context(), Definition(manifestPath), CancellationToken.None).AsTask());
        Assert.Contains("missing-frame", error.Message);
    }

    [Fact]
    public async Task Replay_rejects_duplicate_camera_keys()
    {
        using var root = new TempDirectory();
        using var image = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
        var manifestPath = WriteBundle(root.Path, "sync-1", 1, true,
            [new("cam-a", image, 1, 1, null, DateTimeOffset.UtcNow)],
            manifest =>
            {
                var entry = manifest.Frames[0];
                return manifest with { CameraOrder = ["cam-a", "cam-a"], Frames = [entry, entry] };
            });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SynchronizedCaptureNode(new CountingSyncService(), new RootResolver(root.Path))
                .ExecuteAsync(Context(), Definition(manifestPath), CancellationToken.None).AsTask());
        Assert.Contains("duplicate-key", error.Message);
    }

    [Fact]
    public async Task Replay_rejects_frame_order_mismatch()
    {
        using var root = new TempDirectory();
        using var first = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
        using var second = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(2));
        var manifestPath = WriteBundle(root.Path, "sync-1", 1, true,
            [new("cam-a", first, 1, 1, null, DateTimeOffset.UtcNow), new("cam-b", second, 2, 1, null, DateTimeOffset.UtcNow)],
            manifest => manifest with { CameraOrder = ["cam-b", "cam-a"] });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SynchronizedCaptureNode(new CountingSyncService(), new RootResolver(root.Path))
                .ExecuteAsync(Context(), Definition(manifestPath), CancellationToken.None).AsTask());
        Assert.Contains("order", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Replay_rejects_tampered_frame_content()
    {
        using var root = new TempDirectory();
        using var image = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
        var manifestPath = WriteBundle(root.Path, "sync-1", 1, true,
            [new("cam-a", image, 1, 1, null, DateTimeOffset.UtcNow)]);
        using var altered = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(200));
        Cv2.ImEncode(".png", altered, out var alteredPng);
        File.WriteAllBytes(Path.Combine(root.Path, "frames", "0000-cam-a.png"), alteredPng);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new SynchronizedCaptureNode(new CountingSyncService(), new RootResolver(root.Path))
                .ExecuteAsync(Context(), Definition(manifestPath), CancellationToken.None).AsTask());
        Assert.Contains("integrity", error.Message);
    }

    [Fact]
    public async Task Replay_rejects_mixed_trigger_group()
    {
        using var root = new TempDirectory();
        using var first = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
        using var second = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(2));
        var manifestPath = WriteBundle(root.Path, "sync-1", 1, true,
            [new("cam-a", first, 1, 7, null, DateTimeOffset.UtcNow), new("cam-b", second, 2, 8, null, DateTimeOffset.UtcNow)]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SynchronizedCaptureNode(new CountingSyncService(), new RootResolver(root.Path))
                .ExecuteAsync(Context(), Definition(manifestPath), CancellationToken.None).AsTask());
        Assert.Contains("mixed-part", error.Message);
        // 拒绝的原始组必须保留，供现场取证与后续复算。
        Assert.True(File.Exists(manifestPath));
        Assert.True(File.Exists(Path.Combine(root.Path, "frames", "0000-cam-a.png")));
        Assert.True(File.Exists(Path.Combine(root.Path, "frames", "0001-cam-b.png")));
    }

    [Fact]
    public async Task Replay_enforces_skew_and_min_camera_gates()
    {
        using var root = new TempDirectory();
        using var image = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
        var manifestPath = WriteBundle(root.Path, "sync-1", 8_200, false,
            [new("cam-a", image, 1, 1, null, DateTimeOffset.UtcNow)]);
        var node = new SynchronizedCaptureNode(new CountingSyncService(), new RootResolver(root.Path));

        var skew = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ExecuteAsync(Context(), Definition(manifestPath, ("maxSkewUs", 100)), CancellationToken.None).AsTask());
        Assert.Contains("motion-skew", skew.Message);

        var tolerance = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ExecuteAsync(Context(), Definition(manifestPath, ("requireWithinTolerance", true)), CancellationToken.None).AsTask());
        Assert.Contains("motion-skew", tolerance.Message);

        var partial = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ExecuteAsync(Context(), Definition(manifestPath, ("minCameraCount", 2)), CancellationToken.None).AsTask());
        Assert.Contains("missing-frame", partial.Message);
    }

    [Fact]
    public async Task Replay_rejects_unauthorized_manifest_and_path_traversal()
    {
        using var root = new TempDirectory();
        using var image = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
        var manifestPath = WriteBundle(root.Path, "sync-1", 1, true,
            [new("cam-a", image, 1, 1, null, DateTimeOffset.UtcNow)]);

        var unauthorized = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SynchronizedCaptureNode(new CountingSyncService(), new DenyResolver())
                .ExecuteAsync(Context(), Definition(manifestPath), CancellationToken.None).AsTask());
        Assert.Contains("unauthorized", unauthorized.Message);

        using var traversalRoot = new TempDirectory();
        using var traversalImage = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
        var traversalPath = WriteBundle(traversalRoot.Path, "sync-1", 1, true,
            [new("cam-a", traversalImage, 1, 1, null, DateTimeOffset.UtcNow)],
            manifest => manifest with { Frames = [manifest.Frames[0] with { Path = "../escape.png" }] });
        var traversal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SynchronizedCaptureNode(new CountingSyncService(), new RootResolver(traversalRoot.Path))
                .ExecuteAsync(Context(), Definition(traversalPath), CancellationToken.None).AsTask());
        Assert.Contains("unsafe", traversal.Message);
    }

    [Fact]
    public async Task ValidateStored_accepts_complete_bundle_and_rejects_missing_or_tampered_frames()
    {
        using var root = new TempDirectory();
        using var first = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
        using var second = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(2));
        var manifestPath = WriteBundle(root.Path, "sync-1", 1, true,
            [new("cam-a", first, 1, 1, null, DateTimeOffset.UtcNow), new("cam-b", second, 2, 1, null, DateTimeOffset.UtcNow)]);

        var manifest = await ReplayFrameSetManifest.ValidateStoredAsync(manifestPath, root.Path, CancellationToken.None);
        Assert.Equal(2, manifest.Frames.Length);

        var firstFramePath = Path.Combine(root.Path, "frames", "0000-cam-a.png");
        var original = File.ReadAllBytes(firstFramePath);
        File.WriteAllBytes(firstFramePath, [.. original, 0]);
        var tampered = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ReplayFrameSetManifest.ValidateStoredAsync(manifestPath, root.Path, CancellationToken.None));
        Assert.Contains("integrity", tampered.Message);

        File.WriteAllBytes(firstFramePath, original);
        File.Delete(Path.Combine(root.Path, "frames", "0001-cam-b.png"));
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            ReplayFrameSetManifest.ValidateStoredAsync(manifestPath, root.Path, CancellationToken.None));
        Assert.Contains("missing-frame", missing.Message);
    }

    private static string WriteBundle(
        string root,
        string groupId,
        double skewUs,
        bool withinTolerance,
        FrameSpec[] frames,
        Func<ReplayFrameSetManifest, ReplayFrameSetManifest>? transform = null)
    {
        var framesDirectory = Path.Combine(root, "frames");
        Directory.CreateDirectory(framesDirectory);
        var entries = new List<ReplayFrameSetFrameEntry>(frames.Length);
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            Cv2.ImEncode(".png", frame.Image, out var png);
            var relative = $"frames/{i:D4}-{frame.CameraId}.png";
            File.WriteAllBytes(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)), png);
            entries.Add(new ReplayFrameSetFrameEntry(
                frame.CameraId, frame.Sequence, frame.HostTimestamp, frame.DeviceTimestampNs,
                frame.TriggerId, "Mono8", frame.Image.Cols, frame.Image.Rows, relative,
                Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant()));
        }
        var order = frames.Length == 0 ? [] : frames.Select(frame => frame.CameraId).ToArray();
        var manifest = new ReplayFrameSetManifest(1, groupId, "device-ptp", skewUs, withinTolerance, order, entries.ToArray());
        if (transform is not null) manifest = transform(manifest);
        var manifestPath = Path.Combine(root, "manifest.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return manifestPath;
    }

    private static NodeDefinition Definition(string manifestPath, params (string Name, object Value)[] extra)
    {
        var parameters = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
        {
            ["groupId"] = JsonSerializer.SerializeToElement("sync-1"),
            ["__replayFrameSetManifestPath"] = JsonSerializer.SerializeToElement(manifestPath)
        };
        foreach (var (name, value) in extra)
            parameters[name] = JsonSerializer.SerializeToElement(value);
        return new NodeDefinition("sync", "camera.syncCapture", null, null, parameters);
    }

    private static NodeExecutionContext Context() => new(new Dictionary<string, VisionValue>());

    private sealed class CountingSyncService : ISynchronizedFrameSetService
    {
        public int Calls { get; private set; }
        public Task<VisionFrameSet> CaptureAsync(SynchronizedFrameSetCaptureRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("Replay must not call synchronized hardware acquisition.");
        }
    }

    private sealed class RootResolver(string root) : IReplayInputResolver
    {
        public string? Resolve(string requestedPath)
        {
            var full = Path.GetFullPath(requestedPath);
            var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
        }
    }

    private sealed class DenyResolver : IReplayInputResolver
    {
        public string? Resolve(string requestedPath) => null;
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vs-frameset-" + Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, true); } catch { }
        }
    }
}
