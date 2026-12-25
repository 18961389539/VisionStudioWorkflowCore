using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class MultiImageSyncCoordinatorTests
{
    [Fact]
    public void Synchronize_MatchesAcrossAllMetadataAndWithinMaxTimeDelta()
    {
        var frames = new[]
        {
            new MultiImageSyncFrame("cam-top", "f-1", 1000.0, "PLC-42", "PROD-9", "ST-1", "BATCH-A"),
            new MultiImageSyncFrame("cam-side", "f-2", 1012.5, "PLC-42", "PROD-9", "ST-1", "BATCH-A"),
            new MultiImageSyncFrame("cam-side", "f-old", 900.0, "PLC-41", "PROD-8", "ST-1", "BATCH-A"),
        };

        var policy = new MultiImageSyncPolicy(
            ["cam-top", "cam-side"],
            MaxTimeDeltaMs: 20.0,
            MatchByPlcTrigger: true,
            MatchByProductId: true,
            MatchByStationId: true,
            MatchByBatchId: true,
            FailurePolicy: MultiImageSyncFailurePolicy.Reject);

        var result = MultiImageSyncCoordinator.Synchronize(frames, policy);

        Assert.True(result.Matched);
        Assert.Equal("SYNCED", result.Reason);
        Assert.Equal(12.5, result.TimeDeltaMs);
        Assert.Equal("f-1", result.Frames["cam-top"].FrameId);
        Assert.Equal("f-2", result.Frames["cam-side"].FrameId);
    }

    [Fact]
    public void Synchronize_AppliesFailurePolicies_WhenTimeDeltaOrMetadataFails()
    {
        var frames = new[]
        {
            new MultiImageSyncFrame("cam-top", "f-1", 1000.0, "PLC-42", "PROD-9", "ST-1", "BATCH-A"),
            new MultiImageSyncFrame("cam-side", "f-2", 1120.0, "PLC-42", "PROD-9", "ST-1", "BATCH-A"),
        };

        var reject = MultiImageSyncCoordinator.Synchronize(frames, new MultiImageSyncPolicy(
            ["cam-top", "cam-side"], MaxTimeDeltaMs: 30.0, FailurePolicy: MultiImageSyncFailurePolicy.Reject));
        Assert.False(reject.Matched);
        Assert.Equal("TIME_DELTA_EXCEEDED", reject.Reason);

        var fallback = MultiImageSyncCoordinator.Synchronize(frames, new MultiImageSyncPolicy(
            ["cam-top", "cam-side"], MaxTimeDeltaMs: 30.0, FailurePolicy: MultiImageSyncFailurePolicy.FallbackLatest));
        Assert.False(fallback.Matched);
        Assert.True(fallback.FallbackUsed);
        Assert.Equal(2, fallback.Frames.Count);

        var partial = MultiImageSyncCoordinator.Synchronize(
            [frames[0]],
            new MultiImageSyncPolicy(["cam-top", "cam-side"], FailurePolicy: MultiImageSyncFailurePolicy.PartialMatch));
        Assert.True(partial.Matched);
        Assert.Equal("PARTIAL_MATCH", partial.Reason);
        Assert.Equal(["cam-side"], partial.MissingStreams);
    }
}
