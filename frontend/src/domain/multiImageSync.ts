export type MultiImageSyncFailurePolicy = 'Reject' | 'FallbackLatest' | 'PartialMatch' | 'WaitTimeout';

export type MultiImageSyncFrame = {
  streamId: string;
  frameId: string;
  cameraTimestampMs: number;
  plcTriggerId?: string | null;
  productId?: string | null;
  stationId?: string | null;
  acquisitionBatchId?: string | null;
  imageUrl?: string;
};

export type MultiImageSyncPolicy = {
  requiredStreamIds: string[];
  maxTimeDeltaMs: number;
  matchByPlcTrigger: boolean;
  matchByProductId: boolean;
  matchByStationId: boolean;
  matchByBatchId: boolean;
  failurePolicy: MultiImageSyncFailurePolicy;
};

export type MultiImageSyncResult = {
  matched: boolean;
  reason: string;
  timeDeltaMs: number;
  missingStreams: string[];
  frames: Record<string, MultiImageSyncFrame>;
  fallbackUsed: boolean;
};

export type MultiImageViewport = {
  zoom: number;
  panX: number;
  panY: number;
};

export function synchronizeMultiImageFrames(
  frames: MultiImageSyncFrame[],
  policy: MultiImageSyncPolicy,
): MultiImageSyncResult {
  if (policy.requiredStreamIds.length === 0) {
    return { matched: false, reason: 'NO_STREAMS_CONFIGURED', timeDeltaMs: 0, missingStreams: [], frames: {}, fallbackUsed: false };
  }

  const byStream = new Map<string, MultiImageSyncFrame[]>();
  for (const frame of frames) {
    const list = byStream.get(frame.streamId) ?? [];
    list.push(frame);
    byStream.set(frame.streamId, list);
  }
  for (const list of byStream.values()) {
    list.sort((a, b) => b.cameraTimestampMs - a.cameraTimestampMs);
  }

  const missing = policy.requiredStreamIds.filter((id) => (byStream.get(id)?.length ?? 0) === 0);
  if (missing.length > 0 && policy.failurePolicy !== 'PartialMatch') {
    return applyFailurePolicy(byStream, policy, missing, 'MISSING_STREAM', 0);
  }

  const anchorStream = policy.requiredStreamIds.find((id) => (byStream.get(id)?.length ?? 0) > 0);
  if (!anchorStream) {
    return applyFailurePolicy(byStream, policy, [...policy.requiredStreamIds], 'NO_FRAMES', 0);
  }

  const anchor = byStream.get(anchorStream)![0]!;
  const matched: Record<string, MultiImageSyncFrame> = { [anchorStream]: anchor };
  const missingAfterFilter = [...missing];

  for (const streamId of policy.requiredStreamIds) {
    if (streamId === anchorStream) continue;
    const candidates = byStream.get(streamId);
    if (!candidates || candidates.length === 0) continue;

    const compatible = candidates.filter((c) => isMetadataCompatible(anchor, c, policy));
    if (compatible.length === 0) {
      if (policy.failurePolicy === 'PartialMatch') {
        missingAfterFilter.push(streamId);
        continue;
      }
      return applyFailurePolicy(byStream, policy, [streamId], 'METADATA_MISMATCH', 0);
    }

    compatible.sort(
      (a, b) => Math.abs(a.cameraTimestampMs - anchor.cameraTimestampMs) - Math.abs(b.cameraTimestampMs - anchor.cameraTimestampMs),
    );
    matched[streamId] = compatible[0]!;
  }

  const timestamps = Object.values(matched).map((f) => f.cameraTimestampMs);
  const deltaMs = timestamps.length > 1 ? Math.max(...timestamps) - Math.min(...timestamps) : 0;

  if (deltaMs > policy.maxTimeDeltaMs) {
    return applyFailurePolicy(byStream, policy, missingAfterFilter, 'TIME_DELTA_EXCEEDED', deltaMs);
  }

  if (missingAfterFilter.length > 0 && policy.failurePolicy === 'PartialMatch') {
    return {
      matched: Object.keys(matched).length > 0,
      reason: 'PARTIAL_MATCH',
      timeDeltaMs: deltaMs,
      missingStreams: missingAfterFilter,
      frames: matched,
      fallbackUsed: false,
    };
  }

  return {
    matched: true,
    reason: 'SYNCED',
    timeDeltaMs: deltaMs,
    missingStreams: [],
    frames: matched,
    fallbackUsed: false,
  };
}

function isMetadataCompatible(anchor: MultiImageSyncFrame, candidate: MultiImageSyncFrame, policy: MultiImageSyncPolicy): boolean {
  if (policy.matchByPlcTrigger && (anchor.plcTriggerId ?? '') !== (candidate.plcTriggerId ?? '')) return false;
  if (policy.matchByProductId && (anchor.productId ?? '') !== (candidate.productId ?? '')) return false;
  if (policy.matchByStationId && (anchor.stationId ?? '') !== (candidate.stationId ?? '')) return false;
  if (policy.matchByBatchId && (anchor.acquisitionBatchId ?? '') !== (candidate.acquisitionBatchId ?? '')) return false;
  return true;
}

function applyFailurePolicy(
  byStream: Map<string, MultiImageSyncFrame[]>,
  policy: MultiImageSyncPolicy,
  missing: string[],
  reason: string,
  timeDeltaMs: number,
): MultiImageSyncResult {
  if (policy.failurePolicy === 'FallbackLatest') {
    const fallback: Record<string, MultiImageSyncFrame> = {};
    for (const streamId of policy.requiredStreamIds) {
      const list = byStream.get(streamId);
      if (list && list.length > 0) fallback[streamId] = list[0]!;
    }
    return {
      matched: false,
      reason: `${reason}_FALLBACK_LATEST`,
      timeDeltaMs,
      missingStreams: missing,
      frames: fallback,
      fallbackUsed: true,
    };
  }
  if (policy.failurePolicy === 'WaitTimeout') {
    return { matched: false, reason: `WAIT_TIMEOUT:${reason}`, timeDeltaMs, missingStreams: missing, frames: {}, fallbackUsed: false };
  }
  return { matched: false, reason, timeDeltaMs, missingStreams: missing, frames: {}, fallbackUsed: false };
}
