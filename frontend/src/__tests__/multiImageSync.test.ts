import { describe, expect, it } from 'vitest';
import { synchronizeMultiImageFrames, type MultiImageSyncFrame } from '../domain/multiImageSync';

describe('synchronizeMultiImageFrames', () => {
  const frames: MultiImageSyncFrame[] = [
    {
      streamId: 'cam-top',
      frameId: 'f-1',
      cameraTimestampMs: 1000,
      plcTriggerId: 'PLC-10',
      productId: 'PROD-A',
      stationId: 'ST-1',
      acquisitionBatchId: 'B-1',
    },
    {
      streamId: 'cam-side',
      frameId: 'f-2',
      cameraTimestampMs: 1015,
      plcTriggerId: 'PLC-10',
      productId: 'PROD-A',
      stationId: 'ST-1',
      acquisitionBatchId: 'B-1',
    },
    {
      streamId: 'cam-side',
      frameId: 'f-stale',
      cameraTimestampMs: 900,
      plcTriggerId: 'PLC-09',
      productId: 'PROD-A',
      stationId: 'ST-1',
      acquisitionBatchId: 'B-1',
    },
  ];

  it('matches frames across all metadata fields within maxTimeDeltaMs', () => {
    const result = synchronizeMultiImageFrames(frames, {
      requiredStreamIds: ['cam-top', 'cam-side'],
      maxTimeDeltaMs: 25,
      matchByPlcTrigger: true,
      matchByProductId: true,
      matchByStationId: true,
      matchByBatchId: true,
      failurePolicy: 'Reject',
    });

    expect(result.matched).toBe(true);
    expect(result.reason).toBe('SYNCED');
    expect(result.timeDeltaMs).toBe(15);
    expect(result.frames['cam-side']?.frameId).toBe('f-2');
  });

  it('applies Reject, FallbackLatest, and PartialMatch failure policies', () => {
    const reject = synchronizeMultiImageFrames(frames, {
      requiredStreamIds: ['cam-top', 'cam-side'],
      maxTimeDeltaMs: 5,
      matchByPlcTrigger: true,
      matchByProductId: false,
      matchByStationId: false,
      matchByBatchId: false,
      failurePolicy: 'Reject',
    });
    expect(reject.matched).toBe(false);
    expect(reject.reason).toBe('TIME_DELTA_EXCEEDED');

    const fallback = synchronizeMultiImageFrames(frames, {
      requiredStreamIds: ['cam-top', 'cam-side'],
      maxTimeDeltaMs: 5,
      matchByPlcTrigger: true,
      matchByProductId: false,
      matchByStationId: false,
      matchByBatchId: false,
      failurePolicy: 'FallbackLatest',
    });
    expect(fallback.matched).toBe(false);
    expect(fallback.fallbackUsed).toBe(true);
    expect(Object.keys(fallback.frames)).toEqual(['cam-top', 'cam-side']);

    const partial = synchronizeMultiImageFrames([frames[0]!], {
      requiredStreamIds: ['cam-top', 'cam-side'],
      maxTimeDeltaMs: 20,
      matchByPlcTrigger: true,
      matchByProductId: false,
      matchByStationId: false,
      matchByBatchId: false,
      failurePolicy: 'PartialMatch',
    });
    expect(partial.matched).toBe(true);
    expect(partial.reason).toBe('PARTIAL_MATCH');
    expect(partial.missingStreams).toEqual(['cam-side']);
  });
});
