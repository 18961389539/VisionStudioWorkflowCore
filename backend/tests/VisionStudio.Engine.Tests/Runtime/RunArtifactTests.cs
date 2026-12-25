using OpenCvSharp;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Runtime;
using VisionStudio.Imaging;

namespace VisionStudio.Engine.Tests;

public sealed class RunArtifactTests
{
    [Fact]
    public void UnsampledOkRunsCaptureNoImagesWhileNgAlwaysCaptures()
    {
        using var data = ImageData();
        var runId = Enumerable.Range(0, 10000).Select(x => x.ToString()).First(x =>
            !RunArtifactSampling.Include(x, "OK", 20) && !RunArtifactSampling.Include(x, "OK", 20, replay: true));
        using var skipped = data.CaptureArtifacts(runId, "OK", new(DeferEncoding: true, PreviewSampleEvery: 20, ReplaySampleEvery: 20));
        Assert.Equal(0, skipped.RawBytes);
        var encoded = skipped.Encode(Result(runId));
        Assert.Null(encoded.PreviewJpeg);
        Assert.Null(encoded.ReplayInput);
        using var ng = data.CaptureArtifacts(runId, "NG", new(DeferEncoding: true, PreviewSampleEvery: 20, ReplaySampleEvery: 20));
        Assert.True(ng.RawBytes > 0);
        Assert.NotNull(ng.Encode(Result(runId)).PreviewJpeg);
    }

    [Fact]
    public void DeferredCopiesSurviveRunDisposalAndRespectRawMemoryLimit()
    {
        var data = ImageData();
        using var captured = data.CaptureArtifacts("owned", "OK", new(DeferEncoding: true));
        using var oversized = data.CaptureArtifacts("oversized", "NG", new(DeferEncoding: true, MaxRawBytes: 1));
        data.Dispose();
        var result = captured.Encode(Result("owned"));
        Assert.Equal(16, result.PreviewWidth);
        Assert.Equal(12, result.PreviewHeight);
        Assert.NotEmpty(result.PreviewJpeg!);
        Assert.Equal("image", result.ReplayInput!.SourceNodeId);
        Assert.NotEmpty(result.ReplayInput.Png);
        Assert.Null(result.DeferredArtifacts);
        Assert.Equal(0, oversized.RawBytes);
        Assert.Contains("limit", oversized.Warning!);
    }

    [Fact]
    public void PreviewEncodingCapsLongEdgeAndKeepsAspectRatio()
    {
        using var source = new Mat(1000, 4000, MatType.CV_8UC1, Scalar.All(64));
        var jpeg = PreviewEncoding.EncodeJpeg(source, out var width, out var height);
        Assert.NotEmpty(jpeg);
        Assert.Equal(PreviewEncoding.MaxEdge, width);
        Assert.Equal(512, height);
    }

    [Fact]
    public void FrameSetBudgetIsIndependentFromPreviewBudget()
    {
        using var data = new VisionWorkflowData();
        var image = VisionImage.Own(new Mat(12, 16, MatType.CV_8UC1, Scalar.All(100)));
        var outputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        data.OutputsByNode["image"] = outputs;
        data.TrackOutputs(outputs);
        data.AddReport(new("image", "test.image", true, 1, new Dictionary<string, object?>()));

        var now = DateTimeOffset.UtcNow;
        var frameSet = new VisionFrameSet(
            "group-1", "device-ptp", 1, true,
            new Dictionary<string, IVisionImage>
            {
                ["cam-a"] = VisionImage.Own(new Mat(12, 16, MatType.CV_8UC1, Scalar.All(10))),
                ["cam-b"] = VisionImage.Own(new Mat(12, 16, MatType.CV_8UC1, Scalar.All(30)))
            },
            new Dictionary<string, VisionFrameSetFrameInfo>
            {
                ["cam-a"] = new("cam-a", 1, now, 1000, 7, "Mono8"),
                ["cam-b"] = new("cam-b", 2, now.AddMicroseconds(1), 1001, 7, "Mono8")
            });
        var frames = new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(frameSet) };
        data.OutputsByNode["sync"] = frames;
        data.TrackOutputs(frames);
        data.AddReport(new("sync", "camera.syncCapture", true, 1, new Dictionary<string, object?>()));

        using var captured = data.CaptureArtifacts("budget", "NG",
            new(DeferEncoding: true, MaxRawBytes: 1, MaxFrameSetRawBytes: 1024 * 1024));
        Assert.Contains("Sampled image artifacts omitted", captured.Warning);
        Assert.DoesNotContain("FrameSet artifacts omitted", captured.Warning);
        var encoded = captured.Encode(Result("budget"));
        Assert.Null(encoded.PreviewJpeg);
        Assert.Null(encoded.ReplayInput);
        Assert.NotNull(encoded.ReplayFrameSet);
        Assert.Equal(2, encoded.ReplayFrameSet!.Frames.Count);
        Assert.All(encoded.ReplayFrameSet.Frames, frame => Assert.NotEmpty(frame.Png));
    }

    [Fact]
    public async Task DeferredRunnerReturnsRawArtifactsAndInlineRunnerKeepsImmediatePreview()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        services.AddWorkflowDSL();
        var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require("image.synthetic"), new VisionStudio.Engine.Nodes.SyntheticImageNode(), "builtin");
        services.AddSingleton(registry);
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddSingleton<WorkflowPlanCache>();
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();
        services.AddTransient<WorkflowCoreVisionRunner>();
        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var workflow = new WorkflowDefinition("artifacts", "Artifacts", [new("n", "image.synthetic", null, null, null)], []);
        var deferred = await runner.RunAsync(workflow, new(Artifacts: new(DeferEncoding: true)));
        using var images = deferred.DeferredArtifacts;
        Assert.True(deferred.Success, deferred.Error);
        Assert.NotNull(images);
        Assert.Null(deferred.PreviewJpeg);
        Assert.Null(deferred.ReplayInput);
        Assert.NotNull(images.Encode(deferred).PreviewJpeg);
        var inline = await runner.RunAsync(workflow);
        Assert.True(inline.Success, inline.Error);
        Assert.NotNull(inline.PreviewJpeg);
        Assert.NotNull(inline.ReplayInput);
        Assert.Null(inline.DeferredArtifacts);
        var noReplay = await runner.RunAsync(workflow, new VisionRunOptions { CaptureReplayInput = false });
        Assert.True(noReplay.Success, noReplay.Error);
        Assert.NotNull(noReplay.PreviewJpeg);
        Assert.Null(noReplay.ReplayInput);
        Assert.Equal(1, provider.GetRequiredService<WorkflowPlanCache>().CompilationCount);
        var json = System.Text.Json.JsonSerializer.Serialize(new VisionRunOptions(Artifacts: new(DeferEncoding: true)));
        Assert.DoesNotContain("Artifacts", json);
        Assert.DoesNotContain("CaptureReplayInput", json);
        Assert.DoesNotContain("DeferredArtifacts", System.Text.Json.JsonSerializer.Serialize(deferred));
    }

    private static VisionWorkflowData ImageData()
    {
        var data = new VisionWorkflowData();
        var image = VisionImage.Own(new Mat(12, 16, MatType.CV_8UC1, Scalar.All(100)));
        var outputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        data.OutputsByNode["image"] = outputs;
        data.TrackOutputs(outputs);
        data.AddReport(new("image", "test.image", true, 1, new Dictionary<string, object?>()));
        return data;
    }

    private static WorkflowRunResult Result(string id) => new(id, true, 1, false, 0, 0, [], [], null);
}
