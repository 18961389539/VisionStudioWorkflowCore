namespace VisionStudio.Engine.Runtime;

public enum MultiImageSyncFailurePolicy
{
    Reject = 0,
    FallbackLatest = 1,
    PartialMatch = 2,
    WaitTimeout = 3
}

public sealed record MultiImageSyncFrame(
    string StreamId,
    string FrameId,
    double CameraTimestampMs,
    string? PlcTriggerId = null,
    string? ProductId = null,
    string? StationId = null,
    string? AcquisitionBatchId = null);

public sealed record MultiImageSyncPolicy(
    IReadOnlyList<string> RequiredStreamIds,
    double MaxTimeDeltaMs = 50.0,
    bool MatchByPlcTrigger = true,
    bool MatchByProductId = false,
    bool MatchByStationId = false,
    bool MatchByBatchId = false,
    MultiImageSyncFailurePolicy FailurePolicy = MultiImageSyncFailurePolicy.Reject);

public sealed record MultiImageSyncResult(
    bool Matched,
    string Reason,
    double TimeDeltaMs,
    IReadOnlyList<string> MissingStreams,
    IReadOnlyDictionary<string, MultiImageSyncFrame> Frames,
    bool FallbackUsed = false);

/// <summary>
/// 多图像任意同步协调器：按相机时间戳、PLC 触发号、产品 ID、工位号、采集批次与最大允许时间差进行对齐，
/// 并按同步失败策略决定拒绝、回退最新帧、部分匹配或超时等待。
/// </summary>
public static class MultiImageSyncCoordinator
{
    public static MultiImageSyncResult Synchronize(
        IReadOnlyList<MultiImageSyncFrame> frames,
        MultiImageSyncPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(policy);

        if (policy.RequiredStreamIds.Count == 0)
        {
            return new MultiImageSyncResult(
                false,
                "NO_STREAMS_CONFIGURED",
                0,
                [],
                new Dictionary<string, MultiImageSyncFrame>(StringComparer.OrdinalIgnoreCase));
        }

        var byStream = frames
            .GroupBy(f => f.StreamId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CameraTimestampMs).ToList(), StringComparer.OrdinalIgnoreCase);

        var missing = policy.RequiredStreamIds
            .Where(id => !byStream.TryGetValue(id, out var list) || list.Count == 0)
            .ToArray();

        if (missing.Length > 0 && policy.FailurePolicy != MultiImageSyncFailurePolicy.PartialMatch)
        {
            return ApplyFailurePolicy(byStream, policy, missing, "MISSING_STREAM", 0);
        }

        var anchorStream = policy.RequiredStreamIds.FirstOrDefault(id => byStream.TryGetValue(id, out var list) && list.Count > 0);
        if (anchorStream is null)
        {
            return ApplyFailurePolicy(byStream, policy, policy.RequiredStreamIds.ToArray(), "NO_FRAMES", 0);
        }

        var anchor = byStream[anchorStream][0];
        var matched = new Dictionary<string, MultiImageSyncFrame>(StringComparer.OrdinalIgnoreCase)
        {
            [anchorStream] = anchor
        };
        var missingAfterFilter = new List<string>(missing);

        foreach (var streamId in policy.RequiredStreamIds)
        {
            if (string.Equals(streamId, anchorStream, StringComparison.OrdinalIgnoreCase)) continue;
            if (!byStream.TryGetValue(streamId, out var candidates) || candidates.Count == 0) continue;

            var compatible = candidates.Where(c => IsMetadataCompatible(anchor, c, policy)).ToList();
            if (compatible.Count == 0)
            {
                if (policy.FailurePolicy == MultiImageSyncFailurePolicy.PartialMatch)
                {
                    missingAfterFilter.Add(streamId);
                    continue;
                }
                return ApplyFailurePolicy(byStream, policy, [streamId], "METADATA_MISMATCH", 0);
            }

            var best = compatible
                .OrderBy(c => Math.Abs(c.CameraTimestampMs - anchor.CameraTimestampMs))
                .First();
            matched[streamId] = best;
        }

        var timestamps = matched.Values.Select(f => f.CameraTimestampMs).ToArray();
        var deltaMs = timestamps.Length > 1 ? timestamps.Max() - timestamps.Min() : 0;

        if (deltaMs > policy.MaxTimeDeltaMs)
        {
            return ApplyFailurePolicy(byStream, policy, missingAfterFilter.ToArray(), "TIME_DELTA_EXCEEDED", deltaMs);
        }

        if (missingAfterFilter.Count > 0 && policy.FailurePolicy == MultiImageSyncFailurePolicy.PartialMatch)
        {
            return new MultiImageSyncResult(
                matched.Count > 0,
                "PARTIAL_MATCH",
                deltaMs,
                missingAfterFilter,
                matched);
        }

        return new MultiImageSyncResult(true, "SYNCED", deltaMs, [], matched);
    }

    private static bool IsMetadataCompatible(
        MultiImageSyncFrame anchor,
        MultiImageSyncFrame candidate,
        MultiImageSyncPolicy policy)
    {
        if (policy.MatchByPlcTrigger && !string.Equals(anchor.PlcTriggerId, candidate.PlcTriggerId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (policy.MatchByProductId && !string.Equals(anchor.ProductId, candidate.ProductId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (policy.MatchByStationId && !string.Equals(anchor.StationId, candidate.StationId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (policy.MatchByBatchId && !string.Equals(anchor.AcquisitionBatchId, candidate.AcquisitionBatchId, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static MultiImageSyncResult ApplyFailurePolicy(
        IReadOnlyDictionary<string, List<MultiImageSyncFrame>> byStream,
        MultiImageSyncPolicy policy,
        string[] missing,
        string reason,
        double deltaMs)
    {
        if (policy.FailurePolicy == MultiImageSyncFailurePolicy.FallbackLatest)
        {
            var fallback = new Dictionary<string, MultiImageSyncFrame>(StringComparer.OrdinalIgnoreCase);
            foreach (var streamId in policy.RequiredStreamIds)
            {
                if (byStream.TryGetValue(streamId, out var list) && list.Count > 0)
                    fallback[streamId] = list[0];
            }
            return new MultiImageSyncResult(false, $"{reason}_FALLBACK_LATEST", deltaMs, missing, fallback, FallbackUsed: true);
        }

        if (policy.FailurePolicy == MultiImageSyncFailurePolicy.WaitTimeout)
        {
            return new MultiImageSyncResult(false, $"WAIT_TIMEOUT:{reason}", deltaMs, missing, new Dictionary<string, MultiImageSyncFrame>(StringComparer.OrdinalIgnoreCase));
        }

        return new MultiImageSyncResult(false, reason, deltaMs, missing, new Dictionary<string, MultiImageSyncFrame>(StringComparer.OrdinalIgnoreCase));
    }
}
